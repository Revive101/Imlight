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
 * INTERACT PERSONA GOAL COMPONENT
 * ========================================================================
 * 
 * PURPOSE:
 * Manages persona goal completion interactions for NPCs that are targets of persona goals.
 * Shows the bright yellow '?' wizbang when a player can complete a persona goal with this NPC.
 * 
 * USAGE EXAMPLE:
 * Automatically attached to NPCs that are referenced as persona goals in quest templates.
 * 
 * NOTE:
 * Only attaches to NPCs that are referenced by name in PersonaGoalTemplate entries.
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 12/02/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Madlibs;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

internal class PlayerPersonaGoalState {

    public bool HasActiveGoal { get; set; }
    public PersonaGoalTemplate ActiveGoal { get; set; }
    public ulong ActiveQuestId { get; set; }
    public ulong ActiveGoalId { get; set; }
    public DateTime LastUpdated { get; set; }

}

internal sealed class InteractPersonaGoalComponent(ZoneEntity entity)
    : ZoneEntityComponent(entity), IServiceComponent, IComponentFactory, IWithTimers {

    private const string COMPLETE_NPC_ICON = "Complete";
    private const double WIZBANG_UPDATE_INTERVAL_SECONDS = 1.0;

    public string ServiceName => "QuestPersonaGoalService";
    public string NpcIcon => "";
    public string NpcNameKey => null;
    public string NpcTextKey => null;
    public string StateName => "";
    public string InteractWizBang => "";
    public bool PreemptsOtherServices => true;
    public string DisplayKey => "";

    public ITimerScheduler Timers { get; set; }

    private WizBangs _wizBang = WizBangs.None;
    public WizBangs WizBang {
        get => _wizBang;
        private set {
            _wizBang = value;
        }
    }

    private readonly Dictionary<string, List<PersonaGoalTemplate>> _personaGoalsByQuest = [];
    private readonly Dictionary<ulong, DateTime> _lastWizBangUpdate = [];
    private readonly Dictionary<ulong, PlayerPersonaGoalState> _cachedPlayerStates = [];

    public static bool ShouldAttachToEntity(CoreTemplate template) {
        if (template is not GameObjectTemplate goTemplate ||
            !template.m_behaviors.Any(x => x is NPCBehaviorTemplate) ||
            template.m_behaviors.Any(x => x is DuelistBehaviorTemplate)) {

            return false;
        }

        // Check if this NPC is referenced as a persona goal target in any quest.
        return QuestTemplateCollection
            .GetAllQuests()
            .Where(x => x is not null)
            .SelectMany(quest => quest.m_goals.OfType<PersonaGoalTemplate>())
            .Any(goal => DialogSpeakers.IsPersonaGoalTarget(goal, goTemplate));
    }

    /// <summary>
    /// True when the wizard has an active quest goal whose persona is this entity. Such an NPC shows
    /// the goal instead of his quest offers and underway entries.
    /// </summary>
    public static bool HasPendingGoalFor(ZoneEntity entity, Wizard wizard) {
        var personaGoalComponent = entity.GetComponentOfType<InteractPersonaGoalComponent>();

        return personaGoalComponent != null && personaGoalComponent.GetServiceOptions(wizard).Any();
    }

    public IEnumerable<ServiceOptionBase> GetServiceOptions(Wizard wizard) {
        if (wizard is null) {
            yield break;
        }

        var state = GetOrUpdatePlayerState(wizard);

        // The memento wizbang tick reads this property; refresh it from live state.
        WizBang = state.HasActiveGoal ? WizBangs.CompleteQuestGoal : WizBangs.None;

        if (!state.HasActiveGoal || state.ActiveGoal == null) {
            yield break;
        }

        var questName = wizard.QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q.ID == state.ActiveQuestId)?.QuestName;
        var qTemplate = questName is null ? null : QuestTemplateCollection.GetQuestByName(questName);

        if (qTemplate == null) {
            yield break;
        }

        yield return new GoalEntry {
            m_questID = state.ActiveQuestId,
            m_goalID = state.ActiveGoalId,
            m_goalTitle = state.ActiveGoal.m_goalTitle,
            m_questTitle = qTemplate.m_questTitle,
            m_displayKey = qTemplate.m_questTitle,
            m_iconKey = COMPLETE_NPC_ICON,
            m_serviceName = ServiceName,
        };
    }

    public override void OnStart() {
        if (Entity.Template is not GameObjectTemplate goTemplate) {
            return;
        }

        // Cache all persona goals that reference this NPC.
        var questTemplates = QuestTemplateCollection
            .GetAllQuests()
            .Where(x => x is not null)
            .ToList();

        foreach (var questTemplate in questTemplates) {
            foreach (var goal in questTemplate.m_goals.OfType<PersonaGoalTemplate>()) {
                if (!DialogSpeakers.IsPersonaGoalTarget(goal, goTemplate)) {
                    continue;
                }

                if (!_personaGoalsByQuest.TryGetValue(questTemplate.m_questName, out var value)) {
                    value = [];
                    _personaGoalsByQuest[questTemplate.m_questName] = value;
                }

                value.Add(goal);
            }
        }
    }

    public override void OnPlayerJoin(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (_personaGoalsByQuest.Count <= 0) {
            WizBang = WizBangs.None;

            return;
        }

        var state = GetOrUpdatePlayerState(playerWizard, forceUpdate: true);
        WizBang = state.HasActiveGoal ? WizBangs.CompleteQuestGoal : WizBangs.None;
    }

    public override void OnPlayerMove(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (playerWizard is null || _personaGoalsByQuest.Count <= 0) {
            return;
        }

        var now = DateTime.UtcNow;
        var playerId = playerWizard.CharId;

        if (_lastWizBangUpdate.TryGetValue(playerId, out var lastUpdate)) {
            if ((now - lastUpdate).TotalSeconds < WIZBANG_UPDATE_INTERVAL_SECONDS) {
                return;
            }
        }

        _lastWizBangUpdate[playerId] = now;
        var state = GetOrUpdatePlayerState(playerWizard, forceUpdate: true);
        WizBang = state.HasActiveGoal ? WizBangs.CompleteQuestGoal : WizBangs.None;
    }

    public void OnServiceInteraction(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, uint serviceOptionIndex) {
        var state = GetOrUpdatePlayerState(playerCharacter);
        if (state.HasActiveGoal) {
            HandlePersonaGoalCompletion(playerActor, playerCharacter, playerObject, state);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_STARTSEAMLESSTRANSITION))]
    private void HandleStartSeamlessTransition(ZONE_102_PROTOCOL.MSG_STARTSEAMLESSTRANSITION message) {
        var playerActor = message.PlayerActor;
        var playerCharacter = message.PlayerCharacter;
        var playerObject = message.PlayerObject;

        var serviceMementoComponent = Entity.GetComponentOfType<InteractServiceMementoComponent>();
        if (serviceMementoComponent == null) {
            Logger.Warning("Cannot trigger service re-evaluation: NPC {0} does not have InteractServiceMementoComponent",
                Logger.Args(Entity.ActiveGameObject.m_nMobileID));

            return;
        }

        // The offer's reinteract refreshes the NPC's options itself. A blank MSG_INTERACTNPC here would reach the
        // InteractService as a shop closing, which puts the player back in the normal state and ends the dialog.
        var delayedQuestOfferMsg = new ZONE_102_PROTOCOL.MSG_TRIGGERSEAMLESSTRANSITION {
            PlayerActor = playerActor,
            PlayerCharacter = playerCharacter,
            PlayerObject = playerObject
        };

        // At once: the hand-in dialog has just closed, and any wait lets the camera pull back before the offer.
        Self.Tell(delayedQuestOfferMsg);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_TRIGGERSEAMLESSTRANSITION))]
    private void HandleSeamlessTransition(ZONE_102_PROTOCOL.MSG_TRIGGERSEAMLESSTRANSITION message) {
        var serviceMementoComponent = Entity.GetComponentOfType<InteractServiceMementoComponent>();
        if (serviceMementoComponent == null) {
            Logger.Warning("No service memento component found for delayed quest offer");

            return;
        }

        var questOfferMsg = new ZONE_102_PROTOCOL.MSG_ZONEINTERACTION {
            GlobalID = Entity.ActiveGameObject.m_nMobileID,
            ServiceName = "QuestOfferService",
            ServiceIndex = 0,
            PlayerActor = message.PlayerActor,
            PlayerCharacter = message.PlayerCharacter,
            PlayerObject = message.PlayerObject,
            Reinteract = 2
        };

        serviceMementoComponent.ActorRef.Tell(questOfferMsg);
    }

    private PlayerPersonaGoalState GetOrUpdatePlayerState(Wizard wizard, bool forceUpdate = false) {
        var playerId = wizard.CharId;
        var now = DateTime.UtcNow;

        if (!forceUpdate && _cachedPlayerStates.TryGetValue(playerId, out var cachedState)) {
            if ((now - cachedState.LastUpdated).TotalSeconds < WIZBANG_UPDATE_INTERVAL_SECONDS
                && IsCachedGoalStillActive(wizard, cachedState)) {
                return cachedState;
            }
        }

        var state = new PlayerPersonaGoalState { LastUpdated = now };

        var activeGoalResult = FindActivePersonaGoal(wizard);
        if (activeGoalResult.HasValue) {
            state.HasActiveGoal = true;
            state.ActiveGoal = activeGoalResult.Value.Goal;
            state.ActiveQuestId = activeGoalResult.Value.QuestId;
            state.ActiveGoalId = activeGoalResult.Value.GoalId;
        }

        _cachedPlayerStates[playerId] = state;

        return state;
    }

    private static bool IsCachedGoalStillActive(Wizard wizard, PlayerPersonaGoalState state) {
        // The quest can end (completed, abandoned) inside the cache window, so the cached ids may be dead.
        if (!state.HasActiveGoal) {
            return true;
        }

        var quest = wizard.QuestBehavior.CurrentQuestInstances.FirstOrDefault(q => q.ID == state.ActiveQuestId);

        return quest is not null && quest.IsGoalActive(state.ActiveGoal.m_goalName);
    }

    private (PersonaGoalTemplate Goal, ulong QuestId, ulong GoalId)? FindActivePersonaGoal(Wizard wizard) {
        // Find any of the player's current quests that have cached persona goals for this NPC, mainline ones first:
        // an NPC who is the goal of a main quest and a side quest at once speaks the main story's lines first.
        var relevantQuests = wizard.QuestBehavior.CurrentQuestInstances
            .Where(q => _personaGoalsByQuest.ContainsKey(q.QuestName))
            .OrderByDescending(q => QuestTemplateCollection.GetQuestByName(q.QuestName)?.m_mainline == true)
            .ToList();

        // Then, check if any of those goals are active and can be completed with this NPC.
        foreach (var quest in relevantQuests) {
            if (!_personaGoalsByQuest.TryGetValue(quest.QuestName, out var questPersonaGoals)) {
                continue;
            }

            foreach (var goal in questPersonaGoals) {
                var gInstance = quest.GoalProgress.FirstOrDefault(g => g.GoalName == goal.m_goalName);
                if (gInstance is null || !quest.IsGoalActive(goal.m_goalName)) {
                    continue;
                }

                return (goal, quest.ID, gInstance.ID);
            }
        }

        return null;
    }

    private void HandlePersonaGoalCompletion(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, PlayerPersonaGoalState state) {
        var goalCompleteMsg = new CHARACTER_103_PROTOCOL.MSG_COMPLETEPERSONAGOAL {
            QuestID = state.ActiveQuestId,
            GoalID = state.ActiveGoalId,
        };

        // Only trigger seamless transition if this persona goal completion will complete the quest.
        // The QuestService starts it once the goal has really completed: with a completion dialog that
        // is only after the player closes it, so a timer started here could re-offer mid-dialog.
        if (WillPersonaGoalCompletionCompleteQuest(playerCharacter, state)) {
            goalCompleteMsg.TransitionTarget = ActorRef;
            goalCompleteMsg.TransitionMessage = new ZONE_102_PROTOCOL.MSG_STARTSEAMLESSTRANSITION {
                PlayerActor = playerActor,
                PlayerCharacter = playerCharacter,
                PlayerObject = playerObject
            };
        }

        playerActor.Tell(goalCompleteMsg);

        // Invalidate cached state since quest status has changed after goal completion.
        _cachedPlayerStates.Remove(playerCharacter.CharId);

        // Recalculate wizbang immediately to check for new available goals.
        var newState = GetOrUpdatePlayerState(playerCharacter, forceUpdate: true);
        WizBang = newState.HasActiveGoal ? WizBangs.CompleteQuestGoal : WizBangs.None;
    }

    private static bool WillPersonaGoalCompletionCompleteQuest(Wizard playerCharacter, PlayerPersonaGoalState state) {
        // Get the quest instance for this goal
        var qInstance = playerCharacter.QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q.ID == state.ActiveQuestId);
        if (qInstance == null) {
            return false;
        }

        // Get the quest template.
        var qTemplate = QuestTemplateCollection.GetQuestByName(qInstance.QuestName);
        if (qTemplate?.m_goalLogic == null || qTemplate.m_goalLogic.Count == 0) {
            return false;
        }

        // Simulate what will happen after this persona goal is completed.
        // We need to check if completing this goal will result in quest completion.
        foreach (var gLogic in qTemplate.m_goalLogic) {
            // Check if this logic entry has prerequisites.
            if ((gLogic.m_goalsAND == null || gLogic.m_goalsAND.Count == 0) &&
                (gLogic.m_goalsOR == null || gLogic.m_goalsOR.Count == 0)) {
                continue;
            }

            // Check AND prerequisites - all must be complete (including our soon-to-be-completed goal).
            bool andPrereqsMet = true;
            if (gLogic.m_goalsAND != null) {
                foreach (var goalName in gLogic.m_goalsAND) {
                    // Consider our current goal as completed for this check.
                    bool isCompleted = goalName == state.ActiveGoal.m_goalName || qInstance.IsGoalCompleted(goalName);
                    if (!isCompleted) {
                        andPrereqsMet = false;
                        break;
                    }
                }
            }

            if (!andPrereqsMet) {
                continue;
            }

            // Check OR prerequisites - required count must be complete.
            if (gLogic.m_goalsOR != null && gLogic.m_goalsOR.Count > 0) {
                int completedORCount = 0;
                foreach (var goalName in gLogic.m_goalsOR) {
                    // Consider our current goal as completed for this check.
                    bool isCompleted = goalName == state.ActiveGoal.m_goalName || qInstance.IsGoalCompleted(goalName);
                    if (isCompleted) {
                        completedORCount++;
                    }
                }

                if (completedORCount < gLogic.m_requiredORCount) {
                    continue;
                }
            }

            // If this logic entry will complete the quest, return true.
            if (gLogic.m_completeQuest) {
                return true;
            }
        }

        return false;
    }

}