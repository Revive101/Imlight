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
 * PATH AND SPAWN MANAGEMENT SYSTEM
 * ========================================================================
 * 
 * PURPOSE:
 * Manages entity spawn points and movement paths within a zone, handling
 * creature creation, path following, and respawn mechanics.
 * 
 * USAGE EXAMPLE:
 * // Created by the Zone system during zone loading
 * // PathObjectTemplate template = ...
 * // List<NodeObject> nodes = ...
 * // List<SpawnObject> creatures = ...
 * var pathActor = Context.ActorOf(Props.Create(() => 
 *     new ZonePath(template, nodes, creatures, zoneRef, zone)));
 * 
 * NOTE:
 * Handles timed creature spawning based on configuration in SpawnObjects.
 * Enforces spawn limits and ensures proper creature distribution.
 * Uses timer-based respawn intervals for continuous population management,
 * except in an instanced Zone, where a spawn point that has lost a creature
 * is never repopulated.
 *
 * TODO:
 *
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imlight.Common;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.MessageLayer.Generated;
using Imcodec.Types;

namespace Imlight.CoreLib.Game.Zone.Core;

/// <summary>
/// Manages a number of <see cref="ZoneEntity"/>s that exist in the game world following a path.
/// </summary>
/// <param name="template">The template of the path.</param>
/// <param name="nodes">The nodes of the path.</param>
/// <param name="creatures">The creatures that follow the path.</param>
/// <param name="zoneRef">The reference to the zone actor.</param>
/// <param name="zone">The zone that the path is in.</param>
public sealed class ZonePath : ZoneEntity {

    private const string CREATURE_SPAWN_INTERVAL_LOCK = "CREATURE_SPAWN_INTERVAL_LOCK";
    private const uint INITIAL_SPAWN_DELAY_IN_SECONDS = 5;
    private const uint MAX_SPAWNS_ALLOWED = 25;
    private const uint OBJECT_CREATION_TIMEOUT_IN_MS = 5000;
    // A creature that won its duel (the players fled or lost) comes back after this long, at full health.
    private static readonly TimeSpan SURVIVOR_RESPAWN_DELAY = TimeSpan.FromSeconds(5);

    private readonly PathObjectTemplate _template;
    private readonly List<NodeObject> _nodes;
    private readonly HashSet<int> _uniqueStartsUsed = [];
    private readonly List<SpawnObject> _creatures;
    // SpawnObject is a record with value equality and m_active changes at runtime, so these are keyed by reference.
    private readonly Dictionary<SpawnObject, byte> _creatureCount = new(ReferenceEqualityComparer.Instance);
    private readonly List<IActorRef> _creatureActors = [];
    // Which spawner put each creature out, so a ResDespawn of the spawner can remove them.
    private readonly Dictionary<IActorRef, SpawnObject> _creatureSpawners = [];
    private readonly Dictionary<ulong, SpawnObject> _spawnObjectInfo = [];
    private readonly Dictionary<IActorRef, (SpawnObject Spawner, GID ObjectId, string Name)> _loadingCreatures = [];
    private readonly HashSet<SpawnObject> _defeatedInInstance = new(ReferenceEqualityComparer.Instance);
    // Creatures leaving a duel alive (MSG_CREATURESURVIVED): their removal is not a defeat.
    private readonly HashSet<ulong> _survivors = [];
    // Spawners a ResSpawn switched off (m_activate false).
    private readonly HashSet<SpawnObject> _deactivated = new(ReferenceEqualityComparer.Instance);
    // Players that caused a spawn (quest or trigger result); the creature checks aggro against them once loaded.
    private readonly Dictionary<IActorRef, ZONE_102_PROTOCOL.MSG_PLAYERMOVE> _aggroOnLoad = [];
    // Players in the zone, so a creature spawned after they joined is told about them like one that was there.
    private readonly Dictionary<IActorRef, ZONE_102_PROTOCOL.MSG_ADDPLAYER> _players = [];
    private readonly bool _randomizeCreatures
        = ConfigurationManager.Settings["April Fools.RandomizeCreatures"].AsBool();

    // ctor
    public ZonePath(PathObjectTemplate template, List<NodeObject> nodes, List<SpawnObject> creatures, IActorRef zoneRef, Zone zone)
        : base(null, null, null, zoneRef, zone) {
        this._template = template;
        this._nodes = nodes;
        this._creatures = creatures;
        base.ZoneRef = zoneRef;
        base.Zone = zone;

        // Begin the creature spawn interval.
        for (var i = 0; i < creatures.Count; i++) {
            var spawnObject = creatures[i];
            _creatureCount.Add(spawnObject, 0);

            if (!spawnObject.m_active) {
                continue;
            }

            StartSpawnTimer(spawnObject, i);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEOBJECTLOADBEGIN))]
    protected override void ReceiveObjectLoadBegin(ZONE_102_PROTOCOL.MSG_ZONEOBJECTLOADBEGIN message)
        => Sender.Tell(new ZONE_102_PROTOCOL.MSG_ZONEOBJECTLOADRESULTS());

    [MessageHandler(typeof(IServerMessage))]
    protected override void ReceiveElse(IServerMessage message) {
        // Every handler a message matches runs, this one too: a fight's named creatures are reached only by their
        // own handlers, so not every creature on the path answers or joins.
        if (message is ZONE_102_PROTOCOL.MSG_ZONEOBJECTLOADRESULTS or ZONE_102_PROTOCOL.MSG_ENTITYLOADTIMEOUT
                    or ZONE_102_PROTOCOL.MSG_QUERYTAGGEDDUELTARGET or ZONE_102_PROTOCOL.MSG_PULLTAGGEDINTODUEL) {
            return;
        }

        if (message is ZONE_102_PROTOCOL.MSG_ADDPLAYER addPlayer) {
            _players[addPlayer.PlayerActor] = addPlayer;
        }
        else if (message is ZONE_102_PROTOCOL.MSG_REMOVEPLAYER removePlayer) {
            _players.Remove(removePlayer.PlayerActor);
        }

        // ZonePath does not have any components. Instead, it manages the creatures that follow the path.
        // Dispatch the message to all of the creatures that follow the path.
        var isPlayerMessage = message is ZONE_102_PROTOCOL.MSG_ADDPLAYER or ZONE_102_PROTOCOL.MSG_REMOVEPLAYER
                                      or ZONE_102_PROTOCOL.MSG_PLAYERMOVE;
        foreach (var actor in _creatureActors) {
            // A creature still loading gets the players from _players once it has loaded; a join sent now too would
            // be processed twice, and a move ahead of that join would reach a creature that does not know the player.
            if (isPlayerMessage && _loadingCreatures.ContainsKey(actor)) {
                continue;
            }

            actor.Forward(message);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PULLTAGGEDINTODUEL))]
    private void ReceivePullTaggedIntoDuel(ZONE_102_PROTOCOL.MSG_PULLTAGGEDINTODUEL message) {
        foreach (var actor in CreaturesTagged(message.MonsterTags.Contains)) {
            actor.Forward(message);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_QUERYTAGGEDDUELTARGET))]
    private void ReceiveQueryTaggedDuelTarget(ZONE_102_PROTOCOL.MSG_QUERYTAGGEDDUELTARGET message) {
        // Forwarded, so the creature answers whoever asked.
        foreach (var actor in CreaturesTagged(tag => string.Equals(tag, message.MonsterTag, StringComparison.OrdinalIgnoreCase))) {
            actor.Forward(message);
        }
    }

    /// <summary>
    /// The loaded creatures whose spawner's zone tag a fight names: a creature has no tag of its own.
    /// </summary>
    private IEnumerable<IActorRef> CreaturesTagged(Func<string, bool> named)
        => _creatureSpawners
            .Where(x => !_loadingCreatures.ContainsKey(x.Key)
                     && x.Value.m_spawnList?.Any(item => item?.m_objectInfo?.m_zoneTag is { } tag && named(tag.ToString())) == true)
            .Select(x => x.Key)
            .ToList();

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEOBJECTLOADRESULTS))]
    private void ReceiveCreatureLoaded() {
        if (_loadingCreatures.Remove(Sender)) {
            Timers.Cancel(Sender);

            // The creature spawned after the players joined, so it never saw their join.
            foreach (var player in _players.Values) {
                Sender.Tell(player);
            }
        }

        if (_aggroOnLoad.Remove(Sender, out var playerMove)) {
            // Same check a player step would run: a monster whose aggro radius covers the player starts combat.
            Sender.Tell(playerMove);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ENTITYLOADTIMEOUT))]
    private void ReceiveCreatureLoadTimeout(ZONE_102_PROTOCOL.MSG_ENTITYLOADTIMEOUT message) {
        if (!_loadingCreatures.Remove(message.Entity, out var creature)) {
            return;
        }

        Logger.Error("Failed to create entity actor for {Kind} {Name} (no load reply within {Timeout} ms).",
            Logger.Args(nameof(CoreTemplate), creature.Name, OBJECT_CREATION_TIMEOUT_IN_MS));

        _creatureActors.Remove(message.Entity);
        _creatureSpawners.Remove(message.Entity);
        _aggroOnLoad.Remove(message.Entity);
        _spawnObjectInfo.Remove(creature.ObjectId);
        SetCreatureCount(creature.Spawner, CreatureCount(creature.Spawner) - 1);
        Context.Stop(message.Entity);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_DELETEOBJECT))]
    private void ReceiveZoneBroadcast(GAME_5_PROTOCOL.MSG_DELETEOBJECT message) {
        if (_spawnObjectInfo.TryGetValue(message.GameObjectID, out var spawnObject)) {
            var count = CreatureCount(spawnObject);
            SetCreatureCount(spawnObject, count - 1);

            if (_survivors.Remove((ulong) message.GameObjectID)) {
                // The players fled or lost: the spawn point puts the creature out again shortly.
                Timers.StartSingleTimer($"survivor-respawn-{(ulong) message.GameObjectID}",
                    new ZONE_102_PROTOCOL.MSG_PATHSPAWNINTERVAL { SpawnObject = spawnObject },
                    SURVIVOR_RESPAWN_DELAY);
            }
            // Live does not respawn a defeated mob inside an instance: once a spawn point has lost a
            // creature here, CanSpawn refuses it for the rest of this instance's lifetime.
            else if (Zone.IsInstance) {
                _defeatedInInstance.Add(spawnObject);
            }

            _spawnObjectInfo.Remove(message.GameObjectID);
            _creatureActors.RemoveAll(x => x == Sender);
            _creatureSpawners.Remove(Sender);
            if (_loadingCreatures.Remove(Sender)) {
                Timers.Cancel(Sender);
            }
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_CREATURESURVIVED))]
    private void ReceiveCreatureSurvived(ZONE_102_PROTOCOL.MSG_CREATURESURVIVED message) {
        if (_spawnObjectInfo.ContainsKey(message.GameObjectID)) {
            _survivors.Add((ulong) message.GameObjectID);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PATHSPAWNINTERVAL))]
    private void ReceiveCreatureSpawnInterval(ZONE_102_PROTOCOL.MSG_PATHSPAWNINTERVAL message) 
        => HandleCreatureSpawn(message.SpawnObject, null);

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEPATHSPAWN))]
    private void ReceiveCreatureSpawn(ZONE_102_PROTOCOL.MSG_ZONEPATHSPAWN message) {
        var index = _creatures.FindIndex(x => x.m_id == message.SpawnObjectID);
        if (index < 0) {
            return;
        }

        var spawnObject = _creatures[index];
        if (message.OnlyIfAbsent && CreatureCount(spawnObject) > 0) {
            return;
        }

        if (!message.Activate) {
            // ResSpawn with m_activate false switches the spawner off: stop its timer, spawn nothing more.
            _deactivated.Add(spawnObject);
            spawnObject.m_active = false;
            Timers.Cancel(SpawnTimerKey(spawnObject, index));

            return;
        }

        // Switching a spawner on starts its cycle if it was not running, then spawns now.
        var wasRunning = spawnObject.m_active;
        _deactivated.Remove(spawnObject);
        spawnObject.m_active = true;
        if (!wasRunning && spawnObject.m_spawnTime > 0) {
            StartSpawnTimer(spawnObject, index);
        }

        HandleCreatureSpawn(spawnObject, message);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEPATHDESPAWN))]
    private void ReceiveCreatureDespawn(ZONE_102_PROTOCOL.MSG_ZONEPATHDESPAWN message) {
        var index = _creatures.FindIndex(x => x.m_id == message.SpawnObjectID);
        if (index < 0) {
            return;
        }

        // Switch the spawner off, as ResSpawn with m_activate false does, then remove what it put out.
        // Each creature's delete comes back through MSG_DELETEOBJECT, which gives its slot back.
        var spawnObject = _creatures[index];
        _deactivated.Add(spawnObject);
        spawnObject.m_active = false;
        Timers.Cancel(SpawnTimerKey(spawnObject, index));

        var removed = 0;
        foreach (var (actor, spawner) in _creatureSpawners.ToArray()) {
            if (ReferenceEquals(spawner, spawnObject)) {
                actor.Tell(new ZONE_102_PROTOCOL.MSG_ENTITYDESPAWN());
                removed++;
            }
        }

        Logger.Debug("Spawner {Spawner} ({Name}) in {Zone} despawned; removing {Count} creature(s).",
            Logger.Args(message.SpawnObjectID, spawnObject.m_name, Zone.ZonePath, removed));
    }

    private void StartSpawnTimer(SpawnObject spawnObject, int index) {
        var timerKey = SpawnTimerKey(spawnObject, index);
        var msg = new ZONE_102_PROTOCOL.MSG_PATHSPAWNINTERVAL { SpawnObject = spawnObject };
        var interval = TimeSpan.FromSeconds(spawnObject.m_spawnTime);

        // Without an interval the spawn point fills up to its maximum at once and never refills.
        if (interval <= TimeSpan.Zero) {
            for (var i = 0; i < Math.Max(1, (int) spawnObject.m_maxNumberOfSpawns); i++) {
                Timers.StartSingleTimer($"{timerKey}_{i}", msg, TimeSpan.Zero);
            }

            return;
        }

        // Otherwise, start the interval. This still ticks in an instanced zone so a multi-creature
        // spawn point can populate up to its max on load; CanSpawn is what stops a defeated spawn
        // point from ever refilling there (see _defeatedInInstance).
        var delay = TimeSpan.FromSeconds(INITIAL_SPAWN_DELAY_IN_SECONDS);
        Timers.StartPeriodicTimer(timerKey, msg, delay, interval);
    }

    private static string SpawnTimerKey(SpawnObject spawnObject, int index) {
        // Spawners with a zone level range are alternatives (one boss per level band) and share one timer, so
        // the last of them runs. todo: pick the band from the zone's level once zones carry one.
        var isLevelVariant = spawnObject.m_zoneLevelMin != 0 || spawnObject.m_zoneLevelMax != 0;

        return isLevelVariant ? CREATURE_SPAWN_INTERVAL_LOCK : $"{CREATURE_SPAWN_INTERVAL_LOCK}_{index}";
    }

    private void HandleCreatureSpawn(SpawnObject spawnObject, ZONE_102_PROTOCOL.MSG_ZONEPATHSPAWN cause) {
        // Determine if the conditions match to spawn the objects.
        if (!CanSpawn(spawnObject)) {
            return;
        }

        // We meet the conditions to spawn whatever is within this spawn object.
        // The name is confusing, but a SpawnObject may contain different creatures to spawn.
        // Choose a random creature to spawn from the SpawnObject.
        var spawnItemInfo = PickRandomSpawnObject(spawnObject.m_spawnList).m_objectInfo;

        // Get the node to spawn the creature at.
        var spawnNode = GetRelevantNode(spawnItemInfo);

        // If creatures are randomized, pick a random template ID.
        if (_randomizeCreatures) {
            spawnItemInfo.m_templateID = AprilFools.CreatureList.GetRandomCreatureTemplateID();
        }

        // Create the creature using the data we have.
        var template = CoreObjectFactory.GetCoreTemplate(spawnItemInfo.m_templateID);
        if (template is null) {
            Logger.Warning("Creature template {TemplateId} is not in the game files, so it is not spawned.",
                Logger.Args((ulong) spawnItemInfo.m_templateID));

            return;
        }

        var creatureObj = CoreObjectFactory.FinalizeCoreObject(spawnItemInfo, template);
        creatureObj = CoreObjectFactory.InitializeCoreObjectBehaviors(creatureObj, template);
        creatureObj.m_location = spawnNode.m_location;
        var Z = (float) (spawnNode.m_direction * (Math.PI / 180));
        creatureObj.m_orientation = new Imcodec.Math.Vector3(
            creatureObj.m_orientation.X,
            creatureObj.m_orientation.Y,
            Z
        );

        // Create the creature actor. It counts toward the spawner's limit while it loads; a load that never
        // answers gives the slot back.
        var actorName = CreateEntityActorName(creatureObj);
        var creatureActor = Context.ActorOf(Props.Create(() => new ZoneEntity(creatureObj, template, null, ZoneRef, Zone)), actorName);
        // ReceiveCreatureLoaded sends the creature every player's join, which is what introduces it to them.
        creatureActor.Tell(new ZONE_102_PROTOCOL.MSG_ZONEOBJECTLOADBEGIN { PlayersJoinAfterLoad = true });
        _loadingCreatures[creatureActor] = (spawnObject, creatureObj.m_globalID, (template as GameObjectTemplate)?.m_objectName);
        Timers.StartSingleTimer(creatureActor, new ZONE_102_PROTOCOL.MSG_ENTITYLOADTIMEOUT { Entity = creatureActor },
            TimeSpan.FromMilliseconds(OBJECT_CREATION_TIMEOUT_IN_MS));

        _creatureActors.Add(creatureActor);
        _creatureSpawners[creatureActor] = spawnObject;
        _spawnObjectInfo.Add(creatureObj.m_globalID, spawnObject);
        if (cause?.PlayerObject is not null && cause.PlayerActor is not null) {
            _aggroOnLoad[creatureActor] = new ZONE_102_PROTOCOL.MSG_PLAYERMOVE {
                PlayerObject = cause.PlayerObject,
                PlayerActor = cause.PlayerActor,
                PlayerWizard = cause.PlayerWizard,
            };
        }

        // Inform the newly created creature actor about the nodes they must walk through,
        // if relevant.
        var msg = new ZONE_102_PROTOCOL.MSG_PATHDETAILS { NodeObjects = _nodes };
        creatureActor.Tell(msg);

        // Increment the creature count.
        SetCreatureCount(spawnObject, CreatureCount(spawnObject) + 1);
    }

    private bool CanSpawn(SpawnObject spawnObject) {
        if (!_creatureCount.TryGetValue(spawnObject, out var count)) {
            throw new Exception("Somehow, this SpawnObject was not found in the creature count dictionary?");
        }

        // Instanced zones never repopulate a spawn point once something from it has died, even the
        // "at least one" guarantee below.
        if (Zone.IsInstance && _defeatedInInstance.Contains(spawnObject)) {
            return false;
        }

        if (_deactivated.Contains(spawnObject) || count >= MAX_SPAWNS_ALLOWED) {
            return false;
        }

        if (count <= 0 && spawnObject.m_atLeastOneSpawn) {
            return true;
        }

        if (count >= spawnObject.m_maxNumberOfSpawns) {
            return false;
        }

        var currentCount = CreatureCount(spawnObject);
        var spawnsAvailable = spawnObject.m_maxNumberOfSpawns - currentCount;
        if (spawnsAvailable <= 0) {
            return false;
        }

        return true;
    }

    private static SpawnItem PickRandomSpawnObject(List<SpawnItem> spawnItems) {
        var rng = new Random();
        var rngNum = rng.Next(0, 100);

        var cumulativePercentage = 0;
        foreach (var t in spawnItems) {
            cumulativePercentage += t.m_percentChance;
            if (rngNum < cumulativePercentage) {
                return t;
            }
        }

        return spawnItems[^1];
    }

    private int CreatureCount(SpawnObject spawnObject) {
        var count = _creatureCount[spawnObject];

        if (count >= MAX_SPAWNS_ALLOWED) {
            Logger.Debug("Creature {Creature} has reached the maximum number of spawns allowed ({MaxSpawns}).",
                Logger.Args(spawnObject.m_name, MAX_SPAWNS_ALLOWED));
        }

        return _creatureCount[spawnObject];
    }

    private void SetCreatureCount(SpawnObject spawnObject, int count)
        => _creatureCount[spawnObject] = (byte) count;

    private NodeObject GetRelevantNode(SpawnObjectInfo spawnInfo) {
        switch (spawnInfo.m_kStartNodeType) {
            case StartNodeType.SNT_RANDOM:
                return _nodes[Random.Shared.Next(_nodes.Count)];
            case StartNodeType.SNT_RANDOM_UNIQUE:
                // A node no creature of this path started at yet, until every node has had one.
                if (_uniqueStartsUsed.Count >= _nodes.Count) {
                    _uniqueStartsUsed.Clear();
                }

                var free = Enumerable.Range(0, _nodes.Count).Where(i => !_uniqueStartsUsed.Contains(i)).ToList();
                var pick = free[Random.Shared.Next(free.Count)];
                _uniqueStartsUsed.Add(pick);

                return _nodes[pick];
            case StartNodeType.SNT_FIRST:
                return _nodes.First();
            case StartNodeType.SNT_LAST:
                return _nodes.Last();
            case StartNodeType.SNT_SPECIFIC:
                // The spawner names its own start node (creatures that share one path can each start at another
                // node): by the node's ID, else by its place in the path's list.
                var startNode = spawnInfo.m_startNode;
                return _nodes.FirstOrDefault(n => (uint) n.m_id.Full == startNode)
                    ?? (startNode < _nodes.Count ? _nodes[(int) startNode] : _nodes.FirstOrDefault());
            default:
                throw new ArgumentOutOfRangeException(nameof(spawnInfo.m_kStartNodeType),
                    spawnInfo.m_kStartNodeType,
                    "Invalid StartNodeType value");
        }
    }

    private static string CreateEntityActorName(CoreObject coreObject) {
        var actorName = $"{coreObject.m_debugName}_{coreObject.m_globalID.Full}";

        // Only alphanumeric characters and underscores are allowed in actor names.
        actorName = new string([.. actorName.Where(c => char.IsLetterOrDigit(c) || c == '_')]);

        return actorName;
    }

}