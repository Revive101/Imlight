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
 * ZONE MONSTRODOME SUPERVISOR
 * ========================================================================
 *
 * PURPOSE:
 * The echoes of a Monstrodome's arena: the owner's creatures stand at the arena's combat sigil, are fought together, and
 * stand there again a little after each fight, until they are removed from the Monstrodome.
 *
 * USAGE EXAMPLE:
 * Created by Zone for an arena zone (Monstrodome.IsArenaZone) loaded as a Monstrodome's instance: the instance owner is
 * the Monstrodome item (Monstrodome.ArenaInstance), so each placed one, two of a kind too, has its own echoes.
 *
 * NOTE:
 * - As on retail: all of them in one fight; gold only, no experience; they come back after a short delay, which
 *   gives the players time to step off the sigil. Visitors may fight them too.
 * - An echo is a creature of its template like any other; Monstrodome's registry marks it, so the duel draws in the
 *   arena's other echoes (CombatDuelComponent) and the win pays gold only (CombatService).
 * - The echoes come back together: one timer, started once the last of them has left (a duel deletes the survivors at its
 *   end too, so that is when the fight is over). The creatures are read again then.
 * - A player coming in finds the Monstrodome's creatures as they are now: echoes that no longer match are replaced at once,
 *   unless they are fighting.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Housing.Items;
using Imlight.CoreLib.Game.Sigils;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Zone.Supervisors;

internal sealed class ZoneMonstrodomeSupervisor(Core.Zone zone) : ZoneEntitySupervisor(zone) {

    private const string ECHO_TAG = "MonstrodomeEcho";
    private static readonly TimeSpan RESPAWN_DELAY = TimeSpan.FromSeconds(10);
    private const string RESPAWN_TIMER = "respawn-echoes";


    private readonly Dictionary<IActorRef, (uint TemplateId, int Place, ulong Gid)> _echoes = [];
    private readonly Dictionary<IActorRef, ZONE_102_PROTOCOL.MSG_ADDPLAYER> _players = [];
    // The sigil's monster circles, where the echoes stand, as the duel places its creatures.
    private readonly List<(Imcodec.Math.Vector3 Position, float Yaw)> _places = [];
    private bool _loaded;
    // The echoes standing were sent away to be replaced: the new ones stand as soon as the last has left.
    private bool _replacing;

    private sealed class RespawnEchoes {
        public static readonly RespawnEchoes Instance = new();
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONELOADRESULTS))]
    public override void ReceiveZoneLoadResults(ZONE_102_PROTOCOL.MSG_ZONELOADRESULTS message) {
        var sigil = message.ZoneData?.m_objectList?.OfType<CombatSigilObjectInfo>().FirstOrDefault();
        // The duel's sigil template comes from the sigil's type (CombatDuelComponent), not its object template.
        if (sigil is not null && SigilFactory.GetSigilTemplate(sigil.m_sigilType) is CombatSigilTemplate sigilTemplate) {
            FindMonsterCircles(sigil, sigilTemplate);
        }

        var creatures = SpawnAll();
        Logger.Information("The arena of Monstrodome {0} stands {1} echoes: {2}, at {3}.",
            Logger.Args(Zone.OwnerCharId, _echoes.Count, string.Join(", ", creatures), string.Join("; ", _places.Select(p => p.Position))));
        _loaded = true;
        ReportLoadedWhenEntitiesLoad();
    }

    // An override is dispatched only with the attribute of its own (as ZoneObjectSupervisor's load handler has it).
    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONEBROADCAST))]
    public override void ReceiveZoneBroadcast(ZONE_102_PROTOCOL.MSG_ZONEBROADCAST message) {
        // The players present, for an echo that stands again after they came in.
        var playerCame = false;
        foreach (var inner in (message.Messages ?? []).Cast<object>().Append(message.Message)) {
            if (inner is ZONE_102_PROTOCOL.MSG_ADDPLAYER addPlayer) {
                _players[addPlayer.PlayerActor] = addPlayer;
                playerCame = true;
            }
            else if (inner is ZONE_102_PROTOCOL.MSG_REMOVEPLAYER removePlayer) {
                _players.Remove(removePlayer.PlayerActor);
            }
        }

        if (playerCame) {
            ReplaceChangedEchoes();
        }

        base.ReceiveZoneBroadcast(message);
    }

    protected override void PostStop() {
        // The arena unloads with its echoes: they leave the registry with it (their Terminated never comes here).
        foreach (var echo in _echoes.Values) {
            Monstrodome.UnregisterEcho(echo.Gid);
        }

        Monstrodome.EndFight(ZoneRef);
        base.PostStop();
    }

    [MessageHandler(typeof(Terminated))]
    private void ReceiveEchoTerminated(Terminated message) {
        EntityActors.Remove(message.ActorRef);
        if (!_echoes.Remove(message.ActorRef, out var echo)) {
            return;
        }

        Monstrodome.UnregisterEcho(echo.Gid);
        if (_echoes.Count > 0) {
            return;
        }

        // The fight is over once the last echo has left: they all come back together, a little later.
        Monstrodome.EndFight(ZoneRef);
        if (_replacing) {
            _replacing = false;
            SpawnAll();

            return;
        }

        Timers.StartSingleTimer(RESPAWN_TIMER, RespawnEchoes.Instance, RESPAWN_DELAY);
    }

    // The Monstrodome changed since the echoes stood: they are replaced by its creatures now, unless they are fighting.
    private void ReplaceChangedEchoes() {
        if (!_loaded || _replacing || Monstrodome.IsFighting(ZoneRef)) {
            return;
        }

        var creatures = Monstrodome.CreaturesOf(Zone.OwnerCharId).Take(_places.Count);
        if (_echoes.Values.OrderBy(echo => echo.Place).Select(echo => echo.TemplateId).SequenceEqual(creatures)) {
            return;
        }

        Timers.Cancel(RESPAWN_TIMER);
        if (_echoes.Count == 0) {
            SpawnAll();

            return;
        }

        _replacing = true;
        foreach (var actor in _echoes.Keys) {
            actor.Tell(new ZONE_102_PROTOCOL.MSG_ENTITYDESPAWN());
        }
    }

    [MessageHandler(typeof(RespawnEchoes))]
    private void ReceiveRespawnEchoes(RespawnEchoes message) => SpawnAll();

    // The owner's creatures as their Monstrodome holds them now, one on each monster circle.
    private List<uint> SpawnAll() {
        var creatures = Monstrodome.CreaturesOf(Zone.OwnerCharId);
        for (var place = 0; place < Math.Min(creatures.Count, _places.Count); place++) {
            Spawn(creatures[place], place);
        }

        return creatures;
    }

    private void FindMonsterCircles(CombatSigilObjectInfo sigil, CombatSigilTemplate template) {
        // Placed as the duel places its creatures, so an echo stands where it will fight.
        foreach (var circle in template.m_subCircles.Where(circle => CombatDuelComponent.IsCreatureSide(circle.m_locationType.ToString()))) {
            _places.Add(CombatDuelComponent.SubCirclePlace(sigil.m_location, sigil.m_orientation.Z, circle.m_rotation, circle.m_radius));
        }
    }

    private void Spawn(uint templateId, int place) {
        if (CoreObjectFactory.GetCoreTemplate(templateId) is not GameObjectTemplate template) {
            Logger.Warning("Monstrodome creature {0} has no template, so its echo is not stood.", Logger.Args(templateId));

            return;
        }

        var (position, yaw) = _places[place];
        var info = new CoreObjectInfo {
            m_templateID = templateId,
            m_location = position,
            m_orientation = new Imcodec.Math.Vector3(0, 0, yaw),
            m_fScale = 1,
            m_zoneTag = ECHO_TAG,
        };
        var echo = CoreObjectFactory.FinalizeCoreObject(info, template);
        if (echo is null) {
            return;
        }

        echo = CoreObjectFactory.InitializeCoreObjectBehaviors(echo, template);
        echo.m_location = info.m_location;
        var actor = Context.ActorOf(Props.Create(() => new ZoneEntity(echo, template, info, ZoneRef, Zone)), CreateEntityActorName(echo));
        Context.Watch(actor);
        _echoes[actor] = (templateId, place, echo.m_globalID.Full);
        Monstrodome.RegisterEcho(ZoneRef, actor, echo);

        if (!_loaded) {
            BeginEntityLoad(actor, template.m_objectName);

            return;
        }

        // Stood again after the players came in: it is introduced to them once it has loaded (messages keep their order).
        EntityActors.Add(actor);
        actor.Tell(new ZONE_102_PROTOCOL.MSG_ZONEOBJECTLOADBEGIN { PlayersJoinAfterLoad = true });
        foreach (var player in _players.Values) {
            actor.Tell(player);
        }
    }

}
