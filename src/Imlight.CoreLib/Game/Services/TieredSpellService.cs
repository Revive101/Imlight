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
 * ========================================================================
 * TIERED SPELL SERVICE
 * ========================================================================
 *
 * PURPOSE:
 * Spellements: answers the client's MSG_CANSEETIEREDSPELLGROUPS with which tiered spell groups the wizard sees and
 * which of them can be upgraded, so the spellbook shows its Spellwrighting tab and the groups; upgrades a spell
 * to a next tier (MSG_TIEREDSPELLUPGRADE), paying its spellements; refunds a retired tier's spellements
 * (MSG_TIEREDSPELLREFUND, and MSG_TIEREDSPELLREFUNDFORMP for a list of them); answers the multiple paths one-time
 * reset (MSG_TIEREDSPELLDOPREPFORMP); and gives the client its lists of tiered spells done prep for multiple paths
 * and marked as untrained.
 *
 * USAGE EXAMPLE:
 * Nothing to call: the client asks whenever its spells change, and opening the deck window asks too.
 *
 * NOTE:
 * The reply's Visibility is a serialized TieredSpellGroupVisibility, three lists of one entry per group in
 * TieredSpells.xml's order (ClientTieredSpellManager::MSG_CanSeeTieredSpellGroups reads them so):
 *   m_visibilityList            1 for a group the wizard has a spell of. Any 1 shows the deck window's button.
 *   m_canUpgradeList            -1 for a group that can be upgraded now: the client raises "ready for an upgrade"
 *                               only for -1. Otherwise 0.
 *   m_doPrepTieredSpellForMPList  0 for every group: no spell has an old (pre multiple paths) upgrade to reset.
 * A group can be upgraded when a spell of it the wizard knows has a next tier the wizard lacks, whose shard cost
 * (m_newShardCost, else m_shardCost) the wizard's spellements of the group cover.
 *
 * An upgrade (the client sends the group and the chosen tier, any later tier of a path: tiers may be skipped) is made
 * from the highest tier the wizard knows on that path, or from the tier one spell. It costs every tier from just
 * after that one up to the chosen tier (Snow Serpent from its tier one spell: 50 to tier 2, 150 to tier 3, 300 to
 * tier 4, 500 to tier 5), as the client shows it. As on retail, the new tier replaces the spell it is made from, in
 * the spellbook and in every deck: the first upgrade replaces the tier one spell. A path started after that one is
 * upgraded from the tier one spell, which is gone by then: its tier is only added to the spellbook (where the client
 * then shows the spell's paths behind one card) and that path goes on by the same rule. The client's SpellID is not
 * used: for such a path it names no spell (0).
 * The reply's FailedRequirementIndex is the first unmet requirement of the new tier, else -1.
 *
 * A refund of a retired tier takes away the retired tiers known along its path and returns what upgrading to each
 * cost from the tier one spell (TieredSpellsRetired.xml: Spectral Blast - T05 - C gives back 500), at the group's
 * return rate; a one-time reset takes away every tier above the tier one spell and returns them all. Deck
 * copies of a tier taken away become the spell the client names (the tier one spell for a reset). The client names refunded spells by template ID (TSIdsToRefundList for a list). No upgrade leads to a
 * retired tier, and no wizard here has upgrades from before multiple paths, so the done-prep and untrained lists are
 * empty and a one-time reset is only needed to keep or revert a spell the client asks about.
 *
 * TODO:
 * The legacy gold reset (its window has no request message: resets ended with multiple paths). The meaning of a non -1
 * m_canUpgradeList entry (a failed requirement's index?) and of m_doPrepTieredSpellForMPList are unconfirmed.
 *
 * Version: KALI 1.0
 * Last Updated: 11/23/2026
 */

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.Cryptography;
using Imcodec.IO;
using Imcodec.MessageLayer;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.Requirements;
using Imlight.CoreLib.Game.Requirements.Contexts;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Services;

internal class TieredSpellService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const int CAN_UPGRADE = -1;
    private const int CANNOT_UPGRADE = 0;
    private const uint VISIBILITY_SERIALIZATION_FLAGS = 4;
    private const int NO_FAILED_REQUIREMENT = -1;

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new TieredSpellService(parentActor));

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_CANSEETIEREDSPELLGROUPS))]
    private void ReceiveCanSeeTieredSpellGroups(WIZARD2_53_PROTOCOL.MSG_CANSEETIEREDSPELLGROUPS message) {
        var wizard = GetActiveWizard();
        if (wizard is null) {
            return;
        }

        SendVisibility(wizard, message.CheckTieredSpellNotifications, message.ShardType);
    }

    /// <summary>
    /// Sends the wizard's tiered spell group visibility. With checkNotifications set the client redraws an open
    /// Spellwrighting groups window (RefreshTieredSpellGroups) and checks the shard type's group for an upgrade it
    /// can now make (its "ready for an upgrade" prompt).
    /// </summary>
    private void SendVisibility(Wizard wizard, byte checkNotifications, ulong shardType) {
        var visibility = BuildVisibility(wizard);
        if (!new ObjectSerializer(Versionable: false).Serialize(visibility, VISIBILITY_SERIALIZATION_FLAGS, out var serialized)) {
            Logger.Error("Failed to serialize the tiered spell group visibility.");

            return;
        }

        Reply(new WIZARD2_53_PROTOCOL.MSG_CANSEETIEREDSPELLGROUPS {
            Visibility = serialized,
            CheckTieredSpellNotifications = checkNotifications,
            ShardType = shardType,
        });
    }

    /// <summary>
    /// Redraws the client's Spellwrighting windows after a change to a group's spells or spellements. The shard type is
    /// none: the client redraws for any, and checks only the named shard type's group for an upgrade it can make,
    /// which would show its "ready for an upgrade" prompt right after the wizard's own upgrade or refund.
    /// </summary>
    private void RefreshWindows(Wizard wizard)
        => SendVisibility(wizard, 1, 0);

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_TIEREDSPELLUPGRADE))]
    private void ReceiveTieredSpellUpgrade(WIZARD2_53_PROTOCOL.MSG_TIEREDSPELLUPGRADE message) {
        var wizard = GetActiveWizard();
        if (wizard is null) {
            return;
        }

        var failedRequirement = NO_FAILED_REQUIREMENT;
        var upgraded = TryUpgrade(wizard, message, ref failedRequirement);
        Reply(new WIZARD2_53_PROTOCOL.MSG_TIEREDSPELLUPGRADERESP {
            Success = (byte) (upgraded ? 1 : 0),
            FailedRequirementIndex = failedRequirement,
        });
        if (upgraded) {
            RefreshWindows(wizard);
        }
    }

    private bool TryUpgrade(Wizard wizard, WIZARD2_53_PROTOCOL.MSG_TIEREDSPELLUPGRADE message, ref int failedRequirement) {
        var groupIndex = (int) message.TieredSpellGroup;
        var newId = SpellTemplateId(message.SpellIDNew);

        // The path from the chosen tier back to the tier one spell; the upgrade is made from the highest tier of it the
        // wizard knows, else from the tier one spell (known, or replaced by another path's first upgrade).
        var path = groupIndex >= 0 && groupIndex < TieredSpells.Groups.Count ? PathTo(groupIndex, newId) : [];
        var sourceIndex = path.FindIndex(1, id => wizard.SpellbookBehavior.HasSpell(id));
        if (sourceIndex < 0) {
            sourceIndex = path.Count - 1;
        }

        var oldId = path.Count > 1 ? path[sourceIndex] : 0;

        if (groupIndex < 0 || groupIndex >= TieredSpells.Groups.Count || path.Count < 2
            || !TieredSpells.TryGetGroupOf(newId, out var newGroup) || newGroup != groupIndex
            || !KnowsUpgradeSource(wizard, oldId, groupIndex) || wizard.SpellbookBehavior.HasSpell(newId)
            || CoreObjectFactory.GetCoreTemplate(newId) is not TieredSpellTemplate { m_retired: false } newSpell) {
            Logger.Warning("{Wizard} asked for a tiered spell upgrade that is not open to them: {Old} to {New} in group {Group} "
                + "(the client sent {SentOld} to {SentNew}).",
                Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), oldId, newId, groupIndex, message.SpellID, message.SpellIDNew));

            return false;
        }

        failedRequirement = FirstUnmetRequirement(wizard, newSpell.m_requirements);
        if (failedRequirement != NO_FAILED_REQUIREMENT) {
            return false;
        }

        // Every tier from just after the one upgraded from up to the chosen tier.
        var cost = path.Take(sourceIndex).Sum(id => CoreObjectFactory.GetCoreTemplate(id) is TieredSpellTemplate tier ? TierCost(tier) : 0);
        if (!PayShards(wizard, (ulong) TieredSpells.Groups[groupIndex].m_shardType, cost)) {
            return false;
        }

        if (SpellTeacher.TryTeach(SessionActor.ActorRef, wizard, newId) == SpellTeachResult.Failed) {
            Logger.Error("{Wizard} paid for tier {New} but could not learn it.", Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), newId));

            return false;
        }

        // The new tier takes the old spell's place; a tier 2 on another path (its tier one spell already replaced)
        // is only added.
        if (wizard.SpellbookBehavior.HasSpell(oldId)) {
            ReplaceInDecks(wizard, oldId, newId);
            if (wizard.UnlearnSpell(oldId)) {
                SendToSocket(new WIZARD_12_PROTOCOL.MSG_REMOVESPELLFROMBOOK { SpellID = (int) oldId });
            }
        }

        return true;
    }

    /// <summary>
    /// True when the wizard can upgrade from this spell: they know it, or it is the group's tier one spell, which the
    /// first tier 2 replaced, and they know a spell of the group.
    /// </summary>
    private static bool KnowsUpgradeSource(Wizard wizard, uint oldId, int groupIndex)
        => wizard.SpellbookBehavior.HasSpell(oldId)
        || oldId == TierOneOf(oldId) && TieredSpells.SpellIdsOf(groupIndex).Any(wizard.SpellbookBehavior.HasSpell);

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_TIEREDSPELLREFUND))]
    private void ReceiveTieredSpellRefund(WIZARD2_53_PROTOCOL.MSG_TIEREDSPELLREFUND message) {
        var wizard = GetActiveWizard();
        if (wizard is null) {
            return;
        }

        var revertTo = SpellTemplateId(message.SpellIDOld);
        var refunded = TryRefund(wizard, SpellTemplateId(message.SpellID), revertTo, retiredOnly: true);
        Reply(new WIZARD2_53_PROTOCOL.MSG_TIEREDSPELLREFUNDRESP {
            Success = (byte) (refunded ? 1 : 0),
            FailedRequirementIndex = NO_FAILED_REQUIREMENT,
        });
        if (refunded) {
            RefreshWindows(wizard);
        }
    }

    [MessageHandler(typeof(WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLREFUNDFORMP))]
    private void ReceiveTieredSpellRefundForMultiplePaths(WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLREFUNDFORMP message) {
        var wizard = GetActiveWizard();
        if (wizard is null) {
            return;
        }

        var refunded = false;
        var revertTo = SpellTemplateId(message.SpellID);
        if (new ObjectSerializer(Versionable: false).Deserialize<TSIdsToRefundList>(message.SpellIDsToRefund, 7, out var list)
            && list?.m_spellIDList is { Count: > 0 } ids) {
            refunded = ids.Select(SpellTemplateId).Distinct().ToList()
                .Aggregate(true, (ok, id) => TryRefund(wizard, id, revertTo, retiredOnly: true) && ok);
        } else {
            Logger.Warning("A tiered spell refund list from the client could not be read, so nothing was refunded.");
        }

        Reply(new WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLREFUNDFORMPRESP { Success = (byte) (refunded ? 1 : 0) });
        if (refunded) {
            RefreshWindows(wizard);
        }
    }

    [MessageHandler(typeof(WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLDOPREPFORMP))]
    private void ReceiveTieredSpellDoPrepForMultiplePaths(WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLDOPREPFORMP message) {
        var wizard = GetActiveWizard();
        if (wizard is null) {
            return;
        }

        // Keep: the upgrades stay as they are. Reset: refund the spellements and go back to the tier one spell.
        var current = SpellTemplateId(message.SpellID);
        var done = message.KeepProgression != 0
            || TryRefund(wizard, current, TierOneOf(current), retiredOnly: false);
        Reply(new WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLDOPREPFORMPRESP { Success = (byte) (done ? 1 : 0) });
        if (done) {
            RefreshWindows(wizard);
        }
    }

    [MessageHandler(typeof(WIZARD3_56_PROTOCOL.MSG_REQUESTTSDONEPREPFORMP))]
    private void ReceiveRequestDonePrepForMultiplePaths(WIZARD3_56_PROTOCOL.MSG_REQUESTTSDONEPREPFORMP message)
        => SendSpellIdList(new TSDonePrepForMPList { m_spellIDList = [] },
            data => new WIZARD3_56_PROTOCOL.MSG_UPDATETSDONEPREPFORMP { Data = data });

    [MessageHandler(typeof(WIZARD3_56_PROTOCOL.MSG_REQUESTTSMARKEDASUNTRAINED))]
    private void ReceiveRequestMarkedAsUntrained(WIZARD3_56_PROTOCOL.MSG_REQUESTTSMARKEDASUNTRAINED message)
        => SendSpellIdList(new TSMarkedAsUntrainedList { m_spellIDList = [] },
            data => new WIZARD3_56_PROTOCOL.MSG_UPDATETSMARKEDASUNTRAINED { Data = data });

    private void SendSpellIdList(PropertyClass list, System.Func<ByteString, IMessage> message) {
        if (new ObjectSerializer(Versionable: false).Serialize(list, VISIBILITY_SERIALIZATION_FLAGS, out var data)) {
            SendToSocket(message(data));
        }
    }

    /// <summary>
    /// Takes tiers of a spell's group away and returns their spellements: the retired tiers known along the spell's
    /// path (a refund), or every known tier but the tier one spell (a one-time reset). Deck copies of the tiers taken
    /// away become the spell to revert to, which the wizard is taught if they lack it.
    /// </summary>
    private bool TryRefund(Wizard wizard, uint spellId, uint revertTo, bool retiredOnly) {
        if (spellId == 0 || !wizard.SpellbookBehavior.HasSpell(spellId)
            || !TieredSpells.TryGetGroupOf(spellId, out var group)
            || !TieredSpells.TryGetGroupOf(revertTo, out var revertGroup) || revertGroup != group) {
            Logger.Warning("{Wizard} asked for a tiered spell refund that is not open to them: {Spell} back to {Revert}.",
                Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), spellId, revertTo));

            return false;
        }

        var tierOne = TierOneOf(spellId);
        var taken = (retiredOnly ? PathTo(group, spellId) : TieredSpells.SpellIdsOf(group))
            .Where(id => id != tierOne && id != revertTo && wizard.SpellbookBehavior.HasSpell(id))
            .Select(id => (Id: id, Tier: CoreObjectFactory.GetCoreTemplate(id) as TieredSpellTemplate))
            .Where(t => t.Tier is not null && (!retiredOnly || t.Tier.m_retired))
            .ToList();
        if (taken.Count == 0) {
            return false;
        }

        if (!wizard.SpellbookBehavior.HasSpell(revertTo)
            && SpellTeacher.TryTeach(SessionActor.ActorRef, wizard, revertTo) == SpellTeachResult.Failed) {
            return false;
        }

        var spent = 0;
        foreach (var (id, tier) in taken) {
            ReplaceInDecks(wizard, id, revertTo);
            if (wizard.UnlearnSpell(id)) {
                SendToSocket(new WIZARD_12_PROTOCOL.MSG_REMOVESPELLFROMBOOK { SpellID = (int) id });
                // A retired tier refunds its whole path's cost, as the client's TieredSpellsRetired.xml gives it.
                spent += TieredSpells.TryGetRetiredRefund(id, out var whole) && retiredOnly ? whole : TierCost(tier);
            }
        }

        var groupInfo = TieredSpells.Groups[group];
        var refund = spent * (int) groupInfo.m_returnRate / 100;
        if (refund > 0) {
            LootGranter.GrantReagent(SessionActor.ActorRef, wizard, (ulong) groupInfo.m_shardType, refund);
        }

        return true;
    }

    /// <summary>
    /// A tier and the tiers before it on its path, back to the tier one spell: each tier is the one whose next tiers
    /// name the tier after it.
    /// </summary>
    private static List<uint> PathTo(int group, uint spellId) {
        var previous = new Dictionary<string, uint>();
        foreach (var id in TieredSpells.SpellIdsOf(group)) {
            if (CoreObjectFactory.GetCoreTemplate(id) is TieredSpellTemplate tier) {
                foreach (var next in tier.m_nextTierSpells ?? []) {
                    previous.TryAdd(next, id);
                }
            }
        }

        var path = new List<uint>();
        for (var id = spellId; id != 0 && path.Count < 16; ) {
            path.Add(id);
            string name = (CoreObjectFactory.GetCoreTemplate(id) as SpellTemplate)?.m_name;
            id = name is null ? 0 : previous.GetValueOrDefault(name);
        }

        return path;
    }

    private static uint TierOneOf(uint spellId)
        => TieredSpells.TryGetGroupOf(spellId, out var group)
            ? SpellFactory.GetTemplateIdByHash(StringHash.Compute(TieredSpells.Groups[group].m_tierOneSpell))
            : 0;

    private static int TierCost(TieredSpellTemplate tier)
        => tier.m_newShardCost > 0 ? tier.m_newShardCost : tier.m_shardCost;

    /// <summary>
    /// A spell the client names, as its template ID: it may send the template ID or the hash of the spell's name.
    /// </summary>
    private static uint SpellTemplateId(uint sent)
        => CoreObjectFactory.GetCoreTemplate(sent) is SpellTemplate ? sent : SpellFactory.GetTemplateIdByHash(sent);

    private int FirstUnmetRequirement(Wizard wizard, RequirementList requirements) {
        var list = requirements?.m_requirements ?? [];
        for (var i = 0; i < list.Count; i++) {
            if (!RequirementDispatcher.EvaluateIndividualRequirement(list[i],
                    new GenericRequirementContext(requirements, SessionActor.ActorRef, GetActiveGameObject(), wizard, SessionActor.GetZoneActor()))) {
                return i;
            }
        }

        return NO_FAILED_REQUIREMENT;
    }

    private bool PayShards(Wizard wizard, ulong shardTemplateId, int cost) {
        var reagent = wizard.AlchemyBehavior.GetReagent(shardTemplateId);
        if (reagent is null || reagent.m_quantity < cost) {
            return false;
        }

        var globalId = reagent.m_globalID;
        ClientReagentItem left = reagent;
        for (var i = 0; i < cost; i++) {
            if (!wizard.RemoveReagent(globalId, out left)) {
                return false;
            }
        }

        if (left.m_quantity > 0) {
            SendToSocket(new WIZARD_12_PROTOCOL.MSG_REAGENTUPDATE {
                GlobalID = wizard.GameObjectID, ItemID = globalId, Quantity = left.m_quantity,
            });
        } else {
            SendToSocket(new WIZARD_12_PROTOCOL.MSG_REAGENTREMOVE { GlobalID = wizard.GameObjectID, ItemID = globalId });
        }

        return true;
    }

    /// <summary>
    /// Every deck's copies of the old spell become the new tier, in the deck equipped and the decks in the backpack.
    /// </summary>
    private void ReplaceInDecks(Wizard wizard, uint oldId, uint newId) {
        var decks = wizard.InventoryBehavior.Items.Concat(wizard.EquipmentBehavior.EquippedItems).ToList();
        foreach (var deck in decks) {
            if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(deck, out var behavior)) {
                continue;
            }

            var copies = behavior.m_spellList?.Where(s => s.m_templateID == oldId).Sum(s => (int) s.m_quantity) ?? 0;
            for (var i = 0; i < copies; i++) {
                if (wizard.RemoveSpellFromDeck(oldId, deck.m_globalID)) {
                    SendToSocket(new WIZARD_12_PROTOCOL.MSG_REMOVESPELLFROMDECK { SpellID = (int) oldId, DeckID = deck.m_globalID, Success = 1 });
                }

                if (wizard.AddSpellToDeck(newId, deck.m_globalID)) {
                    SendToSocket(new WIZARD_12_PROTOCOL.MSG_ADDSPELLTODECK { SpellID = (int) newId, DeckID = deck.m_globalID, Success = 1 });
                }
            }
        }
    }

    /// <summary>
    /// Sends a reply through the session, after the messages already queued there: a taught spell and granted
    /// spellements go that way, and the client refreshes its Spellwrighting windows on the replies (the tier window on
    /// an upgrade or refund reply, the groups window on the visibility reply), so it must see them first.
    /// </summary>
    private void Reply(IMessage reply)
        => SessionActor.ActorRef.Tell(reply);

    private static TieredSpellGroupVisibility BuildVisibility(Wizard wizard) {
        var groups = TieredSpells.Groups;
        var visible = new List<byte>(groups.Count);
        var canUpgrade = new List<int>(groups.Count);
        for (var i = 0; i < groups.Count; i++) {
            var known = TieredSpells.SpellIdsOf(i).Where(wizard.SpellbookBehavior.HasSpell).ToList();
            visible.Add((byte) (known.Count > 0 ? 1 : 0));

            // The tier one spell is a source too, once replaced: another path's tier 2 is upgraded from it.
            var sources = known.Count > 0 ? known.Append(TierOneOf(known[0])).Distinct().ToList() : known;
            canUpgrade.Add(known.Count > 0 && CanUpgrade(wizard, groups[i], sources) ? CAN_UPGRADE : CANNOT_UPGRADE);
        }

        return new TieredSpellGroupVisibility {
            m_visibilityList = visible,
            m_canUpgradeList = canUpgrade,
            m_doPrepTieredSpellForMPList = [.. Enumerable.Repeat((byte) 0, groups.Count)],
        };
    }

    /// <summary>
    /// True when a known spell of the group has a next tier the wizard lacks that its spellements pay for.
    /// </summary>
    private static bool CanUpgrade(Wizard wizard, TieredSpellGroup group, List<uint> knownSpellIds) {
        var shards = wizard.AlchemyBehavior.GetReagent((ulong) group.m_shardType)?.m_quantity ?? 0;
        if (shards <= 0) {
            return false;
        }

        foreach (var spellId in knownSpellIds) {
            if (CoreObjectFactory.GetCoreTemplate(spellId) is not TieredSpellTemplate spell) {
                continue;
            }

            foreach (var nextName in spell.m_nextTierSpells ?? []) {
                var nextId = SpellFactory.GetTemplateIdByHash(StringHash.Compute(nextName));
                if (nextId == 0 || wizard.SpellbookBehavior.HasSpell(nextId)
                    || CoreObjectFactory.GetCoreTemplate(nextId) is not TieredSpellTemplate next) {
                    continue;
                }

                var cost = next.m_newShardCost > 0 ? next.m_newShardCost : next.m_shardCost;
                if (shards >= cost) {
                    return true;
                }
            }
        }

        return false;
    }

}
