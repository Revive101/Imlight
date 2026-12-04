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
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Results.Handlers;

/// <summary>
/// Starts a duel between the player and a dueling creature. A trigger that names its creatures by zone tag
/// (a boss and its minions) starts it with the first of them and pulls in the
/// rest, wherever they stand; otherwise the creature that has the player in its aggro range fights. A speech the
/// player is being shown is let finish first.
/// </summary>
internal sealed class ResInitiateCombatHandler : BaseResultHandler<ResInitiateCombat> {

    private static readonly TimeSpan s_aggroTargetTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan s_taggedTargetTimeout = TimeSpan.FromSeconds(1.5);
    private static readonly TimeSpan s_speechPoll = TimeSpan.FromMilliseconds(200);
    // PendingSpeeches gives up on a speech after a minute; this is a little longer.
    private static readonly TimeSpan s_longestSpeechWait = TimeSpan.FromSeconds(65);

    public override bool Execute(IResultContext context) {
        var zoneActor = context.GetZoneActor();
        if (zoneActor is null) {
            Logger.Debug("A combat result ran outside a zone, so no combat was started.");
            return true;
        }

        var playerActor = context.GetPlayerRef();
        var playerObject = context.GetPlayerObj();
        if (SpawnHandlerHelper.GetWizard(playerActor) is not { } wizard) {
            Logger.Warning("Result {Result} was skipped: the character could not be read, most likely because the player logged out.",
                Logger.Args(nameof(ResInitiateCombat)));

            return false;
        }

        // A boss's words first (a taunt that starts as the player walks into the fight). The wait outlasts a result
        // handler, so it runs on its own.
        if (playerObject is not null && PendingSpeeches.IsShowing(playerObject.m_globalID.Full)) {
            Logger.Debug("Fight trigger waits for the speech shown to character {CharId}.", Logger.Args(wizard.CharId));
            _ = Task.Run(() => StartAfterSpeechAsync(zoneActor, playerActor, playerObject, wizard.Zone));

            return true;
        }

        Fight(zoneActor, playerActor, playerObject, wizard);

        return true;
    }

    private async Task StartAfterSpeechAsync(IActorRef zoneActor, IActorRef playerActor, CoreObject playerObject, string zone) {
        try {
            var waited = TimeSpan.Zero;
            while (PendingSpeeches.IsShowing(playerObject.m_globalID.Full) && waited < s_longestSpeechWait) {
                await Task.Delay(s_speechPoll);
                waited += s_speechPoll;
            }

            // The player may have left or logged out while the speech was up.
            if (SpawnHandlerHelper.GetWizard(playerActor) is { } wizard && string.Equals(wizard.Zone, zone, StringComparison.OrdinalIgnoreCase)) {
                Fight(zoneActor, playerActor, playerObject, wizard);
            }
        }
        catch (Exception ex) {
            Logger.Error("Fight trigger could not start its fight after the speech. {Exception}", Logger.Args(ex));
        }
    }

    private void Fight(IActorRef zoneActor, IActorRef playerActor, CoreObject playerObject, Wizard wizard) {
        // Already in a fight (a creature saw the player first): the creatures named to fight in it still join.
        if (!wizard.IsInDuel && !wizard.IsInCombatGrace) {
            var target = QueryTaggedTarget(zoneActor) ?? AskOrDefault(zoneActor.Ask<ZONE_102_PROTOCOL.MSG_QUERYNEARESTDUELTARGETRSP>(
                new ZONE_102_PROTOCOL.MSG_QUERYNEARESTDUELTARGET { PlayerGameObject = playerObject }, s_aggroTargetTimeout));
            if (target?.CreatureActor is null) {
                Logger.Debug("No dueling creature in aggro range; skipping combat initiation.");
                return;
            }

            zoneActor.Tell(new ZONE_102_PROTOCOL.MSG_REQUESTCOMBATSIGIL {
                StartingParticipants = new Dictionary<IActorRef, CoreObject> {
                    { playerActor, playerObject },
                    { target.CreatureActor, target.CreatureObject },
                },
            });
        }

        // The zone takes this after the fight's start, so the sigil is already running it.
        var tags = MonsterTags.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (tags.Count > 0) {
            zoneActor.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Messages = [new ZONE_102_PROTOCOL.MSG_PULLTAGGEDINTODUEL { MonsterTags = tags, PlayerActor = playerActor }],
                Targets = ZoneBroadcastTarget.Paths,
            });
        }
    }

    /// <summary>
    /// The first named creature that answers, in the result's order (a boss before its minions); null if the
    /// result names none, or all of them are gone or defeated.
    /// </summary>
    private ZONE_102_PROTOCOL.MSG_QUERYNEARESTDUELTARGETRSP QueryTaggedTarget(IActorRef zoneActor) {
        foreach (var tag in MonsterTags) {
            var response = AskOrDefault(zoneActor.Ask<ZONE_102_PROTOCOL.MSG_QUERYNEARESTDUELTARGETRSP>(
                new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                    Messages = [new ZONE_102_PROTOCOL.MSG_QUERYTAGGEDDUELTARGET { MonsterTag = tag }],
                    Targets = ZoneBroadcastTarget.Paths,
                }, s_taggedTargetTimeout));
            if (response?.CreatureActor is not null) {
                return response;
            }
        }

        return null;
    }

    private IEnumerable<string> MonsterTags
        => (Result.m_monsterTags ?? []).Select(tag => tag.ToString()).Where(tag => !string.IsNullOrEmpty(tag));

    private static TResponse AskOrDefault<TResponse>(Task<TResponse> ask) where TResponse : class {
        try {
            return ask.Result;
        }
        catch (AggregateException ex) when (ex.InnerException is AskTimeoutException) {
            return null;
        }
    }

}
