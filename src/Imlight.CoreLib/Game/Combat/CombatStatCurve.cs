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
 * COMBAT STAT CURVE
 * ========================================================================
 *
 * PURPOSE:
 * The client's stat rebalance for a caster's damage stat (EffectTargetPairList::
 * ProcessEquipmentEffectCharms) and a target's resist (CombatResolver::
 * ProcessEquipmentEffectWards): linear up to the duel's intersection, then a
 * curve that approaches its limit. The duel carries the curves' values
 * (m_scalarDamage, m_damageLimit, m_dK0, m_dN0; m_scalarResist, m_scalarPierce,
 * m_resistLimit, m_rK0, m_rN0) from the sigil's template.
 *
 * USAGE EXAMPLE:
 * var multiplier = CombatStatCurve.DamageMultiplier(duel, statFraction);
 * damage = CombatStatCurve.ApplyDamageStats(damage, multiplier, flatBonus);
 *
 * NOTE:
 * s = the stat in percent times m_scalarDamage; I = m_dK0 + m_dN0; L = m_damageLimit.
 * Up to I the multiplier is 1 + s / 100. Above it, with a = ln(100L / (100L - K)) / K
 * (1 / 100L when K = m_dK0 is 0) and b = ln(1 - I / 100L), x = a s - (a I + b), and the
 * multiplier is L - L / e^x + 1: it rises towards 1 + L.
 * Resist: r = the resist in percent times m_scalarResist, less the hit's remaining armor
 * piercing times m_scalarPierce (not below 0, when both are above 0); the multiplier is
 * 1 - r / 100 up to rK0 + rN0, else 1 - (L - L / e^x) with the resist values. The hit
 * loses its flat resist first, then t - t (1 - max(0, multiplier)), truncated.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using System;
using Imcodec.ObjectProperty.TypeCache;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// The client's stat rebalance curve.
/// </summary>
internal static class CombatStatCurve {

    private const int PARAM_LIMIT = 1_000_000;

    /// <summary>
    /// The multiplier a caster's damage stat gives, through the duel's curve (1 when the duel has no curve).
    /// </summary>
    /// <param name="duel">The duel, which holds the curve.</param>
    /// <param name="statFraction">The damage stat as a fraction (0.45 for 45%).</param>
    internal static float DamageMultiplier(Duel duel, float statFraction) {
        if (duel is null) {
            return 1.0f;
        }

        var s = statFraction * 100.0f * duel.m_scalarDamage;
        var k = duel.m_dK0;
        var intersection = k + duel.m_dN0;
        if (intersection >= s) {
            return s / 100.0f + 1.0f;
        }

        return Excess(s, k, intersection, duel.m_damageLimit) + 1.0f;
    }

    /// <summary>
    /// The multiplier a target's resist gives a hit, through the duel's curve (1 when the duel has no curve).
    /// </summary>
    /// <param name="duel">The duel, which holds the curve.</param>
    /// <param name="resistFraction">The target's resist for the hit's school as a fraction (0.45 for 45%).</param>
    /// <param name="armorPiercing">The hit's armor piercing left after the wards.</param>
    internal static float ResistMultiplier(Duel duel, float resistFraction, int armorPiercing) {
        var scalarResist = duel?.m_scalarResist ?? 1.0f;
        var scalarPierce = duel?.m_scalarPierce ?? 1.0f;
        var r = resistFraction * 100.0f * scalarResist;
        var pierce = armorPiercing * scalarPierce;
        if (r > 0 && pierce > 0) {
            r = Math.Max(r - pierce, 0);
        }

        if (duel is null || duel.m_rK0 + duel.m_rN0 >= r) {
            return 1.0f - r / 100.0f;
        }

        return 1.0f - Excess(r, duel.m_rK0, duel.m_rK0 + duel.m_rN0, duel.m_resistLimit);
    }

    // The curve past its intersection, shared by damage and resist: limit - limit / e^(a * value - (a * intersection + b)).
    private static float Excess(float value, float k, float intersection, float limit) {
        var limit100 = limit * 100.0f;
        var a = k == 0 ? 1.0f / limit100 : MathF.Log(limit100 / (limit100 - k)) / k;
        var b = MathF.Log(1.0f - intersection / limit100);
        var x = a * value + -(a * intersection + b);

        return limit - limit / MathF.Exp(x);
    }

    /// <summary>
    /// Applies a target's resist to a hit as the client does: the flat resist first (not below 0), then the multiplier
    /// (not below 0), truncated; a reduction never raises the hit, a boost never lowers it.
    /// </summary>
    internal static int ApplyResist(int damage, float multiplier, float flatReduction) {
        float held = Math.Clamp(damage, -PARAM_LIMIT, PARAM_LIMIT);
        var afterFlat = Math.Clamp(Math.Max((int) (held - flatReduction), 0), -PARAM_LIMIT, PARAM_LIMIT);
        var reduction = 1.0f - Math.Max(0.0f, multiplier);
        var result = (int) (afterFlat - reduction * afterFlat);
        if (reduction < 0 && afterFlat > result || reduction > 0 && afterFlat < result) {
            result = afterFlat;
        }

        return Math.Clamp(result, -PARAM_LIMIT, PARAM_LIMIT);
    }

    /// <summary>
    /// Applies a caster's damage stats to an amount as the client does: the amount (held to a million) times the
    /// multiplier, truncated, plus the flat bonus, truncated.
    /// </summary>
    internal static int ApplyDamageStats(int amount, float multiplier, float flatBonus) {
        float held = Math.Clamp(amount, -PARAM_LIMIT, PARAM_LIMIT);
        var scaled = Math.Clamp((int) (held * multiplier), -PARAM_LIMIT, PARAM_LIMIT);

        return scaled + (int) flatBonus;
    }

}
