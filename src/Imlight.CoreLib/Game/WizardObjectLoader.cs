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

using System;
using Imcodec.IO;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.CoreLib.Game.Bank;
using Imlight.CoreLib.Game.Monstrology;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game;

public static class WizardObjectLoader {

    private const uint WIZARD_OBJECT_TEMPLATE_ID = 1;

    public static WizClientObject GetPlayerGameObject(Wizard character) {
        var clientObject = CoreObjectFactory.InitializeCoreObjectBehaviors(new WizClientObject(), 1);

        // Set the stats on the new object.
        clientObject.m_templateID = WIZARD_OBJECT_TEMPLATE_ID;
        clientObject.m_fScale = 1f;
        clientObject.m_globalID = character.GameObjectID;
        clientObject.m_permID = character.GameObjectID;
        clientObject.m_characterId = (GID) character.CharId;

        // If the mobile ID isn't null, this game object currently exists in a wizard zone.
        if (character.GameObject is not null) {
            clientObject.m_nMobileID = character.GameObject.m_nMobileID;
        }

        // Create the object at the location set in the character.
        clientObject.m_location = character.Location;
        clientObject.m_orientation = character.Orientation;

        // todo: (Jooty) I hate this. We need to find a better way to handle this.
        SetWizardAvatarBehavior(clientObject, ref character);
        SetWizardGameStats(clientObject, ref character);
        SetEquipmentBehavior(clientObject, character);
        SetPlayerNameBehavior(clientObject, ref character);
        SetInventoryBehavior(clientObject, ref character);
        SetStorageBehavior(clientObject, ref character);
        SetMagicSchoolBehavior(clientObject, ref character);
        SetSpellbookBehavior(clientObject, ref character);
        SetMountOwnerBehavior(clientObject, ref character);
        SetPetSnackBehavior(clientObject, ref character);
        SetPetOwnerBehavior(clientObject, ref character);
        SetAlchemyBehavior(clientObject, ref character);
        SetAtticBehavior(clientObject, character);
        SetBadgeBehavior(clientObject, ref character);
        SetWishlistBehavior(clientObject, ref character);
        SetMonsterMagicBehavior(clientObject, character);

        return clientObject;
    }

    public static void SetWizardAvatarBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<WizardCharacterBehavior>(clientObject, out var avatarBehavior)) {
            var idx = clientObject.m_inactiveBehaviors.IndexOf(avatarBehavior);
            clientObject.m_inactiveBehaviors[idx] = character.WizardAvatar;
        }
        else {
            throw new Exception($"Behavior WizardCharacterBehavior was not found!");
        }
    }

    public static void SetWizardGameStats(WizClientObject clientObject, ref Wizard character) {
        // We want *only* base level/magic school stats here. The Wizard has already calculated it's own game stats.
        // We can't send the character game stats because the EquipmentService will broadcast the equipment effects,
        // causing each stat to duplicate.
        clientObject.m_gameStats = character.GameStats.GetClientTypeAlternative();
    }

    public static void SetInventoryBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<ClientWizInventoryBehavior>(clientObject, out var inventoryBehavior)) {
            var idx = clientObject.m_inactiveBehaviors.IndexOf(inventoryBehavior);
            clientObject.m_inactiveBehaviors[idx] = character.InventoryBehavior.GetClientBehaviorInstance();
        }
        else {
            throw new Exception("Behavior ClientWizInventoryBehavior not found!");
        }
    }

    public static void SetStorageBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<ClientWizStorageBehavior>(clientObject, out var storageBehavior)) {
            var idx = clientObject.m_inactiveBehaviors.IndexOf(storageBehavior);
            var clientBehavior = character.StorageBehavior.ToClientBehavior(character.Account?.SharedBank?.Limit ?? BankConfig.MaxSharedBankItems);
            clientBehavior.m_behaviorTemplateNameID = storageBehavior.m_behaviorTemplateNameID;
            clientObject.m_inactiveBehaviors[idx] = clientBehavior;
        }
        else {
            throw new Exception("Behavior ClientWizStorageBehavior not found!");
        }
    }

    public static void SetEquipmentBehavior(WizClientObject clientObject, Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<ClientWizEquipmentBehavior>(clientObject, out var equipmentBehavior)) {
            var idx = clientObject.m_inactiveBehaviors.IndexOf(equipmentBehavior);
            clientObject.m_inactiveBehaviors[idx] = character.EquipmentBehavior.GetClientBehaviorInstance();
        }
        else {
            throw new Exception("Behavior ClientWizEquipmentBehavior not found!");
        }
    }

    public static void SetGameEffectBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<BaseGameEffectBehavior>(clientObject, out var effectBehavior)) {
            var effectContainer = new GameEffectContainer {
                // m_publicEffects = character.GameEffects
            };

            effectBehavior.m_gameEffects = effectContainer;
        }
        else {
            throw new Exception("Behavior ClientGameEffectBehavior not found!");
        }
    }

    public static void SetPlayerNameBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<ClientWizPlayerNameBehavior>(clientObject, out var nameBehavior)) {
            if (character.Account is not null) {
                character.PlayerNameBehavior.ChatPermissions = character.Account.GetChatPermissions();
            }

            var idx = clientObject.m_inactiveBehaviors.IndexOf(nameBehavior);
            clientObject.m_inactiveBehaviors[idx] = character.PlayerNameBehavior.GetClientBehaviorInstance();
        }
        else {
            throw new Exception("Behavior ClientWizPlayerNameBehavior not found!");
        }
    }

    public static void SetMagicSchoolBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<ClientMagicSchoolBehavior>(clientObject, out var schoolBehavior)) {
            var idx = clientObject.m_inactiveBehaviors.IndexOf(schoolBehavior);
            clientObject.m_inactiveBehaviors[idx] = character.MagicSchoolBehavior.GetClientBehaviorInstance();
        }
        else {
            throw new Exception("Behavior ClientMagicSchoolBehavior not found!");
        }
    }

    public static void SetSpellbookBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<ClientSpellbookBehavior>(clientObject, out var spellbookBehavior)) {
            var idx = clientObject.m_inactiveBehaviors.IndexOf(spellbookBehavior);
            clientObject.m_inactiveBehaviors[idx] = character.SpellbookBehavior.GetClientBehaviorInstance();
        }
        else {
            throw new Exception("Behavior ClientSpellbookBehavior not found!");
        }
    }

    public static void SetMountOwnerBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<ClientMountOwnerBehavior>(clientObject, out var mountOwnerBehavior)) {
            var idx = clientObject.m_inactiveBehaviors.IndexOf(mountOwnerBehavior);
            clientObject.m_inactiveBehaviors[idx] = character.MountOwnerBehavior.GetClientBehaviorInstance();
        }
        else {
            throw new Exception("Behavior ClientMountOwnerBehavior not found!");
        }
    }

    public static void SetPetSnackBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<ClientPetSnackBehavior>(clientObject, out var petSnackBehavior)) {
            var idx = clientObject.m_inactiveBehaviors.IndexOf(petSnackBehavior);
            clientObject.m_inactiveBehaviors[idx] = character.PetSnackBehavior.GetClientBehaviorInstance();
        }
        else {
            throw new Exception("Behavior ClientPetSnackBehavior not found!");
        }
    }
  
    public static void SetPetOwnerBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<ClientPetOwnerBehavior>(clientObject, out var petOwnerBehavior)) {
            var idx = clientObject.m_inactiveBehaviors.IndexOf(petOwnerBehavior);
            clientObject.m_inactiveBehaviors[idx] = character.PetOwnerBehavior.GetClientBehaviorInstance();
        }
        else {
            throw new Exception("Behavior ClientPetOwnerBehavior not found!");
        }
    }

    public static void SetAtticBehavior(WizClientObject clientObject, Wizard character) {
        // The container and the count are what the client shows before the attic is opened. Nothing is stored in the object.
        if (CoreObjectFactory.FindBehaviorInstance<ClientAtticBehavior>(clientObject, out var atticBehavior)) {
            atticBehavior.m_containerGID = (GID) character.AtticContainerGid;
            atticBehavior.m_atticItemCount = character.AtticItemCount;
        }
    }

    public static void SetAlchemyBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<ClientAlchemyBehavior>(clientObject, out var alchemyBehavior)) {
            var idx = clientObject.m_inactiveBehaviors.IndexOf(alchemyBehavior);
            clientObject.m_inactiveBehaviors[idx] = character.AlchemyBehavior.GetClientBehaviorInstance();
        }
        else {
            throw new Exception("Behavior ClientAlchemyBehavior not found!");
        }
    }

    public static void SetWishlistBehavior(WizClientObject clientObject, ref Wizard character) {
        var wishlistData = character.CrownShopWishlist.IsEmpty
            ? WishlistData.Empty
            : character.CrownShopWishlist;

        if (CoreObjectFactory.FindBehaviorInstance<WishlistBehavior>(clientObject, out var existingBehavior)) {
            existingBehavior.m_wishlistData = wishlistData;
        }
        else {
            clientObject.m_inactiveBehaviors.Add(new WishlistBehavior {
                m_behaviorTemplateNameID = 0x174F46F4,
                m_wishlistData = wishlistData
            });
        }
    }

    /// <summary>
    /// The Monstrology tome, in the player's MonsterMagicBehavior.
    /// </summary>
    public static void SetMonsterMagicBehavior(WizClientObject clientObject, Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<MonsterMagicBehavior>(clientObject, out var monsterMagic)) {
            monsterMagic.m_monsterData = MonsterTome.Encode(character.MonsterTome);
        }
    }

    public static void SetBadgeBehavior(WizClientObject clientObject, ref Wizard character) {
        if (CoreObjectFactory.FindBehaviorInstance<BadgeBehavior>(clientObject, out var badgeBehavior)) {
            var idx = clientObject.m_inactiveBehaviors.IndexOf(badgeBehavior);
            clientObject.m_inactiveBehaviors[idx] = character.BadgeBehavior.GetClientBehaviorInstance();
        } else {
            throw new Exception("Behavior BadgeBehavior not found!");
        }
    }
    
}

