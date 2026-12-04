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
 * QUEST GATE DOOR COMPONENT
 * ========================================================================
 *
 * PURPOSE:
 * A gauntlet door in front of a quest room (an arena) looks open to each player whose quest lets them through its
 * entrance trigger, and closed to the rest.
 *
 * USAGE EXAMPLE:
 * Attached to every DynaTrigger_GauntletDoor object (template 4173). RenderComponent asks ArrivesOpenFor as it builds
 * the door for a player entering the zone.
 *
 * NOTE:
 * - The door is shared; only each player's view of it changes.
 * - The client plays the transition (movement and gate sound) itself when asked for the other resting state.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using Imcodec.Math;
using Akka.Actor;
using Imcodec.CoreObject;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Requirements;
using Imlight.CoreLib.Game.Requirements.Contexts;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

/// <summary>
/// A gauntlet door in front of a quest room (an arena) looks open to each player whose quest lets them through its entrance trigger, and closed to the
/// rest. The door is shared; only that player's view of it changes.
/// </summary>
internal sealed class QuestGateDoorComponent(ZoneEntity entity) : ZoneEntityComponent(entity), IComponentFactory {

    /// <summary>
    /// DynaTrigger_GauntletDoor: the gate trigger-spawned in front of gauntlet and arena rooms.
    /// </summary>
    internal const uint GAUNTLET_DOOR_TEMPLATE_ID = 4173;
    // GauntletDoorStates: Open and Close are the transitions between Idle_Closed and Idle_Open. The client
    // ignores a request for a transition; asked for the other resting state, it plays the transition
    // (movement and gate sound) itself.
    internal const string OPEN_STATE = "Idle_Open";
    private const string CLOSED_STATE = "Idle_Closed";

    /// <summary>
    /// How often a moving player's quest is checked again, so a goal that starts during the visit
    /// (after talking to an NPC, say) opens the door.
    /// </summary>
    private static readonly TimeSpan CHECK_INTERVAL = TimeSpan.FromSeconds(0.5);

    /// <summary>
    /// A door changes for a player only once they are this close to it, so they see it swing (the NPC
    /// who starts the goal can be at the far end of the room). Until then it keeps what they were shown.
    /// </summary>
    private const float REVEAL_DISTANCE = 800f;

    // What each player was last shown, by character, with the mobile id of that visit: a zone entry gives a
    // new one, so a returning player is a new arrival (shown at rest, no gate sound) rather than a change.
    private readonly Dictionary<ulong, (bool Open, DateTime CheckedAt, ushort MobileId)> _shown = [];

    public static bool ShouldAttachToEntity(CoreTemplate template)
        => template is GameObjectTemplate goTemplate && goTemplate.m_templateID == GAUNTLET_DOOR_TEMPLATE_ID;

    /// <summary>
    /// Asked by RenderComponent as it builds the door for a player entering the zone: true if the door should
    /// be built open for them. Built open, it needs no Idle_Open afterwards, whose transition from the door's
    /// default (Idle_Closed) would play the gate's opening sound.
    /// </summary>
    internal bool ArrivesOpenFor(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (playerObj is null || playerActor is null || playerWizard is null) {
            return false;
        }

        var open = IsOpenFor(playerActor, playerWizard);
        _shown[playerWizard.CharId] = (open, DateTime.UtcNow, (ushort) playerObj.m_nMobileID);

        return open;
    }

    public override void OnPlayerMove(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (playerActor is null || playerWizard is null || playerObj is null) {
            return;
        }

        // A player is known for this visit (same mobile id) once the door was built for them or checked.
        var now = DateTime.UtcNow;
        var mobileId = (ushort) playerObj.m_nMobileID;
        var known = _shown.TryGetValue(playerWizard.CharId, out var shown) && shown.MobileId == mobileId;
        if (known && now - shown.CheckedAt < CHECK_INTERVAL) {
            return;
        }

        // What the player's client shows: the door's own state (closed) unless it was built or swung open.
        // Its requirements are asked only near enough for the client to see a change.
        var shownOpen = known && shown.Open;
        var near = Vector3.Distance(Entity.ActiveGameObject.m_location, playerObj.m_location) <= REVEAL_DISTANCE;
        var open = near && IsOpenFor(playerActor, playerWizard);
        string state = null;
        if (near && open != shownOpen) {
            state = open ? OPEN_STATE : CLOSED_STATE;
            shownOpen = open;
        }

        _shown[playerWizard.CharId] = (shownOpen, now, mobileId);

        if (state is not null) {
            Entity.ChangeStateExclusiveSender(state, playerActor);
            Logger.Debug("Door {0} in {1}: {2} for {3}.",
                Logger.Args((string) Entity.Info?.m_zoneTag, Entity.Zone?.ZonePath, state, playerWizard.CharId));
        }
    }

    private bool IsOpenFor(IActorRef playerActor, Wizard wizard) {
        var doorTag = (string) Entity.Info?.m_zoneTag;
        if (string.IsNullOrEmpty(doorTag) || !Entity.Zone.GateRequirements.TryGetValue(doorTag, out var requirements)) {
            return false;
        }

        return RequirementDispatcher.EvaluateRequirements(
            requirements,
            new ZoneRequirementContext(requirements, playerActor, null, wizard, Entity.ZoneRef));
    }

}
