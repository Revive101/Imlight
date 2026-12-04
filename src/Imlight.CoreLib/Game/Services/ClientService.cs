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
 * CLIENT SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages client connection lifecycle, handling disconnection and logout 
 * processes for game server sessions.
 * 
 * USAGE EXAMPLE:
 * Internal service for managing client connection state and graceful 
 * disconnection mechanisms.
 * 
 * NOTE:
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Requirements;
using Imlight.CoreLib.Game.Requirements.Contexts;
using Imlight.Common;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Collections;

namespace Imlight.CoreLib.Game.Services;

internal class ClientService(SessionActor sessionActor) : MessageService(sessionActor) {
    
    private static readonly TimeSpan s_instanceQueryTimeout = TimeSpan.FromSeconds(2);

    protected static Props Props(SessionActor parentActor) 
        => Akka.Actor.Props.Create(() => new ClientService(parentActor));

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT))]
    private void ReceiveClientDisconnect() {
        Logger.Debug("Session {SessionId} asked to disconnect.", Logger.Args(SessionActor.SessionID));

        SendToSocket(new GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT());

        Logger.Debug("Session {SessionId} disconnect confirmed.", Logger.Args(SessionActor.SessionID));

        // The client closes its end of the connection after the echo, so the server does not close first.
        CloseSessionAfterClient();
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_QUERY_LOGOUT))]
    private void ReceiveQueryLogout(GAME_5_PROTOCOL.MSG_QUERY_LOGOUT message) {
        Logger.Debug("Session {SessionId} asked to log out.", Logger.Args(SessionActor.SessionID));

        // The flag makes the client warn the player that logging out leaves the dungeon.
        var isDungeon = QueryIsDungeon(SessionActor.GetZoneActor(), SessionActor.SessionID);
        SendToSocket(new GAME_5_PROTOCOL.MSG_QUERY_LOGOUT { IsInstance = isDungeon });

        Logger.Debug("Session {SessionId} logout answered (in a dungeon: {IsDungeon}).",
            Logger.Args(SessionActor.SessionID, isDungeon));
    }

    /// <summary>
    /// The client asks the server about a requirement it cannot judge itself, such as whether a quest is complete:
    /// a tutorial tip's and other client-side checks. The answer echoes the request. Response 0 means met: the client
    /// sets 1 itself when it cannot write the requirement, so answering 1 for met would show every tip whose quest was
    /// not done.
    /// </summary>
    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_REQASKSERVER))]
    private void ReceiveReqServer(GAME_5_PROTOCOL.MSG_REQASKSERVER message) {
        var wizard = GetActiveWizard();
        byte[] data = message.Requirement;
        if (wizard is null || data is null || data.Length == 0) {
            return;
        }

        if (!TryReadAskedRequirement(data, out var requirement)) {
            if (!s_reportedUnreadableAsk) {
                s_reportedUnreadableAsk = true;
                Logger.Warning("A requirement the client asked about could not be read, so it is answered as not met. This is logged once. Data: {Data}",
                    Logger.Args(Convert.ToHexString(data)));
            }

            Reply(message, data, met: false);

            return;
        }

        // The answer is the requirement's own result: the client applies its NOT, and its list's operators, itself.
        var list = requirement as RequirementList ?? new RequirementList { m_requirements = [requirement] };
        var context = new GenericRequirementContext(list, SessionActor.ActorRef, GetActiveGameObject(), wizard,
            SessionActor.GetZoneActor());
        var met = requirement is RequirementList
            ? RequirementDispatcher.EvaluateRequirements(list, context)
            : RequirementDispatcher.EvaluateIndividualRequirement(requirement, context);

        Logger.Debug("The client asked about {Requirement} {Detail}(NOT {Not}, request {RequestId}): {Met}.",
            Logger.Args(requirement.GetType().Name, Describe(requirement), requirement.m_applyNOT, message.RequestID, met));

        Reply(message, data, met);

        void Reply(GAME_5_PROTOCOL.MSG_REQASKSERVER ask, byte[] asked, bool met)
            => SendToSocket(new GAME_5_PROTOCOL.MSG_REQASKSERVER {
                RequestID = ask.RequestID,
                Requirement = asked,
                Response = met ? 0u : 1u,
            });
    }

    private static bool s_reportedUnreadableAsk;

    private static string Describe(Requirement requirement) => requirement switch {
        ReqHasEntry entry => entry.m_isQuestRegistry
            ? $"'{entry.m_questName}' '{entry.m_entryName}' "
            : $"'{entry.m_entryName}' ",
        _ => "",
    };

    private static bool TryReadAskedRequirement(byte[] data, out Requirement requirement) {
        // The client writes the requirement with its public fields, as it does other objects it sends.
        foreach (var mask in s_askMasks) {
            var serializer = new ObjectSerializer(Versionable: false, Behaviors: SerializerFlags.None);
            try {
                if (serializer.Deserialize<Requirement>(data, mask, out requirement) && requirement is not null) {
                    return true;
                }
            }
            catch (Exception) {
                // Try the next mask.
            }
        }

        requirement = null;

        return false;
    }

    private static readonly uint[] s_askMasks = [(uint) PropertyFlags.Prop_Public, (uint) PropertyFlags.Prop_Save];

    /// <summary>
    /// A dungeon, not just a private copy of a zone: a quest's own instance (a room a boss waits in) is left on
    /// logout without the dungeon warning. A dungeon's zone lists its dungeon quests, or one of
    /// its instance's zones holds a quest that must be finished in it, as DungeonService tells a run.
    /// </summary>
    private static byte QueryIsDungeon(IActorRef zoneActor, ushort sessionId) {
        if (zoneActor is null) {
            return 0;
        }

        try {
            var rsp = zoneActor.Ask<ZONE_102_PROTOCOL.MSG_QUERYINSTANCEQUESTSRSP>(
                new ZONE_102_PROTOCOL.MSG_QUERYINSTANCEQUESTS(), s_instanceQueryTimeout).Result;
            if (!rsp.IsInstance) {
                return 0;
            }

            if (DungeonQuestIndex.GetQuestsForZones(rsp.Zones).Count > 0) {
                return 1;
            }

            var data = zoneActor.Ask<ZONE_102_PROTOCOL.MSG_QUERYZONEDATARSP>(
                new ZONE_102_PROTOCOL.MSG_QUERYZONEDATA(), s_instanceQueryTimeout).Result.ZoneData;

            return (byte) (data?.m_encounterNames is { Count: > 0 } ? 1 : 0);
        }
        catch (Exception ex) {
            Logger.Warning("Session {SessionId} could not ask its zone whether it is a dungeon, so the logout treats it as open world. {Exception}", Logger.Args(sessionId, ex));

            return 0;
        }
    }

}
