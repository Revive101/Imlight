/*
 * Imlight
 * Copyright (C) 2025 Revive101
 *
 * This program is free software: you can redistribute it and/or modify
 * it under the terms of the GNU Affero General Public License as published by
 * the Free Software Foundation, either version 3 of the License, or
 * (at your option) any later version.
 *
 * This program is distributed in the hope that it will be useful,
 * but WITHOUT ANY WARRANTY; without even the implied warranty of
 * MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE. See the
 * GNU Affero General Public License for more details.
 *
 * You should have received a copy of the GNU Affero General Public License
 * along with this program. If not, see <http://www.gnu.org/licenses/>.
*/

using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.WizardData.Models.World;
using LibGit2Sharp;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace Imlight.CoreLib.WizardData;

public static class SpiralDB {

    private static readonly string s_remoteUrl
        = ConfigurationManager.Settings["Database.SpiralDBRemoteUrl"];
    private static readonly string s_branch
        = ConfigurationManager.Settings["Database.SpiralDBBranch"];
    private static readonly string s_localPath
        = ConfigurationManager.Settings["Database.SpiralDBLocalPath"];
    private static readonly bool s_autoFetch
        = ConfigurationManager.Settings["Database.SpiralDBAutoFetch"].AsBool();
    private static readonly bool s_disableRemote
        = ConfigurationManager.Settings["Database.SpiralDBDisableRemote"].AsBool();
    private static readonly int s_fetchTimeoutSec
        = ConfigurationManager.Settings["Database.SpiralDBFetchTimeout"].AsInt();
    private static readonly bool s_rollbackOnFailure
        = ConfigurationManager.Settings["Database.SpiralDBRollbackOnFailure"].AsBool();

    private static readonly JsonSerializerOptions s_jsonOptions = SpiralJsonOptions.Options;

    private static ConcurrentDictionary<string, CreatureSpellbook> s_creatureSpellbooks
        = new(StringComparer.OrdinalIgnoreCase);
    private static ConcurrentDictionary<string, DropTable> s_dropTables
        = new(StringComparer.OrdinalIgnoreCase);
    private static ConcurrentDictionary<string, CombatTriggerList> s_combatTriggerLists
        = new(StringComparer.OrdinalIgnoreCase);
    private static GlobalRegistryModel s_globalRegistry = new();
    private static ConcurrentDictionary<ulong, NPCInventory> s_npcInventories = new();
    private static ConcurrentDictionary<ulong, NPCSpellInventory> s_npcSpellInventories = new();
    private static ConcurrentDictionary<ulong, NpcDropTable> s_npcDropTables = new();
    private static ConcurrentDictionary<(ulong, string), NpcDropTable> s_worldNpcDropTables = new();
    private static List<QuestTemplate> s_questTemplates = [];
    private static ConcurrentDictionary<string, QuestTemplate> s_questTemplatesByName
        = new(StringComparer.OrdinalIgnoreCase);
    private static ConcurrentDictionary<string, WizardZoneData> s_zoneData
        = new(StringComparer.OrdinalIgnoreCase);
    private static ConcurrentDictionary<ulong, NpcTreasureCardInventory> s_treasureCardInventories = new();
    private static ConcurrentDictionary<ulong, NpcSeamstress> s_npcSeamstresses = new();
    private static ConcurrentDictionary<ulong, NpcBank> s_npcBanks = new();
    private static ConcurrentDictionary<uint, BadgeDefinition> s_badgeDefinitions = new();
    private static readonly Regex s_statueIdPattern = new("^[a-z0-9-]{1,32}$", RegexOptions.Compiled);
    private static ConcurrentDictionary<string, PlayerStatue> s_playerStatues
        = new(StringComparer.OrdinalIgnoreCase);


    public static IReadOnlyDictionary<string, CreatureSpellbook> CreatureSpellbooks => s_creatureSpellbooks;
    public static IReadOnlyDictionary<string, DropTable> DropTables => s_dropTables;
    public static GlobalRegistryModel GlobalRegistry => s_globalRegistry;
    public static IReadOnlyDictionary<ulong, NPCInventory> NpcInventories => s_npcInventories;
    public static IReadOnlyDictionary<ulong, NPCSpellInventory> NpcSpellInventories => s_npcSpellInventories;
    public static IReadOnlyDictionary<ulong, NpcDropTable> NpcDropTables => s_npcDropTables;
    public static IReadOnlyList<QuestTemplate> QuestTemplates => s_questTemplates;
    public static IReadOnlyDictionary<string, WizardZoneData> ZoneData => s_zoneData;
    public static IReadOnlyDictionary<ulong, NpcTreasureCardInventory> TreasureCardInventories => s_treasureCardInventories;
    public static IReadOnlyDictionary<ulong, NpcSeamstress> NpcSeamstresses => s_npcSeamstresses;
    public static IReadOnlyDictionary<ulong, NpcBank> NpcBanks => s_npcBanks;
    public static IReadOnlyDictionary<uint, BadgeDefinition> BadgeDefinitions => s_badgeDefinitions;
    public static IReadOnlyDictionary<string, PlayerStatue> PlayerStatues => s_playerStatues;


    /// <summary>
    /// Fetches the spiralDB repository (if remote is enabled) and loads all JSON
    /// files into memory. Must be called once on server boot before any collection
    /// is accessed.
    /// </summary>
    public static void Load() {
        var basePath = Path.GetFullPath(s_localPath);

        if (!s_disableRemote) {
            string[] xdgPaths = null;
            string[] globalPaths = null;

            try {
                xdgPaths = [.. GlobalSettings.GetConfigSearchPaths(
                    ConfigurationLevel.Xdg)];
                globalPaths = [.. GlobalSettings.GetConfigSearchPaths(
                    ConfigurationLevel.Global)];

                GlobalSettings.SetConfigSearchPaths(ConfigurationLevel.Xdg, []);
                GlobalSettings.SetConfigSearchPaths(ConfigurationLevel.Global, []);

                SyncRepository(basePath);
            }
            catch (Exception ex) {
                Logger.Error("SpiralDB could not be downloaded from {RemoteUrl}: {Reason}", Logger.Args(s_remoteUrl, ex.Message));
                if (s_rollbackOnFailure && Directory.Exists(basePath)) {
                    Logger.Information("Using the SpiralDB data already on disk.");
                }
                else if (!Directory.Exists(basePath)) {
                    Logger.Error("There is no SpiralDB data on disk either, so the world is empty. " +
                                 "Check Database.SpiralDBRemoteUrl and the network, or copy SpiralDB to {LocalPath}.",
                        Logger.Args(basePath));

                    return;
                }
            }
            finally {
                if (xdgPaths != null) {
                    GlobalSettings.SetConfigSearchPaths(
                        ConfigurationLevel.Xdg, xdgPaths);
                }
                if (globalPaths != null) {
                    GlobalSettings.SetConfigSearchPaths(
                        ConfigurationLevel.Global, globalPaths);
                }
            }
        }

        if (!Directory.Exists(basePath)) {
            Logger.Error("SpiralDB is not at {LocalPath}, so the world is empty. Set Database.SpiralDBLocalPath or enable the download.", Logger.Args(basePath));
            return;
        }

        Logger.Information("Loading SpiralDB from {LocalPath}...", Logger.Args(basePath));

        try {
            // Build into temporary containers so a parse failure leaves old data intact.
            var spellbooks = new ConcurrentDictionary<string, CreatureSpellbook>(StringComparer.OrdinalIgnoreCase);
            var dropTables = new ConcurrentDictionary<string, DropTable>(StringComparer.OrdinalIgnoreCase);
            var combatTriggerLists = new ConcurrentDictionary<string, CombatTriggerList>(StringComparer.OrdinalIgnoreCase);
            var globalRegistry = new GlobalRegistryModel();
            var npcInventories = new ConcurrentDictionary<ulong, NPCInventory>();
            var npcSpellInventories = new ConcurrentDictionary<ulong, NPCSpellInventory>();
            var npcDropTables = new ConcurrentDictionary<ulong, NpcDropTable>();
            var worldNpcDropTables = new ConcurrentDictionary<(ulong, string), NpcDropTable>();
            var questTemplatesBag = new ConcurrentBag<QuestTemplate>();
            var questTemplatesByName = new ConcurrentDictionary<string, QuestTemplate>(StringComparer.OrdinalIgnoreCase);
            var zoneData = new ConcurrentDictionary<string, WizardZoneData>(StringComparer.OrdinalIgnoreCase);
            var treasureCardInventories = new ConcurrentDictionary<ulong, NpcTreasureCardInventory>();
            var npcSeamstresses = new ConcurrentDictionary<ulong, NpcSeamstress>();
            var npcBanks = new ConcurrentDictionary<ulong, NpcBank>();
            var badgeDefinitions = new ConcurrentDictionary<uint, BadgeDefinition>();
            var playerStatues = new ConcurrentDictionary<string, PlayerStatue>(StringComparer.OrdinalIgnoreCase);

            var filesLoaded = 0;

            Parallel.Invoke(
                () => Interlocked.Add(ref filesLoaded, LoadCreatureSpellbooks(basePath, spellbooks)),
                () => Interlocked.Add(ref filesLoaded, LoadDropTables(basePath, dropTables)),
                () => Interlocked.Add(ref filesLoaded, LoadCombatTriggerLists(basePath, combatTriggerLists)),
                () => Interlocked.Add(ref filesLoaded, LoadGlobalRegistry(basePath, globalRegistry)),
                () => Interlocked.Add(ref filesLoaded, LoadNpcInventories(basePath, npcInventories)),
                () => Interlocked.Add(ref filesLoaded, LoadNpcSpellInventories(basePath, npcSpellInventories)),
                () => Interlocked.Add(ref filesLoaded, LoadNpcDropTables(basePath, npcDropTables, worldNpcDropTables)),
                () => Interlocked.Add(ref filesLoaded, LoadTreasureCardInventories(basePath, treasureCardInventories)),
                () => Interlocked.Add(ref filesLoaded, LoadNpcSeamstresses(basePath, npcSeamstresses)),
                () => Interlocked.Add(ref filesLoaded, LoadNpcBanks(basePath, npcBanks)),
                () => Interlocked.Add(ref filesLoaded, LoadQuestTemplates(basePath, questTemplatesBag, questTemplatesByName)),
                () => Interlocked.Add(ref filesLoaded, LoadZoneData(basePath, zoneData)),
                () => Interlocked.Add(ref filesLoaded, LoadBadgeDefinitions(basePath, badgeDefinitions)),
                () => Interlocked.Add(ref filesLoaded, LoadPlayerStatues(basePath, playerStatues))
            );


            // Atomically swap.
            s_creatureSpellbooks = spellbooks;
            s_dropTables = dropTables;
            s_combatTriggerLists = combatTriggerLists;
            s_globalRegistry = globalRegistry;
            s_npcInventories = npcInventories;
            s_npcSpellInventories = npcSpellInventories;
            s_npcDropTables = npcDropTables;
            s_worldNpcDropTables = worldNpcDropTables;
            s_questTemplates = [.. questTemplatesBag];
            s_questTemplatesByName = questTemplatesByName;
            s_zoneData = zoneData;
            s_treasureCardInventories = treasureCardInventories;
            s_npcSeamstresses = npcSeamstresses;
            s_npcBanks = npcBanks;
            s_badgeDefinitions = badgeDefinitions;
            s_playerStatues = playerStatues;

            Logger.Information(
                "SpiralDB loaded {Files} files: {Spellbooks} spellbooks, {DropTables} drop tables, {NpcInventories} NPC inventories, " +
                "{NpcSpellInventories} NPC spell inventories, {NpcDropTables} NPC drop tables, {TreasureCardInventories} treasure card inventories, " +
                "{QuestTemplates} quest templates, {ZoneData} zone data entries, {Seamstresses} seamstress NPCs, {Badges} badge definitions, {PlayerStatues} player statues, {BankNpcs} bank NPCs, {CombatTriggerLists} combat trigger lists.",
                Logger.Args(
                    filesLoaded,
                    s_creatureSpellbooks.Count,
                    s_dropTables.Count,
                    s_npcInventories.Count,
                    s_npcSpellInventories.Count,
                    s_npcDropTables.Count,
                    s_treasureCardInventories.Count,
                    s_questTemplates.Count,
                    s_zoneData.Count,
                    s_npcSeamstresses.Count,
                    s_badgeDefinitions.Count,
                    s_playerStatues.Count,
                    s_npcBanks.Count,
                    s_combatTriggerLists.Count));
        }
        catch (Exception ex) {
            Logger.Error("SpiralDB could not be loaded. {Exception}", Logger.Args(ex));
            if (!s_rollbackOnFailure) {
                // Clear everything.
                s_creatureSpellbooks.Clear();
                s_dropTables.Clear();
                s_combatTriggerLists.Clear();
                s_globalRegistry = new();
                s_npcInventories.Clear();
                s_npcSpellInventories.Clear();
                s_npcDropTables.Clear();
                s_treasureCardInventories.Clear();
                s_npcSeamstresses.Clear();
                s_npcBanks.Clear();
                s_questTemplates.Clear();
                s_questTemplatesByName.Clear();
                s_zoneData.Clear();
                s_badgeDefinitions.Clear();
                s_playerStatues.Clear();
            }
            // On rollback, the old references are still live — nothing to do.
        }
    }

    private static void SyncRepository(string basePath) {
        if (!Directory.Exists(basePath)) {
            Logger.Information(
                "SpiralDB not found, downloading it from {RemoteUrl} (branch {Branch})...",
                Logger.Args(s_remoteUrl, s_branch));

            var startStopWatch = Stopwatch.GetTimestamp();

            var cloneOptions = new CloneOptions {
                BranchName = s_branch,
                Checkout = true,
                IsBare = false
            };

            cloneOptions.FetchOptions.Depth = 1;
            cloneOptions.FetchOptions.OnTransferProgress = _ =>
                Stopwatch.GetElapsedTime(startStopWatch) < TimeSpan.FromSeconds(s_fetchTimeoutSec);

            try {
                Repository.Clone(s_remoteUrl, basePath, cloneOptions);
            }
            catch (Exception ex) when (Stopwatch.GetElapsedTime(startStopWatch) >= TimeSpan.FromSeconds(s_fetchTimeoutSec)) {
                throw new TimeoutException(
                    $"SpiralDB Git fetch timed out after {s_fetchTimeoutSec} seconds.",
                    ex);
            }

            return;
        }

        if (!s_autoFetch) {
            Logger.Information(
                "SpiralDB auto-fetch disabled. Using existing local data.");

            return;
        }

        Logger.Information(
            "Fetching SpiralDB updates from {RemoteUrl} (branch {Branch})...",
            Logger.Args(s_remoteUrl, s_branch));

        using var repository = new Repository(basePath);
        var remote = repository.Network.Remotes["origin"]
            ?? throw new InvalidOperationException(
                "SpiralDB repository does not have an 'origin' remote.");

        var start = Stopwatch.GetTimestamp();

        var fetchOptions = new FetchOptions {
            Prune = true,
            Depth = 1,
            OnTransferProgress = _ =>
                Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(s_fetchTimeoutSec)
        };

        try {
            Commands.Fetch(
                repository,
                remote.Name,
                new[] { s_branch },
                fetchOptions,
                null);
        }
        catch (Exception ex) when (Stopwatch.GetElapsedTime(start) >= TimeSpan.FromSeconds(s_fetchTimeoutSec)) {
            throw new TimeoutException(
                $"SpiralDB Git fetch timed out after {s_fetchTimeoutSec} seconds.",
                ex);
        }

        var remoteBranch = repository.Branches[$"origin/{s_branch}"]
            ?? throw new InvalidOperationException(
                $"Remote branch 'origin/{s_branch}' does not exist.");

        if (repository.Head.Tip?.Sha == remoteBranch.Tip.Sha) {
            Logger.Information("SpiralDB is already up to date (commit {Commit}).", Logger.Args(remoteBranch.Tip.Sha[..7]));
            return;
        }

        repository.Reset(
            ResetMode.Hard,
            remoteBranch.Tip
        );

        Logger.Information("SpiralDB updated to commit {Commit}.", Logger.Args(remoteBranch.Tip.Sha[..7]));
    }

    public static CreatureSpellbook GetCreatureSpellbook(string deckName)
        => s_creatureSpellbooks.GetValueOrDefault(deckName);

    public static DropTable GetDropTable(string tableName)
        => s_dropTables.GetValueOrDefault(tableName);

    /// <summary>
    /// The cheats of the creatures whose template names this trigger list, or null.
    /// </summary>
    public static CombatTriggerList GetCombatTriggerList(string name)
        => string.IsNullOrEmpty(name) ? null : s_combatTriggerLists.GetValueOrDefault(name);

    public static bool TryGetNpcInventory(ulong templateID, out NPCInventory npcInventory)
        => s_npcInventories.TryGetValue(templateID, out npcInventory);

    public static bool TryGetNpcSpellInventory(ulong templateID, out NPCSpellInventory npcSpellInventory)
        => s_npcSpellInventories.TryGetValue(templateID, out npcSpellInventory);

    public static bool TryGetNpcDropTable(ulong templateID, out NpcDropTable npcDropTable)
        => s_npcDropTables.TryGetValue(templateID, out npcDropTable);

    /// <summary>
    /// A template's drop table entry for one world's zones (its World), if SpiralDB has one.
    /// </summary>
    public static bool TryGetNpcDropTable(ulong templateID, string world, out NpcDropTable npcDropTable) {
        npcDropTable = null;

        return !string.IsNullOrEmpty(world)
            && s_worldNpcDropTables.TryGetValue((templateID, world.ToLowerInvariant()), out npcDropTable);
    }

    public static bool TryGetTreasureCardInventory(ulong templateID, out NpcTreasureCardInventory inventory)
        => s_treasureCardInventories.TryGetValue(templateID, out inventory);

    public static bool TryGetNpcSeamstress(ulong templateID, out NpcSeamstress npcSeamstress)
        => s_npcSeamstresses.TryGetValue(templateID, out npcSeamstress);

    public static bool TryGetNpcBank(ulong templateID, out NpcBank npcBank)
        => s_npcBanks.TryGetValue(templateID, out npcBank);

    public static bool TryGetBadgeDefinition(uint badgeId, out BadgeDefinition badgeDefinition)
        => s_badgeDefinitions.TryGetValue(badgeId, out badgeDefinition);

    public static bool TryGetPlayerStatue(string id, out PlayerStatue statue)
        => s_playerStatues.TryGetValue(id, out statue);

    public static IEnumerable<PlayerStatue> GetPlayerStatuesInZone(string zonePath)
        => s_playerStatues.Values.Where(x => x.Enabled && string.Equals(x.Zone, zonePath, StringComparison.OrdinalIgnoreCase));

    public static QuestTemplate GetQuestByName(string questName)
        => s_questTemplatesByName.GetValueOrDefault(questName);

    public static bool QuestExists(string questName)
        => s_questTemplatesByName.ContainsKey(questName);

    public static WizardZoneData GetZoneData(string zoneName)
        => s_zoneData.GetValueOrDefault(zoneName);

    public static IReadOnlyCollection<WizardZoneData> GetAllZoneData()
        => (IReadOnlyCollection<WizardZoneData>) s_zoneData.Values;

    private static int LoadCreatureSpellbooks(string basePath, ConcurrentDictionary<string, CreatureSpellbook> target) {
        var dir = Path.Combine(basePath, "CreatureSpellbook");
        if (!Directory.Exists(dir)) {
            return 0;
        }

        var files = Directory.GetFiles(dir, "*.json");
        var count = 0;

        Parallel.ForEach(files, file => {
            try {
                using var stream = File.OpenRead(file);
                var spellbook = JsonSerializer.Deserialize<CreatureSpellbook>(stream, s_jsonOptions);

                if (spellbook != null) {
                    target[spellbook.DeckName] = spellbook;
                    Interlocked.Increment(ref count);
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB creature spellbook {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadDropTables(string basePath, ConcurrentDictionary<string, DropTable> target) {
        var dir = Path.Combine(basePath, "DropTables");
        if (!Directory.Exists(dir)) {
            return 0;
        }

        var files = Directory.GetFiles(dir, "*.json");
        var count = 0;

        Parallel.ForEach(files, file => {
            try {
                using var stream = File.OpenRead(file);
                var dropTable = JsonSerializer.Deserialize<DropTable>(stream, s_jsonOptions);
                if (dropTable != null) {
                    target[dropTable.Name] = dropTable;
                    Interlocked.Increment(ref count);
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB drop table {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadCombatTriggerLists(string basePath, ConcurrentDictionary<string, CombatTriggerList> target) {
        var dir = Path.Combine(basePath, "CombatTriggers");
        if (!Directory.Exists(dir)) {
            return 0;
        }

        var count = 0;
        Parallel.ForEach(Directory.GetFiles(dir, "*.json"), file => {
            try {
                using var stream = File.OpenRead(file);
                var list = JsonSerializer.Deserialize<CombatTriggerList>(stream, s_jsonOptions);
                if (list != null && !string.IsNullOrEmpty(list.Name)) {
                    target[list.Name] = list;
                    Interlocked.Increment(ref count);
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB combat trigger list {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadGlobalRegistry(string basePath, GlobalRegistryModel target) {
        var dir = Path.Combine(basePath, "GlobalRegistry");
        if (!Directory.Exists(dir)) {
            return 0;
        }

        var count = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*.json")) {
            try {
                using var stream = File.OpenRead(file);
                var registry = JsonSerializer.Deserialize<GlobalRegistryModel>(stream, s_jsonOptions);
                if (registry != null) {
                    foreach (var kvp in registry.GlobalRegistryValues) {
                        target.GlobalRegistryValues[kvp.Key] = kvp.Value;
                    }
                    count++;
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB global registry {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        }

        return count;
    }

    private static int LoadNpcInventories(string basePath, ConcurrentDictionary<ulong, NPCInventory> target) {
        var dir = Path.Combine(basePath, "NpcInventory");
        if (!Directory.Exists(dir)) {
            return 0;
        }
        var files = Directory.GetFiles(dir, "*.json");
        var count = 0;

        Parallel.ForEach(files, file => {
            try {
                using var stream = File.OpenRead(file);
                var inventory = JsonSerializer.Deserialize<NPCInventory>(stream, s_jsonOptions);
                if (inventory != null) {
                    target[inventory.TemplateID] = inventory;
                    Interlocked.Increment(ref count);
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB NPC inventory {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadNpcSpellInventories(string basePath, ConcurrentDictionary<ulong, NPCSpellInventory> target) {
        var dir = Path.Combine(basePath, "NpcSpellInventory");
        if (!Directory.Exists(dir)) {
            return 0;
        }
        var files = Directory.GetFiles(dir, "*.json");
        var count = 0;

        Parallel.ForEach(files, file => {
            try {
                using var stream = File.OpenRead(file);
                var inventory = JsonSerializer.Deserialize<NPCSpellInventory>(stream, s_jsonOptions);
                if (inventory != null) {
                    target[inventory.TemplateID] = inventory;
                    Interlocked.Increment(ref count);
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB NPC spell inventory {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadNpcDropTables(string basePath, ConcurrentDictionary<ulong, NpcDropTable> target,
        ConcurrentDictionary<(ulong, string), NpcDropTable> worldTarget) {
        var dir = Path.Combine(basePath, "NpcDropTable");
        if (!Directory.Exists(dir)) {
            return 0;
        }
        var files = Directory.GetFiles(dir, "*.json");
        var count = 0;

        Parallel.ForEach(files, file => {
            try {
                using var stream = File.OpenRead(file);
                var dropTable = JsonSerializer.Deserialize<NpcDropTable>(stream, s_jsonOptions);
                if (dropTable is { World: { Length: > 0 } world }) {
                    worldTarget[(dropTable.TemplateID, world.ToLowerInvariant())] = dropTable;
                    Interlocked.Increment(ref count);
                } else if (dropTable != null) {
                    target[dropTable.TemplateID] = dropTable;
                    Interlocked.Increment(ref count);
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB NPC drop table {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadTreasureCardInventories(string basePath, ConcurrentDictionary<ulong, NpcTreasureCardInventory> target) {
        var dir = Path.Combine(basePath, "TreasureCardInventory");
        if (!Directory.Exists(dir)) {
            return 0;
        }
        var files = Directory.GetFiles(dir, "*.json");
        var count = 0;

        Parallel.ForEach(files, file => {
            try {
                using var stream = File.OpenRead(file);
                var inventory = JsonSerializer.Deserialize<NpcTreasureCardInventory>(stream, s_jsonOptions);
                if (inventory != null) {
                    target[inventory.TemplateID] = inventory;
                    Interlocked.Increment(ref count);
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB treasure card inventory {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadNpcSeamstresses(string basePath, ConcurrentDictionary<ulong, NpcSeamstress> target) {
        var dir = Path.Combine(basePath, "NpcSeamstress");
        if (!Directory.Exists(dir)) {
            return 0;
        }
        var files = Directory.GetFiles(dir, "*.json");
        var count = 0;

        Parallel.ForEach(files, file => {
            try {
                using var stream = File.OpenRead(file);
                var seamstress = JsonSerializer.Deserialize<NpcSeamstress>(stream, s_jsonOptions);
                if (seamstress != null) {
                    target[seamstress.TemplateID] = seamstress;
                    Interlocked.Increment(ref count);
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB NPC seamstress {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadNpcBanks(string basePath, ConcurrentDictionary<ulong, NpcBank> target) {
        var dir = Path.Combine(basePath, "NpcBank");
        if (!Directory.Exists(dir)) {
            return 0;
        }
        var files = Directory.GetFiles(dir, "*.json");
        var count = 0;

        Parallel.ForEach(files, file => {
            try {
                using var stream = File.OpenRead(file);
                var bank = JsonSerializer.Deserialize<NpcBank>(stream, s_jsonOptions);
                if (bank != null) {
                    target[bank.TemplateID] = bank;
                    Interlocked.Increment(ref count);
                }
            } catch (Exception e) {
                Logger.Warning("Failed to load NPC bank {0}: {1}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadBadgeDefinitions(string basePath, ConcurrentDictionary<uint, BadgeDefinition> target) {
        var dir = Path.Combine(basePath, "BadgeDefinitions");
        if (!Directory.Exists(dir)) {
            return 0;
        }
        var files = Directory.GetFiles(dir, "*.json");
        var count = 0;

        Parallel.ForEach(files, file => {
            try {
                using var stream = File.OpenRead(file);
                var badge = JsonSerializer.Deserialize<BadgeDefinition>(stream, s_jsonOptions);
                if (badge != null) {
                    if (target.TryAdd(badge.Id, badge)) {
                        Interlocked.Increment(ref count);
                    } else {
                        Logger.Warning("Duplicate badge definition id {Id} in {File} skipped.",
                            Logger.Args(badge.Id, Path.GetFileName(file)));
                    }
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB badge definition {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadPlayerStatues(string basePath, ConcurrentDictionary<string, PlayerStatue> target) {
        var dir = Path.Combine(basePath, "PlayerStatues");
        if (!Directory.Exists(dir)) {
            return 0;
        }
        var files = Directory.GetFiles(dir, "*.json");
        var count = 0;

        Parallel.ForEach(files, file => {
            try {
                using var stream = File.OpenRead(file);
                var statue = JsonSerializer.Deserialize<PlayerStatue>(stream, s_jsonOptions);
                if (statue is null) {
                    return;
                }
                if (!s_statueIdPattern.IsMatch(statue.Id ?? string.Empty)) {
                    Logger.Warning("Player statue in {File} has an invalid id and was skipped.",
                        Logger.Args(Path.GetFileName(file)));

                    return;
                }
                if (!target.TryAdd(statue.Id, statue)) {
                    Logger.Warning("Duplicate player statue id {Id} in {File} skipped.",
                        Logger.Args(statue.Id, Path.GetFileName(file)));

                    return;
                }
                Interlocked.Increment(ref count);
            } catch (Exception e) {
                Logger.Warning("SpiralDB player statue {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadQuestTemplates(string basePath,
                                          ConcurrentBag<QuestTemplate> targetBag,
                                          ConcurrentDictionary<string, QuestTemplate> targetDict) {
        var dir = Path.Combine(basePath, "QuestTemplates");
        if (!Directory.Exists(dir)) {
            return 0;
        }
        var files = Directory.GetFiles(dir, "*.json");
        var count = 0;

        Parallel.ForEach(files, file => {
            try {
                using var stream = File.OpenRead(file);
                var quest = JsonSerializer.Deserialize<QuestTemplate>(stream, s_jsonOptions);
                if (quest != null) {
                    targetBag.Add(quest);
                    targetDict[quest.m_questName] = quest;
                    Interlocked.Increment(ref count);
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB quest template {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(file), e.Message));
            }
        });

        return count;
    }

    private static int LoadZoneData(string basePath, ConcurrentDictionary<string, WizardZoneData> target) {
        var dir = Path.Combine(basePath, "ZoneTransfer");
        if (!Directory.Exists(dir)) {
            return 0;
        }
        // Several files can describe one zone (a file that adds teleports to a zone another file has): their
        // teleports are merged by trigger name. Files named by number (WizardZoneDatas_<number>) are read first, those
        // named by zone (WizardZoneDatas_<zone>) last, so theirs win.
        var files = Directory.GetFiles(dir, "*.json")
            .OrderBy(f => !char.IsDigit(Path.GetFileName(f).Split('_', 2).ElementAtOrDefault(1)?.FirstOrDefault() ?? '0'))
            .ThenBy(f => f, StringComparer.Ordinal)
            .ToArray();
        var loaded = new WizardZoneData[files.Length];
        var count = 0;

        Parallel.For(0, files.Length, i => {
            try {
                using var stream = File.OpenRead(files[i]);
                loaded[i] = JsonSerializer.Deserialize<WizardZoneData>(stream, s_jsonOptions);
                if (loaded[i] != null) {
                    Interlocked.Increment(ref count);
                }
            } catch (Exception e) {
                Logger.Warning("SpiralDB zone data {File} could not be read and was skipped: {Reason}",
                    Logger.Args(Path.GetFileName(files[i]), e.Message));
            }
        });

        foreach (var zone in loaded) {
            if (zone?.ZoneName is null) {
                continue;
            }

            if (!target.TryGetValue(zone.ZoneName, out var existing)) {
                target[zone.ZoneName] = zone;
                continue;
            }

            foreach (var teleport in zone.Teleports ?? []) {
                existing.Teleports.RemoveAll(t => t.TriggerName == teleport.TriggerName);
                existing.Teleports.Add(teleport);
            }
        }

        return count;
    }
}
