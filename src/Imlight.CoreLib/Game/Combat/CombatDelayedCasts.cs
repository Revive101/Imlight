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
 * COMBAT DELAYED CASTS
 * ========================================================================
 *
 * PURPOSE:
 * Plays delayed casts (DelaySpellEffect, kDelayCast): Devour swallows its target
 * and, after m_rounds rounds, casts m_spellDelayedTemplateID ("Devour - End DMG");
 * when its caster has taken m_damage first, it casts m_spellDelayedTemplateDamageID
 * ("Devour - End", half the damage) at that round's end instead.
 *
 * USAGE EXAMPLE:
 * CombatDelayedCasts.Delay(effect, caster, targets);                           // when the effect lands
 * CombatDelayedCasts.OnDamage(holder, damage);                                 // each hit its holder takes
 * cinematicTime += CombatDelayedCasts.TurnStart(resolver, holder, actions, t);  // at its holder's turn
 * CombatDelayedCasts.RoundEnd(resolver);                                       // at every round's end
 *
 * NOTE:
 * As the client's CombatResolver (its delay list on the caster, CheckDelayCasts):
 * - Each hit the holder takes counts m_damage down by its amount (to 0, never back up).
 * - At the start of the holder's turn, after its over-time ticks and before its move, each delay counts m_rounds down;
 *   one whose rounds or damage have run out is cast then: m_spellDelayedTemplateDamageID while rounds are left (ended
 *   by damage), else m_spellDelayedTemplateID. A delay with no damage spell is not ended by damage.
 * - The end spells free the target themselves (targetable again, unvanished, pips back, no auto-pass). A delay whose
 *   caster fell or left frees the target without them at the round's end.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Spells;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// Plays delayed casts.
/// </summary>
internal static class CombatDelayedCasts {

    private sealed class Pending {
        public CombatDuelSubCircle Caster { get; init; }
        public CombatDuelSubCircle Target { get; init; }
        public DelaySpellEffect Effect { get; init; }
        public int RoundsLeft { get; set; }
        public int DamageLeft { get; set; }
    }

    private static readonly ConditionalWeakTable<Duel, List<Pending>> s_pending = new();

    /// <summary>
    /// Starts a delayed cast on each target, held by the caster.
    /// </summary>
    internal static void Delay(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle[] targets) {
        if (effect is not DelaySpellEffect delay) {
            return;
        }

        var pending = s_pending.GetOrCreateValue(caster._duelActor.Duel);
        foreach (var target in targets.Where(x => x.IsAlive)) {
            pending.Add(new Pending {
                Caster = caster, Target = target, Effect = delay, RoundsLeft = delay.m_rounds, DamageLeft = delay.m_damage,
            });
        }
    }

    /// <summary>
    /// Counts the holder's delays down by a hit it took.
    /// </summary>
    internal static void OnDamage(CombatDuelSubCircle holder, int damage) {
        if (damage <= 0 || holder._duelActor?.Duel is not { } duel || !s_pending.TryGetValue(duel, out var pending)) {
            return;
        }

        foreach (var delay in pending.Where(x => x.Caster == holder)) {
            delay.DamageLeft = Math.Max(0, delay.DamageLeft - damage);
        }
    }

    /// <summary>
    /// At the start of the holder's turn: counts its delays' rounds down and casts those that are due.
    /// </summary>
    /// <returns>The cinematic time of the casts.</returns>
    internal static float TurnStart(CombatResolver resolver, CombatDuelSubCircle holder, CombatActionListObj actions, float startTime) {
        var duel = resolver.Duel;
        if (!s_pending.TryGetValue(duel, out var pending) || pending.Count == 0) {
            return 0.0f;
        }

        var time = 0.0f;
        foreach (var delay in pending.Where(x => x.Caster == holder).ToList()) {
            delay.RoundsLeft--;
            var byDamage = delay.Effect.m_spellDelayedTemplateDamageID != 0 && delay.DamageLeft <= 0;
            if (delay.RoundsLeft > 0 && !byDamage) {
                continue;
            }

            pending.Remove(delay);
            var spellId = delay.RoundsLeft > 0 ? delay.Effect.m_spellDelayedTemplateDamageID : delay.Effect.m_spellDelayedTemplateID;
            Logger.Debug("Duel {0} | Slot {1} | Delayed cast {2} on slot {3}{4}",
                Logger.Args(duel.m_duelID.Full, holder.SlotIndex, spellId, delay.Target.SlotIndex, delay.RoundsLeft > 0 ? " (ended by damage)" : ""));
            time += resolver.AddInterrupt(holder, delay.Target, SpellFactory.GetSpell(spellId), null, null, actions, startTime + time) ?? 0;
        }

        return time;
    }

    /// <summary>
    /// Frees the targets of delays whose holder fell or left.
    /// </summary>
    internal static void RoundEnd(CombatResolver resolver) {
        if (!s_pending.TryGetValue(resolver.Duel, out var pending)) {
            return;
        }

        foreach (var delay in pending.Where(x => !x.Caster.IsAlive || !x.Caster.Occupied).ToList()) {
            pending.Remove(delay);
            Release(delay.Target);
        }
    }

    private static void Release(CombatDuelSubCircle target) {
        var participant = target.CombatParticipant;
        if (participant is null) {
            return;
        }

        participant.m_untargetable = false;
        participant.m_untargetableRounds = 0;
        participant.m_vanish = false;
        participant.m_autoPass = false;
        participant.m_PipsSuspended = false;
    }

}
