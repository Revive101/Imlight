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
 * ZONE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages a game world zone including loading, player transfers, entity tracking, 
 * and communication between zone supervisors.
 * 
 * USAGE EXAMPLE:
 * var zoneActor = Context.ActorOf(Zone.Props("MyWorld/Hub", 12345, false));
 * 
 * NOTE:
 * Uses Akka actor model for asynchronous communication and supervisor pattern.
 * Zone loading is handled asynchronously with a timeout mechanism.
 * Mobile ID allocation is thread-safe using locks.
 *
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Akka.Actor;
using Imcodec.IO;
using Imcodec.Math;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.Zone.Supervisors;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Core;

/// <summary>
/// Represents a zone in the game world.
/// </summary>
public class Zone : ReceiveProtocolDispatcher, IWithTimers {

    private const ushort RESERVED_MOBILE_ID_MAX = ushort.MaxValue / 20; // 5% of the maximum mobile ID count is reserved for special objects.
    private static readonly Vector4 s_locationFailedGiveaway = new(float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue);

    /// <summary>
    /// The zone data as loaded from game client data.
    /// </summary>
    public WizZoneData ZoneData { get; private set; }

    /// <summary>
    /// Whether this zone is a private, per-owner instance (a dungeon/raid loaded under an
    /// <see cref="World.InstanceContainer"/>) rather than a shared public zone.
    /// </summary>
    public bool IsInstance { get; }

    /// <summary>
    /// The owner of the instance this zone is in: a character, or the item of a Monstrodome whose arena it is; 0 for a shared zone.
    /// </summary>
    public ulong OwnerCharId { get; }

    /// <summary>
    /// The requirements of the entrance trigger behind each trigger-spawned gauntlet door of this zone
    /// instance, by the door's zone tag (e.g. "PA_ArenaDoor01"). A door looks open to a player who meets
    /// them (see QuestGateDoorComponent). Filled by the trigger supervisor when the zone loads.
    /// </summary>
    internal System.Collections.Concurrent.ConcurrentDictionary<string, RequirementList> GateRequirements { get; }
        = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The zone path, formatted as it would be in the access pass.
    /// </summary>
    public string ZonePath { get; init; }

    /// <summary>
    /// The pretty name of the zone, as displayed in the game client.
    /// If the zone data is not loaded, this will be the same as <see cref="ZonePath"/>.
    /// </summary>
    public string ZoneName {
        get {
            if (ZoneData is null) {
                return ZonePath;
            }

            return ZoneData.m_zoneDisplayName;
        }
    }

    /// <summary>
    /// The state of every named object in this zone instance, read by trigger requirements.
    /// </summary>

    /// <summary>
    /// The tokens, counters and puzzle variables of this zone instance, read by trigger requirements.
    /// </summary>
    public ZoneScriptState ScriptState { get; }

    public ITimerScheduler Timers { get; set; }

    private readonly uint _dynamicZoneId;
    private readonly Lock _mobileIdLock = new();
    private readonly List<IActorRef> _supervisors = [];
    private readonly IActorRef _sigilSupervisor;
    private readonly IActorRef _statueSupervisor;
    private readonly IActorRef _playerSupervisor;
    private readonly IActorRef _objectSupervisor;
    private readonly IActorRef _volumeSupervisor;
    private readonly IActorRef _triggerSupervisor;
    private readonly IActorRef _pathSupervisor;
    private readonly IActorRef _monstrodomeSupervisor;
    private readonly Stopwatch _zoneLoadTimer;
    private readonly Dictionary<IActorRef, IServerMessage> _pendingPlayerEvents = [];
    private readonly HashSet<ushort> _mobileIdMap = [];
    private readonly Dictionary<IActorRef, bool> _supervisorLoadResults = [];
    private readonly HashSet<GID> _criticalObjectIds = [];
    private bool _isLoading;
    private readonly HashSet<IActorRef> _players = [];
    // The zones this one's teleports lead to, which each player coming in has the client download.
    private GAME_5_PROTOCOL.MSG_DOWNLOADPACKAGE _adjacentZonesDownload;
    private const string IDLE_EXPIRE_TIMER = "instance-idle-expire";
    // Let go while wizards were in it (MSG_INSTANCEIDLEEXPIRE.Released): drops when the last one leaves.
    private bool _dropWhenEmpty;
    private const int DEFAULT_INSTANCE_IDLE_MINUTES = 10;
    private const int PUBLIC_ZONE_IDLE_MINUTES = 10; // todo: tune
    private bool _activitySinceIdleRequest;
    private readonly List<ZONE_102_PROTOCOL.MSG_PLAYERMOVE> _pendingPlayerMoves = [];
    private readonly List<ZONE_102_PROTOCOL.MSG_CREATUREMOVE> _pendingCreatureMoves = [];

    /// <summary>
    /// Creates a new zone from the path of the zone, formatted as it would be in the access pass.
    /// </summary>
    /// <param name="zonePath">The path of the zone, formatted as it would be in the access pass.</param>
    /// <param name="dynamicZoneId">The dynamic zone ID of the zone.</param>
    /// <param name="isInstance">Whether this zone is a private, per-owner instance.</param>
    /// <param name="questProgress">The quest progress shared by the zones of one instance container; null for a zone of its own.</param>
    /// <param name="ownerCharId">The character whose instance this is; 0 for a shared zone.</param>
    public Zone(string zonePath, uint dynamicZoneId, bool isInstance, InstanceQuestProgress questProgress = null, ulong ownerCharId = 0) {
        this.ScriptState = new ZoneScriptState(questProgress);
        this.ZonePath = zonePath;
        this._dynamicZoneId = dynamicZoneId;
        this.IsInstance = isInstance;
        this.OwnerCharId = ownerCharId;
        this._isLoading = true;
        this._zoneLoadTimer = new Stopwatch();

        _objectSupervisor = CreateSupervisor<ZoneObjectSupervisor>();
        _supervisors.Add(_objectSupervisor);
        _volumeSupervisor = CreateSupervisor<ZoneVolumeSupervisor>();
        _supervisors.Add(_volumeSupervisor);
        _triggerSupervisor = CreateSupervisor<ZoneTriggerSupervisor>();
        _supervisors.Add(_triggerSupervisor);
        _playerSupervisor = CreateSupervisor<ZonePlayerSupervisor>();
        _supervisors.Add(_playerSupervisor);
        _pathSupervisor = CreateSupervisor<ZonePathSupervisor>();
        _supervisors.Add(_pathSupervisor);
        _sigilSupervisor = CreateSupervisor<ZoneSigilSupervisor>();
        _supervisors.Add(_sigilSupervisor);
        _statueSupervisor = CreateSupervisor<ZoneStatueSupervisor>();
        _supervisors.Add(_statueSupervisor);

        // A Monstrodome's arena stands the owner's creatures, as echoes, at its sigil.
        if (isInstance && ownerCharId != 0 && Housing.Items.Monstrodome.IsArenaZone(zonePath)) {
            _monstrodomeSupervisor = CreateSupervisor<ZoneMonstrodomeSupervisor>();
            _supervisors.Add(_monstrodomeSupervisor);
        }

        Timers.StartPeriodicTimer("flush-moves", new ZONE_102_PROTOCOL.MSG_FLUSHMOVES(),
            TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(250));

        _zoneLoadTimer.Restart();
        _isLoading = true;

        Logger.Debug("Zone {ZoneName} begins load.", Logger.Args(ZoneName));
    }

    // Props
    public static Props Props(string zonePath, uint dynamicZoneId, bool isInstance, InstanceQuestProgress questProgress = null,
                              ulong ownerCharId = 0)
        => Akka.Actor.Props.Create(() => new Zone(zonePath, dynamicZoneId, isInstance, questProgress, ownerCharId))
            .WithMailbox("akka.actor.mailbox.zone-priority");

    protected override void PreRestart(Exception reason, object message) {
        Logger.Error("Zone {ZoneName} restarts for: {Exception}", Logger.Args(ZoneName, reason));
        base.PreRestart(reason, message);
    }

    /// <summary>
    /// Closes the zone and stops all child actors.
    /// </summary>
    protected void CloseZone() {
        var msg = new ZONE_102_PROTOCOL.MSG_ZONECLOSED() {
            DynamicZoneId = _dynamicZoneId
        };

        // Inform any pending player events that the zone is closing.
        foreach (var (player, _) in _pendingPlayerEvents) {
            var rsp = new ZONE_102_PROTOCOL.MSG_ZONETRANSFERRSP {
                ZoneActorRef = Self,
                DynamicZoneId = _dynamicZoneId,
                ErrorCode = 1,
                MobileId = 0,
                ZoneDisplayName = ZoneName
            };

            player.Tell(rsp);
        }

        // Inform the supervisor (GameWorld) that the zone is closing.
        Context.Parent.Tell(msg);
        Context.Stop(Self);
    }

    #region Handlers

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONETRANSFER))]
    protected virtual void ReceiveZoneTransfer(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message) {
        if (_isLoading) {
            _pendingPlayerEvents[Sender] = message;

            return;
        }

        ProcessZoneTransfer(message, Sender);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ADDPLAYER))]
    protected virtual void ReceiveAddPlayer(ZONE_102_PROTOCOL.MSG_ADDPLAYER message) {
        if (_isLoading) {
            _pendingPlayerEvents[message.PlayerActor] = message;

            return;
        }

        _players.Add(message.PlayerActor);
        _activitySinceIdleRequest = true;
        Timers.Cancel(IDLE_EXPIRE_TIMER);
        InformZoneSupervisors(message.PlayerActor, message);
        if (_adjacentZonesDownload is not null) {
            message.PlayerActor.Tell(_adjacentZonesDownload);
        }
        RestoreRememberedSpawns(message.Wizard);
        
        // Send response to confirm player was added
        var response = new ZONE_102_PROTOCOL.MSG_ADDPLAYERRSP {
            WizardGameObject = message.PlayerObject
        };
        Sender.Tell(response);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_REMOVEPLAYER))]
    protected virtual void ReceiveRemovePlayer(ZONE_102_PROTOCOL.MSG_REMOVEPLAYER message) {
        if (_isLoading) {
            _pendingPlayerEvents.Remove(message.PlayerActor);
            ReplyToRemovePlayer();

            return;
        }

        if (!_players.Contains(message.PlayerActor)) {
            ReplyToRemovePlayer();

            return;
        }

        // The leaver is counted until the supervisors are told: the Players target is gated on a non-empty set.
        InformZoneSupervisors(message.PlayerActor, message);
        _players.Remove(message.PlayerActor);
        _pendingPlayerMoves.RemoveAll(move => move.PlayerActor.Equals(message.PlayerActor));
        ReleaseObjectIdentifier(message.MobileId);
        if (_dropWhenEmpty && _players.Count == 0 && !_isLoading) {
            Self.Tell(new ZONE_102_PROTOCOL.MSG_INSTANCEIDLEEXPIRE());
        }
        else {
            ScheduleIdleExpiryIfEmpty();
        }

        ReplyToRemovePlayer();
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PLAYERMOVE))]
    protected virtual void ReceivePlayerMove(ZONE_102_PROTOCOL.MSG_PLAYERMOVE message) {
        if (_isLoading) {
            _pendingPlayerEvents[message.PlayerActor] = message;
            return;
        }

        if (!_players.Contains(message.PlayerActor)) {
            Logger.Debug("Zone {ZoneName} dropped a move from a player who is not in the zone.", Logger.Args(ZoneName));

            return;
        }

        if (!IsMobileIdInUse(message.PlayerObject.m_nMobileID)) {
            return;
        }

        _pendingPlayerMoves.Add(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_CREATUREMOVE))]
    protected virtual void ReceiveCreatureMove(ZONE_102_PROTOCOL.MSG_CREATUREMOVE message) {
        if (_players.Count == 0) {
            return;
        }

        if (!IsMobileIdInUse(message.CreatureObject.m_nMobileID)) {
            return;
        }

        _pendingCreatureMoves.Add(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_FLUSHMOVES))]
    private void ReceiveFlushMoves(ZONE_102_PROTOCOL.MSG_FLUSHMOVES _) {
        if (_pendingPlayerMoves.Count > 0) {
            var moves = _pendingPlayerMoves.Where(move => _players.Contains(move.PlayerActor)).ToArray();
            _pendingPlayerMoves.Clear();
            if (moves.Length > 0) {
                DispatchBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                    Messages = moves,
                    // Triggers: the objects they spawn (arena doors) follow players too; see ZoneTriggerSupervisor.
                    Targets = ZoneBroadcastTarget.Objects
                            | ZoneBroadcastTarget.Triggers
                            | ZoneBroadcastTarget.Volumes
                            | ZoneBroadcastTarget.Sigils
                            | ZoneBroadcastTarget.Statues
                            | ZoneBroadcastTarget.Paths,
                });
            }
        }

        if (_pendingCreatureMoves.Count > 0) {
            var moves = _pendingCreatureMoves.ToArray();
            _pendingCreatureMoves.Clear();
            DispatchBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Messages = moves,
                Targets = ZoneBroadcastTarget.Sigils,
            });
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONELOADRESULTS))]
    private void ReceiveZoneLoadResults(ZONE_102_PROTOCOL.MSG_ZONELOADRESULTS message) {
        Logger.Debug("Zone {ZoneName} client data gathered.", Logger.Args(ZoneName));

        if (message.Error) {
            Logger.Error("Zone {ZoneName} could not load and was closed: {ErrorMessage}. Check that the game " +
                         "files in the resource cache are complete.", Logger.Args(ZoneName, message.ErrorMessage));

            CloseZone();

            return;
        }

        _zoneLoadTimer.Restart();
        ZoneData = message.ZoneData;
        PrepareAdjacentZonesDownload(message.TriggerData);

        // Inform each supervisor of the loaded zone data. They are expected to give a reply
        // to inform the zone that they have loaded their data.
        _supervisorLoadResults.Clear();
        foreach (var supervisor in _supervisors) {
            _supervisorLoadResults[supervisor] = false;
            supervisor.Tell(message);
        }
    }

    // The client refuses a transfer into a zone it has not downloaded ("that area is not quite ready for you"), so a
    // player coming in has it download the zones this one leads to: its triggers' and doors' teleports (SpiralDB's
    // ZoneTransfer data) and the teleports in the client's own triggers. A client that has them, or patches nothing,
    // does nothing.
    private void PrepareAdjacentZonesDownload(WizZoneTriggers clientTriggers) {
        // A teleport may name no zone (some client triggers' do not): it is skipped.
        var stored = WizardData.Collections.ZoneDataCollection.GetZoneData(ZonePath)?.Teleports?
            .Select(teleport => teleport?.Teleport?.m_destinationZone?.ToString()) ?? [];
        var own = clientTriggers?.m_triggers?
            .SelectMany(trigger => trigger?.m_results?.m_results?.OfType<ResTeleport>() ?? [])
            .Select(teleport => teleport.m_destinationZone?.ToString()) ?? [];
        var zones = stored.Concat(own)
            .Where(zone => !string.IsNullOrEmpty(zone) && !string.Equals(zone, ZonePath, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (zones.Count == 0 || !Results.Handlers.ResDownloadPackageHandler.TryBuildMessage(zones, out _adjacentZonesDownload)) {
            return;
        }

        Logger.Debug("Zone {ZoneName} has players download the {Count} zones it leads to: {Zones}.",
            Logger.Args(ZoneName, zones.Count, string.Join(", ", zones)));
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONESUPERVISORLOADRESULTS))]
    private void ReceiveSupervisorLoadComplete(ZONE_102_PROTOCOL.MSG_ZONESUPERVISORLOADRESULTS message) {
        _supervisorLoadResults[Sender] = true;

        Logger.Debug("Zone {ZoneName} supervisor {SupervisorName} loaded.", Logger.Args(ZoneName, message.SupervisorName));

        // If the supervisor load results are all true, then the zone is fully loaded.
        if (_supervisorLoadResults.All(x => x.Value)) {
            // Finally process any pending player events that couldn't occur because the zone was still loading.
            ProcessQueue();

            _zoneLoadTimer.Stop();
            Logger.Information("Zone {ZoneName} loaded in {Time}ms.", Logger.Args(ZoneName, _zoneLoadTimer.ElapsedMilliseconds));
            _isLoading = false;
            ScheduleIdleExpiryIfEmpty();

            var startMsg = new ZONE_102_PROTOCOL.MSG_ZONESTART();

            foreach (var supervisor in _supervisors) {
                supervisor.Tell(startMsg);
            }
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONELOADTIMER))]
    private void ReceiveZoneTimerEnd() {
        if (_isLoading) {
            Logger.Error("Zone {ZoneName} did not finish loading in time and was closed.", Logger.Args(ZoneName));
            CloseZone();
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_REGISTERCRITICALOBJECT))]
    private void ReceiverRegisterCriticalObject(ZONE_102_PROTOCOL.MSG_REGISTERCRITICALOBJECT message) 
        => _criticalObjectIds.Add(message.ObjectID);

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_GETRESERVEDMOBILEID))]
    private void ReceiveGetMobileId() {
        var rsp = new ZONE_102_PROTOCOL.MSG_GETRESERVEDMOBILEIDRSP {
            MobileID = GenerateReservedObjectIdentifier()
        };
        Sender.Tell(rsp);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_QUERYZONEDATA))]
    private void ReceiveQueryZoneData() {
        Sender.Tell(new ZONE_102_PROTOCOL.MSG_QUERYZONEDATARSP {
            ZoneData = ZoneData
        });
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_POSTEVENT))]
    private void ReceiveTriggerPost(ZONE_102_PROTOCOL.MSG_POSTEVENT message) {
        Logger.Verbose("Zone {ZoneName} received post event {EventName}.", Logger.Args(ZoneName, message.EventName));

        // A result list that waited can outlive its player; once the player has left, the event is the zone's own.
        if (message.PlayerActor is not null && !_players.Contains(message.PlayerActor)) {
            message = new ZONE_102_PROTOCOL.MSG_POSTEVENT {
                EventName = message.EventName,
                PlayerSpawned = message.PlayerSpawned,
                Adjectives = message.Adjectives,
            };
        }

        _triggerSupervisor.Tell(message);

        // Goals that list the event complete for every player in this zone instance.
        DispatchBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Messages = [new ZONE_102_PROTOCOL.MSG_ZONEEVENTFORQUESTS { EventName = message.EventName.ToString() }],
            Targets = ZoneBroadcastTarget.Players,
        });
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_MODIFYTRIGGEROBJECT))]
    private void ReceiveModifyTriggerObject(ZONE_102_PROTOCOL.MSG_MODIFYTRIGGEROBJECT message)
        => _triggerSupervisor.Forward(message);

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_REMOVETRIGGEROBJECT))]
    private void ReceiveRemoveTriggerObject(ZONE_102_PROTOCOL.MSG_REMOVETRIGGEROBJECT message) {
        _triggerSupervisor.Forward(message);
        _objectSupervisor.Forward(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ADDTRIGGEROBJECT))]
    private void ReceiveAddTriggerObject(ZONE_102_PROTOCOL.MSG_ADDTRIGGEROBJECT message)
        => _objectSupervisor.Forward(message);

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_QUERYINSTANCEQUESTS))]
    private void ReceiveQueryInstanceQuests(ZONE_102_PROTOCOL.MSG_QUERYINSTANCEQUESTS message)
        => Sender.Tell(IsInstance ? ScriptState.SnapshotQuestProgress() : new ZONE_102_PROTOCOL.MSG_QUERYINSTANCEQUESTSRSP());

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_CLAIMINSTANCEQUEST))]
    private void ReceiveClaimInstanceQuest(ZONE_102_PROTOCOL.MSG_CLAIMINSTANCEQUEST message) {
        if (!IsInstance) {
            Sender.Tell(new ZONE_102_PROTOCOL.MSG_CLAIMINSTANCEQUESTRSP { First = true });

            return;
        }

        var first = ScriptState.TryClaimQuestStep(message.Kind, message.QuestName, message.GoalName);
        Sender.Tell(new ZONE_102_PROTOCOL.MSG_CLAIMINSTANCEQUESTRSP { First = first });

        if (first && message.Kind == InstanceQuestClaimKind.GoalComplete) {
            DispatchBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Messages = [new ZONE_102_PROTOCOL.MSG_INSTANCEGOALCOMPLETED {
                    Origin = message.Origin,
                    QuestName = message.QuestName,
                    GoalName = message.GoalName,
                }],
                Targets = ZoneBroadcastTarget.Players,
            });
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONESCRIPTRESULT))]
    private void ReceiveZoneScriptResult(ZONE_102_PROTOCOL.MSG_ZONESCRIPTRESULT message)
        => ScriptState.Apply(message.Result, message.PlayerGameObject?.m_globalID.Full ?? 0);

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_STARTSTAGEDCINEMATIC))]
    private void ReceiveStartStagedCinematic(ZONE_102_PROTOCOL.MSG_STARTSTAGEDCINEMATIC message)
        => _triggerSupervisor.Forward(message);

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_QUERYZONEENTITY))]
    private void ReceiveQueryEntityObject(ZONE_102_PROTOCOL.MSG_QUERYZONEENTITY message) {
        foreach (var supervisor in _supervisors) {
            supervisor.Forward(message);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_QUERYNEARESTDUELTARGET))]
    private void ReceiveQueryNearestDuelTarget(ZONE_102_PROTOCOL.MSG_QUERYNEARESTDUELTARGET message) {
        foreach (var supervisor in _supervisors) {
            supervisor.Forward(message);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEBROADCAST))]
    private void ReceiveZoneBroadcast(ZONE_102_PROTOCOL.MSG_ZONEBROADCAST message) {
        DispatchBroadcast(message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_REQUESTCOMBATSIGIL))]
    private void ReceiveRequestCombatSigil(ZONE_102_PROTOCOL.MSG_REQUESTCOMBATSIGIL message)
        => _sigilSupervisor.Forward(message);

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_STARTPVPMATCH))]
    private void ReceiveStartPvPMatch(ZONE_102_PROTOCOL.MSG_STARTPVPMATCH message)
        => _supervisors.ForEach(supervisor => supervisor.Forward(message));

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_FORFEITPVPPARTICIPANT))]
    private void ReceiveForfeitPvPParticipant(ZONE_102_PROTOCOL.MSG_FORFEITPVPPARTICIPANT message)
        => _supervisors.ForEach(supervisor => supervisor.Forward(message));

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_SPAWNENTITY))]
    private void ReceiveSpawnEntity(ZONE_102_PROTOCOL.MSG_SPAWNENTITY message)
        => _objectSupervisor.Forward(message);

    #endregion

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_INSTANCEIDLEEXPIRE))]
    private void ReceiveInstanceIdleExpire(ZONE_102_PROTOCOL.MSG_INSTANCEIDLEEXPIRE message) {
        if (_players.Count > 0 || _isLoading) {
            // Let go with wizards inside (a sigil room that is no dungeon is let go as they enter it): it drops when
            // the last of them leaves, not after the idle minutes.
            if (message.Released && IsInstance) {
                _dropWhenEmpty = true;
            }

            return;
        }

        if (!IsInstance) {
            // A public zone only stops once its parent has stopped sending it transfers: see MSG_PUBLICZONESTOPCHECK.
            _activitySinceIdleRequest = false;
            Context.Parent.Tell(new ZONE_102_PROTOCOL.MSG_PUBLICZONEIDLE { ZoneName = ZonePath });

            return;
        }

        Logger.Information("Instance zone {ZoneName} idle with no players, dropping it.", Logger.Args(ZoneName));
        Context.Parent.Tell(new ZONE_102_PROTOCOL.MSG_DROPINSTANCEZONE { ZoneName = ZonePath, Idle = true });
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PUBLICZONESTOPCHECK))]
    private void ReceivePublicZoneStopCheck(ZONE_102_PROTOCOL.MSG_PUBLICZONESTOPCHECK message) {
        if (_players.Count > 0 || _isLoading || _activitySinceIdleRequest) {
            Context.Parent.Tell(new ZONE_102_PROTOCOL.MSG_PUBLICZONEKEEP { ZoneName = ZonePath });

            return;
        }

        Logger.Information("Public zone {ZoneName} idle with no players, stopping it.", Logger.Args(ZoneName));
        CloseZone();
    }

    internal ushort ReserveMobileId() => GenerateReservedObjectIdentifier();

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_RELEASEMOBILEID))]
    private void ReceiveReleaseMobileId(ZONE_102_PROTOCOL.MSG_RELEASEMOBILEID message) {
        lock (_mobileIdLock) {
            _mobileIdMap.Remove(message.MobileId);
        }
    }

    private void ReplyToRemovePlayer() {
        // A zone transfer asks and waits for the removal; a disconnecting session tells it with no sender.
        if (Sender.IsNobody()) {
            return;
        }

        Sender.Tell(new ZONE_102_PROTOCOL.MSG_REMOVEPLAYERRSP());
    }

    private void DispatchBroadcast(ZONE_102_PROTOCOL.MSG_ZONEBROADCAST message) {
        if ((message.Targets & ZoneBroadcastTarget.Players) != 0) {
            if (_players.Count > 0) _playerSupervisor.Forward(message);
        }
        if ((message.Targets & ZoneBroadcastTarget.Objects)  != 0) _objectSupervisor.Forward(message);
        if ((message.Targets & ZoneBroadcastTarget.Volumes)  != 0) _volumeSupervisor.Forward(message);
        if ((message.Targets & ZoneBroadcastTarget.Triggers) != 0) _triggerSupervisor.Forward(message);
        if ((message.Targets & ZoneBroadcastTarget.Paths)    != 0) _pathSupervisor.Forward(message);
        // A Monstrodome arena's echoes are creatures, reached as the creatures of a path are.
        if ((message.Targets & ZoneBroadcastTarget.Paths)    != 0) _monstrodomeSupervisor?.Forward(message);
        if ((message.Targets & ZoneBroadcastTarget.Sigils)   != 0) _sigilSupervisor.Forward(message);
        if ((message.Targets & ZoneBroadcastTarget.Statues)  != 0) _statueSupervisor.Forward(message);
    }

    private IActorRef CreateSupervisor<T>() where T : ActorBase {
        var props = Akka.Actor.Props.Create(() => (T) Activator.CreateInstance(typeof(T), this));
        
        return Context.ActorOf(props, typeof(T).Name);
    }

    private void RestoreRememberedSpawns(Wizard wizard) {
        foreach (var spawnId in RememberedSpawns.Get(wizard, ZonePath)) {
            DispatchBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Messages = [new ZONE_102_PROTOCOL.MSG_ZONEPATHSPAWN {
                    SpawnObjectID = (uint) spawnId,
                    OnlyIfAbsent = true,
                }],
                Targets = ZoneBroadcastTarget.Paths,
            });
        }

        // An instance the character kept may still hold a creature that a quest has since despawned from
        // another zone (an opponent who stays in its room until an NPC elsewhere is talked to). Shared zones
        // keep theirs: removing it there would take it from everyone.
        if (!IsInstance) {
            return;
        }

        foreach (var spawnId in RememberedSpawns.GetDespawned(wizard, ZonePath)) {
            DispatchBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Messages = [new ZONE_102_PROTOCOL.MSG_ZONEPATHDESPAWN { SpawnObjectID = (uint) spawnId }],
                Targets = ZoneBroadcastTarget.Paths,
            });
        }
    }

    private void InformZoneSupervisors(IActorRef player, IServerMessage message) {
        DispatchBroadcast(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Sender = player,
            Messages = [message],
            Targets = ZoneBroadcastTarget.All,
        });
    }

    private Vector4 GetLocationFromString(ByteString location) {
        var actualLocation = Vector4.Zero;

        var parsedLoc = Util.GetVectorFromCompactString(location);
        if (parsedLoc.X != 0 || parsedLoc.Y != 0 || parsedLoc.Z != 0) {
            actualLocation = parsedLoc;
        }
        else {
            var searchedLoc = ZoneData.m_locationList.FirstOrDefault(x => x.m_locName == location);
            if (searchedLoc is null) {
                var start = ZoneData.m_locationList.FirstOrDefault(x => x.m_locName == "Start");
                if (start is not null) {
                    actualLocation = (Vector4) start.m_location;
                    actualLocation.W = start.m_direction;

                    return actualLocation;
                }

                return s_locationFailedGiveaway;
            }

            actualLocation = (Vector4) searchedLoc.m_location;
            actualLocation.W = searchedLoc.m_direction;
        }

        return actualLocation;
    }

    private void ProcessZoneTransfer(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message, IActorRef sender) {
        var rsp = new ZONE_102_PROTOCOL.MSG_ZONETRANSFERRSP {
            ZoneActorRef = Self,
            DynamicZoneId = _dynamicZoneId,
            ErrorCode = 0,
            MobileId = GenerateObjectIdentifier(),
            ZoneDisplayName = ZoneName,
            CriticalObjects = [.. _criticalObjectIds]
        };

        var actualLocation = GetLocationFromString(message.DestinationLocation);

        rsp.Location = (Vector3) actualLocation;
        rsp.Orientation = actualLocation.W;
        sender.Tell(rsp);

        // The transferring player is not counted until they join, so the idle clock restarts here.
        _activitySinceIdleRequest = true;
        ScheduleIdleExpiryIfEmpty();
    }

    private void ProcessQueue() {
        foreach (var (playerActor, pendingEvent) in _pendingPlayerEvents) {
            if (pendingEvent is ZONE_102_PROTOCOL.MSG_ZONETRANSFER transfer) {
                ProcessZoneTransfer(transfer, playerActor);
            }
            else if (pendingEvent is ZONE_102_PROTOCOL.MSG_ADDPLAYER addPlayer) {
                _players.Add(playerActor);
                _activitySinceIdleRequest = true;
                Timers.Cancel(IDLE_EXPIRE_TIMER);
                InformZoneSupervisors(playerActor, addPlayer);
                RestoreRememberedSpawns(addPlayer.Wizard);
                
                // Send response to confirm player was added
                var response = new ZONE_102_PROTOCOL.MSG_ADDPLAYERRSP {
                    WizardGameObject = addPlayer.PlayerObject
                };
                playerActor.Tell(response);
            }
            else {
                InformZoneSupervisors(playerActor, pendingEvent);
            }
        }
        
        _pendingPlayerEvents.Clear();
    }

    private void ScheduleIdleExpiryIfEmpty() {
        if (_players.Count > 0 || _isLoading) {
            return;
        }

        // Instance.IdleMinutes of 0 or less disables the instance expiry; a join cancels the timer.
        var minutes = IsInstance
            ? ConfigurationManager.GetValue("Instance.IdleMinutes", DEFAULT_INSTANCE_IDLE_MINUTES)
            : PUBLIC_ZONE_IDLE_MINUTES;
        if (minutes <= 0) {
            return;
        }

        Timers.StartSingleTimer(IDLE_EXPIRE_TIMER, new ZONE_102_PROTOCOL.MSG_INSTANCEIDLEEXPIRE(),
            TimeSpan.FromMinutes(minutes));
    }

    private ushort GenerateObjectIdentifier() {
        lock (_mobileIdLock) {
            // Find first available ID.
            for (ushort i = RESERVED_MOBILE_ID_MAX + 1; i <= ushort.MaxValue; i++) {
                if (!_mobileIdMap.Contains(i)) {
                    _mobileIdMap.Add(i);
                    return i;
                }
            }

            throw new InvalidOperationException("Failed to generate a mobile ID.");
        }
    }

    private bool IsMobileIdInUse(ushort mobileId) {
        lock (_mobileIdLock) {
            return _mobileIdMap.Contains(mobileId);
        }
    }

    private ushort GenerateReservedObjectIdentifier() {
        lock (_mobileIdLock) {
            // Find first available ID in reserved range.
            for (ushort i = 1; i <= RESERVED_MOBILE_ID_MAX; i++) {
                if (!_mobileIdMap.Contains(i)) {
                    _mobileIdMap.Add(i);
                    return i;
                }
            }

            throw new InvalidOperationException("Failed to generate a reserved mobile ID - all IDs in use.");
        }
    }

    private void ReleaseObjectIdentifier(ushort mobileId) {
        // Derfer the actual release on a short cooldown. This is a direct fix
        // for https://github.com/Revive101/Imlight/issues/131, I think.
        // Without this, a rapid leave+join cycle can cause the new player's
        // MSG_NEWOBJECT to race ahead of the old player's MSG_REMOVEOBJECT.
        var key = $"release-mobile-{mobileId}";
        Timers.StartSingleTimer(key, new ZONE_102_PROTOCOL.MSG_RELEASEMOBILEID {
            MobileId = mobileId
        }, TimeSpan.FromSeconds(2));
    }

}