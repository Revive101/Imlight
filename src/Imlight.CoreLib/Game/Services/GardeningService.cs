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
 * GARDENING SERVICE
 * ========================================================================
 *
 * PURPOSE:
 * The player's gardening messages: planting a seed in the owner's house, harvesting a ready plant (gardening XP, and
 * the loot of SpiralDB's NpcDropTable for the plant's stage), and casting garden spells (growing spells meet needs,
 * insect spells zap pests, protection spells shield plants, soil spells lay soil, Revive, Plow, Plow All, Stasis;
 * energy, and a treasure card for a spell not learned), and moving seeds into and out of a placed gardening shed. The
 * other messages are recorded in full, to learn the protocol, and answered so the client does not wait.
 *
 * USAGE EXAMPLE:
 * Attached to every game session by GameServiceFactory.
 *
 * NOTE:
 * - The client locks its gardening tools after a MSG_GARDENINGCOMMAND until MSG_GARDENINGCOMMANDRESPONSE comes back.
 * - Command 3 plants: TemplateID is the seed, ObjectGID the seed item, ZoneGID the house lot. The other
 *   commands cast garden spells, one per kind of spell (4 growing, 8 Revive, 9 Inspect, 2 Plow):
 *   TemplateID is the hash of the spell's name, the position the plant's (a spell of radius 0) or the point aimed at.
 *   The client plays the spell's animation itself.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.Cryptography;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.Energy;
using Imlight.CoreLib.Game.Gardening;
using Imlight.CoreLib.Game.Housing.Houses;
using Imlight.CoreLib.Game.Housing.Items;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;
using Imlight.CoreLib.Shared.Packets;

namespace Imlight.CoreLib.Game.Services;

internal class GardeningService(SessionActor sessionActor) : MessageService(sessionActor) {

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new GardeningService(parentActor));

    private const byte COMMAND_PLANT = 3;
    private const int MAX_PLANTS = 512;
    private const uint MAX_SHED_MOVE = 999;
    private const float SINGLE_TARGET_REACH = 60;

    // MSG_GARDENINGPELLFIZZLE's types: 0 the spell fizzled, 1 the insect is too
    // strong for it, 2 out of energy.
    private const byte FIZZLE_SPELL = 0;
    private const byte FIZZLE_INSECT = 1;
    private const byte FIZZLE_ENERGY = 2;
    private const string PLANT_SEED_SPELL = "Plant Seed";
    private const int DEFAULT_PLANT_SEED_COST = 2;

    private static readonly Lazy<int> s_plantSeedCost = new(() =>
        (CoreObjectFactory.GetCoreTemplate(SpellFactory.GetTemplateIdByName(PLANT_SEED_SPELL)) as GardenSpellTemplate)?.m_energyCost
        ?? DEFAULT_PLANT_SEED_COST);

    private static int PlantSeedCost => s_plantSeedCost.Value;
    private const float SMALL_SOIL_OFFSET = 25;

    // A spell cast where it has no plant to land on (the client's cross cursor) costs this much energy, which the client
    // shows as it casts.
    private const int MISSED_CAST_COST = 1;

    // Prepared Soil - Small, Enchanted Soil - Small.
    private static readonly uint[] s_smallSoils = [346113, 346152];

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGCOMMAND))]
    private void ReceiveGardeningCommand(WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGCOMMAND message) {
        Logger.Information("Gardening command {Command} at ({X}, {Y}, {Z}): template {Template}, object {Object}, zone {Zone}.",
            Logger.Args(message.Command, message.PositionX, message.PositionY, message.PositionZ, message.TemplateID,
                message.ObjectGID, message.ZoneGID));
        try {
            if (message.Command == COMMAND_PLANT) {
                Plant(message);
            } else if (SpellFactory.GetTemplateIdByHash(message.TemplateID) is var spellId and not 0) {
                // A garden spell cast names the spell by its name's hash; each kind of spell has a command of its own (4 a
                // growing spell, 8 Revive, 9 Inspect, 2 Plow...).
                CastSpell(spellId, message.PositionX, message.PositionY, message.PositionZ);
            }
        } finally {
            SendToSocket(new WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGCOMMANDRESPONSE());
        }
    }

    private void Plant(WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGCOMMAND message) {
        var wizard = GetActiveWizard();
        if (wizard.AttachedLotGid == 0 || wizard.AttachedLotGid != message.ZoneGID) {
            HandleForgedRequest($"plant in lot {message.ZoneGID} outside it");

            return;
        }

        if (!TryGetOwnHouse(wizard, "plant here", out var house)) {
            return;
        }

        // The client names the seed item, or only its template (GID 0) when its seed bar holds no particular one.
        var item = message.ObjectGID != 0
            ? wizard.InventoryBehavior.GetItem(message.ObjectGID)
            : wizard.InventoryBehavior.Items.FirstOrDefault(candidate => ItemHelper.GetTemplateId(candidate) == message.TemplateID);
        var templateId = item is null ? 0 : ItemHelper.GetTemplateId(item);
        var seed = (CoreObjectFactory.GetCoreTemplate(templateId) as WizItemTemplate)?.m_behaviors?.OfType<SeedBehaviorTemplate>().FirstOrDefault();
        // Plant All plants each seed with a spell's hash in TemplateID (Plant Seed's), and the seed item in ObjectGID.
        var byPlantAll = templateId != message.TemplateID && message.ObjectGID != 0
            && CoreObjectFactory.GetCoreTemplate(SpellFactory.GetTemplateIdByHash(message.TemplateID)) is GardenSpellTemplate;
        if (seed is null || (templateId != message.TemplateID && !byPlantAll) || !GardenGrowth.IsSeed(templateId)) {
            HandleForgedRequest($"plant item {message.ObjectGID}, template {message.TemplateID}, which is not a seed in the backpack");

            return;
        }

        if (wizard.GameStats.m_gardeningLevel < seed.m_gardeningLevelRequirement) {
            InformGameClient($"This seed needs gardening rank {seed.m_gardeningLevelRequirement}.");

            return;
        }

        // Planting costs the energy of Plant Seed, the client's own spell for it (it shows the cost as the seed goes in).
        if (wizard.PetOwnerBehavior.Energy < PlantSeedCost) {
            SendToSocket(new WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGPELLFIZZLE { FizzleType = FIZZLE_ENERGY });

            return;
        }

        // A seed goes in as its seedling, where the client shows it: a plant is drawn where it is kept.
        var plot = new GardenPlot {
            X = MathF.Round(message.PositionX),
            Y = MathF.Round(message.PositionY),
            Z = message.PositionZ,
            TemplateId = seed.m_nextStageTemplateID != 0 ? seed.m_nextStageTemplateID : templateId,
            Flags = 0,
            StageStart = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
        if (!GardenBlob.Fits(message.PositionX, message.PositionY, message.PositionZ) || !house.TryPlant(plot, MAX_PLANTS, out var revision, out var gidBase)) {
            InformGameClient("A seed cannot be planted there right now.");

            return;
        }

        PlayerEnergy.TrySpend(SessionActor.ActorRef, wizard, PlantSeedCost);
        if (wizard.RemoveItemFromInventory(item.m_globalID)) {
            ItemSync.SendRemoved(SessionActor.ActorRef, wizard, item.m_globalID);
        }

        ZoneBroadcast(GardenBlob.AddPatch(plot, revision, gidBase), isSelfless: false, ZoneBroadcastTarget.Players);
        Logger.Information("{Wizard} planted {Template} in lot {LotGid}.",
            Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), templateId, message.ZoneGID));
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGCASTSPELL))]
    private void ReceiveGardeningCastSpell(WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGCASTSPELL message)
        => CastSpell(message.SpellTemplateID, message.PositionX, message.PositionY, message.PositionZ);

    private void CastSpell(uint spellTemplateId, float x, float y, float z) {
        var wizard = GetActiveWizard();
        var spell = CoreObjectFactory.GetCoreTemplate(spellTemplateId) as GardenSpellTemplate;
        Logger.Information("{Wizard} casts garden spell {Spell} ({Name}) at ({X}, {Y}).",
            Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), spellTemplateId, spell?.m_name.ToString() ?? "?", x, y));
        if (spell is null) {
            HandleForgedRequest($"cast garden spell {spellTemplateId}, which is not a garden spell");

            return;
        }

        if (!TryGetOwnHouse(wizard, "cast garden spells here", out var house)) {
            return;
        }

        // A spell known (learned) is cast freely; otherwise its treasure card is used up.
        var known = wizard.SpellbookBehavior.LearnedSpellTemplateIds.Contains(spellTemplateId);
        if (!known && !wizard.SpellbookBehavior.TreasureCardTemplateIds.Contains(spellTemplateId)) {
            HandleForgedRequest($"cast garden spell {spellTemplateId} without knowing it or holding its card");

            return;
        }

        if (spell.m_gardenSpellType == GardenSpellType.GS_PlantUtility && spell.m_utilitySpellType == UtilitySpellType.US_Inspect) {
            Inspect(house, spell, x, y);

            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var tooStrong = false;
        Func<HouseState, GardenBlob.GardenPatches> cast = spell.m_gardenSpellType switch {
            GardenSpellType.GS_Growing => OnPlants(plot => GardenNeeds.Provide(plot, spell, now)),
            GardenSpellType.GS_InsectFighting => OnPlants(plot => GardenPests.Zap(plot, spell.m_bugZapLevel, now, ref tooStrong)),
            GardenSpellType.GS_PlantProtection when spell.m_protectionTemplateID != 0 => OnPlants(plot => Shieldable(plot)
                ? GardenPests.Protect(plot, spell.m_protectionTemplateID, now) : plot),
            GardenSpellType.GS_SoilPreparation when spell.m_soilTemplateID != 0 => target => target.TryAddSoil(Soil(spell.m_soilTemplateID, x, y, z), MAX_PLANTS, now),
            GardenSpellType.GS_PlantUtility => spell.m_utilitySpellType switch {
                UtilitySpellType.US_Revive => OnPlants(plot => GardenGrowth.Revived(plot, now)),
                // Plow (the Zap utility) digs up a plant, or soil where there is none: null takes it away.
                UtilitySpellType.US_Zap => target => target.ChangePlantsNear(x, y, 0, SINGLE_TARGET_REACH, _ => null, now, soilToo: true),
                UtilitySpellType.US_PlowAll => target => target.PlowEmptySoil(now),
                // Hasty Harvest (Beastmoon's cards): a mature Moon plant of the card's kind ready now.
                UtilitySpellType.US_HarvestNow => OnPlants(plot => HastyHarvestFits(spell, plot)
                    ? plot with { Flags = plot.Flags | GardenGrowth.READY_FLAG, HarvestAt = now } : plot),
                // Stasis is Second Spring (its icon and effect): an elder drawn and harvested as its mature stage.
                UtilitySpellType.US_Stasis => OnPlants(plot => GardenGrowth.SecondSpring(plot, now)),
                _ => null,
            },
            _ => null,
        };
        if (cast is null) {
            InformGameClient("That garden spell does not work yet.");
            SendToSocket(new WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGPELLFIZZLE { FizzleType = FIZZLE_SPELL });

            return;
        }

        // A spell aimed at plants (or Plow, at soil too) with none in reach misses: the client plays its effect anyway, and
        // it costs only the 1 energy the client shows; a treasure card is kept.
        var plow = spell.m_gardenSpellType == GardenSpellType.GS_PlantUtility && spell.m_utilitySpellType == UtilitySpellType.US_Zap;
        var aimed = spell.m_gardenSpellType switch {
            GardenSpellType.GS_Growing or GardenSpellType.GS_InsectFighting or GardenSpellType.GS_PlantProtection => true,
            GardenSpellType.GS_PlantUtility => spell.m_utilitySpellType is UtilitySpellType.US_Revive or UtilitySpellType.US_Zap
                or UtilitySpellType.US_HarvestNow or UtilitySpellType.US_Stasis,
            _ => false,
        };
        if (aimed && !house.HasTargetNear(x, y, plow ? 0 : spell.m_affectedRadius, SINGLE_TARGET_REACH, soilToo: plow)) {
            if (!PlayerEnergy.TrySpend(SessionActor.ActorRef, wizard, MISSED_CAST_COST)) {
                SendToSocket(new WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGPELLFIZZLE { FizzleType = FIZZLE_ENERGY });
            }

            Logger.Information("{Spell} missed: nothing to land on at ({X}, {Y}).", Logger.Args(spell.m_name.ToString(), x, y));

            return;
        }

        if (!PlayerEnergy.TrySpend(SessionActor.ActorRef, wizard, spell.m_energyCost)) {
            SendToSocket(new WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGPELLFIZZLE { FizzleType = FIZZLE_ENERGY });

            return;
        }

        if (!known && wizard.SpellbookBehavior.RemoveTreasureCard(spellTemplateId)) {
            WizardCollection.RemoveTreasureCard(wizard, spellTemplateId);
            SendToSocket(new WIZARD_12_PROTOCOL.MSG_REMOVETREASURESPELLFROMBOOK {
                SpellID = (int) StringHash.Compute(spell.m_name),
                EnchantmentID = 0,
            });
        }

        var patches = cast(house);
        BroadcastNow(patches);

        if (tooStrong) {
            SendToSocket(new WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGPELLFIZZLE { FizzleType = FIZZLE_INSECT });
        }

        Logger.Information("{Spell} changed {Count} plants.", Logger.Args(spell.m_name.ToString(), patches.Now.Count));

        // A spell of radius 0 is cast on one plant, where the client points; the others on every plant in their radius.
        Func<HouseState, GardenBlob.GardenPatches> OnPlants(Func<GardenPlot, GardenPlot> change)
            => target => target.ChangePlantsNear(x, y, spell.m_affectedRadius, SINGLE_TARGET_REACH, change, now);
    }

    // The plants each Hasty Harvest card names ("Harvest a mature ... Blossom now"): HarvestNow TC 1 the Beastmoon (Battle
    // Moon) Blossom, TC 2 the Triad Blossoms (Element, Spirit), TC the School Blossoms.
    private static bool HastyHarvestFits(GardenSpellTemplate spell, GardenPlot plot) {
        if (GardenGrowth.SeedOf(plot.TemplateId)?.m_plantStage != PlantStage.PS_Mature
            || (CoreObjectFactory.GetCoreTemplate(plot.TemplateId) as GameObjectTemplate)?.m_objectName.ToString() is not { } name
            || !name.Contains("_BG_")) {
            return false;
        }

        var triad = name.Contains("ElementMoon") || name.Contains("SpiritMoon");
        var beastmoon = name.Contains("BattleMoon");

        return spell.m_name.ToString() switch {
            var card when card.EndsWith(" 1") => beastmoon,
            var card when card.EndsWith(" 2") => triad,
            _ => !beastmoon && !triad,
        };
    }

    // A shield goes on a plant that grows (young, mature) or wilts.
    private static bool Shieldable(GardenPlot plot)
        => GardenGrowth.SeedOf(plot.TemplateId)?.m_plantStage is PlantStage.PS_Young or PlantStage.PS_Mature or PlantStage.PS_Wilting;

    // Soil where the client aims; a small soil is kept 25 units back, where the client draws it from (as it looks up a
    // small plant).
    private static GardenPlot Soil(uint soilTemplateId, float x, float y, float z) {
        var offset = s_smallSoils.Contains(soilTemplateId) ? SMALL_SOIL_OFFSET : 0;

        return new GardenPlot {
            X = MathF.Round(x - offset),
            Y = MathF.Round(y - offset),
            Z = z,
            TemplateId = soilTemplateId,
            Flags = GardenGrowth.SOIL_FLAG,
            StageStart = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
        };
    }

    // Inspect: the plant's progress through its stage, 0 to 1, for the client's inspect window (it costs no energy).
    private void Inspect(HouseState house, GardenSpellTemplate spell, float x, float y) {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var plot = house.Garden().Plots.Where(plot => MathF.Abs(plot.X - x) <= SINGLE_TARGET_REACH && MathF.Abs(plot.Y - y) <= SINGLE_TARGET_REACH)
            .OrderBy(plot => (plot.X - x) * (plot.X - x) + (plot.Y - y) * (plot.Y - y)).FirstOrDefault();
        if (plot is null) {
            return;
        }

        var end = GardenGrowth.StageEnd(plot);
        var progress = end > plot.StageStart ? Math.Clamp((float) (now - plot.StageStart) / (end - plot.StageStart), 0f, 1f) : 1f;
        SendToSocket(new WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGSPELLINSPECT {
            PositionX = plot.X,
            PositionY = plot.Y,
            PositionZ = plot.Z,
            Progress = progress,
        });
        Logger.Information("{Spell} on {Template}: progress {Progress}.", Logger.Args(spell.m_name.ToString(), plot.TemplateId, progress));
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGHARVESTPLANT))]
    private void ReceiveGardeningHarvest(WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGHARVESTPLANT message)
        => Harvest(message.PositionX, message.PositionY, message.PlantTemplateID);

    // An elder in Second Spring is harvested with a message of its own, which names no template.
    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGHARVESTPLANTSECONDSPRING))]
    private void ReceiveGardeningHarvestSecondSpring(WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGHARVESTPLANTSECONDSPRING message)
        => Harvest(message.PositionX, message.PositionY, 0);

    private void Harvest(float x, float y, uint templateId) {
        var wizard = GetActiveWizard();
        if (!TryGetOwnHouse(wizard, "harvest here", out var house)) {
            return;
        }

        // A plant is harvested when it is ready (the client asks only then); a mature plant, or an elder in Second Spring,
        // waits for its next harvest; an elder is taken away.
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (!house.TryChangePlant(x, y,
                plot => (templateId == 0 || plot.TemplateId == templateId) && (plot.Flags & GardenGrowth.READY_FLAG) != 0
                    && (plot.Flags & GardenGrowth.SOIL_FLAG) == 0 ? GardenGrowth.Harvested(plot, now) : plot,
                now, out var before, out var patches)) {
            Logger.Information("{Wizard} could not harvest {Template} at ({X}, {Y}): {Reason}.",
                Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), templateId, x, y,
                    before is null ? "no plant there" : $"plant {before.TemplateId}, flags {before.Flags}"));
            InformGameClient("That plant cannot be harvested right now.");

            return;
        }

        BroadcastNow(patches);

        // An elder in Second Spring gives its mature stage's XP and loot.
        var seed = GardenGrowth.SeedOf(before.TemplateId);
        var rewardStage = (before.Flags & GardenGrowth.SECOND_SPRING_FLAG) != 0 && seed?.m_matureTemplateID is > 0 and var mature
            ? mature : before.TemplateId;
        var xp = GardenGrowth.SeedOf(rewardStage)?.m_harvestXP ?? 0;
        GardeningProgress.AddXp(SessionActor.ActorRef, wizard, xp);

        // The harvest's loot: SpiralDB's NpcDropTable for the plant's stage template, as a chest's.
        var tables = ChestLootRoller.ResolveTableNames([], rewardStage, wizard.Zone);
        if (tables.Count > 0) {
            LootGranter.GrantAndDisplay(SessionActor.ActorRef, wizard,
                ChestLootRoller.Roll(tables, SessionActor.ActorRef, GetActiveGameObject(), wizard));
        }

        Logger.Information("{Wizard} harvested {Template} ({Count} drop tables, {Xp} gardening XP).",
            Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), before.TemplateId, tables.Count, xp));
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGSPELLINSPECT))]
    private void ReceiveGardeningInspect(WIZARDHOUSING_50_PROTOCOL.MSG_GARDENINGSPELLINSPECT message)
        => Logger.Information("Gardening inspect at ({X}, {Y}, {Z}), progress {Progress}.",
            Logger.Args(message.PositionX, message.PositionY, message.PositionZ, message.Progress));

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_MOVESEEDTOGARDENINGSHED))]
    private void ReceiveMoveSeedToShed(WIZARDHOUSING_50_PROTOCOL.MSG_MOVESEEDTOGARDENINGSHED message) {
        if (!TryGetShed(message.GardeningShedID, out var house, out var placed, out var shedItem)) {
            return;
        }

        // The seeds come out of the backpack, one item a seed.
        var wizard = GetActiveWizard();
        var count = (int) Math.Min(message.Count, MAX_SHED_MOVE);
        var seeds = wizard.InventoryBehavior.Items.Where(item => ItemHelper.GetTemplateId(item) == message.SeedTemplateID).Take(count).ToList();
        if (seeds.Count == 0 || !GardenGrowth.IsSeed(message.SeedTemplateID)) {
            HandleForgedRequest($"store {message.Count} of {message.SeedTemplateID}, which are not seeds in the backpack");

            return;
        }

        var stored = HousingItems.ShedSeedsOf(shedItem);
        stored.AddRange(Enumerable.Repeat(message.SeedTemplateID, seeds.Count));
        if (!ChangeShed(house, placed, shedItem, stored)) {
            InformGameClient("The seeds could not be put in the shed.");

            return;
        }

        foreach (var seed in seeds) {
            if (wizard.RemoveItemFromInventory(seed.m_globalID)) {
                ItemSync.SendRemoved(SessionActor.ActorRef, wizard, seed.m_globalID);
            }
        }

        Logger.Information("{Wizard} stored {Count} of seed {Seed} in their shed.",
            Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), seeds.Count, message.SeedTemplateID));
    }

    [MessageHandler(typeof(WIZARDHOUSING_50_PROTOCOL.MSG_MOVESEEDFROMGARDENINGSHED))]
    private void ReceiveMoveSeedFromShed(WIZARDHOUSING_50_PROTOCOL.MSG_MOVESEEDFROMGARDENINGSHED message) {
        if (!TryGetShed(message.GardeningShedID, out var house, out var placed, out var shedItem)) {
            return;
        }

        // As many as the shed holds and the backpack has room for.
        var wizard = GetActiveWizard();
        var stored = HousingItems.ShedSeedsOf(shedItem);
        var held = stored.Count(seed => seed == message.SeedTemplateID);
        var count = (int) Math.Min(Math.Min(message.Count, (uint) held), (uint) wizard.InventoryBehavior.FreeSlots);
        if (count <= 0) {
            InformGameClient(held == 0 ? "The shed holds none of those seeds." : "Your backpack is full.");

            return;
        }

        for (var taken = 0; taken < count; taken++) {
            stored.Remove(message.SeedTemplateID);
        }

        if (!ChangeShed(house, placed, shedItem, stored)) {
            InformGameClient("The seeds could not be taken from the shed.");

            return;
        }

        for (var given = 0; given < count; given++) {
            if (wizard.AddItemToInventory(message.SeedTemplateID, out var seed)) {
                ItemSync.SendAdded(SessionActor.ActorRef, wizard, seed);
            }
        }

        Logger.Information("{Wizard} took {Count} of seed {Seed} from their shed.",
            Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), count, message.SeedTemplateID));
    }

    // The house the wizard is in, when it is their own; telling them, when it is not, that only its owner can do this.
    private bool TryGetOwnHouse(Wizard wizard, string action, out HouseState house) {
        house = wizard.AttachedLotGid == 0 ? null : HouseRegistry.Get(wizard.AttachedLotGid);
        if (house is not null && house.OwnerCharId == wizard.CharId) {
            return true;
        }

        InformGameClient($"Only the owner of this house can {action}.");

        return false;
    }

    // The patches of a garden change sent at once, to everyone in the house.
    private void BroadcastNow(GardenBlob.GardenPatches patches) {
        foreach (var patch in patches.Now) {
            ZoneBroadcast(patch, isSelfless: false, ZoneBroadcastTarget.Players);
        }
    }

    // The owner's gardening shed placed in the house they are in, by its object's GID, and its item.
    private bool TryGetShed(ulong gid, out HouseState house, out PlacedItem placed, out WizClientObjectItem item) {
        placed = null;
        item = null;
        var wizard = GetActiveWizard();
        if (!TryGetOwnHouse(wizard, "use its shed", out house)) {
            return false;
        }

        if (!house.TryFindByGid(gid, out placed, out var subType) || placed is null || subType != HousingItems.SEED_SHED_SUB_TYPE) {
            HandleForgedRequest($"use object {gid}, which is not a gardening shed in the house");

            return false;
        }

        item = placed.ItemGid == 0 ? null : WizardItemCollection.GetItem(wizard.CharId, placed.ItemGid);
        if (item is null) {
            Logger.Warning("The gardening shed {ItemId} of character {CharId} has no item document.", Logger.Args(placed.ItemGid, wizard.CharId));
            InformGameClient("This shed cannot be used.");

            return false;
        }

        return true;
    }

    // Saves a shed's seeds on its item and in the house, and patches every client in the house.
    private bool ChangeShed(HouseState house, PlacedItem placed, WizClientObjectItem item, List<uint> seeds) {
        var data = HousingItems.ShedData(item, seeds);
        if (!HousingGids.Fits(1, data.Length) || !WizardItemCollection.SaveGardeningShed(GetActiveWizard().CharId, placed.ItemGid, seeds)) {
            return false;
        }

        var change = house.TryUpdate(placed.Id, stored => stored with { Custom = data });
        if (!change.Done) {
            return false;
        }

        ZoneBroadcast(new WIZARDHOUSING_50_PROTOCOL.MSG_PATCHHOUSINGGARDENINGSHED {
            Data = data,
            SubType = change.SubType,
            PackageNumber = 0,
            VersionNumber = change.Revision,
            GIDID = change.GidId,
        }, isSelfless: false, ZoneBroadcastTarget.Players);

        return true;
    }

}
