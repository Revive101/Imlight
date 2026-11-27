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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Imcodec.Math;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Databases;
using Imlight.CoreLib.WizardData.Models.Player;
using Raven.Client.Documents;
using Raven.Client.Exceptions;
using Raven.Client.Documents.Linq;
using Raven.Client.Documents.Session;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Game.Pet;

namespace Imlight.CoreLib.WizardData.Collections;

public static class WizardCollection {

    public const string CollectionName = "Wizards";
    private static readonly IDocumentStore s_store;

    private const int WriteLaneCount = 1 << 8; // 256 lanes
    private const ulong WriteLaneMask = WriteLaneCount - 1;
    private static readonly object[] s_writeLanes =
        Enumerable.Range(0, WriteLaneCount)
            .Select(_ => new object())
            .ToArray();

    // Tracks the write lane held by the current thread.
    // Prevents acquiring a different Wizard lane while one is already held.
    [ThreadStatic]
    private static int? s_heldWriteLane;
    internal static bool HoldsWriteLane => s_heldWriteLane.HasValue;

    private static readonly TimeSpan s_nonStaleWaitTimeout
        = TimeSpan.FromSeconds(ConfigurationManager.Settings["Database.DatabaseWaitForNonStaleResultsTimeout"].AsByte(5));

    private static readonly TimeSpan s_loginNonStaleWaitTimeout
        = s_nonStaleWaitTimeout < TimeSpan.FromSeconds(1) ? s_nonStaleWaitTimeout : TimeSpan.FromSeconds(1);

    private static readonly ConcurrentDictionary<ulong, string> s_documentIdByCharId = new();

    static WizardCollection()
        => s_store = PlayerDatabase.Instance.Store;

    private static T WithWriteLane<T>(ulong charId, Func<T> write) {
        var laneIndex = (int) (charId & WriteLaneMask);
        if (s_heldWriteLane is { } heldLane && heldLane != laneIndex)
            throw new InvalidOperationException($"Cannot acquire wizard lane {laneIndex} while holding wizard lane {heldLane}.");

        var writeLane = s_writeLanes[laneIndex];

        lock (writeLane) {
            var previousLane = s_heldWriteLane;
            s_heldWriteLane = laneIndex;

            try {
                return write();
            }
            finally {
                s_heldWriteLane = previousLane;
            }
        }
    }

    private static bool UpdateCharacter(ulong charId, Action<Wizard> update)
        => UpdateCharacterWithSession(charId, (_, existingCharacter) => {
            update(existingCharacter);
            return true;
        });

    /// <summary>
    /// Runs <paramref name="work"/> against the stored character in a single session, so any other
    /// document the callback stores or deletes commits together with the character.
    /// </summary>
    /// <param name="charId">The character to load.</param>
    /// <param name="work">
    /// Receives the open session and the loaded character; returns <c>true</c> to save the session.
    /// </param>
    /// <returns><c>false</c> when the character is missing or <paramref name="work"/> returned <c>false</c>.</returns>
    internal static bool UpdateCharacterWithSession(ulong charId, Func<IDocumentSession, Wizard, bool> work) {
        return WithWriteLane(charId, () => {
            using var session = s_store.OpenSession();
            var existingCharacter = LoadCharacterByDocumentId(session, charId)
                ?? GetCharacterByCharId(session, charId);
            if (existingCharacter is null) {
                return false;
            }

            if (!work(session, existingCharacter)) {
                return false;
            }

            session.SaveChanges();
            return true;
        });
    }

    /// <summary>
    /// Creates a character in the database.
    /// </summary>
    /// <param name="character"></param>
    public static bool AddCharacter(Wizard character) {
        return WithWriteLane(character.CharId, () => {
            using var session = s_store.OpenSession();

            // Return false if the character already exists in the database.
            var existingCharacter = GetCharacterByCharId(session, character.CharId);
            if (existingCharacter is not null) {
                return false;
            }

            session.Store(character);
            var metadata = session.Advanced.GetMetadataFor(character);
            metadata[Raven.Client.Constants.Documents.Metadata.Collection] = CollectionName;

            session.SaveChanges();
            s_documentIdByCharId[character.CharId] = session.Advanced.GetDocumentId(character);

            return true;
        });
    }

    /// <summary>
    /// Updates a character in the database.
    /// </summary>
    /// <param name="id"></param>
    public static bool DeleteCharacter(ulong id) {
        return WithWriteLane(id, () => {
            using var session = s_store.OpenSession();

            var character = GetCharacterByCharId(session, id);
            if (character is null) {
                return false;
            }

            // Delete related items/dynamods/quests data/etc.
            WizardItemCollection.DeleteInventory(id);
            WizardPetSnackCollection.DeleteSnackBag(id);
            WizardPetCollection.DeleteAll(id);
            DynamodCollection.DeleteAllDynamodSets(id);
            WizardReagentCollection.DeleteReagentBag(id);

            // The houses and the attic belong to the character, and go with them in the same transaction.
            DeleteHousing(session, character);
            session.Delete(character);
            session.SaveChanges();
            s_documentIdByCharId.TryRemove(id, out _);

            return true;
        });
    }

    /// <summary>
    /// Retrieves a character from the database based on the specified ID.
    /// 
    /// Completely loads the character, including their inventory, equipment, etc.
    /// This is a blocking call and may take some time to complete. Alternatively, use
    /// `GetCharacterUnloaded` to retrieve a character without loading their data.
    /// </summary>
    /// <param name="id">The ID of the character to retrieve.</param>
    /// <returns>The character with the specified ID, or null if not found.</returns>
    public static Wizard GetCharacter(ulong id) {
        using var session = s_store.OpenSession();

        var character = GetCharacterByCharId(session, id);

        if (character is null) {
            return null;
        }

        // Query for the account.
        var account = session.Query<Account>(collectionName: AccountCollection.CollectionName)
            .FirstOrDefault(x => x.AccountId == character.AccountId);
        if (account is not null) {
            character.Account = account;
            account.Characters.Add(character);
        }

        return LoadWizard(character);
    }

    /// <summary>
    /// Loads all characters based on the specified account ID. Returns the characters loaded, so
    /// additional queries are made to load the character's inventory, equipment, etc.
    /// </summary>
    /// <param name="accountId">The account ID of the character to retrieve.</param>
    /// <param name="account">The account associated with the character. Characters will be added
    /// to the account.</param>
    /// <returns>The character with the specified account ID, or null if not found.</returns>
    public static Wizard[] LoadWizardsOntoAccount(ulong accountId, ref Account account) {
        var stopwatch = Stopwatch.StartNew();
        using var session = s_store.OpenSession();

        var characters = QueryWizardsOfAccount(session, accountId);

        for (var i = 0; i < characters.Count; i++) {
            characters[i].Account = account;
            account.Characters.Add(characters[i]);
            s_documentIdByCharId[characters[i].CharId] = session.Advanced.GetDocumentId(characters[i]);
        }

        // Load all of the characters. We must do this here because
        // `Wizard` initialization may require the account to be in full; aka, we need
        // all the characters to be on the account ahead of time.
        for (var i = 0; i < characters.Count; i++) {
            characters[i] = LoadWizard(characters[i]);
        }

        Logger.Debug("Loaded {Count} characters of account {AccountId} in {Elapsed} ms.",
            Logger.Args(characters.Count, accountId, stopwatch.ElapsedMilliseconds));

        return [.. characters];
    }

    /// <summary>
    /// Loads all characters of an account with only what the character list shows: the character document
    /// and its equipped items. Reagents, relationships, dynamods and quests stay unloaded, and
    /// <c>AfterDatabaseLoad</c> does not run.
    /// </summary>
    /// <param name="accountId">The account ID of the characters to retrieve.</param>
    /// <param name="account">The account the characters are added to.</param>
    /// <returns>The characters that were added to the account.</returns>
    public static Wizard[] LoadWizardsForCharacterList(ulong accountId, ref Account account) {
        var stopwatch = Stopwatch.StartNew();
        using var session = s_store.OpenSession();

        var characters = QueryWizardsOfAccount(session, accountId);

        for (var i = 0; i < characters.Count; i++) {
            characters[i].Account = account;
            account.Characters.Add(characters[i]);
            s_documentIdByCharId[characters[i].CharId] = session.Advanced.GetDocumentId(characters[i]);
            LoadEquippedItems(session, characters[i]);
        }

        Logger.Debug("Loaded {Count} characters of account {AccountId} for the character list in {Elapsed} ms.",
            Logger.Args(characters.Count, accountId, stopwatch.ElapsedMilliseconds));

        return [.. characters];
    }

    /// <summary>
    /// Retrieves all characters based on the specified account ID. Returns the characters unloaded, so no
    /// additional queries are made to load the character's inventory, equipment, etc.
    /// </summary>
    /// <param name="accountId">The account ID of the character to retrieve.</param>
    /// <param name="getAccount">Whether to retrieve the account associated with the character.</param>
    /// <returns>The character with the specified account ID, or null if not found.</returns>
    public static Wizard GetCharacterUnloaded(ulong charId) {
        using var session = s_store.OpenSession();

        var character = GetCharacterByCharId(session, charId);

        return character;
    }

    /// <summary>
    /// Updates the zone information for a character.
    /// </summary>
    /// <param name="character">The character to update.</param>
    /// <param name="zoneName">The name of the zone.</param>
    /// <param name="zoneDisplayName">The display name of the zone.</param>
    public static void UpdateCharacterZone(Wizard character, string zoneName, string zoneDisplayName) {
        UpdateCharacter(character.CharId, existingCharacter => {
            existingCharacter.PreviousZone = existingCharacter.Zone;
            existingCharacter.Zone = zoneName;
            existingCharacter.ZoneDisplayName = zoneDisplayName;
        });
    }

    /// <summary>
    /// Records the lot of a house the character was issued, unless the character already has a lot for the template.
    /// </summary>
    /// <param name="character">The character to update; its in-memory lots follow the stored ones.</param>
    /// <param name="templateId">The template of the deed or structure item.</param>
    /// <param name="lotGid">The lot of the issued item.</param>
    /// <returns><c>true</c> when the character's lot for the template is <paramref name="lotGid"/> now.</returns>
    public static bool TryAddHouseLot(Wizard character, uint templateId, ulong lotGid) {
        var matches = false;
        UpdateCharacterWithSession(character.CharId, (_, existingCharacter) => {
            existingCharacter.HouseLots ??= [];
            if (existingCharacter.HouseLots.TryGetValue(templateId, out var storedLot)) {
                matches = storedLot == lotGid;

                return false;
            }

            existingCharacter.HouseLots[templateId] = lotGid;
            matches = true;

            return true;
        });
        if (matches) {
            character.HouseLots[templateId] = lotGid;
        }

        return matches;
    }

    /// <summary>
    /// Updates the location and orientation of a character.
    /// </summary>
    /// <param name="character">The character to update.</param>
    /// <param name="location">The new location of the character.</param>
    /// <param name="orientation">The new orientation of the character.</param>
    public static void UpdateCharacterLocation(Wizard character, Vector3 location, float orientation) {
        UpdateCharacter(character.CharId, existingCharacter => {
            existingCharacter.Location = location;
            existingCharacter.Orientation = new Vector3(0, 0, orientation);
        });
    }

    /// <summary>
    /// Updates the marked location, orientation, and zone of a character.
    /// <paramref name="character"/>The character to update.</param>
    /// <param name="location">The new location of the character.</param>
    /// <param name="orientation">The new orientation of the character.</param>
    /// <param name="ZoneName">The new zone of the character.</param>
    /// <param name="zoneDisplayName">The display name of the new zone.</param>
    public static void UpdateCharacterMarkedLocation(Wizard character,
                                                     Vector3 location,
                                                     Vector3 orientation,
                                                     string ZoneName,
                                                     string zoneDisplayName) {
        UpdateCharacter(character.CharId, existingCharacter => {
            existingCharacter.MarkedLocation = location;
            existingCharacter.MarkedOrientation = orientation;
            existingCharacter.MarkedZone = ZoneName;
            existingCharacter.MarkedZoneDisplayName = zoneDisplayName;
        });
    }

    /// <summary>
    /// Updates the equipment of a character in the wizard collection.
    /// </summary>
    /// <param name="wizard">The wizard object containing the updated equipment.</param>
    /// <returns>False when the character is not stored.</returns>
    public static bool UpdateCharacterItems(Wizard wizard) => UpdateCharacterItems(wizard, []);

    /// <summary>
    /// Updates the equipment of a character and stores the documents of the items that entered it, in one
    /// transaction, so an item is never stored without being listed or listed without being stored.
    /// </summary>
    /// <param name="wizard">The wizard object containing the updated equipment.</param>
    /// <param name="addedItems">New items that are stored nowhere yet.</param>
    /// <returns>False when the character is not stored, in which case nothing was written.</returns>
    public static bool UpdateCharacterItems(Wizard wizard, IReadOnlyCollection<WizClientObjectItem> addedItems) {
        return UpdateCharacterWithSession(wizard.CharId, (session, existingCharacter) => {
            existingCharacter.InventoryBehavior = wizard.InventoryBehavior;
            existingCharacter.StorageBehavior = wizard.StorageBehavior;
            existingCharacter.EquipmentBehavior = wizard.EquipmentBehavior;
            existingCharacter.PetSnackBehavior = wizard.PetSnackBehavior;
            existingCharacter.AlchemyBehavior = wizard.AlchemyBehavior;
            existingCharacter.WizardAvatar = wizard.WizardAvatar;
            foreach (var item in addedItems) {
                WizardItemCollection.StoreInSession(session, item);
            }

            return true;
        });
    }

    /// <summary>
    /// Updates the character level of a wizard.
    /// </summary>
    /// <param name="wizard">The wizard object containing the updated level.</param>
    public static void UpdateCharacterLevel(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter => {
            existingCharacter.MagicSchoolBehavior.Level = wizard.MagicSchoolBehavior.Level;
            existingCharacter.MagicSchoolBehavior.ExperiencePoints = wizard.MagicSchoolBehavior.ExperiencePoints;
        });
    }

    /// <summary>
    /// Updates the character mount for a wizard.
    /// </summary>
    /// <param name="wizard">The wizard whose character mount is being updated.</param>
    public static void UpdateCharacterMount(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.MountOwnerBehavior = wizard.MountOwnerBehavior);
    }

    /// <summary>
    /// Updates the equipped teleport effect for a wizard.
    /// </summary>
    /// <param name="wizard">The wizard whose equipped teleport effect is being updated.</param>
    public static void UpdateCharacterTeleportEffect(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter => {
            existingCharacter.MagicSchoolBehavior.EquippedTeleportEffect = wizard.MagicSchoolBehavior.EquippedTeleportEffect;
            existingCharacter.GameStats.m_equippedTeleportEffect = wizard.GameStats.m_equippedTeleportEffect;
        });
    }

    /// <summary>
    /// Updates the character victory dance for a wizard.
    /// </summary>
    /// <param name="wizard">The wizard whose character victory dance is being updated.</param>
    public static void UpdateCharacterVictoryDance(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.WizardAvatar = wizard.WizardAvatar);
    }

    /// <summary>
    /// Updates the character name override for a wizard.
    /// </summary>
    /// <param name="wizard">The wizard object containing the updated character name override.</param>
    public static void UpdateCharacterNameOverride(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.PlayerNameBehavior.NameOverride = wizard.PlayerNameBehavior.NameOverride);
    }

    /// <summary>
    /// Persists <see cref="Wizard.InteriorStowedMountId"/>: the mount auto-stowed for an interior, to be
    /// re-equipped outdoors. Written the moment it changes because a zone transfer is a disconnect.
    /// </summary>
    public static void UpdateCharacterInteriorStowedMount(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.InteriorStowedMountId = wizard.InteriorStowedMountId);
    }

    /// <summary>
    /// Updates the character badge override for a wizard.
    /// </summary>
    /// <param name="wizard">The wizard object containing the updated character badge override.</param>
    public static void UpdateCharacterBadgeOverride(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.PlayerNameBehavior.BadgeTitle = wizard.PlayerNameBehavior.BadgeTitle);
    }

    /// <summary>
    /// Updates the character badge behavior for a wizard; persists counters, earned badges and the selected badge.
    /// </summary>
    /// <param name="wizard">The wizard whose badge behavior should be persisted.</param>
    /// <returns>True if the update was successful; otherwise, false.</returns>
    public static bool UpdateCharacterBadgeBehavior(Wizard wizard) {
        if (wizard is null || wizard.BadgeBehavior is null) {
            return false;
        }

        return UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.BadgeBehavior = wizard.BadgeBehavior);
    }

    /// <summary>
    /// Updates the tutorial tips a wizard has been shown.
    /// </summary>
    public static bool UpdateCharacterTutorialTips(Wizard wizard) {
        if (wizard is null) {
            return false;
        }

        var tips = new List<uint>(wizard.TutorialTipsRead ?? []);

        return UpdateCharacter(wizard.CharId, existingCharacter => existingCharacter.TutorialTipsRead = tips);
    }

    /// <summary>
    /// Updates the PvP ratings of a wizard.
    /// </summary>
    /// <param name="wizard">The wizard whose PvP rating records should be persisted.</param>
    /// <returns>True if the update was successful; otherwise, false.</returns>
    public static bool UpdateCharacterPvPEloBehavior(Wizard wizard) {
        if (wizard is null || wizard.PvPEloBehavior is null) {
            return false;
        }

        return UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.PvPEloBehavior = wizard.PvPEloBehavior);
    }

    /// <summary>
    /// Updates the character spellbook behavior for a wizard; persists the
    /// excluded item spell list and other spellbook state to the database.
    /// </summary>
    /// <param name="wizard">The wizard whose spellbook behavior should be persisted.</param>
    public static void UpdateCharacterSpellbookBehavior(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.SpellbookBehavior = wizard.SpellbookBehavior);
    }

    /// <summary>
    /// Updates the character game stats for a wizard.
    /// </summary>
    /// <param name="wizard">The wizard object containing the updated game stats</param>
    public static void UpdateCharacterGameStats(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.GameStats = wizard.GameStats);
    }

    /// <summary>
    /// Updates the privacy options of a wizard.
    /// </summary>
    /// <param name="wizard">The wizard whose privacy options should be persisted.</param>
    public static void UpdateCharacterPrivacyOptions(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.PrivacyOptions = wizard.PrivacyOptions);
    }

    /// <summary>
    /// Updates the character pet owner behavior for a wizard.
    /// </summary>
    /// <param name="wizard">The wizard object containing the updated pet owner behavior.</param>
    public static void UpdateCharacterPetOwnerBehavior(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.PetOwnerBehavior = wizard.PetOwnerBehavior);
    }

    /// <summary>
    /// Updates the character's last time they clicked the "go to ___ (ex. commons)" button.
    /// </summary>
    /// <param name="wizard">The wizard to update the time for</param>
    public static void UpdateCharacterTimeWentHome(Wizard wizard, long time) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.TimeHomeLastClicked = time);
    }

    /// <summary>
    /// Updates the last time a wizard was selected from the character screen.
    /// </summary>
    public static void UpdateCharacterLastLoginTime(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.LastLoginTime = wizard.LastLoginTime);
    }

    /// <summary>
    /// Updates the character radial menu data for a wizard.
    /// </summary>
    public static void UpdateCharacterRadialMenuData(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter => {
            existingCharacter.RadialMenuData = wizard.RadialMenuData;
            existingCharacter.RadialMenu2Data = wizard.RadialMenu2Data;
            existingCharacter.RadialMenu3Data = wizard.RadialMenu3Data;
        });
    }

    public static void UpdateCharacterMonsterTome(Wizard wizard) {
        UpdateCharacter(wizard.CharId, character =>
            character.MonsterTome = wizard.MonsterTome
        );
    }

    public static void UpdateCharacterCSWishlist(Wizard wizard) {
        UpdateCharacter(wizard.CharId, character =>
            character.CrownShopWishlist = wizard.CrownShopWishlist
        );
    }

    /// <summary>
    /// Updates the training points of a wizard.
    /// </summary>
    /// <param name="wizard">The wizard object containing the updated training points count.</param>
    public static void UpdateCharacterTrainingPoints(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.MagicSchoolBehavior.TrainingPoints = wizard.MagicSchoolBehavior.TrainingPoints);
    }

    /// <summary>
    /// Updates the friend behavior for a wizard; persists pending friend requests
    /// and other in-memory friend state to the database.
    /// </summary>
    /// <param name="wizard">The wizard whose friend behavior should be persisted.</param>
    public static void UpdateCharacterFriendBehavior(Wizard wizard) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.FriendsBehavior = wizard.FriendsBehavior);
    }

    /// <summary>
    /// Adds a spell to the spellbook of a wizard.
    /// </summary>
    /// <param name="wizard">The wizard to add the spell to.</param>
    /// <param name="spellTemplateId">The ID of the spell template to add.</param>
    public static void LearnSpell(Wizard wizard, uint spellTemplateId) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.SpellbookBehavior.LearnedSpellTemplateIds.Add(spellTemplateId));
    }

    /// <summary>
    /// Removes a spell from the spellbook of a wizard.
    /// </summary>
    /// <param name="wizard">The wizard whose spellbook will be modified.</param>
    /// <param name="spellTemplateId">The ID of the spell template to be removed.</param>
    public static void UnlearnSpell(Wizard wizard, uint spellTemplateId) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.SpellbookBehavior.LearnedSpellTemplateIds.Remove(spellTemplateId));
    }

    /// <summary>
    /// Adds a treasure card to the spellbook of a wizard.
    /// </summary>
    /// <param name="wizard">The wizard to add the treasure card to.</param>
    /// <param name="spellTemplateId">The template ID of the spell to add as a treasure card.</param>
    public static void AddTreasureCard(Wizard wizard, uint spellTemplateId) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.SpellbookBehavior.AddTreasureCard(spellTemplateId));
    }

    /// <summary>
    /// Removes a treasure card from the spellbook of a wizard.
    /// </summary>
    /// <param name="wizard">The wizard whose spellbook will be modified.</param>
    /// <param name="spellTemplateId">The template ID of the treasure card to remove.</param>
    public static void RemoveTreasureCard(Wizard wizard, uint spellTemplateId) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.SpellbookBehavior.RemoveTreasureCard(spellTemplateId));
    }

    /// <summary>
    /// Adds a new relationship to the friends behavior of a wizard.
    /// </summary>
    /// <param name="wizard">The wizard to add the relationship to.</param>
    /// <param name="relationship">The relationship to add.</param>
    public static void AddOrUpdateRelationship(Wizard wizard, Relationship relationship) {
        UpdateCharacter(wizard.CharId, existingCharacter => {
            existingCharacter.FriendsBehavior ??= new();
            existingCharacter.FriendsBehavior.AddOrUpdateRelationship(relationship);
        });
    }

    /// <summary>
    /// Removes a relationship from the friends behavior of a wizard.
    /// </summary>
    /// <param name="wizard">The wizard to remove the relationship from.</param>
    /// <param name="friendId">The ID of the friend to remove.</param>
    public static void RemoveRelationship(Wizard wizard, ulong friendId) {
        UpdateCharacter(wizard.CharId, existingCharacter =>
            existingCharacter.FriendsBehavior?.Breakup(friendId));
    }

    /// <summary>
    /// Update the quest behavior for a given wizard in the database.
    /// </summary>
    /// <param name="wizard">The wizard whose quest behavior needs to be updated.</param>
    /// <returns>True if the update was successful; otherwise, false.</returns>
    public static bool UpdateCharacterQuestBehavior(Wizard wizard) {
        if (wizard is null || wizard.QuestBehavior is null) {
            return false;
        }

        return UpdateCharacter(wizard.CharId, dbWizard =>
            dbWizard.QuestBehavior = wizard.QuestBehavior);
    }

    private static List<Wizard> QueryWizardsOfAccount(IDocumentSession session, ulong accountId) {
        try {
            return session.Query<Wizard>(collectionName: CollectionName)
                .Customize(query => query.WaitForNonStaleResults(s_loginNonStaleWaitTimeout))
                .Where(x => x.AccountId == accountId)
                .ToList();
        } catch (Exception ex) when (ex is TimeoutException or RavenTimeoutException) {
            Logger.Warning("The Wizards index was still stale after {Seconds} s, listing the characters of account {AccountId} as it is.",
                Logger.Args(s_loginNonStaleWaitTimeout.TotalSeconds, accountId));

            return session.Query<Wizard>(collectionName: CollectionName)
                .Where(x => x.AccountId == accountId)
                .ToList();
        }
    }

    private static void DeleteHousing(IDocumentSession session, Wizard character) {
        var houseIds = (character.HouseLots ?? []).Values.Distinct().Select(House.GetDocumentId).ToList();
        if (houseIds.Count > 0) {
            // A lot is only the character's when its house says so.
            foreach (var house in session.Load<House>(houseIds).Values.Where(house => house is not null && house.OwnerCharId == character.CharId)) {
                session.Delete(house);
            }
        }

        session.Delete(Attic.GetDocumentId(character.CharId));
    }

    private static void LoadEquippedItems(IDocumentSession session, Wizard wizard) {
        if (wizard.EquipmentBehavior.EquippedItemIds is not { Count: > 0 }) {
            wizard.EquipmentBehavior.EquippedItems = [];

            return;
        }

        var items = session.Query<WizClientObjectItem>(collectionName: WizardItemCollection.CollectionName)
            .Where(x => x.m_characterId == wizard.CharId)
            .ToList();
        wizard.EquipmentBehavior.EquippedItems = [.. items
            .Where(i => wizard.EquipmentBehavior.EquippedItemIds
            .Any(e => i.m_globalID == e))
        ];
    }

    private static Wizard LoadWizard(Wizard wizard) {
        using var session = s_store.OpenSession();

        // `Wizard` only keeps track of the IDs of the items in the inventory.
        // The actual items are stored in the `WizClientObjectItem` collection.
        // Load the items in the inventory.
        var items = session.Query<WizClientObjectItem>(collectionName: WizardItemCollection.CollectionName)
            .Where(x => x.m_characterId == wizard.CharId)
            .ToList();

        wizard.InventoryBehavior.Items = [.. items
            .Where(i => wizard.InventoryBehavior.InventoryItemIds
            .Contains(i.m_globalID))
        ];

        // A pet made without all of its template's behaviors leaves the client unable to read the character.
        foreach (var item in items) {
            if (PetFactory.CompleteBehaviors(item)) {
                Logger.Information("Pet item {ItemId} (template {TemplateId}) of character {CharId} was completed with its template's behaviors.",
                    Logger.Args(item.m_globalID, item.m_templateID, wizard.CharId));
            }
        }

        // The bank items are stored the same way, with their ids in the StorageBehavior.
        wizard.StorageBehavior ??= new ServerWizStorageBehavior();
        wizard.StorageBehavior.Items = [.. items
            .Where(i => wizard.StorageBehavior.BankItemIds
            .Contains(i.m_globalID))
        ];

        // Load the character's equipment.
        // The equipped items are stored as global IDs in the character's EquipmentBehavior.
        // Find any items in the inventory that match the equipped item IDs.
        wizard.EquipmentBehavior.EquippedItems = [.. items
            .Where(i => wizard.EquipmentBehavior.EquippedItemIds
            .Any(e => i.m_globalID == e))
        ];

        // Synchronize active elixir behaviors with their remaining playtime seconds from SlotList.
        wizard.EquipmentBehavior?.SyncActiveElixirTimes();

        // Load the character's snacks.
        wizard.PetSnackBehavior ??= new();
        if (WizardPetSnackCollection.TryGetWizardSnackBag(wizard.CharId, out var snacks)) {
            wizard.PetSnackBehavior.Snacks = snacks;
        }
        else {
            wizard.PetSnackBehavior.Snacks = [];
        }
        wizard.PetSnackBehavior.SnackItemIds = wizard.PetSnackBehavior.Snacks.Select(s => (ulong) s.m_globalID).ToList();

        // Load the character's reagents.
        wizard.AlchemyBehavior ??= new();
        if (WizardReagentCollection.TryGetWizardReagentBag(wizard.CharId, out var reagents)) {
            wizard.AlchemyBehavior.Reagents = reagents;
        }
        else {
            wizard.AlchemyBehavior.Reagents = [];
        }
        wizard.AlchemyBehavior.ReagentItemIds = wizard.AlchemyBehavior.Reagents.Select(r => (ulong) r.m_globalID).ToList();

        // Migrate any snacks or reagents mistakenly placed in InventoryBehavior / WizardItemCollection.
        MigrateMisplacedInventoryItems(wizard);

        // The friends list is expanded to include a 'relationship' model
        // which helps keep track of the relationship between two players for moderation purposes.
        // `Wizard` only keeps track of the IDs of the relationships.
        // The actual relationships are stored in the `BuddyRelationshipCollection`.
        var relationships = session
            .Query<Relationship>(collectionName: BuddyRelationshipCollection.CollectionName)
            .Where(x => x.FirstPlayerId == wizard.CharId || x.SecondPlayerId == wizard.CharId)
            .ToList();
        wizard.FriendsBehavior ??= new();
        wizard.FriendsBehavior.Relationships = relationships;

        // Load character dynamic modifications.
        var dynamods = session
            .Query<DynamodSet>(collectionName: DynamodCollection.CollectionName)
            .Where(d => d.CharId == wizard.CharId)
            .ToList();
        wizard.DynamodSet = dynamods.FirstOrDefault() ?? new DynamodSet(wizard.CharId);

        // Load the actual quests the character has.
        if (wizard.QuestBehavior != null) {
            var currentQuestIDs = wizard.QuestBehavior.CurrentQuestIDs;
            var myQuests = session
                .Query<QuestInstance>(collectionName: QuestInstanceCollection.CollectionName)
                .Where(q => q.OwnerCharId == wizard.CharId)
                .ToList();

            wizard.QuestBehavior.CurrentQuestInstances = myQuests;
        }

        // The wizard may still have some initialization to do. Inform the wizard
        // that their data has been loaded from the database.
        wizard.AfterDatabaseLoad();

        return wizard;
    }

    private static void MigrateMisplacedInventoryItems(Wizard wizard) {
        var misplacedItems = wizard.InventoryBehavior.Items
            .Where(i => i is ClientPetSnackItem or ClientReagentItem)
            .ToList();

        if (misplacedItems.Count == 0) {
            return;
        }

        Logger.Information("Migrating {0} misplaced snack/reagent items from player {1}'s inventory.",
            Logger.Args(misplacedItems.Count, wizard.CharId));

        var anyMigrated = false;
        foreach (var item in misplacedItems) {
            var added = item switch {
                ClientPetSnackItem => wizard.AddSnack(item.m_templateID, out _),
                ClientReagentItem => wizard.AddReagent(item.m_templateID, out _),
                _ => false
            };

            if (added) {
                wizard.InventoryBehavior.Items.Remove(item);
                wizard.InventoryBehavior.InventoryItemIds.Remove(item.m_globalID);
                WizardItemCollection.RemoveItem(wizard.CharId, item.m_globalID);
                anyMigrated = true;
            }
            else {
                Logger.Warning("Failed to migrate misplaced item {0} (template {1}) to bag for player {2}.",
                    Logger.Args(item.m_globalID, item.m_templateID, wizard.CharId));
            }
        }

        if (anyMigrated) {
            UpdateCharacterItems(wizard);
        }
    }

    private static Wizard GetCharacterByCharId(IDocumentSession session, ulong charId) {
        var character = session.Query<Wizard>(collectionName: CollectionName)
            .Customize(query => query.WaitForNonStaleResults(s_nonStaleWaitTimeout))
            .FirstOrDefault(c => c.CharId == charId);
        if (character is not null) {
            s_documentIdByCharId[charId] = session.Advanced.GetDocumentId(character);
        }

        return character;
    }

    private static Wizard LoadCharacterByDocumentId(IDocumentSession session, ulong charId) {
        if (!s_documentIdByCharId.TryGetValue(charId, out var documentId)) {
            return null;
        }

        var character = session.Load<Wizard>(documentId);
        if (character is null) {
            s_documentIdByCharId.TryRemove(charId, out _);
        }

        return character;
    }

}
