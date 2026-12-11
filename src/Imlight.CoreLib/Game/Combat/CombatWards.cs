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
 * COMBAT DEFENSIVE MODIFIER SYSTEM
 * ========================================================================
 * 
 * PURPOSE:
 * Manages damage resistance and absorption (wards) that modify incoming spell 
 * effects based on magic school and effect type.
 * 
 * USAGE EXAMPLE:
 * var wards = CombatWards.FindAppliedWards(target, effect);
 * int modifiedDamage = CombatWards.GetIncomingDamageFromWards(wards, initialDamage);
 * 
 * NOTE:
 * Handles different ward types including damage reductions, absorb shields,
 * and damage type conversion effects. Maintains proper application order for
 * multiple ward effects. The target's held effects (its aura, its shadow self)
 * and a global damage cap (Equalize) count on every hit and are never used up.
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Spells;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// Provides utility methods for handling defensive combat modifiers (wards) in combat.
/// </summary>
/// <remarks>
/// Manages the selection and application of incoming damage modifiers, determining which
/// wards affect specific incoming spells based on damage type. Handles both beneficial
/// (damage reducing, absorbing) and harmful (damage increasing) wards.
/// </remarks>
internal static class CombatWards {

    /// <summary>
    /// Finds all applied wards on the target that match the given spell effect.
    /// </summary>
    /// <param name="target">The target combat actor.</param>
    /// <param name="spellEffect">The spell effect to match.</param>
    /// <returns>A list of applied wards.</returns>
    internal static List<SpellEffect> FindAppliedWards(CombatDuelSubCircle target,
                                                       SpellEffect spellEffect,
                                                       kHangingDisposition disposition = kHangingDisposition.kBoth) {
        // As the client's CombatResolver::ProcessWards: the hanging list in its order (oldest first, shields and traps
        // together), one ward for each spell, enchantment, type, school and disposition, the first (oldest) of them.
        List<SpellEffect> wards = [.. GetDamageWards(target, spellEffect)
            .Where(x => CombatHangingEffects.MatchesDisposition(x, disposition))
            .DistinctBy(WardKey)];
        wards = CombatDamageModifiers.WithoutOverTimeWards(wards, spellEffect);

        // The target's aura counts on every hit, before its wards (the client's ProcessMultiroundWards runs first): copies,
        // which the hit never spends; its armor piercing is spent on them first.
        var auras = disposition == kHangingDisposition.kBoth
            ? CombatAuras.Clones(target, x => x.m_effectType is kSpellEffects.kModifyIncomingDamage or kSpellEffects.kModifyIncomingDamageFlat
                                                         or kSpellEffects.kMaximumIncomingDamage
                                          || IsStealWardFor(x, spellEffect))
            : [];

        // A global damage cap (Equalize) holds every hit under it while it is the global: copies too.
        var globalCaps = disposition == kHangingDisposition.kBoth
            ? CombatEffectApplicator.GetCurrentGlobalEffects(target._duelActor.Duel)
                .Where(x => x.m_effectType == kSpellEffects.kMaximumIncomingDamage)
                .Select(x => CombatHangingEffects.CopyForTarget(x, x.m_spellTemplateID))
            : [];

        return [.. auras, .. wards, .. globalCaps];
    }

    /// <summary>
    /// Calculates the incoming damage from the given wards.
    /// </summary>
    /// <param name="wards">The array of wards.</param>
    /// <param name="initialDamage">The initial damage amount.</param>
    /// <returns>The modified incoming damage.</returns>
    internal static int GetIncomingDamageFromWards(List<SpellEffect> wards, int initialDamage = 0) {
        foreach (var ward in wards) {
            if (CombatDamageModifiers.TryApplyIncomingModifier(ward, ref initialDamage)) {
                continue;
            }

            if (ward.m_effectType == kSpellEffects.kAbsorbDamage) {
                // Absorbs will absorb the flat damage, up to the effect param.
                var absorbAmount = ward.m_effectParam;
                var absorbedDamage = Math.Min(initialDamage, absorbAmount);

                ward.m_effectParam -= absorbedDamage;

                initialDamage -= absorbedDamage;
                continue;
            }

            // Type conversion wards change the school only, never the amount.
            if (ward.m_effectType == kSpellEffects.kModifyIncomingDamageType) {
                continue;
            }

            initialDamage = CombatCharms.ScaleByPercent(initialDamage, ward.m_effectParam / 100.0f);
        }

        return initialDamage;
    }

    /// <summary>
    /// The target's heal wards on a heal or a heal tick, as the client's ward pass plays them: its aura's first (copies,
    /// never spent), then its hanging ones oldest first, one per spell, type, school and disposition, of the heal's school
    /// or all schools. A percent ward scales the heal (CombatCharms.ScaleByPercent), a flat one adds to it, an absorb takes
    /// up to its pool; the hanging ones used are spent (an absorb when its pool is gone).
    /// </summary>
    /// <returns>The heal after the wards.</returns>
    internal static int ApplyIncomingHealWards(CombatDuelSubCircle target, int heal, string school) {
        bool Matches(SpellEffect x) => x.m_effectType is kSpellEffects.kModifyIncomingHeal or kSpellEffects.kModifyIncomingHealFlat
                                                        or kSpellEffects.kAbsorbHeal
                                       && (x.m_sDamageType == "All" || x.m_sDamageType == school || school == "All");

        var hanging = target._hangingEffects.Where(Matches).DistinctBy(WardKey).ToList();

        foreach (var ward in CombatAuras.Clones(target, Matches).Concat(hanging)) {
            switch (ward.m_effectType) {
                case kSpellEffects.kModifyIncomingHeal:
                    heal = CombatCharms.ScaleByPercent(heal, ward.m_effectParam / 100.0f);

                    break;
                case kSpellEffects.kModifyIncomingHealFlat:
                    heal = Math.Clamp(heal + ward.m_effectParam, -1_000_000, 1_000_000);

                    break;
                case kSpellEffects.kAbsorbHeal:
                    var absorbed = Math.Min(Math.Max(heal, 0), ward.m_effectParam);
                    ward.m_effectParam -= absorbed;
                    heal -= absorbed;

                    break;
            }
        }

        target._hangingEffects.RemoveAll(x => hanging.Any(used => ReferenceEquals(used, x))
                                           && (x.m_effectType != kSpellEffects.kAbsorbHeal || x.m_effectParam < 1));

        return Math.Max(heal, 0);
    }

    /// <summary>
    /// Retrieves a list of wards based on the specified magic school.
    /// </summary>
    /// <param name="wards">An array of spell effects representing the wards.</param>
    /// <param name="school">The magic school to filter the wards by.</param>
    /// <param name="finalSchool">The final magic school determined by the wards.</param>
    /// <returns>A list of spell effects that match the specified magic school.</returns>
    internal static List<SpellEffect> GetWardsBySchool(SpellEffect[] wards, string school, out string finalSchool) {
        var schoolWards = new List<SpellEffect>();
        finalSchool = school;

        foreach (var ward in wards) {
            if (ward.m_effectType == kSpellEffects.kModifyIncomingDamageType) {
                finalSchool = MagicSchools.GetMagicSchool((uint) ward.m_effectParam)?.m_schoolName ?? school;
            }

            if (ward.m_sDamageType == finalSchool.ToString() || ward.m_sDamageType == "All") {
                schoolWards.Add(ward);
            }
        }

        return schoolWards;
    }

    /// <summary>
    /// Removes the wards a hit used from the target: every used ward except absorbs, which stay until their pool is spent,
    /// and multi-round wards, which stay until their rounds run out.
    /// </summary>
    /// <param name="target">The combat participant that carries the wards.</param>
    /// <param name="usedWards">The wards that were applied to the hit.</param>
    /// <returns>How many were removed; each plays its burn (CombatHangingEffects.BurnTime).</returns>
    internal static int RemoveSpentWards(CombatDuelSubCircle target, List<SpellEffect> usedWards)
        => target._hangingEffects.RemoveAll(x => usedWards.Any(ward => ReferenceEquals(ward, x))
                                              && !CombatHangingEffects.IsMultiRound(x)
                                              && (x.m_effectType != kSpellEffects.kAbsorbDamage || x.m_effectParam < 1));

    // An incoming steal health ward meets only steal health hits (the client's ward for the type).
    private static bool IsStealWardFor(SpellEffect ward, SpellEffect hit)
        => ward.m_effectType == kSpellEffects.kModifyIncomingStealHealth && hit?.m_effectType == kSpellEffects.kStealHealth;

    // The client's one-ward-per key: spell, enchantment, type, school and disposition.
    private static (uint, uint, kSpellEffects, string, bool) WardKey(SpellEffect x)
        => (x.m_spellTemplateID, x.m_enchantmentSpellTemplateID, x.m_effectType, x.m_sDamageType.ToString(),
            CombatHangingEffects.IsHarmful(x));

    private static IEnumerable<SpellEffect> GetDamageWards(CombatDuelSubCircle target, SpellEffect hit) => target._hangingEffects
            .Where(x => IsStealWardFor(x, hit)
                     || x.m_effectType is kSpellEffects.kModifyIncomingDamage
                                       or kSpellEffects.kAbsorbDamage
                                       or kSpellEffects.kModifyIncomingDamageType
                                       or kSpellEffects.kModifyIncomingDamageOverTime
                     || CombatDamageModifiers.IsIncomingModifier(x.m_effectType));

}
