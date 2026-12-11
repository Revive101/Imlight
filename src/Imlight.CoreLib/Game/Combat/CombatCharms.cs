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
 * COMBAT OFFENSIVE MODIFIER SYSTEM
 * ========================================================================
 * 
 * PURPOSE:
 * Manages damage and healing boosts (charms) that modify outgoing spell effects
 * based on magic school and effect type.
 * 
 * USAGE EXAMPLE:
 * var charms = CombatCharms.FindAppliedCharms(caster, effects);
 * int modifiedDamage = CombatCharms.GetOutgoingDamageFromCharms(charms, effect, initialDamage);
 * 
 * NOTE:
 * Distinguishes between beneficial and harmful charms, ensuring proper
 * application order and stacking behavior for damage and healing modifiers.
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using Imcodec.ObjectProperty.TypeCache;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// Provides utility methods for handling offensive combat modifiers (charms) in combat.
/// </summary>
/// <remarks>
/// Manages the selection and application of outgoing damage and healing modifiers, determining
/// which charms affect specific spells based on the caster, target, and spell school. Handles
/// both beneficial (damage/healing boosting) and harmful (damage reducing) charms.
/// </remarks>
internal static class CombatCharms {

    /// <summary>
    /// Finds the applied charms from the given array of spell effects based on the caster.
    /// </summary>
    /// <param name="caster">The combat duel actor sub-circle representing the caster.</param>
    /// <param name="effects">The array of spell effects to search for applied charms.</param>
    /// <returns>A list of spell effects representing the applied charms.</returns>
    internal static List<SpellEffect> FindAppliedCharms(CombatDuelSubCircle caster,
                                                        SpellEffect[] effects,
                                                        kHangingDisposition disposition = kHangingDisposition.kBoth) {
        // As the client's charm pass: the caster's hanging list newest first; a charm counts when it applies to any of the
        // spell's effects, nested ones too (the client's eligibility checks walk into lists); one charm for each spell, type,
        // school and disposition (the newest of them).
        var spellEffects = CombatEnchantments.Walk(effects).ToList();
        var appliedCharms = Enumerable.Reverse(caster._hangingEffects)
            .Where(x => CombatHangingEffects.MatchesDisposition(x, disposition) && spellEffects.Any(e => Applies(x, e)))
            .ToList();

        appliedCharms = [.. appliedCharms.DistinctBy(x => (x.m_spellTemplateID, x.m_effectType, x.m_sDamageType.ToString(),
                                                           CombatHangingEffects.IsHarmful(x)))];

        // The aura's charms come first, as the client plays them (its aura and shadow lists before the hanging list).
        return [.. AuraCharms(caster, effects), .. appliedCharms, .. CombatDamageModifiers.FindOutgoingModifiers(caster, effects)];
    }

    /// <summary>
    /// Calculates the outgoing damage from the given array of charms and initial damage.
    /// </summary>
    /// <param name="charms">The array of spell effects representing the charms.</param>
    /// <param name="initialDamage">The initial damage value.</param>
    /// <returns>The calculated outgoing damage.</returns>
    internal static int GetOutgoingDamageFromCharms(SpellEffect[] charms, SpellEffect effect, int initialDamage = 0) {
        // A spell's charms are those that reach any of its effects; each effect takes only those that reach it.
        foreach (var charm in charms) {
            if (CombatDamageModifiers.IsOutgoingModifier(charm.m_effectType) || !Applies(charm, effect)) {
                continue;
            }

            initialDamage = ScaleByPercent(initialDamage, charm.m_effectParam / 100.0f);
        }

        return initialDamage;
    }

    /// <summary>
    /// Scales an amount by a charm's or ward's percent as the client does (its helper at 0x1420e3270): the amount, held to
    /// a million either way, times the percent plus itself in single precision, truncated; a gain never lowers it, a
    /// loss never raises it.
    /// </summary>
    /// <param name="value">The amount.</param>
    /// <param name="percent">The change as a fraction (0.35 for +35%).</param>
    /// <returns>The scaled amount.</returns>
    internal static int ScaleByPercent(int value, float percent) {
        const int LIMIT = 1_000_000;
        float held = Math.Clamp(value, -LIMIT, LIMIT);
        var scaled = (int) (held * percent + held);
        if (percent > 0 && value > scaled || percent < 0 && value < scaled) {
            scaled = value;
        }

        return Math.Clamp(scaled, -LIMIT, LIMIT);
    }

    /// <summary>
    /// Whether the effect deals damage that outgoing charms boost.
    /// </summary>
    // Whether a hanging charm boosts one of a spell's effects: a blade any damage effect of its school or of all schools, a
    // steal health charm a steal of its school, a heal charm (percent or flat) a heal, heal over time or heal by ward.
    internal static bool Applies(SpellEffect charm, SpellEffect effect) {
        if (IsDamageEffect(effect)) {
            return (charm.m_effectType == kSpellEffects.kModifyOutgoingDamage
                    || effect.m_effectType == kSpellEffects.kStealHealth && charm.m_effectType == kSpellEffects.kModifyOutgoingStealHealth)
                   && charm.m_effectParam != 0
                   && (charm.m_sDamageType == effect.m_sDamageType || charm.m_sDamageType == "All");
        }

        // The client's heal charms reach heals, heals over time and heals by ward, of any school.
        return effect.m_effectType is kSpellEffects.kHeal or kSpellEffects.kHealOverTime or kSpellEffects.kHealByWard
               && charm.m_effectType is kSpellEffects.kModifyOutgoingHeal or kSpellEffects.kModifyOutgoingHealFlat;
    }

    // The effect types the client's outgoing damage charm reaches (its eligibility check): damage, damage that cannot crit,
    // steal health, minion rank damage, a delayed cast, damage over time, deferred damage, damage per pip, divided damage
    // and maximum health damage.
    private static bool IsDamageEffect(SpellEffect effect) => effect.m_effectType is kSpellEffects.kDamage
                                                                                 or kSpellEffects.kDamageNoCrit
                                                                                 or kSpellEffects.kStealHealth
                                                                                 or kSpellEffects.kMinionRankDamage
                                                                                 or kSpellEffects.kDelayCast
                                                                                 or kSpellEffects.kDamageOverTime
                                                                                 or kSpellEffects.kDeferredDamage
                                                                                 or kSpellEffects.kDamagePerTotalPipPower
                                                                                 or kSpellEffects.kDivideDamage
                                                                                 or kSpellEffects.kMaxHealthDamage;

    /// <summary>
    /// The caster's aura modifiers for the spell's damage (of its schools) or heals: copies, which the cast does not
    /// spend.
    /// </summary>
    /// <summary>
    /// How many of the modifiers the caster's shadow self holds the spell uses. The client shows each as an outgoing charm
    /// (1.00 s on the caster, its spell's name: "Shadow Self Shepherd" before each Ghoul's steal), though none is spent.
    /// </summary>
    internal static int ShadowSelfChargesFor(CombatDuelSubCircle caster, IEnumerable<SpellEffect> effects) {
        var walked = CombatEnchantments.Walk(effects).ToList();

        return CombatShadow.HeldBy(caster).Count(x => walked.Any(e => Applies(x, e)));
    }

    // The charms the caster's aura (and shadow self) hold for the spell: the same rule as its hanging charms (Applies).
    private static IEnumerable<SpellEffect> AuraCharms(CombatDuelSubCircle caster, SpellEffect[] effects) {
        var walked = CombatEnchantments.Walk(effects).ToList();

        return CombatAuras.Clones(caster, x => walked.Any(e => Applies(x, e)));
    }
            
}
