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

using System.Collections.Generic;
using System;
using Akka.Actor;
using Imcodec.Math;
using Imcodec.IO;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Combat;
using Imlight.CoreLib.Game.Housing.Access;
using Imlight.CoreLib.Game.PvP;
using Imlight.CoreLib.Game.PvP.Arena;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.WizardData.Models.Player;
using Imlight.CoreLib.Game.Zone.Components;
using Imcodec.MessageLayer;
using Imcodec.MessageLayer.Generated;
using Imcodec.Types;

namespace Imlight.CoreLib.Shared.Packets;

/// <summary>
/// What a session claims on the instance it is in; the zone answers whether it is the first to do it.
/// </summary>
public enum InstanceQuestClaimKind : byte {
    QuestStart,
    GoalStart,
    GoalComplete,
    QuestComplete,
}

/// <summary>
/// Bitmask selecting which zone supervisors receive a broadcast.
/// </summary>
[Flags]
public enum ZoneBroadcastTarget : byte {
    None    = 0,
    Players = 1 << 0,
    Objects = 1 << 1,
    Volumes = 1 << 2,
    Triggers = 1 << 3,
    Paths   = 1 << 4,
    Sigils  = 1 << 5,
    Statues = 1 << 6,
    All         = Players | Objects | Volumes | Triggers | Paths | Sigils | Statues,
    AllNoPlayers = All & ~Players,
}

public class ZONE_102_PROTOCOL : IServerProtocol {

    public byte ServiceID { get; } = 102;
    public string ProtocolType { get; } = "ZONE";
    public int ProtocolVersion { get; } = 1;
    public string ProtocolDescription { get; } = "Internal Zone General Messages.";

    /// <summary>
    /// Sent by the <see cref="Zone"/> to a <see cref="ZoneLoader"/> to begin loading a zone.
    /// </summary>
    public sealed class MSG_ZONELOADBEGIN : IServerMessage {

        public byte MessageOrder { get; } = 1;
        public byte ServiceID { get; } = 102;

        /// <summary>
        /// The path to the zone file as it would appear in the <see cref="AccessPassManager"/>.
        /// </summary>
        public string ZonePath;

    }

    /// <summary>
    /// Sent by the <see cref="ZoneLoader"/> to the <see cref="Zone"/> to indicate that the zone has been loaded.
    /// </summary>
    public sealed class MSG_ZONELOADRESULTS : IServerMessage {

        public byte MessageOrder { get; } = 2;
        public byte ServiceID { get; } = 102;

        public string ZonePath;

        /// <summary>
        /// The data for the zone, as it appears in the game client data.
        /// </summary>
        public WizZoneData ZoneData;

        /// <summary>
        /// The data for the zone's spawn points, as it appears in the game client data.
        /// </summary>
        public SpawnManager SpawnData;

        /// <summary>
        /// The data for the zone's paths, as it appears in the game client data.
        /// </summary>
        public PathTemplateList PathData;

        /// <summary>
        /// The data for the zone's node templates, as it appears in the game client data.
        /// </summary>
        public NodeTemplateList NodeData;

        /// <summary>
        /// The data for the zone's volumes, as it appears in the game client data.
        /// </summary>
        public WizZoneVolumes VolumeData;

        /// <summary>
        /// The data for the zone's triggers, as it appears in the game client data.
        /// </summary>
        public WizZoneTriggers TriggerData;

        /// <summary>
        /// True, if an error occured during loading.
        /// </summary>
        public bool Error;

        /// <summary>
        /// The error message, if an error occured during loading.
        /// </summary>
        public string ErrorMessage;

    }

    /// <summary>
    /// Sent by the <see cref="Zone"/> to itself to indicate that the zone load timer has expired.
    /// This message is used to ensure that the zone is loaded within a certain time frame.
    /// </summary>
    public sealed class MSG_ZONELOADTIMER : IServerMessage {

        public byte MessageOrder { get; } = 3;
        public byte ServiceID { get; } = 102;

        public string ZonePath;

    }

    /// <summary>
    /// Sent by a <see cref="ZoneSupervisor"/> to the <see cref="Zone"/> to indicate that the zone supervisor has been loaded.
    /// </summary>
    public sealed class MSG_ZONESUPERVISORLOADRESULTS : IServerMessage {

        public byte MessageOrder { get; } = 4;
        public byte ServiceID { get; } = 102;

        /// <summary>
        /// The name of the supervisor that has finished loading.
        /// </summary>
        public string SupervisorName;

        /// <summary>
        /// True, if an error occured during loading.
        /// </summary>
        public bool Error;

        /// <summary>
        /// The error message, if an error occured during loading.
        /// </summary>
        public string ErrorMessage;

    }

    /// <summary>
    /// Sent by a <<see cref="ZoneSupervisor"/> to a <see cref="ZoneEntity"/> to indicate that the zone object is being loaded.
    /// </summary>
    public sealed class MSG_ZONEOBJECTLOADBEGIN : IServerMessage {

        public byte MessageOrder { get; } = 5;
        public byte ServiceID { get; } = 102;

        /// <summary>
        /// True when the sender tells the entity about every player in the zone once it has loaded, so the
        /// entity introduces itself to each of them then instead of broadcasting its spawn.
        /// </summary>
        public bool PlayersJoinAfterLoad;

    }

    /// <summary>
    /// Sent by a <see cref="ZoneEntity"/> to the <see cref="ZoneSupervisor"/> to indicate that the zone object has been loaded.
    /// </summary>
    public sealed class MSG_ZONEOBJECTLOADRESULTS : IServerMessage {

        public byte MessageOrder { get; } = 6;
        public byte ServiceID { get; } = 102;

        /// <summary>
        /// True, if an error occured during loading.
        /// </summary>
        public bool Error;

        /// <summary>
        /// The error message, if an error occured during loading.
        /// </summary>
        public string ErrorMessage;

    }

    /// <summary>
    /// Sent by a <see cref="ZoneEntity"/> to a <see cref="ZoneEntityComponent"/> actor to request the identity of the entity.
    /// The identity is usually the type.
    /// </summary>
    public sealed class MSG_ENTITYCOMPONENTREQUESTIDENTITY : IServerMessage {

        public byte MessageOrder { get; } = 7;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Sent by a <see cref="ZoneEntityComponent"/> actor to a <see cref="ZoneEntity"/> to respond to a request for the entity's identity.
    /// </summary>
    public sealed class MSG_ENTITYCOMPONENTREQUESTIDENTITYRSP : IServerMessage {

        public byte MessageOrder { get; } = 8;
        public byte ServiceID { get; } = 102;

        /// <summary>
        /// The identity of the entity.
        /// </summary>
        public ZoneEntityComponent Component;

    }

    /// <summary>
    /// Sent by a <see cref="ZoneEntity"/> to a <see cref="Zone"/> to get a unique mobile ID.
    /// </summary>
    public sealed class MSG_GETRESERVEDMOBILEID : IServerMessage {

        public byte MessageOrder { get; } = 9;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Sent by the <see cref="Zone"/> to a <see cref="ZoneEntity"/> to respond to a request for a unique mobile ID.
    /// </summary>
    public sealed class MSG_GETRESERVEDMOBILEIDRSP : IServerMessage {

        public byte MessageOrder { get; } = 10;
        public byte ServiceID { get; } = 102;

        public ushort MobileID;

    }

    /// <summary>
    /// Sent to a <see cref="Zone"/> to find an object by its global ID or mobile ID.
    /// </summary>
    public sealed class MSG_QUERYZONEENTITY : IServerMessage {

        public byte MessageOrder { get; } = 11;
        public byte ServiceID { get; } = 102;

        /// <summary>
        /// The global ID of the object to find.
        /// </summary>
        public ulong GlobalID;

        /// <summary>
        /// The mobile ID of the object to find.
        /// </summary>
        public ushort MobileID;

    }

    /// <summary>
    /// Sent by a <see cref="Zone"/> to respond to a request to find an object by its global ID or mobile ID.
    /// </summary>
    public sealed class MSG_QUERYZONEENTITYRSP : IServerMessage {

        public byte MessageOrder { get; } = 12;
        public byte ServiceID { get; } = 102;

        /// <summary>
        /// True, if the object was found.
        /// </summary>
        public bool Found;

        /// <summary>
        /// The object that was found.
        /// </summary>
        public ZoneEntity ZoneObject;

    }

    /// <summary>
    /// Called by a <see cref="Zone"/> to all <see cref="ZoneEntitySupervisor"/>s to indicate that the
    /// zone has completed initialization and is now starting.
    /// </summary>
    public sealed class MSG_ZONESTART : IServerMessage {
        public byte MessageOrder { get; } = 13;
        public byte ServiceID { get; } = 102;
    }

    /// <summary>
    /// Called by a <see cref="ZoneService"/> to a <see cref="Zone"/> to indicate the player needs to be
    /// added to the zone.
    /// </summary>
    public class MSG_ADDPLAYER : IServerMessage {

        public byte MessageOrder { get; } = 14;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;
        public CoreObject PlayerObject;
        public Wizard Wizard;
        public string ActualWizardName;

    }

    /// <summary>
    /// Called by a <see cref="Zone"/> to a <see cref="ZoneService"/> to indicate that the player has been added to the zone.
    /// </summary>
    public class MSG_ADDPLAYERRSP : IServerMessage {

        public byte MessageOrder { get; } = 15;
        public byte ServiceID { get; } = 102;

        public CoreObject WizardGameObject;

    }

    /// <summary>
    /// Called by a <see cref="ZoneService"/> to a <see cref="Zone"/> to indicate that the player needs to be removed from the zone.
    /// </summary>
    public class MSG_REMOVEPLAYER : IServerMessage {

        public byte MessageOrder { get; } = 16;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;
        public ulong GlobalId;
        public ushort MobileId;
        public bool IsPlayerStillConnected;

    }

    /// <summary>
    /// Called by a <see cref="Zone"/> to a <see cref="ZoneService"/> to indicate that the player has been removed from the zone.
    /// </summary>
    public class MSG_REMOVEPLAYERRSP : IServerMessage {

        public byte MessageOrder { get; } = 17;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Called by a <see cref="Zone"/> to all currently connected players to indicate that a player (that is not them)
    /// has been added to the zone.
    /// </summary>
    public class MSG_PLAYERADDEDTOZONE : IServerMessage {

        public byte MessageOrder { get; } = 18;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;
        public CoreObject PlayerObject;

    }

    /// <summary>
    /// Called by a <see cref="Zone"/> to all currently connected players to indicate that a player (that is not them)
    /// has been removed from the zone.
    /// </summary>
    public class MSG_PLAYERREMOVEDFROMZONE : IServerMessage {

        public byte MessageOrder { get; } = 19;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;
        public ulong GlobalId;

    }

    /// <summary>
    /// Called and sent to a <see cref="Zone"/> to broadcast a message
    /// to the zone.  Carries an optional client-visible <see cref="IMessage"/>
    /// and/or optional server-internal <see cref="IServerMessage"/> array.
    /// </summary>
    public class MSG_ZONEBROADCAST : IServerMessage {

        public byte MessageOrder { get; } = 20;
        public byte ServiceID { get; } = 102;

        /// <summary>
        /// The actor that sent the message.
        /// </summary>
        public IActorRef Sender;

        /// <summary>
        /// Client-visible message (e.g. movement, state change, wizbang).
        /// May be null when only server messages are present.
        /// </summary>
        public IMessage Message;

        /// <summary>
        /// Server-internal messages to forward to zone entities.
        /// May be null when only a client message is present.
        /// </summary>
        public IServerMessage[] Messages;

        /// <summary>
        /// True, if the message should not be sent to the sender.
        /// </summary>
        public bool Selfless;

        /// <summary>
        /// Which supervisors the zone should forward this message to.
        /// </summary>
        public ZoneBroadcastTarget Targets = ZoneBroadcastTarget.Players;

    }

    /// <summary>
    /// Server-internal nudge telling EquipmentService to reconcile the equipped mount with the current
    /// zone: really unequip it on entering an interior and re-equip it on returning outdoors. Sent by
    /// ZoneService on zone entry. When <see cref="Force"/> is set the mount is stowed regardless of the
    /// zone's no-mounts flag (dungeon-sigil entry dismounts on a street pad); the plain reconcile still
    /// remounts on the way back out.
    /// </summary>
    public sealed class MSG_ENFORCEINTERIORMOUNT : IServerMessage {

        public byte MessageOrder { get; } = 21;
        public byte ServiceID { get; } = 102;

        public bool Force;

    }

    /// <summary>
    /// Called by a <see cref="ZonePath"/> to itself to indicate that it's time to spawn a creature,
    /// if possible.
    /// </summary>
    public sealed class MSG_PATHSPAWNINTERVAL : IServerMessage {

        public byte MessageOrder { get; } = 22;
        public byte ServiceID { get; } = 102;

        public SpawnObject SpawnObject;
    }

    /// <summary>
    /// Called by a <see cref="PathMovementComponent"/> to itself to indicate that it's time to move a creature.
    /// </summary>
    public sealed class MSG_CREATUREMOVEINTERVAL : IServerMessage {

        public byte MessageOrder { get; } = 23;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Sent by a <see cref="ZoneVolumeSupervisor"/> to a <see cref="VolumeComponent"/> to indicate
    /// the details of the volume.
    /// </summary>
    public sealed class MSG_VOLUMEDETAILS : IServerMessage {

        public byte MessageOrder { get; } = 24;
        public byte ServiceID { get; } = 102;

        public CoreObject CoreObject;
        public Volume Volume;

    }

    /// <summary>
    /// Sent by a <see cref="ZonePath"/> to a <see cref="PathMovementComponent"/> to indicate
    /// the details of the path.
    /// </summary>
    public sealed class MSG_PATHDETAILS : IServerMessage {

        public byte MessageOrder { get; } = 25;
        public byte ServiceID { get; } = 102;

        public List<NodeObject> NodeObjects;

    }

    /// <summary>
    /// Sent by a <see cref="ZoneSigilSupervisor"/> to a <see cref="CombatDuelComponent"/> to indicate
    /// the details of the sigil.
    /// </summary>
    internal sealed class MSG_SIGILDETAILS : IServerMessage {

        public byte MessageOrder { get; } = 26;
        public byte ServiceID { get; } = 102;

        public CombatSigilObjectInfo CombatSigilObjectInfo;

    }

    /// <summary>
    /// Called by a <see cref="ZoneEntity"/> to all its components to indicate the entity has finished initializing.
    /// </summary>
    public sealed class MSG_ZONEOBJECTINITIALIZED : IServerMessage {

        public byte MessageOrder { get; } = 27;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Called by a <see cref="NpcComponent"/> to a <see cref="Zone"/> to request a combat sigil.
    /// </summary>
    public class MSG_REQUESTCOMBATSIGIL : IServerMessage {

        public byte MessageOrder { get; } = 17;
        public byte ServiceID { get; } = 102;

        public Dictionary<IActorRef, CoreObject> StartingParticipants;

    }

    /// <summary>
    /// Sent by the <see cref="PvPDirector"/> to an arena zone once every player of a PvP match arrived: the
    /// zone's PvP sigil seats the roster on its circles.
    /// </summary>
    public sealed class MSG_STARTPVPMATCH : IServerMessage {

        public byte MessageOrder { get; } = 83;
        public byte ServiceID { get; } = 102;

        public ulong MatchId;
        public uint TournamentNameId;
        public uint LeagueId;
        internal IReadOnlyList<PvPRosterEntry> Roster;

    }

    /// <summary>
    /// Sent by the <see cref="PvPDirector"/> to an arena zone when a player leaves a PvP match that is in progress:
    /// the duel of the match forfeits that player only.
    /// </summary>
    public sealed class MSG_FORFEITPVPPARTICIPANT : IServerMessage {

        public byte MessageOrder { get; } = 88;
        public byte ServiceID { get; } = 102;

        public ulong MatchId;
        public ulong CharId;

    }

    /// <summary>
    /// Sent by an <see cref="World.InstanceContainer"/> of a PvP match to its <see cref="World.GameWorld"/> when its
    /// last zone is dropped: the world removes the container.
    /// </summary>
    public sealed class MSG_MATCHCONTAINEREMPTY : IServerMessage {

        public byte MessageOrder { get; } = 84;
        public byte ServiceID { get; } = 102;

        public ulong OwnerId;

    }

    /// <summary>
    /// Called by a <see cref="PathMovementComponent"/> to itself to indicate the interval to check for interactions.
    /// </summary>
    public sealed class MSG_CREATUREFISHINTERACTIONINTERVAL : IServerMessage {

        public byte MessageOrder { get; } = 28;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Sent to a <see cref="Zone"/> to indicate a posted event.
    /// </summary>
    public class MSG_POSTEVENT : IServerMessage {

        public byte MessageOrder { get; } = 29;
        public byte ServiceID { get; } = 102;

        public ByteString EventName;
        public IActorRef PlayerActor;
        public CoreObject? PlayerGameObject;
        public bool SuppressTeleportResults;

        /// <summary>
        /// Set when a player spawned inside the volume that raised the event instead of walking into it.
        /// </summary>
        public bool PlayerSpawned;

        /// <summary>
        /// Set by the trigger supervisor once it has checked the trigger's requirements, so the trigger does not
        /// check them again against state the same event has since changed.
        /// </summary>
        public bool RequirementsChecked;

        /// <summary>
        /// The adjectives of the monster a Monster_Killed event is about; requirements on the event read them.
        /// </summary>
        public IReadOnlyList<string> Adjectives;

        /// <summary>
        /// The posting player's wizard, filled in by <see cref="PostEventWizardQuery"/> when requirements need it.
        /// </summary>
        public Wizard PlayerWizard;

    }

    /// <summary>
    /// Sent to a <see cref="Zone"/> by a ResStartStagedCinematic result. Cutscenes are not played, so the zone
    /// raises the end event the triggers wait for at once.
    /// </summary>
    public class MSG_STARTSTAGEDCINEMATIC : IServerMessage {

        public byte MessageOrder { get; } = 69;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;
        public CoreObject PlayerGameObject;

    }

    /// <summary>
    /// Sent to a player's session when an event was posted in the zone (or to the one player a quest result
    /// posts it for): active quest goals that list the event in their generic events complete.
    /// </summary>
    public class MSG_ZONEEVENTFORQUESTS : IServerMessage {

        public byte MessageOrder { get; } = 70;
        public byte ServiceID { get; } = 102;

        public string EventName;

    }

    /// <summary>
    /// Sent to a <see cref="Zone"/> by a token, counter or puzzle-variable result: the zone keeps the change in its
    /// script state for the player who triggered it.
    /// </summary>
    public class MSG_ZONESCRIPTRESULT : IServerMessage {

        public byte MessageOrder { get; } = 71;
        public byte ServiceID { get; } = 102;

        public Imcodec.ObjectProperty.TypeCache.Result Result;
        public CoreObject PlayerGameObject;

    }

    /// <summary>
    /// Sent to a <see cref="Zone"/> by a ResModifyTriggerObject result: the named object enters the state
    /// for every player in the zone, and the zone raises the object's EnterState event. A zone of an instance
    /// hands the message on to the instance's other zones when it does not hold the object itself, since the player may not be in the zone that holds it.
    /// </summary>
    public class MSG_MODIFYTRIGGEROBJECT : IServerMessage {

        public byte MessageOrder { get; } = 68;
        public byte ServiceID { get; } = 102;

        /// <summary>
        /// Whether the instance container already handed this message on, so the zone applies it and does not hand it on again.
        /// </summary>
        public bool Relayed;

        public string ObjectName;
        public string StateName;
        public IActorRef PlayerActor;
        public CoreObject PlayerGameObject;
        public bool PlayerSpawned;

    }

    /// <summary>
    /// Sent to a <see cref="Zone"/> by a ResRemoveTriggerObject result: the object with that zone tag, trigger-owned
    /// or placed in the zone, is removed for every player in the zone.
    /// </summary>
    public class MSG_REMOVETRIGGEROBJECT : IServerMessage {

        public byte MessageOrder { get; } = 73;
        public byte ServiceID { get; } = 102;

        public string ObjectName;

    }

    /// <summary>
    /// Sent to a <see cref="Zone"/> by a ResAddTriggerObject result: the placed object with that zone tag is
    /// brought back in the given state if a ResRemoveTriggerObject removed it.
    /// </summary>
    public class MSG_ADDTRIGGEROBJECT : IServerMessage {

        public byte MessageOrder { get; } = 79;
        public byte ServiceID { get; } = 102;

        public string ObjectName;
        public string StateName;

    }

    /// <summary>
    /// Sent by a <see cref="VolumeComponent"/> to a player's session when the player entered
    /// a quest-proximity volume and has one of that volume's goals active. The volume already
    /// matched the goal to itself; the session only needs to complete it.
    /// </summary>
    public sealed class MSG_COMPLETEPROXIMITYGOAL : IServerMessage {

        public byte MessageOrder { get; } = 63;
        public byte ServiceID { get; } = 102;

        /// <summary>
        /// The ID of the quest instance that owns the goal the player just completed.
        /// </summary>
        public ulong QuestID;

        /// <summary>
        /// The ID of the goal instance the player just completed by entering the volume.
        /// </summary>
        public ulong GoalID;

    }

    /// <summary>
    /// Sent by a <see cref="SessionActor"/> to a <see cref="Zone"/> to request a zone transfer.
    /// </summary>
    public class MSG_ZONETRANSFER : IServerMessage {

        public byte MessageOrder { get; } = 30;
        public byte ServiceID { get; } = 102;

        public string DestinationZone;
        public string DestinationLocation;
        public bool SendToClient = true;
        public bool IsPrivate = false;
        public ulong OwnerCharId;

        /// <summary>
        /// A fresh dungeon-sigil entry starts a NEW run: GameWorld drops the owner's stale copy of the
        /// destination before routing the transfer, so a second entry rebuilds the instance instead of
        /// rejoining the old one. Never set by re-attach or recall transfers.
        /// </summary>
        public bool ResetInstance;

        /// <summary>
        /// How the client is asked to load the house zone the player is entering. Null for every ordinary zone.
        /// </summary>
        public HouseEntry HouseEntry;

        /// <summary>
        /// The lot of the house the player is entering. Zero for every ordinary zone.
        /// </summary>
        public ulong HouseLotGid => HouseEntry?.LotGid ?? 0;

        /// <summary>A zone trigger's teleport (a door): one out of a dungeon is confirmed by the client first.</summary>
        public bool FromTrigger;

        /// <summary>The client confirmed leaving the dungeon (MSG_EXITCONFIRMTELEPORT).</summary>
        public bool ExitConfirmed;

    }

    /// <summary>
    /// Sent by a <see cref="Zone"/> to a <see cref="SessionActor"/> to respond to a zone transfer request.
    /// </summary>
    public class MSG_ZONETRANSFERRSP : IServerMessage {

        public byte MessageOrder { get; } = 31;
        public byte ServiceID { get; } = 102;

        public IActorRef ZoneActorRef;
        public ushort MobileId;
        public uint DynamicZoneId;
        public string ZoneDisplayName;
        public Vector3 Location;
        public float Orientation;
        public uint ErrorCode;
        public string ErrorMessage;
        public List<GID> CriticalObjects;

    }

    /// <summary>
    /// Sent by a <see cref="MoveService"/> to a <see cref="Zone"/> to indicate the player is moving.
    /// </summary>
    public class MSG_PLAYERMOVE : IServerMessage {

        public byte MessageOrder { get; } = 32;
        public byte ServiceID { get; } = 102;

        public CoreObject PlayerObject;
        public IActorRef PlayerActor;
        public Wizard PlayerWizard;

    }

    /// <summary>
    /// Sent by a <see cref="PathMovementComponent"/> to a <see cref="Zone"/> to indicate the creature is moving.
    public sealed class MSG_CREATUREMOVE : IServerMessage {

        public byte MessageOrder { get; } = 33;
        public byte ServiceID { get; } = 102;

        public CoreObject CreatureObject;
        public IActorRef CreatureActor;
        public ZoneEntity CreatureEntity;

    }

    /// <summary>
    /// Sent by a <see cref="MoveService"/> to itself to indicate that it's time to fish for interactions.
    /// </summary>
    public class MSG_PLAYERMOVEINTERVAL : IServerMessage {

        public byte MessageOrder { get; } = 34;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Called by a <see cref="CombatDuelComponent"/> to a <see cref="SessionActor"/> that they have fled
    /// or have been defeated in a combat duel and need to be sent back to the hub zone.
    /// </summary>
    public class MSG_SENDTOHUB : IServerMessage {

        public byte MessageOrder { get; } = 35;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Sent by a <see cref="Zone"/> to all <see cref="ZoneEntitySupervisor"/>s and <see cref="SessionActor"/>s that the zone
    /// is closing.
    /// </summary>
    public sealed class MSG_ZONECLOSED : IServerMessage {

        public byte MessageOrder { get; } = 36;
        public byte ServiceID { get; } = 102;

        public uint DynamicZoneId;

    }

    /// <summary>
    /// Sent by a <see cref="ZonePlayerSupervisor"/> to itself to indicate that all players need to be healed.
    /// </summary>
    public sealed class MSG_ZONEHEALTICK : IServerMessage {

        public byte MessageOrder { get; } = 37;
        public byte ServiceID { get; } = 102;

        public float MaxHealthPercent;

    }

    public sealed class MSG_ZONEINTERACTION : IServerMessage {

        public byte MessageOrder { get; } = 38;
        public byte ServiceID { get; } = 102;

        public ulong GlobalID;
        public string ServiceName;
        public uint ServiceIndex;
        public IActorRef PlayerActor;
        public Wizard PlayerCharacter;
        public CoreObject PlayerObject;
        public int Reinteract = 0;

    }

    public sealed class MSG_INSTANCECONTAINERHASZONE : IServerMessage {

        public byte MessageOrder { get; } = 39;
        public byte ServiceID { get; } = 102;

        public string ZoneName;

    }

    public sealed class MSG_INSTANCECONTAINERHASZONERSP : IServerMessage {

        public byte MessageOrder { get; } = 40;
        public byte ServiceID { get; } = 102;

        public bool HasZone;

    }

    public sealed class MSG_RANDOMFLIPS : IServerMessage {
        public byte MessageOrder { get; } = 41;
        public byte ServiceID { get; } = 102;
        public string ZoneName;
        public ulong SenderCharID;
    }

    public sealed class MSG_ZONEPATHSPAWN : IServerMessage {

        public byte MessageOrder { get; } = 42;
        public byte ServiceID { get; } = 102;

        public uint SpawnObjectID;

        // ResSpawn.m_activate: true switches the spawner on and spawns; false switches it off (no spawn).
        public bool Activate = true;

        // Spawn only when the spawner has nothing up (a character's remembered spawn coming back).
        public bool OnlyIfAbsent;

        // The player whose quest or trigger caused the spawn, if any. The spawned creature checks its
        // aggro radius against this player at once instead of waiting for the player's next step.
        public CoreObject PlayerObject;
        public IActorRef PlayerActor;
        public Wizard PlayerWizard;
    }

    /// <summary>
    /// ResDespawn by spawner: the path holding spawner <see cref="SpawnObjectID"/> switches it off and
    /// removes every creature it put out.
    /// </summary>
    public sealed class MSG_ZONEPATHDESPAWN : IServerMessage {

        public byte MessageOrder { get; } = 114;
        public byte ServiceID { get; } = 102;

        public uint SpawnObjectID;

    }

    /// <summary>
    /// Sent by a creature to its zone path before it is removed alive from a duel (the players fled or
    /// lost): its removal does not count as a defeat, and the spawn point puts it out again.
    /// </summary>
    public sealed class MSG_CREATURESURVIVED : IServerMessage {

        public byte MessageOrder { get; } = 106;
        public byte ServiceID { get; } = 102;

        public GID GameObjectID;

    }

    /// <summary>
    /// Sent by a zone path to one of the creatures it spawned: remove yourself from the zone.
    /// </summary>
    public sealed class MSG_ENTITYDESPAWN : IServerMessage {

        public byte MessageOrder { get; } = 105;
        public byte ServiceID { get; } = 102;

    }

    public sealed class MSG_ENTERSTATE : IServerMessage {

        public byte MessageOrder { get; } = 43;
        public byte ServiceID { get; } = 102;

        public string StateName;
        public string ObjectName;
        public bool ExclusiveToSender = false;
        public IActorRef Sender;

    }

    public sealed class MSG_REMOVEOBJECT : IServerMessage {

        public byte MessageOrder { get; } = 44;
        public byte ServiceID { get; } = 102;
        public string ObjectName;
        public ulong TemplateID;

    }

    public sealed class MSG_WIZBANGUPDATEINTERVAL : IServerMessage {

        public byte MessageOrder { get; } = 45;
        public byte ServiceID { get; } = 102;

    }

    public sealed class MSG_TRIGGERSEAMLESSTRANSITION : IServerMessage {

        public byte MessageOrder { get; } = 46;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;
        public Wizard PlayerCharacter;
        public CoreObject PlayerObject;

    }

    public sealed class MSG_STARTSEAMLESSTRANSITION : IServerMessage {

        public byte MessageOrder { get; } = 47;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;
        public Wizard PlayerCharacter;
        public CoreObject PlayerObject;

    }

    public sealed class MSG_PRELOGIN : IServerMessage {

        public byte MessageOrder { get; } = 48;
        public byte ServiceID { get; } = 102;

    }

    public sealed class MSG_REGISTERCRITICALOBJECT : IServerMessage {

        public byte MessageOrder { get; } = 49;
        public byte ServiceID { get; } = 102;

        public GID ObjectID;

    }


    public sealed class MSG_DELAYEDDELETEOBJECT : IServerMessage {

        public byte MessageOrder { get; } = 50;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// PipeTo aggregate carrying the result of an instance-container zone-exists query
    /// back to GameWorld for final processing.
    /// </summary>
    public sealed class MSG_INSTANCECONTAINER_QUERY_RESULT : IServerMessage {

        public byte MessageOrder { get; } = 51;
        public byte ServiceID { get; } = 102;

        public IActorRef OriginalSender;
        public MSG_INSTANCECONTAINERHASZONERSP Response;
        public MSG_ZONETRANSFER OriginalTransfer;

    }

    /// <summary>
    /// PipeTo aggregate carrying concurrent wizard-query results for a wizbang update tick.
    /// </summary>
    public sealed class MSG_WIZBANG_UPDATE_RESULT : IServerMessage {

        public byte MessageOrder { get; } = 52;
        public byte ServiceID { get; } = 102;

        public IActorRef[] PlayerActors;
        public Wizard[] Wizards;

    }

    /// <summary>
    /// Periodic timer tick that flushes batched player/creature moves to supervisors.
    /// </summary>
    public sealed class MSG_FLUSHMOVES : IServerMessage {

        public byte MessageOrder { get; } = 53;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Requests the zone to spawn a new entity from a CoreObject + CoreTemplate.
    /// </summary>
    public sealed class MSG_SPAWNENTITY : IServerMessage {

        public byte MessageOrder { get; } = 65;
        public byte ServiceID { get; } = 102;

        public CoreObject CoreObject;
        public CoreTemplate Template;
        /// <summary>Optional: the player actor requesting the spawn (for routing).</summary>
        public IActorRef Requester;

    }

    /// <summary>
    /// Timer-fired message that releases a mobile ID back to the pool after a cooldown,
    /// preventing races between MSG_REMOVEOBJECT delivery and mobile ID reuse.
    /// </summary>
    public sealed class MSG_RELEASEMOBILEID : IServerMessage {

        public byte MessageOrder { get; } = 54;
        public byte ServiceID { get; } = 102;

        public ushort MobileId;

    }

    /// <summary>
    /// Sent by a session service to a <see cref="Zone"/> to fetch its loaded <see cref="WizZoneData"/>,
    /// e.g. to check zone flags like m_noMounts.
    /// </summary>
    public sealed class MSG_QUERYZONEDATA : IServerMessage {

        public byte MessageOrder { get; } = 55;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Sent by a <see cref="Zone"/> in response to <see cref="MSG_QUERYZONEDATA"/>.
    /// </summary>
    public sealed class MSG_QUERYZONEDATARSP : IServerMessage {

        public byte MessageOrder { get; } = 56;
        public byte ServiceID { get; } = 102;

        public WizZoneData ZoneData;

    }

    /// <summary>
    /// Sent by a result handler to a <see cref="Zone"/> to find the dueling creature that has
    /// the given player in its aggro radius, e.g. for <c>ResInitiateCombat</c>. Any number of
    /// creatures may reply; the first reply wins.
    /// </summary>
    public sealed class MSG_QUERYNEARESTDUELTARGET : IServerMessage {

        public byte MessageOrder { get; } = 57;
        public byte ServiceID { get; } = 102;

        public CoreObject PlayerGameObject;

    }

    /// <summary>
    /// Sent by a dueling creature in response to <see cref="MSG_QUERYNEARESTDUELTARGET"/>.
    /// </summary>
    public sealed class MSG_QUERYNEARESTDUELTARGETRSP : IServerMessage {

        public byte MessageOrder { get; } = 58;
        public byte ServiceID { get; } = 102;

        public IActorRef CreatureActor;
        public CoreObject CreatureObject;

    }

    /// <summary>
    /// Server-internal: tells a duel component to spawn a summoned minion once the summon cast
    /// animation has played.
    /// </summary>
    public sealed class MSG_DEFERREDMINIONSUMMON : IServerMessage {

        public byte MessageOrder { get; } = 59;
        public byte ServiceID { get; } = 102;

        public uint CreatureTid;
        public CombatDuelSubCircle Caster;

    }

    /// <summary>
    /// Server-internal: tells a duel component to send a caster their post-cast mana once the cast
    /// animation has played, so the mana drop doesn't reveal a spell's outcome before it animates.
    /// </summary>
    public sealed class MSG_DEFERREDMANASYNC : IServerMessage {

        public byte MessageOrder { get; } = 61;
        public byte ServiceID { get; } = 102;

        public CombatDuelSubCircle Caster;
        public int NewMana;

    }

    /// <summary>
    /// Sent by a <see cref="Components.InteractDungeonSigilComponent"/> (zone actor) to the pressing
    /// player's <see cref="Services.ZoneService"/>: the player pressed X on a dungeon sigil and wants to
    /// enter. Carries everything the session needs to run the countdown and transfer, resolved by the
    /// pad entity from the zone's teleport data. Never sent over the wire.
    /// </summary>
    public sealed class MSG_STARTSIGILENTRY : IServerMessage {

        public byte MessageOrder { get; } = 60;
        public byte ServiceID { get; } = 102;

        /// <summary>The pad position, "X,Y,Z,heading" (heading = the pad's Z-orientation).</summary>
        public string SigilLoc;

        /// <summary>The pad OBJECT's global id, used to trip the client's native on-face countdown.</summary>
        public ulong SigilGID;

        /// <summary>The sigil template name (m_sigilType), used to resolve the sub-circle face slots.</summary>
        public string SigilType;

        /// <summary>The pad's detection radius (m_radius); the player must stay within it to enter.</summary>
        public float Radius;

        /// <summary>The instance zone the sigil leads to.</summary>
        public string DestinationZone;

        /// <summary>The arrival position inside the instance, "X,Y,Z,heading".</summary>
        public string DestinationLoc;

        /// <summary>
        /// The sigil circle the player stands in, counted over the player circles of the template.
        /// </summary>
        public int SlotIndex;

        /// <summary>
        /// The countdown length; zero uses the default.
        /// </summary>
        public float CountdownSeconds;

        /// <summary>
        /// The minigame sigil that seats the player, or null for a dungeon sigil. A seated player's countdown is
        /// shown to the whole zone and the sigil hears when the player leaves it.
        /// </summary>
        public IActorRef SigilRef;

        /// <summary>
        /// The character whose private instance the sigil's players share; zero is the player.
        /// </summary>
        public ulong RoomOwnerCharId;

        /// <summary>
        /// The other player on the sigil, or zero.
        /// </summary>
        public ulong PartnerCharId;

    }

    /// <summary>
    /// Delayed self-message a <see cref="Services.ZoneService"/> fires once a dungeon-sigil countdown
    /// completes: verifies the player is still on the pad, then transfers them into the instance.
    /// </summary>
    public sealed class MSG_SIGILENTER : IServerMessage {

        public byte MessageOrder { get; } = 61;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Sent by <see cref="World.GameWorld"/> to an <see cref="World.InstanceContainer"/>: drop the loaded
    /// copy of <see cref="ZoneName"/> (stop the zone actor) so the next transfer builds a fresh instance.
    /// </summary>
    public sealed class MSG_DROPINSTANCEZONE : IServerMessage {

        public byte MessageOrder { get; } = 62;
        public byte ServiceID { get; } = 102;

        public string ZoneName;

        /// <summary>
        /// Sent by the zone itself after standing empty: the container keeps a zone a dungeon run holds
        /// (<see cref="World.DungeonRuns"/>).
        /// </summary>
        public bool Idle;

    }

    /// <summary>
    /// Timer-fired message to a zone supervisor or <see cref="ZonePath"/> that gives up on entities that
    /// never answered their <see cref="MSG_ZONEOBJECTLOADBEGIN"/>. <see cref="Entity"/> names one entity;
    /// null means every entity still loading.
    /// </summary>
    public sealed class MSG_ENTITYLOADTIMEOUT : IServerMessage {

        public byte MessageOrder { get; } = 64;
        public byte ServiceID { get; } = 102;

        public IActorRef Entity;

    }

    /// <summary>
    /// Sent by an owner's EquipmentService to the zone's objects: the summoned pet whose world GID is
    /// <see cref="PetGlobalId"/> leaves the world for everyone in the zone.
    /// </summary>
    public sealed class MSG_DISMISSPET : IServerMessage {

        public byte MessageOrder { get; } = 67;
        public byte ServiceID { get; } = 102;

        public ulong PetGlobalId;

    }

    /// <summary>
    /// Timer-fired message to an instanced <see cref="Zone"/>: it has had no players for the configured
    /// idle time, so it asks its <see cref="InstanceContainer"/> to drop it.
    /// </summary>
    public sealed class MSG_INSTANCEIDLEEXPIRE : IServerMessage {

        public byte MessageOrder { get; } = 72;
        public byte ServiceID { get; } = 102;

        /// <summary>The zone was let go (its dungeon run ended, or a sigil room that is no dungeon): with players
        /// still in it, it drops as soon as the last of them leaves.</summary>
        public bool Released;

    }

    /// <summary>
    /// Sent to a <see cref="Zone"/> by a session that starts or completes a dungeon quest or goal. The zone records
    /// it as the instance's progress and answers with <see cref="MSG_CLAIMINSTANCEQUESTRSP"/>. A goal completion
    /// the zone has not seen yet is also told to every other player in the instance.
    /// </summary>
    public sealed class MSG_CLAIMINSTANCEQUEST : IServerMessage {

        public byte MessageOrder { get; } = 74;
        public byte ServiceID { get; } = 102;

        public InstanceQuestClaimKind Kind;
        public string QuestName;
        public string GoalName;
        public IActorRef Origin;

    }

    /// <summary>
    /// The zone's answer to <see cref="MSG_CLAIMINSTANCEQUEST"/>: whether the claim was the first for this
    /// instance, so the world effects of the quest step run only for it. Always true outside an instance.
    /// </summary>
    public sealed class MSG_CLAIMINSTANCEQUESTRSP : IServerMessage {

        public byte MessageOrder { get; } = 75;
        public byte ServiceID { get; } = 102;

        public bool First;

    }

    /// <summary>
    /// Broadcast to a zone's sigils by a player's quest service when the player's quests change (one is
    /// accepted, completed or removed), so objects that depend on them (a sigil's glow) are checked again.
    /// </summary>
    public sealed class MSG_PLAYERQUESTSCHANGED : IServerMessage {

        public byte MessageOrder { get; } = 107;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;
        public Wizard Wizard;

    }

    /// <summary>
    /// Sent to a <see cref="Zone"/> by a session that enters it, asking for the dungeon quest progress of the instance.
    /// </summary>
    public sealed class MSG_QUERYINSTANCEQUESTS : IServerMessage {

        public byte MessageOrder { get; } = 76;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// The dungeon quest progress of an instance: the quests it finished and, per quest, the goals it completed
    /// in order.
    /// </summary>
    public sealed class MSG_QUERYINSTANCEQUESTSRSP : IServerMessage {

        public byte MessageOrder { get; } = 77;
        public byte ServiceID { get; } = 102;

        public bool IsInstance;
        public string[] CompletedQuests = [];
        public Dictionary<string, string[]> CompletedGoals = [];
        public string[] Zones = [];

    }

    /// <summary>
    /// Sent to every other session in an instance when a player completes a dungeon quest goal: the same goal
    /// completes for them.
    /// </summary>
    public sealed class MSG_INSTANCEGOALCOMPLETED : IServerMessage {

        public byte MessageOrder { get; } = 78;
        public byte ServiceID { get; } = 102;

        public IActorRef Origin;
        public string QuestName;
        public string GoalName;

    }

    /// <summary>
    /// Sent to a player's session by a house door the player walked up to: the session works out the house on the
    /// other side and starts the zone transfer.
    /// </summary>
    public sealed class MSG_HOUSEDOOR : IServerMessage {

        public byte MessageOrder { get; } = 80;
        public byte ServiceID { get; } = 102;

        public ulong DoorGid;
        public string LocationName;

    }

    /// <summary>
    /// Sent to a silver chest by the minigame process when its player is in the chest game.
    /// </summary>
    public sealed class MSG_CHEST_GAME_STARTED : IServerMessage {

        public byte MessageOrder { get; } = 85;
        public byte ServiceID { get; } = 102;

        public ulong CharId;

    }

    /// <summary>
    /// Sent to a silver chest by the minigame process when the chest game was played to the end. The chest is
    /// used up, won or lost.
    /// </summary>
    public sealed class MSG_CHEST_GAME_RESULT : IServerMessage {

        public byte MessageOrder { get; } = 86;
        public byte ServiceID { get; } = 102;

        public ulong CharId;
        public bool Won;

    }

    /// <summary>
    /// Sent to a silver chest when its chest game did not start or ended without a result, so the player's
    /// hold on the chest ends.
    /// </summary>
    public sealed class MSG_CHEST_GAME_ABORTED : IServerMessage {

        public byte MessageOrder { get; } = 87;
        public byte ServiceID { get; } = 102;

        public ulong CharId;

    }

    /// <summary>
    /// Sent by a minigame sigil to a seated player's session when a second player sits down: the
    /// player's countdown starts over and both go to the first player's instance.
    /// </summary>
    public sealed class MSG_SIGILPARTNERJOINED : IServerMessage {

        public byte MessageOrder { get; } = 89;
        public byte ServiceID { get; } = 102;

        public ulong PartnerCharId;
        public ulong RoomOwnerCharId;

    }

    /// <summary>
    /// Sent by a minigame sigil to a seated player's session when the other player stepped off: the
    /// countdown goes on and the player goes alone.
    /// </summary>
    public sealed class MSG_SIGILPARTNERLEFT : IServerMessage {

        public byte MessageOrder { get; } = 90;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Sent by a seated player's session to its minigame sigil when the player left the sigil, either by
    /// stepping off or by entering the sigil's zone.
    /// </summary>
    public sealed class MSG_SIGILOCCUPANTLEFT : IServerMessage {

        public byte MessageOrder { get; } = 91;
        public byte ServiceID { get; } = 102;

        public ulong CharId;

        /// <summary>
        /// True if the player went through the sigil, so the other player is not told.
        /// </summary>
        public bool Entered;

    }

    /// <summary>
    /// Sent by the ZoneService to the other services just before a minigame sigil sends the player to its zone.
    /// </summary>
    public sealed class MSG_SIGILROOMENTERING : IServerMessage {

        public byte MessageOrder { get; } = 92;
        public byte ServiceID { get; } = 102;

        public string DestinationZone;
        public ulong RoomOwnerCharId;
        public ulong PartnerCharId;

        /// <summary>
        /// The zone the player left from, to go back to.
        /// </summary>
        public string ReturnZone;

        /// <summary>
        /// The sigil's position in <see cref="ReturnZone"/>, "X,Y,Z,heading".
        /// </summary>
        public string ReturnLocation;

    }

    /// <summary>
    /// Sent by a pet game room to a player's session when the player joins the room's zone.
    /// </summary>
    public sealed class MSG_PETGAMEROOMJOINED : IServerMessage {

        public byte MessageOrder { get; } = 93;
        public byte ServiceID { get; } = 102;

        /// <summary>
        /// The pet game the room's game object runs.
        /// </summary>
        public string GameName;

        /// <summary>
        /// The players already in the room, by character id, with their sessions.
        /// </summary>
        public Dictionary<ulong, IActorRef> OtherPlayers;

    }

    /// <summary>
    /// Sent by a pet game room to the sessions of the players in it when another player joins.
    /// </summary>
    public sealed class MSG_PETGAMEROOMPLAYERJOINED : IServerMessage {

        public byte MessageOrder { get; } = 94;
        public byte ServiceID { get; } = 102;

        public ulong CharId;
        public IActorRef Session;

    }

    /// <summary>
    /// Sent by a pet game room to the sessions of the players in it when a player leaves.
    /// </summary>
    public sealed class MSG_PETGAMEROOMPLAYERLEFT : IServerMessage {

        public byte MessageOrder { get; } = 95;
        public byte ServiceID { get; } = 102;

        public ulong CharId;

    }

    /// <summary>
    /// Internal timer message: a minigame sigil lights itself again for everyone after a player stepped off.
    /// </summary>
    public sealed class MSG_SIGILRELIGHT : IServerMessage {

        public byte MessageOrder { get; } = 96;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// PipeTo reply carrying a player's wizard (or null on timeout or failure) back to an NPC's service component.
    /// </summary>
    public sealed class MSG_SERVICEOPTIONS_RESULT : IServerMessage {

        public byte MessageOrder { get; } = 97;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;
        public Wizard Wizard;
        public int Reinteract;

    }

    /// <summary>
    /// Sent by an empty public <see cref="Zone"/> to <see cref="World.GameWorld"/>: it has been idle long enough to
    /// stop. The game world holds new transfers for it and answers with <see cref="MSG_PUBLICZONESTOPCHECK"/>.
    /// </summary>
    public sealed class MSG_PUBLICZONEIDLE : IServerMessage {

        public byte MessageOrder { get; } = 98;
        public byte ServiceID { get; } = 102;

        public string ZoneName;

    }

    /// <summary>
    /// Sent by <see cref="World.GameWorld"/> to a public <see cref="Zone"/> that asked to stop: every transfer sent
    /// before this message has arrived. The zone stops, or answers with <see cref="MSG_PUBLICZONEKEEP"/>.
    /// </summary>
    public sealed class MSG_PUBLICZONESTOPCHECK : IServerMessage {

        public byte MessageOrder { get; } = 99;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Sent by a public <see cref="Zone"/> to <see cref="World.GameWorld"/>: it got a player or a transfer after
    /// asking to stop, so it stays and the held transfers go to it.
    /// </summary>
    public sealed class MSG_PUBLICZONEKEEP : IServerMessage {

        public byte MessageOrder { get; } = 100;
        public byte ServiceID { get; } = 102;

        public string ZoneName;

    }

    /// <summary>
    /// Timer-fired message to an <see cref="World.InstanceContainer"/> that holds no zones: it tells
    /// <see cref="World.GameWorld"/> with <see cref="MSG_INSTANCECONTAINEREMPTY"/>.
    /// </summary>
    public sealed class MSG_INSTANCECONTAINERIDLE : IServerMessage {

        public byte MessageOrder { get; } = 101;
        public byte ServiceID { get; } = 102;

    }

    /// <summary>
    /// Sent by an empty <see cref="World.InstanceContainer"/> to <see cref="World.GameWorld"/>, which stops the
    /// container unless a load or transfer for its owner is still pending.
    /// </summary>
    public sealed class MSG_INSTANCECONTAINEREMPTY : IServerMessage {

        public byte MessageOrder { get; } = 102;
        public byte ServiceID { get; } = 102;

        public ulong OwnerCharId;

    }

    /// <summary>
    /// Sent by a session (through the game server and game world) to the instance container of
    /// <see cref="OwnerCharId"/> when a dungeon resets: each of the zones that stands empty is dropped, so the
    /// next visit builds it fresh. A zone someone is still in stays.
    /// </summary>
    public sealed class MSG_RELEASEDUNGEONZONES : IServerMessage {

        public byte MessageOrder { get; } = 108;
        public byte ServiceID { get; } = 102;

        public ulong OwnerCharId;
        public string[] ZoneNames = [];

    }

    /// <summary>
    /// Server-internal: a fight a zone trigger starts (<c>ResInitiateCombat</c>) names the creatures that fight
    /// together by their spawners' zone tags, wherever they stand. Broadcast to the paths, which pass it to the
    /// creatures they spawned with one of those tags; each then asks to join the fight <see cref="PlayerActor"/> is in.
    /// </summary>
    public sealed class MSG_PULLTAGGEDINTODUEL : IServerMessage {

        public byte MessageOrder { get; } = 109;
        public byte ServiceID { get; } = 102;

        public HashSet<string> MonsterTags = new(StringComparer.OrdinalIgnoreCase);
        public IActorRef PlayerActor;

    }

    /// <summary>
    /// Server-internal: broadcast to the sigils by a creature named in <see cref="MSG_PULLTAGGEDINTODUEL"/>. The
    /// sigil whose fight holds <see cref="PlayerActor"/> seats the creature, if a monster circle is free.
    /// </summary>
    public sealed class MSG_JOINPLAYERSDUEL : IServerMessage {

        public byte MessageOrder { get; } = 110;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;
        public IActorRef CreatureActor;
        public CoreObject CreatureObject;

    }

    /// <summary>
    /// Server-internal: a fight a zone trigger starts asks for the creature it names first (a boss, before its
    /// minions), wherever it stands, to start the fight with. Broadcast to the paths and forwarded, so the creature
    /// answers the asker with <see cref="MSG_QUERYNEARESTDUELTARGETRSP"/>; a defeated one stays silent.
    /// </summary>
    public sealed class MSG_QUERYTAGGEDDUELTARGET : IServerMessage {

        public byte MessageOrder { get; } = 111;
        public byte ServiceID { get; } = 102;

        public string MonsterTag;

    }

    /// <summary>
    /// Server-internal: a zone's trigger supervisor, to itself, once a player who just joined has settled in (their
    /// EnterZone ran) or waited long enough; the volume events held for them since they joined are let through.
    /// </summary>
    public sealed class MSG_RELEASEARRIVALEVENTS : IServerMessage {

        public byte MessageOrder { get; } = 112;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;

    }

    /// <summary>
    /// Server-internal: a player's ritual cantrip (Magic Touch and the like) landed on a zone object; sent by the
    /// caster's CantripService to the object, whose <c>RitualObjectComponent</c> counts it and activates the ritual.
    /// </summary>
    public sealed class MSG_RITUALCAST : IServerMessage {

        public byte MessageOrder { get; } = 113;
        public byte ServiceID { get; } = 102;

        public IActorRef PlayerActor;
        public CoreObject PlayerGameObject;
        public Wizard PlayerWizard;
        public string CantripName;

    }

    /// <summary>
    /// Called by a <see cref="PathMovementComponent"/> to itself while a creature travels between nodes, to send
    /// its interpolated position.
    /// </summary>
    public sealed class MSG_CREATURETRAVELUPDATEINTERVAL : IServerMessage {

        public byte MessageOrder { get; } = 103;
        public byte ServiceID { get; } = 102;

    }

}
