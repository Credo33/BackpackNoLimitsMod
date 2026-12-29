using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SVRange = SemanticVersioning.Range;
using SVVersion = SemanticVersioning.Version;
using SPTarkov.Common.Models.Logging;
using SPTarkov.DI.Annotations;
using SPTarkov.Reflection.Patching;
using SPTarkov.Server.Core.DI;
using SPTarkov.Server.Core.Helpers;
using SPTarkov.Server.Core.Helpers.Server;
using SPTarkov.Server.Core.Models.Common;
using SPTarkov.Server.Core.Models.Eft.Common;
using SPTarkov.Server.Core.Models.Eft.Common.Tables;
using SPTarkov.Server.Core.Models.Eft.Hideout;
using SPTarkov.Server.Core.Models.Eft.Profile;
using SPTarkov.Server.Core.Models.Eft.Weather;
using SPTarkov.Server.Core.Models.Enums;
using SPTarkov.Server.Core.Models.Spt.Config;
using SPTarkov.Server.Core.Models.Spt.Mod;
using SPTarkov.Server.Core.Models.Spt.Repeatable;
using SPTarkov.Server.Core.Models.Spt.Tables;
using SPTarkov.Server.Core.Models.Utils;
using SPTarkov.Server.Core.Servers;
using SPTarkov.Server.Core.Services;
using SPTarkov.Server.Core.Services.Server;
using SPTarkov.Server.Core.Utils.Cloners;

namespace BackpackLimitsMod
{
    /// <summary>
    /// Minimal SPT server mod: sets MaxInLobby / MaxInRaid for specific backpacks
    /// in globals.Configuration.RestrictionsInRaid.
    /// </summary>
    [Injectable]
    public class BackpackLimitsMod : IOnLoad
    {
        private readonly ISptLogger<BackpackLimitsMod> _logger;
        private readonly GlobalTable _globals;

        public BackpackLimitsMod(ISptLogger<BackpackLimitsMod> logger, GlobalTable globals)
        {
            _logger = logger;
            _globals = globals;
        }

        public Task OnLoadAsync(CancellationToken cancellationToken)
        {
            try
            {
                ApplyBackpackLimits();
            }
            catch (System.Exception ex)
            {
                _logger.Error($"[BackpackLimitsMod] Error: {ex}");
            }
            return Task.CompletedTask;
        }

        private void ApplyBackpackLimits()
        {
            var config = LoadConfig();

            var limits = config.Items
                .Where(i => !string.IsNullOrWhiteSpace(i.Id))
                .Select(i => (Id: i.Id, Lobby: i.MaxInLobby, Raid: i.MaxInRaid))
                .ToList();

            // Если в конфиге не задан ни один предмет — используем встроенные значения по умолчанию.
            if (limits.Count == 0)
            {
                limits = DefaultLimits.Select(d => (d.Id, d.Lobby, d.Raid)).ToList();
                _logger.Warning("[BackpackLimitsMod] В конфиге не найдено ни одного предмета — используются значения по умолчанию.");
            }

            var restrictions = (_globals.Configuration.RestrictionsInRaid
                ?? System.Linq.Enumerable.Empty<RestrictionsInRaid>()).ToList();

            foreach (var (idStr, lobby, raid) in limits)
            {
                MongoId tmplId;
                try
                {
                    tmplId = new MongoId(idStr);
                }
                catch (System.Exception ex)
                {
                    _logger.Warning($"[BackpackLimitsMod] Некорректный id предмета '{idStr}': {ex.Message}");
                    continue;
                }

                var existing = restrictions.FirstOrDefault(r => r.TemplateId == tmplId);

                if (existing != null)
                {
                    // Обновляем существующую запись
                    existing.MaxInLobby = lobby;
                    existing.MaxInRaid = raid;
                }
                else
                {
                    // Добавляем новую запись
                    restrictions.Add(new RestrictionsInRaid
                    {
                        TemplateId = tmplId,
                        MaxInLobby = lobby,
                        MaxInRaid = raid
                    });
                }
            }

            _globals.Configuration.RestrictionsInRaid = restrictions.ToArray();
            _logger.Info($"[BackpackLimitsMod] Применено лимитов рюкзаков: {limits.Count}");
        }

        private const string ConfigFileName = "backpacklimitsmod.config.json";

        private string ConfigPath => System.IO.Path.Combine(
            System.IO.Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? AppContext.BaseDirectory,
            ConfigFileName);

        private BackpackLimitsConfig LoadConfig()
        {
            var path = ConfigPath;

            if (!System.IO.File.Exists(path))
            {
                var defaultConfig = CreateDefaultConfig();
                SaveConfig(defaultConfig);
                _logger.Info($"[BackpackLimitsMod] Конфиг не найден. Создан example-конфиг: {path}");
                return defaultConfig;
            }

            try
            {
                var json = System.IO.File.ReadAllText(path);
                var config = JsonSerializer.Deserialize<BackpackLimitsConfig>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (config?.Items != null)
                {
                    return config;
                }
            }
            catch (System.Exception ex)
            {
                _logger.Warning($"[BackpackLimitsMod] Не удалось прочитать конфиг ({path}): {ex.Message}. Будет перезаписан дефолтным.");
            }

            var fallback = CreateDefaultConfig();
            SaveConfig(fallback);
            return fallback;
        }

        private void SaveConfig(BackpackLimitsConfig config)
        {
            try
            {
                var json = JsonSerializer.Serialize(config, new JsonSerializerOptions { WriteIndented = true });
                System.IO.File.WriteAllText(ConfigPath, json);
            }
            catch (System.Exception ex)
            {
                _logger.Warning($"[BackpackLimitsMod] Не удалось сохранить конфиг: {ex.Message}");
            }
        }

        private BackpackLimitsConfig CreateDefaultConfig() =>
            new()
            {
                Items = DefaultLimits.Select(d => new BackpackItemLimit
                {
                    Id = d.Id,
                    MaxInLobby = d.Lobby,
                    MaxInRaid = d.Raid
                }).ToList()
            };

        private class BackpackLimitsConfig
        {
            public List<BackpackItemLimit> Items { get; set; } = new();
        }

        private class BackpackItemLimit
        {
            public string Id { get; set; } = string.Empty;
            public int MaxInLobby { get; set; } = 3;
            public int MaxInRaid { get; set; } = 3;
        }

        /// <summary>
        /// Встроенные значения по умолчанию (используются, если конфиг пуст или отсутствует).
        /// Реальный состав предметов и лимиты настраиваются в файле backpacklimitsmod.config.json рядом с модом.
        /// </summary>
        private static readonly (string Id, int Lobby, int Raid)[] DefaultLimits =
        {
            // Рюкзак паломника (PILGRIM_TOURIST)
            ("59e763f286f7742ee57895da", 3, 3),

            // Рюкзак 6Ш118 рейдовый EMR
            (ItemTpl.BACKPACK_6SH118_RAID_BACKPACK_EMR, 3, 3),

            // BACKPACK_GRUPPA_99_T30_BACKPACK_BLACK
            ("628e1ffc83ec92260c0f437f", 3, 3),
            // BACKPACK_GRUPPA_99_T30_BACKPACK_MULTICAM
            ("62a1b7fbc30cfa1d366af586", 3, 3),
            // BACKPACK_MYSTERY_RANCH_BLACKJACK_50_BACKPACK_MULTICAM
            ("5c0e774286f77468413cc5b2", 3, 3),
            // BACKPACK_6SH118_RAID_BACKPACK_EMR
            ("5df8a4d786f77412672a1e3b", 3, 3),
            // BACKPACK_SSO_ATTACK_2_RAID_BACKPACK_KHAKI
            ("5ab8ebf186f7742d8b372e80", 3, 3),
            // BACKPACK_TASMANIAN_TIGER_TROOPER_35_BACKPACK_KHAKI
            ("639346cc1c8f182ad90c8972", 3, 3),
        };
    }

    /// <summary>
    /// Mod metadata required by SPT mod loader.
    /// </summary>
    public class ModMetadata : IModMetadata
    {
        public string ModGuid { get; init; } = "com.credo.backpacklimitsmod";
        public string Name { get; init; } = "BackpackLimitsMod";
        public string Author { get; init; } = "Credo";
        public List<string>? Contributors { get; init; } = null;
        public SVVersion Version { get; init; } = new SVVersion("1.0.0");
        public SVRange SptVersion { get; init; } = new SVRange("~4.1.0");
        public bool HasPrepatcher { get; init; } = false;
        public List<string>? Incompatibilities { get; init; } = null;
        public Dictionary<string, SVRange>? ModDependencies { get; init; } = null;
        public string? Url { get; init; } = null;
        public string License { get; init; } = "MIT";
    }
}