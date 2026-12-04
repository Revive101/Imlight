/*
 * Imlight
 * Copyright (C) 2026 Revive101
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
 * TIERED SPELLS
 * ========================================================================
 *
 * PURPOSE:
 * The client's spellement data: the tiered spell groups (each a tier one spell and the shard reagent, its spellement,
 * that upgrades it), the group of every tier spell, and what refunding each retired tier gives back.
 *
 * USAGE EXAMPLE:
 * var groups = TieredSpells.Groups;
 * if (TieredSpells.TryGetGroupOf(spellTemplateId, out var index)) { ... }
 *
 * NOTE:
 * A group's index is its place in the client's list of groups, as the client counts it: the visibility lists of
 * MSG_CANSEETIEREDSPELLGROUPS hold one entry per group in that order.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System.Collections.Generic;
using System.Linq;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Spells;

internal sealed class TieredSpells : RootSingleResourceSingleton<TieredSpells>, IMemoryStreamDisposable {

    private const string GROUP_INFO_FILE_NAME = "TieredSpellsGroupInfo.xml";
    private const string RETIRED_FILE_NAME = "TieredSpellsRetired.xml";

    protected override string ResourceName => "TieredSpells.xml";

    private IReadOnlyList<TieredSpellGroup> _groups = [];
    private IReadOnlyList<(int Group, string SpellName)> _tierSpellNames = [];
    private readonly Dictionary<uint, int> _retiredRefunds = [];
    private volatile SpellIndex _spells;
    private readonly System.Threading.Lock _spellsLock = new();

    /// <summary>
    /// The groups' spells by template ID, with each tier's place on its path: built once, then read without a lock.
    /// </summary>
    private sealed record SpellIndex(
        List<HashSet<uint>> SpellIds,
        Dictionary<uint, int> GroupBySpellId,
        uint[] TierOne,
        Dictionary<uint, uint> PreviousTier,
        Dictionary<uint, List<uint>> NextTiers);

    /// <summary>
    /// The tiered spell groups, in the client's order.
    /// </summary>
    internal static IReadOnlyList<TieredSpellGroup> Groups => Instance._groups;

    /// <summary>
    /// The template IDs of a group's spells: its tier one spell and every tier of it.
    /// </summary>
    internal static IReadOnlyCollection<uint> SpellIdsOf(int groupIndex) => Instance.Spells().SpellIds[groupIndex];

    /// <summary>
    /// A group's tier one spell, by template ID (0 when unknown).
    /// </summary>
    internal static uint TierOneOf(int groupIndex) => Instance.Spells().TierOne[groupIndex];

    /// <summary>
    /// The tier before a tier on its path (the one whose next tiers name it), or 0 for a tier one spell.
    /// </summary>
    internal static uint PreviousTierOf(uint spellTemplateId)
        => Instance.Spells().PreviousTier.GetValueOrDefault(spellTemplateId);

    /// <summary>
    /// The next tiers of a tier, by template ID.
    /// </summary>
    internal static IReadOnlyList<uint> NextTiersOf(uint spellTemplateId)
        => Instance.Spells().NextTiers.TryGetValue(spellTemplateId, out var next) ? next : [];

    /// <summary>
    /// What refunding a retired spell gives back, from the client's retired tier data: every spellement spent upgrading to it
    /// from its tier one spell (the multiple paths costs).
    /// </summary>
    internal static bool TryGetRetiredRefund(uint spellTemplateId, out int shards)
        => Instance._retiredRefunds.TryGetValue(spellTemplateId, out shards);

    /// <summary>
    /// The group a spell belongs to, by its template ID.
    /// </summary>
    internal static bool TryGetGroupOf(uint spellTemplateId, out int groupIndex)
        => Instance.Spells().GroupBySpellId.TryGetValue(spellTemplateId, out groupIndex);

    protected override void AfterLoad() {
        var serializer = new BindSerializer();
        if (!serializer.Deserialize(Stream.ToArray(), out TieredSpellConfig config) || config?.m_tieredSpellGroupList is null) {
            Logger.Error("Failed to load TieredSpells.xml; no spellements are known.");

            return;
        }

        _groups = config.m_tieredSpellGroupList;
        var names = _groups.Select((group, i) => (i, (string) group.m_tierOneSpell)).ToList();
        try {
            using var groupInfoStream = RootArchiveLoader.GetFileStream(GROUP_INFO_FILE_NAME);
            if (serializer.Deserialize(groupInfoStream.ToArray(), out TieredSpellGroupInfoList infoList)
                && infoList?.m_tieredSpellGroupInfoList is not null) {
                names.AddRange(infoList.m_tieredSpellGroupInfoList.Select(info =>
                    (info.m_theTieredSpellGroupInfoData?.m_tsGroupIndex ?? -1, (string) info.m_spellName)));
            }
        } catch (System.Exception e) {
            Logger.Error("Failed to load {File}; only tier one spells are known as tiered: {Reason}",
                Logger.Args(GROUP_INFO_FILE_NAME, e.Message));
        }

        try {
            using var retiredStream = RootArchiveLoader.GetFileStream(RETIRED_FILE_NAME);
            if (serializer.Deserialize(retiredStream.ToArray(), out TieredSpellRetired retired) && retired?.m_tieredSpellRetiredList is { } list) {
                foreach (var spell in list) {
                    _retiredRefunds[spell.m_spellID] = spell.m_totalShardsToUpgradeNew > 0
                        ? spell.m_totalShardsToUpgradeNew : spell.m_totalShardsToUpgrade;
                }
            }
        } catch (System.Exception e) {
            Logger.Error("Failed to load {File}; retired spells refund their own tiers' costs: {Reason}",
                Logger.Args(RETIRED_FILE_NAME, e.Message));
        }

        _tierSpellNames = names;
        Logger.Information("Loaded {Groups} tiered spell groups ({Spells} tier spells).",
            Logger.Args(_groups.Count, names.Count));
    }

    /// <summary>
    /// Each group's spells by template ID, found the first time they are asked for: the resources load in no set
    /// order, and the spells' template IDs are known only once SpellFactory has loaded. An empty result (asked too
    /// soon) is not kept, so a later call builds it again.
    /// </summary>
    private SpellIndex Spells() {
        if (_spells is { } built) {
            return built;
        }

        lock (_spellsLock) {
            if (_spells is { } other) {
                return other;
            }

            var spellIds = _groups.Select(_ => new HashSet<uint>()).ToList();
            var groupBySpellId = new Dictionary<uint, int>();
            foreach (var (group, name) in _tierSpellNames) {
                var templateId = SpellFactory.GetTemplateIdByName(name);
                if (templateId != 0 && group >= 0 && group < spellIds.Count && spellIds[group].Add(templateId)) {
                    groupBySpellId.TryAdd(templateId, group);
                }
            }

            var previous = new Dictionary<uint, uint>();
            var next = new Dictionary<uint, List<uint>>();
            foreach (var id in groupBySpellId.Keys) {
                if (CoreObjectFactory.GetCoreTemplate(id) is not TieredSpellTemplate tier) {
                    continue;
                }

                var nextIds = (tier.m_nextTierSpells ?? []).Select(n => SpellFactory.GetTemplateIdByName(n)).Where(n => n != 0).ToList();
                next[id] = nextIds;
                foreach (var nextId in nextIds) {
                    previous.TryAdd(nextId, id);
                }
            }

            var index = new SpellIndex(spellIds, groupBySpellId,
                [.. _groups.Select(group => SpellFactory.GetTemplateIdByName(group.m_tierOneSpell))], previous, next);
            if (groupBySpellId.Count == 0) {
                Logger.Warning("No tiered spell matched a loaded spell; spellements are not ready yet.");

                return index;
            }

            _spells = index;

            return index;
        }
    }

    // The groups are kept: only the file's bytes go.
    public void DisposeStream()
        => Stream.Dispose();

}
