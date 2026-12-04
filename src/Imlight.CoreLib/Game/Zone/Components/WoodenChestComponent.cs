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
 * WOODEN CHEST COMPONENT
 * ========================================================================
 * 
 * PURPOSE:
 * This component handles the interaction logic for wooden chests in the game.
 * The chest gives 10 to 100 gold, and rolls the drop tables its template's NpcDropTable names (a world's wooden chest
 * treasure cards, for one), all granted through LootGranter and shown in the chest's loot window.
 * 
 * USAGE EXAMPLE:
 * 
 * NOTE:
 * The chest offers exactly one option, and InteractObjectStateComponent stays off these templates even though
 * their interact option names the Open state: with one option the client opens the chest at once, with two it
 * shows the service menu.
 * 
 * TODO:
 * 
 * Created by: Phill
 * Version: KALI 1.0
 * Last Updated: 11/24/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.Cryptography;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

internal sealed class WoodenChestComponent(ZoneEntity entity) : ZoneEntityComponent(entity), IServiceComponent, IComponentFactory, IWithTimers {

    private const int ANIMATION_TIME = 1;
    private const int MIN_GOLD = 10;
    private const int MAX_GOLD = 100;

    // Wooden chests whose names are not "<World>-Chest-Common-NNN": Marleybone's MB_BB_Chest1, the raids' and
    // Mirage's MR-Chest-Wood.
    private static readonly uint[] s_treasureChestTemplateIDs = [77884, 1562742, 1397134];
    private static readonly System.Text.RegularExpressions.Regex s_woodenChestName =
        new(@"^[A-Za-z0-9]+-Chest(Underwater)?-Common-\d+$", System.Text.RegularExpressions.RegexOptions.Compiled);
    private static readonly uint s_openSoundTemplateID = 1374674914;
    private readonly TimeSpan _chestOpenAnimationTimeSpan = TimeSpan.FromSeconds(ANIMATION_TIME);

    public string ServiceName => "Interact";
    public string NpcIcon => "GUI/QuestButtons/Art_Quest_Chest_Wood.dds";
    public string NpcNameKey => "WizardGameObjects_00000054";
    public string NpcTextKey => "GUI_ChestInteract";
    public WizBangs WizBang => WizBangs.None;
    public string StateName => "Open";
    public string InteractWizBang => "";
    public string DisplayKey => "";

    public ITimerScheduler Timers { get; set; }

    private bool _hasInteracted = false;

    public static bool ShouldAttachToEntity(CoreTemplate template)
        => template is GameObjectTemplate goTemplate && IsTreasureChest(goTemplate);

    /// <summary>
    /// True for the wooden treasure chest templates this component owns: every world's "<World>-Chest-Common-NNN"
    /// (and "-ChestUnderwater-Common-"), and the others listed. The client opens an object at once only when it offers
    /// exactly one option, so no other press-X component may attach to these.
    /// </summary>
    internal static bool IsTreasureChest(GameObjectTemplate template)
        => s_treasureChestTemplateIDs.Contains(template.m_templateID)
        || s_woodenChestName.IsMatch((string) template.m_objectName ?? "");

    public IEnumerable<ServiceOptionBase> GetServiceOptions(Wizard _)
        => [new InteractableOption { m_serviceName = ServiceName }];

    public void OnServiceInteraction(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, uint serviceOptionIndex) {
        if (_hasInteracted) {
            return;
        }

        _hasInteracted = true;

        // The template's own drop tables (none: gold only), and the chest's gold on top.
        var tables = ChestLootRoller.ResolveTableNames([], Entity.ActiveGameObject.m_templateID, playerCharacter.Zone);
        var rolled = ChestLootRoller.Roll(tables, playerActor, playerObject, playerCharacter);
        rolled.GoldAmount += Random.Shared.Next(MIN_GOLD, MAX_GOLD + 1);

        var granted = LootGranter.Grant(playerActor, playerCharacter, rolled);
        SendLoot(playerActor, DropTableConverter.ToLootInfoList(granted));
        PlaySound(playerActor);
        TriggerChestAnimation();

        var delayedDeleteMsg = new ZONE_102_PROTOCOL.MSG_DELAYEDDELETEOBJECT();
        Timers.StartSingleTimer("deletechestobject", delayedDeleteMsg, _chestOpenAnimationTimeSpan);
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_DELAYEDDELETEOBJECT))]
    private void ReceivedDelayedDeleteMessage(ZONE_102_PROTOCOL.MSG_DELAYEDDELETEOBJECT _) 
        => Entity.DeleteObject();

    private void TriggerChestAnimation() {
        var chestStates = new uint[] { StringHash.Compute(StateName), StringHash.Compute("NotInteracting") };
        for (int i = 0; i < chestStates.Length; i++) {
            var enterState = new GAME_5_PROTOCOL.MSG_ENTERSTATE {
                Data = "",
                GameObjectID = Entity.ActiveGameObject.m_globalID,
                IgnoreIfCurrentStateIsOff = 0,
                State = chestStates[i]
            };

            var broadcastMsg = new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Message = enterState,
                Selfless = false,
            };

            Entity.ZoneRef.Tell(broadcastMsg);
        }
    }

    private void SendLoot(IActorRef playerActor, LootInfoList lootInfoList) {
        var serializer = new ObjectSerializer(
            false,
            Behaviors: SerializerFlags.None
        );

        if (!serializer.Serialize(lootInfoList, 4, out var data)) {
            Logger.Error("Failed to serialize LootInfoList.");

            return;
        }

        var loot = new WIZARD_12_PROTOCOL.MSG_LOOT {
            GlobalID = Entity.ActiveGameObject.m_globalID,
            LootList = data
        };

        playerActor.Tell(loot);
    }

    private static void PlaySound(IActorRef playerActor) {
        var soundId = new GID(s_openSoundTemplateID);
        var playSound = new GAME_5_PROTOCOL.MSG_PLAYSOUND {
            SoundID = soundId,
            ReinteractTime = 0,
            SoundFilename = "",
            StartDelay = 0,
            PlayAtMusicVolume = 0,
        };

        playerActor.Tell(playSound);
    }

}
