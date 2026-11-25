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
 * ZONE SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages zone interactions, player transfers, and zone-specific 
 * mechanics within the game server session.
 * 
 * USAGE EXAMPLE:
 * Internal service handling complex zone transition, spawning, 
 * and player management processes.
 * 
 * NOTE:
 * 
 * TODO:
 * 
 * Created by: Jooty, Jeff
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.CoreObject;
using Imcodec.Cryptography;
using Imcodec.MessageLayer;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Housing.Access;
using Imlight.CoreLib.Game.Housing.Houses;
using Imlight.CoreLib.Game.Housing;
using Imlight.CoreLib.Game.Sigils;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Shared.Character;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Services;

internal class ZoneService(SessionActor sessionActor) : MessageService(sessionActor), IHouseZoneHost {

    private const int ZONE_REMOVAL_WAIT_TIME_IN_SECONDS = 8;
    private const int ZONE_HEAL_TICK_INTERVAL_IN_SECONDS = 5;
    private const float TELEPORT_EFFECTS_TIME = 2.0f;
    private const string ENTER_ZONE_EVENT_NAME = "EnterZone";
    private const string CANTRIP_RANK_EVENT_PREFIX = "CantripRank_";
    private const string DIALOG_ENTRY_EVENT_COMPLETION = "ENTRY";

    // The official server sends MSG_SERVERTRANSFER about 400 ms after the ACK; saving the wizard adds about 50 ms.
    private const int ZoneTransferDelayMs = 350;

    private const string DEED_ZONE_TIMEOUT_KEY = "deedzone-timeout";
    private const string BACKPACK_FULL_FOR_HOUSE_TEXT = "Your backpack is full. Make room for your house deed and try again.";
    private readonly uint _resetStateId = StringHash.Compute("Unremarkable");
    private readonly uint _teleportStateId = StringHash.Compute("Teleport");

    public IActorRef ZoneActor;

    private readonly TimeSpan _zoneRemovalWaitTime = TimeSpan.FromSeconds(ZONE_REMOVAL_WAIT_TIME_IN_SECONDS);
    private readonly bool _randomBackflips
        = ConfigurationManager.Settings["April Fools.RandomBackFlips"].AsBool();
    private readonly ZoneTransferGate _transferGate = new();
    private uint _currentDynamicZoneId;
    private HouseZoneHandshake _houseZone;

    private const string SIGIL_ENTER_TIMER_KEY = "sigilenter";
    private const float SIGIL_COUNTDOWN_SECONDS = 10.0f;
    private const float SIGIL_YAW_ERROR_COMPENSATION = 1.58f; // Gamebryo yaw compensation
    private ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY _activeSigilEntry;

    // A door out of a dungeon waits for the client's confirmation; the door's trigger fires again and again while the
    // player stands in it, so the question is asked again only after a while.
    private const string EXIT_PROMPT_KEY = "GUI_InstanceExit";
    // The client answers only "yes", so a declined prompt is known only by time: long enough that one walk into the
    // door asks once, short enough that walking back in asks again.
    private static readonly TimeSpan s_exitPromptRepeat = TimeSpan.FromSeconds(2);
    private ZONE_102_PROTOCOL.MSG_ZONETRANSFER _pendingExit;
    private DateTime _pendingExitAsked;

    private readonly CoreObjectSerializer _effectSerializer = new(
        versionable: false,
        behaviors: SerializerFlags.None
    );
    private readonly CoreObjectSerializer _zoneObjectSerializer = new(
        versionable: false,
        behaviors: SerializerFlags.None
    );

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new ZoneService(parentActor));

    private HouseZoneHandshake HouseZone => _houseZone ??= new HouseZoneHandshake(this);

    protected override void OnPreDispose() {
        var gameObj = GetActiveGameObject();
        if (gameObj is null) {
            base.OnPreDispose();
            return;
        }

        var globalId = gameObj.m_globalID;

        // If the zone reference is not null, we'll tell the zone to remove the player. The service is going away,
        // so it sends no sender and the zone sends no reply.
        ZoneActor?.Tell(new ZONE_102_PROTOCOL.MSG_REMOVEPLAYER() {
            PlayerActor = SessionActor.ActorRef,
            GlobalId = globalId,
            MobileId = gameObj.m_nMobileID,
        }, ActorRefs.NoSender);
        ZoneActor = null;

        // Remove the player from the online player collection.
        OnlinePlayerCollection.RemoveOnlinePlayer(SessionActor.SessionID);

        base.OnPreDispose();
    }

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_ATTACHCOMPLETE))]
    private void ReceivePostAttach(SERVICE_101_PROTOCOL.MSG_ATTACHCOMPLETE message) {
        // Teleport effects that ran out are no longer the player's (the list lives as long as the server does).
        RemoveNamedEffects("CantGoHome", onlyExpired: true);
        RemoveNamedEffects("RecallHome", onlyExpired: true);

        // Send immediate effects.
        var wizard = GetActiveWizard();
        var timeHomeLastClicked = DateTimeOffset.FromUnixTimeSeconds(wizard.TimeHomeLastClicked);
        var timeDifference = DateTimeOffset.UtcNow.Subtract(timeHomeLastClicked);

        if (timeDifference.TotalSeconds < 30) {
            SendCantGoHomeEffect(timeHomeLastClicked);
        }

        var postEventMsg = new ZONE_102_PROTOCOL.MSG_POSTEVENT {
            EventName = ENTER_ZONE_EVENT_NAME,
            PlayerActor = SessionActor.ActorRef,
            PlayerGameObject = GetActiveGameObject()
        };
        ZoneActor.Tell(postEventMsg);

        var crownMsg = new WIZARD_12_PROTOCOL.MSG_CROWNBALANCE {
            Failure = 0,
            TotalCrowns = wizard.Account.Crowns,
            CharacterID = wizard.CharId,
            CacheBalanceForCSSegmentation = 1
        };
        SendToSocket(crownMsg);

        return;
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_CROWNBALANCE))]
    private void ReceiveCrownBalance(WIZARD_12_PROTOCOL.MSG_CROWNBALANCE message) {
        var wizard = GetActiveWizard();
        if (wizard == null) {
            return;
        }

        message.TotalCrowns = wizard.Account.Crowns;
        message.CharacterID = wizard.CharId;
        SendToSocket(message);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_POSTZONEEVENTFROMCLIENT))]
    private void ReceivePostZoneEventFromClient(GAME_5_PROTOCOL.MSG_POSTZONEEVENTFROMCLIENT message) {
        // An event the client's own scripting posts (e.g. the end of a cutscene): quest goals that list it
        // in their generic events complete for every player in the zone.
        if (string.IsNullOrEmpty(message.EventName) || ZoneActor is null) {
            return;
        }

        ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Messages = [new ZONE_102_PROTOCOL.MSG_ZONEEVENTFORQUESTS { EventName = message.EventName }],
            Targets = ZoneBroadcastTarget.Players,
        });
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_COMPLETEDIALOG))]
    private void ReceiveCompleteDialog(WIZARD_12_PROTOCOL.MSG_COMPLETEDIALOG message) {
        // A dialog entry with an m_dialogEvent is reported as CompletionType "ENTRY" when the client reaches
        // it. Live posts that event to the zone, where triggers act on it (e.g. Bartleby's mouth opening).
        string completionType = message.CompletionType;
        string entryEvent = message.EntryEvent;
        if (!string.Equals(completionType, DIALOG_ENTRY_EVENT_COMPLETION, StringComparison.OrdinalIgnoreCase)
            && GetActiveGameObject() is { } player) {
            PendingSpeeches.End(player.m_globalID.Full);
        }

        if (!string.Equals(completionType, DIALOG_ENTRY_EVENT_COMPLETION, StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrEmpty(entryEvent) || ZoneActor is null) {
            return;
        }

        // "CantripRank_<n>": the wizard becomes Rank n in Cantrips if lower, which shows the HUD's cantrip (wand) button
        // (Imlight's convention, for a dialog line's `event`). The client reports a line's event as it leaves the line,
        // so the button is there for the line after it.
        if (entryEvent.StartsWith(CANTRIP_RANK_EVENT_PREFIX, StringComparison.Ordinal)) {
            if (byte.TryParse(entryEvent.AsSpan(CANTRIP_RANK_EVENT_PREFIX.Length), out var rank)
                && GetActiveWizard() is { } novice && novice.GameStats.m_cantripLevel < rank) {
                novice.UpdateCantripLevel(rank);
                CantripService.SendCantripState(SessionActor.ActorRef, novice);
            }

            return;
        }

        ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_POSTEVENT {
            EventName = entryEvent,
            PlayerActor = SessionActor.ActorRef,
            PlayerGameObject = GetActiveGameObject()
        });
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONETRANSFER))]
    private void ReceiveZoneTransferRequest(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message) {
        // A door out of the player's dungeon: the client asks "If you leave a Dungeon you will lose all your
        // progress..." first, and answers with the same message when the player agrees.
        if (message.FromTrigger && !message.ExitConfirmed
            && DungeonRuns.IsExit(GetActiveWizard()?.CharId ?? 0, GetActiveWizard()?.Zone, message.DestinationZone)) {
            var asked = _pendingExit is not null && DateTime.UtcNow - _pendingExitAsked < s_exitPromptRepeat;
            _pendingExit = message;
            if (!asked) {
                _pendingExitAsked = DateTime.UtcNow;
                SendToSocket(new WIZARD_12_PROTOCOL.MSG_EXITCONFIRMTELEPORT {
                    ZoneCRC = StringHash.Compute(GetActiveWizard().Zone),
                    PromptKey = EXIT_PROMPT_KEY,
                });
                Logger.Debug("Asked character {CharId} to confirm leaving their dungeon for {Zone}.",
                    Logger.Args(GetActiveWizard().CharId, message.DestinationZone));
            }

            return;
        }

        if (_transferGate.IsQueued) {
            Logger.Debug("Refused a transfer to {Zone} for character {CharId}: a transfer is already in progress, gate {State}.",
                Logger.Args(message.DestinationZone, GetActiveWizard()?.CharId, _transferGate.State));

            return;
        }

        // A trigger or a script that teleports into a house zone names no lot, so the player's own house in that zone is used.
        if (message.SendToClient && message.HouseEntry is null && HouseZoneIndex.IsHouseZone(message.DestinationZone)
            && !TryUseOwnHouse(message)) {
            return;
        }

        // The client loads a house zone from the entry, so every way into a house has to bring one for that zone.
        if (message.SendToClient && !HouseZoneHandshake.IsValidTransfer(message.HouseEntry, message.DestinationZone)) {
            Logger.Warning("Session {SessionId} refused a transfer to {Zone}: the house entry {Entry} does not fit.",
                Logger.Args(SessionActor.SessionID, message.DestinationZone, message.HouseEntry?.Zone));
            InformGameClient("You cannot travel to that house.", true);

            return;
        }

        // Sending the server transfer request to the server will allocate and load the zone.
        var zoneDetails = AskServer<ZONE_102_PROTOCOL.MSG_ZONETRANSFERRSP>(message);
        var failed = zoneDetails.ErrorCode != 0;
        if (failed) {
            // The server has returned an error code. This means the zone transfer failed.
            InformGameClient("Failed to transfer to zone: " + zoneDetails.ErrorMessage, true);
        }

        // Only the attach asks for the zone details; every other transfer is told and expects no reply.
        if (!message.SendToClient) {
            ReplyToAttachTransfer(zoneDetails, failed);

            return;
        }

        if (failed) {
            return;
        }

        // Check if the destination zone is the same as the current zone. If so, just teleport the player.
        var wizard = GetActiveWizard();
        if (message.DestinationZone == wizard.Zone && message.HouseLotGid == wizard.AttachedLotGid) {
            // A named location is only known to the zone, which answered with the spot it stands for.
            DoTeleport(Util.GetCompactStringFromVector(zoneDetails.Location, new Imcodec.Math.Vector3(0, 0, zoneDetails.Orientation)));

            return;
        }

        ReadyClientForZoneTransfer(message);
    }

    private void ReplyToAttachTransfer(ZONE_102_PROTOCOL.MSG_ZONETRANSFERRSP zoneDetails, bool failed) {
        // The zone is being loaded for MSG_ATTACH, so the client is already prepared for the zone transfer.
        if (!failed) {
            SetZone(zoneDetails.ZoneActorRef);
            _currentDynamicZoneId = zoneDetails.DynamicZoneId;
        }

        Sender.Tell(zoneDetails);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_ZONETRANSFERACK))]
    private void ReceiveZoneTransferAck(GAME_5_PROTOCOL.MSG_ZONETRANSFERACK message) {
        // The client has accepted the zone transfer. We can now send the server transfer message.
        var previous = _transferGate.State;
        var accepted = _transferGate.TryAck();
        LogTransferStep("ZONETRANSFERACK received", previous, accepted);
        if (accepted) {
            DoZoneTransfer();
        }
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_ZONETRANSFERNACK))]
    private void ReceiveZoneTransferNack(GAME_5_PROTOCOL.MSG_ZONETRANSFERNACK message) {
        // The client has denied the zone transfer.
        Logger.Debug("The client refused the zone transfer.");
        var previous = _transferGate.State;
        var accepted = _transferGate.TryNack();
        LogTransferStep("ZONETRANSFERNACK received", previous, accepted);
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_EXITCONFIRMTELEPORT))]
    private void ReceiveExitConfirmTeleport(WIZARD_12_PROTOCOL.MSG_EXITCONFIRMTELEPORT message) {
        var pending = _pendingExit;
        _pendingExit = null;
        if (pending is null) {
            return;
        }

        Logger.Debug("Character {CharId} confirmed leaving their dungeon.", Logger.Args(GetActiveWizard()?.CharId));
        pending.ExitConfirmed = true;
        ReceiveZoneTransferRequest(pending);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY))]
    private void ReceiveStartSigilEntry(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY message) {
        if (_transferGate.IsQueued || _activeSigilEntry is not null) {
            Logger.Debug("Refused the sigil entry to {Zone} for character {CharId}: a transfer is already in progress, gate {State}, sigil entry active {SigilActive}.",
                Logger.Args(message.DestinationZone, GetActiveWizard()?.CharId, _transferGate.State, _activeSigilEntry is not null));
            // A minigame sigil already seated the player, so it gets the seat back.
            message.SigilRef?.Tell(new ZONE_102_PROTOCOL.MSG_SIGILOCCUPANTLEFT { CharId = GetActiveWizard().CharId });

            return;
        }

        if (string.IsNullOrEmpty(message.DestinationZone)) {
            return;
        }

        // Force a dismount.
        SessionActor.ActorRef.Tell(
            new ZONE_102_PROTOCOL.MSG_ENFORCEINTERIORMOUNT { Force = true }
        );

        _activeSigilEntry = message;

        SnapPlayerToSigilFace(message);
        StartSigilCountdown(message);

        Logger.Debug("Dungeon sigil countdown started for '{Zone}'.",
            Logger.Args(message.DestinationZone));
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_SIGILPARTNERJOINED))]
    private void ReceiveSigilPartnerJoined(ZONE_102_PROTOCOL.MSG_SIGILPARTNERJOINED message) {
        if (_activeSigilEntry?.SigilRef is null) {
            return;
        }

        _activeSigilEntry.PartnerCharId = message.PartnerCharId;
        _activeSigilEntry.RoomOwnerCharId = message.RoomOwnerCharId;
        StartSigilCountdown(_activeSigilEntry);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_SIGILPARTNERLEFT))]
    private void ReceiveSigilPartnerLeft(ZONE_102_PROTOCOL.MSG_SIGILPARTNERLEFT message) {
        if (_activeSigilEntry?.SigilRef is null) {
            return;
        }

        _activeSigilEntry.PartnerCharId = 0;
        _activeSigilEntry.RoomOwnerCharId = 0;
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_SIGILENTER))]
    private void ReceiveSigilEnter(ZONE_102_PROTOCOL.MSG_SIGILENTER message) {
        if (_activeSigilEntry is null) {
            return;
        }

        var wizard = GetActiveWizard();
        var gameObj = GetActiveGameObject();
        if (wizard is null || gameObj is null) {
            return;
        }

        // If the player walked off the pad during the countdown and the client's walk-off cancel never
        // arrived, drop the transfer instead of yanking them from across the street.
        var pad = Util.GetVectorFromCompactString(_activeSigilEntry.SigilLoc);
        var pos = wizard.Location;
        var dx = pad.X - pos.X;
        var dy = pad.Y - pos.Y;
        var dz = pad.Z - pos.Z;
        if ((dx * dx) + (dy * dy) + (dz * dz) > (_activeSigilEntry.Radius * _activeSigilEntry.Radius)) {
            CancelSigilCountdown();

            return;
        }

        var entry = _activeSigilEntry;
        _activeSigilEntry = null;
        var roomOwner = entry.RoomOwnerCharId != 0 ? entry.RoomOwnerCharId : wizard.CharId;
        // Return to where the player stood on the pad: the pad's own location is the sigil object's, inside its
        // collision, which leaves the player stuck on coming back.
        var returnLocation = Util.GetCompactStringFromVector(wizard.Location, wizard.Orientation);
        // A dungeon run waiting outside for the player is entered again as it is.
        var resuming = entry.SigilRef is null && DungeonRuns.CanResume(wizard.CharId, entry.DestinationZone);
        if (entry.SigilRef is null) {
            // A dungeon sigil: a dungeon run starts, which leaving through the sigil's zone resets (DungeonService).
            TellOtherServices(new SERVICE_101_PROTOCOL.MSG_DUNGEONENTERING {
                DestinationZone = entry.DestinationZone,
                OwnerCharId = roomOwner,
                ReturnZone = wizard.Zone,
                ReturnLocation = returnLocation,
            });
        }
        else {
            entry.SigilRef.Tell(new ZONE_102_PROTOCOL.MSG_SIGILOCCUPANTLEFT { CharId = wizard.CharId, Entered = true });
            TellOtherServices(new ZONE_102_PROTOCOL.MSG_SIGILROOMENTERING {
                DestinationZone = entry.DestinationZone,
                RoomOwnerCharId = roomOwner,
                PartnerCharId = entry.PartnerCharId,
                ReturnZone = wizard.Zone,
                ReturnLocation = returnLocation,
            });
        }

        Logger.Debug("Entering dungeon instance '{Zone}' (owner {CharId}).",
            Logger.Args(entry.DestinationZone, roomOwner));

        // A shared instance is not reset: the other player may already be in it.
        var tpMsg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = entry.DestinationZone,
            DestinationLocation = entry.DestinationLoc,
            SendToClient = true,
            IsPrivate = true,
            OwnerCharId = roomOwner,
            ResetInstance = entry.PartnerCharId == 0 && !resuming,
        };

        SendTeleportEffects();
        ReceiveZoneTransferRequest(tpMsg);
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_LEAVESIGILTIMERWAITING))]
    private void ReceiveLeaveSigilTimerWaiting(WIZARD_12_PROTOCOL.MSG_LEAVESIGILTIMERWAITING message) {
        if (_activeSigilEntry is null) {
            return;
        }

        Logger.Debug("The player left the dungeon sigil pad, so the countdown is cancelled.");
        CancelSigilCountdown();
    }


    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_PATCHINGBLOCKED))]
    private void ReceivePatchingBlocked(WIZARD_12_PROTOCOL.MSG_PATCHINGBLOCKED message) {
        var previous = _transferGate.State;
        var accepted = _transferGate.TryNack();
        LogTransferStep("PATCHINGBLOCKED received", previous, accepted);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_RETRYTELEPORT))]
    private void ReceiveRetryTeleport(GAME_5_PROTOCOL.MSG_RETRYTELEPORT message) {
        var previous = _transferGate.State;
        var accepted = _transferGate.TryRetry();
        LogTransferStep("RETRYTELEPORT received", previous, accepted);
        if (accepted) {
            DoZoneTransfer();
        }
    }

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_ZONEHOP))]
    private void ReceiveZoneHop(WIZARD2_53_PROTOCOL.MSG_ZONEHOP message) {
        // This message is sent when the client has enabled classic mode and wants to reload their current zone.
        var character = GetActiveWizard();

        var previous = _transferGate.State;
        if (!_transferGate.TryRequest()) {
            LogTransferStep("ZONEHOP ignored", previous, false);

            return;
        }

        var zoneTransferRequestMessage = new GAME_5_PROTOCOL.MSG_ZONETRANSFERREQUEST {
            ZoneName = character.Zone,
            SendAck = 0
        };
        SendToSocket(zoneTransferRequestMessage);

        character.QueuedZoneName = character.Zone;
        character.QueuedZoneLocation = Util.GetCompactStringFromVector(character.Location, character.Orientation);
        character.QueuedLotGid = character.AttachedLotGid;
        LogTransferStep("ZONETRANSFERREQUEST sent", previous, true);
    }

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_UPDATETELEPORTEFFECT))]
    private void ReceiveUpdateTeleportEffect(WIZARD2_53_PROTOCOL.MSG_UPDATETELEPORTEFFECT message) {
        var wizard = GetActiveWizard();
        if (wizard is null) {
            return;
        }

        var equippedEffect = wizard.MagicSchoolBehavior?.EquippedTeleportEffect ?? 0;
        message.PlayerGID = wizard.GameObjectID;
        message.TeleportEffect = equippedEffect;

        if (ZoneActor is not null && equippedEffect != 0) {
            ReceiveZoneBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Message = message,
                Selfless = true,
                Sender = SessionActor.ActorRef,
                Targets = ZoneBroadcastTarget.Players,
            });
        }
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_GOHOME))]
    private void ReceiveGoHome(WIZARD_12_PROTOCOL.MSG_GOHOME message) {
        // This button and the GotoDorm button are locked client-side until level 2.
        // jooty, again? cmon man
        // this teleports the wizard to the world hub, NOT their home/dorm. for that you want MSG_GOTODORM. goofy ahh naming scheme
        var wizard = GetActiveWizard();
        var currentZone = wizard.Zone;

        // A visitor the owner sends away answers with this message too, so a house zone leaves the way its exit trigger does.
        if (!HouseExits.TryResolve(currentZone, out var destinationZone, out var destinationLocation)) {
            var zoneMap = WorldHubZones.GetHubForZone(currentZone);
            if (zoneMap is null) {
                Logger.Warning("Zone {Zone} has no world hub, so the go home button does nothing there.",
                    Logger.Args(currentZone));

                return;
            }

            destinationZone = zoneMap.m_hubZone;
            destinationLocation = zoneMap.m_location;
        }

        SendTeleportEffects();

        var tpmsg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = destinationZone,
            DestinationLocation = destinationLocation,
            SendToClient = true,
            OwnerCharId = wizard.CharId,
        };

        wizard.SetTimeHomeLastClicked(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        var delay = TimeSpan.FromSeconds(TELEPORT_EFFECTS_TIME);
        Timers.StartSingleTimer("zonetransfer", tpmsg, delay);
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_GOTODORM))]
    private void ReceiveGotoHouse(WIZARD_12_PROTOCOL.MSG_GOTODORM message) {
        // This button and the GoHome button are locked client-side until level 2.
        // jooty, again? cmon man
        if (_transferGate.IsQueued || Timers.IsTimerActive("zonetransfer")) {
            Logger.Debug("Refused the go-home request of character {CharId}: a transfer is already in progress, gate {State}, zonetransfer timer active {TimerActive}.",
                Logger.Args(GetActiveWizard()?.CharId, _transferGate.State, Timers.IsTimerActive("zonetransfer")));

            return;
        }

        // The client has no in-house check for its Home button, and a same-zone teleport cannot name a house location.
        var wizard = GetActiveWizard();
        var home = HouseDeeds.ResolveHome(wizard);
        if (home.Lot != 0 && wizard.AttachedLotGid == home.Lot) {
            Logger.Debug("Ignored the go-home request of character {CharId}: they are already inside their house {LotGid}.",
                Logger.Args(wizard.CharId, home.Lot));

            return;
        }

        if (!HouseDeeds.TryPrepareHome(wizard, out var entry, out var failure)) {
            InformGameClient(failure == HouseGrantFailure.BackpackFull
                ? BACKPACK_FULL_FOR_HOUSE_TEXT
                : "Your house is not available right now. Please try again later.", true);
            Logger.Warning("Character {CharId} cannot go home ({Failure}), so no transfer is started.", Logger.Args(wizard.CharId, failure));

            return;
        }

        SendTeleportEffects();

        var tpmsg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = entry.Zone,
            DestinationLocation = HouseDeeds.ENTRY_LOCATION,
            SendToClient = true,
            IsPrivate = true,
            OwnerCharId = entry.OwnerCharId,
            HouseEntry = entry,
        };

        wizard.SetTimeHomeLastClicked(DateTimeOffset.UtcNow.ToUnixTimeSeconds());

        var delay = TimeSpan.FromSeconds(TELEPORT_EFFECTS_TIME);
        Timers.StartSingleTimer("zonetransfer", tpmsg, delay);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_HOUSEDOOR))]
    private void ReceiveHouseDoor(ZONE_102_PROTOCOL.MSG_HOUSEDOOR message) {
        if (_transferGate.IsQueued || Timers.IsTimerActive("zonetransfer")) {
            Logger.Debug("Refused the house door {DoorGid} for character {CharId}: a transfer is already in progress, gate {State}, zonetransfer timer active {TimerActive}.",
                Logger.Args(message.DoorGid, GetActiveWizard()?.CharId, _transferGate.State, Timers.IsTimerActive("zonetransfer")));

            return;
        }

        // The door sits in a house zone, and the house the player is in decides what is on the other side.
        if (!HouseTravel.TryEnterByDoor(GetActiveWizard(), message.DoorGid, out var entry, out var failure)) {
            Logger.Warning("Character {CharId} cannot use the house door {DoorGid} ({Failure}), so nothing happens.",
                Logger.Args(GetActiveWizard()?.CharId, message.DoorGid, failure));
            if (failure == HouseTravelFailure.BackpackFull) {
                InformGameClient(BACKPACK_FULL_FOR_HOUSE_TEXT, true);
            }

            return;
        }

        ReceiveZoneTransferRequest(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = entry.Zone,
            DestinationLocation = string.IsNullOrEmpty(message.LocationName) ? HouseDeeds.ENTRY_LOCATION : message.LocationName,
            SendToClient = true,
            IsPrivate = true,
            OwnerCharId = entry.OwnerCharId,
            HouseEntry = entry,
        });
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_TELEPORTTOSTART))]
    private void ReceiveTeleportToStart(WIZARDHOUSING_50_PROTOCOL.MSG_TELEPORTTOSTART message) {
        if (_transferGate.IsQueued || Timers.IsTimerActive("zonetransfer")) {
            Logger.Debug("Refused the teleport to the start of a house for character {CharId}: a transfer is already in progress, gate {State}, zonetransfer timer active {TimerActive}.",
                Logger.Args(GetActiveWizard()?.CharId, _transferGate.State, Timers.IsTimerActive("zonetransfer")));

            return;
        }

        var wizard = GetActiveWizard();
        if (!HouseTravel.TryEnterStart(wizard, message.Inside != 0, out var entry, out var failure)) {
            Logger.Debug("Character {CharId} asked to teleport to the start of a house ({Failure}).", Logger.Args(wizard.CharId, failure));
            if (failure == HouseTravelFailure.BackpackFull) {
                InformGameClient(BACKPACK_FULL_FOR_HOUSE_TEXT, true);
            }

            return;
        }

        ReceiveZoneTransferRequest(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = entry.Zone,
            DestinationLocation = HouseDeeds.ENTRY_LOCATION,
            SendToClient = true,
            IsPrivate = true,
            OwnerCharId = entry.OwnerCharId,
            HouseEntry = entry,
        });
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_WORLDTELEPORTREQUEST))]
    private void ReceiveWorldTeleportRequest(WIZARD_12_PROTOCOL.MSG_WORLDTELEPORTREQUEST message) {
        if (message.World.Length == 0) { // user clicked "exit", remove the wizbang
            var wizBangMsg = new GAME_5_PROTOCOL.MSG_WIZBANG() {
                GameObjectID = GetActiveWizard().GameObjectID,
                WizBangID = (uint) WizBangs.None
            };

            ZoneBroadcast(wizBangMsg, false);

            return;
        }

        // Only worlds the wizard can see in the Spiral Door.
        if (!WorldTeleportDoorComponent.WorldsFor(GetActiveWizard()).Contains(message.World)) {
            Logger.Warning("Character {CharId} tried to teleport to world {World}, which they have not unlocked.",
                Logger.Args(GetActiveWizard().CharId, message.World));

            return;
        }

        var zoneMap = WorldHubZones.GetHubForZone(message.World);
        if (zoneMap is null) {
            Logger.Warning("Character {CharId} tried to teleport to world {World}, which has no hub zone.",
                Logger.Args(GetActiveWizard().CharId, message.World));

            return;
        }

        var zoneName = zoneMap.m_universeTPZone;
        var zoneLocation = zoneMap.m_universeTPLocation;

        var msg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER() {
            DestinationZone = zoneName,
            DestinationLocation = zoneLocation,
            SendToClient = true
        };
        ReceiveZoneTransferRequest(msg);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ADDPLAYER))]
    private void ReceiveAddPlayer(ZONE_102_PROTOCOL.MSG_ADDPLAYER message) {
        // This is an internal message from MSG_ATTACH to add the player to the zone.
        if (ZoneActor is null) {
            throw new NullReferenceException(nameof(ZoneActor));
        }

        ZoneActor.Forward(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ADDPLAYERRSP))]
    private void ReceiveAddPlayerRsp(ZONE_102_PROTOCOL.MSG_ADDPLAYERRSP message) {
        // I've just been added to a zone. I need to spawn myself for all the other players.
        SpawnMyself();

        // Dismount in no-mount zones, re-equip on leaving (EquipmentService owns the reconcile).
        SessionActor.ActorRef.Tell(new ZONE_102_PROTOCOL.MSG_ENFORCEINTERIORMOUNT());

        if (_randomBackflips) {
            var wizard = GetActiveWizard();
            Timers.StartPeriodicTimer("backflip", new ZONE_102_PROTOCOL.MSG_RANDOMFLIPS {
                ZoneName = wizard.Zone,
                SenderCharID = wizard.CharId
            },
            TimeSpan.FromSeconds(25));
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PLAYERADDEDTOZONE))]
    private void ReceiveNewPlayerAddedToZone(ZONE_102_PROTOCOL.MSG_PLAYERADDEDTOZONE message) {
        // A new player has been added to the zone. We need to spawn them.
        // Skip if this is myself.
        if (message.PlayerActor == SessionActor.ActorRef) {
            Logger.Debug("Session {SessionId} ignored {MessageType} about itself.",
                Logger.Args(SessionActor.SessionID, message.GetType().Name));

            return;
        }

        // Spawn myself for the new player.
        SpawnMyselfFor(message.PlayerActor);
    }

    // Every 25 seconds, a random player in your zone will do a backflip
    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_RANDOMFLIPS))]
    private void ReceiveRandomFlips(ZONE_102_PROTOCOL.MSG_RANDOMFLIPS message) {
        // They will only be backflipping for you, nobody else, not even for themselves
        // If you look at the first letter of each variable in this function, it actually spells out the word "gaslit"
        var rand = new Random();
        var players = OnlinePlayerCollection.GetPlayersInZone(message.ZoneName);
        players = players.Where(p => p.CharacterId != message.SenderCharID).ToArray();
        if (players.Length < 1) {
            return;
        }

        players = players.Where(p => p.CharacterId != message.SenderCharID).ToArray();

        var randomPlayerIndex = rand.Next(0, players.Length - 1);
        var randomPlayer = players[randomPlayerIndex];
        var castEffect = new CANTRIPSMESSAGES_57_PROTOCOL.MSG_CASTEFFECT {
            GameObjectID = Wizard.GetGameObjectId(randomPlayer.CharacterId),
            SpellTemplateID = 1521398842,
            AnimationName = "P_B_Cantrip_Emote_Backflip"
        };

        SendToSocket(castEffect);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PLAYERREMOVEDFROMZONE))]
    private void ReceivePlayerRemovedFromZone(ZONE_102_PROTOCOL.MSG_PLAYERREMOVEDFROMZONE message) {
        // A player has been removed from the zone. We need to remove them.
        // Skip if this is myself.
        if (message.PlayerActor == SessionActor.ActorRef) {
            Logger.Debug("Session {SessionId} ignored {MessageType} about itself.",
                Logger.Args(SessionActor.SessionID, message.GetType().Name));

            return;
        }

        // Remove the player from the zone.
        var removeMsg = new GAME_5_PROTOCOL.MSG_REMOVEOBJECT {
            GameObjectID = message.GlobalId
        };

        SendToSocket(removeMsg);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEBROADCAST))]
    private void ReceiveZoneBroadcast(ZONE_102_PROTOCOL.MSG_ZONEBROADCAST message) {
        if (ZoneActor is null) {
            var messageType = message.Message?.GetType() ?? message.Messages?.FirstOrDefault()?.GetType();
            Logger.Debug("Session {SessionId} dropped a zone broadcast of {MessageType}: it has no zone.",
                Logger.Args(SessionActor.SessionID, messageType?.Name));

            return;
        }

        ZoneActor.Tell(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PLAYERMOVE))]
    private void ReceiveZoneInteraction(ZONE_102_PROTOCOL.MSG_PLAYERMOVE message) {
        // This is an exception. Sometimes the MoveService interval happens as we zone transfer.
        if (ZoneActor is null) {
            return;
        }

        ZoneActor.Forward(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_QUERYZONEENTITY))]
    private void ReceiveQueryZoneObject(ZONE_102_PROTOCOL.MSG_QUERYZONEENTITY message) {
        if (ZoneActor is null) {
            Logger.Debug("Session {SessionId} answered a zone entity query with nothing: it has no zone.",
                Logger.Args(SessionActor.SessionID));
            Sender.Tell(new ZONE_102_PROTOCOL.MSG_QUERYZONEENTITYRSP { Found = false });

            return;
        }

        ZoneActor.Forward(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_SENDTOHUB))]
    private void ReceiveBootToHub(ZONE_102_PROTOCOL.MSG_SENDTOHUB message) {
        var wizard = GetActiveWizard();
        var zoneName = wizard.Zone;

        var worldHubMap = WorldHubZones.GetHubForZone(zoneName);
        if (worldHubMap is null) {
            Logger.Error("Zone {Zone} has no world hub, so the player cannot be sent to a hub.",
                Logger.Args(zoneName));

            return;
        }

        var destinationZoneName = worldHubMap.m_hubZone;
        var destinationZoneLocation = worldHubMap.m_location;

        var msg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER() {
            DestinationZone = destinationZoneName,
            DestinationLocation = destinationZoneLocation,
            SendToClient = true
        };

        ReceiveZoneTransferRequest(msg);
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_DOTELEPORTEFFECTS))]
    private void ReceiveTeleportEffects(CHARACTER_103_PROTOCOL.MSG_DOTELEPORTEFFECTS message) {
        SendTeleportEffects();
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEHEALTICK))]
    private void ReceiveZoneHealTick(ZONE_102_PROTOCOL.MSG_ZONEHEALTICK message) {
        var wizard = GetActiveWizard();
        var currentWizardHealth = wizard.GameStats.m_currentHitpoints;
        var maxWizardHealth = wizard.GameStats.m_baseHitpoints;

        // If this wizard is max health, skip.
        if (currentWizardHealth >= maxWizardHealth) {
            return;
        }

        // Update our Wizard server side.
        var healPercent = message.MaxHealthPercent;
        float healAmount = healPercent / 100 * maxWizardHealth;
        var newHealth = Math.Min(currentWizardHealth + (int) healAmount, maxWizardHealth);

        wizard.UpdateHealth(newHealth);

        // Inform the client about the new health changes.
        // The client has a max health increase effect applied, so sending it here would double the health client side.
        var magicSchool = wizard.MagicSchoolBehavior.MagicSchool;
        var level = wizard.MagicSchoolBehavior.Level;
        var baseStats = MagicLevelsConfig.GetPlayerLevelInfo(magicSchool, level);
        var normMaxHealth = baseStats.m_hitpoints;

        var networkMessage = new WIZARD_12_PROTOCOL.MSG_UPDATEHEALTH() {
            CharacterID = wizard.GameObject.m_globalID,
            NewHealth = newHealth,
            NewHealthMax = normMaxHealth,
            DisplayDiff = 1,
        };
        SendToSocket(networkMessage);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_REALM_INFO_QUERY))]
    private void ReceiveRealmInfoQuery(GAME_5_PROTOCOL.MSG_REALM_INFO_QUERY message) {
        // Query the LoginServer's GameServerPool for the realm list.
        var realmListMsg = new SERVER_100_PROTOCOL.MSG_REALMLIST();
        var realmList = AskServer<SERVER_100_PROTOCOL.MSG_REALMLIST>(realmListMsg);

        var currentRealm = "Imlight";
        var currentZone = GetActiveWizard()?.Zone ?? "";

        // Query our own game server for the current realm name.
        try {
            var serverInfo = AskServer<SERVER_100_PROTOCOL.MSG_SERVERINFO>(
                new SERVER_100_PROTOCOL.MSG_QUERYSERVER());
            currentRealm = serverInfo.RealmName ?? currentRealm;
        }
        catch { }

        // Serialize the realm list as a RealmInfoList PropertyClass blob.
        // The client expects this exact type; we cannot fabricate the format.
        var realmInfoList = new RealmInfoList {
            m_infoList = []
        };
        for (int i = 0; i < realmList.RealmNames.Length; i++) {
            realmInfoList.m_infoList.Add(new RealmInfo {
                m_realmName = realmList.RealmNames[i],
                m_displayName = realmList.RealmNames[i],
                m_realmPopulation = realmList.PlayerCounts[i]
            });
        }

        var serializer = new ObjectSerializer(
            Versionable: false,
            Behaviors: SerializerFlags.None
        );
        if (!serializer.Serialize(realmInfoList, (PropertyFlags) 31, out var realmInfoBlob)) {
            Logger.Error("The realm list could not be serialized, so the client gets no realm list.");

            return;
        }

        // Serialize an empty instance list; the client requires a valid
        // InstanceInfoList PropertyClass blob, not an empty string.
        var instanceInfoList = new InstanceInfoList {
            m_instanceList = new List<InstanceInfo>()
        };
        if (!serializer.Serialize(instanceInfoList, (PropertyFlags) 31, out var instanceInfoBlob)) {
            Logger.Error("The instance list could not be serialized, so the client gets no realm list.");

            return;
        }

        var rsp = new GAME_5_PROTOCOL.MSG_REALM_INFO_QUERY {
            RealmInfoList = realmInfoBlob,
            CurrentRealm = currentRealm,
            InstanceInfoList = instanceInfoBlob,
            CurrentZone = currentZone
        };
        SendToSocket(rsp);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_TRANSFER_REALMS))]
    private void ReceiveTransferRealms(GAME_5_PROTOCOL.MSG_TRANSFER_REALMS message) {
        var wizard = GetActiveWizard();
        var account = GetActiveAccount();

        if (wizard is null || account is null) {
            return;
        }

        // Ask the LoginServer to create a session key on the target realm's game server.
        var createKeyMsg = new SERVER_100_PROTOCOL.MSG_CREATEPLAYERKEY {
            Account = account,
            TargetRealmName = message.RealmName
        };

        SERVER_100_PROTOCOL.MSG_CREATEPLAYERKEYRSP keyRsp;
        try {
            keyRsp = AskServer<SERVER_100_PROTOCOL.MSG_CREATEPLAYERKEYRSP>(createKeyMsg);
        }
        catch {
            Logger.Error("Failed to create player key for realm transfer to {Realm}.",
                Logger.Args(message.RealmName));

            return;
        }

        if (!keyRsp.Success) {
            Logger.Warning("Realm transfer to {Realm} failed; realm not found.",
                Logger.Args(message.RealmName));

            return;
        }

        // Send MSG_SERVERTRANSFER to redirect the client to the new game server.
        var serverTransfer = new GAME_5_PROTOCOL.MSG_SERVERTRANSFER {
            IP = keyRsp.IP,
            TCPPort = keyRsp.Port,
            UDPPort = keyRsp.Port,
            Key = 0, // Session key is already stored on the target server.
            UserID = account.AccountId,
            CharID = wizard.CharId,
            ZoneName = wizard.Zone,
            ZoneID = new Imcodec.Types.GID((ulong) keyRsp.Port),
            Location = Util.GetCompactStringFromVector(wizard.Location, wizard.Orientation),
            Slot = 0,
            SessionSlot = 0,
            SessionID = 0,
            TargetPlayerID = wizard.CharId,
            TransitionID = 1,
            FallbackIP = keyRsp.IP,
            FallbackTCPPort = keyRsp.Port,
            FallbackUDPPort = keyRsp.Port,
            FallbackZone = wizard.Zone,
            FallbackZoneID = new Imcodec.Types.GID((ulong) keyRsp.Port)
        };
        SendToSocket(serverTransfer);
    }

    [MessageHandler(typeof(GAME2_55_PROTOCOL.MSG_CURRENTREALM))]
    private void ReceiveCurrentRealm(GAME2_55_PROTOCOL.MSG_CURRENTREALM message) {
        var wizard = GetActiveWizard();
        var currentZone = wizard?.Zone ?? "";

        var currentRealm = "Imlight";
        try {
            var serverInfo = AskServer<SERVER_100_PROTOCOL.MSG_SERVERINFO>(
                new SERVER_100_PROTOCOL.MSG_QUERYSERVER());
            currentRealm = serverInfo.RealmName ?? currentRealm;
        }
        catch { }

        var rsp = new GAME2_55_PROTOCOL.MSG_CURRENTREALM {
            CurrentRealm = currentRealm,
            CurrentZone = currentZone
        };
        SendToSocket(rsp);
    }

    private void SetZone(IActorRef actorRef) {
        ZoneActor = actorRef;
    }

    private void ReadyClientForZoneTransfer(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message) {
        var character = GetActiveWizard();
        var previous = _transferGate.State;
        if (!_transferGate.TryRequest()) {
            LogTransferStep("ZONETRANSFERREQUEST not sent", previous, false);

            return;
        }

        character.QueuedZoneName = message.DestinationZone;
        character.QueuedZoneLocation = message.DestinationLocation;
        character.QueuedLotGid = message.HouseLotGid;
        HouseZone.Track(message.HouseEntry);

        if (message.HouseEntry is not null) {
            HouseZone.SendRequest(message.HouseEntry, message.DestinationLocation);
            LogTransferStep($"house zone request ({message.HouseEntry.Kind}) sent", previous, true);

            return;
        }

        // Ask the client if it's okay with being transferred.
        var msg = new GAME_5_PROTOCOL.MSG_ZONETRANSFERREQUEST {
            ZoneName = message.DestinationZone,
            SendAck = 1
        };
        SendToSocket(msg);

        LogTransferStep("ZONETRANSFERREQUEST sent", previous, true);
    }

    private bool TryUseOwnHouse(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message) {
        if (HouseTravel.TryEnterZone(GetActiveWizard(), message.DestinationZone, out var entry, out var failure)) {
            message.HouseEntry = entry;
            message.IsPrivate = true;
            message.OwnerCharId = entry.OwnerCharId;

            return true;
        }

        Logger.Warning("Session {SessionId} cannot teleport into house zone {Zone}: {Failure}.",
            Logger.Args(SessionActor.SessionID, message.DestinationZone, failure));
        InformGameClient(failure == HouseTravelFailure.BackpackFull ? BACKPACK_FULL_FOR_HOUSE_TEXT : "You cannot travel to that house.", true);

        return false;
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTDEEDZONE))]
    private void ReceiveDeedZoneEcho(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTDEEDZONE message)
        => HouseZone.OnEcho(pending => pending.Read(message), "REQUESTDEEDZONE");

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONETELEPORT))]
    private void ReceiveHousingZoneTeleportEcho(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONETELEPORT message)
        => HouseZone.OnEcho(pending => pending.Read(message), "REQUESTHOUSINGZONETELEPORT");

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONE))]
    private void ReceiveHousingZoneEcho(WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONE message)
        => HouseZone.OnEcho(pending => pending.Read(message), "REQUESTHOUSINGZONE");

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_DEEDZONE_TIMEOUT))]
    private void OnDeedZoneTimeout(SERVICE_101_PROTOCOL.MSG_DEEDZONE_TIMEOUT _) => HouseZone.OnTimeout();

    ZoneTransferGate IHouseZoneHost.TransferGate => _transferGate;

    Wizard IHouseZoneHost.Character => GetActiveWizard();

    void IHouseZoneHost.Send(IMessage message) => SendToSocket(message);

    void IHouseZoneHost.SendNewItem(ulong itemGid) {
        var character = GetActiveWizard();
        var item = character.InventoryBehavior.GetItem(itemGid);
        if (item is null || !ItemSync.SendAdded(SessionActor.ActorRef, character, item)) {
            Logger.Error("Session {SessionId} could not send the new house item {ItemId} to the client.",
                Logger.Args(SessionActor.SessionID, itemGid));
        }
    }

    void IHouseZoneHost.StartTimeout()
        => Timers.StartSingleTimer(DEED_ZONE_TIMEOUT_KEY, new SERVICE_101_PROTOCOL.MSG_DEEDZONE_TIMEOUT(), HousingSettings.DeedZoneTimeout);

    void IHouseZoneHost.CancelTimeout() => Timers.Cancel(DEED_ZONE_TIMEOUT_KEY);

    void IHouseZoneHost.Inform(string text) => InformGameClient(text, true);

    void IHouseZoneHost.LogStep(string step, ZoneTransferState previous, bool accepted) => LogTransferStep(step, previous, accepted);

    void IHouseZoneHost.BeginTransfer() => DoZoneTransfer();

    private void LogTransferStep(string step, ZoneTransferState previous, bool accepted) {
        Logger.Debug("Session {SessionId} {Step} -> {Zone}, gate {Previous} -> {Current}, accepted={Accepted}",
            Logger.Args(SessionActor.SessionID, step, GetActiveWizard()?.QueuedZoneName, previous, _transferGate.State, accepted));
    }

    private void DoZoneTransfer() {
        // Remove the player from their current zone. We're awaiting a reply so the zone can properly clean up
        // before we continue on potentially a different thread.
        try {
            var removePlayerMsg = new ZONE_102_PROTOCOL.MSG_REMOVEPLAYER() {
                PlayerActor = SessionActor.ActorRef,
                GlobalId = GetActiveGameObject().m_globalID,
                IsPlayerStillConnected = true,
                MobileId = GetActiveGameObject().m_nMobileID
            };
            _ = ZoneActor.Ask<ZONE_102_PROTOCOL.MSG_REMOVEPLAYERRSP>(removePlayerMsg, _zoneRemovalWaitTime).Result;

            // Remove the player from the online player collection.
            OnlinePlayerCollection.RemoveOnlinePlayer(SessionActor.SessionID);
        }
        catch (Exception ex) {
            Logger.Warning("The old zone did not confirm the player left within {Seconds} seconds, so the transfer goes on. {Exception}",
                Logger.Args(ZONE_REMOVAL_WAIT_TIME_IN_SECONDS, ex));
        }

        // Defer the server transfer so the client can finish tearing down zone objects.
        Timers.StartSingleTimer("zone-transfer-delay", new SERVICE_101_PROTOCOL.MSG_ZONETRANSFER_DELAY(),
                                TimeSpan.FromMilliseconds(ZoneTransferDelayMs));
    }

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_ZONETRANSFER_DELAY))]
    private void OnZoneTransferDelay(SERVICE_101_PROTOCOL.MSG_ZONETRANSFER_DELAY _) {
        var character = GetActiveWizard();
        if (character.QueuedZoneName is null) {
            LogTransferStep("transfer delay elapsed with no queued zone", _transferGate.State, false);

            return;
        }

        var previous = _transferGate.State;
        var accepted = _transferGate.TrySend();
        LogTransferStep("transfer delay elapsed", previous, accepted);
        if (!accepted) {
            return;
        }

        var account = GetSocketAccount();

        // Persist the current zone and location as explicit fallback data so the
        // Wizard record reflects where the player should return if the new attach fails.
        WizardCollection.UpdateCharacterZone(character, character.Zone, character.ZoneDisplayName);
        WizardCollection.UpdateCharacterLocation(character, character.Location, character.Orientation.Z);

        // A failed transfer out of a house falls back into it, and the house is named by its lot.
        var fallbackZoneId = character.AttachedLotGid != 0 ? character.AttachedLotGid : _currentDynamicZoneId;
        var serverTransfer = new GAME_5_PROTOCOL.MSG_SERVERTRANSFER() {
            IP = character.GameServerIp,
            TCPPort = character.GameServerPort,
            UDPPort = character.GameServerPort,
            UserID = account.AccountId,
            CharID = character.CharId,
            ZoneName = character.QueuedZoneName,
            ZoneID = character.QueuedLotGid,
            Location = character.QueuedZoneLocation,
            Slot = 0,
            SessionSlot = 0,
            SessionID = 0,
            TargetPlayerID = character.CharId,
            TransitionID = 1,
            FallbackIP = character.GameServerIp,
            FallbackTCPPort = character.GameServerPort,
            FallbackUDPPort = character.GameServerPort,
            FallbackZone = character.Zone,
            FallbackZoneID = fallbackZoneId
        };
        SendToSocket(serverTransfer);
        Logger.Debug("Session {SessionId} SERVERTRANSFER sent -> {Zone} {Ip}:{Port}",
            Logger.Args(SessionActor.SessionID, character.QueuedZoneName, character.GameServerIp, character.GameServerPort));

        // Register fallback data on the GameServer so the new session can
        // proactively recover if MSG_ATTACH never arrives.
        SessionActor.ServerRef.Tell(new SERVICE_101_PROTOCOL.MSG_REGISTER_FALLBACK {
            RemoteIp = SessionActor.RemoteIp,
            UserId = account.AccountId,
            CharId = character.CharId,
            FallbackZone = character.Zone,
            FallbackZoneId = fallbackZoneId,
            FallbackLocation = Util.GetCompactStringFromVector(character.Location, character.Orientation),
            GameServerIp = character.GameServerIp,
            GameServerPort = character.GameServerPort
        });
    }

    private void DoTeleport(string location) {
        var coords = Util.GetVectorFromCompactString(location);
        var compressedCoords = coords / 4;

        var directionYaw = coords.W % (2 * Math.PI);
        if (directionYaw < 0) {
            directionYaw += 2 * Math.PI;
        }

        var serverTele = new GAME_5_PROTOCOL.MSG_SERVERTELEPORT() {
            LocationX = (ushort) compressedCoords.X,
            LocationY = (ushort) compressedCoords.Y,
            LocationZ = (ushort) compressedCoords.Z,
            Direction = (byte) Math.Round(directionYaw / (2 * Math.PI) * 250),
            MobileID = GetActiveGameObject().m_nMobileID,
        };
        var broadcastMsg = new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = serverTele,
            Selfless = false,
            Sender = SessionActor.ActorRef,
            Targets = ZoneBroadcastTarget.Players,
        };
        ReceiveZoneBroadcast(broadcastMsg);

        SendRemoveRecallHomeEffect();
    }

    private void SpawnMyself() {
        var wizard = GetActiveWizard();
        var properGameObj = WizardObjectLoader.GetPlayerGameObject(wizard);

        var flags = PropertyFlags.Prop_Public | PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
        if (!_zoneObjectSerializer.Serialize(properGameObj, flags, out var gameObjData)) {
            Logger.Error("The character object of {CharId} could not be serialized, so the zone does not show it.",
                Logger.Args(wizard.CharId));

            return;
        }

        var addMsg = new GAME_5_PROTOCOL.MSG_NEWOBJECT {
            Data = gameObjData,
        };
        // The player's own client already built this object from MSG_LOGINCOMPLETE and rejects a second copy.
        var broadcastMsg = new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = addMsg,
            Sender = SessionActor.ActorRef,
            Targets = ZoneBroadcastTarget.Players,
            Selfless = true,
        };
        ReceiveZoneBroadcast(broadcastMsg);

        // Broadcast teleport effect so other players in the zone have the equipped effect ID cached.
        ReceiveZoneBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = new WIZARD2_53_PROTOCOL.MSG_UPDATETELEPORTEFFECT {
                PlayerGID = wizard.GameObjectID,
                TeleportEffect = wizard.MagicSchoolBehavior?.EquippedTeleportEffect ?? 0,
            },
            Selfless = true,
            Sender = SessionActor.ActorRef,
            Targets = ZoneBroadcastTarget.Players,
        });

        // If player arrived via teleport, remove RecallHome to trigger EndRecallEffect (arrival animation & sound)
        SendRemoveRecallHomeEffect();
    }

    private void SpawnMyselfFor(IActorRef actorRef) {
        var wizard = GetActiveWizard();
        var properGameObj = WizardObjectLoader.GetPlayerGameObject(wizard);

        var flags = PropertyFlags.Prop_Public | PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
        if (!_zoneObjectSerializer.Serialize(properGameObj, flags, out var gameObjData)) {
            Logger.Error("The character object of {CharId} could not be serialized, so the zone does not show it.",
                Logger.Args(wizard.CharId));

            return;
        }

        var addMsg = new GAME_5_PROTOCOL.MSG_NEWOBJECT {
            Data = gameObjData,
        };

        actorRef.Tell(addMsg);
    }

    private void SendTeleportEffects() {
        var wizard = GetActiveWizard();
        var now = DateTimeOffset.UtcNow;
        SendCantGoHomeEffect(now);

        if (wizard.CurrentAnimationState == _teleportStateId) {
            ReceiveZoneBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Message = new GAME_5_PROTOCOL.MSG_ENTERSTATE {
                    GameObjectID = wizard.GameObjectID,
                    State = _resetStateId,
                },
                Selfless = false,
                Sender = SessionActor.ActorRef,
                Targets = ZoneBroadcastTarget.Players,
            });
            wizard.CurrentAnimationState = _resetStateId;
        }

        ReceiveZoneBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = new GAME_5_PROTOCOL.MSG_ENTERSTATE {
                GameObjectID = wizard.GameObjectID,
                State = _teleportStateId,
            },
            Selfless = false,
            Sender = SessionActor.ActorRef,
            Targets = ZoneBroadcastTarget.Players,
        });
        wizard.CurrentAnimationState = _teleportStateId;
        SendRecallHomeEffect(now);
    }

    private void SendCantGoHomeEffect(DateTimeOffset unixTimeStart) {
        RemoveNamedEffects("CantGoHome", onlyExpired: false);   // one at a time, so none is left behind
        var wizard = GetActiveWizard();
        NamedEffect effect = new NamedEffect {
            m_effectNameID = StringHash.Compute("CantGoHome"),
            m_endTime = (uint) unixTimeStart.AddSeconds(30).ToUnixTimeSeconds(),
            m_internalID = wizard.NextEffectInternalId(),
        };

        wizard.GameEffects.Add(effect);

        var flags = PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
        if (!_zoneObjectSerializer.Serialize(effect, flags, out var serializedEffect)) {
            Logger.Error("The character object of {CharId} could not be serialized, so the zone does not show it.",
                Logger.Args(wizard.CharId));

            return;
        }

        var addEffect = new GAME_5_PROTOCOL.MSG_ADDEFFECT {
            GameObjectID = wizard.GameObject.m_globalID,
            EffectData = serializedEffect
        };

        SendToSocket(addEffect);
    }

    private void SendRecallHomeEffect(DateTimeOffset time) {
        var wizard = GetActiveWizard();

        var effect = new NamedEffect {
            m_effectNameID = StringHash.Compute("RecallHome"),
            m_endTime = (uint) time.AddSeconds(200).ToUnixTimeSeconds(),
            m_internalID = wizard.NextEffectInternalId(),
        };

        wizard.GameEffects.Add(effect);

        var flags = PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
        if (!_effectSerializer.Serialize(effect, flags, out var serializedEffect)) {
            Logger.Error("The character object of {CharId} could not be serialized, so the zone does not show it.",
                Logger.Args(wizard.CharId));

            return;
        }

        var addEffect = new GAME_5_PROTOCOL.MSG_ADDEFFECT {
            GameObjectID = wizard.GameObject.m_globalID,
            EffectData = serializedEffect
        };

        SendToSocket(addEffect);

        var broadcastWrapper = new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = addEffect,
            Selfless = true,
            Sender = SessionActor.ActorRef,
            Targets = ZoneBroadcastTarget.Players,
        };
        ReceiveZoneBroadcast(broadcastWrapper);
    }

    /// <summary>
    /// Removes the character's effects of this name (only those past their end time, when onlyExpired), and tells
    /// the client. A "CantGoHome" left on the character keeps the client's Go Home and hub buttons off for good.
    /// </summary>
    private void RemoveNamedEffects(string effectName, bool onlyExpired) {
        var wizard = GetActiveWizard();
        var id = StringHash.Compute(effectName);
        var now = (uint) DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var gone = wizard.GameEffects.Where(e => e.m_effectNameID == id
            && (!onlyExpired || (e is NamedEffect named && named.m_endTime <= now))).ToList();
        foreach (var effect in gone) {
            wizard.GameEffects.Remove(effect);
            var removeEffect = new GAME_5_PROTOCOL.MSG_REMOVEEFFECT {
                GameObjectID = wizard.GameObject.m_globalID,
                EffectNameID = effect.m_effectNameID,
                InternalID = effect.m_internalID,
            };
            SendToSocket(removeEffect);
            ReceiveZoneBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Message = removeEffect,
                Selfless = true,
                Sender = SessionActor.ActorRef,
                Targets = ZoneBroadcastTarget.Players,
            });
        }

        if (gone.Count > 0) {
            Logger.Debug("Removed {Count} {Effect} effect(s) from character {CharId}.", Logger.Args(gone.Count, effectName, wizard.CharId));
        }
    }

    private void SendRemoveRecallHomeEffect() {
        var wizard = GetActiveWizard();
        var effect = wizard.GameEffects.FirstOrDefault(e => e.m_effectNameID == StringHash.Compute("RecallHome"));
        if (effect is null) {
            return;
        }

        wizard.GameEffects.Remove(effect);

        var removeEffect = new GAME_5_PROTOCOL.MSG_REMOVEEFFECT {
            GameObjectID = wizard.GameObject.m_globalID,
            EffectNameID = effect.m_effectNameID,
            InternalID = effect.m_internalID,
        };

        SendToSocket(removeEffect);

        var broadcastWrapper = new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = removeEffect,
            Selfless = true,
            Sender = SessionActor.ActorRef,
            Targets = ZoneBroadcastTarget.Players,
        };
        ReceiveZoneBroadcast(broadcastWrapper);
    }

    private void StartSigilCountdown(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY entry) {
        var seconds = entry.CountdownSeconds > 0 ? entry.CountdownSeconds : SIGIL_COUNTDOWN_SECONDS;
        SendSigilTimerMessage(entry, new WIZARD_12_PROTOCOL.MSG_MINIGAMETIMERSTART {
            Time = seconds,
            SigilGID = entry.SigilGID,
            Teleport = 0,
        });

        Timers.StartSingleTimer(
            SIGIL_ENTER_TIMER_KEY,
            new ZONE_102_PROTOCOL.MSG_SIGILENTER(),
            TimeSpan.FromSeconds(seconds));
    }

    private void SendSigilTimerMessage(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY entry, IMessage message) {
        // A minigame sigil's countdown shows for everyone in the zone.
        if (entry.SigilRef is null) {
            SendToSocket(message);

            return;
        }

        ZoneBroadcast(message, isSelfless: false);
    }

    private void CancelSigilCountdown() {
        var entry = _activeSigilEntry;
        _activeSigilEntry = null;
        Timers.Cancel(SIGIL_ENTER_TIMER_KEY);

        if (entry is null) {
            return;
        }

        entry.SigilRef?.Tell(new ZONE_102_PROTOCOL.MSG_SIGILOCCUPANTLEFT { CharId = GetActiveWizard().CharId });
        SendSigilTimerMessage(entry, new WIZARD_12_PROTOCOL.MSG_MINIGAMETIMEREND { SigilGID = entry.SigilGID });

        // Give the player their mount back.
        SessionActor.ActorRef.Tell(new ZONE_102_PROTOCOL.MSG_ENFORCEINTERIORMOUNT());

        Logger.Debug("Dungeon sigil countdown cancelled (stepped off pad).");
    }

    private void SnapPlayerToSigilFace(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY entry) {
        var gameObj = GetActiveGameObject();
        var wizard = GetActiveWizard();
        if (gameObj is null || wizard is null) {
            return;
        }

        var pad = Util.GetVectorFromCompactString(entry.SigilLoc);
        float faceX, faceY, faceZ = pad.Z, faceYaw;
        if (TryGetSigilFaceSlot(entry, out var slotPos, out var slotYaw)) {
            faceX = slotPos.X;
            faceY = slotPos.Y;
            faceZ = slotPos.Z;
            faceYaw = slotYaw;
        }
        else {
            // Fallback: offset off the pad centre toward where the player approached from, facing centre.
            var here = wizard.Location;
            double dx = here.X - pad.X, dy = here.Y - pad.Y;
            double len = Math.Sqrt((dx * dx) + (dy * dy));
            const double SIGIL_FACE_OFFSET = 220.0;
            double ox, oy;
            if (len > 1.0) {
                ox = dx / len * SIGIL_FACE_OFFSET;
                oy = dy / len * SIGIL_FACE_OFFSET;
            }
            else {
                ox = -Math.Cos(pad.W) * SIGIL_FACE_OFFSET;
                oy = -Math.Sin(pad.W) * SIGIL_FACE_OFFSET;
            }

            faceX = (float) (pad.X + ox);
            faceY = (float) (pad.Y + oy);
            double yaw = Math.Atan2(-oy, -ox);
            yaw = (2 * Math.PI) - yaw - SIGIL_YAW_ERROR_COMPENSATION;
            if (yaw < 0) {
                yaw += 2 * Math.PI;
            }

            faceYaw = (float) yaw;
        }

        // Broadcast the slide (Selfless=false so the player sees their own drag-in) + set authoritative pos.
        ReceiveZoneBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = new WIZARD_12_PROTOCOL.MSG_AGGRO {
                GlobalID = gameObj.m_globalID,
                LocX = faceX,
                LocY = faceY,
                LocZ = faceZ,
                Yaw = faceYaw,
            },
            Selfless = false,
            Sender = SessionActor.ActorRef,
            Targets = ZoneBroadcastTarget.Players,
        });
        gameObj.m_location = new Imcodec.Math.Vector3(faceX, faceY, faceZ);
        gameObj.m_orientation = new Imcodec.Math.Vector3(0, 0, faceYaw);
    }

    private static bool TryGetSigilFaceSlot(ZONE_102_PROTOCOL.MSG_STARTSIGILENTRY entry,
                                            out Imcodec.Math.Vector3 pos, out float yaw) {
        pos = default;
        yaw = 0f;
        if (string.IsNullOrEmpty(entry.SigilType) || string.IsNullOrEmpty(entry.SigilLoc)) {
            return false;
        }

        var playerSlots = SigilFactory.GetPlayerCircles(entry.SigilType);
        if (playerSlots.Count == 0) {
            return false;
        }

        var slot = playerSlots[Math.Clamp(entry.SlotIndex, 0, playerSlots.Count - 1)];
        var pad = Util.GetVectorFromCompactString(entry.SigilLoc);

        double sigilRotation = pad.W;
        if (sigilRotation < 0) {
            sigilRotation += 2 * Math.PI;
        }

        double rotationRadians = slot.m_rotation * (Math.PI / 180.0);
        double sx = pad.X + (slot.m_radius * Math.Cos(rotationRadians - sigilRotation));
        double sy = pad.Y + (slot.m_radius * Math.Sin(rotationRadians - sigilRotation));

        double faceYaw = Math.Atan2(pad.Y - sy, pad.X - sx);
        faceYaw = (2 * Math.PI) - faceYaw - SIGIL_YAW_ERROR_COMPENSATION;
        if (faceYaw < 0) {
            faceYaw += 2 * Math.PI;
        }

        pos = new Imcodec.Math.Vector3((float) sx, (float) sy, pad.Z);
        yaw = (float) faceYaw;

        return true;
    }

}
