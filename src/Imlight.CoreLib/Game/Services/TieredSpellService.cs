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
 * the client's order of groups (TieredSpells), as the client reads them:
 *   m_visibilityList            1 for a group the wizard has a spell of. Any 1 shows the deck window's button.
 *   m_canUpgradeList            -1 for a group that can be upgraded now: the client raises "ready for an upgrade"
 *                               only for -1. Otherwise 0.
 *   m_doPrepTieredSpellForMPList  0 for every group: no spell has an old (pre multiple paths) upgrade to reset.
 * A group can be upgraded when a spell of it the wizard knows has a next tier the wizard lacks, whose shard cost
 * (m_newShardCost, else m_shardCost) the wizard's spellements of the group cover.
 *
 * An upgrade (the client sends the group and the chosen tier, any later tier of a path: tiers may be skipped) is made
 * from the highest tier the wizard knows on that path, or from the tier one spell. It costs every tier from just
 * after that one up to the chosen tier (a tier one spell to tier 5, say: the costs of tiers 2, 3, 4 and 5), as the
 * client shows it. As on retail, the new tier replaces the spell it is made from, in
 * the spellbook and in every deck: the first upgrade replaces the tier one spell. A path started after that one is
 * upgraded from the tier one spell, which is gone by then: its tier is only added to the spellbook (where the client
 * then shows the spell's paths behind one card) and that path goes on by the same rule. The client's SpellID is not
 * used: for such a path it names no spell (0).
 * The reply's FailedRequirementIndex is the first unmet requirement of the new tier, else -1.
 *
 * A refund of a retired tier takes away the retired tiers known along its path and returns what upgrading to each
 * cost from the tier one spell (the client's retired tier data), at the group's return rate; a one-time reset takes
 * away every tier above the tier one spell and returns them all. Deck copies of a tier taken away become the spell
 * the client names (the tier one spell for a reset). The client names refunded spells by template ID
 * (TSIdsToRefundList for a list). No upgrade leads to a retired tier, and no wizard here has upgrades from before multiple paths, so the done-prep and untrained lists are
 * empty and a one-time reset is only needed to keep or revert a spell the client asks about.
 *
 * TODO:
 * The legacy gold reset (its window has no request message: resets ended with multiple paths). The meaning of a non -1
 * m_canUpgradeList entry (a failed requirement's index?) and of m_doPrepTieredSpellForMPList are unconfirmed.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.IO;
using Imcodec.MessageLayer;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Bank;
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
    private const int NO_FAILED_REQUIREMENT = -1;
    private const int MAX_PATH_LENGTH = 16;

    // The property flags the client serializes and reads these objects with.
    private const uint SERIALIZATION_FLAGS = 4;
    private const uint CLIENT_REFUND_LIST_FLAGS = 7;

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new TieredSpellService(parentActor));

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_CANSEETIEREDSPELLGROUPS))]
    private void ReceiveCanSeeTieredSpellGroups(WIZARD2_53_PROTOCOL.MSG_CANSEETIEREDSPELLGROUPS message) {
        if (GetActiveWizard() is { } wizard) {
            SendVisibility(wizard, message.CheckTieredSpellNotifications, message.ShardType);
        }
    }

    /// <summary>
    /// Sends the wizard's tiered spell group visibility. With checkNotifications set the client redraws an open
    /// Spellwrighting groups window (RefreshTieredSpellGroups) and checks the shard type's group for an upgrade it
    /// can now make (its "ready for an upgrade" prompt).
    /// </summary>
    private void SendVisibility(Wizard wizard, byte checkNotifications, ulong shardType) {
        if (!new ObjectSerializer(Versionable: false).Serialize(BuildVisibility(wizard), SERIALIZATION_FLAGS, out var serialized)) {
            Logger.Error("Failed to serialize the tiered spell group visibility.");

            return;
        }

        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_CANSEETIEREDSPELLGROUPS {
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
        if (GetActiveWizard() is not { } wizard) {
            return;
        }

        var failedRequirement = NO_FAILED_REQUIREMENT;
        var upgraded = TryUpgrade(wizard, message, ref failedRequirement);
        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_TIEREDSPELLUPGRADERESP {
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
        var path = PathTo(newId);
        var sourceIndex = path.FindIndex(1, wizard.SpellbookBehavior.HasSpell);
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
            RetireSpell(wizard, oldId, newId);
        }

        return true;
    }

    /// <summary>
    /// True when the wizard can upgrade from this spell: they know it, or it is the group's tier one spell, which the
    /// first tier 2 replaced, and they know a spell of the group.
    /// </summary>
    private static bool KnowsUpgradeSource(Wizard wizard, uint oldId, int groupIndex)
        => wizard.SpellbookBehavior.HasSpell(oldId)
        || oldId == TieredSpells.TierOneOf(groupIndex) && TieredSpells.SpellIdsOf(groupIndex).Any(wizard.SpellbookBehavior.HasSpell);

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_TIEREDSPELLREFUND))]
    private void ReceiveTieredSpellRefund(WIZARD2_53_PROTOCOL.MSG_TIEREDSPELLREFUND message) {
        if (GetActiveWizard() is not { } wizard) {
            return;
        }

        var refunded = TryRefund(wizard, SpellTemplateId(message.SpellID), SpellTemplateId(message.SpellIDOld), retiredOnly: true);
        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_TIEREDSPELLREFUNDRESP {
            Success = (byte) (refunded ? 1 : 0),
            FailedRequirementIndex = NO_FAILED_REQUIREMENT,
        });
        if (refunded) {
            RefreshWindows(wizard);
        }
    }

    [MessageHandler(typeof(WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLREFUNDFORMP))]
    private void ReceiveTieredSpellRefundForMultiplePaths(WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLREFUNDFORMP message) {
        if (GetActiveWizard() is not { } wizard) {
            return;
        }

        var refunded = false;
        var revertTo = SpellTemplateId(message.SpellID);
        if (new ObjectSerializer(Versionable: false).Deserialize<TSIdsToRefundList>(message.SpellIDsToRefund, CLIENT_REFUND_LIST_FLAGS, out var list)
            && list?.m_spellIDList is { Count: > 0 } ids) {
            refunded = ids.Select(SpellTemplateId).Distinct().ToList()
                .Aggregate(true, (ok, id) => TryRefund(wizard, id, revertTo, retiredOnly: true) && ok);
        } else {
            Logger.Warning("A tiered spell refund list from the client could not be read, so nothing was refunded.");
        }

        SendToSocket(new WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLREFUNDFORMPRESP { Success = (byte) (refunded ? 1 : 0) });
        if (refunded) {
            RefreshWindows(wizard);
        }
    }

    [MessageHandler(typeof(WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLDOPREPFORMP))]
    private void ReceiveTieredSpellDoPrepForMultiplePaths(WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLDOPREPFORMP message) {
        if (GetActiveWizard() is not { } wizard) {
            return;
        }

        // Keep: the upgrades stay as they are. Reset: refund the spellements and go back to the tier one spell.
        var current = SpellTemplateId(message.SpellID);
        var done = message.KeepProgression != 0
            || TryRefund(wizard, current, TierOneOf(current), retiredOnly: false);
        SendToSocket(new WIZARD3_56_PROTOCOL.MSG_TIEREDSPELLDOPREPFORMPRESP { Success = (byte) (done ? 1 : 0) });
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
        if (new ObjectSerializer(Versionable: false).Serialize(list, SERIALIZATION_FLAGS, out var data)) {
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

        var tierOne = TieredSpells.TierOneOf(group);
        var taken = (retiredOnly ? PathTo(spellId) : TieredSpells.SpellIdsOf(group))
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
            if (RetireSpell(wizard, id, revertTo)) {
                // A retired tier refunds its whole path's cost, as the client's retired tier data gives it.
                spent += retiredOnly && TieredSpells.TryGetRetiredRefund(id, out var whole) ? whole : TierCost(tier);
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
    /// A spell gives way to another: its deck copies become the other spell, and it leaves the spellbook.
    /// </summary>
    /// <returns>True when the spell was unlearned.</returns>
    private bool RetireSpell(Wizard wizard, uint spellId, uint replacementId) {
        ReplaceInDecks(wizard, spellId, replacementId);
        if (!wizard.UnlearnSpell(spellId)) {
            return false;
        }

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_REMOVESPELLFROMBOOK { SpellID = (int) spellId });

        return true;
    }

    /// <summary>
    /// A tier and the tiers before it on its path, back to the tier one spell.
    /// </summary>
    private static List<uint> PathTo(uint spellId) {
        var path = new List<uint>();
        for (var id = spellId; id != 0 && path.Count < MAX_PATH_LENGTH; id = TieredSpells.PreviousTierOf(id)) {
            path.Add(id);
        }

        return path;
    }

    private static uint TierOneOf(uint spellId)
        => TieredSpells.TryGetGroupOf(spellId, out var group) ? TieredSpells.TierOneOf(group) : 0;

    private static int TierCost(TieredSpellTemplate tier)
        => tier.m_newShardCost > 0 ? tier.m_newShardCost : tier.m_shardCost;

    /// <summary>
    /// A spell the client names, as its template ID: it may send the template ID or the hash of the spell's name.
    /// </summary>
    private static uint SpellTemplateId(uint sent)
        => CoreObjectFactory.GetCoreTemplate(sent) is SpellTemplate ? sent : SpellFactory.GetTemplateIdByHash(sent);

    private int FirstUnmetRequirement(Wizard wizard, RequirementList requirements) {
        var list = requirements?.m_requirements ?? [];
        if (list.Count == 0) {
            return NO_FAILED_REQUIREMENT;
        }

        var context = new GenericRequirementContext(requirements, SessionActor.ActorRef, GetActiveGameObject(), wizard, SessionActor.GetZoneActor());
        var unmet = list.FindIndex(requirement => !RequirementDispatcher.EvaluateIndividualRequirement(requirement, context));

        return unmet < 0 ? NO_FAILED_REQUIREMENT : unmet;
    }

    private bool PayShards(Wizard wizard, ulong shardTemplateId, int cost) {
        var reagent = wizard.AlchemyBehavior.GetReagent(shardTemplateId);
        if (reagent is null || reagent.m_quantity < cost) {
            return false;
        }

        var stackId = reagent.m_globalID;
        if (!wizard.RemoveReagent(stackId, out var left, cost)) {
            return false;
        }

        if (left.m_quantity > 0) {
            BankSync.SendBackpackStackChanged(SessionActor.ActorRef, wizard, left);
        } else {
            BankSync.SendBackpackStackRemoved(SessionActor.ActorRef, wizard, stackId, BankItemKind.Reagent);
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

    private static TieredSpellGroupVisibility BuildVisibility(Wizard wizard) {
        var groups = TieredSpells.Groups;

        // The known spells of each group, from one pass over the spellbook, and the wizard's spellements by type.
        var knownByGroup = new Dictionary<int, List<uint>>();
        foreach (var spellId in wizard.SpellbookBehavior.LearnedSpellTemplateIds) {
            if (TieredSpells.TryGetGroupOf(spellId, out var group)) {
                (knownByGroup.TryGetValue(group, out var known) ? known : knownByGroup[group] = []).Add(spellId);
            }
        }

        var learned = wizard.SpellbookBehavior.LearnedSpellTemplateIds.ToHashSet();
        var shardsByType = (wizard.AlchemyBehavior.Reagents ?? [])
            .GroupBy(reagent => (ulong) reagent.m_templateID)
            .ToDictionary(stack => stack.Key, stack => stack.First().m_quantity);

        var visible = new List<byte>(groups.Count);
        var canUpgrade = new List<int>(groups.Count);
        for (var i = 0; i < groups.Count; i++) {
            var known = knownByGroup.GetValueOrDefault(i);
            visible.Add((byte) (known is null ? 0 : 1));

            // The tier one spell is a source too, once replaced: another path's tier 2 is upgraded from it.
            var shards = shardsByType.GetValueOrDefault((ulong) groups[i].m_shardType);
            var upgradable = known is not null && shards > 0
                && known.Append(TieredSpells.TierOneOf(i)).Distinct().Any(source => CanAffordNextTier(source, learned, shards));
            canUpgrade.Add(upgradable ? CAN_UPGRADE : CANNOT_UPGRADE);
        }

        return new TieredSpellGroupVisibility {
            m_visibilityList = visible,
            m_canUpgradeList = canUpgrade,
            m_doPrepTieredSpellForMPList = [.. Enumerable.Repeat((byte) 0, groups.Count)],
        };
    }

    /// <summary>
    /// True when a spell has a next tier the wizard lacks that this many spellements pay for.
    /// </summary>
    private static bool CanAffordNextTier(uint spellId, HashSet<uint> learned, int shards)
        => TieredSpells.NextTiersOf(spellId).Any(nextId => !learned.Contains(nextId)
            && CoreObjectFactory.GetCoreTemplate(nextId) is TieredSpellTemplate next && shards >= TierCost(next));

}
