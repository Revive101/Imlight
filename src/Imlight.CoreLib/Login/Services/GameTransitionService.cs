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
 * GAME TRANSITION SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages the process of transitioning a player from the login server 
 * to the appropriate game server, handling character selection and 
 * initial game server connection logic.
 * 
 * USAGE EXAMPLE:
 * 
 * NOTE:
 * 
 * TODO:
 * - Source LoginServer name from configuration instead of hardcoding
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 11/25/2026
 */

using System;
using Akka.Actor;
using Imcodec.IO;
using Imcodec.Math;
using Imcodec.MessageLayer.Generated;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.Housing.Access;
using Imlight.CoreLib.Game.Housing.Houses;
using Imlight.CoreLib.Game.Housing.Items;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Login.Services;

internal class GameTransitionService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const string MinigameWorldPrefix = "ThePhantomZoneWorld/";

    private const int GetZoneForCharacterFailed = 358102972;
    private const int NoZonesAvailable = 2045324626;

    private static readonly TimeSpan s_gameServerAskTimeout = TimeSpan.FromSeconds(15);

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new GameTransitionService(parentActor));

    [MessageHandler(typeof(LOGIN_7_PROTOCOL.MSG_REQUESTSERVERLIST))]
    private void ReceiveRequestServerList(LOGIN_7_PROTOCOL.MSG_REQUESTSERVERLIST message) {
        // Signal to the client that the server list is available.
        // MSG_SERVERLIST has no payload — it's just a protocol acknowledgment.
        SendToSocket(new LOGIN_7_PROTOCOL.MSG_SERVERLIST());
    }

    [MessageHandler(typeof(LOGIN_7_PROTOCOL.MSG_SELECTCHARACTER))]
    private void ReceiveSelectCharacter(LOGIN_7_PROTOCOL.MSG_SELECTCHARACTER message) {
        SendToSocket(new LOGIN_7_PROTOCOL.MSG_CHARACTERSELECTED() {
            PrepPhase = 1,
        });

        // If the socket account cannot be found, send the client an error.
        var account = GetSocketAccount();
        if (account is null) {
            Logger.Warning("SessionActor {SessionId} selected a character before its account was signed in.",
                Logger.Args(SessionActor.SessionID));
            SendErrorToSocket();
            
            return;
        }

        // If the given character does not exist on this account, send the client an error.
        var character = account.GetCharacter(message.CharID);
        if (character is null) {
            Logger.Warning("SessionActor {SessionId} account {Id} attempted to get character {CharId} it didn't have.",
                Logger.Args(SessionActor.SessionID, account.AccountId, message.CharID));
            SendErrorToSocket(GetZoneForCharacterFailed);
            
            return;
        }

        // Enqueue the session actor onto the game server and create a session key.
        var gameServer = GetGameServer();
        if (gameServer?.ActorRef is null) {
            Logger.Error("SessionActor {SessionId} found no game server for character {CharId}.",
                Logger.Args(SessionActor.SessionID, character.CharId));
            SendErrorToSocket(NoZonesAvailable);

            return;
        }

        var serverEnqueueResult = (LOGIN_7_PROTOCOL.MSG_CHARACTERSELECTED) SessionActor.EnqueueToServer(gameServer.ActorRef);
        var allocatedKey = CreateSessionKey(gameServer.ActorRef, account);

        var wizardName = character.PlayerNameBehavior.GetWizardName();
        Logger.Information("Sending wizard {name} to game server {IP}:{Port}.",
            Logger.Args(wizardName, gameServer.IP, gameServer.Port));

        var (zoneName, location) = TryLeaveArena(character, out var arenaZone, out var arenaLocation)
            ? (arenaZone, arenaLocation)
            : (DetermineZone(character), DetermineLocation(character));

        var charSelectedMsg = new LOGIN_7_PROTOCOL.MSG_CHARACTERSELECTED() {
            // Set details about the game server.
            IP = gameServer.IP,
            TCPPort = gameServer.Port,
            UDPPort = gameServer.Port,
            Key = allocatedKey,                   // Login server -> game server session key.
            PrepPhase = 0,                        // (0|1): Player is in queue.
            Slot = 0,                             // The player's position in said queue.
            LoginServer = "Imlight.Login",        // TODO: This should be sourced from elsewhere.

            // Set details about the character.
            UserID = account.AccountId,
            CharID = character.CharId,
            ZoneID = new GID((ulong) gameServer.Port),
            ZoneName = zoneName,
            Location = location,
        };

        // Cache the message if the player is queued.
        if (serverEnqueueResult.PrepPhase > 0) {
            SessionActor.CachedDequeueMessage = charSelectedMsg;
            SendToSocket(serverEnqueueResult);
        }
        else {
            // There is no queue. Send the message to the game server.
            SendToSocket(charSelectedMsg);
        }
    }

    private SERVER_100_PROTOCOL.MSG_SERVERINFO GetGameServer() {
        var msg = new SERVER_100_PROTOCOL.MSG_GETBESTSERVER();

        try {
            // The pool queries every game server for up to 10 s before it answers.
            return SessionActor.ServerRef
                .Ask<SERVER_100_PROTOCOL.MSG_SERVERINFO>(msg, s_gameServerAskTimeout)
                .Result;
        }
        catch (Exception e) {
            Logger.Error("SessionActor {SessionId} could not get a game server. {Exception}",
                Logger.Args(SessionActor.SessionID, e.GetBaseException().Message));

            return null;
        }
    }

    private ByteString CreateSessionKey(ICanTell gameServerRef, Account account) {
        var msg = new SERVER_100_PROTOCOL.MSG_CREATEKEY() {
            Account = account
        };

        return gameServerRef.Ask<SERVER_100_PROTOCOL.MSG_CREATEKEYRSP>(msg, s_gameServerAskTimeout)
            .Result
            .Key;
    }

    private void SendErrorToSocket(int errorCode = 1) {
        var msg = new LOGIN_7_PROTOCOL.MSG_CHARACTERSELECTED() { Error = errorCode };
        SendToSocket(msg);
    }

    private string DetermineZone(Wizard wizard) {
        // The player may have logged out in a zone we can't put them back into.
        if (!IsUnreachableOnLogin(wizard.Zone)) {
            return wizard.Zone;
        }

        // A transfer started inside a minigame or house zone also saves that zone as the previous one.
        return string.IsNullOrEmpty(wizard.PreviousZone) || IsUnreachableOnLogin(wizard.PreviousZone)
            ? ConfigurationManager.Settings["Character.StartingZone"]
            : wizard.PreviousZone;
    }

    // A Monstrodome's arena is the owner's instance, entered from their house, and a login carries no house: the player
    // leaves it as they would the house they came from, to that house's world hub (the Commons for Wizard City's).
    private static bool TryLeaveArena(Wizard wizard, out string zone, out string location) {
        zone = location = null;
        if (!Monstrodome.IsArenaZone(wizard.Zone)) {
            return false;
        }

        // The way back remembered on entering is not used: the login goes to the hub instead.
        Monstrodome.TryTakeReturn(wizard.CharId, out _, out _);

        if (HouseExits.TryResolve(wizard.PreviousZone, out zone, out location)) {
            return true;
        }

        zone = ConfigurationManager.Settings["Character.StartingZone"];
        location = "Start";

        return true;
    }

    private static bool IsMinigameZone(string zone)
        => zone?.StartsWith(MinigameWorldPrefix) == true;

    private static bool IsUnreachableOnLogin(string zone) {
        // A house needs its lot from the Home button, and a login carries none.
        return IsMinigameZone(zone) || HouseZoneIndex.IsHouseZone(zone);
    }

    private string DetermineLocation(Wizard wizard) {
        if (wizard.Location == Vector3.Zero) {
            return "Start";
        }

        // The player may have logged out in a zone we can't put them back into.
        if (IsUnreachableOnLogin(wizard.Zone)) {
            return "Start";
        }

        return Util.GetCompactStringFromVector(wizard.Location, wizard.Orientation);
    }

}
