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
 * RENDER COMPONENT
 * ========================================================================
 * 
 * PURPOSE:
 * Manages object rendering and visibility mechanics for game entities, 
 * handling player-specific object creation, spawning, and despawning.
 * 
 * USAGE EXAMPLE:
 * 
 * NOTE:
 * Supports dynamic object rendering based on player proximity.
 * MSG_NEWOBJECT creates an object in the client's world and MSG_REMOVEOBJECT removes it. An object that
 * comes back into range is sent again with MSG_NEWOBJECT, as live servers do: this client ignores
 * MSG_ADDOBJECT. Objects a player can interact with are sent even when they draw nothing of their own.
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 12/01/2026
 */

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.CoreObject;
using Imcodec.Cryptography;
using Imcodec.IO;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Requirements;
using Imlight.CoreLib.Game.Requirements.Contexts;
using Imlight.CoreLib.Game.States;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

internal sealed class RenderComponent(ZoneEntity entity) : ZoneEntityComponent(entity), IComponentFactory {

    private const string SPAWN_STATE_NAME = "On";
    private const string DESPAWN_STATE_NAME = "Off";

    private readonly CoreObjectSerializer _serializer = new(
        versionable: false,
        behaviors: SerializerFlags.None
    );
    private readonly PropertyFlags _propertyFlags = PropertyFlags.Prop_Public
                                                  | PropertyFlags.Prop_Transmit
                                                  | PropertyFlags.Prop_AuthorityTransmit;
    // Keyed by the player's actor: CoreObject is a record, so its hash follows its location and a move replaces it.
    private readonly HashSet<IActorRef> _playersInRange = [];
    private readonly Dictionary<Wizard, IActorRef> _playersWithRequirementsMet = [];
    private static HashSet<string> s_objectsShownByQuests;

    private readonly Dictionary<IActorRef, Wizard> _playerIgnoreBecauseDynamod = [];
    // A state only one player sees the object in (a dynamod's "Idle_Open"): the object is rebuilt in it for them.
    private readonly Dictionary<IActorRef, string> _playerStates = [];
    // A state another component keeps for a player (a sigil's glow), sent after the object each time it is built.
    private readonly Dictionary<IActorRef, string> _playerFollowStates = [];
    private float _renderDistance;
    private bool _doesDistanceCheck = false;

    public static bool ShouldAttachToEntity(CoreTemplate template)
        => template is GameObjectTemplate gameObjectTemplate
        && (gameObjectTemplate.m_behaviors.Any(x => x is RenderBehaviorTemplate) || IsUnrenderedInteractable(gameObjectTemplate))
        || template is CombatSigilTemplate; // bug fix: combat sigil templtaes don't have any behaviors

    // An object a player interacts with but that draws nothing of its own (a fountain's state object, standing on the
    // fountain the zone draws) is still sent: the client offers no interaction with an object it does not hold. House
    // doors, the housing return and pet game rooms are sent by their own components.
    private static bool IsUnrenderedInteractable(GameObjectTemplate template)
        => template.m_behaviors.Any(x => x is InteractableBehaviorTemplate)
        && !template.m_behaviors.Any(x => x is TeleportProximityBehaviorTemplate or PetGameBehaviorTemplate)
        && !HousingReturnComponent.ShouldAttachToEntity(template);

    private RitualObjectComponent _ritual;
    private QuestGateDoorComponent _gateDoor;

    public override void OnStart() {
        // The entity's components are attached by now; these two are asked about on every player's join.
        _ritual = Entity.GetComponentOfType<RitualObjectComponent>();
        _gateDoor = Entity.GetComponentOfType<QuestGateDoorComponent>();

        // A combat minion never distance-culls; it lives only for the duel. A summoned pet
        // follows its owner, so the spawn location it would be culled by goes stale.
        _doesDistanceCheck = !Entity.IsCombatOnlyMinion
            && Entity.ActiveGameObject is not WizClientPet
            && Entity.Template.m_behaviors
                .OfType<AnimationBehaviorTemplate>()
                .Any(anim => anim.m_bFadesIn || anim.m_bFadesOut);

        _renderDistance = Entity.Zone.ZoneData.m_farClip;

        // Trigger requirements on an object's state ("Snake obelisk is Idle_On") start from the state it is placed in.
        Entity.Zone.ScriptState.SeedObjectDefault(Entity.Info?.m_zoneTag, Entity.Info?.m_startState);

        // A path creature hears each player's join right after loading and sends itself to them there;
        // broadcasting it here as well gives every client the object twice.
        if (Entity.PlayersJoinAfterLoad) {
            return;
        }

        CreateObjectForAllPlayers();
    }

    public override void OnEnabled() {
        CreateObjectForAllPlayers();

        // Everyone tracked as able to see the object was just sent it, so the next move can cull or restore them.
        foreach (var player in _playersWithRequirementsMet.Values) {
            if (!_playerIgnoreBecauseDynamod.ContainsKey(player)) {
                _playersInRange.Add(player);
            }
        }
    }

    public override void OnDisabled() {
        // Broadcast the removal of the object to all players.
        PlayerBroadcast(new GAME_5_PROTOCOL.MSG_REMOVEOBJECT {
            GameObjectID = Entity.ActiveGameObject.m_globalID
        });

        // Nobody has the object any more. The requirements record stays so a re-enable can send it again.
        _playersInRange.Clear();
    }

    public override void OnPlayerJoin(CoreObject player, IActorRef suspect, Wizard wizard) {
        // Check to see if dynamods would enable/disable this object.
        // We don't need to check for spawns, only despawns.
        var relevantDynaMods = wizard?.DynamodSet?.Dynamods?
            .Where(d => d.ClientTag.Equals(Entity.Info?.m_zoneTag, System.StringComparison.OrdinalIgnoreCase))
            .Where(d => string.IsNullOrEmpty(d.ZoneName) 
                     || d.ZoneName.Equals(Entity.Zone.ZoneData.m_zoneName, System.StringComparison.OrdinalIgnoreCase))
            .ToList() ?? [];
        string persistedState = null;
        foreach (var mod in relevantDynaMods) {
            // If the player has a dynamod that disables this object, do not spawn it for them.
            if (IsDespawnState(mod.ModState)) {
                _playerIgnoreBecauseDynamod[suspect] = wizard;

                return;
            }

            if (!mod.ModState.Equals(SPAWN_STATE_NAME, System.StringComparison.OrdinalIgnoreCase)) {
                persistedState = mod.ModState;
            }
        }

        if (IsHiddenUntilQuestShowsIt(relevantDynaMods)) {
            _playerIgnoreBecauseDynamod[suspect] = wizard;

            return;
        }

        // A single-use ritual object the player has used is never sent to them.
        if (wizard is not null && _ritual?.IsGoneFor(wizard) == true) {
            _playerIgnoreBecauseDynamod[suspect] = wizard;

            return;
        }

        // Determine if this player meets the requirements to see the object.
        var requirementsMet = true;
        if (Entity.Info is not null && Entity.Info.m_spawnRequirements is not null) {
            var requirements = Entity.Info.m_spawnRequirements;
            requirementsMet = RequirementDispatcher.EvaluateRequirements(
                requirements,
                new ZoneRequirementContext(requirements, suspect, null, wizard, Entity.ZoneRef)
            );
        }

        if (requirementsMet) {
            _playersWithRequirementsMet[wizard] = suspect;

            // Always send MSG_NEWOBJECT so the client registers this object,
            // even if the player is outside the render distance. Without this,
            // the client will ignore subsequent MSG_ADDOBJECT messages.
            // See: "You cannot send MSG_ADDOBJECT in regards to an object if
            // the client has not been told about it with MSG_NEWOBJECT."
            // A quest gate door (an arena door) is built already open for a player its quest lets through.
            var gateDoor = _gateDoor;
            // A dynamod state such as "Idle_Open" is built in the same way: sent as a change after the object,
            // it could arrive before the zone's own state and the client would animate back to that one.
            if (persistedState is not null) {
                _playerStates[suspect] = persistedState;
            }

            var initialState = gateDoor?.ArrivesOpenFor(player, suspect, wizard) == true ? QuestGateDoorComponent.OPEN_STATE : persistedState;
            CreateObjectForPlayer(suspect, initialState);

            if (persistedState is not null && initialState != persistedState) {
                Entity.ChangeStateExclusiveSender(persistedState, suspect);
            }

            // Always add the player to the in-range list so the next
            // OnPlayerMove tick can correctly evaluate distance and send
            // MSG_REMOVEOBJECT if the player is outside the render radius.
            // The client needs the ~250ms gap between MSG_NEWOBJECT and
            // any MSG_REMOVEOBJECT to register the object properly.
            _playersInRange.Add(suspect);

            return;
        }

        // If the player doesn't meet spawn requirements, nothing to do.
        if (!_doesDistanceCheck) {
            return;
        }

        if (!IsInRadius(player, _renderDistance)) {
            DespawnObjectForPlayer(suspect);
        }
        else {
            _playersInRange.Add(suspect);
        }
    }

    public override void OnPlayerLeave(IActorRef suspect, ulong id) {
        var wizard = _playersWithRequirementsMet.FirstOrDefault(x => x.Value == suspect).Key;
        if (wizard != null) {
            _playersWithRequirementsMet.Remove(wizard);
        }

        // Remove the player from the list of players in range.
        _playersInRange.Remove(suspect);
        _playerStates.Remove(suspect);
        _playerFollowStates.Remove(suspect);

        if (_playerIgnoreBecauseDynamod.Remove(suspect)) {
            return;
        }

        DespawnObjectForPlayer(suspect);
    }

    public override void OnPlayerMove(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (!_doesDistanceCheck) {
            return;
        }

        // If this player is ignoring the object due to a dynamod, do nothing.
        if (_playerIgnoreBecauseDynamod.ContainsKey(playerActor)) {
            return;
        }

        // Check if the player is now in range of the object.
        if (IsInRadius(playerObj, _renderDistance) && !_playersInRange.Contains(playerActor)) {
            // Respawn the object if the player is in range and we've determined they meet the requirements.
            if (playerWizard is not null && _playersWithRequirementsMet.ContainsKey(playerWizard)) {
                CreateObjectForPlayer(playerActor, _playerStates.GetValueOrDefault(playerActor));
            }

            _playersInRange.Add(playerActor);
        }
        else if (!IsInRadius(playerObj, _renderDistance) && _playersInRange.Contains(playerActor)) {
            // If the player is out of range, despawn the object for them.
            DespawnObjectForPlayer(playerActor);
            _playersInRange.Remove(playerActor);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ENTERSTATE))]
    public void ReceiveEnterState(ZONE_102_PROTOCOL.MSG_ENTERSTATE msg) {
        var isDespawn = IsDespawnState(msg.StateName);
        var isSpawn = string.Equals(msg.StateName, SPAWN_STATE_NAME, System.StringComparison.OrdinalIgnoreCase);

        // If the tag matches, spawn or despawn the object for the sender.
        var zoneTag = msg.ObjectName;
        if (Entity.Info is not null && string.Equals(Entity.Info.m_zoneTag, zoneTag, System.StringComparison.OrdinalIgnoreCase)) {
            // A state for the whole zone (a trigger result) reaches every player, not just one.
            if (!msg.ExclusiveToSender && msg.Sender is null) {
                Entity.ChangeState(msg.StateName);

                return;
            }

            var player = msg.Sender;
            if (player is null) {
                return;
            }

            // Any other state names an object state such as "IdleOpen". Only the client can act
            // on it, and it never affects whether the object is spawned.
            if (!isDespawn && !isSpawn) {
                _playerStates[player] = msg.StateName;
                Entity.ChangeStateExclusiveSender(msg.StateName, player);

                return;
            }

            if (isDespawn) {
                var wizard = _playersWithRequirementsMet.FirstOrDefault(x => x.Value == player).Key;
                DespawnObjectForPlayer(player);
                _playerIgnoreBecauseDynamod[player] = wizard;
            }
            else if (isSpawn) {
                // Respawn the object for the sender. This must also work for
                // players who joined while a dynamod hid the object: they
                // never received MSG_NEWOBJECT and are not in
                // _playersWithRequirementsMet, only in the ignore list.
                // A player who already holds the object (an "On" mod re-applied on entering the zone) must
                // not be sent it again: the client rejects a second MSG_NEWOBJECT for an id it has.
                if (HoldsObject(player)) {
                    return;
                }

                var wizard = _playersWithRequirementsMet.FirstOrDefault(x => x.Value == player).Key;
                if (wizard is null && _playerIgnoreBecauseDynamod.TryGetValue(player, out var hiddenWizard)) {
                    wizard = hiddenWizard;
                }

                _playerIgnoreBecauseDynamod.Remove(player);

                // Mirror the join-time spawn requirements check.
                var requirementsMet = true;
                if (wizard is not null && Entity.Info is not null && Entity.Info.m_spawnRequirements is not null) {
                    requirementsMet = RequirementDispatcher.EvaluateRequirements(
                        Entity.Info.m_spawnRequirements,
                        new ZoneRequirementContext(Entity.Info.m_spawnRequirements, player, null, wizard, Entity.ZoneRef)
                    );
                }

                if (!requirementsMet) {
                    return;
                }

                if (wizard is not null) {
                    _playersWithRequirementsMet[wizard] = player;
                }

                CreateObjectForPlayer(player, _playerStates.GetValueOrDefault(player));
            }
        }
    }

    private bool HoldsObject(IActorRef player)
        => _playersInRange.Contains(player)
        && _playersWithRequirementsMet.ContainsValue(player)
        && !_playerIgnoreBecauseDynamod.ContainsKey(player);

    private bool IsHiddenUntilQuestShowsIt(List<Dynamod> playerDynaMods) {
        if (Entity.Info is not { m_bUndetectable: true } info) {
            return false;
        }

        string zoneTag = info.m_zoneTag;

        return !string.IsNullOrEmpty(zoneTag)
            && ObjectsShownByQuests().Contains(zoneTag)
            && !playerDynaMods.Any(mod => SPAWN_STATE_NAME.Equals(mod.ModState, System.StringComparison.OrdinalIgnoreCase));
    }

    private static HashSet<string> ObjectsShownByQuests() {
        if (s_objectsShownByQuests is not null) {
            return s_objectsShownByQuests;
        }

        var shownTags = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
        foreach (var quest in QuestTemplateCollection.GetAllQuests()) {
            if (quest is null) {
                continue;
            }

            AddShownTags(quest.m_startResults, shownTags);
            AddShownTags(quest.m_endResults, shownTags);

            foreach (var goal in quest.m_goals ?? []) {
                if (goal is null) {
                    continue;
                }

                AddShownTags(goal.m_activateResults, shownTags);
                AddShownTags(goal.m_completeResults, shownTags);
            }
        }

        // An empty set means the quests are not loaded yet: do not cache it.
        if (shownTags.Count > 0) {
            s_objectsShownByQuests = shownTags;
        }

        return shownTags;
    }

    /// <summary>
    /// Adds the client tag of each dynamod in the results that shows its object.
    /// </summary>
    private static void AddShownTags(ResultList results, HashSet<string> shownTags) {
        if (results?.m_results is null) {
            return;
        }

        foreach (var result in results.m_results) {
            if (result is not ResAddDynaMod mod) {
                continue;
            }

            string tag = mod.m_dynaModClientTag;
            if (string.IsNullOrEmpty(tag)) {
                continue;
            }

            if (mod.m_bShowsObject || SPAWN_STATE_NAME.Equals(mod.m_dynaModState, System.StringComparison.OrdinalIgnoreCase)) {
                shownTags.Add(tag);
            }
        }
    }

    private static bool IsDespawnState(string stateName) {
        // A dynamod with no state hides its object for the player, as "Off" does (client triggers use both).
        return string.IsNullOrEmpty(stateName)
            || stateName.Equals(DESPAWN_STATE_NAME, System.StringComparison.OrdinalIgnoreCase);
    }

    private void CreateObjectForPlayer(IActorRef player, string initialState = null) {
        // Serialize the client object. An initial state is built into the object (its ObjectStateBehavior's
        // state list) for this player only, so the client starts it there instead of transitioning to it.
        // A state the zone changed the object to since it loaded (a gauntlet portcullis a cleared room opened) is
        // built in as well: sent as a change, it would run the state's transition, such as the gate rising again
        // with its sound for a player returning to the room.
        if (initialState is null
            && Entity.Zone.ScriptState.GetObjectStateIfChanged(Entity.Info?.m_zoneTag) is { } changedState
            && !IsDespawnState(changedState)) {
            initialState = changedState;
        }

        var clientObj = Entity.GetClientObject();
        ObjectStateBehavior stateBehavior = null;
        List<uint> savedStates = null;
        if (initialState is not null && CoreObjectFactory.FindBehaviorInstance(clientObj, out stateBehavior)) {
            // Built in where the state ends: a state that moves on by itself (a portal's closing) would
            // start the object at the beginning of its closing, not closed.
            initialState = StateFactory.SettledState(initialState, StateSetName(stateBehavior));
            savedStates = stateBehavior.m_stateList;
            stateBehavior.m_stateList = [StringHash.Compute(initialState)];
        }

        var serialized = _serializer.Serialize(clientObj, _propertyFlags, out var serializedData);
        if (stateBehavior is not null) {
            stateBehavior.m_stateList = savedStates;
        }

        if (!serialized) {
            Logger.Error("Failed to serialize object data.");

            return;
        }

        // Send object data to the player.
        var newObjectMsg = new GAME_5_PROTOCOL.MSG_NEWOBJECT {
            Data = serializedData
        };
        player.Tell(newObjectMsg);

        // The zone's state for the object follows, unless the object was built in its own state for this player.
        // An object with no state behavior to build it in is sent that state instead.
        if (stateBehavior is null && initialState is not null) {
            Entity.ChangeStateExclusiveSender(initialState, player);
        }
        else if (stateBehavior is null && CreateCurrentStateMessage() is { } stateMsg) {
            player.Tell(stateMsg);
        }

        // Last, so neither the build nor the zone's state above replaces it.
        if (_playerFollowStates.TryGetValue(player, out var followState)) {
            Entity.ChangeStateExclusiveSender(followState, player);
        }

        // A path creature's move state rides on the object: a fresh object is idle on the client.
        Entity.GetComponentOfType<PathMovementComponent>()?.SendMovementTo(player);
    }

    /// <summary>
    /// Takes the object out of one player's world and keeps it out while they stay in the zone, as a hiding dynamod
    /// does (a single-use ritual object, once used).
    /// </summary>
    internal void HideForPlayer(IActorRef player, Wizard wizard) {
        if (_playerIgnoreBecauseDynamod.ContainsKey(player)) {
            return;
        }

        DespawnObjectForPlayer(player);
        _playersInRange.Remove(player);
        _playerIgnoreBecauseDynamod[player] = wizard;
    }

    /// <summary>
    /// Keeps a state of the object for one player, such as a sigil's glow: it is sent now when the player
    /// holds the object, and after the object every time it is built for them again (back in range).
    /// </summary>
    /// <param name="player">The player's session.</param>
    /// <param name="state">The state, or null to stop keeping one (the current state is left as it is).</param>
    internal void SetPlayerFollowState(IActorRef player, string state) {
        if (state is null) {
            _playerFollowStates.Remove(player);

            return;
        }

        _playerFollowStates[player] = state;
        if (HoldsObject(player)) {
            Entity.ChangeStateExclusiveSender(state, player);
        }
    }

    private string StateSetName(ObjectStateBehavior behavior) {
        string setOverride = behavior.m_stateSetOverride;
        if (!string.IsNullOrEmpty(setOverride)) {
            return setOverride;
        }

        string setName = (Entity.Template as GameObjectTemplate)?.m_behaviors?
            .OfType<ObjectStateBehaviorTemplate>().FirstOrDefault()?.m_stateSetName;

        return string.IsNullOrEmpty(setName) ? null : setName;
    }

    private void CreateObjectForAllPlayers() {
        // Serialize the client object.
        var clientObj = Entity.GetClientObject();
        if (!_serializer.Serialize(clientObj, _propertyFlags, out var serializedData)) {
            Logger.Error("Failed to serialize object data.");

            return;
        }

        // Send object data to all players.
        PlayerBroadcast(new GAME_5_PROTOCOL.MSG_NEWOBJECT {
            Data = serializedData
        });

        if (CreateCurrentStateMessage() is { } stateMsg) {
            PlayerBroadcast(stateMsg);
        }

        Entity.GetComponentOfType<PathMovementComponent>()?.BroadcastMovement();
    }

    private GAME_5_PROTOCOL.MSG_ENTERSTATE CreateCurrentStateMessage() {
        // The client builds an object in its template's default state, so the state the zone holds for it
        // (the placement's start state, or what a player or trigger changed since) is sent right after it.
        var state = Entity.Zone.ScriptState.GetObjectState(Entity.Info?.m_zoneTag);
        if (IsDespawnState(state)) {
            return null;
        }

        return new GAME_5_PROTOCOL.MSG_ENTERSTATE {
            GameObjectID = Entity.ActiveGameObject.m_globalID,
            State = StringHash.Compute(state),
            Data = new ByteString(),
        };
    }

    private void DespawnObjectForPlayer(IActorRef player) {
        // Send object data to the player
        var despawnObjectMsg = new GAME_5_PROTOCOL.MSG_REMOVEOBJECT {
            GameObjectID = Entity.ActiveGameObject.m_globalID
        };
        player.Tell(despawnObjectMsg);
    }

}