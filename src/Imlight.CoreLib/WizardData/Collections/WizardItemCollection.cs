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
using System.Collections.Generic;
using System.Linq;
using Raven.Client.Documents;
using Raven.Client.Documents.Operations;
using Raven.Client.Exceptions;
using Raven.Client.Documents.Session;
using Imlight.Common;
using Imlight.CoreLib.Game.Pet;
using Imlight.CoreLib.Game.Rentals;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Databases;
using Imlight.CoreLib.WizardData.Models.Player;
using Imcodec.ObjectProperty.TypeCache;

namespace Imlight.CoreLib.WizardData.Collections;

public static class WizardItemCollection {

    public const string CollectionName = "WizardItems";
    private static readonly IDocumentStore s_store;

    static WizardItemCollection() {
        s_store = PlayerDatabase.Instance.Store;
    }

    /// <summary>
    /// Adds an item to the WorldItem collection for a specific player.
    /// </summary>
    /// <param name="playerId">The ID of the player.</param>
    /// <param name="item">The item to be added.</param>
    public static bool AddItem(WizClientObjectItem item) {
        using var session = s_store.OpenSession();

        // Return false if this item already exists.
        if (session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .Any(x => x.m_characterId == item.m_characterId && x.m_globalID == item.m_globalID)) {
            return false;
        }

        // Add the item to the items collection.
        session.Store(item);

        // Set the collection name in the metadata.
        var metadata = session.Advanced.GetMetadataFor(item);
        metadata[Raven.Client.Constants.Documents.Metadata.Collection] = CollectionName;

        // We're also going to add this item to the character's item list.
        // We don't want to query for the character because it will run the constructor again and we don't want that.
        // Instead, we're going to use a patch request to add the item id to the character's item list.
        var patchRequest = new PatchByQueryOperation(
            $"from Characters where CharId = '{item.m_characterId}'" +
            $"update {{ this.{nameof(Wizard.InventoryBehavior.InventoryItemIds)}.Add('{item.m_globalID}'); }}");
        s_store.Operations.Send(patchRequest);

        session.SaveChanges();

        return true;
    }

    /// <summary>
    /// Adds items to the WorldItem collection for a specific player.
    /// Note that this method does not add the items to the character's item list.
    /// It is intended to be called from the character creation process, meaning that the character's item list will be serialized
    /// and saved to the database once it is added to an account.
    /// </summary>
    /// <param name="playerId">The ID of the player.</param>
    /// <param name="items">The items to be added.</param>
    public static bool AddDefaultItems(IEnumerable<WizClientObjectItem> items) {
        using var session = s_store.OpenSession();

        // Add the items to the items collection.
        foreach (var item in items) {
            session.Store(item);

            // Set the collection name in the metadata.
            var metadata = session.Advanced.GetMetadataFor(item);
            metadata[Raven.Client.Constants.Documents.Metadata.Collection] = CollectionName;
        }

        // Save the changes.
        session.SaveChanges();

        return true;
    }

    /// <summary>
    /// Removes an item from the WorldItem collection for a specific player.
    /// </summary>
    /// <param name="playerId">The ID of the player.</param>
    /// <param name="item">The item to be removed.</param>
    /// <returns>True if the item was successfully removed, false otherwise.</returns>
    public static bool RemoveItem(WizClientObjectItem item) {
        using var session = s_store.OpenSession();

        // Get the item from the items collection.
        var associatedItem = session
            .Query<WizClientObjectItem>(collectionName: CollectionName)
            .FirstOrDefault(x => x.m_characterId == item.m_characterId && x.m_globalID == item.m_globalID);

        // If the item was not found, return false.
        if (associatedItem is null) {
            return false;
        }

        // Delete the item from the items collection.
        session.Delete(associatedItem);

        // We're also going to add this item to the character's item list.
        // We don't want to query for the character because it will run the constructor again and we don't want that.
        // Instead, we're going to use a patch request to add the item id to the character's item list.
        var patchRequest = new PatchByQueryOperation(
            $"from Characters where CharId = '{item.m_characterId}'" +
            $"update {{ this.{nameof(Wizard.InventoryBehavior.InventoryItemIds)}.Remove('{item.m_globalID}'); }}");

        session.SaveChanges();

        return true;
    }

    /// <summary>
    /// Retrieves an item from the WorldItem collection.
    /// </summary>
    /// <param name="charId">The ID of the player.</param>
    /// <param name="itemId">The ID of the item to retrieve.</param>
    /// <returns>The item if found, null otherwise.</returns>
    public static WizClientObjectItem GetItem(ulong charId, ulong itemId) {
        using var session = s_store.OpenSession();
        return session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .FirstOrDefault(x => x.m_characterId == charId && x.m_globalID == itemId);
    }

    /// <summary>
    /// Removes an item from the WorldItem collection.
    /// </summary>
    /// <param name="charId">The ID of the player.</param>
    /// <param name="itemId">The ID of the item to remove.</param>
    /// <returns>True if the item was successfully removed, false otherwise.</returns>
    public static bool RemoveItem(ulong charId, ulong itemId) {
        using var session = s_store.OpenSession();

        // Get the item from the items collection, waiting for the index so a just-stored item is found too.
        var associatedItem = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .Customize(query => query.WaitForNonStaleResults())
            .FirstOrDefault(x => x.m_characterId == charId && x.m_globalID == itemId);

        // If the item was not found, return false.
        if (associatedItem is null) {
            return false;
        }

        // Delete the item from the items collection.
        session.Delete(associatedItem);

        // We're also going to add this item to the character's item list.
        // We don't want to query for the character because it will run the constructor again and we don't want that.
        // Instead, we're going to use a patch request to add the item id to the character's item list.
        var patchRequest = new PatchByQueryOperation(
            $"from Characters where CharId = '{charId}'" +
            $"update {{ this.{nameof(Wizard.InventoryBehavior.InventoryItemIds)}.Remove('{itemId}'); }}");

        session.SaveChanges();

        return true;
    }

    /// <summary>
    /// Loads the stored document of an item that is not in the character's backpack, such as one placed in a house or
    /// put in an attic.
    /// </summary>
    /// <param name="charId">The ID of the player who owns the item.</param>
    /// <param name="itemId">The global id of the item.</param>
    /// <returns>The item, or <c>null</c> when no such document is stored.</returns>
    internal static WizClientObjectItem Load(ulong charId, ulong itemId) {
        using var session = s_store.OpenSession();

        return session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .Customize(query => query.WaitForNonStaleResults())
            .FirstOrDefault(x => x.m_characterId == charId && x.m_globalID == itemId);
    }

    /// <summary>
    /// Writes a character's backpack as it is in memory through a session the caller saves, so a change to the backpack
    /// commits together with the caller's other changes.
    /// </summary>
    /// <param name="session">The open session of the caller.</param>
    /// <param name="storedOwner">The stored character the session loaded.</param>
    /// <param name="owner">The character whose backpack is written.</param>
    /// <param name="addedItem">An item that entered the backpack and has no document yet, or <c>null</c>.</param>
    internal static void StoreBackpackInSession(IDocumentSession session, Wizard storedOwner, Wizard owner, WizClientObjectItem addedItem) {
        storedOwner.InventoryBehavior = owner.InventoryBehavior;
        if (addedItem is not null) {
            StoreInSession(session, addedItem);
        }
    }

    /// <summary>
    /// Writes a container document (a house or an attic) together with its owner's backpack in one transaction, so an
    /// item that moves between them is either in the container or in the backpack, never lost and never in both.
    /// </summary>
    /// <typeparam name="TContainer">The container's document type.</typeparam>
    /// <param name="containerId">The id of the container's document.</param>
    /// <param name="owner">The owner, whose backpack is written as it is in memory.</param>
    /// <param name="copyChanging">Copies the container's changing parts onto the stored document.</param>
    /// <param name="addedItem">An item that entered the backpack and has no document yet, or <c>null</c>.</param>
    /// <param name="deletedItemId">An item that left the game in this change and whose document is deleted with it, or 0.</param>
    /// <returns><c>true</c> when both are stored; <c>false</c> when neither changed.</returns>
    internal static bool SaveContainerWithBackpack<TContainer>(string containerId, Wizard owner, Action<TContainer> copyChanging, WizClientObjectItem addedItem,
                                                               ulong deletedItemId = 0)
        where TContainer : class {
        try {
            return WizardCollection.UpdateCharacterWithSession(owner.CharId, (session, storedOwner) => {
                var stored = session.Load<TContainer>(containerId);
                if (stored is null) {
                    return false;
                }

                copyChanging(stored);
                StoreBackpackInSession(session, storedOwner, owner, addedItem);
                if (deletedItemId != 0) {
                    DeleteInSession(session, owner.CharId, deletedItemId);
                }

                return true;
            });
        } catch (Exception ex) {
            Logger.Error("Failed to save {ContainerId} with the backpack of character {CharId}: {Reason}",
                Logger.Args(containerId, owner.CharId, ex.Message));

            return false;
        }
    }

    /// <summary>
    /// Stores a new item through a session the caller saves, so the item commits together with the caller's
    /// other changes. Unlike <see cref="AddItem"/> it does not touch the character document.
    /// </summary>
    /// <param name="session">The open session of the caller.</param>
    /// <param name="item">The item to store.</param>
    internal static void StoreInSession(IDocumentSession session, WizClientObjectItem item) {
        session.Store(item);
        var metadata = session.Advanced.GetMetadataFor(item);
        metadata[Raven.Client.Constants.Documents.Metadata.Collection] = CollectionName;
    }

    /// <summary>
    /// Deletes a stored item through a session the caller saves, so the deletion commits together with the
    /// caller's other changes. Unlike <see cref="RemoveItem(ulong, ulong)"/> it does not touch the character document.
    /// </summary>
    /// <param name="session">The open session of the caller.</param>
    /// <param name="charId">The ID of the player.</param>
    /// <param name="itemId">The ID of the item to delete.</param>
    /// <returns>True if the stored item was found and marked for deletion, false otherwise.</returns>
    internal static bool DeleteInSession(IDocumentSession session, ulong charId, ulong itemId) {
        var storedItem = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .Customize(query => query.WaitForNonStaleResults())
            .FirstOrDefault(x => x.m_characterId == charId && x.m_globalID == itemId);
        if (storedItem is null) {
            return false;
        }

        session.Delete(storedItem);

        return true;
    }

    /// <summary>
    /// Applies the primary dye color to a WizClientObjectItem.
    /// </summary>
    /// <param name="item">The WizClientObjectItem to apply the dye to.</param>
    /// <param name="primaryColor">The primary dye color to apply.</param>
    /// <returns>True if the dye was successfully applied, false otherwise.</returns>
    public static bool ApplyPrimaryDye(WizClientObjectItem item, int primaryColor) {
        using var session = s_store.OpenSession();

        // Get the item from the items collection.
        var associatedItem = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .FirstOrDefault(x => x.m_globalID == item.m_globalID && x.m_characterId == item.m_characterId);

        // If the item was not found, return false.
        if (associatedItem is null) {
            return false;
        }

        // Apply the primary dye to the item.
        associatedItem.m_primaryColor = primaryColor;

        // Save the changes.
        session.SaveChanges();

        return true;
    }

    /// <summary>
    /// Applies the secondary dye to a WizClientObjectItem.
    /// </summary>
    /// <param name="item">The WizClientObjectItem to apply the secondary dye to.</param>
    /// <param name="secondaryColor">The secondary color to apply.</param>
    /// <returns>True if the secondary dye was successfully applied, false otherwise.</returns>
    public static bool ApplySecondaryDye(WizClientObjectItem item, int secondaryColor) {
        using var session = s_store.OpenSession();

        // Get the item from the items collection.
        var associatedItem = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .FirstOrDefault(x => x.m_globalID == item.m_globalID && x.m_characterId == item.m_characterId);

        // If the item was not found, return false.
        if (associatedItem is null) {
            return false;
        }

        // Apply the secondary dye to the item.
        associatedItem.m_secondaryColor = secondaryColor;

        // Save the changes.
        session.SaveChanges();

        return true;
    }

    /// <summary>
    /// Applies the specified dye colors and pattern to the given WizClientObjectItem.
    /// </summary>
    /// <param name="item">The WizClientObjectItem to apply the dye to.</param>
    /// <param name="texture">The primary color texture to apply.</param>
    /// <param name="decal">The secondary color decal to apply.</param>
    /// <param name="decal2">The pattern decal to apply.</param>
    /// <returns>True if the dye was successfully applied, false otherwise.</returns>
    public static bool ApplyAllDye(WizClientObjectItem item, int texture, int decal, int decal2) {
        using var session = s_store.OpenSession();

        // Get the item from the items collection.
        var associatedItem = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .FirstOrDefault(x => x.m_globalID == item.m_globalID && x.m_characterId == item.m_characterId);

        // If the item was not found, return false.
        if (associatedItem is null) {
            return false;
        }

        // Apply the primary and secondary dye to the item.
        associatedItem.m_primaryColor = texture;
        associatedItem.m_secondaryColor = decal;
        associatedItem.m_pattern = decal2;

        // Save the changes.
        session.SaveChanges();

        return true;
    }

    /// <summary>
    /// Saves the pet item behavior of a pet onto its stored item: level, XP, happiness, stats, genes,
    /// expressed talents and ratings.
    /// </summary>
    /// <param name="pet">The pet item, carrying the behavior to store.</param>
    /// <returns>True if the pet was found and saved, false otherwise.</returns>
    public static bool SavePetBehavior(WizClientObjectItem pet) {
        if (!CoreObjectFactory.FindBehaviorInstance<ClientPetItemBehavior>(pet, out var behavior)) {
            return false;
        }

        using var session = s_store.OpenSession();

        // Waits for the index so a pet stored a moment ago is found too.
        var associatedItem = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .Customize(query => query.WaitForNonStaleResults())
            .FirstOrDefault(x => x.m_globalID == pet.m_globalID && x.m_characterId == pet.m_characterId);
        if (!TryReplacePetBehavior(associatedItem, behavior)) {
            return false;
        }

        session.SaveChanges();

        return true;
    }

    /// <summary>
    /// Saves the pet item behaviors of several pets of one character in a single session.
    /// </summary>
    /// <param name="charId">The owner's character id.</param>
    /// <param name="pets">The pet items, carrying the behaviors to store.</param>
    /// <returns>The number of pets that were found and saved.</returns>
    public static int SavePetBehaviors(ulong charId, IReadOnlyCollection<WizClientObjectItem> pets) {
        using var session = s_store.OpenSession();

        // Waits for the index so pets stored a moment ago are found too.
        var storedItems = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .Customize(query => query.WaitForNonStaleResults())
            .Where(x => x.m_characterId == charId)
            .ToList();
        var storedByGlobalId = new Dictionary<ulong, WizClientObjectItem>();
        foreach (var storedItem in storedItems) {
            storedByGlobalId.TryAdd(storedItem.m_globalID.Full, storedItem);
        }

        var saved = 0;
        foreach (var pet in pets) {
            if (!CoreObjectFactory.FindBehaviorInstance<ClientPetItemBehavior>(pet, out var behavior)
                || !storedByGlobalId.TryGetValue(pet.m_globalID.Full, out var associatedItem)
                || !TryReplacePetBehavior(associatedItem, behavior)) {
                continue;
            }

            saved++;
        }

        if (saved > 0) {
            session.SaveChanges();
        }

        return saved;
    }

    /// <summary>
    /// Saves the creatures of a Monstrodome onto its stored item, so they stay with it when it is picked up.
    /// </summary>
    /// <param name="charId">The owner's character id.</param>
    /// <param name="itemGid">The Monstrodome item's global id.</param>
    /// <param name="mobList">The creature templates in the arena.</param>
    /// <returns>True if the item was found and saved, false otherwise.</returns>
    public static bool SaveMonsterArena(ulong charId, ulong itemGid, List<uint> mobList)
        => UpdateInactiveBehavior<MonsterArenaBehavior>(charId, itemGid, arena => arena.m_mobList = [.. mobList]);

    /// <summary>
    /// Saves the seeds in a gardening shed onto its stored item.
    /// </summary>
    /// <returns><c>false</c> when the item is not a shed of the character's.</returns>
    public static bool SaveGardeningShed(ulong charId, ulong itemGid, List<uint> seeds)
        => UpdateInactiveBehavior<GardeningShedBehavior>(charId, itemGid, shed => shed.m_seedList = [.. seeds]);

    // Changes a behavior kept on a stored item (a Monstrodome's creatures, a shed's seeds) and saves it.
    private static bool UpdateInactiveBehavior<T>(ulong charId, ulong itemGid, Action<T> change) where T : class {
        using var session = s_store.OpenSession();
        var associatedItem = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .Customize(query => query.WaitForNonStaleResults())
            .FirstOrDefault(x => x.m_globalID == itemGid && x.m_characterId == charId);
        var behavior = associatedItem?.m_inactiveBehaviors?.OfType<T>().FirstOrDefault();
        if (behavior is null) {
            return false;
        }

        change(behavior);
        session.SaveChanges();

        return true;
    }

    private static bool TryReplacePetBehavior(WizClientObjectItem stored, ClientPetItemBehavior behavior) {
        var index = stored?.m_inactiveBehaviors?.FindIndex(existing => existing is ClientPetItemBehavior) ?? -1;
        if (index < 0) {
            return false;
        }

        stored.m_inactiveBehaviors[index] = behavior;

        return true;
    }

    /// <summary>
    /// Saves new packed name keys onto a stored pet item.
    /// </summary>
    /// <param name="item">The pet item to rename.</param>
    /// <param name="nameKeys">The packed name keys.</param>
    /// <returns>True if the pet was found and saved, false otherwise.</returns>
    public static bool ApplyPetName(WizClientObjectItem item, uint nameKeys) {
        using var session = s_store.OpenSession();

        var associatedItem = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .FirstOrDefault(x => x.m_globalID == item.m_globalID && x.m_characterId == item.m_characterId);
        if (associatedItem is null || !PetFactory.TrySetPetName(associatedItem, nameKeys)) {
            return false;
        }

        session.SaveChanges();

        return true;
    }

    /// <summary>
    /// Saves the expiry of a started rental onto its stored item.
    /// </summary>
    /// <param name="item">The rental item.</param>
    /// <param name="expireTime">The absolute expiry, in Unix seconds.</param>
    /// <returns>True if the item was found and saved, false otherwise.</returns>
    public static bool SetRentalExpireTime(WizClientObjectItem item, uint expireTime) {
        try {
            using var session = s_store.OpenSession();

            // A freshly granted item is often equipped within seconds, so wait for the index to catch up.
            var associatedItem = session.Query<WizClientObjectItem>(collectionName: CollectionName)
                .Customize(query => query.WaitForNonStaleResults())
                .FirstOrDefault(x => x.m_globalID == item.m_globalID && x.m_characterId == item.m_characterId);
            if (associatedItem is null || !RentalItems.TryGetBehavior(associatedItem, out var behavior)) {
                Logger.Error("Failed to persist rental expiry of item {0}: the stored item or its rental behavior was not found.",
                    Logger.Args(item.m_globalID.Full));

                return false;
            }

            behavior.m_expireTime = expireTime;
            session.SaveChanges();

            return true;
        } catch (Exception ex) when (ex is TimeoutException or RavenException) {
            Logger.Error("Failed to persist rental expiry of item {0}: {1}", Logger.Args(item.m_globalID.Full, ex.Message));

            return false;
        }

    }

    /// <summary>
    /// Saves the lot a stored deed item points at.
    /// </summary>
    /// <param name="item">The deed item.</param>
    /// <param name="lotGid">The lot of the house the deed opens.</param>
    /// <returns>True if the deed was found and saved, false otherwise.</returns>
    public static bool ApplyDeedLot(WizClientObjectItem item, ulong lotGid) {
        using var session = s_store.OpenSession();

        var associatedItem = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .Customize(query => query.WaitForNonStaleResults())
            .FirstOrDefault(x => x.m_globalID == item.m_globalID && x.m_characterId == item.m_characterId);
        if (associatedItem is null
            || !CoreObjectFactory.FindBehaviorInstance<DeedBehavior>(associatedItem, out var deedBehavior)) {
            return false;
        }

        deedBehavior.m_lotInstanceGID = lotGid;
        session.SaveChanges();

        return true;
    }

    /// <summary>
    /// Adds an item to the deck with the specified deck ID and spell template ID.
    /// </summary>
    /// <param name="deckId">The ID of the deck.</param>
    /// <param name="spellTemplateId">The ID of the spell template.</param>
    /// <returns>True if the item was successfully added to the deck, false otherwise.</returns>
    public static bool AddSpellToDeck(ulong deckId, uint spellTemplateId) {
        using var session = s_store.OpenSession();

        // Get the deck from the items collection.
        var associatedDeck = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .FirstOrDefault(x => x.m_globalID == deckId);

        // If the deck was not found, return false.
        if (associatedDeck is null) {
            return false;
        }

        // Search through the item behaviors to find the deck behavior.
        if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(associatedDeck, out var deckBehavior)) {
            Logger.Error("Item {DeckId} is not a deck, so its spells were not saved.",
                Logger.Args(associatedDeck.m_globalID));

            return false;
        }

        // Add the spell to the deck.
        var spellList = deckBehavior.m_spellList ?? new List<SpellData>();
        var spellDeckData = spellList.Find(x => x.m_templateID == spellTemplateId);
        if (spellDeckData is null) {
            // It may not be included yet. We'll add another entry.
            var newSpellDeckData = new SpellData {
                m_templateID = spellTemplateId,
                m_quantity = 1
            };
            spellList.Add(newSpellDeckData);
        }
        else {
            // Otherwise, we'll just increment the quantity.
            spellDeckData.m_quantity++;
        }

        // Save the changes.
        deckBehavior.m_spellList = spellList;
        session.SaveChanges();

        return true;
    }

    /// <summary>
    /// Removes a spell from a deck.
    /// </summary>
    /// <param name="deckId">The ID of the deck.</param>
    /// <param name="spellTemplateId">The ID of the spell template to remove.</param>
    public static void RemoveSpellFromDeck(ulong deckId, uint spellTemplateId) {
        using var session = s_store.OpenSession();

        // Get the deck from the items collection.
        var associatedDeck = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .FirstOrDefault(x => x.m_globalID == deckId);

        // If the deck was not found, return false.
        if (associatedDeck is null) {
            return;
        }

        // Search through the item behaviors to find the deck behavior.
        if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(associatedDeck, out var deckBehavior)) {
            Logger.Error("Item {DeckId} is not a deck, so its spells were not saved.", Logger.Args(associatedDeck.m_globalID));
            return;
        }

        // Remove the spell from the deck.
        var spellList = deckBehavior.m_spellList ?? new List<SpellData>();
        var spellDeckData = spellList.Find(x => x.m_templateID == spellTemplateId);
        if (spellDeckData is null) {
            return;
        }

        if (spellDeckData.m_quantity > 1) {
            spellDeckData.m_quantity--;
        }
        else {
            spellList.Remove(spellDeckData);
        }

        // Save the changes.
        deckBehavior.m_spellList = spellList;
        session.SaveChanges();
    }

    /// <summary>
    /// Stores the archmastery school a player picked for a deck.
    /// </summary>
    /// <param name="deckId">The ID of the deck.</param>
    /// <param name="school">The school hash.</param>
    public static void SetDeckArchmasterySchool(ulong deckId, uint school) {
        using var session = s_store.OpenSession();

        var associatedDeck = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .FirstOrDefault(x => x.m_globalID == deckId);
        if (associatedDeck is null || !CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(associatedDeck, out var deckBehavior)) {
            return;
        }

        deckBehavior.m_archmasterySchool = school;
        session.SaveChanges();
    }

    /// <summary>
    /// Tries to retrieve the entire inventory of a player.
    /// </summary>
    /// <param name="playerId">The ID of the player.</param>
    /// <param name="WorldItem">The list of WizClientObjectItem representing the player's WorldItem.</param>
    /// <returns>True if the inventory was successfully retrieved, false otherwise.</returns>
    public static bool TryGetWizardInventory(ulong playerId, out List<WizClientObjectItem> inventory) {
        using var session = s_store.OpenSession();

        // Get the items from the items collection.
        var items = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .Where(x => x.m_characterId == playerId)
            .ToList();

        // If no items were found, set the WorldItem to null and return false.
        if (items.Count == 0) {
            inventory = null;
            return false;
        }

        // Set the WorldItem to the retrieved items.
        inventory = [.. items];
        
        return true;
    }

    /// <summary>
    /// Tries to delete the entire inventory of a player.
    /// </summary>
    /// <param name="playerID">The ID of the player.</param>
    /// <returns>True if the player's items were deleted, false if the player had no items to delete.</returns>
    public static bool DeleteInventory(ulong playerID) {
        using var session = s_store.OpenSession();

        // Get the items from the items collection.
        var items = session.Query<WizClientObjectItem>(collectionName: CollectionName)
            .Where(x => x.m_characterId == playerID)
            .ToList();

        // If no items were found, return false.
        if (items.Count == 0) {
            return false;
        }

        // Delete the items from the items collection.
        foreach (var item in items) {
            session.Delete(item);
        }

        // Save the changes.
        session.SaveChanges();

        return true;
    }
    
}
