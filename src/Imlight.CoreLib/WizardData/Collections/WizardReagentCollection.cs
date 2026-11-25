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

using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.WizardData.Databases;
using Raven.Client.Documents;
using System.Collections.Generic;
using System.Linq;

namespace Imlight.CoreLib.WizardData.Collections;

internal sealed class WizardReagentCollection {

    public const string CollectionName = "WizardReagents";
    private static readonly IDocumentStore s_store;

    static WizardReagentCollection() {
        s_store = PlayerDatabase.Instance.Store;
    }

    /// <summary>
    /// Adds a reagent to reagent collection. Assumes that the caller has already
    /// added this particular reagent to the player's inventory.
    /// </summary>
    /// <param name="reagentItem">The reagent to add.</param>
    public static void AddReagent(ClientReagentItem reagentItem) {
        using var session = s_store.OpenSession();

        // Check if the player already has this reagent. If so, increase the quantity.
        // Waits for the index, so a reagent stored a moment ago is found too.
        var existingReagent = session.Query<ClientReagentItem>(collectionName: CollectionName)
            .Customize(query => query.WaitForNonStaleResults())
            .FirstOrDefault(x => x.m_characterId == reagentItem.m_characterId
                              && x.m_templateID == reagentItem.m_templateID);
        if (existingReagent != null) {
            existingReagent.m_quantity += reagentItem.m_quantity;
            session.SaveChanges();

            return;
        }

        // Otherwise, add the reagent to the collection.
        session.Store(reagentItem);
        var metaData = session.Advanced.GetMetadataFor(reagentItem);
        metaData[Raven.Client.Constants.Documents.Metadata.Collection] = CollectionName;


        session.SaveChanges();
    }

    /// <summary>
    /// Removes a reagent from the reagent collection. Assumes that the caller has already
    /// removed this particular reagent from the player's inventory.
    /// </summary>
    /// <param name="reagentItem">The reagent to remove.</param>
    public static void RemoveReagent(ClientReagentItem reagentItem) {
        using var session = s_store.OpenSession();

        // Check if the player has this reagent. If so, decrease the quantity.
        var existingReagent = session.Query<ClientReagentItem>(collectionName: CollectionName)
            .FirstOrDefault(x => x.m_characterId == reagentItem.m_characterId
                              && x.m_templateID == reagentItem.m_templateID);
        if (existingReagent is null) {
            return;
        }

        existingReagent.m_quantity -= reagentItem.m_quantity;

        if (existingReagent.m_quantity <= 0) {
            session.Delete(existingReagent);
        }

        session.SaveChanges();
    }

    /// <summary>
    /// Saves a reagent stack as the player's reagent bag holds it: its stored quantity becomes the stack's, or it is
    /// stored if it is not yet. One save however many units were added to the stack.
    /// </summary>
    /// <param name="reagent">The player's reagent stack.</param>
    public static void SaveReagentStack(ClientReagentItem reagent) {
        using var session = s_store.OpenSession();

        // Waits for the index, so a stack stored a moment ago is found too.
        var stored = session.Query<ClientReagentItem>(collectionName: CollectionName)
            .Customize(query => query.WaitForNonStaleResults())
            .FirstOrDefault(x => x.m_characterId == reagent.m_characterId && x.m_templateID == reagent.m_templateID);
        if (stored is not null) {
            stored.m_quantity = reagent.m_quantity;
        } else {
            session.Store(reagent);
            session.Advanced.GetMetadataFor(reagent)[Raven.Client.Constants.Documents.Metadata.Collection] = CollectionName;
        }

        session.SaveChanges();
    }

    /// <summary>
    /// Updates a reagent in the WizardReagent collection for a specific player.
    /// </summary>
    /// <param name="reagent">The updated reagent to be saved.</param>
    /// <returns>True if the reagent was successfully updated, false otherwise.</returns>
    public static bool UpdateReagent(ClientReagentItem reagent) {
        using var session = s_store.OpenSession();

        // Get the reagent from the reagents collection.
        var associatedReagent = session
            .Query<ClientReagentItem>(collectionName: CollectionName)
            .FirstOrDefault(x => x.m_characterId == reagent.m_characterId && x.m_globalID == reagent.m_globalID);

        // If the reagent was not found, return false.
        if (associatedReagent == null) {
            return false;
        }

        // Update the reagent in the reagents collection.
        associatedReagent.m_quantity = reagent.m_quantity;

        session.SaveChanges();
        return true;
    }

    /// <summary>
    /// Tries to retrieve the entire reagent bag of a player.
    /// </summary>
    /// <param name="charId">The ID of the player.</param>
    /// <param name="reagentBag">The list of ClientReagentItem representing the player's reagents.</param>
    /// <returns>True if the reagent bag was successfully retrieved, false otherwise.</returns>
    public static bool TryGetWizardReagentBag(ulong charId, out List<ClientReagentItem> reagentBag) {
        using var session = s_store.OpenSession();

        var reagents = session.Query<ClientReagentItem>(collectionName: CollectionName)
            .Where(x => x.m_characterId == charId)
            .ToList();

        if (reagents.Count == 0) {
            reagentBag = null;
            return false;
        }

        reagentBag = [.. reagents];
        return true;
    }

    /// <summary>
    /// Removes all reagents from the reagent collection for a given character.
    /// </summary>
    /// <param name="charId">The character ID.</param>
    public static void DeleteReagentBag(ulong charId) {
        using var session = s_store.OpenSession();

        var reagents = session.Query<ClientReagentItem>(collectionName: CollectionName)
            .Where(x => x.m_characterId == charId)
            .ToList();

        foreach (var reagent in reagents) {
            session.Delete(reagent);
        }

        session.SaveChanges();
    }

}
