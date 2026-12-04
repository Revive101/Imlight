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
 * HOUSING RETURN COMPONENT
 * ========================================================================
 *
 * PURPOSE:
 * The way out of a house's extra zone (the Monstrodome's arena): its HousingReturn object, a press-X interactable, takes
 * the player back to where they stood in the house when they entered.
 *
 * USAGE EXAMPLE:
 * Attached to every object of the HousingReturn template.
 *
 * NOTE:
 * The object has no RenderBehaviorTemplate, so no RenderComponent sends it, and the client ignores the options of an object
 * it does not hold: it is sent to each player who enters, with MSG_NEWOBJECT, as a house door is (HouseDoorComponent).
 * The way back is what HousingService remembered at the entry (Monstrodome.SetReturn); a transfer into a house zone goes
 * in through the house (ZoneService). A player who has none (they logged in inside the arena) goes to the world hub, as
 * the Go Home button sends them.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.CoreObject;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Housing.Items;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

internal sealed class HousingReturnComponent(ZoneEntity entity) : ZoneEntityComponent(entity), IServiceComponent, IComponentFactory {

    private const string RETURN_OBJECT_NAME = "HousingReturn";

    private readonly CoreObjectSerializer _serializer = new(versionable: false, behaviors: SerializerFlags.None);
    private readonly PropertyFlags _propertyFlags = PropertyFlags.Prop_Public | PropertyFlags.Prop_Transmit
                                                  | PropertyFlags.Prop_AuthorityTransmit;

    public string ServiceName => "Interact";
    public string NpcIcon => (Entity.Template as GameObjectTemplate)?.m_sIcon;
    public string NpcNameKey => (Entity.Template as GameObjectTemplate)?.m_displayName;
    public string NpcTextKey => (Entity.Template as GameObjectTemplate)?.m_behaviors?
        .OfType<InteractableBehaviorTemplate>().FirstOrDefault()?.m_interactTextOverride;
    public WizBangs WizBang => WizBangs.None;
    public string StateName => null;
    public string InteractWizBang => null;
    public string DisplayKey => null;

    public static bool ShouldAttachToEntity(CoreTemplate template)
        => template is GameObjectTemplate go && go.m_objectName.ToString() == RETURN_OBJECT_NAME
           && go.m_behaviors?.OfType<InteractableBehaviorTemplate>().Any() == true;

    public override void OnPlayerJoin(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard) {
        if (!_serializer.Serialize(Entity.GetClientObject(), _propertyFlags, out var serializedData)) {
            Logger.Error("Failed to serialize the housing return {Gid}.", Logger.Args(Entity.ActiveGameObject.m_globalID.Full));

            return;
        }

        playerActor?.Tell(new GAME_5_PROTOCOL.MSG_NEWOBJECT { Data = serializedData });
    }

    public IEnumerable<ServiceOptionBase> GetServiceOptions(Wizard playerCharacter)
        => [new InteractableOption { m_serviceName = ServiceName }];

    public void OnServiceInteraction(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, uint serviceOptionIndex) {
        if (playerActor is null || playerCharacter is null) {
            return;
        }

        if (!Monstrodome.TryTakeReturn(playerCharacter.CharId, out var zone, out var location)) {
            Logger.Information("{0} leaves a house's extra zone with no way back remembered, to the world hub.",
                Logger.Args(playerCharacter.PlayerNameBehavior.GetWizardName()));
            playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_GOHOME());

            return;
        }

        playerActor.Tell(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = zone,
            DestinationLocation = location,
            SendToClient = true,
            OwnerCharId = playerCharacter.CharId,
        });
    }

}
