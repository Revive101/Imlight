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
 * along with this program. If not, see <https://www.gnu.org/licenses/>.
 * ========================================================================
 * INTERACT OBJECT STATE COMPONENT
 * ========================================================================
 *
 * PURPOSE:
 * Makes a zone object that changes state when used (levers, braziers, obelisks, candles, crystal
 * stands) a press-X interactable. Using it puts the object into the state its option names, raises
 * "<object>.<state>.EnterState" and runs the option's results (which post events such as LeverUsed).
 *
 * USAGE EXAMPLE:
 * Nothing to configure: any object template whose interact option names a state, or whose option
 * results post an event, gets this component.
 *
 * NOTE:
 * An option that carries goal tags belongs to a quest usage goal: InteractQuestSelectComponent offers it
 * and calls <see cref="ApplyGoalOptions"/> when the goal is used (which also applies the plain state options, so
 * goal-less stands still raise their EnterState). An option that only carries a quest event (a book) is offered
 * too, and using it posts that event to the zone, where triggers waiting on it fire. Every other option is a candidate while its requirements
 * hold and the object is in the option's visible state. The client gets one press-X entry per object; each
 * use applies the option that fits the current state (see ChooseOption), so two- and four-state objects step
 * through their states. Options whose results show dialog make a readable object (a book) attach too.
 * A chest whose option runs a minigame result attaches too: ResMinigameHandler starts the game.
 * A wooden treasure chest never attaches: WoodenChestComponent owns it, and a second press-X entry would
 * make the client show the service menu instead of opening the chest.
 * It asks the same interaction radius as InteractQuestSelectComponent, as the smallest radius of an
 * object's services is the one used.
 *
 * TODO:
 *
 * Version: KALI 1.0
 * Last Updated: 12/03/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Requirements;
using Imlight.CoreLib.Game.Requirements.Contexts;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

internal sealed class InteractObjectStateComponent(ZoneEntity entity)
    : ZoneEntityComponent(entity), IServiceComponent, IComponentFactory {

    public string ServiceName => "Interact";
    public string NpcIcon => (Entity.Template as GameObjectTemplate)?.m_sIcon;
    public string NpcNameKey => (Entity.Template as GameObjectTemplate)?.m_displayName;
    public string NpcTextKey => null;
    public WizBangs WizBang => WizBangs.None;
    public string StateName => null;
    public string InteractWizBang => null;
    public string DisplayKey => null;

    private string ObjectName => Entity.Info?.m_zoneTag is { Length: > 0 } tag
        ? tag
        : (Entity.Template as GameObjectTemplate)?.m_objectName.ToString();

    public static bool ShouldAttachToEntity(CoreTemplate template)
        => template is GameObjectTemplate go
            && !WoodenChestComponent.IsTreasureChest(go)
            && GetStateOptions(go).Any(ChangesWorld);

    public float DEFAULT_INTERACTION_RADIUS => InteractQuestSelectComponent.InteractionRadius(Entity.Template);

    public IEnumerable<ServiceOptionBase> GetServiceOptions(Wizard playerCharacter)
        => GetOfferedOptions(playerCharacter).Any()
            ? [new InteractableOption { m_serviceName = ServiceName }]
            : [];

    public void OnServiceInteraction(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, uint serviceOptionIndex) {
        // One press-X entry stands for the whole object; the memento hands each component the index of its own option.
        if (serviceOptionIndex != 0) {
            return;
        }

        var chosen = ChooseOption(GetOfferedOptions(playerCharacter).ToList(), CurrentOrPlacementStartState());
        if (chosen is not null) {
            Apply(chosen, playerActor, playerObject);
        }
    }

    /// <summary>
    /// The option one use applies. Options with requirements are the specific ones (the offered list already
    /// holds only those that pass), so they win over unconditional ones. Among several, the use steps to the option
    /// after the one matching the current state, wrapping around; an unmatched state starts at the first.
    /// </summary>
    internal static InteractOptionTemplate ChooseOption(IReadOnlyList<InteractOptionTemplate> offered, string currentState) {
        if (offered.Count == 0) {
            return null;
        }

        var pool = offered.Where(o => Requirements(o)?.m_requirements is { Count: > 0 }).ToList();
        if (pool.Count == 0) {
            pool = [.. offered];
        }

        if (pool.Count == 1) {
            return pool[0];
        }

        var at = string.IsNullOrEmpty(currentState)
            ? -1
            : pool.FindIndex(o => string.Equals(EnterState(o), currentState, StringComparison.OrdinalIgnoreCase));

        return pool[(at + 1) % pool.Count];
    }

    /// <summary>
    /// Applies the object's options for a quest goal use: every goal-tagged option, plus the plain state
    /// options whose visible state matches (crystal stands carry no goal tags, quests name them by object).
    /// A plain option is skipped once the object is already in its state, so it never applies twice.
    /// </summary>
    public void ApplyGoalOptions(IActorRef playerActor, CoreObject playerObject) {
        var current = Zone.ScriptState.GetObjectState(ObjectName);
        foreach (var option in GetStateOptions(Entity.Template as GameObjectTemplate)) {
            if (IsGoalOption(option)) {
                if (!IsForAnotherZone(option)) {
                    Apply(option, playerActor, playerObject);
                }

                continue;
            }

            if (!ChangesWorld(option)) {
                continue;
            }

            var visibleState = VisibleState(option);
            if (!string.IsNullOrEmpty(visibleState) && !string.IsNullOrEmpty(current)
                && !string.Equals(current, visibleState, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            var enterState = EnterState(option);
            if (!string.IsNullOrEmpty(enterState) && string.Equals(current, enterState, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            Apply(option, playerActor, playerObject);
        }
    }

    private bool IsForAnotherZone(InteractOptionTemplate option)
        => Requirements(option)?.m_requirements?.OfType<ReqInZone>()
            .Any(requirement => !requirement.m_applyNOT && requirement.m_zoneName != Zone?.ZonePath) == true;

    /// <summary>
    /// True when a use already put the object into the state one of its quest-goal options puts it in.
    /// </summary>
    internal bool IsInGoalOptionState() {
        var current = Zone.ScriptState.GetObjectStateIfChanged(ObjectName);

        return !string.IsNullOrEmpty(current)
            && GetStateOptions(Entity.Template as GameObjectTemplate)
                .Any(option => IsGoalOption(option) && string.Equals(EnterState(option), current, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// True when a quest-goal option of the template puts the object into a state, so the object stays in the world after its use.
    /// </summary>
    internal static bool KeepsStateAfterGoalUse(GameObjectTemplate template)
        => GetStateOptions(template).Any(option => IsGoalOption(option) && !string.IsNullOrEmpty(EnterState(option)));

    internal static IEnumerable<Result> GetResults(GameObjectTemplate template)
        => GetStateOptions(template).SelectMany(option => Results(option)?.m_results ?? []);

    private string CurrentOrPlacementStartState()
        => Zone.ScriptState.GetObjectState(ObjectName) is { Length: > 0 } known ? known : Entity.Info?.m_startState;

    private void Apply(InteractOptionTemplate option, IActorRef playerActor, CoreObject playerObject) {
        var objectName = ObjectName;
        var newState = EnterState(option);
        if (!string.IsNullOrEmpty(newState) && !string.IsNullOrEmpty(objectName)) {
            Zone.ScriptState.SetObjectState(objectName, newState);
            Entity.ChangeState(newState);

            ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_POSTEVENT {
                EventName = $"{objectName}.{newState}.EnterState",
                PlayerActor = playerActor,
                PlayerGameObject = playerObject,
            });
        }

        if (!string.IsNullOrEmpty(option.m_questEvent)) {
            ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_POSTEVENT {
                EventName = option.m_questEvent,
                PlayerActor = playerActor,
                PlayerGameObject = playerObject,
            });
        }

        if (Results(option) is { m_results: { Count: > 0 } } results) {
            Entity.ExecuteResults(results, playerActor, playerObject, objectName);
        }
    }

    private IEnumerable<InteractOptionTemplate> GetOfferedOptions(Wizard wizard) {
        var current = CurrentOrPlacementStartState();

        foreach (var option in GetStateOptions(Entity.Template as GameObjectTemplate)) {
            if (IsGoalOption(option) || !ChangesWorld(option)) {
                continue;
            }

            // An unknown current state offers everything; a known one must match the option's.
            var visibleState = VisibleState(option);
            if (!string.IsNullOrEmpty(visibleState) && !string.IsNullOrEmpty(current)
                && !string.Equals(current, visibleState, StringComparison.OrdinalIgnoreCase)) {
                continue;
            }

            var requirements = Requirements(option);
            if (requirements?.m_requirements is { Count: > 0 }
                && !RequirementDispatcher.EvaluateRequirements(
                    requirements,
                    new ZoneRequirementContext(requirements, null, null, wizard, ZoneActor, ObjectName) {
                        ScriptState = Zone.ScriptState,
                    })) {
                continue;
            }

            yield return option;
        }
    }

    private static bool IsGoalOption(InteractOptionTemplate option)
        => option.m_goalTags is { Count: > 0 } || InteractQuestSelectComponent.IsNamedByUsageGoal(option);

    private static bool ChangesWorld(InteractOptionTemplate option)
        => !string.IsNullOrEmpty(EnterState(option))
        || !string.IsNullOrEmpty(option.m_questEvent)
        || Results(option)?.m_results?.Any(r => r is ResPostEvent or ResModifyTriggerObject or ResActorDialog or ResMinigame) == true;

    private static string EnterState(InteractOptionTemplate option)
        => (option as InteractStateOptionTemplate)?.m_enterState.ToString();

    private static string VisibleState(InteractOptionTemplate option)
        => (option as InteractStateOptionTemplate)?.m_visibleState.ToString();

    private static RequirementList Requirements(InteractOptionTemplate option)
        => (option as InteractStateOptionTemplate)?.m_requirements;

    private static ResultList Results(InteractOptionTemplate option)
        => (option as InteractStateOptionTemplate)?.m_results;

    private static IEnumerable<InteractOptionTemplate> GetStateOptions(GameObjectTemplate template)
        => template?.m_behaviors?
            .OfType<InteractableBehaviorTemplate>()
            .SelectMany(behavior => behavior.m_interactOptions ?? [])
            .OfType<InteractOptionTemplate>()
        ?? [];

}
