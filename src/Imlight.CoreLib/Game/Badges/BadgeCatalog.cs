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
 *
 * ========================================================================
 * BADGE CATALOG
 * ========================================================================
 *
 * PURPOSE:
 * Validated, indexed view of the SpiralDB badge definitions: lookups by id and name, per-filter order and
 * totals, kill counter families and the badges awarded by their requirements.
 *
 * USAGE EXAMPLE:
 * if (BadgeCatalog.Current.TryGet(badgeId, out var definition)) { ... }
 *
 * NOTE:
 * Built once on first use, after SpiralDB.Load() ran at boot. The instance never changes, so any actor may read it.
 * A record with a bad name hash, a repeated Index, no filter or an unknown required badge is skipped with a warning.
 * Badges are earned as the client's badge templates say (SpiralDB carries a copy of them):
 * a badge with mob adjectives counts kills of mobs that have one, toward its target (one kill when it has none);
 * a badge with requirements and no adjectives is awarded once they are met; any other badge is awarded by
 * something else, such as a quest result or another badge's results. The pet hatching badges, which the client counts
 * with a requirement kind Imcodec cannot read, are counted here instead (PETS_HATCHED).
 *
 * TODO:
 *
 * Created by: Jay
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Imcodec.Cryptography;
using Imlight.Common;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.World;

namespace Imlight.CoreLib.Game.Badges;

internal sealed class BadgeCatalog {

    internal const string NO_TITLE_BADGE_NAME = "NoTitle";
    internal static readonly uint s_noTitleId = StringHash.Compute(NO_TITLE_BADGE_NAME);

    /// <summary>
    /// The count event of an egg hatching, toward the "Hatch N pets" badges.
    /// </summary>
    internal const string PETS_HATCHED = "PetsHatched";

    // The "Hatch N pets" badges, counted under PETS_HATCHED, with their targets: the client counts these with a
    // requirement kind Imcodec cannot read, and their records have no target.
    private static readonly Dictionary<string, int> s_petsHatchedTargets = new(StringComparer.Ordinal) {
        ["PetHatching-01"] = 10,
        ["PetHatching-02"] = 50,
        ["PetHatching-03"] = 100,
        ["PetHatching-04"] = 1000,
    };

    private static readonly Lock s_lock = new();

    private readonly Dictionary<uint, BadgeDefinition> _byId = [];
    private readonly Dictionary<uint, uint> _filterIndexById = [];
    private readonly Dictionary<uint, BadgeFilter> _filtersById = [];
    private readonly Dictionary<string, List<BadgeDefinition>> _familiesByCounterKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _counterKeysByAdjective = new(StringComparer.OrdinalIgnoreCase);

    internal bool IsReady { get; private set; }
    internal int Count => Records.Count;
    internal IReadOnlyList<BadgeDefinition> Records { get; private set; } = [];
    internal IReadOnlyList<BadgeFilter> Filters { get; private set; } = [];
    internal IReadOnlyList<BadgeDefinition> RequirementRecords { get; private set; } = [];

    internal sealed record BadgeFilter(uint Id, string Name, int Total, int ExtraCredit);

    internal static BadgeCatalog Current {
        get {
            lock (s_lock) {
                return field ??= Create(BadgeDefinitionCollection.GetAll());
            }
        }
    }

    internal static BadgeCatalog Create(IEnumerable<BadgeDefinition> definitions) {
        var catalog = new BadgeCatalog();
        catalog.Build(definitions);

        return catalog;
    }

    internal static string GetCounterKey(BadgeDefinition definition)
        => PetsHatchedTarget(definition) is not null ? PETS_HATCHED
            : !string.IsNullOrEmpty(definition.RegistryName) ? definition.RegistryName
            : !string.IsNullOrEmpty(definition.ProgressInfo) ? definition.ProgressInfo
            : definition.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>
    /// The count a counted badge needs: its target, or one for a kill badge with none (a boss defeated once).
    /// </summary>
    internal static int GetTarget(BadgeDefinition definition)
        => PetsHatchedTarget(definition) ?? Math.Max(1, definition.Max);

    internal static bool IsKillBadge(BadgeDefinition definition)
        => NonEmpty(definition.Adjectives).Any();

    // The adjectives whose events count toward the badge.
    private static IEnumerable<string> CountedAdjectives(BadgeDefinition definition)
        => PetsHatchedTarget(definition) is not null ? [PETS_HATCHED] : NonEmpty(definition.Adjectives);

    private static IEnumerable<string> NonEmpty(IEnumerable<string> adjectives)
        => adjectives.Where(a => !string.IsNullOrEmpty(a));

    private static int? PetsHatchedTarget(BadgeDefinition definition)
        => definition.Name is { } name && s_petsHatchedTargets.TryGetValue(name, out var target) ? target : null;

    internal static uint GetFilterId(BadgeDefinition definition)
        => StringHash.Compute(definition.Filter);

    internal bool TryGet(uint id, out BadgeDefinition definition)
        => _byId.TryGetValue(id, out definition);

    internal bool TryGetByName(string name, out BadgeDefinition definition) {
        definition = null;

        return !string.IsNullOrEmpty(name) && _byId.TryGetValue(StringHash.Compute(name), out definition);
    }

    internal bool TryGetFilter(uint filterId, out BadgeFilter filter)
        => _filtersById.TryGetValue(filterId, out filter);

    internal uint GetFilterIndex(uint id)
        => _filterIndexById.GetValueOrDefault(id);

    internal IReadOnlyList<BadgeDefinition> GetFamily(string counterKey)
        => _familiesByCounterKey.TryGetValue(counterKey ?? string.Empty, out var family) ? family : [];

    internal IReadOnlyList<string> GetCounterKeysForAdjective(string adjective)
        => _counterKeysByAdjective.TryGetValue(adjective ?? string.Empty, out var keys) ? keys : [];

    internal IReadOnlyList<string> GetCounterKeysForAdjectives(IEnumerable<string> adjectives)
        => [.. (adjectives ?? []).SelectMany(GetCounterKeysForAdjective).Distinct(StringComparer.Ordinal)];

    internal IEnumerable<string> CounterKeys => _familiesByCounterKey.Keys;

    private void Build(IEnumerable<BadgeDefinition> definitions) {
        var accepted = Validate(definitions);
        RemoveUnknownRequirements(accepted);

        Records = [.. accepted.OrderBy(d => d.Index).ThenBy(d => d.Id)];
        foreach (var definition in Records) {
            _byId[definition.Id] = definition;
        }

        BuildFilters();
        BuildCounters();
        // A kill badge's requirements decide whether a kill counts (BadgeService), not whether it is awarded.
        RequirementRecords = [.. Records.Where(d => d.Requirements is not null && (d.AutoAdd || !IsKillBadge(d)))];

        IsReady = Records.Count > 0 && _byId.ContainsKey(s_noTitleId);
        if (IsReady) {
            Logger.Information("Badge catalog: {0} badges, {1} kill counters, {2} awarded by their requirements.",
                Logger.Args(Records.Count, _familiesByCounterKey.Count, RequirementRecords.Count));

            return;
        }

        var noTitleState = _byId.ContainsKey(s_noTitleId) ? "present" : "missing";
        Logger.Error("Badge catalog is not ready: {0} badge definitions and the {1} record is {2}. Badges are not sent.",
            Logger.Args(Records.Count, NO_TITLE_BADGE_NAME, noTitleState));
    }

    private static List<BadgeDefinition> Validate(IEnumerable<BadgeDefinition> definitions) {
        var accepted = new List<BadgeDefinition>();
        var seenIds = new HashSet<uint>();
        var idByIndex = new Dictionary<uint, uint>();

        foreach (var definition in definitions.Where(d => d is not null).OrderBy(d => d.Id)) {
            if (IsValid(definition, seenIds, idByIndex)) {
                accepted.Add(definition);
            }
        }

        return accepted;
    }

    private static bool IsValid(BadgeDefinition definition, HashSet<uint> seenIds, Dictionary<uint, uint> idByIndex) {
        if (definition.Id == 0) {
            Logger.Warning("Badge definition without an id skipped (name {0}).",
                Logger.Args(definition.Name ?? definition.DisplayName));

            return false;
        }

        if (!seenIds.Add(definition.Id)) {
            Logger.Warning("Duplicate badge definition id {0} skipped.",
                Logger.Args(definition.Id));

            return false;
        }

        if (!string.IsNullOrEmpty(definition.Name) && StringHash.Compute(definition.Name) != definition.Id) {
            Logger.Warning("Badge definition {0} skipped: name {1} hashes to {2}.",
                Logger.Args(definition.Id, definition.Name, StringHash.Compute(definition.Name)));

            return false;
        }

        if (string.IsNullOrEmpty(definition.Filter)) {
            Logger.Warning("Badge definition {0} skipped: no filter.",
                Logger.Args(definition.Id));

            return false;
        }

        if (!definition.Dynamic && !idByIndex.TryAdd(definition.Index, definition.Id)) {
            Logger.Warning("Badge definition {0} skipped: index {1} is already used by {2}.",
                Logger.Args(definition.Id, definition.Index, idByIndex[definition.Index]));

            return false;
        }

        return true;
    }

    private static void RemoveUnknownRequirements(List<BadgeDefinition> accepted) {
        // Dropping one record can leave another one requiring it, so repeat until nothing changes.
        bool removed;
        do {
            removed = false;
            var ids = accepted.Select(d => d.Id).ToHashSet();
            foreach (var definition in accepted.ToList()) {
                var unknown = definition.RequiredAutoAddBadges.Where(id => !ids.Contains(id)).ToList();
                if (unknown.Count == 0) {
                    continue;
                }

                Logger.Warning("Badge definition {0} skipped: required auto-add badge {1} is unknown.",
                    Logger.Args(definition.Id, unknown[0]));
                accepted.Remove(definition);
                removed = true;
            }
        } while (removed);
    }

    private void BuildFilters() {
        var filters = new List<BadgeFilter>();
        foreach (var group in Records.GroupBy(GetFilterId)) {
            var inOrder = group.OrderBy(d => d.Index).ThenBy(d => d.Id).ToList();
            for (var rank = 0; rank < inOrder.Count; rank++) {
                _filterIndexById[inOrder[rank].Id] = (uint) rank;
            }

            var filter = new BadgeFilter(group.Key, inOrder[0].Filter, inOrder.Count, inOrder.Count(d => d.ExtraCredit));
            _filtersById[filter.Id] = filter;
            filters.Add(filter);
        }

        Filters = [.. filters.OrderBy(f => f.Id)];
    }

    private void BuildCounters() {
        foreach (var definition in Records) {
            var adjectives = CountedAdjectives(definition).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (definition.Max <= 0 && adjectives.Count == 0) {
                continue;
            }

            var key = GetCounterKey(definition);
            GetOrAdd(_familiesByCounterKey, key).Add(definition);
            foreach (var adjective in adjectives) {
                var keys = GetOrAdd(_counterKeysByAdjective, adjective);
                if (!keys.Contains(key)) {
                    keys.Add(key);
                }
            }
        }

        foreach (var family in _familiesByCounterKey.Values) {
            family.Sort((a, b) => (GetTarget(a), a.Id).CompareTo((GetTarget(b), b.Id)));
        }
    }

    private static List<T> GetOrAdd<T>(Dictionary<string, List<T>> lists, string key) {
        if (!lists.TryGetValue(key, out var list)) {
            list = [];
            lists[key] = list;
        }

        return list;
    }

}
