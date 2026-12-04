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
 * WORLD TELEPORT DOOR
 * ========================================================================
 * 
 * PURPOSE:
 * Manages world teleportation interactions for universe map doors, 
 * providing players with world selection and teleportation options.
 * 
 * USAGE EXAMPLE:
 * 
 * NOTE:
 * 
 * TODO:
 * - Implement dynamic world list fetching from database
 * 
 * Created by: Jeff
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.Cryptography;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

internal sealed class WorldTeleportDoorComponent(ZoneEntity entity) : ZoneEntityComponent(entity), IServiceComponent, IComponentFactory {

    private const uint WORLD_DOOR_TEMPLATE_ID = 84113;

    /// <summary>
    /// A registry entry "World-<world>" on the wizard opens that world in the Spiral Door
    /// (quests set it with ResModifyEntry).
    /// </summary>
    internal const string WORLD_UNLOCK_ENTRY_PREFIX = "World-";

    /// <summary>
    /// Worlds every wizard can travel to. The others open with the quest that first sends the wizard there (its start
    /// results set "World-<world>"). A world whose opening quest is not in SpiralDB stays closed until it is
    /// (teleport commands reach it meanwhile).
    /// </summary>
    private static readonly string[] s_alwaysOpenWorlds = [
        "WizardCity",
    ];

    // Each world's opening quests: those whose start results set its "World-<world>" entry. A wizard who started or
    // finished one before it set the entry (the entries came later) has the world open too.
    private static readonly Lazy<Dictionary<string, string[]>> s_openingQuests = new(() => QuestTemplateCollection.GetAllQuests()
        .SelectMany(quest => (quest.m_startResults?.m_results ?? []).OfType<ResModifyEntry>()
            .Where(entry => ((string) entry.m_entryName)?.StartsWith(WORLD_UNLOCK_ENTRY_PREFIX, StringComparison.Ordinal) == true)
            .Select(entry => (World: ((string) entry.m_entryName)[WORLD_UNLOCK_ENTRY_PREFIX.Length..], Quest: (string) quest.m_questName)))
        .GroupBy(pair => pair.World, StringComparer.OrdinalIgnoreCase)
        .ToDictionary(group => group.Key, group => group.Select(pair => pair.Quest).ToArray(), StringComparer.OrdinalIgnoreCase));

    public string ServiceName     => "UniverseMapService";
    public string NpcIcon         => "GUI/Buttons/Button_Spiral.dds";
    public string NpcNameKey      => "WizardGameObjects_00000070";
    public string NpcTextKey      => "GUI_ObjectInteract";
    public WizBangs WizBang       => WizBangs.None;
    public string StateName       => "UniverseTeleport";
    public string InteractWizBang => "Registrar";
    public string DisplayKey      => "GUI_UniverseMap";

    public static bool ShouldAttachToEntity(CoreTemplate template) 
        => template is GameObjectTemplate goTemplate 
        && goTemplate.m_templateID == WORLD_DOOR_TEMPLATE_ID;

    public IEnumerable<ServiceOptionBase> GetServiceOptions(Wizard _) 
        => [
            new UniverseMapOption() {
                m_displayKey = DisplayKey,
                m_iconKey = NpcIcon,
                m_serviceName = ServiceName,
            }
        ];

    public void OnServiceInteraction(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, uint serviceOptionIndex) {
        SendWorldTeleportOptions(playerActor, playerCharacter);
        BroadcastPlayerEnteringService(playerObject.m_globalID, StringHash.Compute(InteractWizBang), StateName);
    }

    /// <summary>
    /// The worlds a wizard can pick in the Spiral Door: the always-open worlds, then every world
    /// with a hub zone that the wizard has unlocked ("World-<world>" registry entry).
    /// </summary>
    internal static List<string> WorldsFor(Wizard wizard) {
        var worlds = new List<string>(s_alwaysOpenWorlds);
        if (wizard is null) {
            return worlds;
        }

        foreach (var world in WorldHubZones.Worlds) {
            if (!string.IsNullOrEmpty(world) && !worlds.Contains(world) && IsOpen(wizard, world)) {
                worlds.Add(world);
            }
        }

        return worlds;
    }

    private static bool IsOpen(Wizard wizard, string world)
        => wizard.HasRegistryValue(WORLD_UNLOCK_ENTRY_PREFIX + world)
           || (s_openingQuests.Value.TryGetValue(world, out var quests)
               && quests.Any(quest => wizard.HasQuest(quest) || wizard.HasCompletedQuest(quest)));

    private void SendWorldTeleportOptions(IActorRef playerActor, Wizard wizard) {
        var teleportDoorOptions = new WorldTeleportOptions {
            m_worldList = [.. WorldsFor(wizard)]
        };

        // Serialize the teleport door options and send it to the player.
        var serializer = new ObjectSerializer(
            Versionable: false,
            Behaviors: SerializerFlags.None
        );
        if (!serializer.Serialize(teleportDoorOptions, 4, out var data)) {
            Logger.Error("Failed to serialize teleport door options.");

            return;
        }

        var teleportDoorOpen = new WIZARD_12_PROTOCOL.MSG_WORLDTELEPORTLIST {
            GlobalID = Entity.ActiveGameObject.m_globalID,
            Data = data
        };
        playerActor.Tell(teleportDoorOpen);
    }

}