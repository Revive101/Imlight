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
 * COMBAT AFTERLIFE
 * ========================================================================
 *
 * PURPOSE:
 * Plays afterlife effects (Guardian Angel, a boss's Guardian Spirit): an afterlife hangs on its target, and when the
 * target falls it is spent and its heal raises the target again.
 *
 * USAGE EXAMPLE:
 * CombatAfterlife.Apply(effect, targets, context);     // a kAfterlife effect list: hangs it (a negative param removes)
 * CombatAfterlife.Revive(circles);                     // after anything that may have felled someone
 *
 * NOTE:
 * The client's afterlife is an effect list of type kAfterlife holding what happens after the defeat (a heal of a share of
 * the maximum health, or a flat heal). The hanging copy keeps only the type, so the heal is read again from the spell
 * that placed it. A kAfterlife with a negative param takes positive afterlives off its targets instead
 * (MOB_RemovePosAfterlife). An afterlife is neither charm nor ward: spells that remove those leave it.
 *
 * TODO:
 * - Whether a removal of wards takes an afterlife too is unconfirmed against live.
 * - Effects of an afterlife other than heals are not played.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// Afterlife effects: hung on their targets, spent to raise them when they fall.
/// </summary>
internal static class CombatAfterlife {

    /// <summary>
    /// Whether a spell effect is an afterlife (the effect list that holds what happens after the defeat).
    /// </summary>
    internal static bool IsAfterlife(SpellEffect effect)
        => effect is EffectListSpellEffect && effect.m_effectType == kSpellEffects.kAfterlife;

    /// <summary>
    /// Hangs the afterlife on each living target in place of the one it had; a negative param takes them off instead.
    /// </summary>
    /// <returns>The cinematic time.</returns>
    internal static float Apply(SpellEffect effect, CombatDuelSubCircle[] targets, CombatEffectContext context) {
        foreach (var target in targets.Where(x => x.IsAlive && x.CombatParticipant is not null)) {
            target._hangingEffects.RemoveAll(x => x.m_effectType == kSpellEffects.kAfterlife);
            if (effect.m_effectParam >= 0) {
                target._hangingEffects.Add(CombatHangingEffects.CopyForTarget(effect, context.SpellTemplateId));
            }
        }

        return effect.m_effectParam < 0 ? 0 : targets.Count(x => x.IsAlive) * CombatHangingEffects.AddTime(effect, context);
    }

    /// <summary>
    /// Raises every fallen participant that carries an afterlife, spending it.
    /// </summary>
    internal static void Revive(IEnumerable<CombatDuelSubCircle> circles) {
        foreach (var circle in circles.Where(x => x.CombatParticipant is not null && !x.IsAlive)) {
            var afterlife = circle._hangingEffects.FirstOrDefault(x => x.m_effectType == kSpellEffects.kAfterlife);
            if (afterlife is null) {
                continue;
            }

            circle._hangingEffects.Remove(afterlife);
            var maxHealth = circle.ParticipantGameStats.m_baseHitpoints;
            var heal = HealsOf(afterlife.m_spellTemplateID).Sum(x => x.m_effectType switch {
                kSpellEffects.kMaxHealthHeal or kSpellEffects.kSetHealPercent => maxHealth * Math.Min(x.m_effectParam, 100) / 100,
                kSpellEffects.kHeal => x.m_effectParam,
                _ => 0,
            });
            circle.HealParticipant(Math.Max(1, heal));
            Logger.Debug("Duel {DuelId} | Slot {Slot} | Afterlife from spell {Spell}: raised with {Heal} health.",
                Logger.Args(circle._duelActor.Duel.m_duelID.Full, circle.SlotIndex, afterlife.m_spellTemplateID, heal));
        }
    }

    // The heals inside the spell's afterlife.
    private static IEnumerable<SpellEffect> HealsOf(uint spellTemplateId)
        => (CoreObjectFactory.GetCoreTemplate(spellTemplateId) as SpellTemplate)?.m_effects?
               .Where(IsAfterlife).OfType<EffectListSpellEffect>()
               .SelectMany(x => x.m_effectList ?? []).Where(x => x is not null) ?? [];

}
