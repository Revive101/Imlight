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
 * COMBAT CONVERSIONS
 * ========================================================================
 *
 * PURPOSE:
 * Plays hanging conversions (HangingConversionSpellEffect, kConvertHangingEffect):
 * a Gambit spends hanging effects on its target for an effect of its own (Wraith's
 * tier B spends the caster's blades for a weakness), and a convert turns one into
 * another (Solomon Crane's Convert Trap turns a friend's trap into a shield).
 *
 * USAGE EXAMPLE:
 * var taken = CombatConversions.Take(conversion, carrier, out var amount);
 * foreach (var output in CombatConversions.Outputs(conversion, taken, amount)) { ... }
 *
 * NOTE:
 * Read from the client's CombatSpellEffects::ProcessConvertHangingType and its predicate:
 * - The carrier's hanging effects are taken in their order (oldest first), skipping stun, dispel and confusion blocks and
 *   uncleansable cloaked wards. HE_Any takes charms, wards and over-time effects; HE_Specific only the types its
 *   m_specificEffectTypes list names (a list in the client, empty in every spell's data, so it takes none).
 * - m_disposition keeps beneficial or harmful ones; m_minEffectValue..m_maxEffectValue bounds their amount.
 * - School: an effect of the conversion's school, or any when that is "All"; with m_notDamageType, one of another
 *   school (for "All": any but "All").
 * - Fewer than m_minEffectCount (when above 0): nothing. More than m_maxEffectCount (when above 0): the first ones.
 * - A protected one loses its protection and stays (unless the conversion bypasses protection); the rest are removed.
 * - OES_MatchedSelectRank: every output whose m_rank is the number taken (Wraith's tier B lists ranks 1, 2, 2, 3, 3,
 *   3: three blades give three weaknesses), else those of the highest rank below it; OES_All: every output.
 * - m_scaleSourceEffectValue: the output's amount is m_sourceEffectValuePercent of the taken amounts' sum, truncated.
 * - m_applyToEffectSource: the output lands on the carrier; else on its own target (self: the caster).
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Imcodec.ObjectProperty.TypeCache;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// Plays hanging conversions.
/// </summary>
internal static class CombatConversions {

    /// <summary>
    /// Takes the hanging effects a conversion spends from one carrier.
    /// </summary>
    /// <param name="conversion">The conversion.</param>
    /// <param name="carrier">The participant whose effects it takes.</param>
    /// <param name="amount">The sum of the matched effects' amounts.</param>
    /// <returns>How many matched (the rank its outputs are chosen by), 0 for none.</returns>
    internal static int Take(HangingConversionSpellEffect conversion, CombatDuelSubCircle carrier, out int amount) {
        amount = 0;
        var matching = carrier._hangingEffects.Where(x => Matches(conversion, x)).ToList();
        if (conversion.m_minEffectCount > 0 && matching.Count < conversion.m_minEffectCount) {
            return 0;
        }

        if (conversion.m_maxEffectCount > 0 && conversion.m_maxEffectCount >= conversion.m_minEffectCount
                && matching.Count > conversion.m_maxEffectCount) {
            matching = matching.Take(conversion.m_maxEffectCount).ToList();
        }

        foreach (var effect in matching) {
            amount += effect.m_effectParam;
            if (effect.m_protected && !conversion.m_bypassProtection) {
                effect.m_protected = false;

                continue;
            }

            carrier._hangingEffects.Remove(effect);
        }

        return matching.Count;
    }

    /// <summary>
    /// The effects a conversion gives for what it took.
    /// </summary>
    /// <param name="conversion">The conversion.</param>
    /// <param name="taken">How many it took.</param>
    /// <param name="amount">The sum of their amounts.</param>
    /// <returns>Copies of its outputs to apply, without the empty ones (kInvalidSpellEffect: a Gambit that only clears).</returns>
    internal static IEnumerable<SpellEffect> Outputs(HangingConversionSpellEffect conversion, int taken, int amount) {
        var outputs = conversion.m_outputEffect?.Where(x => x is not null).ToList() ?? [];
        if (conversion.m_outputSelector == OutputEffectSelector.OES_MatchedSelectRank) {
            var rank = outputs.Any(x => x.m_rank == taken) ? taken
                : outputs.Where(x => x.m_rank < taken).Select(x => x.m_rank).DefaultIfEmpty(-1).Max();
            outputs = outputs.Where(x => x.m_rank == rank).ToList();
        }

        foreach (var output in outputs.Where(x => x.m_effectType != kSpellEffects.kInvalidSpellEffect)) {
            var copy = CombatEnchantments.CopyEffect(output);
            copy.m_converted = true;
            if (conversion.m_scaleSourceEffectValue) {
                copy.m_effectParam = (int) (conversion.m_sourceEffectValuePercent * amount);
            }

            yield return copy;
        }
    }

    private static bool Matches(HangingConversionSpellEffect conversion, SpellEffect effect) {
        if (!CombatHangingEffects.IsRemovable(effect)) {
            return false;
        }

        var kind = conversion.m_hangingEffectType switch {
            HangingEffectType.HE_Ward => CombatHangingEffects.IsWard(effect),
            HangingEffectType.HE_Charm => CombatHangingEffects.IsCharm(effect),
            HangingEffectType.HE_OverTime => CombatHangingEffects.IsOverTime(effect),
            HangingEffectType.HE_Specific => conversion.m_specificEffectTypes != kSpellEffects.kInvalidSpellEffect
                                             && effect.m_effectType == conversion.m_specificEffectTypes,
            _ => CombatHangingEffects.IsCharm(effect) || CombatHangingEffects.IsWard(effect) || CombatHangingEffects.IsOverTime(effect),
        };

        return kind && CombatHangingEffects.MatchesDisposition(effect, conversion.m_disposition)
            && effect.m_effectParam >= conversion.m_minEffectValue && effect.m_effectParam <= conversion.m_maxEffectValue
            && SchoolMatches(conversion, effect);
    }

    private static bool SchoolMatches(HangingConversionSpellEffect conversion, SpellEffect effect) {
        var own = conversion.m_sDamageType.ToString();
        var theirs = effect.m_sDamageType.ToString();
        var ownAll = string.Equals(own, "All", StringComparison.OrdinalIgnoreCase);
        var same = string.Equals(own, theirs, StringComparison.OrdinalIgnoreCase);

        return conversion.m_notDamageType
            ? ownAll ? !string.Equals(theirs, "All", StringComparison.OrdinalIgnoreCase) : !same
            : same || ownAll;
    }

}
