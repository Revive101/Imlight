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
using System.Numerics;
using System.Text.Json.Serialization;
using Imcodec.IO;
using Imcodec.Cryptography;
using Imcodec.Math;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.Effects;
using Imlight.CoreLib.Game.Pet;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Character;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.Shared.Utilities;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.Game.Pet.Progression;
using Imlight.CoreLib.Game.Rentals;
using Raven.Client.Exceptions;

namespace Imlight.CoreLib.WizardData.Models.Player;

[Serializable]
public class Wizard {

    public ulong AccountId { get; set; }
    public ulong CharId {
        get;
        set {
            var gameObjectId = GetGameObjectId(value);
            field = value;
            GameObject.m_characterId = (GID) value;
            GameObject.m_globalID = gameObjectId;
            GameObject.m_permID = gameObjectId;
        }
    }
    [JsonIgnore] public ulong GameObjectID => GetGameObjectId(CharId);

    // Player objects use a separate ID from saved characters. Zero means no player.
    // Keep this mapping here so offline callers do not need an attached Wizard.
    public static ulong GetGameObjectId(ulong charId) => charId == 0 ? 0 : checked(charId + 2);

    // Only for player object IDs; item, NPC and zone IDs use their own identities.
    public static bool TryGetCharacterId(ulong gameObjectId, out ulong charId) {
        charId = gameObjectId > 2 ? gameObjectId - 2 : 0;
        return charId != 0;
    }
    public string Zone { get; set; }
    public string ZoneDisplayName { get; set; }
    public string PreviousZone { get; set; }

    public ulong InteriorStowedMountId { get; set; }
    public string MarkedZone { get; set; }
    public string MarkedZoneDisplayName { get; set; }
    public uint LastLoginTime { get; set; }
    public long TimeHomeLastClicked { get; set; }

    /// <summary>
    /// The lot of every house the character was issued, by the template of the deed or structure item.
    /// </summary>
    public Dictionary<uint, ulong> HouseLots { get; set; } = [];

    public byte World { get; set; }
    public PrivacyOptions PrivacyOptions { get; set; } = new();
    public Imcodec.Math.Vector3 Location {
        get => GameObject.m_location;
        set {
            GameObject.m_location = value;
            _hasLocation = true;
        }
    }
    public Imcodec.Math.Vector3 Orientation {
        get => GameObject.m_orientation;
        set {
            GameObject.m_orientation = value;
            _hasOrientation = true;
        }
    }

    public Imcodec.Math.Vector3 MarkedLocation { get; set; }
    public Imcodec.Math.Vector3 MarkedOrientation { get; set; }

    public WizardCharacterBehavior WizardAvatar { get; set; }
    public ServerWizPlayerNameBehavior PlayerNameBehavior { get; set; }
    public ServerWizInventoryBehavior InventoryBehavior { get; set; }
    public ServerWizStorageBehavior StorageBehavior { get; set; }
    public ServerWizEquipmentBehavior EquipmentBehavior { get; set; }
    public ServerMagicSchoolBehavior MagicSchoolBehavior { get; set; }
    public ServerWizSpellbookBehavior SpellbookBehavior { get; set; }
    public ServerMountOwnerBehavior MountOwnerBehavior { get; set; }
    public ServerPetSnackBehavior PetSnackBehavior { get; set; }
    public ServerAlchemyBehavior AlchemyBehavior { get; set; }
    public ServerFriendBehavior FriendsBehavior { get; set; }
    [JsonIgnore] public ServerObjectStateBehavior ObjectStateBehavior { get; set; }
    public ServerWizGameStats GameStats { get; set; }
    public ServerPetOwnerBehavior PetOwnerBehavior { get; set; }
    public ServerQuestBehavior QuestBehavior { get; set; }
    public ServerBadgeBehavior BadgeBehavior { get; set; } = new();
    public ServerPvPEloBehavior PvPEloBehavior { get; set; } = new();
    /// <summary>The tutorial tips the client has shown this wizard (TipData ids), so it does not show them again.</summary>
    public List<uint> TutorialTipsRead { get; set; } = [];

    [JsonIgnore] public Account Account;
    // Holds character data before attachment and is replaced by the initialized player object.
    [JsonIgnore] public WizClientObject GameObject {
        get;
        set {
            ArgumentNullException.ThrowIfNull(value);
            value.m_characterId = (GID) CharId;
            value.m_globalID = GameObjectID;
            value.m_permID = GameObjectID;
            if (_hasLocation) {
                value.m_location = field.m_location;
            }
            if (_hasOrientation) {
                value.m_orientation = field.m_orientation;
            }
            field = value;
            HasInitializedGameObject = true;
        }
    } = new();
    // Set when attachment replaces the offline data object; does not imply zone entry.
    [JsonIgnore] public bool HasInitializedGameObject { get; private set; }
    [JsonIgnore] public List<GameEffectBase> GameEffects = [];
    [JsonIgnore] private int _lastEffectInternalId = -1;
    [JsonIgnore] public string GameServerIp;
    [JsonIgnore] public ushort GameServerPort;
    [JsonIgnore] public string QueuedZoneName;
    [JsonIgnore] public string QueuedZoneLocation;
    [JsonIgnore] public ulong AttachedLotGid;
    [JsonIgnore] public ulong AtticContainerGid;
    [JsonIgnore] public int AtticItemCount;
    [JsonIgnore] public ulong QueuedLotGid;
    [JsonIgnore] internal DynamodSet DynamodSet { get; set; }
    [JsonIgnore] internal bool IsInCombatGrace { get; set; }
    [JsonIgnore] internal bool IsInDuel { get; set; }
    /// <summary>
    /// The intro tutorial's stage, as the client reports it. Kept in the quest registry so it is saved: the
    /// client resumes the tutorial at the stage it is sent on entering a tutorial zone, and the tower door
    /// checks it (ReqTutorialStage), so it must survive zone changes, relogs and restarts.
    /// </summary>
    [JsonIgnore] public int TutorialStage {
        get => (int) (QuestBehavior?.GetRegistryValue(TUTORIAL_STAGE_ENTRY) ?? 0);
        set {
            if (TutorialStage != value) {
                SetRegistryValue(TUTORIAL_STAGE_ENTRY, (ulong) Math.Max(value, 0));
            }
        }
    }

    private const string TUTORIAL_STAGE_ENTRY = "Tutorial_Intro_Stage";

    /// <summary>
    /// Tracks the current emote state of the player during this session.
    /// Defaults to Unremarkable (idle).
    /// </summary>
    [JsonIgnore]
    public uint CurrentAnimationState { get; set; } = 0;

    public ByteString RadialMenuData { get; set; } = new ByteString();
    public ByteString RadialMenu2Data { get; set; } = new ByteString();
    public ByteString RadialMenu3Data { get; set; } = new ByteString();

    public ByteString CrownShopWishlist { get; set; }
    /// <summary>
    /// Tracks hatched pets for MSG_PETTOMEPETADDED. Key: pet global ID, Value: pet template ID.
    /// Runtime-only; not persisted (the pet tome behavior blob handles persistence).
    /// </summary>
    [JsonIgnore] public readonly Dictionary<ulong, uint> OwnedPets = [];

    [JsonIgnore] private bool _hasLocation;
    [JsonIgnore] private bool _hasOrientation;
    [JsonIgnore] private readonly uint _defaultPetTemplateId = 126412; // Black Cat Pet;
    private const string TutorialStartingZone = "WizardCity/Tutorial_Exterior";

    // Constructor: Used for deserialization. If this is not present, the default constructor will be used.
    [JsonConstructor]
    public Wizard() { }

    // Constructor: Used for character creation.
    public Wizard(MagicSchool wizardSchoolType, WizardCharacterBehavior avatar, uint nameIndices, byte level = 1) {
        CharId = RandomGen.GenerateGUID();
        Zone = ConfigurationManager.Settings["Character.TutorialDisabled"].AsBool()
            ? ConfigurationManager.Settings["Character.StartingZone"]
            : TutorialStartingZone;
        World = ConfigurationManager.Settings["Character.StartingWorld"].AsByte();
        LastLoginTime = (uint) DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        // Do behaviors.
        WizardAvatar = avatar;
        InitializeDefaultEquipment();
        InitializePlayerName(nameIndices);
        InitializeMagicSchoolBehavior(wizardSchoolType, level);
        InitializeSpellbookBehavior();
        InitializeMountOwnerBehavior();
        InitializeWizardGameStats(wizardSchoolType, level);
        InitializeDefaultPetSnackBehavior();
        InitializePetOwnerBehavior();
        InitializeDefaultInventory();
        InitializeDefaultStorage();
        InitializeAlchemyBehavior();

        ObjectStateBehavior = new ServerObjectStateBehavior("PlayerMobileStates");
        QuestBehavior = new ServerQuestBehavior();

        DynamodSet = new DynamodSet(CharId);
        DynamodCollection.AddDynamodSet(DynamodSet);
    }

    public WizClientObject GetInitializedGameObject()
        => HasInitializedGameObject ? GameObject : null;

    public void SaveLocation()
        => WizardCollection.UpdateCharacterLocation(this, Location, Orientation.Z);

    public int NextEffectInternalId() {
        foreach (var effect in GameEffects) {
            if (effect.m_internalID > _lastEffectInternalId) {
                _lastEffectInternalId = (int) effect.m_internalID;
            }
        }

        return ++_lastEffectInternalId;
    }

    public void SetPersistentLocation(Imcodec.Math.Vector3 loc) {
        Location = loc;

        // Persistent save.
        WizardCollection.UpdateCharacterLocation(this, loc, Orientation.Z);
    }

    public void SetPersistentOrientation(float orientation) {
        Orientation = new Imcodec.Math.Vector3(0, 0, orientation);

        // Persistent save.
        WizardCollection.UpdateCharacterLocation(this, Location, Orientation.Z);
    }

    public void SetZone(string zone, string zoneDisplayName) {
        PreviousZone = Zone;

        Zone = zone;
        ZoneDisplayName = zoneDisplayName;

        // Persistent save.
        WizardCollection.UpdateCharacterZone(this, zone, zoneDisplayName);
    }

    public bool SetLevel(byte level) {
        var school = MagicSchoolBehavior.MagicSchool;
        var currentLevel = MagicSchoolBehavior.Level;
        var oldBaseStats = MagicLevelsConfig.GetPlayerLevelInfo(school, currentLevel);

        MagicSchoolBehavior.Level = level;
        GameStats.Level = level;

        var newBaseStats = MagicLevelsConfig.GetPlayerLevelInfo(school, level);
        var healthDifference = newBaseStats.m_hitpoints - oldBaseStats.m_hitpoints;
        var manaDifference = newBaseStats.m_mana - oldBaseStats.m_mana;
        var powerPipDifference = newBaseStats.m_pipChance - oldBaseStats.m_pipChance;
        var energyDifference = newBaseStats.m_petEnergy - oldBaseStats.m_petEnergy;

        GameStats.m_baseHitpoints = Math.Max(0, GameStats.m_baseHitpoints + healthDifference);
        GameStats.m_baseMana = Math.Max(0, GameStats.m_baseMana + manaDifference);
        GameStats.m_powerPipBase = Math.Max(0, GameStats.m_powerPipBase + powerPipDifference);
        GameStats.m_energyMax = Math.Max(0, GameStats.m_energyMax + energyDifference);

        if (newBaseStats.m_trainingPoints > 0) {
            UpdateTrainingPoints(MagicSchoolBehavior.TrainingPoints + newBaseStats.m_trainingPoints);
        }

        // Don't reset XP - preserve overflow XP when leveling up.
        // XP is managed by AddExperiencePoints/RemoveExperiencePoints.

        // Persistent save.
        WizardCollection.UpdateCharacterLevel(this);

        return true;
    }

    public void ResetExperiencePointsToLevel() {
        MagicSchoolBehavior.ExperiencePoints = MagicLevelsConfig.GetExperiencePointsAtLevel(MagicSchoolBehavior.Level);
        WizardCollection.UpdateCharacterLevel(this);
    }

    public void AddExperiencePoints(int xp) {
        MagicSchoolBehavior.ExperiencePoints += xp;

        // If the level at XP is greater than the current level, we need to level up.
        var levelAtXp = MagicLevelsConfig.GetPlayerLevelAtExperience(MagicSchoolBehavior.ExperiencePoints);
        if (levelAtXp > MagicSchoolBehavior.Level) {
            var levelUpSuccess = SetLevel(levelAtXp);
            if (!levelUpSuccess) {
                Logger.Warning("Could not level up {Wizard} to level {Level}.",
                    Logger.Args(PlayerNameBehavior.GetWizardName(), levelAtXp));

                return;
            }

            // SetLevel already saved to database, so we're done.
            return;
        }

        // Only save to database if we didn't level up (SetLevel already saved).
        WizardCollection.UpdateCharacterLevel(this);
    }

    public void RemoveExperiencePoints(int xp) {
        MagicSchoolBehavior.ExperiencePoints -= xp;

        // If the level at XP is less than the current level, we need to level down.
        var levelAtXp = MagicLevelsConfig.GetPlayerLevelAtExperience(MagicSchoolBehavior.ExperiencePoints);
        if (levelAtXp < MagicSchoolBehavior.Level) {
            var levelDownSuccess = SetLevel(levelAtXp);
            if (!levelDownSuccess) {
                Logger.Warning("Could not level down {Wizard} to level {Level}.",
                    Logger.Args(PlayerNameBehavior.GetWizardName(), levelAtXp));

                return;
            }

            // SetLevel already saved to database, so we're done.
            return;
        }

        // Only save to database if we didn't level down (SetLevel already saved).
        WizardCollection.UpdateCharacterLevel(this);
    }

    public void SetMarkedLocation(Imcodec.Math.Vector3 loc, Imcodec.Math.Vector3 orientation, string zone, string zoneDisplayName) {
        MarkedLocation = loc;
        MarkedOrientation = orientation;
        MarkedZone = zone;
        MarkedZoneDisplayName = zoneDisplayName;

        // Persistent save.
        WizardCollection.UpdateCharacterMarkedLocation(this, loc, orientation, zone, zoneDisplayName);
    }

    public void SetTimeHomeLastClicked(long time) {
        TimeHomeLastClicked = time;

        WizardCollection.UpdateCharacterTimeWentHome(this, time);
    }

    public void SetInvisibleToFriends(bool invisible) {
        GameStats.m_invisibleToFriends = invisible;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void SetMaxGold(int maxGold) {
        GameStats.m_baseGoldPouch = maxGold;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void AddGold(int gold) {
        if (GameStats.m_currentGold + gold > GameStats.m_baseGoldPouch) {
            GameStats.m_currentGold = GameStats.m_baseGoldPouch; // Do not exceed gold pouch.
        }
        else {
            GameStats.m_currentGold += gold;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void RemoveGold(int gold) {
        GameStats.m_currentGold -= gold;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void AddLunari(int lunari) {
        if (GameStats.m_currentEventCurrency1 + lunari > GameStats.m_baseEventCurrency1Pouch) {
            GameStats.m_currentEventCurrency1 = GameStats.m_baseEventCurrency1Pouch;
        } else {
            GameStats.m_currentEventCurrency1 += lunari;
        }

        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void RemoveLunari(int lunari) {
        GameStats.m_currentEventCurrency1 -= lunari;
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateHealth(int newHealth) {
        GameStats.m_currentHitpoints = newHealth;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateMaxHealth(int newMaxHealth) {
        GameStats.m_baseHitpoints = newMaxHealth;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateMana(int newMana) {
        GameStats.m_currentMana = newMana;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateEnergy(int newEnergy) {
        PetOwnerBehavior.SetEnergy(newEnergy);

        // Persistent save.
        WizardCollection.UpdateCharacterPetOwnerBehavior(this);
    }

    public void UpdateMaxMana(int newMaxMana) {
        GameStats.m_baseMana = newMaxMana;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateCantripXP(int cantripXP) {
        GameStats.m_cantripXP = cantripXP;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateCantripLevel(byte newCantripLevel) {
        GameStats.m_cantripLevel = newCantripLevel;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    public void UpdateLastLoginTime(uint time) {
        LastLoginTime = time;

        // Persistent save.
        WizardCollection.UpdateCharacterLastLoginTime(this);
    }

    public void UpdateTrainingPoints(int newTrainingPoints) {
        MagicSchoolBehavior.TrainingPoints = newTrainingPoints;

        // Persistent save.
        WizardCollection.UpdateCharacterTrainingPoints(this);
    }

    public bool AddItemToInventory(ulong itemId, out WizClientObjectItem item)
        => TryCreateItem(itemId, out item) && AddInitializedItemToInventory(item);

    /// <summary>
    /// Builds a new item of a template for this character, with its behaviors initialized. A pet template builds a
    /// hatched pet. The item is stored nowhere yet.
    /// </summary>
    /// <param name="templateId">The template of the item.</param>
    /// <param name="item">The new item, or null.</param>
    /// <returns>False when the template is not an item or a pet that can be made.</returns>
    public bool TryCreateItem(ulong templateId, out WizClientObjectItem item) {
        if (templateId <= uint.MaxValue && PetFactory.IsPetTemplate((uint) templateId)) {
            item = PetFactory.CreateHatchedPet(CharId, (uint) templateId);

            return item is not null;
        }

        // The template may be a spell, a missing template or anything else that is not an item.
        item = CoreObjectFactory.FinalizeCoreObject(templateId) as WizClientObjectItem;
        if (item is null) {
            Logger.Warning("Template {TemplateId} is not an item, so it was not added to the inventory of {Wizard} (ID {CharId}).",
                Logger.Args(templateId, PlayerNameBehavior.GetWizardName(), CharId));

            return false;
        }

        item.m_characterId = (GID) CharId;
        CoreObjectFactory.InitializeCoreObjectBehaviors(item, item.m_templateID);

        return true;
    }

    public bool AddItemToInventory(ulong itemId, int primaryColor, int secondaryColor, out WizClientObjectItem item) {
        item = (WizClientObjectItem) CoreObjectFactory.FinalizeCoreObject(itemId);
        item.m_characterId = (GID) CharId;
        item.m_primaryColor = primaryColor;
        item.m_secondaryColor = secondaryColor;

        return AddItemToInventory(item);
    }


    public bool AddItemToInventory(WizClientObjectItem item) {
        if (item is null) {
            Logger.Warning("An item for {Wizard} (ID {CharId}) could not be created, so it was not added to their inventory.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), CharId));

            return false;
        }

        CoreObjectFactory.InitializeCoreObjectBehaviors(item, item.m_templateID);

        return AddInitializedItemToInventory(item);
    }

    public bool AddInitializedItemToInventory(WizClientObjectItem item) {
        if (item is null) {
            Logger.Warning("An item for {Wizard} (ID {CharId}) could not be created, so it was not added to their inventory.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), CharId));

            return false;
        }

        // Ensure that the item is associated with this Wizard.
        item.m_characterId = (GID) CharId;

        var success = InventoryBehavior.AddItem(item);
        if (!success) {
            Logger.Warning("Could not add item {ItemId} to the inventory of {Wizard}.",
                Logger.Args(item.m_globalID, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        return SaveItemsOrRollBack(() => InventoryBehavior.RemoveItem(item), item);
    }

    public bool AddHatchedPetToInventory(uint templateId, out WizClientObjectItem pet) {
        // The pet factory owns the pet's behavior state, so this skips the template
        // re-initialization that AddItemToInventory does.
        pet = PetFactory.CreateHatchedPet(CharId, templateId);
        if (pet is null) {
            return false;
        }

        return AddPetToInventory(pet);
    }

    public bool AddPetToInventory(WizClientObjectItem pet) {
        // Completing the pet first lets the first save store its genes and stats.
        PetProgression.EnsureInitialized(pet);
        if (!InventoryBehavior.AddItem(pet)) {
            Logger.Warning("Could not add pet {ItemId} to the inventory of {Wizard}.",
                Logger.Args(pet.m_globalID, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        return SaveItemsOrRollBack(() => InventoryBehavior.RemoveItem(pet), pet);
    }

    /// <summary>
    /// Finds a pet item among the inventory items and the equipped items.
    /// </summary>
    /// <param name="petItemId">The global id of the pet item.</param>
    /// <returns>The item, or null if the wizard does not have it.</returns>
    public WizClientObjectItem FindPetItem(ulong petItemId)
        => InventoryBehavior?.GetItem(petItemId) ?? EquipmentBehavior?.GetItem(petItemId);

    /// <summary>
    /// Gets the pet item in the pet equipment slot.
    /// </summary>
    /// <returns>The item, or null if no pet is equipped.</returns>
    public WizClientObjectItem GetEquippedPetItem() {
        var petItemId = EquipmentBehavior?.GetEquippedPetId() ?? 0;

        return petItemId == 0 ? null : EquipmentBehavior.GetItem(petItemId);
    }

    /// <summary>
    /// Saves a pet's item behavior to the database.
    /// </summary>
    /// <param name="pet">The pet item.</param>
    /// <returns>True if the stored pet was found and saved.</returns>
    public bool SavePet(WizClientObjectItem pet) {
        if (WizardItemCollection.SavePetBehavior(pet)) {
            return true;
        }

        Logger.Warning("Pet {PetId} of {CharId} is not stored, so its state was not saved.", Logger.Args(pet?.m_globalID.Full, CharId));

        return false;
    }

    public bool RemoveItemFromInventory(ulong itemId) {
        var success = InventoryBehavior.RemoveItem(itemId, out var item);
        if (!success) {
            Logger.Warning("Could not remove item {ItemId} from the inventory of {Wizard}.",
                Logger.Args(itemId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardItemCollection.RemoveItem(CharId, itemId);
        WizardCollection.UpdateCharacterItems(this);

        return true;
    }

    public bool InventoryToEquipmentTransfer(ulong itemId, out List<GameEffectBase> equipEffects, out List<GameEffectBase> unequipEffects) {
        equipEffects = null;
        unequipEffects = null;

        // Remove the item from the inventory.
        if (!InventoryBehavior.RemoveItem(itemId, out var inventoryItem)) {
            Logger.Warning("{Wizard} tried to equip item {ItemId}, which is not in their inventory.", Logger.Args(PlayerNameBehavior.GetWizardName(), itemId));
            return false;
        }

        // Get the template for this item. Using this template we can get the slot this object should be on.
        var template = ItemHelper.GetItemTemplate(inventoryItem);
        var slot = ItemHelper.GetItemSlot(template);
        if (slot is null) {
            InventoryBehavior.AddItem(inventoryItem);
            Logger.Warning("Could not determine equipment slot for item {0} (template {1}).",
                Logger.Args(itemId, inventoryItem.m_templateID));

            return false;
        }

        // Get the item that is currently in the slot, if there is one. We want to remove its effects.
        var replacedItem = EquipmentBehavior.GetItemInSlot(slot.SlotType);
        if (replacedItem != null) {
            if (!EquipmentToInventoryTransfer(replacedItem.m_globalID, out unequipEffects)) {
                InventoryBehavior.AddItem(inventoryItem);
                Logger.Warning("Could not take item {ItemId} out of slot {Slot}.",
                    Logger.Args(replacedItem.m_globalID, slot.SlotType));

                return false;
            }
        }

        // Add the item to the equipment.
        var equipResult = EquipmentBehavior.EquipItem(inventoryItem, slot.SlotType);
        if (!equipResult) {
            InventoryBehavior.AddItem(inventoryItem);
            Logger.Warning("{Wizard} tried to equip item {ItemId}, which is already equipped.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), itemId));

            return false;
        }

        // If this object is a mount, we'll also want to update the mount owner behavior.
        if (slot.SlotType == EquipmentSlotType.Mount) {
            EquipMount(template, inventoryItem);
        }
        if (slot.SlotType == EquipmentSlotType.Deck) {
            InformSpellbookOfNewDeck(template, inventoryItem.m_globalID);
        }
        if (slot.SlotType == EquipmentSlotType.Pet) {
            EquipPet(template, inventoryItem);
        }
        if (slot.SlotType == EquipmentSlotType.PIITeleportEffect) {
            EquipTeleportEffect(inventoryItem);
        }
        if (slot.SlotType == EquipmentSlotType.PIIVictoryDance) {
            EquipVictoryDance(inventoryItem);
        }

        // Persistent save.
        WizardCollection.UpdateCharacterItems(this);

        // Debug log.
        Logger.Debug("{Wizard} equips item {ItemId}.", Logger.Args(PlayerNameBehavior.GetWizardName(), itemId));

        equipEffects = CharacterEffectHelper.AddEffectsToWizard(this, template);

        return true;
    }

    public bool EquipmentToInventoryTransfer(ulong itemId, out List<GameEffectBase> unequipEffects) {
        unequipEffects = null;

        // Get the actual item. We'll also grab the template to remove the effects from the wizard.
        var item = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == itemId);
        if (item is null) {
            Logger.Warning("Tried to unequip item with global id {0} that does not exist in EquippedItems.",
                Logger.Args(itemId));

            return false;
        }

        var template = ItemHelper.GetItemTemplate(item);
        var slot = ItemHelper.GetItemSlot(template);

        // The backpack must have room before the item leaves its slot: an item taken off with nowhere to go was in
        // neither list, and the next save lost it.
        if (!InventoryBehavior.HasInventorySpace(1)) {
            Logger.Information("{Wizard} could not unequip item {ItemId}: their backpack is full.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), itemId));

            return false;
        }

        // Remove the item from the equipment.
        var unequipResult = EquipmentBehavior.UnequipItem(itemId);
        if (!unequipResult) {
            Logger.Warning("{Wizard} tried to unequip item {ItemId}, which is not equipped.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), itemId));

            return false;
        }

        // Add the item to the inventory.
        var invAddResult = InventoryBehavior.AddItem(item);
        if (!invAddResult) {
            // Back into its slot, so it is never in neither list.
            EquipmentBehavior.EquipItem(item, slot.SlotType);
            Logger.Warning("Item {ItemId} could not go into the backpack of {Wizard}, so it stays equipped.",
                Logger.Args(itemId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        unequipEffects = ResetUnequippedSlot(template, slot.SlotType);

        // Persistent save.
        WizardCollection.UpdateCharacterItems(this);

        // Debug log.
        Logger.Debug("{Wizard} unequips item {ItemId}.",
            Logger.Args(PlayerNameBehavior.GetWizardName(), itemId));

        return true;
    }

    /// <summary>
    /// Takes a rental item away, worn or in the backpack. A worn item does not pass through the backpack, so a full backpack cannot block it.
    /// </summary>
    /// <param name="itemId">The global id of the rental item.</param>
    /// <param name="removal">What the caller needs to tell the client; null if the wizard does not have the item.</param>
    /// <returns>False if the wizard has no such item.</returns>
    internal bool RemoveRentalItem(ulong itemId, out RentalRemoval removal) {
        removal = null;

        var worn = EquipmentBehavior.GetItem(itemId);
        var item = worn ?? InventoryBehavior.GetItem(itemId);
        if (item is null) {
            return false;
        }

        removal = worn is null ? RentalRemoval.FromBackpack(item) : UnequipWornRental(item);

        if (InventoryBehavior.HasItem(itemId)) {
            InventoryBehavior.RemoveItem(itemId, out _);
        }

        if (InteriorStowedMountId == itemId) {
            InteriorStowedMountId = 0;
            WizardCollection.UpdateCharacterInteriorStowedMount(this);
        }

        WizardCollection.UpdateCharacterItems(this);

        // A document that outlives a failed delete is not in the id lists, so the rental cannot come back.
        try {
            WizardItemCollection.RemoveItem(CharId, itemId);
        } catch (Exception ex) when (ex is TimeoutException or RavenException) {
            Logger.Error("Failed to delete the document of expired rental {0}: {1}", Logger.Args(itemId, ex.Message));
        }

        return true;
    }

    /// <summary>
    /// Adds an item whose behaviors are initialized to the character's bank and stores it.
    /// </summary>
    /// <param name="item">The item to bank.</param>
    /// <returns>False if the bank is full, already holds the item or the character could not be saved.</returns>
    public bool AddItemToBank(WizClientObjectItem item) {
        if (item is null) {
            Logger.Warning("Cannot add item to the bank because that item does not exist.");

            return false;
        }

        // Ensure that the item is associated with this Wizard.
        item.m_characterId = (GID) CharId;

        if (!StorageBehavior.AddItem(item)) {
            Logger.Warning("Could not add item {ItemId} to the bank of character {CharId}.",
                Logger.Args(item.m_globalID.Full, CharId));

            return false;
        }

        // Persistent save.
        return SaveItemsOrRollBack(() => StorageBehavior.RemoveItem(item), item);
    }

    /// <summary>
    /// Moves a backpack item into the bank. Both lists change in the one write of the wizard document, so the
    /// item is never in two lists or in none. An equipped item has to be unequipped first.
    /// </summary>
    /// <param name="itemId">The global id of the backpack item.</param>
    /// <returns>False, with nothing changed, if the item is not in the backpack, the bank has no room or the save failed.</returns>
    public bool InventoryToBankTransfer(ulong itemId) {
        var item = InventoryBehavior.GetItem(itemId);
        if (item is null) {
            Logger.Warning("Tried to bank item with global id {ItemId} that does not exist in the inventory of character {CharId}.",
                Logger.Args(itemId, CharId));

            return false;
        }

        if (!StorageBehavior.HasRoomFor(item)) {
            Logger.Debug("The bank of character {CharId} is full. Cannot bank item {ItemId}.", Logger.Args(CharId, itemId));

            return false;
        }

        InventoryBehavior.RemoveItem(item);
        if (!StorageBehavior.AddItem(item)) {
            InventoryBehavior.AddItem(item);

            return false;
        }

        // Persistent save.
        return SaveItemsOrRollBack(() => {
            StorageBehavior.RemoveItem(item);
            InventoryBehavior.AddItem(item);
        });
    }

    /// <summary>
    /// Moves a bank item into the backpack. Both lists change in the one write of the wizard document.
    /// </summary>
    /// <param name="itemId">The global id of the bank item.</param>
    /// <returns>False, with nothing changed, if the item is not in the bank, the backpack is full or the save failed.</returns>
    public bool BankToInventoryTransfer(ulong itemId) {
        var item = StorageBehavior.GetItem(itemId);
        if (item is null) {
            Logger.Warning("Tried to take item with global id {ItemId} from the bank of character {CharId}, but it is not there.",
                Logger.Args(itemId, CharId));

            return false;
        }

        if (InventoryBehavior.FreeSlots < 1) {
            Logger.Debug("The inventory of character {CharId} is full. Cannot take item {ItemId} from the bank.", Logger.Args(CharId, itemId));

            return false;
        }

        StorageBehavior.RemoveItem(item);
        if (!InventoryBehavior.AddItem(item)) {
            StorageBehavior.AddItem(item);

            return false;
        }

        // Persistent save.
        return SaveItemsOrRollBack(() => {
            InventoryBehavior.RemoveItem(item);
            StorageBehavior.AddItem(item);
        });
    }

    /// <summary>
    /// Raises the capacity of the bank, see <see cref="ServerWizStorageBehavior.Expand"/>, and saves it. The caller
    /// tells the client with MSG_UPDATEBANKLIMIT.
    /// </summary>
    /// <param name="amount">How much capacity to add.</param>
    /// <returns>False, with the capacity as it was, if the character could not be saved.</returns>
    public bool ExpandBank(int amount) {
        var previous = StorageBehavior.BankLimit;
        StorageBehavior.Expand(amount);

        return SaveItemsOrRollBack(() => StorageBehavior.BankLimit = previous);
    }

    /// <summary>
    /// Sets the capacity of the bank to a value, whatever the expansion ceiling says, and saves it. The caller tells
    /// the client with MSG_UPDATEBANKLIMIT.
    /// </summary>
    /// <param name="limit">The new capacity, 1 or more.</param>
    /// <returns>False, with the capacity as it was, if the limit is below 1 or the character could not be saved.</returns>
    public bool SetBankLimit(int limit) {
        if (limit < 1) {
            return false;
        }

        var previous = StorageBehavior.BankLimit;
        StorageBehavior.BankLimit = limit;

        return SaveItemsOrRollBack(() => StorageBehavior.BankLimit = previous);
    }

    private bool SaveItemsOrRollBack(System.Action rollBack, params WizClientObjectItem[] addedItems) {
        try {
            if (WizardCollection.UpdateCharacterItems(this, addedItems)) {
                return true;
            }
        } catch (Exception ex) {
            Logger.Error("Could not save the items of character {CharId}: {Reason}", Logger.Args(CharId, ex.Message));
        }

        rollBack();

        return false;
    }

    public bool AddSnack(ulong snackTemplateId, out ClientPetSnackItem snackObj) {
        if (PetSnackBehavior.HasSnack(snackTemplateId)) {
            snackObj = PetSnackBehavior.GetSnack(snackTemplateId);
        }
        else {
            snackObj = (ClientPetSnackItem) CoreObjectFactory.FinalizeCoreObject(snackTemplateId);
            snackObj.m_characterId = (GID) CharId;
            snackObj.m_quantity = 1;
        }

        return AddSnack(snackObj);
    }

    public bool AddSnack(ClientPetSnackItem snack) {
        if (snack is null) {
            Logger.Warning("A snack for {Wizard} (ID {CharId}) could not be created, so it was not added to their snack bag.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), CharId));
            return false;
        }

        CoreObjectFactory.InitializeCoreObjectBehaviors(snack, snack.m_templateID);

        // Ensure that the item is associated with this Wizard.
        snack.m_characterId = (GID) CharId;

        var success = PetSnackBehavior.AddSnack(snack);
        if (!success) {
            Logger.Warning("Could not add snack {ItemId} to the snack bag of {Wizard}.",
                Logger.Args(snack.m_globalID, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        if (snack.m_quantity > 1) {
            // Persistent save.
            WizardPetSnackCollection.UpdateSnack(snack);
            WizardCollection.UpdateCharacterItems(this);

            return true;
        }

        // Persistent save.
        WizardPetSnackCollection.AddSnack(snack);
        WizardCollection.UpdateCharacterItems(this);

        return true;
    }

    public bool RemoveSnack(ulong globalId, out ClientPetSnackItem snack)
        => RemoveSnack(globalId, 1, out snack);

    /// <summary>
    /// Takes several snacks out of a stack in the snack bag and saves the bag.
    /// </summary>
    /// <param name="globalId">The global id of the snack stack.</param>
    /// <param name="count">How many snacks to take, at least 1 and at most the stack's quantity.</param>
    /// <param name="snack">The stack after the snacks were taken.</param>
    /// <returns>True if the snacks were taken.</returns>
    public bool RemoveSnack(ulong globalId, int count, out ClientPetSnackItem snack) {
        if (!PetSnackBehavior.RemoveSnack(globalId, count, out snack)) {
            Logger.Warning("Could not remove snack {ItemId} from the snack bag of {Wizard}.",
                Logger.Args(globalId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        if (snack.m_quantity <= 0) {
            // Persistent save.
            WizardPetSnackCollection.RemoveSnack(snack);
            WizardCollection.UpdateCharacterItems(this);

            return true;
        }

        // Persistent save.
        WizardPetSnackCollection.UpdateSnack(snack);
        WizardCollection.UpdateCharacterItems(this);

        return true;
    }

    public bool AddReagent(ulong reagentTemplateId, out ClientReagentItem reagentObj)
        => AddReagents(reagentTemplateId, 1, out reagentObj) > 0;

    /// <summary>
    /// Adds units of a reagent to the reagent bag at once, as many as its stack has room for, with one save of the
    /// stack. Gives the stack, and how many units were added.
    /// </summary>
    public int AddReagents(ulong reagentTemplateId, int count, out ClientReagentItem reagentObj) {
        reagentObj = AlchemyBehavior.GetReagent(reagentTemplateId);
        var adding = Math.Min(count, AlchemyBehavior.ReagentRoom(reagentTemplateId));
        if (adding <= 0) {
            return 0;
        }

        if (reagentObj is null) {
            reagentObj = CoreObjectFactory.FinalizeCoreObject(reagentTemplateId) as ClientReagentItem;
            if (reagentObj is null) {
                Logger.Warning("Reagent {TemplateId} for {Wizard} could not be created, so it was not added to their reagent bag.",
                    Logger.Args(reagentTemplateId, PlayerNameBehavior.GetWizardName()));

                return 0;
            }

            reagentObj.m_characterId = (GID) CharId;
            reagentObj.m_quantity = adding;
            if (!AlchemyBehavior.AddReagent(reagentObj)) {
                return 0;
            }
        } else {
            reagentObj.m_quantity += adding;
        }

        // Persistent save.
        WizardReagentCollection.SaveReagentStack(reagentObj);
        WizardCollection.UpdateCharacterItems(this);

        return adding;
    }

    public bool AddReagent(ClientReagentItem reagent) {
        if (reagent is null) {
            Logger.Warning("A reagent for {Wizard} (ID {CharId}) could not be created, so it was not added to their reagent bag.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), CharId));

            return false;
        }

        // Ensure that the item is associated with this Wizard.
        reagent.m_characterId = (GID) CharId;

        var success = AlchemyBehavior.AddReagent(reagent);
        if (!success) {
            Logger.Warning("Could not add reagent {ItemId} to the reagent bag of {Wizard}.",
                Logger.Args(reagent.m_globalID, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardReagentCollection.AddReagent(reagent);
        WizardCollection.UpdateCharacterItems(this);

        return true;
    }

    public bool RemoveReagent(ulong globalId, out ClientReagentItem reagent, int count = 1) {
        if (!AlchemyBehavior.RemoveReagent(globalId, out reagent, count)) {
            Logger.Warning("Could not remove reagent {ItemId} from the reagent bag of {Wizard}.",
                Logger.Args(globalId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        if (reagent.m_quantity <= 0) {
            // Persistent save.
            WizardReagentCollection.RemoveReagent(reagent);
            WizardCollection.UpdateCharacterItems(this);

            return true;
        }

        // Persistent save.
        WizardReagentCollection.UpdateReagent(reagent);
        WizardCollection.UpdateCharacterItems(this);

        return true;
    }

    public void SetNameOverride(string newName) {
        PlayerNameBehavior.NameOverride = newName;

        // Persistent save.
        WizardCollection.UpdateCharacterNameOverride(this);
    }

    public void SetBadgeOverride(string newBadge) {
        PlayerNameBehavior.BadgeTitle = newBadge;

        // Persistent save.
        WizardCollection.UpdateCharacterBadgeOverride(this);
    }

    public bool LearnSpell(Spell spell) {
        if (SpellbookBehavior.LearnedSpellTemplateIds.Contains(spell.m_templateID)) {
            Logger.Warning("{Wizard} tried to learn spell {SpellId}, which they already know.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), spell.m_templateID));

            return false;
        }

        SpellbookBehavior.AddSpellToBook(spell);

        // Persistent save.
        WizardCollection.LearnSpell(this, spell.m_templateID);

        return true;
    }

    public bool UnlearnSpell(uint spellTemplateId) {
        if (!SpellbookBehavior.LearnedSpellTemplateIds.Contains(spellTemplateId)) {
            Logger.Warning("{Wizard} tried to unlearn spell {SpellId}, which they do not know.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), spellTemplateId));

            return false;
        }

        SpellbookBehavior.RemoveSpellFromBook(spellTemplateId);

        // Persistent save.
        WizardCollection.UnlearnSpell(this, spellTemplateId);

        return true;
    }

    public void AddTemporarySpell(Spell spell) {
        SpellbookBehavior.AddTemporarySpellToBook(spell);
    }

    public void RemoveTemporarySpell(uint spellTemplateId) {
        SpellbookBehavior.RemoveTemporarySpellFromBook(spellTemplateId);
    }

    public bool AddSpellToDeck(uint spellTemplateId, ulong deckId) {
        // Find the actual item in the inventory.
        var item = InventoryBehavior.Items.FirstOrDefault(i => i.m_globalID == deckId);
        if (item is null) {
            // The item may be equipped instead.
            item = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == deckId);
            if (item is null) {
                Logger.Warning("Deck {DeckId} is not in the inventory or equipment of {Wizard}.",
                    Logger.Args(deckId, PlayerNameBehavior.GetWizardName()));

                return false;
            }

            // If the item is equipped, we'll also want to update the spellbook behavior.
            var addedSuccess = SpellbookBehavior.AddSpellToDeck(spellTemplateId);
            if (!addedSuccess) {
                Logger.Debug("Could not add spell {SpellId} to the deck of {Wizard}.",
                    Logger.Args(spellTemplateId, PlayerNameBehavior.GetWizardName()));

                return false;
            }

            WizardItemCollection.AddSpellToDeck(deckId, spellTemplateId);

            return true;
        }

        // Regardless, we'll want to add this spell to the deck item's DeckBehavior.
        if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(item, out var deckBehavior)) {
            Logger.Error("Item {DeckId} of {Wizard} is not a deck.",
                Logger.Args(deckId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        var spellList = deckBehavior.m_spellList ?? [];
        var spellDeckData = spellList.FirstOrDefault(s => s.m_templateID == spellTemplateId);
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

        // Persistent save.
        WizardItemCollection.AddSpellToDeck(deckId, spellTemplateId);

        return true;
    }

    public bool RemoveSpellFromDeck(uint spellTemplateId, ulong deckId) {
        // Find the actual item in the inventory.
        var item = InventoryBehavior.Items.FirstOrDefault(i => i.m_globalID == deckId);
        if (item is null) {
            // The item may be equipped instead.
            item = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == deckId);
            if (item is null) {
                Logger.Warning("Deck {DeckId} is not in the inventory or equipment of {Wizard}.",
                    Logger.Args(deckId, PlayerNameBehavior.GetWizardName()));

                return false;
            }

            // If the item is equipped, we'll also want to update the spellbook behavior.
            var removedSuccess = SpellbookBehavior.RemoveSpellFromDeck(spellTemplateId);
            if (!removedSuccess) {
                Logger.Warning("Could not remove spell {SpellId} from the deck of {Wizard}.",
                    Logger.Args(spellTemplateId, PlayerNameBehavior.GetWizardName()));

                return false;
            }

            WizardItemCollection.RemoveSpellFromDeck(deckId, spellTemplateId);

            return true;
        }

        // Regardless, we'll want to remove this spell from the deck item's DeckBehavior.
        if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(item, out var deckBehavior)) {
            Logger.Error("Item {DeckId} of {Wizard} is not a deck.",
                Logger.Args(deckId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        var spellList = deckBehavior.m_spellList ?? [];
        var spellDeckData = spellList.FirstOrDefault(s => s.m_templateID == spellTemplateId);
        if (spellDeckData is null) {
            Logger.Warning("Spell {SpellId} is not in the deck of {Wizard}.",
                Logger.Args(spellTemplateId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        if (spellDeckData.m_quantity > 1) {
            spellDeckData.m_quantity--;
        }
        else {
            spellList.Remove(spellDeckData);
        }

        // Persistent save.
        WizardItemCollection.RemoveSpellFromDeck(deckId, spellTemplateId);

        return true;
    }

    /// <summary>
    /// Adds a treasure card to a deck, consuming one copy from the player's treasure card book.
    /// </summary>
    /// <param name="spellTemplateId">The template ID of the spell.</param>
    /// <param name="deckId">The global ID of the deck item.</param>
    /// <returns>True if the card was added successfully.</returns>
    public bool AddTreasureCardToDeck(uint spellTemplateId, ulong deckId) {
        // Verify the player owns this treasure card.
        var ownedCount = SpellbookBehavior.TreasureCardCount(spellTemplateId);
        if (ownedCount <= 0) {
            Logger.Warning("{Wizard} tried to add treasure card {SpellId} to a deck but owns none.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), spellTemplateId));

            return false;
        }

        // Use the existing spell-to-deck logic, then consume from the book.
        var addedToDeck = AddSpellToDeck(spellTemplateId, deckId);
        if (!addedToDeck) {
            return false;
        }

        // Consume one copy from the treasure card book.
        SpellbookBehavior.RemoveTreasureCard(spellTemplateId);
        WizardCollection.RemoveTreasureCard(this, spellTemplateId);

        return true;
    }

    /// <summary>
    /// Removes a treasure card from a deck, returning it to the player's treasure card book
    /// (unless <paramref name="destroy"/> is true).
    /// </summary>
    /// <param name="spellTemplateId">The template ID of the spell.</param>
    /// <param name="deckId">The global ID of the deck item.</param>
    /// <param name="destroy">If true, the card is destroyed instead of returned to the book.</param>
    /// <returns>True if the card was removed successfully.</returns>
    public bool RemoveTreasureCardFromDeck(uint spellTemplateId, ulong deckId, bool destroy = false) {
        // Remove from the deck.
        var removedFromDeck = RemoveSpellFromDeck(spellTemplateId, deckId);
        if (!removedFromDeck) {
            return false;
        }

        if (!destroy) {
            // Return the card to the treasure book.
            SpellbookBehavior.AddTreasureCard(spellTemplateId);
            WizardCollection.AddTreasureCard(this, spellTemplateId);
        }

        return true;
    }

    public ObjState EnterState(string stateName)
        => ObjectStateBehavior.SetState(stateName);

    public bool AddDynamod(string zoneName, string clientTag, string modState) {
        DynamodSet ??= new DynamodSet(CharId);

        var dynamod = new Dynamod {
            ZoneName = zoneName,
            ClientTag = clientTag,
            ModState = modState
        };

        var addSuccess = DynamodSet.AddDynamod(dynamod);

        if (!addSuccess) {
            Logger.Warning("Could not add a zone modifier to {Wizard}.",
                Logger.Args(PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        DynamodCollection.UpdateDynamodSet(DynamodSet, dynamod);

        return true;
    }

    public bool RemoveDynamod(string clientTag) {
        if (DynamodSet is null) {
            return false;
        }

        var removeSuccess = DynamodSet.RemoveDynamod(clientTag);

        if (!removeSuccess) {
            return false;
        }

        // Persistent save.
        DynamodCollection.RemoveDynamod(DynamodSet.CharId, clientTag);

        return true;
    }

    public bool AddPendingFriendRequest(ulong characterId) {
        var addSuccess = FriendsBehavior.AddPendingFriendRequest(characterId);
        if (!addSuccess) {
            Logger.Warning("Could not add a pending friend request from character {CharId} for {Wizard}.",
                Logger.Args(characterId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        return true;
    }

    public bool AddOrRepairRelationship(ulong newFriendId) {
        // Create a new relationship. We're then going to add it to the collection. The collection will return
        // an existing, restored relationship if one exists. Otherwise, it'll return what we send it as a parameter.
        var newRelationship = new Relationship {
            FirstPlayerId = this.CharId,
            SecondPlayerId = newFriendId,
            RelationshipId = RandomGen.GenerateGUID(),
            RelationshipEpochInSeconds = (uint) DateTimeOffset.Now.ToUnixTimeSeconds(),
        };
        var newOrExistingRelationship = BuddyRelationshipCollection.AddRelationship(newRelationship);

        // If the relationship epoch is different, this is a restored relationship.
        if (newRelationship.RelationshipEpochInSeconds != newOrExistingRelationship.RelationshipEpochInSeconds) {
            // This is an existing relationship that has now been restored.
            Logger.Debug("{Wizard} has restored a friendship with character {CharId}.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), newFriendId));

            FriendsBehavior.AddOrUpdateRelationship(newOrExistingRelationship);
        }
        else {
            // Otherwise, this is a new relationship.
            Logger.Debug("{Wizard} has added character {CharId} as a friend.",
                Logger.Args(PlayerNameBehavior.GetWizardName(), newFriendId));

            FriendsBehavior.AddOrUpdateRelationship(newRelationship);
        }

        return true;
    }

    public bool AddOrRepairRelationship(Relationship relationship) {
        FriendsBehavior.AddOrUpdateRelationship(relationship);

        return true;
    }

    public bool RemovePendingFriendRequest(ulong friendId) {
        var removeSuccess = FriendsBehavior.RemovePendingFriendRequest(friendId);
        if (!removeSuccess) {
            Logger.Warning("Could not remove the pending friend request from character {CharId} for {Wizard}.",
                Logger.Args(friendId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        return true;
    }

    public bool RemoveFriend(ulong friendId) {
        var relationship = FriendsBehavior.Breakup(friendId);
        if (relationship is null) {
            Logger.Warning("Could not remove friend {CharId} for {Wizard}.",
                Logger.Args(friendId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        BuddyRelationshipCollection.UpdateRelationship(relationship);

        return true;
    }

    public bool IgnorePlayer(ulong playerId) {
        var relationship = FriendsBehavior.Ignore(this.CharId, playerId);
        if (relationship is null) {
            Logger.Warning("Could not ignore character {CharId} for {Wizard}.",
                Logger.Args(playerId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save; use AddRelationship so the row is created when this
        // is the very first interaction between the two characters.
        BuddyRelationshipCollection.AddRelationship(relationship);

        return true;
    }

    public bool UnignorePlayer(ulong playerId) {
        var relationship = FriendsBehavior.Unignore(playerId);
        if (relationship is null) {
            Logger.Warning("Could not unignore character {CharId} for {Wizard}.",
                Logger.Args(playerId, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        BuddyRelationshipCollection.UpdateRelationship(relationship);

        return true;
    }

    public bool AddQuest(QuestInstance quest) {
        var addSuccess = QuestBehavior.AddQuest(quest);
        if (!addSuccess) {
            Logger.Warning("Could not add quest {Quest} for {Wizard}.",
                Logger.Args(quest.QuestName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.AddQuestInstance(quest);

        return true;
    }

    public bool RemoveQuest(string questName) {
        var removeSuccess = QuestBehavior.RemoveQuest(questName);
        if (!removeSuccess) {
            Logger.Warning("Could not remove quest {Quest} for {Wizard}.",
                Logger.Args(questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.RemoveQuestInstance(CharId, questName);

        return true;
    }

    public bool HasQuest(string questName)
        => QuestBehavior.HasQuest(questName);

    public bool HasCompletedQuest(string questName)
        => QuestBehavior.HasCompletedQuest(questName);

    public bool CompleteQuest(string questName) {
        var questStatus = QuestBehavior.CompleteQuest(questName);
        if (!questStatus) {
            Logger.Warning("Could not mark quest {Quest} as completed for {Wizard}.",
                Logger.Args(questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.RemoveQuestInstance(CharId, questName);

        return questStatus;
    }

    public bool StartQuestGoal(string questName, string goalName) {
        var startSuccess = QuestBehavior.StartQuestGoal(questName, goalName);
        if (!startSuccess) {
            Logger.Warning("Could not start goal {Goal} of quest {Quest} for {Wizard}.",
                Logger.Args(goalName, questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        var questId = QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q is not null && q.QuestName == questName).ID;
        if (questId is 0) {
            Logger.Error("Quest {Quest} has no quest id for {Wizard}.",
                Logger.Args(questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.StartQuestGoal(questId, goalName);

        return true;
    }

    public bool IncrementQuestGoal(string questName, string goalName) {
        var incrementSuccess = QuestBehavior.IncrementQuestGoal(questName, goalName);
        if (!incrementSuccess) {
            Logger.Warning("Could not advance goal {Goal} of quest {Quest} for {Wizard}.",
                Logger.Args(goalName, questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        var questId = QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q is not null && q.QuestName == questName).ID;
        if (questId is 0) {
            Logger.Error("Quest {Quest} has no quest id for {Wizard}.",
                Logger.Args(questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.IncrementQuestGoal(questId, goalName);

        return true;
    }

    public bool CompleteQuestGoal(string questName, string goalName) {
        var completeSuccess = QuestBehavior.CompleteQuestGoal(questName, goalName);
        if (!completeSuccess) {
            Logger.Warning("Could not complete goal {Goal} of quest {Quest} for {Wizard}.",
                Logger.Args(goalName, questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        var questId = QuestBehavior.CurrentQuestInstances
            .FirstOrDefault(q => q is not null && q.QuestName == questName).ID;
        if (questId is 0) {
            Logger.Error("Quest {Quest} has no quest id for {Wizard}.",
                Logger.Args(questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);
        QuestInstanceCollection.CompleteQuestGoal(questId, goalName);

        return true;
    }

    public bool RemoveRegistryValue(string key) {
        if (!QuestBehavior.HasRegistryValue(key)) {
            return true;
        }

        if (!QuestBehavior.RemoveRegistryValue(key)) {
            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public bool RemoveQuestRegistryValue(string questName, string key) {
        if (!QuestBehavior.HasQuestRegistryValue(questName, key)) {
            return true;
        }

        if (!QuestBehavior.RemoveQuestRegistryValue(questName, key)) {
            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public bool HasRegistryValue(string key)
        => QuestBehavior.HasRegistryValue(key);

    public bool HasQuestRegistryValue(string questName, string key)
        => QuestBehavior.HasQuestRegistryValue(questName, key);

    public ulong GetRegistryValue(string key)
        => QuestBehavior.GetRegistryValue(key);

    public ulong GetQuestRegistryValue(string questName, string key)
        => QuestBehavior.GetQuestRegistryValue(questName, key);

    public bool SetRegistryValue(string key, ulong value) {
        var setSuccess = QuestBehavior.SetRegistryValue(key, value);
        if (!setSuccess) {
            Logger.Warning("Could not set registry value {Key} for {Wizard}.",
                Logger.Args(key, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public bool SetQuestRegistryValue(string questName, string key, ulong value) {
        var setSuccess = QuestBehavior.SetQuestRegistryValue(questName, key, value);
        if (!setSuccess) {
            Logger.Warning("Could not set registry value {Key} of quest {Quest} for {Wizard}.",
                Logger.Args(key, questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public bool IncrementRegistryValue(string key) {
        var incrementSuccess = QuestBehavior.IncrementRegistryValue(key);
        if (!incrementSuccess) {
            Logger.Warning("Could not increment registry value {Key} for player {PlayerName}.",
                Logger.Args(key, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public bool IncrementQuestRegistryValue(string questName, string key) {
        var incrementSuccess = QuestBehavior.IncrementQuestRegistryValue(questName, key);
        if (!incrementSuccess) {
            Logger.Warning("Could not increment quest registry value {Key} for quest {QuestName} for player {PlayerName}.",
                Logger.Args(key, questName, PlayerNameBehavior.GetWizardName()));

            return false;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterQuestBehavior(this);

        return true;
    }

    public void UpdatePotions(Single newPotionCharge, Single newPotionMax) {
        GameStats.m_potionCharge = newPotionCharge;
        GameStats.m_potionMax = newPotionMax;

        // Persistent save.
        WizardCollection.UpdateCharacterGameStats(this);
    }

    internal void AfterDatabaseLoad() {
        AfterDatabaseLoadStorageBehavior();
        AfterDatabaseLoadTeleportEffect();
        AfterDatabaseLoadVictoryDance();
        AfterDatabaseLoadWizardGameStats();
        AfterDatabaseLoadSpellbookBehavior();
        AfterDatabaseloadMountOwnerBehavior();
        AfterDatabaseLoadPetOwnerBehavior();
        AfterDatabaseLoadPets();
        AfterDatabaseLoadAlchemyBehavior();
        AfterDatabaseLoadQuestBehavior();
        AfterDatabaseLoadRentals();

        ObjectStateBehavior ??= new ServerObjectStateBehavior("PlayerMobileStates");
        FriendsBehavior ??= new ServerFriendBehavior();
        QuestBehavior ??= new ServerQuestBehavior();
        DynamodSet ??= new DynamodSet(CharId);
    }

    private void EquipTeleportEffect(WizClientObjectItem item) {
        var templateId = (uint) item.m_templateID;
        MagicSchoolBehavior.EquippedTeleportEffect = templateId;
        GameStats.m_equippedTeleportEffect = templateId;

        if (HasInitializedGameObject && CoreObjectFactory.FindBehaviorInstance<ClientMagicSchoolBehavior>(GameObject, out var schoolBehavior)) {
            schoolBehavior.m_equippedTeleportEffect = templateId;
        }

        WizardCollection.UpdateCharacterTeleportEffect(this);
    }

    private void UnequipTeleportEffect() {
        MagicSchoolBehavior.EquippedTeleportEffect = 0;
        GameStats.m_equippedTeleportEffect = 0;

        if (HasInitializedGameObject && CoreObjectFactory.FindBehaviorInstance<ClientMagicSchoolBehavior>(GameObject, out var schoolBehavior)) {
            schoolBehavior.m_equippedTeleportEffect = 0;
        }

        WizardCollection.UpdateCharacterTeleportEffect(this);
    }

    private void AfterDatabaseLoadTeleportEffect() {
        var idInSlot = EquipmentBehavior?.SlotList?.FirstOrDefault(s => s.SlotType == EquipmentSlotType.PIITeleportEffect)?.ItemId;
        if (idInSlot is null) {
            MagicSchoolBehavior.EquippedTeleportEffect = 0;
            GameStats.m_equippedTeleportEffect = 0;
            return;
        }

        var teleportItem = EquipmentBehavior.EquippedItems?.FirstOrDefault(i => i.m_globalID == idInSlot);
        var templateId = teleportItem is not null ? (uint) teleportItem.m_templateID : 0u;
        MagicSchoolBehavior.EquippedTeleportEffect = templateId;
        GameStats.m_equippedTeleportEffect = templateId;
    }

    private void EquipVictoryDance(WizClientObjectItem item) {
        var templateId = (uint) item.m_templateID;
        if (WizardAvatar is not null) {
            WizardAvatar.m_afterCombatVictoryDance = templateId;
        }

        if (HasInitializedGameObject && CoreObjectFactory.FindBehaviorInstance<WizardCharacterBehavior>(GameObject, out var avatarBehavior)) {
            avatarBehavior.m_afterCombatVictoryDance = templateId;
        }

        WizardCollection.UpdateCharacterVictoryDance(this);
    }

    private void UnequipVictoryDance() {
        if (WizardAvatar is not null) {
            WizardAvatar.m_afterCombatVictoryDance = 0;
        }

        if (HasInitializedGameObject && CoreObjectFactory.FindBehaviorInstance<WizardCharacterBehavior>(GameObject, out var avatarBehavior)) {
            avatarBehavior.m_afterCombatVictoryDance = 0;
        }

        WizardCollection.UpdateCharacterVictoryDance(this);
    }

    private void AfterDatabaseLoadVictoryDance() {
        var idInSlot = EquipmentBehavior?.SlotList?.FirstOrDefault(s => s.SlotType == EquipmentSlotType.PIIVictoryDance)?.ItemId;
        if (idInSlot is null) {
            if (WizardAvatar is not null) {
                WizardAvatar.m_afterCombatVictoryDance = 0;
            }
            return;
        }

        var danceItem = EquipmentBehavior.EquippedItems?.FirstOrDefault(i => i.m_globalID == idInSlot);
        var templateId = danceItem is not null ? (uint) danceItem.m_templateID : 0u;
        if (WizardAvatar is not null) {
            WizardAvatar.m_afterCombatVictoryDance = templateId;
        }
    }

    private void EquipMount(WizItemTemplate template, WizClientObjectItem item) {
        var mountEquipSuccess = MountOwnerBehavior.EquipMount(template, item);
        if (!mountEquipSuccess) {
            Logger.Warning("Could not equip mount {Mount} on {Wizard}.",
                Logger.Args(template.m_objectName, PlayerNameBehavior.GetWizardName()));

            return;
        }

        // Persistent save.
        WizardCollection.UpdateCharacterMount(this);
    }

    private RentalRemoval UnequipWornRental(WizClientObjectItem item) {
        var template = ItemHelper.GetItemTemplate(item);
        var slotType = ItemHelper.GetItemSlot(template).SlotType;
        var slotIndex = EquipmentBehavior.GetSlotOfItem(item.m_globalID);
        EquipmentBehavior.UnequipItem(item.m_globalID);
        var removedEffects = ResetUnequippedSlot(template, slotType);

        return new RentalRemoval(true, slotType, slotIndex, removedEffects, item.m_templateID.Full);
    }

    private List<GameEffectBase> ResetUnequippedSlot(WizItemTemplate template, EquipmentSlotType slotType) {
        // If this object is a mount, we'll also want to update the mount owner behavior.
        if (slotType == EquipmentSlotType.Mount) {
            UnequipMount();
        }
        if (slotType == EquipmentSlotType.Pet) {
            UnequipPet();
        }
        if (slotType == EquipmentSlotType.PIITeleportEffect) {
            UnequipTeleportEffect();
        }
        if (slotType == EquipmentSlotType.PIIVictoryDance) {
            UnequipVictoryDance();
        }

        return CharacterEffectHelper.RemoveEffectsFromWizard(this, template);
    }

    private void UnequipMount() {
        MountOwnerBehavior.UnequipMount();

        // Persistent save.
        WizardCollection.UpdateCharacterMount(this);
    }

    private void EquipPet(WizItemTemplate template, WizClientObjectItem item) {
        PetOwnerBehavior.EquipPet(template, item);

        // Persistent save.
        WizardCollection.UpdateCharacterPetOwnerBehavior(this);
    }

    private void UnequipPet() {
        PetOwnerBehavior.UnequipPet();

        // Persistent save.
        WizardCollection.UpdateCharacterPetOwnerBehavior(this);
    }

    private void InformSpellbookOfNewDeck(WizItemTemplate template, ulong deckGlobalId) {
        // The caller of this method has already equipped the deck to the player.
        // This method just updates the spellbook behavior to reflect the new deck.

        // Get the actual item from equipment.
        var deckItem = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == deckGlobalId);
        if (deckItem is null) {
            Logger.Error("Deck {DeckId} is not equipped.",
                Logger.Args(deckGlobalId));

            return;
        }

        // Get the deck behavior.
        if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(deckItem, out var deckBehavior)) {
            Logger.Error("Item {DeckId} is not a deck.",
                Logger.Args(deckGlobalId));

            return;
        }

        var deckEquipSuccess = SpellbookBehavior.EquipDeck(template, deckBehavior);
        if (!deckEquipSuccess) {
            Logger.Warning("Could not equip deck {Deck} on {Wizard}.",
                Logger.Args(template.m_objectName, PlayerNameBehavior.GetWizardName()));

            return;
        }
    }

    private void InitializeDefaultInventory()
        => InventoryBehavior = new ServerWizInventoryBehavior {
            Items = [],
            InventoryItemIds = []
        };

    private void InitializeDefaultStorage()
        => StorageBehavior = new ServerWizStorageBehavior();

    private void AfterDatabaseLoadStorageBehavior() {
        // Characters stored before the bank existed have no storage behavior yet.
        StorageBehavior ??= new ServerWizStorageBehavior();
    }

    /// <summary>
    /// Adds the starter kit items (config-driven) to the inventory and database.
    /// Called on first attach: in the tutorial, or on first login when the tutorial is disabled.
    /// </summary>
    public List<WizClientObjectItem> GrantStarterItems(IEnumerable<ulong> templateIds) {
        var itemsToAdd = new List<WizClientObjectItem>();
        foreach (var templateId in templateIds) {
            var cObj = (WizClientObjectItem) CoreObjectFactory.FinalizeCoreObject(templateId);
            CoreObjectFactory.InitializeCoreObjectBehaviors(cObj, templateId);
            cObj.m_characterId = (GID) CharId;

            itemsToAdd.Add(cObj);
            InventoryBehavior.InventoryItemIds.Add(cObj.m_globalID);
            InventoryBehavior.Items.Add(cObj);
        }

        // The default pet must be created through the pet factory.
        var defaultPet = PetFactory.CreateHatchedPet(CharId, _defaultPetTemplateId);
        if (defaultPet is null) {
            Logger.Error("Could not create the starting pet (template {TemplateId}) for character {CharId}.",
                Logger.Args(_defaultPetTemplateId, CharId));
        }
        else {
            PetProgression.EnsureInitialized(defaultPet);

            // Add pet to inventory.
            itemsToAdd.Add(defaultPet);
            InventoryBehavior.InventoryItemIds.Add(defaultPet.m_globalID);
            InventoryBehavior.Items.Add(defaultPet);
        }

        // This is a different method that bulk uploads items to the database.
        var success = WizardItemCollection.AddDefaultItems(itemsToAdd);
        if (!success) {
            Logger.Error("Could not save the starting items of character {CharId} to the database.",
                Logger.Args(CharId));
        }

        WizardCollection.UpdateCharacterItems(this);

        return itemsToAdd;
    }

    private void InitializeDefaultEquipment()
        => EquipmentBehavior = new ServerWizEquipmentBehavior {
            SlotList = [],
            EquippedItemIds = [],
            EquippedItems = [],
        };

    private void InitializePlayerName(uint nameIndices) {
        PlayerNameBehavior = new ServerWizPlayerNameBehavior {
            NameIndices = nameIndices,
            UseRank = false,
            Gender = WizardAvatar.m_eGender,
            Race = WizardAvatar.m_eRace,
            ChatPermissions = 0,
            PvpIconId = 0,
            LocaleId = 0,
            FriendlyPlayer = false,
            Volunteer = false,
            GuildName = 0,
        };
    }

    private void InitializeMagicSchoolBehavior(MagicSchool school, byte level) {
        MagicSchoolBehavior = new ServerMagicSchoolBehavior {
            MagicSchool = school,
            ExperiencePoints = 0,
            Level = level,
            TrainingPoints = 0,
            OverflowXp = 0,
            LevelIsLocked = 0,
            EquippedTeleportEffect = 0,
        };
    }

    private void InitializeSpellbookBehavior() {
        SpellbookBehavior = new ServerWizSpellbookBehavior();
    }

    private void AfterDatabaseLoadRentals() {
        // A stored 0 predates the not-started default, and the client would show it as a started timer.
        foreach (var (_, behavior) in RentalItems.Enumerate(this)) {
            if (behavior.m_expireTime == 0) {
                behavior.m_expireTime = RentalItems.UNSET;
            }
        }
    }

    private void InitializeDefaultPetSnackBehavior() {
        PetSnackBehavior = new ServerPetSnackBehavior() {
            Snacks = [],
            SnackItemIds = []
        };
    }

    private void AfterDatabaseLoadSpellbookBehavior() {
        // Find the deck in our equipment.
        var idInSlot = EquipmentBehavior.SlotList.FirstOrDefault(s => s.SlotType == EquipmentSlotType.Deck)?.ItemId;
        if (idInSlot is null) {
            // Normal behavior; we just don't have a deck equipped.
            return;
        }

        // Get the actual item.
        var deckItem = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == idInSlot);
        if (deckItem is null) {
            Logger.Error("Deck {DeckId} is not equipped.",
                Logger.Args(idInSlot));

            return;
        }

        // Get the deck behavior.
        if (!CoreObjectFactory.FindBehaviorInstance<DeckBehavior>(deckItem, out var deckBehavior)) {
            Logger.Error("Item {DeckId} is not a deck.",
                Logger.Args(idInSlot));

            return;
        }

        // Get the template. This gives us information like the max instance count, what school the deck is, etc.
        var deckTemplate = CoreObjectFactory.GetCoreTemplate(deckItem.m_templateID);
        if (deckTemplate is null) {
            Logger.Error("Deck {DeckId} has no template.",
                Logger.Args(idInSlot));

            return;
        }

        // Get the DeckBehaviorTemplate within the deck template.
        if (deckTemplate.m_behaviors.FirstOrDefault(b => b is DeckBehaviorTemplate) is not DeckBehaviorTemplate deckBehaviorTemplate) {
            Logger.Error("The template of deck {DeckId} is not a deck template.",
                Logger.Args(idInSlot));

            return;
        }

        // Finally, initialize the spellbook behavior with the deck behavior.
        SpellbookBehavior.InitializeProperties(deckBehaviorTemplate);
        SpellbookBehavior.InitializeSpells(deckBehavior);
    }

    private void InitializeMountOwnerBehavior() {
        MountOwnerBehavior = new ServerMountOwnerBehavior();
    }

    private void AfterDatabaseloadMountOwnerBehavior() {
        // FOund our mount in the equipment.
        var idInSlot = EquipmentBehavior.SlotList.FirstOrDefault(s => s.SlotType == EquipmentSlotType.Mount)?.ItemId;
        if (idInSlot is null) {
            // Normal behavior; we just don't have a mount equipped.
            return;
        }

        // Get the actual item.
        var mountItem = EquipmentBehavior.EquippedItems.FirstOrDefault(i => i.m_globalID == idInSlot);
        if (mountItem is null) {
            Logger.Error("Mount {ItemId} is not equipped.",
                Logger.Args(idInSlot));

            return;
        }

        // Get the template for this item.
        var mountTemplate = ItemHelper.GetItemTemplate(mountItem);
        MountOwnerBehavior.EquipMount(mountTemplate, mountItem);
    }

    private void InitializeWizardGameStats(MagicSchool school, byte level) {
        GameStats = new ServerWizGameStats(school, level);
        CharacterHelper.RecalculateGameStats(this);

        GameStats.m_currentHitpoints = GameStats.m_baseHitpoints;
        GameStats.m_currentMana = GameStats.m_baseMana;
    }

    private void InitializePetOwnerBehavior() {
        PetOwnerBehavior = new ServerPetOwnerBehavior {
            MaxSlots = 1
        };
        PetOwnerBehavior.SetEnergy(GameStats.m_energyMax);
    }

    private void InitializeAlchemyBehavior() {
        AlchemyBehavior = new ServerAlchemyBehavior() {
            Reagents = [],
            Recipes = [],
            CraftingSlots = [],
            ReagentItemIds = []
        };
    }

    private bool TryCompletePet(WizClientObjectItem pet) {
        try {
            return PetProgression.EnsureInitialized(pet);
        } catch (Exception ex) {
            Logger.Error("Could not complete pet {PetId} of {CharId}: {Message}", Logger.Args(pet.m_globalID.Full, CharId, ex.Message));

            return false;
        }
    }

    private void AfterDatabaseLoadPets() {
        List<WizClientObjectItem> completedPets = [.. (InventoryBehavior?.Items ?? []).Concat(EquipmentBehavior?.EquippedItems ?? []).Where(TryCompletePet)];

        if (completedPets.Count == 0) {
            return;
        }

        try {
            var saved = WizardItemCollection.SavePetBehaviors(CharId, completedPets);
            if (saved != completedPets.Count) {
                Logger.Warning("Completed {Count} pets of {CharId}, but only {Saved} are stored.", Logger.Args(completedPets.Count, CharId, saved));
            }
        } catch (Exception ex) {
            Logger.Error("Could not save the completed pets of {CharId}: {Message}", Logger.Args(CharId, ex.Message));
        }
    }

    private void AfterDatabaseLoadPetOwnerBehavior() {
        var maxEnergy = GameStats.m_energyMax;

        if (PetOwnerBehavior is null) {
            PetOwnerBehavior = new ServerPetOwnerBehavior();
            PetOwnerBehavior.SetEnergy(maxEnergy);

            return;
        }

        // Rebuild runtime MorphingSlots from persisted Eggs DTO.
        PetOwnerBehavior.RebuildRuntimeSlots();

        // If the last energy tick is in the future, don't bother.
        if (PetOwnerBehavior.LastEnergyTickEpoch > DateTimeOffset.UtcNow.ToUnixTimeSeconds()) {
            return;
        }

        // Deduce how much energy has been regained since the last tick.
        var energyTickIntervalInSeconds = PetOwnerBehavior.EnergyTickIntervalInSeconds;
        var lastEnergyTickEpoch = PetOwnerBehavior.LastEnergyTickEpoch;
        var currentTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var timeDifference = currentTime - lastEnergyTickEpoch;
        var energyRegained = timeDifference / energyTickIntervalInSeconds;

        // If the player has regained more energy than their max, set it to the max.
        var newEnergy = PetOwnerBehavior.Energy + energyRegained > maxEnergy
            ? maxEnergy
            : (int) (PetOwnerBehavior.Energy + energyRegained);
        if (newEnergy == PetOwnerBehavior.Energy) {
            PetOwnerBehavior.SetEnergy(newEnergy);

            return;
        }

        UpdateEnergy(newEnergy);
    }

    private void AfterDatabaseLoadWizardGameStats() {
        var highestLevelWizard = Account.GetHighestLevelWizard();
        var highestLevelOnAcc = highestLevelWizard.MagicSchoolBehavior.Level;

        GameStats.Level = MagicSchoolBehavior.Level;
        GameStats.MagicSchool = MagicSchoolBehavior.MagicSchool;
        GameStats.m_schoolID = (uint) MagicSchoolBehavior.MagicSchool;
        GameStats.m_highestCharacterLevelOnAccount = highestLevelOnAcc;

        CharacterHelper.RecalculateGameStats(this);
    }

    private void AfterDatabaseLoadAlchemyBehavior()
        => AlchemyBehavior ??= new ServerAlchemyBehavior() {
            Reagents = [],
            Recipes = [],
            CraftingSlots = [],
            ReagentItemIds = []
        };

    private void AfterDatabaseLoadQuestBehavior() {
        QuestBehavior ??= new ServerQuestBehavior();

        // Ensure that we have no duplicate quest instances active and remove completed quests.
        var uniqueQuests = new List<QuestInstance>();
        foreach (var quest in QuestBehavior.CurrentQuestInstances.ToList()) {
            // Remove duplicate quests.
            if (uniqueQuests.Any(q => q.QuestName == quest.QuestName)) {
                Logger.Warning("Quest {Quest} appears twice for {Wizard}, so the copy is removed.",
                    Logger.Args(quest.QuestName, PlayerNameBehavior.GetWizardName()));

                QuestBehavior.CurrentQuestInstances.Remove(quest);
                QuestInstanceCollection.RemoveQuestInstance(quest.ID);

                continue;
            }

            // Remove completed quests. A dungeon quest is run again and again, its "Complete" entry counting the runs,
            // so a run underway is kept (dropping it gave the quest out afresh on every floor of the second run).
            if (QuestBehavior.HasCompletedQuest(quest.QuestName) && !DungeonQuestIndex.IsDungeonQuest(quest.QuestName)) {
                QuestBehavior.CurrentQuestInstances.Remove(quest);
                QuestInstanceCollection.RemoveQuestInstance(CharId, quest.QuestName);

                continue;
            }

            uniqueQuests.Add(quest);
        }

        QuestBehavior.CurrentQuestInstances = uniqueQuests;

        // Prune stale quest IDs whose instance docs were removed above, and persist.
        var questIdsBefore = QuestBehavior.CurrentQuestIDs.ToList();
        QuestBehavior.CurrentQuestIDs.Clear();
        QuestBehavior.CurrentQuestIDs.AddRange(uniqueQuests.Select(q => q.ID));
        if (questIdsBefore.SequenceEqual(QuestBehavior.CurrentQuestIDs)) {
            return;
        }

        WizardCollection.UpdateCharacterQuestBehavior(this);
    }

    public void UnlockCustomEmote(int emoteBit) {
        if (emoteBit < 0 || emoteBit >= 96) {
            return;
        }

        if (emoteBit < 32) {
            GameStats.m_purchasedCustomEmotes1 |= (1u << emoteBit);
        }
        else if (emoteBit < 64) {
            GameStats.m_purchasedCustomEmotes2 |= (1u << (emoteBit - 32));
        }
        else {
            GameStats.m_purchasedCustomEmotes3 |= (1u << (emoteBit - 64));
        }

        WizardCollection.UpdateCharacterGameStats(this);
    }

    public int CountEmotesUnlocked() {
        return BitOperations.PopCount(GameStats.m_purchasedCustomEmotes1)
         + BitOperations.PopCount(GameStats.m_purchasedCustomEmotes2)
         + BitOperations.PopCount(GameStats.m_purchasedCustomEmotes3);
    }

    public void UnlockCustomTeleportEffect(int emoteBit) {
        if (emoteBit < 0 || emoteBit >= 96) {
            return;
        }

        if (emoteBit < 32) {
            GameStats.m_purchasedCustomTeleportEffects1 |= (1u << emoteBit);
        }
        else if (emoteBit < 64) {
            GameStats.m_purchasedCustomTeleportEffects2 |= (1u << (emoteBit - 32));
        }
        else {
            GameStats.m_purchasedCustomTeleportEffects3 |= (1u << (emoteBit - 64));
        }

        WizardCollection.UpdateCharacterGameStats(this);
    }

    public int CountTeleportEffectsUnlocked() {
        return BitOperations.PopCount(GameStats.m_purchasedCustomTeleportEffects1)
             + BitOperations.PopCount(GameStats.m_purchasedCustomTeleportEffects2)
             + BitOperations.PopCount(GameStats.m_purchasedCustomTeleportEffects3);
    }
}
