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
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 *
 * ========================================================================
 * RITUAL OBJECT COMPONENT
 * ========================================================================
 *
 * PURPOSE:
 * Makes an object with a RitualObjectBehavior (the tutorial's cantrip chest, the worlds' cantrip ritual chests)
 * answer ritual cantrips such as Magic Touch: each cast that lands on it counts, and once enough have, the ritual
 * activates. Its quest event goes to the caster's quests, its activated results run, and each wizard who cast on it
 * gets its loot: a cantrip ritual chest's spellements. An object with a removal time then leaves the zone, so its spawner puts a chest out again.
 *
 * USAGE EXAMPLE:
 * Nothing to configure: CantripService sends MSG_RITUALCAST to the object a player's ritual targets.
 *
 * NOTE:
 * A ritual needs one cast per entry of its m_nifStateList (each entry the model it shows after that many casts),
 * at least one. Progress goes to the caster as MSG_UPDATERITUALOBJECT: Uses is the casts still needed (the client's
 * "requires X more"), Count the casts so far (the client shows that m_nifStateList model, so the chest opens on the
 * last cast).
 * Every cast counts, however many of them one wizard makes (one wizard can open a three-cast chest alone). The
 * loot table is rolled LOOT_ROLLS_MIN to LOOT_ROLLS_MAX times for each caster, one spellement a roll, as retail's
 * notes give it ("7 or 8 random Spellements", each wizard their own).
 * The quest event goes to the caster only, not the zone: a tutorial chest in a hub must not complete the goal of
 * every player nearby. A single-use ritual activates once per player and is then gone from that player's world;
 * that lasts through restarts for a ritual a quest goal waits for, as the player's saved quest progress shows it.
 *
 * TODO:
 * MSG_UPDATERITUALOBJECT's Uses and Count are read from what the client shows (sent the other way round, it counted
 * up and opened the chest on the first cast), not seen on retail.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.Requirements;
using Imlight.CoreLib.Game.Requirements.Contexts;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

internal sealed class RitualObjectComponent(ZoneEntity entity) : ZoneEntityComponent(entity), IComponentFactory, IWithTimers {

    // Retail's notes: a cantrip ritual chest gives each wizard who opened it 7 or 8 spellements.
    private const int LOOT_ROLLS_MIN = 7;
    private const int LOOT_ROLLS_MAX = 8;

    // The quest goals waiting for each ritual quest event: the same for every object (and each respawned chest).
    private static readonly ConcurrentDictionary<string, List<(string Quest, string Goal)>> s_goalsWaitingForEvent = new();

    private readonly HashSet<ulong> _activatedFor = [];
    private readonly Dictionary<ulong, ZONE_102_PROTOCOL.MSG_RITUALCAST> _casters = [];
    private RitualObjectBehaviorTemplate _ritual;
    private int _casts;
    private bool _removing;

    public ITimerScheduler Timers { get; set; }

    public static bool ShouldAttachToEntity(CoreTemplate template)
        => Behavior(template) is not null;

    private static RitualObjectBehaviorTemplate Behavior(CoreTemplate template)
        => (template as GameObjectTemplate)?.m_behaviors?.OfType<RitualObjectBehaviorTemplate>().FirstOrDefault();

    private RitualObjectBehaviorTemplate Ritual => _ritual ??= Behavior(Entity.Template);

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_RITUALCAST))]
    private void ReceiveRitualCast(ZONE_102_PROTOCOL.MSG_RITUALCAST message) {
        var ritual = Ritual;
        var wizard = message.PlayerWizard;
        if (ritual is null || wizard is null || message.PlayerActor is null || _removing) {
            return;
        }

        string requiredCantrip = ritual.m_requiredCantrip.ToString();
        if (!string.IsNullOrEmpty(requiredCantrip) && !string.Equals(requiredCantrip, message.CantripName, StringComparison.OrdinalIgnoreCase)) {
            return;
        }

        if (IsGoneFor(wizard)) {
            return;
        }

        // A ritual a quest goal waits for takes hold only while that goal is the player's: cast on before it, the
        // single-use object would be gone with its goal undone.
        var waiting = GoalsWaitingForEvent();
        if (waiting.Count > 0 && !waiting.Any(goal => wizard.QuestBehavior.CurrentQuestInstances
                .Any(q => q?.QuestName == goal.Quest && q.IsGoalActive(goal.Goal)))) {
            return;
        }

        if (ritual.m_requirementList is { m_requirements.Count: > 0 } requirements
            && !RequirementDispatcher.EvaluateRequirements(
                requirements,
                new ZoneRequirementContext(requirements, message.PlayerActor, message.PlayerGameObject, wizard, ZoneActor, ObjectName) {
                    ScriptState = Zone.ScriptState,
                })) {
            return;
        }

        int needed = Math.Max(1, ritual.m_nifStateList?.Count ?? 0);
        _casts = Math.Min(_casts + 1, needed);
        _casters[wizard.CharId] = message;
        message.PlayerActor.Tell(new CANTRIPSMESSAGES_57_PROTOCOL.MSG_UPDATERITUALOBJECT {
            CasterGID = message.PlayerGameObject?.m_globalID ?? 0,
            ObjectGID = Entity.ActiveGameObject.m_globalID,
            Uses = (byte) (needed - _casts),
            Count = (byte) _casts,
        });

        if (_casts < needed) {
            return;
        }

        _casts = 0;
        var casters = _casters.Values.ToList();
        _casters.Clear();
        Logger.Debug("Ritual {Object} activated by {Wizard} ({Casters} casters); quest event {Event}.",
            Logger.Args(ObjectName, wizard.CharId, casters.Count, ritual.m_questEvent.ToString()));

        if (!ritual.m_questEvent.IsEmpty) {
            message.PlayerActor.Tell(new ZONE_102_PROTOCOL.MSG_ZONEEVENTFORQUESTS { EventName = ritual.m_questEvent.ToString() });
        }

        if (ritual.m_activatedResultList is { m_results.Count: > 0 } results) {
            Entity.ExecuteResults(results, message.PlayerActor, message.PlayerGameObject, ObjectName);
        }

        GiveLoot(ritual, casters);

        // A single-use ritual object is gone for the player once used.
        if (ritual.m_singleUse) {
            _activatedFor.Add(wizard.CharId);
            Entity.GetComponentOfType<RenderComponent>()?.HideForPlayer(message.PlayerActor, wizard);
        }

        // An opened chest leaves after its removal time (8 seconds), and its spawner puts a chest out again later.
        if (ritual.m_removalTime > 0) {
            _removing = true;
            Timers.StartSingleTimer("ritual-removal", new ZONE_102_PROTOCOL.MSG_DELAYEDDELETEOBJECT(),
                TimeSpan.FromSeconds(ritual.m_removalTime));
        }
    }

    // As an opened wooden chest does: the delete reaches the spawner, whose slot is free again.
    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_DELAYEDDELETEOBJECT))]
    private void ReceiveRemoval(ZONE_102_PROTOCOL.MSG_DELAYEDDELETEOBJECT _)
        => Entity.DeleteObject();

    /// <summary>
    /// Each wizard who cast on the ritual gets its loot table, rolled 7 or 8 times: one spellement a roll.
    /// </summary>
    private void GiveLoot(RitualObjectBehaviorTemplate ritual, List<ZONE_102_PROTOCOL.MSG_RITUALCAST> casters) {
        string table = ritual.m_lootTable;
        if (string.IsNullOrEmpty(table) || DropTableRoller.KeepKnownTables([table]).Length == 0) {
            return;
        }

        foreach (var caster in casters) {
            var rolls = Random.Shared.Next(LOOT_ROLLS_MIN, LOOT_ROLLS_MAX + 1);
            var loot = DropTableRoller.Roll([.. Enumerable.Repeat(table, rolls)], caster.PlayerActor, caster.PlayerGameObject, caster.PlayerWizard);
            LootGranter.GrantAndDisplay(caster.PlayerActor, caster.PlayerWizard, loot);
        }
    }

    /// <summary>
    /// True when this is a single-use ritual the player has used: RenderComponent then never sends it to them, so it
    /// does not appear for a moment as they enter the zone.
    /// </summary>
    internal bool IsGoneFor(Wizard wizard)
        => Ritual is { m_singleUse: true } && WasUsedBy(wizard);

    /// <summary>
    /// True when the player has used this ritual: their saved quest progress has a goal that waits for its quest event
    /// done (or that goal's quest finished), which lasts through restarts; or they used it since the server started (a
    /// ritual no quest waits for).
    /// </summary>
    private bool WasUsedBy(Wizard wizard)
        => _activatedFor.Contains(wizard.CharId)
        || GoalsWaitingForEvent().Any(waiting => wizard.HasCompletedQuest(waiting.Quest)
            || wizard.QuestBehavior.CurrentQuestInstances.Any(q => q?.QuestName == waiting.Quest && q.IsGoalCompleted(waiting.Goal)));

    private List<(string Quest, string Goal)> GoalsWaitingForEvent() {
        string questEvent = Ritual?.m_questEvent.ToString();

        return string.IsNullOrEmpty(questEvent)
            ? []
            : s_goalsWaitingForEvent.GetOrAdd(questEvent, name => [.. QuestTemplateCollection.GetAllQuests()
                .SelectMany(quest => (quest.m_goals ?? [])
                    .Where(goal => goal.m_genericEvents?.Contains(name) == true)
                    .Select(goal => ((string) quest.m_questName, (string) goal.m_goalName)))]);
    }

    private string ObjectName => Entity.Info?.m_zoneTag is { Length: > 0 } tag
        ? tag
        : (Entity.Template as GameObjectTemplate)?.m_objectName.ToString();

}
