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
 * GARDENING COMMANDS
 * ========================================================================
 *
 * PURPOSE:
 * Gardening test commands: set the gardening rank and XP, add XP, age the plants of the house the wizard is in, and take
 * plant items that are not seeds (later stages a bad drop gave) out of the backpack, and learn every garden spell.
 *
 * USAGE EXAMPLE:
 * .garden level <rank> [xp]    .garden xp <amount>    .garden grow <hours>    .garden needs [hours overdue]    .garden purge
 * .garden spells    .garden pest
 *
 * NOTE:
 * - The XP given to `level` is into the rank; the wizard keeps a running total (GardeningLevels).
 * - `grow` moves the plants' stage and harvest times back (not their needs, which would all come overdue and wilt the
 *   plants) and sends the garden again (the client keeps its own copy of the times); the next growth tick grows them.
 * - `pest` puts a pest from its own list on every young or mature plant without one (a shield may keep it away).
 * - `needs` brings every scheduled need to now (or that many hours before, overdue, to test wilting); the next growth
 *   tick shows them.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using Akka.Actor;
using System.Linq;
using Imlight.CoreLib.Game.Gardening;
using Imlight.CoreLib.Game.Housing.Houses;
using Imlight.CoreLib.Game.Spells;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Commands.Protocols;

internal class CommandGardeningProtocol : CommandProtocol {

    internal override string Group { get; set; } = "garden";

    [Command("level")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void SetLevelCommand([Remainder] string arguments) {
        var parts = (arguments ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !byte.TryParse(parts[0], out var level)) {
            InformSenderClient("Usage: .garden level <rank> [xp]");

            return;
        }

        var xp = parts.Length > 1 && int.TryParse(parts[1], out var given) ? given : 0;
        GardeningProgress.Set(Context.SessionActor, Context.Character, level, GardeningLevels.XpToReach(level) + xp);
        InformSenderClient($"Gardening rank {level}, {xp} XP into it ({Context.Character.GameStats.m_gardeningXP} in all).");
    }

    [Command("xp")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void AddXpCommand(string amount) {
        if (!int.TryParse(amount, out var xp) || xp <= 0) {
            InformSenderClient("Usage: .garden xp <amount>");

            return;
        }

        GardeningProgress.AddXp(Context.SessionActor, Context.Character, xp);
        InformSenderClient($"Gardening rank {Context.Character.GameStats.m_gardeningLevel}, " +
                           $"{Context.Character.GameStats.m_gardeningXP} XP.");
    }

    [Command("grow")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void GrowCommand(string hours) {
        if (!double.TryParse(hours, out var given) || given <= 0 || given > 24 * 365) {
            InformSenderClient("Usage: .garden grow <hours>");

            return;
        }

        var lotGid = Context.Character.AttachedLotGid;
        var house = lotGid == 0 ? null : HouseRegistry.Get(lotGid);
        if (house is null) {
            InformSenderClient("Go into a house first.");

            return;
        }

        if (house.AgeGarden((long) (given * 3600)) is not { } garden) {
            InformSenderClient("The garden could not be stored.");

            return;
        }

        // Everyone in the house loads the garden again, with the plants' new times.
        Context.ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
            Message = GardenBlob.MessageFor(lotGid, garden),
            Selfless = false,
            Sender = Context.SessionActor,
            Targets = ZoneBroadcastTarget.Players,
        }, Context.SessionActor);
        InformSenderClient($"{garden.Plots.Count} plants aged {given} hours; they grow within 10 seconds.");
    }

    [Command("purge")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void PurgeCommand() {
        var wizard = Context.Character;
        var stray = wizard.InventoryBehavior.Items
            .Where(item => GardenGrowth.SeedOf(ItemHelper.GetTemplateId(item)) is not null && !GardenGrowth.IsSeed(ItemHelper.GetTemplateId(item)))
            .ToList();
        var removed = 0;
        foreach (var item in stray) {
            if (wizard.RemoveItemFromInventory(item.m_globalID)) {
                ItemSync.SendRemoved(Context.SessionActor, wizard, item.m_globalID);
                removed++;
            }
        }

        InformSenderClient($"Removed {removed} plant items that are not seeds.");
    }

    [Command("spells")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void LearnSpellsCommand() {
        // Every garden spell that is learned: not a treasure card (" TC" in its name), and not Plant Seed, the client's own
        // ("Internal - DO NOT CAST": the soil spell that lays no soil, priced as planting).
        var learned = 0;
        foreach (var (templateId, template) in SpellFactory.TemplatesIn("Spells/Gardening Spells/")) {
            if (template is not GardenSpellTemplate garden || template.m_name.ToString().Contains(" TC")
                || garden is { m_gardenSpellType: GardenSpellType.GS_SoilPreparation, m_soilTemplateID: 0 }
                || SpellFactory.GetSpell(templateId) is not { } spell || !Context.Character.LearnSpell(spell)) {
                continue;
            }

            Context.SessionActor.Tell(new WIZARD_12_PROTOCOL.MSG_ADDSPELLTOBOOK { SpellID = (int) templateId });
            learned++;
        }

        InformSenderClient($"Learned {learned} garden spells.");
    }

    [Command("needs")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void NeedsCommand([Remainder] string arguments = "") {
        // An optional number of hours makes the needs that much overdue, to test wilting.
        var overdue = double.TryParse((arguments ?? "").Trim(), out var hours) && hours > 0 ? (long) (hours * 3600) : 0;
        var lotGid = Context.Character.AttachedLotGid;
        var house = lotGid == 0 ? null : HouseRegistry.Get(lotGid);
        if (house is null) {
            InformSenderClient("Go into a house first.");

            return;
        }

        var count = house.BringNeedsDue(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - overdue);
        InformSenderClient($"{count} needs are due{(overdue > 0 ? $", {hours} hours overdue" : "")}; they show within 10 seconds.");
    }

    [Command("pest")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void PestCommand() {
        // A pest from its own list on every young or mature plant without one (a shield may keep it away).
        var lotGid = Context.Character.AttachedLotGid;
        var house = lotGid == 0 ? null : HouseRegistry.Get(lotGid);
        if (house is null) {
            InformSenderClient("Go into a house first.");

            return;
        }

        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var patches = house.ChangeGarden(plot => {
            var seed = GardenGrowth.SeedOf(plot.TemplateId);
            var list = seed?.m_pestList?.Where(entry => entry is not null && entry.m_pestTemplateID != 0).ToList();
            if (seed?.m_plantStage is not (PlantStage.PS_Young or PlantStage.PS_Mature) || (plot.Flags & GardenPests.PEST_FLAG) != 0
                || list is not { Count: > 0 }) {
                return plot;
            }

            return GardenPests.Arrive(plot, list[Random.Shared.Next(list.Count)].m_pestTemplateID, now);
        }, now);
        if (patches.Resend) {
            Context.ZoneActor.Tell(new ZONE_102_PROTOCOL.MSG_ZONEBROADCAST {
                Message = GardenBlob.MessageFor(lotGid, house.Garden()),
                Selfless = false,
                Sender = Context.SessionActor,
                Targets = ZoneBroadcastTarget.Players,
            }, Context.SessionActor);
        }

        InformSenderClient(patches.Resend ? "Pests have come to the garden." : "No plant could take a pest.");
    }

}
