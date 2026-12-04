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
 * HOUSING SERVICE
 * ========================================================================
 *
 * PURPOSE:
 * Sends a house's furniture to the client when the player enters it, and keeps the client's copy in step
 * with the house while the player decorates.
 *
 * USAGE EXAMPLE:
 * Internal service handling housing messages within the game server session.
 *
 * NOTE:
 * - Furniture is not a zone entity. The client builds every placed object from a blob the server sends, and
 *   later edits arrive as small versioned patches. The blob and the patches are built here, from the stored
 *   items, with the generated Imcodec types; the house is in Game/Housing.
 * - The service counts the player into the house at MSG_PRELOGIN and out when the session ends.
 * - A blob request that names the attic is left to AtticService. The house has a blob for plain objects, one for pets and one for
 *   mounts; a pet or a mount is placed as a custom entry that carries its look.
 * - Only the owner decorates. A visitor sees the same blob and patches, and every edit they send is refused as forged.
 * - An object that is placed keeps the item document of its backpack item, and the house holds the id, so a pick up gives back
 *   the same item.
 * - Picking up every object moves them into the owner's attic, so the service is a viewer of the attic as well. The house
 *   and the attic are written in one transaction by Game/Housing/HousePickUpAll.
 *
 * TODO:
 *
 * Created by: Jay
 * Version: KALI 1.0
 * Last Updated: 11/27/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.Gardening;
using Imlight.CoreLib.Game.Housing.Access;
using Imlight.CoreLib.Game.Housing.Attics;
using Imlight.CoreLib.Game.Housing.Houses;
using Imlight.CoreLib.Game.Housing.Items;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Services;

internal class HousingService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const string OBJECT_PROMPT_TIMER = "house-object-prompt";
    private static readonly TimeSpan OBJECT_PROMPT_INTERVAL = TimeSpan.FromSeconds(0.5);
    private const string GARDEN_GROWTH_TIMER = "garden-growth";
    private static readonly TimeSpan GARDEN_GROWTH_INTERVAL = TimeSpan.FromSeconds(10);
    private const string GARDEN_REGROW_TIMER = "garden-regrow";
    private static readonly TimeSpan GARDEN_FADE_DELAY = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan GARDEN_LOAD_DELAY = TimeSpan.FromSeconds(3);
    private const float OBJECT_PROMPT_RADIUS = 200f;
    // A house object's global id: (the zone's server proc id << 48) | (9 << 40) | its entry's id, as the client builds it
    // (HousingGids; the proc id is the DynamicServerProcID of MSG_LOGINCOMPLETE).

    // The house objects whose interaction this player is offered now.
    private readonly HashSet<ulong> _promptedObjects = [];

    private const uint STATUS_LIST_ELIGIBLE = 0;
    private const uint STATUS_ADD = 1;
    private const uint STATUS_REMOVE = 2;
    private const uint STATUS_LIST_DECORATORS = 3;
    private const uint STATUS_DECORATE = 4;

    private HouseState _house;
    private readonly List<WIZARDHOUSING_50_PROTOCOL.MSG_PATCHGARDENING> _pendingGardenAdds = [];
    private readonly List<WIZARDHOUSING_50_PROTOCOL.MSG_PATCHGARDENING> _pendingGardenFlags = [];
    private readonly AtticViewer _atticViewer = new();

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new HousingService(parentActor));

    protected override void OnPreDispose() {
        LeaveHouse();
        _atticViewer.Release();
        base.OnPreDispose();
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PRELOGIN))]
    private void ReceivePreLogin(ZONE_102_PROTOCOL.MSG_PRELOGIN message) {
        LeaveHouse();

        var wizard = GetActiveWizard();
        if (wizard.AttachedLotGid == 0) {
            return;
        }

        if (!HouseRegistry.TryEnter(wizard.AttachedLotGid, out var house)) {
            Logger.Warning("Character {CharId} attached to lot {LotGid}, which is not a house.",
                Logger.Args(wizard.CharId, wizard.AttachedLotGid));

            return;
        }

        _house = house;
        _promptedObjects.Clear();
        Timers.StartPeriodicTimer(OBJECT_PROMPT_TIMER, new CHARACTER_103_PROTOCOL.MSG_HOUSEOBJECTPROMPTTICK(), OBJECT_PROMPT_INTERVAL);
        Timers.StartPeriodicTimer(GARDEN_GROWTH_TIMER, new CHARACTER_103_PROTOCOL.MSG_GARDENGROWTHTICK(), GARDEN_GROWTH_INTERVAL);

        // The plants grow while nobody is in the house, but their needs come only while it is loaded: the garden is brought up
        // to now, its overdue needs rolled again, before the client is told its revision.
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        house.ChangeGarden(plot => GardenGrowth.Grow(plot, now, loaded: false), now);

        // The client compares this with its cached copy and asks for the blob only when they differ.
        var request = new BlobRequest {
            m_type = HousingBlobs.BLOB_TYPE,
            m_associatedGID = house.LotGid,
            m_blobRequestObjectList = [.. HousingItems.LiveSubTypes.Select(subType => BlobRequestOf(house.Snapshot(subType))),
                                       GardenBlob.RequestOf(house.Garden())],
        };
        SendToSocket(new WIZARDHOUSING_50_PROTOCOL.MSG_REQUEST_BLOBS { Data = HousingBlobs.Serialize(request) });
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_REQUEST_BLOBS))]
    private void ReceiveRequestBlobs(WIZARDHOUSING_50_PROTOCOL.MSG_REQUEST_BLOBS message) {
        var wizard = GetActiveWizard();
        if (!HousingBlobs.TryParseRequest(message.Data, out var request)) {
            Logger.Warning("Character {CharId} sent a malformed blob request.", Logger.Args(wizard.CharId));

            return;
        }

        // The attic has blobs of its own, which AtticService answers.
        if (wizard.AtticContainerGid != 0 && request.m_associatedGID == wizard.AtticContainerGid) {
            return;
        }

        var house = _house;
        if (house is null) {
            Logger.Warning("Character {CharId} requested house blobs outside a house.", Logger.Args(wizard.CharId));

            return;
        }

        // The version, count and user data in the request are the client's cache state, or 0 in a resync. Neither
        // decides what is sent.
        var subTypes = RequestedSubTypes(request, house.LotGid);
        if (subTypes.Count == 0) {
            Logger.Warning("Character {CharId} requested blobs that are not blobs of lot {LotGid}.",
                Logger.Args(wizard.CharId, house.LotGid));

            return;
        }

        foreach (var subType in subTypes) {
            if (subType == GardenBlob.SUB_TYPE) {
                SendGardenBlob(house);
            } else {
                SendBlob(house, subType);
            }
        }

        if (house.OwnerCharId != wizard.CharId && house.IsDecorator(wizard.CharId)) {
            SendDecoratorInventory(house);
        }
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_PLACEHOUSINGOBJECT))]
    private void ReceivePlaceHousingObject(WIZARDHOUSING_50_PROTOCOL.MSG_PLACEHOUSINGOBJECT message) {
        if (!TryGetHouse("place an object", out var house)) {
            return;
        }

        // The item and its template come from the server's own inventory, never from the client.
        var wizard = GetActiveWizard();
        var item = wizard.InventoryBehavior.GetItem(message.ObjectID);
        if (item is null) {
            HandleForgedRequest($"place item {message.ObjectID} that is not in the backpack");

            return;
        }

        var templateId = ItemHelper.GetTemplateId(item);
        var verdict = HousingItems.Check(templateId, out var template);
        if (verdict.Placement == HousingPlacement.Refused) {
            HandleForgedRequest($"place item {message.ObjectID}, template {templateId}, which is not placeable furniture");

            return;
        }

        if (verdict.Placement == HousingPlacement.NotEnabled || message.SwitchCastleBlock != 0) {
            Logger.Warning("Character {CharId} tried to place item {ItemId}, template {TemplateId}, which the server cannot place yet.",
                Logger.Args(wizard.CharId, message.ObjectID, templateId));
            InformGameClient("That kind of object cannot be placed in a house yet.");

            return;
        }

        var placed = new PlacedItem {
            ItemGid = item.m_globalID,
            TemplateId = templateId,
            X = message.LocX,
            Y = message.LocY,
            Z = message.LocZ,
            Yaw = message.Yaw,
            Custom = HousingItems.CustomDataOf(verdict.SubType, item, item.m_globalID),
        }.Normalize();
        if (placed is null) {
            HandleForgedRequest($"place item {message.ObjectID} at a position that is not valid");

            return;
        }

        if (house.LiveCount >= house.ItemLimit
            || HousingItems.TemplateCopyLimitReached(template, house.CountTemplate(templateId))) {
            InformGameClient("This house cannot hold any more of that.");

            return;
        }

        var itemId = item.m_globalID;
        HouseChange change = default;
        var transfer = BackpackTransfer.Store(wizard, item,
            () => (change = house.TryAdd(placed, verdict.SubType, document => HouseCollection.SaveWithBackpack(document, wizard))).Done, "be placed");
        if (transfer == BackpackTransferResult.NotInBackpack) {
            return;
        }

        if (!change.Done) {
            if (change.Result == HouseEdit.NeedsResync) {
                SendBlobs(house);
            }

            InformGameClient("The object could not be placed.");

            return;
        }

        ItemSync.SendRemoved(SessionActor.ActorRef, wizard, itemId);
        ZoneBroadcast(new WIZARDHOUSING_50_PROTOCOL.MSG_PATCHADDHOUSINGOBJECT {
            ObjectID = templateId,
            LocX = change.Item.X,
            LocY = change.Item.Y,
            LocZ = change.Item.Z,
            Yaw = change.Item.Yaw,
            SubType = change.SubType,
            PackageNumber = 0,
            VersionNumber = change.Revision,
            GIDID = change.GidId,
            Data = change.Item.Custom ?? [],
            ColorBits = (sbyte) change.Item.Tint,
        }, isSelfless: false, ZoneBroadcastTarget.Players);

        // The client takes a Monstrodome's creatures from its arena patch, not from the add: a placed one showed empty.
        if (change.SubType == HousingItems.MONSTER_ARENA_SUB_TYPE) {
            BroadcastArenaPatch(change, change.Item.Custom ?? []);
        }
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_UPDATEHOUSINGOBJECT))]
    private void ReceiveUpdateHousingObject(WIZARDHOUSING_50_PROTOCOL.MSG_UPDATEHOUSINGOBJECT message) {
        if (!TryGetHouse("move an object", out var house, allowDecorators: true)) {
            return;
        }

        if (message.UseExtendedYaw is not (0 or 1)) {
            HandleForgedRequest("move an object with an invalid yaw flag");

            return;
        }

        if (!house.TryFindByGid(message.ObjectGID, out var current, out _)) {
            // A client that has not applied a renumbered blob yet sends exactly this, so it gets the real state.
            Logger.Debug("Move of object {ObjectGid}, which is not in the current blob of lot {LotGid}.", Logger.Args(message.ObjectGID, house.LotGid));
            SendBlobs(house);

            return;
        }

        if (current is null) {
            // The object is gone. The client moved it already, so give it the real state.
            SendBlobs(house);

            return;
        }

        if (message.SwitchCastleBlock != 0) {
            InformGameClient("That kind of object cannot be changed in a house yet.");
            SendBlobs(house);

            return;
        }

        var invalid = false;
        var change = house.TryUpdate(current.Id, stored => {
            var replacement = (stored with {
                X = message.LocX,
                Y = message.LocY,
                Z = message.LocZ,
                Yaw = message.Yaw,
                ExactYaw = message.UseExtendedYaw == 1,
                Scale = message.Scale,
                Brightness = message.Brightness,
            }).Normalize();
            invalid = replacement is null;

            return replacement;
        });
        if (invalid) {
            HandleForgedRequest($"move object {message.ObjectGID} to a position, scale or brightness that is not valid");

            return;
        }

        if (!change.Done) {
            // The object is gone or the write failed. The client moved it already, so give it the real state.
            SendBlobs(house);

            return;
        }

        ZoneBroadcast(new WIZARDHOUSING_50_PROTOCOL.MSG_PATCHUPDATEHOUSINGOBJECT {
            LocX = change.Item.X,
            LocY = change.Item.Y,
            LocZ = change.Item.Z,
            Yaw = change.Item.Yaw,
            SubType = change.SubType,
            PackageNumber = 0,
            VersionNumber = change.Revision,
            GIDID = change.GidId,
            ObjectID = change.Item.TemplateId,
            SwitchTemplateID = 0,
            UseExtendedYaw = (sbyte) (change.Item.ExactYaw ? 1 : 0),
            Scale = change.Item.Scale,
            Brightness = (sbyte) change.Item.Brightness,
        }, isSelfless: false, ZoneBroadcastTarget.Players);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_PICKUPOBJECT))]
    private void ReceivePickUpObject(GAME_5_PROTOCOL.MSG_PICKUPOBJECT message) {
        // Other features use this message too, so a GID that is not one of this house's objects is not ours.
        var house = _house;
        if (house is null || !house.TryFindByGid(message.GameObjectID, out var placedItem, out _)) {
            return;
        }

        var wizard = GetActiveWizard();
        if (house.OwnerCharId != wizard.CharId) {
            HandleForgedRequest("pick up an object in a house that is not theirs");

            return;
        }

        if (placedItem is null) {
            RefusePickUp(house);

            return;
        }

        if (HouseTextures.IsProxy(placedItem.TemplateId)) {
            HandleForgedRequest("pick up the object that holds the textures of a house");

            return;
        }

        // The backpack and the emptied slot are written in one transaction, so a crash between them cannot lose the item.
        // A stored item keeps its document, and only a new item is stored with it.
        HouseChange change = default;
        var transfer = BackpackTransfer.Take(wizard, placedItem.TemplateId, placedItem.ItemGid,
            added => (change = house.TryRemove(placedItem.Id, document => HouseCollection.SaveWithBackpack(document, wizard, added))).Done, out var item);
        if (transfer != BackpackTransferResult.Done) {
            RefusePickUp(house);

            return;
        }

        if (!ItemSync.SendAdded(SessionActor.ActorRef, wizard, item)) {
            Logger.Error("Could not tell the client about picked up item {ItemId} of character {CharId}.",
                Logger.Args(item.m_globalID, wizard.CharId));
        }

        BroadcastDelete(change);
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_PICKUPALL))]
    private void ReceivePickUpAll(WIZARDHOUSING_50_PROTOCOL.MSG_PICKUPALL message) {
        if (!TryGetHouse("pick up every object", out var house)) {
            return;
        }

        var wizard = GetActiveWizard();
        if (!HousingBlobs.TryParseItemList(message.Exceptions, out var kept)) {
            // Which objects stay is not known, so none is moved.
            Logger.Warning("Character {CharId} sent a list of objects to keep that could not be read ({Length} bytes).",
                Logger.Args(wizard.CharId, ((byte[]) message.Exceptions)?.Length ?? 0));
            InformGameClient("The objects could not be picked up.");

            return;
        }

        if (!_atticViewer.TryOpen(wizard, SendToSocket, text => InformGameClient(text), out var attic)) {
            return;
        }

        var result = HousePickUpAll.Run(house, attic, kept);
        if (result.Edit == HouseEdit.NeedsResync) {
            // The attic blobs were numbered again. The client needs them before any patch, and the run goes on with the room they made.
            foreach (var subType in result.Renumbered) {
                if (AtticMessages.BlobMessage(attic, subType) is { } blob) {
                    SendToSocket(blob);
                }
            }

            result = HousePickUpAll.Run(house, attic, kept);
        }

        if (result.Edit is not (HouseEdit.Done or HouseEdit.LimitReached)) {
            Logger.Warning("Character {CharId} could not pick up every object of lot {LotGid}: {Edit}.",
                Logger.Args(wizard.CharId, house.LotGid, result.Edit));
            InformGameClient("The objects could not be picked up.");
            SendBlobs(house);

            return;
        }

        foreach (var change in result.Added) {
            SendToSocket(AtticMessages.AddPatch(attic, change));
        }

        foreach (var change in result.Removed) {
            BroadcastDelete(change);
        }

        if (result.Added.Count > 0) {
            AtticRegistry.SetSummary(wizard, attic);
            SendToSocket(AtticMessages.Count(wizard, attic));
        }

        // Any error code makes the client say that the attic is too full, which is the one reason objects stay.
        SendToSocket(new WIZARDHOUSING_50_PROTOCOL.MSG_PICKUPALL {
            ItemCount = (uint) result.Removed.Count,
            ErrorCode = (sbyte) (result.Edit == HouseEdit.LimitReached || result.Left > 0 ? 1 : 0),
            Exceptions = string.Empty,
        });
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_MONSTERMAGICADDMONSTER))]
    private void ReceiveMonstrodomeAdd(WIZARDHOUSING_50_PROTOCOL.MSG_MONSTERMAGICADDMONSTER message) {
        if (!TryGetMonstrodome("add a creature to a Monstrodome", message.GlobalID, out var house, out var placed)) {
            return;
        }

        var wizard = GetActiveWizard();
        if (!Monstrodome.TryGetCreature(message.SpellTemplateID, out var spellTemplateId, out var creature)
                || wizard.SpellbookBehavior.TreasureCardCount(spellTemplateId) <= 0) {
            HandleForgedRequest($"add spell {message.SpellTemplateID}, not a Summon Monster card they have, to a Monstrodome");

            return;
        }

        var item = MonstrodomeItem(wizard, placed);
        var creatures = Monstrodome.Creatures(item);
        if (creatures.Count >= Monstrodome.MAX_CREATURES) {
            InformGameClient("The Monstrodome is full.");

            return;
        }

        creatures.Add(creature);
        if (!ChangeMonstrodome(house, placed, item, creatures)) {
            InformGameClient("The creature could not be added.");

            return;
        }

        // The card is used up.
        wizard.SpellbookBehavior.RemoveTreasureCard(spellTemplateId);
        WizardCollection.RemoveTreasureCard(wizard, spellTemplateId);
        SendToSocket(new WIZARD_12_PROTOCOL.MSG_REMOVETREASURESPELLFROMBOOK {
            SpellID = (int) Imcodec.Cryptography.StringHash.Compute(((SpellTemplate) CoreObjectFactory.GetCoreTemplate(spellTemplateId)).m_name),
            EnchantmentID = 0,
            Quantity = 1,
        });
        Logger.Information("{0} added creature {1} (card {2}) to their Monstrodome: {3}.", Logger.Args(
            wizard.PlayerNameBehavior.GetWizardName(), creature, spellTemplateId, string.Join(", ", creatures)));
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_MONSTERMAGICERASEMONSTER))]
    private void ReceiveMonstrodomeErase(WIZARDHOUSING_50_PROTOCOL.MSG_MONSTERMAGICERASEMONSTER message) {
        if (!TryGetMonstrodome("remove a creature from a Monstrodome", message.GlobalID, out var house, out var placed)) {
            return;
        }

        var wizard = GetActiveWizard();
        var item = MonstrodomeItem(wizard, placed);
        var creatures = Monstrodome.Creatures(item);
        if (!creatures.Remove(message.MobTemplateID)) {
            HandleForgedRequest($"remove creature {message.MobTemplateID}, which is not in it, from a Monstrodome");

            return;
        }

        if (!ChangeMonstrodome(house, placed, item, creatures)) {
            InformGameClient("The creature could not be removed.");

            return;
        }

        Logger.Information("{0} removed creature {1} from their Monstrodome: {2}.", Logger.Args(
            wizard.PlayerNameBehavior.GetWizardName(), message.MobTemplateID, string.Join(", ", creatures)));
    }

    // The owner's Monstrodome placed in the house they are in, by its object's GID.
    private bool TryGetMonstrodome(string request, ulong gid, out HouseState house, out PlacedItem placed) {
        placed = null;
        if (!TryGetHouse(request, out house)) {
            return false;
        }

        if (!house.TryFindByGid(gid, out placed, out var subType) || subType != HousingItems.MONSTER_ARENA_SUB_TYPE) {
            HandleForgedRequest($"{request} with object {gid}, which is not a Monstrodome in the house");

            return false;
        }

        return true;
    }

    // A placed Monstrodome's stored item, which holds its creatures.
    private static WizClientObjectItem MonstrodomeItem(Wizard wizard, PlacedItem placed)
        => placed.ItemGid == 0 ? null : WizardItemCollection.GetItem(wizard.CharId, placed.ItemGid);

    // Saves a Monstrodome's creatures on its item and in the house, and patches every client in the house.
    private bool ChangeMonstrodome(HouseState house, PlacedItem placed, WizClientObjectItem item, List<uint> creatures) {
        var wizard = GetActiveWizard();
        if (item is null || !WizardItemCollection.SaveMonsterArena(wizard.CharId, placed.ItemGid, creatures)) {
            Logger.Warning("The Monstrodome item {ItemId} of character {CharId} could not be saved.",
                Logger.Args(placed.ItemGid, wizard.CharId));

            return false;
        }

        var data = HousingItems.ArenaData(item, creatures);
        var change = house.TryUpdate(placed.Id, stored => stored with { Custom = data });
        if (!change.Done) {
            return false;
        }

        BroadcastArenaPatch(change, data);

        return true;
    }

    // The client shows a Monstrodome's creatures from its arena patch.
    private void BroadcastArenaPatch(HouseChange change, byte[] data)
        => ZoneBroadcast(new WIZARDHOUSING_50_PROTOCOL.MSG_PATCHMONSTERARENA {
            Data = data,
            SubType = change.SubType,
            PackageNumber = 0,
            VersionNumber = change.Revision,
            GIDID = change.GidId,
        }, isSelfless: false, ZoneBroadcastTarget.Players);

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_SENDHOUSINGTEXTUREINFO))]
    private void ReceiveSendHousingTextureInfo(WIZARDHOUSING_50_PROTOCOL.MSG_SENDHOUSINGTEXTUREINFO message) {
        if (!TryGetHouse("apply a texture", out var house)) {
            return;
        }

        // The item and its template come from the server's own inventory, never from the client.
        var wizard = GetActiveWizard();
        var item = wizard.InventoryBehavior.GetItem(message.ObjectID);
        if (item is null) {
            HandleForgedRequest($"apply item {message.ObjectID}, which is not in the backpack, as a texture");

            return;
        }

        var templateId = ItemHelper.GetTemplateId(item);
        if (!HouseTextures.TryGetTextureType(templateId, out var textureType)
            || !HouseTextures.TryTarget(message.RemapIndex, textureType, out var target)) {
            HandleForgedRequest($"apply item {message.ObjectID}, template {templateId}, at remap index {message.RemapIndex}, which is not a texture or a surface");

            return;
        }

        var holder = house.FindByTemplate(HouseTextures.ProxyTemplateId);
        if (holder is null) {
            InformGameClient("Wallpaper and flooring cannot be changed in this house.");

            return;
        }

        var itemId = item.m_globalID;
        var replacedTemplateId = 0u;
        WizClientObjectItem returned = null;
        HouseChange change = default;
        var transfer = BackpackTransfer.Store(wizard, item, () => {
            change = house.TryUpdate(holder.Id,
                stored => HouseTextures.WithTexture(stored, target, templateId, out replacedTemplateId),
                document => SaveWithReturnedTexture(document, wizard, replacedTemplateId, itemId, out returned));

            return change.Done;
        }, "be applied");
        if (transfer == BackpackTransferResult.NotInBackpack) {
            return;
        }

        if (!change.Done) {
            InformGameClient("The texture could not be applied.");

            return;
        }

        ItemSync.SendRemoved(SessionActor.ActorRef, wizard, itemId);
        if (returned is not null && !ItemSync.SendAdded(SessionActor.ActorRef, wizard, returned)) {
            Logger.Error("Could not tell the client about replaced texture item {ItemId} of character {CharId}.",
                Logger.Args(returned.m_globalID, wizard.CharId));
        }

        ZoneBroadcast(new WIZARDHOUSING_50_PROTOCOL.MSG_PATCHTEXTUREREMAP {
            Data = change.Item.Custom ?? [],
            SubType = change.SubType,
            PackageNumber = 0,
            VersionNumber = change.Revision,
            GIDID = change.GidId,
        }, isSelfless: false, ZoneBroadcastTarget.Players);
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_PICKUPHOUSINGTEXTURE))]
    private void ReceivePickUpHousingTexture(WIZARDHOUSING_50_PROTOCOL.MSG_PICKUPHOUSINGTEXTURE message) {
        if (!TryGetHouse("take a texture", out var house)) {
            return;
        }

        var holder = house.FindByTemplate(HouseTextures.ProxyTemplateId);
        if (holder is null || !HouseTextures.TryFind(holder, message.RemapIndex, message.TextureType, out var removed)) {
            // The client may act on a list that is a step behind, so it gets the real one.
            SendBlobs(house);

            return;
        }

        var wizard = GetActiveWizard();
        HouseChange change = default;
        var transfer = BackpackTransfer.Take(wizard, removed.m_textureTemplateID, 0,
            added => (change = house.TryUpdate(holder.Id, stored => HouseTextures.Without(stored, removed),
                document => HouseCollection.SaveWithBackpack(document, wizard, added))).Done,
            out var item);
        if (transfer == BackpackTransferResult.BackpackCannotHold) {
            InformGameClient("Your backpack is full.");

            return;
        }

        if (transfer != BackpackTransferResult.Done) {
            InformGameClient("The texture could not be picked up.");

            return;
        }

        if (!ItemSync.SendAdded(SessionActor.ActorRef, wizard, item)) {
            Logger.Error("Could not tell the client about picked up texture item {ItemId} of character {CharId}.",
                Logger.Args(item.m_globalID, wizard.CharId));
        }

        ZoneBroadcast(new WIZARDHOUSING_50_PROTOCOL.MSG_PATCHREMOVETEXTUREREMAP {
            Data = change.Item.Custom ?? [],
            SubType = change.SubType,
            PackageNumber = 0,
            VersionNumber = change.Revision,
            GIDID = change.GidId,
            RemapIndex = removed.m_remapIndex,
            TextureType = HouseTextures.TextureTypeOf(removed),
        }, isSelfless: false, ZoneBroadcastTarget.Players);
    }

    [MessageHandler(typeof(WIZARD3_56_PROTOCOL.MSG_DECORATORBUDDYREQUEST))]
    private void ReceiveDecoratorBuddyRequest(WIZARD3_56_PROTOCOL.MSG_DECORATORBUDDYREQUEST message) {
        if (!TryGetHouse("change the decorators of a house", out var house)) {
            return;
        }

        switch (message.Status) {
            case STATUS_LIST_ELIGIBLE:
                SendDecoratorList(STATUS_LIST_ELIGIBLE, EligibleBuddies(house));

                break;
            case STATUS_LIST_DECORATORS:
                SendDecoratorList(STATUS_LIST_DECORATORS, house.Decorators());

                break;
            case STATUS_ADD:
            case STATUS_REMOVE:
                ChangeDecorators(house, message);

                break;
            default:
                Logger.Debug("Character {CharId} sent a decorator buddy request with status {Status}, which the server does not handle.",
                    Logger.Args(GetActiveWizard().CharId, message.Status));

                break;
        }
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_DECORATORBUDDYFWD))]
    private void ReceiveDecoratorBuddyFwd(CHARACTER_103_PROTOCOL.MSG_DECORATORBUDDYFWD message) {
        var wizard = GetActiveWizard();
        if (wizard is null || wizard.CharId != message.TargetCharId || _house is null || _house.LotGid != message.LotGid) {
            return;
        }

        if (message.Added) {
            SendDecoratorInventory(_house);

            return;
        }

        SendToSocket(new WIZARD3_56_PROTOCOL.MSG_DECORATORBUDDYREQUEST {
            Status = STATUS_REMOVE,
            Buffer = message.OwnerName,
        });
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_UPDATEHOUSINGPET))]
    private void ReceiveUpdateHousingPet(WIZARDHOUSING_50_PROTOCOL.MSG_UPDATEHOUSINGPET message) {
        if (_house is null || _house.LotGid != message.ZoneID) {
            Logger.Debug("Character {CharId} sent a housing pet update for zone {ZoneId} from outside that house, so it is ignored.",
                Logger.Args(GetActiveWizard().CharId, message.ZoneID));

            return;
        }

        ZoneBroadcast(message, isSelfless: true, ZoneBroadcastTarget.Players);
    }

    private bool TryGetHouse(string request, out HouseState house, bool allowDecorators = false) {
        house = _house;
        if (house is null) {
            HandleForgedRequest($"{request} outside a house");

            return false;
        }

        // Only the owner decorates, and the decorators the owner chose move objects. The client hides the controls from a visitor, so a request is forged.
        var wizard = GetActiveWizard();
        if (allowDecorators ? !HouseAccess.CanDecorate(wizard, house) : house.OwnerCharId != wizard.CharId) {
            house = null;
            HandleForgedRequest($"{request} in a house that is not theirs");

            return false;
        }

        return true;
    }

    private void ChangeDecorators(HouseState house, WIZARD3_56_PROTOCOL.MSG_DECORATORBUDDYREQUEST message) {
        var owner = GetActiveWizard();
        if (!HousingBlobs.TryParseItemList(message.Buffer, out var charIds)) {
            Logger.Warning("Character {CharId} sent a list of decorators that could not be read.", Logger.Args(owner.CharId));
            InformGameClient("The decorators could not be changed.");

            return;
        }

        var adding = message.Status == STATUS_ADD;
        var edit = adding
            ? house.TryAddDecorators(charIds.Where(charId => BuddyRelationshipCollection.AreFriends(owner.CharId, charId)), out var changed)
            : house.TryRemoveDecorators(charIds, out changed);
        if (edit == HouseEdit.LimitReached) {
            InformGameClient("That would be more decorators than a house can have.");

            return;
        }

        if (edit != HouseEdit.Done) {
            Logger.Debug("Character {CharId} changed no decorators of lot {LotGid}: {Edit}.", Logger.Args(owner.CharId, house.LotGid, edit));

            return;
        }

        foreach (var charId in changed) {
            if (!TryGetOnlinePlayer(charId, out var online)) {
                continue;
            }

            Context.ActorSelection(online.ActorPath).Tell(new CHARACTER_103_PROTOCOL.MSG_DECORATORBUDDYFWD {
                TargetCharId = charId,
                LotGid = house.LotGid,
                Added = adding,
                OwnerName = owner.PlayerNameBehavior.GetPackedNameBytes(),
            });
        }
    }

    private void SendDecoratorList(uint status, IEnumerable<ulong> charIds)
        => SendToSocket(new WIZARD3_56_PROTOCOL.MSG_DECORATORBUDDYREQUEST {
            Status = status,
            Buffer = HousingBlobs.Serialize(new HousingItemList { m_housingItemGIDList = [.. charIds.Select(charId => (GID) charId)] }),
        });

    private void SendDecoratorInventory(HouseState house) {
        var owner = WizardCollection.GetCharacterUnloaded(house.OwnerCharId);
        if (owner is null) {
            Logger.Warning("The owner {OwnerId} of lot {LotGid} cannot be loaded, so the decorator is not told about the house.",
                Logger.Args(house.OwnerCharId, house.LotGid));

            return;
        }

        // The owner's backpack is not offered, so a decorator moves the objects that are placed and places nothing.
        SendToSocket(new WIZARD3_56_PROTOCOL.MSG_DECORATORBUDDYREQUEST {
            Status = STATUS_DECORATE,
            Buffer = HousingBlobs.Serialize(new DecoratorBuddyInventory {
                m_ownerGID = owner.CharId,
                m_lotGID = house.LotGid,
                m_ownerName = owner.PlayerNameBehavior.GetPackedNameBytes(),
                m_itemList = [],
            }),
        });
    }

    private static List<ulong> EligibleBuddies(HouseState house)
        => [.. BuddyRelationshipCollection.GetRelationshipsForPlayer(house.OwnerCharId)
            .Where(relationship => !relationship.IsBrokenUp && !relationship.Blocked)
            .Select(relationship => relationship.FirstPlayerId == house.OwnerCharId ? relationship.SecondPlayerId : relationship.FirstPlayerId)
            .Where(charId => charId != house.OwnerCharId && !house.IsDecorator(charId))
            .Distinct()];

    private void BroadcastDelete(HouseChange change) {
        ZoneBroadcast(new WIZARDHOUSING_50_PROTOCOL.MSG_PATCHDELETEHOUSINGOBJECT {
            SubType = change.SubType,
            PackageNumber = 0,
            VersionNumber = change.Revision,
            GIDID = change.GidId,
        }, isSelfless: false, ZoneBroadcastTarget.Players);
    }

    private void RefusePickUp(HouseState house) {
        // The client has faded the object already and the refusal does not bring it back, so the blob rebuilds it.
        SendToSocket(new WIZARDHOUSING_50_PROTOCOL.MSG_HOUSINGOBJECTNOPICKUP());
        SendBlobs(house);
    }

    private void LeaveHouse() {
        if (_house is null) {
            return;
        }

        HouseRegistry.Release(_house);
        _house = null;
        Timers.Cancel(OBJECT_PROMPT_TIMER);
        Timers.Cancel(GARDEN_GROWTH_TIMER);
        Timers.Cancel(GARDEN_REGROW_TIMER);
        _pendingGardenAdds.Clear();
        _pendingGardenFlags.Clear();
        _promptedObjects.Clear();
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_GARDENGROWTHTICK))]
    private void ReceiveGardenGrowthTick(CHARACTER_103_PROTOCOL.MSG_GARDENGROWTHTICK _) {
        // Every player in the house ticks; the first to find a stage ended grows it, and everyone sees the patches. The
        // old stages go now and the new ones come once they have faded (the client fades a removed plant for 3 seconds,
        // and a plant added meanwhile takes its slot and fades with it).
        var house = _house;
        if (house is null || _pendingGardenAdds.Count > 0 || _pendingGardenFlags.Count > 0) {
            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var patches = house.ChangeGarden(plot => GardenGrowth.Grow(plot, now, loaded: true), now,
            (long) (GARDEN_FADE_DELAY + GARDEN_LOAD_DELAY).TotalSeconds + 1);
        SendGardenPatches(patches);
    }

    /// <summary>
    /// Sends a garden change to everyone in the house: the patches due now, and the rest once the plants removed have faded.
    /// </summary>
    private void SendGardenPatches(GardenBlob.GardenPatches patches) {
        if (patches.Resend && _house is { } house) {
            // A pest came or went, or a shield ran out: everyone in the house loads the garden again.
            ZoneBroadcast(GardenBlob.MessageFor(house.LotGid, house.Garden()), isSelfless: false, ZoneBroadcastTarget.Players);

            return;
        }

        foreach (var patch in patches.Now) {
            Logger.Debug("Garden patch {Command} at ({X}, {Y}): {Value}, revision {Revision}.",
                Logger.Args(patch.Command, patch.PositionX, patch.PositionY, patch.TemplateID, patch.VersionNumber));
            ZoneBroadcast(patch, isSelfless: false, ZoneBroadcastTarget.Players);
        }

        if (patches.AfterFade.Count > 0 || patches.AfterLoad.Count > 0) {
            _pendingGardenAdds.AddRange(patches.AfterFade);
            _pendingGardenFlags.AddRange(patches.AfterLoad);
            Timers.StartSingleTimer(GARDEN_REGROW_TIMER, new CHARACTER_103_PROTOCOL.MSG_GARDENREGROWTICK(), GARDEN_FADE_DELAY);
        }
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_GARDENREGROWTICK))]
    private void ReceiveGardenRegrowTick(CHARACTER_103_PROTOCOL.MSG_GARDENREGROWTICK _) {
        // First the plants added once the old ones have faded, then (a tick later) their flags once their models have loaded.
        var due = _pendingGardenAdds.Count > 0 ? _pendingGardenAdds : _pendingGardenFlags;
        foreach (var patch in due) {
            ZoneBroadcast(patch, isSelfless: false, ZoneBroadcastTarget.Players);
        }

        due.Clear();
        if (_pendingGardenFlags.Count > 0) {
            Timers.StartSingleTimer(GARDEN_REGROW_TIMER, new CHARACTER_103_PROTOCOL.MSG_GARDENREGROWTICK(), GARDEN_LOAD_DELAY);
        }
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_HOUSEOBJECTPROMPTTICK))]
    private void ReceiveObjectPromptTick(CHARACTER_103_PROTOCOL.MSG_HOUSEOBJECTPROMPTTICK _) {
        // A house object is built by the client, so no zone entity offers its interaction: a placed Monstrodome is
        // offered here to a player within reach, as an NPC would offer it, and withdrawn when they walk away.
        var house = _house;
        var player = GetActiveGameObject();
        if (house is null || player is null) {
            return;
        }

        var snapshot = house.Snapshot(HousingItems.MONSTER_ARENA_SUB_TYPE);
        var near = new HashSet<ulong>();
        for (var slot = 0; slot < snapshot.Slots.Count; slot++) {
            if (snapshot.Slots[slot] is not { } placed) {
                continue;
            }

            var dx = placed.X - player.m_location.X;
            var dy = placed.Y - player.m_location.Y;
            var dz = placed.Z - player.m_location.Z;
            if (dx * dx + dy * dy + dz * dz <= OBJECT_PROMPT_RADIUS * OBJECT_PROMPT_RADIUS) {
                near.Add(HouseObjectGid(unchecked(snapshot.GidBase + (uint) slot)));
            }
        }

        foreach (var gid in near.Where(gid => _promptedObjects.Add(gid))) {
            OfferMonstrodome(gid);
        }

        foreach (var gid in _promptedObjects.Where(gid => !near.Contains(gid)).ToList()) {
            _promptedObjects.Remove(gid);
            SendToSocket(new GAME_5_PROTOCOL.MSG_LEAVESERVICERANGE { MobileID = gid });
        }
    }

    private ulong HouseObjectGid(uint gidId)
        => HousingGids.ObjectGid(GetActiveWizard().ServerProcId, gidId);

    private void OfferMonstrodome(ulong gid) {
        if (_house is null || !_house.TryFindByGid(gid, out var placed, out _)
                || CoreObjectFactory.GetCoreTemplate(placed.TemplateId) is not GameObjectTemplate template) {
            return;
        }

        var interactable = template.m_behaviors?.OfType<InteractableBehaviorTemplate>().FirstOrDefault();
        var memento = new ServiceMementoBase {
            m_npcIcon = template.m_sIcon.ToString() ?? string.Empty,
            m_npcNameKey = template.m_displayName.ToString() ?? string.Empty,
            m_npcTextKey = interactable?.m_interactTextOverride.ToString() ?? string.Empty,
            m_serviceOptions = [new InteractableOption { m_serviceName = "Interact", m_serviceIndex = 0 }],
        };
        if (!new ObjectSerializer(Versionable: false, Behaviors: SerializerFlags.None).Serialize(memento, 4, out var data)) {
            Logger.Error("Could not serialize the interaction of house object {Gid}.", Logger.Args(gid));

            return;
        }

        // The client's "MobileID" is the object's global id. A house object takes interact options, not an NPC's: the NPC
        // message showed no prompt for it.
        SendToSocket(new GAME_5_PROTOCOL.MSG_SENDINTERACTOPTIONS { MobileID = gid, Options = data });
        Logger.Debug("Offered the interaction of house object 0x{0:X16} (template {1}).", Logger.Args(gid, placed.TemplateId));
    }

    [MessageHandler(typeof(CHARACTER_103_PROTOCOL.MSG_HOUSEOBJECTINTERACT))]
    private void ReceiveHouseObjectInteract(CHARACTER_103_PROTOCOL.MSG_HOUSEOBJECTINTERACT message) {
        var wizard = GetActiveWizard();
        var house = _house;
        if (house is null || !house.TryFindByGid(message.ObjectGid, out var placed, out var subType)
                || subType != HousingItems.MONSTER_ARENA_SUB_TYPE || !_promptedObjects.Contains(message.ObjectGid)) {
            Logger.Warning("Character {CharId} interacted with house object {Gid}, which offers them nothing.",
                Logger.Args(wizard.CharId, message.ObjectGid));

            return;
        }

        var arena = Monstrodome.ArenaZone(placed.TemplateId);
        if (string.IsNullOrEmpty(arena)) {
            return;
        }

        // Back to where they stand, through the house's own way in (ZoneService teleports into a house zone so).
        var player = GetActiveGameObject();
        Monstrodome.SetReturn(wizard.CharId, wizard.Zone,
            Util.GetCompactStringFromVector(player.m_location, player.m_orientation));
        // Each Monstrodome placed has an arena of its own, even two of a kind: its instance is the item's.
        var instanceOwner = Monstrodome.ArenaInstance(house.OwnerCharId, placed.ItemGid);
        Logger.Information("{0} enters the Monstrodome {1} of {2}.",
            Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), placed.ItemGid, house.OwnerCharId));
        // The client's attach after the transfer lands in that arena, a visitor's too.
        ZoneInstanceOwners.Assign(wizard.CharId, arena, instanceOwner);
        TellOtherServices(new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationZone = arena,
            DestinationLocation = "Start",
            SendToClient = true,
            IsPrivate = true,
            OwnerCharId = instanceOwner,
        });
    }

    private void SendBlobs(HouseState house) {
        foreach (var subType in HousingItems.LiveSubTypes) {
            SendBlob(house, subType);
        }
    }

    private void SendBlob(HouseState house, string subType) {
        var snapshot = house.Snapshot(subType);
        try {
            SendToSocket(HousingBlobs.CreateBlobMessage(subType, snapshot.Revision, house.LotGid, snapshot.GidBase,
                snapshot.Slots.Select(item => item?.ToBlobObject() ?? new HousingBlobObject())));
        } catch (InvalidOperationException exception) {
            Logger.Error("Could not build the {SubType} blob of lot {LotGid}: {Reason}", Logger.Args(subType, house.LotGid, exception.Message));
        }
    }

    private void SendGardenBlob(HouseState house) {
        try {
            SendToSocket(GardenBlob.MessageFor(house.LotGid, house.Garden()));
        } catch (InvalidOperationException exception) {
            Logger.Error("Could not build the garden blob of lot {LotGid}: {Reason}", Logger.Args(house.LotGid, exception.Message));
        }
    }

    private static bool SaveWithReturnedTexture(House document, Wizard wizard, uint replacedTemplateId, ulong consumedItemId, out WizClientObjectItem returned) {
        returned = null;
        if (replacedTemplateId != 0) {
            returned = HousingItems.CreateItem(wizard, replacedTemplateId);
            if (returned is null || !wizard.InventoryBehavior.AddItem(returned)) {
                returned = null;

                return false;
            }
        }

        if (HouseCollection.SaveWithBackpack(document, wizard, returned, consumedItemId)) {
            return true;
        }

        if (returned is not null) {
            wizard.InventoryBehavior.RemoveItem(returned);
            returned = null;
        }

        return false;
    }

    private static BlobRequestObject BlobRequestOf(HouseSnapshot snapshot)
        => new() {
            m_subType = snapshot.SubType,
            m_versionNumber = snapshot.Revision,
            m_packageNumber = 0,
            m_userData = snapshot.GidBase,
            m_objectCount = (uint) snapshot.LiveCount,
        };

    private static List<string> RequestedSubTypes(BlobRequest request, ulong lotGid) {
        if (request.m_type != HousingBlobs.BLOB_TYPE || request.m_associatedGID != lotGid) {
            return [];
        }

        return [.. (request.m_blobRequestObjectList ?? [])
            .Where(entry => entry is not null && entry.m_packageNumber == 0)
            .Select(entry => (string) entry.m_subType)
            .Where(subType => HousingItems.LiveSubTypes.Contains(subType) || subType == GardenBlob.SUB_TYPE)
            .Distinct()];
    }

}
