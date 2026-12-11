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

using System;
using Akka.Actor;
using Imlight.Common;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;

namespace Imlight.CoreLib.Game.Zone.Supervisors;

/// <summary>
/// Exists as a child actor of a <see cref="Zone"/> and is the supervisor 
/// for any players that are in the zone.
/// <remarks>
/// Keep in mind that this class does not have players as children actors,
/// That responsibility is left to the <see cref="GameServer"/> itself.
/// </summary>
/// <param name="zone">The zone that this supervisor is responsible for.</param>
internal sealed class ZonePlayerSupervisor(Core.Zone zone) : ZoneEntitySupervisor(zone) {

    private readonly Core.Zone _zone = zone;
    private const int HEAL_INTERVAL_PER_MINUTE_IN_SECONDS = 5;

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONELOADRESULTS))]
    public override void ReceiveZoneLoadResults(ZONE_102_PROTOCOL.MSG_ZONELOADRESULTS message) {
        // We don't have any actual processing to do here. 
        // Inform the zone that we have finished initializing.
        var reply = new ZONE_102_PROTOCOL.MSG_ZONESUPERVISORLOADRESULTS { SupervisorName = nameof(ZonePlayerSupervisor) };
        Sender.Tell(reply);

        if (message.ZoneData.m_healingPerMinute > 0) {
            // Calculate how much healing happens on interval.
            var healingPerMin = message.ZoneData.m_healingPerMinute;
            var healingPerSec = healingPerMin / 60.0f;
            var healingPerTick = healingPerSec * HEAL_INTERVAL_PER_MINUTE_IN_SECONDS;

            // Fire a message to self to start the heal tick.
            var delay = TimeSpan.FromSeconds(HEAL_INTERVAL_PER_MINUTE_IN_SECONDS);
            var msg = new ZONE_102_PROTOCOL.MSG_ZONEHEALTICK {
                MaxHealthPercent = healingPerTick
            };
            Timers.StartPeriodicTimer("healtick", msg, delay);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEBROADCAST))]
    public override void ReceiveZoneBroadcast(ZONE_102_PROTOCOL.MSG_ZONEBROADCAST message) {
        if (message.Messages is not null) {
            foreach (var internalMessage in message.Messages) {
                switch (internalMessage) {
                    case ZONE_102_PROTOCOL.MSG_ADDPLAYER addPlayer:
                        HandleAddPlayer(addPlayer);
                        return;
                    case ZONE_102_PROTOCOL.MSG_REMOVEPLAYER removePlayer:
                        HandleRemovePlayer(removePlayer);
                        return;
                }
            }
        }

        base.ReceiveZoneBroadcast(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_QUERYZONEENTITY))]
    public override void ReceiveQueryEntityObject(ZONE_102_PROTOCOL.MSG_QUERYZONEENTITY message) {
        // Left to the base class, a player's query would be sent to the player, which sends it here again.
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEHEALTICK))]
    private void ReceiveZoneTick(ZONE_102_PROTOCOL.MSG_ZONEHEALTICK message) =>
        // Inform all players in the zone that they have been healed.
        EntityActors.ForEach(p => p.Forward(message));

    private void HandleAddPlayer(ZONE_102_PROTOCOL.MSG_ADDPLAYER message) {
        // Inform all currently connected players that a new player has joined the zone.
        var notify = new ZONE_102_PROTOCOL.MSG_PLAYERADDEDTOZONE {
            PlayerActor = message.PlayerActor,
            PlayerObject = message.PlayerObject
        };
        EntityActors.ForEach(p => p.Tell(notify));

        // Add the player to the list of players in the zone.
        EntityActors.Add(message.PlayerActor);

        // Objects only the client owns (doors, collision) keep the state a trigger gave them in this zone
        // instance; a player who arrives later is told, before the arrival is answered, so the states are in the
        // player's first list of object states (DynaModService) and not replayed as changes.
        foreach (var (objectName, stateName) in _zone.ScriptState.SnapshotChangedObjects()) {
            message.PlayerActor.Tell(new CHARACTER_103_PROTOCOL.MSG_SENDDYNAMODSTATE {
                ObjectName = objectName,
                StateName = stateName,
            });
        }

        // Inform the player that they have been added to the zone.
        var rsp = new ZONE_102_PROTOCOL.MSG_ADDPLAYERRSP {
            WizardGameObject = message.PlayerObject
        };
        message.PlayerActor.Tell(rsp);

        Logger.Debug("{Name} added to zone {ZoneName}.",
            Logger.Args(message.ActualWizardName, _zone.ZoneName));
    }

    private void HandleRemovePlayer(ZONE_102_PROTOCOL.MSG_REMOVEPLAYER message) {
        // The zone answers the remover, so the supervisor only updates its own set.
        EntityActors.Remove(message.PlayerActor);

        // Inform the player that they have been removed from the zone.
        Logger.Debug("Player {Name} removed from zone {ZoneName}.",
            Logger.Args(message.PlayerActor.Path.Name, _zone.ZoneName));

        // Inform all currently connected players that a player has left the zone.
        var notify = new ZONE_102_PROTOCOL.MSG_PLAYERREMOVEDFROMZONE {
            PlayerActor = message.PlayerActor,
            GlobalId = message.GlobalId
        };
        EntityActors.ForEach(p => p.Tell(notify));
    }

}
