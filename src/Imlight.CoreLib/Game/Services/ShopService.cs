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
 * SHOP SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages player shop interactions, including item buying, selling, 
 * dyeing and pet renaming within the game server session.
 * 
 * USAGE EXAMPLE:
 * Internal service handling shop-related messages and transactions 
 * for player inventory and economic interactions.
 * 
 * NOTE:
 * The vendor and the housing shop both send MSG_SHOPBUYREQUEST, so both buy here.
 * A house bought from a housing shop is issued through HouseDeeds, with its structure, and paid in the currency the
 * client chose: gold at the item's cost, or Crowns at its Crowns cost. A deed past Housing.IslandLimit is refused, as the
 * client refuses it.
 * 
 * TODO:
 * 
 * Created by: Jooty, Joji
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.CoreObject;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;
using Imlight.CoreLib.Game.Badges;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.Housing;
using Imlight.CoreLib.Game.Housing.Houses;
using Imlight.CoreLib.Game.Pet;
using Imlight.CoreLib.Game.Rentals;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Game.WizBang;

namespace Imlight.CoreLib.Game.Services;

internal class ShopService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const float SELL_MODIFIER = 0.05f;
    private const float DYED_ITEM_COST_MULTIPLIER = 1.225f;
    // Public equipment carries each dye layer in 5 bits.
    private const int MaxDye = 31;
    private const PropertyFlags EquippedItemMask = PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
    private const byte CROWNS_CURRENCY_TYPE = 1;

    private static readonly CoreObjectSerializer s_itemSerializer = new(
        behaviors: Imcodec.ObjectProperty.SerializerFlags.None
    );

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new InteractService(parentActor));

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_SHOPBUYREQUEST))]
    private void ReceiveShopBuyRequest(WIZARD_12_PROTOCOL.MSG_SHOPBUYREQUEST message) {
        // Ensure that the player has interacted with an object in the zone.
        var interactedObject = GetZoneObject(message.npcGlobalID);
        if (interactedObject is null) {
            Logger.Warning("A shop purchase named NPC {NpcId}, which is not in the zone, so it is refused.",
                Logger.Args(message.npcGlobalID));
            var shopDenyMsg = new WIZARD_12_PROTOCOL.MSG_SHOPBUYCONFIRM { Failure = 1 };
            SendToSocket(shopDenyMsg);

            return;
        }

        // Ensure that the interacted object is a vendor or a housing shop; both send this request.
        var vendorComponent = interactedObject.GetComponentOfType<InteractVendorComponent>();
        var housingShopComponent = interactedObject.GetComponentOfType<InteractHousingShopComponent>();
        if (vendorComponent is null && housingShopComponent is null) {
            Logger.Warning("A shop purchase named NPC {NpcId}, which is neither a vendor nor a housing shop, so it is refused.",
                Logger.Args(message.npcGlobalID));
            var shopDenyMsg = new WIZARD_12_PROTOCOL.MSG_SHOPBUYCONFIRM { Failure = 1 };
            SendToSocket(shopDenyMsg);

            return;
        }

        // Ensure that the vendor has the item that the player is trying to purchase.
        var itemTemplateID = new GID(message.ShopID).MParts.TemplateId;
        if (!(vendorComponent?.HasItem((GID) message.ShopID) ?? housingShopComponent.HasItem((GID) message.ShopID))) {
            HandleIllegalPurchaseAttempt(itemTemplateID, message.npcGlobalID);

            return;
        }

        var playerWizard = GetActiveWizard();
        var template = (WizItemTemplate) CoreObjectFactory.GetCoreTemplate(itemTemplateID);
        var isPet = PetFactory.IsPetTemplate(itemTemplateID);

        if (BadgeGate.Blocks(template?.m_purchaseRequirements, SessionActor.ActorRef, GetActiveGameObject(), playerWizard, SessionActor.GetZoneActor())) {
            Logger.Warning("{Wizard} tried to buy item {TemplateId} without the badge it requires.",
                Logger.Args(playerWizard.PlayerNameBehavior.GetWizardName(), itemTemplateID));
            SendShopDenyMessage();

            return;
        }

        // The client refuses a second rental of one type; a forged or racing request gets the same answer.
        if (RentalItems.TryGetRentalTemplate(template, out var rentalTemplate) && RentalItems.OwnsType(playerWizard, rentalTemplate)) {
            Logger.Warning("{0} tried to buy rental {1} while owning a rental of the same type.",
                Logger.Args(playerWizard.PlayerNameBehavior.GetWizardName(), itemTemplateID));
            SendShopDenyMessage();

            return;
        }

        if (HouseTemplates.TryGet(itemTemplateID, out var house)) {
            if (!house.IsStructure && CountHeldDeeds(playerWizard) >= HousingSettings.IslandLimit) {
                Logger.Warning("Character {CharId} holds {Limit} deeds and cannot buy another.",
                    Logger.Args(playerWizard.CharId, HousingSettings.IslandLimit));
                SendHouseDenyMessage(GetActiveAccount());

                return;
            }

            ProcessHousePurchase(playerWizard, template, itemTemplateID, message.CurrencyType == CROWNS_CURRENCY_TYPE);

            return;
        }

        // Reagents and pet snacks are stacks in their own bags, which the client is told about with their own
        // messages; added as backpack items they would not show until the next zone.
        if (template is ReagentItemTemplate or PetSnackItemTemplate) {
            ProcessStackPurchase(playerWizard, template, itemTemplateID, Math.Max(1, (int) message.quantity));

            return;
        }

        WizClientObjectItem item;
        if (isPet) {
            if (!TryCreatePurchasedPet(playerWizard, template, message, out item)) {
                SendShopDenyMessage();

                return;
            }
        } else {
            item = (WizClientObjectItem) CoreObjectFactory.FinalizeCoreObject(itemTemplateID);
            item.m_primaryColor = message.texture;
            item.m_secondaryColor = message.decal;
        }

        var goldCost = PriceModifiersConfig.GetShopBuyCost(template, message.texture, message.decal);

        // Check if the user can afford the item.
        if (playerWizard.GameStats.m_currentGold >= goldCost) {
            ProcessSuccessfulPurchase(playerWizard, item, itemTemplateID, goldCost, isPet);

            return;
        }

        SendShopDenyMessage();
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_SHOPSELLREQUEST))]
    private void ReceiveShopSellRequest(WIZARD_12_PROTOCOL.MSG_SHOPSELLREQUEST message) {
        var wizard = GetActiveWizard();
        var item = wizard.InventoryBehavior.GetItem(message.GlobalID);

        var removedItemSuccess = wizard.RemoveItemFromInventory(message.GlobalID);
        if (!removedItemSuccess) {
            Logger.Warning("{Wizard} tried to sell item {ItemId}, which is not in their inventory.", Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), message.GlobalID));
            ProcessFailedSale();

            return;
        }

        var template = (WizItemTemplate) CoreObjectFactory.GetCoreTemplate(item.m_templateID);
        var gold = CalculateItemSellValue(template);

        ProcessSuccessfulSale(wizard, message.GlobalID, gold);
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_DYEREQUEST))]
    private void ReceiveDyeRequest(WIZARD_12_PROTOCOL.MSG_DYEREQUEST message) {
        var wizard = GetActiveWizard();
        var item = wizard.InventoryBehavior.GetItem(message.itemGlobalID);
        var isEquipped = false;
        if (item == null) {
            // Failsafe: item may be equipped instead
            item = wizard.EquipmentBehavior.GetItem(message.itemGlobalID);

            if (item == null) {
                Logger.Warning("{Wizard} tried to dye item {ItemId}, which they do not have.", Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), message.itemGlobalID));

                var dyeDenyMsg = new WIZARD_12_PROTOCOL.MSG_DYECONFIRM { Failure = 1 };
                SendToSocket(dyeDenyMsg);

                return;
            }
            else {
                isEquipped = true;
            }
        }

        var template = ItemHelper.GetDisplayTemplate(item);
        if (template is null || !IsValidDye(item, template, message.texture, message.decal, message.decal2)) {
            Logger.Warning("Rejected dye {Texture}/{Decal}/{Decal2} for item {ItemId} (template {TemplateId})",
                Logger.Args(message.texture, message.decal, message.decal2, item.m_globalID, item.m_templateID.Full));

            SendToSocket(new WIZARD_12_PROTOCOL.MSG_DYECONFIRM { Failure = 1 });

            return;
        }

        var dyeCost = PriceModifiersConfig.GetDyeCost(template, message.texture, message.decal);
        if (dyeCost > wizard.GameStats.m_currentGold) {
            var dyeDenyMsg = new WIZARD_12_PROTOCOL.MSG_DYECONFIRM { Failure = 1 };
            SendToSocket(dyeDenyMsg);
            
            return;
        }

        // Deduct the cost from the player
        wizard.RemoveGold(dyeCost);
        var goldUpdateMsg = new WIZARD_12_PROTOCOL.MSG_UPDATEGOLD {
            Gold = wizard.GameStats.m_currentGold,
            MaxGold = wizard.GameStats.m_baseGoldPouch
        };
        SendToSocket(goldUpdateMsg);

        // Apply the dyes
        var texture = (DyeColor) message.texture;
        var decal = (DyeColor) message.decal;
        var decal2 = (DyeColor) message.decal2;
        DyeMapper.ApplyAllDye(item, texture, decal, decal2);

        // If the item is equipped, update the client's local item cache with the
        // new colors IN PLACE using MSG_EQUIPMENTBEHAVIOR_EQUIPITEM. 
        if (isEquipped) {
            SendEquippedItemRefresh(wizard, item, template);
        }

        // Confirm success to the client.
        var msgConfirm = new WIZARD_12_PROTOCOL.MSG_DYECONFIRM {
            Failure = 0,
            itemGID = message.itemGlobalID,
            firstLayer = message.texture,
            secondLayer = message.decal,
            thirdLayer = message.decal2
        };
        SendToSocket(msgConfirm);

        ResummonIfEquippedPet(wizard, item);
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_PETRENAMEREQUEST))]
    private void ReceivePetRenameRequest(WIZARD_12_PROTOCOL.MSG_PETRENAMEREQUEST message) {
        var wizard = GetActiveWizard();

        // The dye shop's pet name tab lists backpack and equipped pets alike.
        var pet = wizard.InventoryBehavior.GetItem(message.itemGlobalID)
            ?? wizard.EquipmentBehavior.GetItem(message.itemGlobalID);
        if (pet is null || !CoreObjectFactory.FindBehaviorInstance<ClientPetNameBehavior>(pet, out _)) {
            Logger.Warning("{Wizard} tried to rename item {ItemId}, which is not one of their pets.",
                Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), message.itemGlobalID));

            SendPetRenameDeny();

            return;
        }

        if (!WizardNameBank.IsValidPetName(message.petName)) {
            Logger.Warning("{Wizard} tried to rename pet {ItemId} with name keys {NameKeys}, which are not in the pet name tables.",
                Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), pet.m_globalID, message.petName));

            SendPetRenameDeny();

            return;
        }

        var renameCost = PriceModifiersConfig.GetPetRenameCost();
        if (renameCost > wizard.GameStats.m_currentGold) {
            SendPetRenameDeny();

            return;
        }

        if (!WizardItemCollection.ApplyPetName(pet, message.petName)) {
            Logger.Error("Name keys {NameKeys} could not be saved for pet {ItemId}, so the rename is refused.",
                Logger.Args(message.petName, pet.m_globalID));

            SendPetRenameDeny();

            return;
        }

        PetFactory.TrySetPetName(pet, message.petName);

        wizard.RemoveGold(renameCost);
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATEGOLD {
            Gold = wizard.GameStats.m_currentGold,
            MaxGold = wizard.GameStats.m_baseGoldPouch
        });

        // The client renames its own copy of the pet on success; the confirm carries no name.
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_PETRENAMECONFIRM { Failure = 0 });

        Logger.Debug("Pet {ItemId} renamed to {PetName} for {Gold} gold.",
            Logger.Args(pet.m_globalID, WizardNameBank.GetPetEnglishName(message.petName), renameCost));

        ResummonIfEquippedPet(wizard, pet);
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_DONESHOPPING))]
    private void ReceiveDoneShopping() {
        // A wizard has complete shopping and is leaving the shop.
        var wizard = GetActiveWizard();

        if (wizard.Zone.Contains("Phantom")) {
            return;
        }

        // Reenable player movement
        var enableMovementStateMsg = new GAME_5_PROTOCOL.MSG_ENTERSTATE() {
            GameObjectID = wizard.GameObjectID,
            State = 1685237158,
            Data = "",
            IgnoreIfCurrentStateIsOff = 0
        };
        SendToSocket(enableMovementStateMsg);

        var wizBangMsg = new GAME_5_PROTOCOL.MSG_WIZBANG() {
            GameObjectID = wizard.GameObjectID,
            WizBangID = (uint) WizBangs.None
        };
        ZoneBroadcast(wizBangMsg, false);
    }

    private void ProcessSuccessfulSale(Wizard wizard, ulong itemID, int goldValue) {
        wizard.AddGold(goldValue);

        // Inform the game client of the successful sale.
        var updateGoldMsg = new WIZARD_12_PROTOCOL.MSG_UPDATEGOLD {
            Gold = wizard.GameStats.m_currentGold,
            MaxGold = wizard.GameStats.m_baseGoldPouch
        };
        SendToSocket(updateGoldMsg);

        // Inform the game client of the successful sale.
        var removeItemMsg = new GAME_5_PROTOCOL.MSG_INVENTORYBEHAVIOR_REMOVEITEM {
            GlobalID = wizard.GameObjectID,
            ItemID = itemID
        };
        SendToSocket(removeItemMsg);
    }

    private void ProcessFailedSale() {
        var shopDenyMsg = new WIZARD_12_PROTOCOL.MSG_SHOPSELLCONFIRM {
            Failure = 1,
        };
        SendToSocket(shopDenyMsg);
    }

    private void SendPetRenameDeny()
        => SendToSocket(new WIZARD_12_PROTOCOL.MSG_PETRENAMECONFIRM { Failure = 1 });

    private void SendEquippedItemRefresh(Wizard wizard, WizClientObjectItem item, WizItemTemplate template) {
        var slot = ItemHelper.GetItemSlot(template);
        if (slot is null) {
            Logger.Error("Dyed item {ItemId} has no equipment slot, so other players do not see the new colors.", Logger.Args(item.m_globalID));

            return;
        }

        // Serialize the item with new colors for the local player's cache.
        if (!s_itemSerializer.Serialize(item, EquippedItemMask, out var localData)) {
            Logger.Error("Dyed item {ItemId} could not be serialized, so the client does not see the new colors.",
                Logger.Args(item.m_globalID));

            return;
        }

        SendToSocket(new GAME_5_PROTOCOL.MSG_EQUIPMENTBEHAVIOR_EQUIPITEM {
            GlobalID = wizard.GameObjectID,
            SlotName = slot.SlotType.ToString(),
            IsValid = 1,
            SerializedItem = localData
        });

        // Broadcast updated public appearance so other players see the new colors.
        var pubItem = ItemHelper.GetPublicItem(item);
        if (!s_itemSerializer.Serialize(pubItem, 1, out var pubData)) {
            Logger.Error("Dyed item {ItemId} could not be serialized, so other players do not see the new colors.",
                Logger.Args(item.m_globalID));

            return;
        }

        ZoneBroadcast(new GAME_5_PROTOCOL.MSG_EQUIPMENTBEHAVIOR_PUBLICEQUIPITEM {
            GlobalID = wizard.GameObjectID,
            SerializedInfo = pubData
        }, false);
    }

    private void ResummonIfEquippedPet(Wizard wizard, WizClientObjectItem item) {
        // A summoned pet carries its look and name from when it was summoned.
        if (wizard.EquipmentBehavior.GetEquippedPetId() == item.m_globalID) {
            TellOtherServices(new CHARACTER_103_PROTOCOL.MSG_RESUMMONPET { PetItemId = item.m_globalID });
        }
    }

    private static bool IsValidDye(WizClientObjectItem item, WizItemTemplate template, int texture, int decal, int decal2) {
        if (!IsDyeInRange(texture) || !IsDyeInRange(decal) || !IsDyeInRange(decal2)) {
            return false;
        }

        if (!PetFactory.IsPetTemplate(template.m_templateID)) {
            return true;
        }

        // A pet's colors are its template's own texture choices, so no dye beyond them is offered.
        return IsPetLayerDye(texture, item.m_primaryColor, template.m_numPrimaryColors)
            && IsPetLayerDye(decal, item.m_secondaryColor, template.m_numSecondaryColors)
            && IsPetLayerDye(decal2, item.m_pattern, template.m_numPatterns);
    }

    private static bool TryCreatePurchasedPet(Wizard wizard, WizItemTemplate template,
                                              WIZARD_12_PROTOCOL.MSG_SHOPBUYREQUEST message, out WizClientObjectItem pet) {
        pet = PetFactory.CreateHatchedPet(wizard.CharId, template.m_templateID);
        if (pet is null) {
            return false;
        }

        if (!IsValidDye(pet, template, message.texture, message.decal, message.decal2)) {
            Logger.Warning("Rejected dye {Texture}/{Decal}/{Decal2} for the purchase of pet template {TemplateId}",
                Logger.Args(message.texture, message.decal, message.decal2, template.m_templateID));

            return false;
        }

        pet.m_primaryColor = message.texture;
        pet.m_secondaryColor = message.decal;
        pet.m_pattern = message.decal2;

        // The name keys are zero when the client did not open the naming window, which keeps the factory default.
        if (message.petName == 0) {
            return true;
        }

        if (!WizardNameBank.IsValidPetName(message.petName) || !PetFactory.TrySetPetName(pet, message.petName)) {
            Logger.Warning("Rejected name keys {NameKeys} for the purchase of pet template {TemplateId}",
                Logger.Args(message.petName, template.m_templateID));

            return false;
        }

        return true;
    }

    private static bool IsDyeInRange(int dye) => dye is >= 0 and <= MaxDye;

    private static bool IsPetLayerDye(int dye, int currentDye, int templateColorCount)
        => dye == currentDye || (templateColorCount > 1 && dye < templateColorCount);

    private void SendShopDenyMessage() {
        var shopDenyMsg = new WIZARD_12_PROTOCOL.MSG_SHOPBUYCONFIRM {
            Failure = 1,
            WebFailure = 0,
            Credits = 0
        };
        SendToSocket(shopDenyMsg);
    }

    private void ProcessSuccessfulPurchase(Wizard playerWizard, WizClientObjectItem item, uint itemTemplateID, int goldCost,
                                           bool isPet) {
        var added = isPet ? playerWizard.AddPetToInventory(item) : playerWizard.AddItemToInventory(item);
        if (!added) {
            Logger.Warning("Could not add purchased item {TemplateId} to the inventory of character {CharId}.",
                Logger.Args(itemTemplateID, playerWizard.CharId));
            SendShopDenyMessage();

            return;
        }

        // Inform the game client that a new item has been added to the player's inventory.
        if (!ItemSync.SendAdded(SessionActor.ActorRef, playerWizard, item)) {
            playerWizard.RemoveItemFromInventory(item.m_globalID);
            WizardItemCollection.RemoveItem(playerWizard.CharId, item.m_globalID);
            SendShopDenyMessage();

            return;
        }

        playerWizard.RemoveGold(goldCost);

        // Inform the game client that the player has acquired a new item.
        var itemAcqMsg = new WIZARD2_53_PROTOCOL.MSG_ITEMACQUISITION {
            ItemGlobalID = item.m_globalID,
            ItemTemplateID = itemTemplateID,
            ItemLocation = 1,
        };
        SendToSocket(itemAcqMsg);

        // Inform the game client that the player's gold has been updated.
        var goldUpdateMsg = new WIZARD_12_PROTOCOL.MSG_UPDATEGOLD {
            Gold = playerWizard.GameStats.m_currentGold,
            MaxGold = playerWizard.GameStats.m_baseGoldPouch
        };
        SendToSocket(goldUpdateMsg);

        // Inform the game client that the purchase was successful.
        var shopConfirmMsg = new WIZARD_12_PROTOCOL.MSG_SHOPBUYCONFIRM();
        SendToSocket(shopConfirmMsg);
    }

    private void ProcessStackPurchase(Wizard wizard, WizItemTemplate template, uint templateId, int quantity) {
        // As many as the player asked for and can afford, each at the shop price.
        var unitCost = PriceModifiersConfig.GetShopBuyCost(template, 0, 0);
        var affordable = unitCost > 0 ? Math.Min(quantity, wizard.GameStats.m_currentGold / unitCost) : quantity;
        if (affordable <= 0) {
            SendShopDenyMessage();

            return;
        }

        var granted = template is ReagentItemTemplate
            ? LootGranter.GrantReagent(SessionActor.ActorRef, wizard, templateId, affordable)
            : LootGranter.GrantPetSnack(SessionActor.ActorRef, wizard, templateId, affordable);
        if (granted <= 0) {
            SendShopDenyMessage();

            return;
        }

        LootGranter.UpdateWizardGold(SessionActor.ActorRef, wizard, -(unitCost * granted));
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_SHOPBUYCONFIRM());
    }

    private void ProcessHousePurchase(Wizard wizard, WizItemTemplate template, uint templateId, bool paysWithCrowns) {
        var account = GetActiveAccount();
        var cost = paysWithCrowns ? (int) template.m_creditsCost : PriceModifiersConfig.GetShopBuyCost(template, 0, 0);
        var balance = paysWithCrowns ? account.Crowns : wizard.GameStats.m_currentGold;
        if (cost <= 0 || balance < cost) {
            SendHouseDenyMessage(account);

            return;
        }

        var grant = HouseDeeds.Issue(wizard, templateId);
        foreach (var created in grant.Created) {
            ItemSync.SendAdded(SessionActor.ActorRef, wizard, created);
        }

        // Issuing a house the character already holds creates only what is missing, so nothing was bought.
        var deed = grant.Created.FirstOrDefault(created => ItemHelper.GetTemplateId(created) == templateId);
        if (!grant.Succeeded || deed is null) {
            Logger.Warning("Character {CharId} could not buy house template {TemplateId}: {Failure}.",
                Logger.Args(wizard.CharId, templateId, grant.Succeeded ? "already held" : grant.Failure.ToString()));
            SendHouseDenyMessage(account);

            return;
        }

        ChargeHouse(wizard, account, cost, paysWithCrowns);

        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_ITEMACQUISITION {
            ItemGlobalID = deed.m_globalID,
            ItemTemplateID = templateId,
            ItemLocation = 1,
        });
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_SHOPBUYCONFIRM { Credits = account.Crowns });
    }

    private void ChargeHouse(Wizard wizard, Account account, int cost, bool paysWithCrowns) {
        if (!paysWithCrowns) {
            wizard.RemoveGold(cost);
            SendToSocket(new WIZARD_12_PROTOCOL.MSG_UPDATEGOLD {
                Gold = wizard.GameStats.m_currentGold,
                MaxGold = wizard.GameStats.m_baseGoldPouch
            });

            return;
        }

        if (!account.SetCrowns(account.Crowns - cost)) {
            Logger.Error("Could not store the Crowns of account {AccountId} after character {CharId} bought a house.",
                Logger.Args(account.AccountId, wizard.CharId));
        }

        SendToSocket(new WIZARD_12_PROTOCOL.MSG_CROWNBALANCE {
            Failure = 0,
            TotalCrowns = account.Crowns,
            CharacterID = wizard.GameObjectID,
            CacheBalanceForCSSegmentation = 1
        });
    }

    private void SendHouseDenyMessage(Account account) {
        // The client takes the confirm's Credits as the Crowns balance while the player pays with Crowns.
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_SHOPBUYCONFIRM { Failure = 1, Credits = account.Crowns });
    }

    private static int CountHeldDeeds(Wizard wizard)
        => wizard.InventoryBehavior.Items.Concat(wizard.EquipmentBehavior?.EquippedItems ?? [])
            .Count(item => HouseTemplates.TryGet(ItemHelper.GetTemplateId(item), out var held) && !held.IsStructure);

    private void HandleIllegalPurchaseAttempt(uint itemTemplateID, ulong interactedObjectGID) {
        var account = GetActiveAccount();
        SendShopDenyMessage();

        var infractionText = $"Player tried to purchase item {itemTemplateID} from NPC {interactedObjectGID} that is not in its inventory!";
        account.AddInfraction(WizardData.Models.Misc.InfractionType.SuspiciousBehavior, infractionText);

        Logger.Warning("A player tried to buy item {TemplateId} from NPC {NpcId}, which does not sell it. "
            + "This is recorded as suspicious behavior.",
            Logger.Args(itemTemplateID, interactedObjectGID));
    }

    private static int CalculateItemSellValue(WizItemTemplate template) {
        var goldValue = (int) Math.Ceiling(template.m_baseCost * SELL_MODIFIER);
        if (template.m_numPrimaryColors != 1 && template.m_numSecondaryColors != 0) {
            goldValue = (int) Math.Ceiling(goldValue * DYED_ITEM_COST_MULTIPLIER) + 1;
        }

        return goldValue;
    }

}
