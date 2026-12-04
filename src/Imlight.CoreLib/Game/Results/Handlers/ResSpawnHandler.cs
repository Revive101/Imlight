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
using System.Collections.Generic;
using Imlight.CoreLib.Shared.Networking;
using Akka.Actor;
using Imlight.CoreLib.Shared.Packets;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Results.Contexts;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Results.Handlers;

internal static class SpawnHandlerHelper {

    /// <summary>
    /// Whether a quest's results are running (goal complete, quest start or end). The dispatcher runs them
    /// in a <see cref="GenericResultContext"/> carrying the quest's name, not a <see cref="QuestResultContext"/>.
    /// </summary>
    public static bool IsQuestResult(IResultContext context)
        => context is QuestResultContext or GenericResultContext { IsQuestContext: true };

    public static Wizard GetWizard(IActorRef playerRef) {
        if (playerRef is null) {
            return null;
        }

        try {
            return playerRef
                .Ask<CHARACTER_103_PROTOCOL.MSG_CHARACTER>(new CHARACTER_103_PROTOCOL.MSG_QUERYACTIVEWIZARD(), TimeSpan.FromSeconds(5))
                .Result?.Wizard;
        }
        catch (AggregateException ex) when (ex.InnerException is AskTimeoutException) {
            return null;
        }
    }

}

internal sealed class ResSpawnHandler : BaseResultHandler<ResSpawn> {
    
    public override bool Execute(IResultContext context) {
        var zoneActor = context.GetZoneActor();
        if (zoneActor == null) {
            return false;
        }

        if (Result is null) {
            return false;
        }

        var spawnMsg = new ZONE_102_PROTOCOL.MSG_ZONEPATHSPAWN {
            SpawnObjectID = (uint) Result.m_spawnID,
            Activate = Result.m_activate,
        };

        var playerRef = context.GetPlayerRef();
        var playerObj = context.GetPlayerObj();
        var wizard = SpawnHandlerHelper.GetWizard(playerRef);

        if (Result.m_activate) {
            // Let the spawned creature check its aggro radius against the causing player right away.
            if (wizard is not null && playerObj is not null) {
                spawnMsg.PlayerObject = playerObj;
                spawnMsg.PlayerActor = playerRef;
                spawnMsg.PlayerWizard = wizard;
            }

            // A quest result's spawn belongs to the character: bring it back when they re-enter the zone.
            if (SpawnHandlerHelper.IsQuestResult(context)) {
                RememberedSpawns.Remember(wizard, wizard?.Zone, Result.m_spawnID);
            }
        }
        else if (SpawnHandlerHelper.IsQuestResult(context)) {
            RememberedSpawns.Forget(wizard, wizard?.Zone, Result.m_spawnID);
        }

        var broadcastMsg = new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Messages = [spawnMsg],
            Targets = ZoneBroadcastTarget.Paths,
        };

        zoneActor.Tell(broadcastMsg);
        
        return true;
    }

}

internal sealed class ResDespawnHandler : BaseResultHandler<ResDespawn> {
    
    public override bool Execute(IResultContext context) {
        var zoneActor = context.GetZoneActor();
        if (zoneActor == null) {
            return false;
        }

        if (Result is null) {
            return false;
        }

        // A despawned spawner is no longer the character's to bring back, in any zone: the despawn often
        // runs somewhere else (a later goal), after the player has left the spawner's zone.
        var wizard = SpawnHandlerHelper.GetWizard(context.GetPlayerRef());
        RememberedSpawns.DespawnEverywhere(wizard, Result.m_spawnID);

        // Quest data names the spawner and leaves the template 0: the path holding the spawner switches
        // it off and removes its creatures. A template, when given, also removes objects of that template.
        var messages = new List<IServerMessage>();
        if (Result.m_spawnID != 0) {
            messages.Add(new ZONE_102_PROTOCOL.MSG_ZONEPATHDESPAWN { SpawnObjectID = (uint) Result.m_spawnID });
        }

        if (Result.m_templateID != 0) {
            messages.Add(new ZONE_102_PROTOCOL.MSG_REMOVEOBJECT { TemplateID = Result.m_templateID });
        }

        if (messages.Count == 0) {
            return false;
        }

        // Path-spawned creatures live under the path supervisor; include Paths so they see the removal.
        var broadcastMsg = new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Messages = messages.ToArray(),
            Targets = ZoneBroadcastTarget.Objects | ZoneBroadcastTarget.Paths,
        };

        zoneActor.Tell(broadcastMsg);
        
        return true;
    }

}