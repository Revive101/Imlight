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
 * GARDEN GROWTH
 * ========================================================================
 *
 * PURPOSE:
 * How a plant grows: each stage's template names the next stage (m_nextStageTemplateID) and how long the stage lasts
 * (m_nextStageRate, "1m", "16d0h0m", "14h25m0s").
 *
 * USAGE EXAMPLE:
 * var grown = GardenGrowth.Grow(plot, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), loaded: true);
 *
 * NOTE:
 * - A seed lasts a minute, then the seedling, young and mature stages their own times, ending at the elder stage, which
 *   has no next stage.
 * - Needs (GardenNeeds): a young or mature plant's needs come on their rates, only while its house is loaded (as on
 *   retail); they do not stop its growth, but one left unmet past its wilt rate wilts the plant (its Sick stage, which
 *   dies after its own stage time). The client harvests only a plant with no need shown.
 * - Pests (GardenPests): a young or mature plant rolls for one while its house is loaded; a bad pest stops its harvests
 *   and wilts it in its time.
 * - Harvest: a mature plant is ready (flag 2) every m_harvestMinRate to m_harvestMaxRate, up to m_maximumNumberOfHarvests;
 *   an elder's rates are 0, so it is ready on the tick after it arrives, and its harvest takes it. A plant is never made
 *   ready on the tick it changes stage: the client plays the ready animation only on a model already loaded.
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
using System.Text.RegularExpressions;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Gardening;

internal static partial class GardenGrowth {

    [GeneratedRegex(@"(\d+)\s*([dhms])", RegexOptions.IgnoreCase)]
    private static partial Regex RatePart();

    // Templates and their rates never change at run time: each is looked up and parsed once (a growth tick asks for
    // every plant's several times).
    private static readonly ConcurrentDictionary<uint, SeedBehaviorTemplate> s_seeds = new();
    private static readonly ConcurrentDictionary<string, long> s_rates = new();

    /// <summary>
    /// The seed behavior of a plant template, or null when the template is not a plant.
    /// </summary>
    internal static SeedBehaviorTemplate SeedOf(uint templateId)
        => s_seeds.GetOrAdd(templateId, id
            => (CoreObjectFactory.GetCoreTemplate(id) as GameObjectTemplate)?.m_behaviors?.OfType<SeedBehaviorTemplate>().FirstOrDefault());

    /// <summary>
    /// Whether a template is a seed: a plant whose next stage is a seedling. The later stages are plant templates too, and
    /// the client offers them for planting if a backpack holds one.
    /// </summary>
    internal static bool IsSeed(uint templateId)
        => SeedOf(templateId) is { m_plantStage: not PlantStage.PS_Seedling } seed
           && SeedOf(seed.m_nextStageTemplateID)?.m_plantStage == PlantStage.PS_Seedling;

    /// <summary>
    /// The seconds a rate such as "2d0h0m" stands for; 0 for none.
    /// </summary>
    internal static long Seconds(string rate) => s_rates.GetOrAdd(rate ?? "", ParseSeconds);

    private static long ParseSeconds(string rate) {
        long seconds = 0;
        foreach (Match part in RatePart().Matches(rate)) {
            var value = long.Parse(part.Groups[1].Value);
            seconds += char.ToLowerInvariant(part.Groups[2].Value[0]) switch {
                'd' => value * 86400,
                'h' => value * 3600,
                'm' => value * 60,
                _ => value,
            };
        }

        return seconds;
    }

    /// <summary>
    /// A random time between two rates, in seconds: at least 1, at most the larger rate (never below the least).
    /// </summary>
    internal static long Between(string min, string max) {
        var least = Seconds(min);
        var most = Math.Max(least, Seconds(max));

        return Math.Max(1, Random.Shared.NextInt64(least, most + 1));
    }

    /// <summary>
    /// When a plant's stage ends (Unix seconds), or 0 when it is the last.
    /// </summary>
    internal static long StageEnd(GardenPlot plot) {
        var seed = SeedOf(plot.TemplateId);
        if (seed is null || seed.m_nextStageTemplateID == 0) {
            return 0;
        }

        var seconds = Seconds((string) seed.m_nextStageRate);

        return seconds > 0 ? plot.StageStart + seconds : 0;
    }

    /// <summary>
    /// The client's plant flag for a plant ready to harvest (the client's harvest tool needs it).
    /// </summary>
    internal const uint READY_FLAG = 2;

    /// <summary>
    /// The client's flag for soil (a soil spell's patch, not a plant): its entry ends after its flags, and the spells and
    /// the harvest tool pass it by.
    /// </summary>
    internal const uint SOIL_FLAG = 1;

    /// <summary>
    /// The client's flag for an elder in Second Spring (the Stasis spell, patch 10): drawn as its mature stage, harvested
    /// again and again on the mature stage's times (MSG_GARDENINGHARVESTPLANTSECONDSPRING), never taken by a harvest.
    /// </summary>
    internal const uint SECOND_SPRING_FLAG = 0x800;

    /// <summary>
    /// The plant after the time that has passed, event by event in time order: its stages ending, its needs coming (only
    /// while its house is loaded), and a need left unmet too long wilting it; then ready to harvest when its harvest time
    /// has come.
    /// </summary>
    /// <param name="plot">The plant.</param>
    /// <param name="now">The time, Unix seconds.</param>
    /// <param name="loaded">Whether the house was loaded all along (a growth tick), so needs came; <c>false</c> on loading
    /// it, when the needs that fell due while it was not are rolled again from now.</param>
    internal static GardenPlot Grow(GardenPlot plot, long now, bool loaded) {
        // Soil is no plant.
        if ((plot.Flags & SOIL_FLAG) != 0) {
            return plot;
        }

        var stageBefore = plot.TemplateId;
        plot = ScheduleUnscheduled(plot, now);

        // A plant with stages that last no time would loop; the client's chains are short.
        for (var step = 0; step < 64; step++) {
            var seed = SeedOf(plot.TemplateId);
            if (seed is null) {
                break;
            }

            var growing = seed.m_plantStage is PlantStage.PS_Young or PlantStage.PS_Mature;
            long when = long.MaxValue;
            Func<GardenPlot, GardenPlot> apply = null;

            void Consider(long at, Func<GardenPlot, GardenPlot> change) {
                if (at > 0 && at < when) {
                    (when, apply) = (at, change);
                }
            }

            var end = StageEnd(plot);
            Consider(end, p => Enter(p, SeedOf(p.TemplateId).m_nextStageTemplateID, end, now));

            for (var need = 0; growing && need < GardenNeeds.COUNT; need++) {
                var at = GardenNeeds.At(plot, need);
                var shownFlag = GardenNeeds.ShownFlag(need);
                var which = need;
                if ((plot.Flags & shownFlag) == 0) {
                    // A need comes only while the house is loaded, and not while a shield provides it (it comes again later).
                    if (loaded) {
                        Consider(at, p => GardenPests.ShieldProvides(p, which, at)
                            ? GardenNeeds.WithAt(p, which, GardenNeeds.Next(seed, which, at))
                            : p with { Flags = p.Flags | shownFlag });
                    }

                    continue;
                }

                var wiltAfter = GardenNeeds.WiltAfter(seed, need);
                if (seed.m_wiltTemplateID != 0 && wiltAfter > 0) {
                    Consider(at + wiltAfter, p => Wilt(p, seed, at + wiltAfter));
                }
            }

            if (growing && loaded && (plot.Flags & GardenPests.PEST_FLAG) == 0) {
                var checkAt = plot.PestCheckAt;
                Consider(checkAt, p => GardenPests.Arrive(p, GardenPests.Roll(seed), checkAt) with {
                    PestCheckAt = checkAt + Math.Max(1, GardenPests.CheckEvery(seed)),
                });
            }

            // A bad pest wilts the plant in its time; a good one leaves.
            if ((plot.Flags & GardenPests.PEST_FLAG) != 0 && plot.PestUntil > 0) {
                var until = plot.PestUntil;
                Consider(until, p => GardenPests.HasBadPest(p) && growing && seed.m_wiltTemplateID != 0
                    ? Wilt(p, seed, until) with { PestUntil = 0 }
                    : GardenPests.HasBadPest(p) ? p with { PestUntil = 0 } : GardenPests.Gone(p));
            }

            if (plot.ProtectionTemplate != 0) {
                Consider(plot.ProtectionUntil, GardenPests.Unshielded);
            }

            if (apply is null || when > now) {
                break;
            }

            plot = apply(plot);
        }

        if (!loaded) {
            plot = RollAgain(plot, now);
        }

        // A plant is made ready on a later tick than the one it changes stage on: the client plays its ready animation
        // ("Happy") when the flag arrives, and only on a model already loaded, which a new stage's is not.
        if (plot.TemplateId != stageBefore) {
            return plot;
        }

        var current = SeedOf(plot.TemplateId);
        var ready = (plot.Flags & READY_FLAG) != 0;
        switch (current?.m_plantStage) {
            case PlantStage.PS_Angel when (plot.Flags & SECOND_SPRING_FLAG) != 0:
                // An elder in Second Spring is ready on the mature stage's harvest times.
                return !ready && plot.HarvestAt > 0 && now >= plot.HarvestAt ? plot with { Flags = plot.Flags | READY_FLAG } : plot;
            case PlantStage.PS_Angel:
                // An elder is harvested once, which takes it, so one still standing is ready (also one stored before harvests).
                return ready ? plot : plot with { Flags = plot.Flags | READY_FLAG };
            case PlantStage.PS_Mature:
                if (plot.HarvestAt == 0
                    && (current.m_maximumNumberOfHarvests == 0 || plot.HarvestCount < current.m_maximumNumberOfHarvests)) {
                    // A mature plant stored before harvests were kept.
                    plot = plot with { HarvestAt = NextHarvest(current, plot.StageStart) };
                }

                return !ready && plot.HarvestAt > 0 && now >= plot.HarvestAt ? plot with { Flags = plot.Flags | READY_FLAG } : plot;
            default:
                return plot;
        }
    }

    // A young or mature plant wilting: its Sick stage, its needs and pest kept (they must go for it to recover).
    private static GardenPlot Wilt(GardenPlot plot, SeedBehaviorTemplate seed, long at)
        => plot with { TemplateId = seed.m_wiltTemplateID, StageStart = at, HarvestAt = 0, Flags = plot.Flags & ~READY_FLAG };

    // On loading the house: the needs not shown whose time came while it was not loaded are rolled again from now.
    private static GardenPlot RollAgain(GardenPlot plot, long now) {
        var seed = SeedOf(plot.TemplateId);
        if (seed?.m_plantStage is not (PlantStage.PS_Young or PlantStage.PS_Mature)) {
            return plot;
        }

        for (var need = 0; need < GardenNeeds.COUNT; need++) {
            var at = GardenNeeds.At(plot, need);
            if (at > 0 && at <= now && (plot.Flags & GardenNeeds.ShownFlag(need)) == 0) {
                plot = GardenNeeds.WithAt(plot, need, GardenNeeds.Next(seed, need, now));
            }
        }

        // Pests come only while the house is loaded too.
        return plot.PestCheckAt > 0 && plot.PestCheckAt <= now ? plot with { PestCheckAt = now + GardenPests.CheckEvery(seed) } : plot;
    }

    // A young or mature plant stored before needs were kept: its needs are scheduled from now.
    private static GardenPlot ScheduleUnscheduled(GardenPlot plot, long now) {
        var seed = SeedOf(plot.TemplateId);
        if (seed?.m_plantStage is not (PlantStage.PS_Young or PlantStage.PS_Mature)) {
            return plot;
        }

        if (plot.PestCheckAt == 0 && GardenPests.CheckEvery(seed) > 0) {
            plot = plot with { PestCheckAt = now + GardenPests.CheckEvery(seed) };
        }

        for (var need = 0; need < GardenNeeds.COUNT; need++) {
            if (GardenNeeds.At(plot, need) != 0) {
                return plot;
            }
        }

        var flags = plot.Flags;

        return GardenNeeds.Schedule(plot, seed, now) with { Flags = flags };
    }

    /// <summary>
    /// The plant after a harvest: a mature plant waits for its next one (none past its harvest limit); an elder is gone.
    /// </summary>
    /// <returns>The plant, or null when the harvest takes it.</returns>
    internal static GardenPlot Harvested(GardenPlot plot, long now) {
        var seed = SeedOf(plot.TemplateId);
        if (seed?.m_plantStage == PlantStage.PS_Angel && (plot.Flags & SECOND_SPRING_FLAG) != 0) {
            // An elder in Second Spring stays, its next harvest on the mature stage's times.
            return plot with {
                Flags = plot.Flags & ~READY_FLAG,
                HarvestCount = plot.HarvestCount + 1,
                HarvestAt = SeedOf(seed.m_matureTemplateID) is { } matureStage ? NextHarvest(matureStage, now) : 0,
            };
        }

        if (seed?.m_plantStage != PlantStage.PS_Mature) {
            return null;
        }

        var count = plot.HarvestCount + 1;
        var limitReached = seed.m_maximumNumberOfHarvests > 0 && count >= seed.m_maximumNumberOfHarvests;

        return plot with {
            Flags = plot.Flags & ~READY_FLAG,
            HarvestCount = count,
            HarvestAt = limitReached ? 0 : NextHarvest(seed, now),
        };
    }

    /// <summary>
    /// An elder put in Second Spring (the Stasis spell): drawn as its mature stage and harvested on its times. Any other
    /// plant is the same.
    /// </summary>
    internal static GardenPlot SecondSpring(GardenPlot plot, long now) {
        var seed = SeedOf(plot.TemplateId);
        if (seed?.m_plantStage != PlantStage.PS_Angel || (plot.Flags & SECOND_SPRING_FLAG) != 0
            || SeedOf(seed.m_matureTemplateID) is not { } matureStage) {
            return plot;
        }

        return plot with {
            Flags = (plot.Flags | SECOND_SPRING_FLAG) & ~READY_FLAG,
            HarvestAt = NextHarvest(matureStage, now),
            HarvestCount = 0,
        };
    }

    /// <summary>
    /// A dead plant revived (the Revive spell): back at its young stage, its needs from now. Any other plant is the same.
    /// </summary>
    internal static GardenPlot Revived(GardenPlot plot, long now) {
        var seed = SeedOf(plot.TemplateId);
        if (seed?.m_plantStage != PlantStage.PS_Dead || seed.m_youngTemplateID == 0) {
            return plot;
        }

        return Enter(plot, seed.m_youngTemplateID, now, now);
    }

    // A plant entering a stage: a mature plant waits for its first harvest; an elder is ready from the next tick (its harvest
    // rates are 0: one harvest, which takes it).
    // Its needs are scheduled from now, not from when the stage began: a stage reached late (a house not loaded, a test's
    // jump in time) would otherwise bring its needs at once, overdue, and wilt the plant.
    private static GardenPlot Enter(GardenPlot plot, uint templateId, long start, long now) {
        var seed = SeedOf(templateId);
        var from = Math.Max(start, now);
        plot = GardenNeeds.Schedule(plot, seed, from, keepUnmet: true)
            with { PestCheckAt = GardenPests.CheckEvery(seed) is > 0 and var every ? from + every : 0 };

        // A pest, a shield and an unmet need the next stage has too stay with the plant into it; its readiness does not.
        var kept = plot.Flags & (GardenPests.PEST_FLAG | GardenPests.GOOD_PEST_FLAG | GardenPests.SHIELD_FLAG | GardenPests.PROVIDED_FLAGS
                                 | GardenNeeds.SHOWN_FLAGS);

        return seed?.m_plantStage switch {
            PlantStage.PS_Mature => plot with { TemplateId = templateId, Flags = kept, StageStart = start, HarvestAt = NextHarvest(seed, start), HarvestCount = 0 },
            PlantStage.PS_Dead => GardenPests.Gone(plot) with { TemplateId = templateId, Flags = kept & ~(GardenPests.PEST_FLAG | GardenPests.GOOD_PEST_FLAG), StageStart = start, HarvestAt = 0 },
            _ => plot with { TemplateId = templateId, Flags = kept, StageStart = start, HarvestAt = 0 },
        };
    }

    // A harvest time between the template's least and most.
    private static long NextHarvest(SeedBehaviorTemplate seed, long from)
        => from + Between((string) seed.m_harvestMinRate, (string) seed.m_harvestMaxRate);

}
