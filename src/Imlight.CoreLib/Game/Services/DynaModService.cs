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
 * DYNAMOD SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages dynamic character state modifications and state transitions 
 * within the game server session.
 * 
 * USAGE EXAMPLE:
 * Internal service handling character state changes and dynamic 
 * modification management.
 * 
 * NOTE:
 * - Manages addition and removal of dynamic modifications
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.Cryptography;
using Imcodec.IO;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.States;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Services;

internal class DynaModService(SessionActor sessionActor) : MessageService(sessionActor) {

    // Only the transmitted properties are on the wire (verified byte for byte against a live capture).
    private const PropertyFlags WIRE_FLAGS = PropertyFlags.Prop_Transmit;

    // Live opens the full list with an empty mod at index 1, then numbers the mods after it.
    private const int SENTINEL_INDEX = 1;

    private const string ShowObjectState = "On";
    private const string HideObjectState = "Off";

    private int _addIndex = 1;

    // The zone instance's object states a player is told on arriving (a gauntlet's gates already opened) go into the
    // first full list, which the client applies as the objects' starting states; told one by one, as changes, each
    // gate is raised again with its sound.
    private bool _listSent;
    private readonly List<Dynamod> _arrivalStates = [];

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new DynaModService(parentActor));

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_ATTACHCOMPLETE))]
    private void ReceiveAttachComplete(SERVICE_101_PROTOCOL.MSG_ATTACHCOMPLETE message) {
        var wizard = GetActiveWizard();
        var dynamodsMsg = BuildUpdateAll(wizard.GameObjectID, [.. wizard.DynamodSet?.Dynamods ?? [], .. _arrivalStates]);
        _listSent = true;
        _arrivalStates.Clear();
        if (dynamodsMsg is not null) {
            SendToSocket(dynamodsMsg);
        }
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_ENTERSTATE))]
    private void ReceiveEnterState(CHARACTER_103_PROTOCOL.MSG_ENTERSTATE message) {
        var activeWizard = GetActiveWizard();
        var activeWizardGameObject = GetActiveGameObject();

        var objState = activeWizard.EnterState(message.StateName);
        if (objState is null) {
            Logger.Error("Character {CharId} could not enter state {State}.", Logger.Args(activeWizard.CharId, message.StateName));

            return;
        }

        // Echo the state change to the client.
        var stateMsg = new GAME_5_PROTOCOL.MSG_ENTERSTATE {
            GameObjectID = activeWizardGameObject.m_globalID,
            State = StringHash.Compute(message.StateName)
        };

        var isPublicStateChange = !objState.m_privateState;
        if (isPublicStateChange) {
            ZoneBroadcast(stateMsg, false);
        }
        else {
            SendToSocket(stateMsg);
        }
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_ADDDYNAMOD))]
    private void ReceiveAddDynaMod(CHARACTER_103_PROTOCOL.MSG_ADDDYNAMOD message) {
        var wizard = GetActiveWizard();

        if (message.DynaMod is null) {
            Logger.Error("A zone modifier for character {CharId} arrived without its data, so it is not applied.",
                Logger.Args(wizard.CharId));
                
            return;
        }

        var zoneName = message.DynaMod.m_zoneName;
        string dynaModClientTag = message.DynaMod.m_dynaModClientTag;
        string dynaModState = message.DynaMod.m_dynaModState;
        if (message.DynaMod.m_bShowsObject && string.IsNullOrEmpty(dynaModState)) {
            dynaModState = ShowObjectState;
        }

        // Kept as the state it ends in (a portal's closing as closed): the client is sent the mods again on every
        // return, and the object built again, which would replay the closing each time.
        wizard.AddDynamod(zoneName, dynaModClientTag, StateFactory.SettledState(dynaModState));

        // A mod added by a quest result (not echoed from the client) must reach the client as well: mods on
        // client-only objects such as the arena gates are otherwise never applied. Live sends it to the owner.
        if (message.ContextActor is not null) {
            var addMsg = BuildAdd(
                GetActiveGameObject().m_globalID.Full,
                new Dynamod { ZoneName = zoneName, ClientTag = dynaModClientTag, ModState = dynaModState },
                ++_addIndex);
            if (addMsg is not null) {
                SendToSocket(addMsg);
            }
        }

        // Broadcast the state change to the zone.
        // Objects that match the client tag will apply the state change.
        var stateChangeMsg = new ZONE_102_PROTOCOL.MSG_ENTERSTATE {
            ObjectName = dynaModClientTag,
            StateName = dynaModState,
            ExclusiveToSender = true,
            Sender = SessionActor.ActorRef
        };
        ZoneBroadcastNoPlayers(stateChangeMsg);
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_SENDDYNAMODSTATE))]
    private void ReceiveSendDynaModState(CHARACTER_103_PROTOCOL.MSG_SENDDYNAMODSTATE message) {
        // A zone-wide state a trigger gave a named object: the client applies it to the object with that tag.
        // It is not saved; it belongs to this zone instance.
        if (!_listSent) {
            _arrivalStates.Add(new Dynamod { ClientTag = message.ObjectName, ModState = message.StateName });

            return;
        }

        var addMsg = BuildAdd(
            GetActiveGameObject().m_globalID.Full,
            new Dynamod { ClientTag = message.ObjectName, ModState = message.StateName },
            ++_addIndex);
        if (addMsg is not null) {
            SendToSocket(addMsg);
        }
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_REMOVEDYNAMOD))]
    private void ReceiveRemoveDynaMod(CHARACTER_103_PROTOCOL.MSG_REMOVEDYNAMOD message) {
        var wizard = GetActiveWizard();
        string dynaModClientTag = message.DynaMod.m_dynaModClientTag;
        var hidObject = wizard.DynamodSet?.Dynamods?.Any(d => dynaModClientTag.Equals(d.ClientTag, System.StringComparison.OrdinalIgnoreCase)
                                                            && (string.IsNullOrEmpty(d.ModState) || d.ModState.Equals(HideObjectState, System.StringComparison.OrdinalIgnoreCase))) == true;

        // A mod taken away by the server (not echoed from the client) must leave the client's list too.
        if (!wizard.RemoveDynamod(dynaModClientTag) || message.ContextActor is null) {
            return;
        }

        if (BuildUpdateAll(wizard.GameObjectID, wizard.DynamodSet?.Dynamods ?? []) is { } updateMsg) {
            SendToSocket(updateMsg);
        }

        // The zone never sent this player an object the mod hid, and the client does not bring it back for the list
        // alone: spawn it for them now, as a quest's mod that shows an object does.
        if (hidObject) {
            ZoneBroadcastNoPlayers(new ZONE_102_PROTOCOL.MSG_ENTERSTATE {
                ObjectName = dynaModClientTag,
                StateName = ShowObjectState,
                ExclusiveToSender = true,
                Sender = SessionActor.ActorRef
            });
        }
    }

    private static DynaMod ToWireMod(Dynamod mod, int index) {
        if (string.IsNullOrEmpty(mod.ModState)) {
            return new DynaMod { m_clientTag = mod.ClientTag ?? string.Empty, m_index = index };
        }

        return new DynaModDelta {
            m_clientTag = mod.ClientTag ?? string.Empty,
            m_index = index,
            m_stateID = StringHash.Compute(mod.ModState),
        };
    }

    private static bool TrySerialize(PropertyClass obj, out ByteString data)
        => new ObjectSerializer(Versionable: false, Behaviors: SerializerFlags.None)
            .Serialize(obj, WIRE_FLAGS, out data);

    private static GAME_5_PROTOCOL.MSG_DYNAMODBEHAVIOR_UPDATEMODS BuildUpdateAll(ulong globalId, IEnumerable<Dynamod> mods) {
        var list = new DynaModList { m_allMods = [new DynaMod { m_clientTag = string.Empty, m_index = SENTINEL_INDEX }] };
        var index = SENTINEL_INDEX;
        foreach (var mod in mods.Where(m => m is not null)) {
            // The full list is what the client starts the objects in: a mod in the state it ends in (one saved
            // before mods were kept that way, or a trigger's closing) so it does not play out again.
            var settled = new Dynamod { ZoneName = mod.ZoneName, ClientTag = mod.ClientTag,
                                        ModState = StateFactory.SettledState(mod.ModState) };
            list.m_allMods.Add(ToWireMod(settled, ++index));
        }

        return TrySerialize(list, out var data)
            ? new GAME_5_PROTOCOL.MSG_DYNAMODBEHAVIOR_UPDATEMODS { GlobalID = globalId, UpdateAll = 1, AllMods = data }
            : null;
    }

    private static GAME_5_PROTOCOL.MSG_DYNAMODBEHAVIOR_UPDATEMODS BuildAdd(ulong globalId, Dynamod mod, int index)
        => TrySerialize(ToWireMod(mod, index), out var data)
            ? new GAME_5_PROTOCOL.MSG_DYNAMODBEHAVIOR_UPDATEMODS { GlobalID = globalId, Add = 1, NewMod = data, Index = 0 }
            : null;

}
