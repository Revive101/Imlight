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
 * GARDEN PESTS
 * ========================================================================
 *
 * PURPOSE:
 * Pests and pest shields: a young or mature plant rolling for a pest from its stage's list, a shield keeping pests of
 * its rank and below away (or providing a need), an insect spell zapping a pest.
 *
 * USAGE EXAMPLE:
 * var pest = GardenPests.Roll(seed);
 *
 * NOTE:
 * - A stage rolls every m_pestUpdateRate, each PestEntry at m_percentPerHour percent an hour of it; one pest at a time.
 * - A pest (PestBehaviorTemplate): m_pestRank; a bad one wilts the plant after m_wiltMinRate to m_wiltMaxRate and stops
 *   its harvests; a good one (m_goodPest, the Pixies) harms nothing and leaves after that time.
 * - A shield is a pest template too: its rank is the strongest pest it keeps
 *   away, its wilt rate how long it lasts (48 or 96 hours); one providing a need (rank 0: Monsoon, Solar Flares, Bee
 *   Hive, Growzone Layer, Wind Chimes) meets that need while it lasts.
 * - The client's flags: 0x80 a pest, 0x400 a good one, 0x100 a shield; bits 13-17 the needs a shield provides.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Concurrent;
using System.Linq;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Gardening;

internal static class GardenPests {

    internal const uint PEST_FLAG = 0x80;
    internal const uint SHIELD_FLAG = 0x100;
    internal const uint GOOD_PEST_FLAG = 0x400;
    internal const uint PROVIDED_FLAGS = 0x1F << 13;

    // Templates never change at run time: each pest or shield is looked up once.
    private static readonly ConcurrentDictionary<uint, PestBehaviorTemplate> s_pests = new();

    /// <summary>
    /// The pest behavior of a pest or shield template, or null.
    /// </summary>
    internal static PestBehaviorTemplate PestOf(uint templateId)
        => s_pests.GetOrAdd(templateId, id
            => (CoreObjectFactory.GetCoreTemplate(id) as GameObjectTemplate)?.m_behaviors?.OfType<PestBehaviorTemplate>().FirstOrDefault());

    /// <summary>
    /// How often a stage rolls for a pest, in seconds; 0 for never.
    /// </summary>
    internal static long CheckEvery(SeedBehaviorTemplate seed)
        => seed is { m_pestList.Count: > 0 } ? GardenGrowth.Seconds((string) seed.m_pestUpdateRate) : 0;

    /// <summary>
    /// A stage's roll for a pest: the first of its list that comes, or 0.
    /// </summary>
    internal static uint Roll(SeedBehaviorTemplate seed) {
        var hours = CheckEvery(seed) / 3600.0;
        foreach (var entry in seed.m_pestList) {
            if (entry is not null && entry.m_pestTemplateID != 0 && Random.Shared.NextDouble() < entry.m_percentPerHour / 100.0 * hours) {
                return entry.m_pestTemplateID;
            }
        }

        return 0;
    }

    /// <summary>
    /// A pest arriving on a plant, unless its shield keeps it away.
    /// </summary>
    /// <returns>The same plant when the pest is kept away or is not a pest.</returns>
    internal static GardenPlot Arrive(GardenPlot plot, uint pestId, long at) {
        var pest = PestOf(pestId);
        var shield = plot.ProtectionTemplate != 0 && plot.ProtectionUntil > at ? PestOf(plot.ProtectionTemplate) : null;
        if (pest is null || (shield is not null && shield.m_pestRank >= pest.m_pestRank)) {
            return plot;
        }

        return plot with {
            PestTemplate = pestId,
            PestUntil = at + GardenGrowth.Between((string) pest.m_wiltMinRate, (string) pest.m_wiltMaxRate),
            Flags = (plot.Flags & ~GOOD_PEST_FLAG) | PEST_FLAG | (pest.m_goodPest ? GOOD_PEST_FLAG : 0),
        };
    }

    /// <summary>
    /// A plant without its pest.
    /// </summary>
    internal static GardenPlot Gone(GardenPlot plot)
        => plot with { PestTemplate = 0, PestUntil = 0, Flags = plot.Flags & ~(PEST_FLAG | GOOD_PEST_FLAG) };

    /// <summary>
    /// Whether a plant has a bad pest.
    /// </summary>
    internal static bool HasBadPest(GardenPlot plot) => (plot.Flags & PEST_FLAG) != 0 && (plot.Flags & GOOD_PEST_FLAG) == 0;

    /// <summary>
    /// An insect spell on a plant: its bad pest zapped when the spell is strong enough.
    /// </summary>
    /// <param name="tooStrong">Set when the plant's pest is stronger than the spell.</param>
    internal static GardenPlot Zap(GardenPlot plot, int zapLevel, long now, ref bool tooStrong) {
        if (!HasBadPest(plot)) {
            return plot;
        }

        if ((PestOf(plot.PestTemplate)?.m_pestRank ?? 0) > zapLevel) {
            tooStrong = true;

            return plot;
        }

        return GardenNeeds.ReviveIfWell(Gone(plot), now);
    }

    /// <summary>
    /// A shield put on a plant: it lasts its time; one that provides needs meets them while it lasts.
    /// </summary>
    internal static GardenPlot Protect(GardenPlot plot, uint shieldId, long now) {
        var shield = PestOf(shieldId);
        if (shield is null) {
            return plot;
        }

        var provided = 0u;
        var flags = plot.Flags & ~(SHIELD_FLAG | PROVIDED_FLAGS);
        for (var need = 0; need < GardenNeeds.COUNT; need++) {
            if (Provides(shield, need)) {
                provided |= 1u << (13 + need);
                flags &= ~GardenNeeds.ShownFlag(need);
            }
        }

        var protectedPlot = plot with {
            ProtectionTemplate = shieldId,
            ProtectionUntil = now + GardenGrowth.Between((string) shield.m_wiltMinRate, (string) shield.m_wiltMaxRate),
            Flags = flags | (provided != 0 ? provided : SHIELD_FLAG),
        };

        return GardenNeeds.ReviveIfWell(protectedPlot, now);
    }

    /// <summary>
    /// Whether a plant's shield meets a need now.
    /// </summary>
    internal static bool ShieldProvides(GardenPlot plot, int need, long at)
        => plot.ProtectionTemplate != 0 && plot.ProtectionUntil > at && PestOf(plot.ProtectionTemplate) is { } shield && Provides(shield, need);

    /// <summary>
    /// A plant whose shield has run out.
    /// </summary>
    internal static GardenPlot Unshielded(GardenPlot plot)
        => plot with { ProtectionTemplate = 0, ProtectionUntil = 0, Flags = plot.Flags & ~(SHIELD_FLAG | PROVIDED_FLAGS) };

    private static bool Provides(PestBehaviorTemplate shield, int need) => need switch {
        0 => shield.m_providesWater,
        1 => shield.m_providesSun,
        2 => shield.m_providesPollination,
        3 => shield.m_providesMagic,
        _ => shield.m_providesMusic,
    };

}
