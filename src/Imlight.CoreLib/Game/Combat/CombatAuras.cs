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
 * COMBAT AURAS
 * ========================================================================
 *
 * PURPOSE:
 * Keeps the participants' auras: the effects of an Aura spell (Amplify, Brace, a boss's invulnerability), and an effect
 * with rounds of a kind an aura holds in any other spell (Brave Sir Badger's aura, Anubis's negative aura), held apart
 * from charms and wards. A participant has one aura at a time; a new one replaces it. Its effects count on every cast
 * and hit while it lasts and are never used up, and it lasts the spell's rounds of the carrier's own turns (-1: for
 * good).
 *
 * USAGE EXAMPLE:
 * if (CombatAuras.PlaysAsAura(effect)) { CombatAuras.Apply(effect, caster, targets, ...); }
 * var charms = [.. charms, .. CombatAuras.Clones(caster, x => ...)];
 *
 * NOTE:
 * A shadow self's held modifiers (CombatShadow) are read with the aura's: Held and Clones give both.
 * The aura is the client's own slot (CombatParticipant.m_auraEffects and m_nAuraTurnLength). The client plays the aura
 * from the spell's action as it does charms, so only the server's side is kept here. Readers get clones: armor piercing
 * lowers the wards a hit passes, which must not wear an aura down.
 *
 * TODO:
 * - The turn an aura's count goes down on (before or after the carrier's move) is unconfirmed against live.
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

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// The participants' auras.
/// </summary>
internal static class CombatAuras {

    /// <summary>
    /// Whether the spell is an aura: its type, as the client names it.
    /// </summary>
    internal static bool IsAuraSpell(SpellTemplate template)
        => string.Equals(template?.m_sTypeName.ToString(), "Aura", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Whether an effect is played as an aura, as the client's CombatParticipant decides (its IsAuraEffect): a charm, ward or
    /// pip round rate change (Quicken, Impede) whose rounds are not 0, of any spell (an Aura spell's effects all have rounds; Brave Sir Badger's "+25% damage for 4
    /// rounds" and Anubis's negative aura too). Over-time effects keep their rounds as ticks.
    /// </summary>
    internal static bool PlaysAsAura(SpellEffect effect)
        => effect.m_numRounds != 0 && effect.m_effectTarget != kEffectTarget.kGlobal
        && !CombatHangingEffects.IsOverTime(effect)
        && (IsHeld(effect) || CombatHangingEffects.IsCharm(effect) || CombatHangingEffects.IsWard(effect)
            || effect.m_effectType is kSpellEffects.kModifyPipRoundRate or kSpellEffects.kAddCombatTriggerList);

    /// <summary>
    /// Whether an aura spell's effect is held as the aura (a modifier), rather than resolved at once.
    /// </summary>
    internal static bool IsHeld(SpellEffect effect)
        => effect.m_effectType is kSpellEffects.kModifyOutgoingDamage
                                 or kSpellEffects.kModifyIncomingDamage
                                 or kSpellEffects.kModifyOutgoingDamageFlat
                                 or kSpellEffects.kModifyIncomingDamageFlat
                                 or kSpellEffects.kMaximumIncomingDamage
                                 or kSpellEffects.kModifyOutgoingHeal
                                 or kSpellEffects.kModifyIncomingHeal
                                 or kSpellEffects.kModifyOutgoingHealFlat
                                 or kSpellEffects.kModifyIncomingHealFlat
                                 or kSpellEffects.kModifyAccuracy
                                 or kSpellEffects.kModifyPowerPipChance
                                 or kSpellEffects.kModifyOutgoingArmorPiercing
                                 or kSpellEffects.kModifyIncomingArmorPiercing
                                 or kSpellEffects.kCritBoost
                                 or kSpellEffects.kCritBlock
                                 or kSpellEffects.kStunResist
                                 or kSpellEffects.kModifyOutgoingStealHealth
                                 or kSpellEffects.kModifyIncomingStealHealth;

    /// <summary>
    /// The participant's aura effects (none for an empty circle).
    /// </summary>
    internal static List<SpellEffect> Of(CombatDuelSubCircle circle) {
        var participant = circle?.CombatParticipant;
        if (participant is null) {
            return [];
        }

        return participant.m_auraEffects ??= [];
    }

    /// <summary>
    /// Every modifier the participant holds as an aura's are held: its aura's, and its shadow self's (CombatShadow).
    /// </summary>
    internal static IEnumerable<SpellEffect> Held(CombatDuelSubCircle circle)
        => Of(circle).Concat(CombatShadow.HeldBy(circle));

    /// <summary>
    /// Copies of the participant's held effects (<see cref="Held"/>) that pass the filter, for one cast or hit to use.
    /// </summary>
    internal static IEnumerable<SpellEffect> Clones(CombatDuelSubCircle circle, Func<SpellEffect, bool> filter)
        => Held(circle).Where(filter).Select(x => CombatHangingEffects.CopyForTarget(x, x.m_spellTemplateID));

    /// <summary>
    /// Puts an aura spell's effect on its targets. The first effect a cast puts on a target replaces the aura it had.
    /// </summary>
    /// <param name="replaced">The targets this cast has already given its aura, so its later effects join it.</param>
    /// <returns>The cinematic time.</returns>
    internal static float Apply(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle[] targets,
                                CombatEffectContext context, HashSet<CombatDuelSubCircle> replaced) {
        foreach (var target in targets.Where(x => x.IsAlive)) {
            var auras = Of(target);
            var participant = target.CombatParticipant;
            if (replaced.Add(target)) {
                Clear(target);
                participant.m_nAuraTurnLength = effect.m_numRounds;
                participant.m_auraCasterSC = caster.SlotIndex;
                participant.m_auraRound = caster._duelActor.Duel.m_roundNum;
            }

            auras.Add(CombatHangingEffects.CopyForTarget(effect, context.SpellTemplateId));

            // A trigger list held as the aura (Mandar's) acts while the aura lasts.
            if (effect.m_effectType == kSpellEffects.kAddCombatTriggerList) {
                caster._duelActor.CombatResolver.Cheats.AddList(target, effect.m_sDamageType.ToString());
            }
            Logger.Debug("Duel {DuelId} | Slot {Slot} | Aura: {Type} {Param} {School} ({Rounds} rounds).",
                Logger.Args(caster._duelActor.Duel.m_duelID.Full, target.SlotIndex, effect.m_effectType, effect.m_effectParam,
                    effect.m_sDamageType.ToString(), effect.m_numRounds));
        }

        return targets.Count(x => x.IsAlive) * CombatHangingEffects.AddTime(effect, context);
    }

    /// <summary>
    /// Takes the aura off each target (a kRemoveAura effect, as a Supernova casts).
    /// </summary>
    internal static void Remove(IEnumerable<CombatDuelSubCircle> targets) {
        foreach (var target in targets) {
            if (target?.CombatParticipant is { } participant) {
                Clear(target);
                participant.m_nAuraTurnLength = 0;
            }
        }
    }

    /// <summary>
    /// Pips from an aura for a spell that reached its carrier, as the client's ward handlers for kPipConversion and
    /// kPowerPipConversion: Empowerment ("Gain 1 Pip from incoming spells rank 4+") and Adapt ("Gain 1 Power Pip from
    /// incoming spells ranked 6+"). A spell of at least the effect's m_pipNum pips gives its amount, up to the room left
    /// under the pip cap; nothing while the carrier's pips are suspended.
    /// </summary>
    internal static void GrantIncomingPips(CombatDuelSubCircle carrier, Spell spell) {
        var participant = carrier?.CombatParticipant;
        if (participant is null || !carrier.IsAlive || participant.m_PipsSuspended || spell?.m_pipCost is not { } rank) {
            return;
        }

        var cost = rank.m_spellRank + rank.m_shadowPips;
        for (var i = 0; i < CombatPipPayment.SCHOOL_PIP_SCHOOL_COUNT; i++) {
            cost += CombatPipPayment.GetSchoolPipCost(rank, i);
        }

        foreach (var aura in Of(carrier).Where(x => x.m_effectType is kSpellEffects.kPipConversion or kSpellEffects.kPowerPipConversion
                                                  && cost >= x.m_pipNum)) {
            var room = CombatDuelSubCircle.MAX_PIP_COUNT - CombatPipPayment.TotalPips(participant.m_pipCount);
            var amount = Math.Min(aura.m_effectParam, room);
            if (amount <= 0) {
                continue;
            }

            if (aura.m_effectType == kSpellEffects.kPipConversion) {
                participant.m_pipCount.m_genericPips += (byte) amount;
            }
            else {
                participant.m_pipCount.m_powerPips += (byte) amount;
            }

            Logger.Debug("Duel {DuelId} | Slot {Slot} | Aura {Type}: +{Amount} from a rank {Rank} spell.",
                Logger.Args(carrier._duelActor.Duel.m_duelID.Full, carrier.SlotIndex, aura.m_effectType, amount, cost));
        }
    }

    // Takes the aura's effects off; a trigger list it held goes with it (the client's aura cleanup removes the list).
    private static void Clear(CombatDuelSubCircle target) {
        var auras = Of(target);
        foreach (var list in auras.Where(x => x.m_effectType == kSpellEffects.kAddCombatTriggerList)) {
            target._duelActor.CombatResolver.Cheats.RemoveList(target, list.m_sDamageType.ToString());
        }

        auras.Clear();
    }

    /// <summary>
    /// Counts a turn of the carrier's aura down at the start of its turn, and takes it off once its rounds are spent:
    /// an aura cast with 4 rounds counts on the carrier's next four turns.
    /// </summary>
    internal static void TickTurn(CombatDuelSubCircle carrier) {
        var participant = carrier.CombatParticipant;
        if (participant is null || Of(carrier).Count == 0 || participant.m_nAuraTurnLength < 0) {
            return;
        }

        // The round it was cast in is not one of its turns.
        if (participant.m_auraRound == carrier._duelActor.Duel.m_roundNum) {
            return;
        }

        if (participant.m_nAuraTurnLength <= 0) {
            Remove([carrier]);

            return;
        }

        // A pip round rate aura (Quicken, Impede) gives a one-round rate change on each of its turns (the client's aura pass).
        foreach (var rate in Of(carrier).Where(x => x.m_effectType == kSpellEffects.kModifyPipRoundRate)) {
            carrier.AddPipRoundRate(rate.m_effectParam, 1);
        }

        participant.m_nAuraTurnLength--;
    }

}
