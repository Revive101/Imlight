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
 * GARDEN NEEDS
 * ========================================================================
 *
 * PURPOSE:
 * A plant's five needs (water, sun, pollination, magic, music): when each comes, how long it may go unmet before the
 * plant wilts, and a growing spell meeting them.
 *
 * USAGE EXAMPLE:
 * var watered = GardenNeeds.Provide(plot, spell, now);
 *
 * NOTE:
 * - A stage has a need when its m_needs<Need>MinRate/MaxRate are set (the young and mature stages); the need comes again
 *   that long after it was met. Left unmet for m_needs<Need>WiltRate, the plant wilts (m_wiltTemplateID).
 * - The client's flags: a need shown is bit 2 + need (4 to 0x40). Bits 13 + need mark a need a good pest provides
 *   (patch 7); a growing spell clears the shown needs it provides (m_providesWater, ...), sent as the plant's flags.
 * - Meeting the last need of a wilting plant revives it to its young stage; the client does the same on the patch.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Gardening;

internal static class GardenNeeds {

    internal const int COUNT = 5;

    /// <summary>
    /// The flags of every need shown.
    /// </summary>
    internal const uint SHOWN_FLAGS = 0x7C;

    internal static uint ShownFlag(int need) => 4u << need;

    /// <summary>
    /// When a need comes next (or came, while it is shown); 0 for none.
    /// </summary>
    internal static long At(GardenPlot plot, int need) => need switch {
        0 => plot.WaterAt,
        1 => plot.SunAt,
        2 => plot.PollinationAt,
        3 => plot.MagicAt,
        _ => plot.MusicAt,
    };

    internal static GardenPlot WithAt(GardenPlot plot, int need, long at) => need switch {
        0 => plot with { WaterAt = at },
        1 => plot with { SunAt = at },
        2 => plot with { PollinationAt = at },
        3 => plot with { MagicAt = at },
        _ => plot with { MusicAt = at },
    };

    /// <summary>
    /// How long a need may go unmet before the plant wilts; 0 for never.
    /// </summary>
    internal static long WiltAfter(SeedBehaviorTemplate seed, int need) => GardenGrowth.Seconds((string) (need switch {
        0 => seed.m_needsWaterWiltRate,
        1 => seed.m_needsSunWiltRate,
        2 => seed.m_needsPollinationWiltRate,
        3 => seed.m_needsMagicWiltRate,
        _ => seed.m_needsMusicWiltRate,
    }));

    /// <summary>
    /// When a need comes next after a time: between the stage's least and most rate; 0 when the stage does not have it.
    /// </summary>
    internal static long Next(SeedBehaviorTemplate seed, int need, long from) {
        var (min, max) = Rates(seed, need);

        return Has(seed, need) ? from + GardenGrowth.Between(min, max) : 0;
    }

    /// <summary>
    /// Whether a stage has a need: a stage without it has no most rate (0).
    /// </summary>
    internal static bool Has(SeedBehaviorTemplate seed, int need) {
        var (min, max) = Rates(seed, need);

        return seed is not null && Math.Max(GardenGrowth.Seconds(min), GardenGrowth.Seconds(max)) > 0;
    }

    private static (string Min, string Max) Rates(SeedBehaviorTemplate seed, int need) => seed is null ? ("", "") : need switch {
        0 => ((string) seed.m_needsWaterMinRate, (string) seed.m_needsWaterMaxRate),
        1 => ((string) seed.m_needsSunMinRate, (string) seed.m_needsSunMaxRate),
        2 => ((string) seed.m_needsPollinationMinRate, (string) seed.m_needsPollinationMaxRate),
        3 => ((string) seed.m_needsMagicMinRate, (string) seed.m_needsMagicMaxRate),
        _ => ((string) seed.m_needsMusicMinRate, (string) seed.m_needsMusicMaxRate),
    };

    /// <summary>
    /// The plant on entering a stage: its needs scheduled from the start, none shown; or, with <paramref name="keepUnmet"/>,
    /// a need it shows still shown (from when it came, toward wilting) when the new stage has it too, as in retail.
    /// </summary>
    internal static GardenPlot Schedule(GardenPlot plot, SeedBehaviorTemplate seed, long start, bool keepUnmet = false) {
        var shown = 0u;
        for (var need = 0; need < COUNT; need++) {
            if (keepUnmet && (plot.Flags & ShownFlag(need)) != 0 && Has(seed, need)) {
                shown |= ShownFlag(need);

                continue;
            }

            plot = WithAt(plot, need, seed is null ? 0 : Next(seed, need, start));
        }

        return plot with { Flags = (plot.Flags & ~SHOWN_FLAGS) | shown };
    }

    /// <summary>
    /// Whether a growing spell provides a need.
    /// </summary>
    internal static bool Provides(GardenSpellTemplate spell, int need) => need switch {
        0 => spell.m_providesWater,
        1 => spell.m_providesSun,
        2 => spell.m_providesPollination,
        3 => spell.m_providesMagic,
        _ => spell.m_providesMusic,
    };

    /// <summary>
    /// The plant after a growing spell: each shown need it provides is met and comes again later; a wilting plant whose
    /// needs are all met is revived to its young stage.
    /// </summary>
    /// <returns>The same plant when the spell meets none of its needs.</returns>
    internal static GardenPlot Provide(GardenPlot plot, GardenSpellTemplate spell, long now) {
        var seed = GardenGrowth.SeedOf(plot.TemplateId);
        if (seed is null) {
            return plot;
        }

        var met = plot;
        for (var need = 0; need < COUNT; need++) {
            if ((plot.Flags & ShownFlag(need)) == 0 || !Provides(spell, need)) {
                continue;
            }

            met = WithAt(met, need, Next(seed, need, now)) with { Flags = met.Flags & ~ShownFlag(need) };
        }

        return met == plot ? plot : ReviveIfWell(met, now);
    }

    /// <summary>
    /// A wilting plant with no need shown and no bad pest left: back at its young stage, as the client does on the patch
    /// that leaves it so. Any other plant is the same.
    /// </summary>
    internal static GardenPlot ReviveIfWell(GardenPlot plot, long now) {
        var seed = GardenGrowth.SeedOf(plot.TemplateId);
        if (seed?.m_plantStage != PlantStage.PS_Wilting || seed.m_youngTemplateID == 0
            || (plot.Flags & SHOWN_FLAGS) != 0 || GardenPests.HasBadPest(plot)) {
            return plot;
        }

        var young = GardenGrowth.SeedOf(seed.m_youngTemplateID);

        return Schedule(plot with { TemplateId = seed.m_youngTemplateID, StageStart = now, HarvestAt = 0 }, young, now)
            with { PestCheckAt = now + GardenPests.CheckEvery(young) };
    }

}
