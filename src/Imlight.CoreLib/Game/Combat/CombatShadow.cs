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
 * COMBAT SHADOW
 * ========================================================================
 *
 * PURPOSE:
 * Plays shadow magic beyond the shadow pips (CombatShadowPips): the shadow wrapper a shadow spell keeps its effects in,
 * the backlash it builds, the two presences it can leave on its caster for its rounds: a shadow creature (Dark Fiend,
 * Dark Nova, Dark Shepherd: trigger lists that act for it) and a shadow self (Shadow Sentinel: wards and Intercept that
 * hold while it lasts), and Shadow Pacts (their tribute each turn and the debt a missed one leaves).
 *
 * USAGE EXAMPLE:
 * var presence = CombatShadow.Begin(caster, shadowEffect, spellId);   // before a shadow wrapper's effects are applied
 * CombatShadow.Apply(effect, caster, targets);                       // kModifyBacklash, kShadowDecrementTurn, ...
 * var ended = CombatShadow.TickRound(circles);                        // at the end of each round, PvP too
 * CombatShadow.Intercept(action);                                     // at the start of an attacker's turn
 * CombatShadow.ApplyPact(pact, caster, target, presence);            // a pact cast; PayPact at the caster's next turns
 * CombatShadow.SettleAtFightEnd(circle);                             // a pact still open when the fight ends
 *
 * NOTE:
 * A shadow spell's effects are the list inside its ShadowSpellEffect (a ShadowPactSpellEffect too), all of them, not one
 * chosen by pips. The wrapper's kind says what stays: kShadowCreature keeps the trigger lists its effects added, which
 * leave with it; kShadowSelf holds its modifiers apart as an aura's are held (never used up), read with the aura
 * (CombatAuras.Held). Both count their rounds down at the end of each round; -1, 0 or 99 and over: for the duel. A
 * shadow creature also leaves when sent away (a kRemoveCombatTriggerList of "Shadow": "Dark Fiend Attack - None").
 * Intercept (a shadow self's) gives each single-target attack on one of the carrier's allies that chance to turn on the
 * carrier instead. A pact's presence lasts as long as the pact (the client takes both off together).
 *
 * TODO:
 * - The backlash trigger is not played, so m_pastBacklash stays 0 and its spell ("Shadow Backlash Damage", whose
 *   kBacklashDamage is played) is never cast. Read so far (the client's 0x142093690, after a caster with shadow effects
 *   damages another): its m_backlash goes to 0, m_pastBacklash = min(100, (max(0, m_shadowCreatureLevel - 1) + its
 *   pact count) * the shadow effect's m_backlashPerRound), then the spell is cast on it. Unread: how the pacts are
 *   counted (0x142093370, kShadowPact effects) and which hits fire it.
 * - A pact's shadow self names a template (its form); the form is not shown.
 * - The creature level (kModifyShadowCreatureLevel) is kept for the client and changes nothing here.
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
using Imlight.CoreLib.Game.Spells;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// A caster's Shadow Pact: its tribute kind and payment target, its backlash per missed payment, and its rounds.
/// </summary>
internal sealed class ShadowPactState(kEffectKinds kind, CombatDuelSubCircle target, int perRound, int rounds) {

    public kEffectKinds Kind { get; } = kind;
    public CombatDuelSubCircle Target { get; } = target;
    public int PerRound { get; } = perRound;
    public int Remaining { get; set; } = rounds;
    public int Misses { get; set; }
    public int CastRound { get; init; }
    // The pact's debt so far, as a percent of its caster's maximum health: the backlash per round for each missed payment.
    public int Debt => Misses * PerRound;
    // The shadow self or creature the pact's spell brought, which lasts as long as the pact and leaves with it.
    public ShadowPresence Presence { get; init; }

}

/// <summary>
/// A shadow creature or shadow self on its carrier: the rounds it has left (negative: for the duel), the trigger lists it
/// brought and the effects it holds.
/// </summary>
internal sealed class ShadowPresence(kSpellEffects kind, uint spellTemplateId, int rounds) {

    public kSpellEffects Kind { get; } = kind;
    public uint SpellTemplateId { get; } = spellTemplateId;
    public int Rounds { get; set; } = rounds;
    public List<string> Lists { get; } = [];
    public List<SpellEffect> Held { get; } = [];

}

/// <summary>
/// Shadow wrappers, backlash, shadow creatures and shadow selves.
/// </summary>
internal static class CombatShadow {

    private const int CREATURE_LEVEL_MAX = 4;
    // A count this high is the duel's length (a shadow self of 99 rounds).
    private const int FOR_THE_DUEL = 99;

    /// <summary>
    /// Whether an effect a shadow self holds rather than applies: an aura's modifiers, and Intercept.
    /// </summary>
    internal static bool IsHeld(SpellEffect effect)
        => effect.m_effectTarget == kEffectTarget.kSelf
           && (CombatAuras.IsHeld(effect) || effect.m_effectType == kSpellEffects.kIntercept);

    /// <summary>
    /// The modifiers a participant's shadow self holds now.
    /// </summary>
    internal static IEnumerable<SpellEffect> HeldBy(CombatDuelSubCircle circle)
        => circle?.ShadowSelf?.Held ?? [];

    /// <summary>
    /// Before a shadow wrapper's effects are applied: adds its backlash to the caster and, for a creature or self wrapper,
    /// puts its presence on the caster in place of the one of its kind it had (whose lists leave first, so a list the new
    /// one brings again stays). The presence keeps the trigger lists its effects add; the caller adds what it holds.
    /// </summary>
    /// <returns>The new presence, or null for a wrapper that leaves none (a pact's backlash alone).</returns>
    internal static ShadowPresence Begin(CombatDuelSubCircle caster, ShadowSpellEffect shadow, uint spellTemplateId) {
        if (caster?.CombatParticipant is not { } participant) {
            return null;
        }

        participant.m_backlash = Math.Max(0, participant.m_backlash + shadow.m_initialBacklash);
        if (shadow.m_effectType is not (kSpellEffects.kShadowCreature or kSpellEffects.kShadowSelf)) {
            return null;
        }

        var creature = shadow.m_effectType == kSpellEffects.kShadowCreature;
        End(caster, creature ? caster.ShadowCreature : caster.ShadowSelf, announce: false);
        // A pact's presence keeps no count of its own: the client takes it off when the pact ends (its log: the pact's
        // Shadow Self, still at 3 turns, flagged for removal with the pact as the pact came due).
        var rounds = shadow is ShadowPactSpellEffect || shadow.m_numRounds is <= 0 or >= FOR_THE_DUEL ? -1 : shadow.m_numRounds;
        var presence = new ShadowPresence(shadow.m_effectType, spellTemplateId, rounds);
        presence.Lists.AddRange(shadow.m_effectList.Where(x => x?.m_effectType == kSpellEffects.kAddCombatTriggerList
                                                               && x.m_effectTarget == kEffectTarget.kSelf)
            .Select(x => x.m_sDamageType.ToString()).Where(x => !string.IsNullOrEmpty(x)));
        if (creature) {
            caster.ShadowCreature = presence;
        }
        else {
            caster.ShadowSelf = presence;
        }

        Logger.Debug("Duel {DuelId} | Slot {Slot} | Shadow {Kind} from spell {Spell} ({Rounds} rounds; lists {Lists}).",
            Logger.Args(caster._duelActor.Duel.m_duelID.Full, caster.SlotIndex, shadow.m_effectType, spellTemplateId, rounds,
                string.Join(", ", presence.Lists)));

        return presence;
    }

    /// <summary>
    /// Casts a Shadow Pact (ShadowPactSpellEffect), as the client's ProcessShadowPactSpellEffect and the game's own tutorial
    /// describe it: a pact the caster already had is settled first (its missed payments and remaining rounds taken from its
    /// health: changing a pact does not erase its debt); the new pact then demands its tribute for its rounds. The cast
    /// itself takes none (the client's first pass, "bFirstTime", only adds the pact): each of the caster's next turns pays
    /// (PayPact). As the client's log shows, the old pact's charge plays its backlash (Shrike replaced by Shepherd: 15%).
    /// </summary>
    /// <returns>The cinematic time: the old pact's backlash and its presence leaving.</returns>
    internal static float ApplyPact(ShadowPactSpellEffect pact, CombatDuelSubCircle caster, CombatDuelSubCircle target,
                                    ShadowPresence presence) {
        if (caster?.CombatParticipant is not { } participant || target?.CombatParticipant is null) {
            return 0.0f;
        }

        var cinematicTime = 0.0f;
        if (caster.Pact is { Remaining: > 0 } previous) {
            var charge = previous.Debt + previous.Remaining * previous.PerRound;
            LashBack(caster, charge, "a pact changed");
            cinematicTime += (charge > 0 ? SpellCinematics.GetBacklashTime() : 0.0f) + EndWith(caster, previous);
        }

        caster.Pact = new ShadowPactState(pact.m_pactEffectKind, target, pact.m_backlashPerRound, Math.Max(1, pact.m_numRounds)) {
            CastRound = caster._duelActor.Duel.m_roundNum,
            Presence = presence,
        };
        participant.m_shadowCreatureLevel = 1;

        return cinematicTime;
    }

    /// <summary>
    /// One round's tribute of the caster's pact (at the start of each of the caster's turns after its cast): the oldest
    /// effect of its kind on its payment target goes: a ward (beneficial ward), jinx (harmful ward), charm (beneficial
    /// charm), curse (harmful charm), damage over time (or deferred damage) or heal over time. With none, the payment is
    /// missed: the shadow grows (m_shadowCreatureLevel, "Grow Shadow"; "[Unfed pact: +5 Backlash]"). On its last round the
    /// pact's debt, the backlash per round for each missed payment, is taken from the caster's health.
    /// </summary>
    /// <returns>The cinematic time: a burn for an effect taken, the shadow growing for a miss, and the pact coming due.</returns>
    internal static float PayPact(CombatDuelSubCircle caster) {
        if (caster.Pact is not { } state || caster.CombatParticipant is not { } participant || !caster.IsAlive) {
            return 0.0f;
        }

        bool Matches(SpellEffect x) => state.Kind switch {
            kEffectKinds.kWard => CombatHangingEffects.IsWard(x) && CombatHangingEffects.MatchesDisposition(x, kHangingDisposition.kBeneficial),
            kEffectKinds.kJinx => CombatHangingEffects.IsWard(x) && CombatHangingEffects.MatchesDisposition(x, kHangingDisposition.kHarmful),
            kEffectKinds.kCharm => CombatHangingEffects.IsCharm(x) && CombatHangingEffects.MatchesDisposition(x, kHangingDisposition.kBeneficial),
            kEffectKinds.kCurse => CombatHangingEffects.IsCharm(x) && CombatHangingEffects.MatchesDisposition(x, kHangingDisposition.kHarmful),
            kEffectKinds.kDOT => x.m_effectType is kSpellEffects.kDamageOverTime or kSpellEffects.kDeferredDamage,
            kEffectKinds.kHOT => x.m_effectType == kSpellEffects.kHealOverTime,
            _ => false,
        };

        var cinematicTime = 0.0f;
        var taken = state.Target is { IsAlive: true } payer ? payer._hangingEffects.FirstOrDefault(Matches) : null;
        if (taken is not null) {
            state.Target._hangingEffects.Remove(taken);
            cinematicTime += CombatHangingEffects.BurnTime;
            Logger.Debug("Duel {DuelId} | Slot {Slot} | Shadow Pact ({Kind}) paid with {Type} from slot {Target}; {Rounds} rounds left.",
                Logger.Args(caster._duelActor.Duel.m_duelID.Full, caster.SlotIndex, state.Kind, taken.m_effectType,
                    state.Target.SlotIndex, state.Remaining - 1));
        }
        else {
            state.Misses++;
            participant.m_shadowCreatureLevel = Math.Clamp(participant.m_shadowCreatureLevel + 1, 0, CREATURE_LEVEL_MAX);
            cinematicTime += SpellCinematics.GetShadowGrowTime();
            Logger.Debug("Duel {DuelId} | Slot {Slot} | Shadow Pact ({Kind}) unfed: +{PerRound} backlash ({Misses} missed).",
                Logger.Args(caster._duelActor.Duel.m_duelID.Full, caster.SlotIndex, state.Kind, state.PerRound, state.Misses));
        }

        state.Remaining--;
        if (state.Remaining <= 0) {
            caster.Pact = null;
            LashBack(caster, state.Debt, "a pact came due");
            cinematicTime += EndWith(caster, state) + SpellCinematics.GetPactDueTime(state.Debt > 0);
        }

        return cinematicTime;
    }

    /// <summary>
    /// A pact still open when the fight ends comes due then: its debt so far (the backlash per round for each missed
    /// payment) is taken from its caster's health, as when it ends in the fight (the game's update notes: "if combat ends,
    /// backlash resolves the same way"). It leaves at least 1 health: the fight is already over.
    /// </summary>
    internal static void SettleAtFightEnd(CombatDuelSubCircle circle) {
        if (circle.Pact is not { } state) {
            return;
        }

        circle.Pact = null;
        LashBack(circle, state.Debt, "the fight ended", leaveOneHealth: true);
    }

    // The backlash a pact's debt takes, as the client's "Shadow Backlash Damage": the percent (at most 100) of the caster's
    // maximum health it loses, truncated, with no ward, resist or crit; its backlash then goes to 0.
    private static void LashBack(CombatDuelSubCircle caster, int percent, string reason, bool leaveOneHealth = false) {
        if (caster.CombatParticipant is not { } participant) {
            return;
        }

        percent = Math.Min(percent, 100);
        participant.m_pastBacklash = percent;
        participant.m_backlash = 0;
        if (percent <= 0 || !caster.IsAlive) {
            return;
        }

        var damage = caster.PercentOfMaxHealth(percent);
        if (leaveOneHealth) {
            damage = Math.Min(damage, caster.ParticipantGameStats.m_currentHitpoints - 1);
        }

        if (damage <= 0) {
            return;
        }

        caster.DamageParticipant(damage);
        Logger.Debug("Duel {DuelId} | Slot {Slot} | Shadow backlash ({Reason}): {Percent}% of health, {Damage} damage.",
            Logger.Args(caster._duelActor.Duel.m_duelID.Full, caster.SlotIndex, reason, percent, damage));
    }

    /// <summary>
    /// Whether the effect type is one Apply plays.
    /// </summary>
    internal static bool Handles(kSpellEffects effectType)
        => effectType is kSpellEffects.kModifyBacklash
                      or kSpellEffects.kBacklashDamage
                      or kSpellEffects.kModifyShadowCreatureLevel
                      or kSpellEffects.kShadowDecrementTurn
                      or kSpellEffects.kSelectShadowCreatureAttackTarget;

    /// <summary>
    /// Plays a backlash, creature level, turn or creature target effect.
    /// </summary>
    internal static void Apply(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle[] targets) {
        foreach (var target in targets.Where(x => x.IsAlive && x.CombatParticipant is not null)) {
            var participant = target.CombatParticipant;
            switch (effect.m_effectType) {
                case kSpellEffects.kModifyBacklash:
                    participant.m_backlash = Math.Max(0, participant.m_backlash + effect.m_effectParam);
                    break;
                case kSpellEffects.kModifyShadowCreatureLevel:
                    participant.m_shadowCreatureLevel = Math.Clamp(participant.m_shadowCreatureLevel + effect.m_effectParam,
                                                                   0, CREATURE_LEVEL_MAX);
                    break;
                case kSpellEffects.kShadowDecrementTurn:
                    var presence = string.Equals(effect.m_sDamageType.ToString(), "ShadowSelf", StringComparison.OrdinalIgnoreCase)
                        ? target.ShadowSelf
                        : target.ShadowCreature;
                    if (presence is { Rounds: > 0 }) {
                        presence.Rounds = Math.Max(0, presence.Rounds + Math.Min(-1, effect.m_effectParam));
                    }

                    break;
                case kSpellEffects.kSelectShadowCreatureAttackTarget:
                    // The effect reaches the enemy; the mark is its caster's.
                    caster.ShadowTarget = target;
                    break;
                case kSpellEffects.kBacklashDamage:
                    // The client's ProcessDamage: the backlash its trigger worked out (m_pastBacklash, at most 100) is the
                    // percent of the carrier's maximum health it loses, truncated, with no ward, resist or crit; its
                    // backlash then drops by that much.
                    var percent = Math.Min(participant.m_pastBacklash, 100);
                    if (percent > 0) {
                        target.DamageParticipant(target.PercentOfMaxHealth(percent));
                        participant.m_backlash = Math.Max(0, participant.m_backlash - percent);
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// Counts every presence's round down at the end of a round, ending those whose rounds are spent (or whose turns a
    /// decrement took).
    /// </summary>
    /// <returns>The carriers whose shadow creature or shadow self left this round.</returns>
    internal static List<CombatDuelSubCircle> TickRound(IEnumerable<CombatDuelSubCircle> circles) {
        var ended = new List<CombatDuelSubCircle>();
        foreach (var circle in circles) {
            foreach (var presence in new[] { circle.ShadowCreature, circle.ShadowSelf }) {
                if (presence is null || presence.Rounds < 0) {
                    continue;
                }

                presence.Rounds = Math.Max(0, presence.Rounds - 1);
                if (presence.Rounds == 0) {
                    End(circle, presence, announce: true);
                    ended.Add(circle);
                }
            }
        }

        return ended;
    }

    /// <summary>
    /// Sends a participant's shadow creature away before its rounds are spent (a kRemoveCombatTriggerList of "Shadow").
    /// </summary>
    internal static void Dismiss(CombatDuelSubCircle circle)
        => End(circle, circle.ShadowCreature, announce: true);

    /// <summary>
    /// Takes every presence off a participant leaving the duel.
    /// </summary>
    internal static void Clear(CombatDuelSubCircle circle) {
        circle.ShadowCreature = null;
        circle.ShadowSelf = null;
        circle.ShadowTarget = null;
    }

    /// <summary>
    /// Turns a single-target attack on an enemy to one of that enemy's allies whose shadow self intercepts, at its chance.
    /// </summary>
    internal static void Intercept(QueuedCombatAction action) {
        var caster = action.SpellCaster;
        var target = action.SelectedTarget;
        if (action.SpellTemplate is not { } spell || target is null || target.CurrentTeam == caster.CurrentTeam
            || !CombatEnchantments.Walk(spell.m_effects).Any(x => x.m_effectTarget == kEffectTarget.kEnemySingle)) {
            return;
        }

        foreach (var guard in caster._duelActor.ActiveSubCircles.Where(x => x != target && x.IsAlive && x.AddedToDuel
                                                                          && x.CurrentTeam == target.CurrentTeam)) {
            var chance = HeldBy(guard).Where(x => x.m_effectType == kSpellEffects.kIntercept).Sum(x => x.m_effectParam);
            if (chance > 0 && Random.Shared.Next(100) < chance) {
                action.SelectedTarget = guard;
                Logger.Debug("Duel {DuelId} | Slot {Slot} | Slot {Guard} intercepted the attack on slot {Target}.",
                    Logger.Args(caster._duelActor.Duel.m_duelID.Full, caster.SlotIndex, guard.SlotIndex, target.SlotIndex));

                return;
            }
        }
    }

    // Takes off the presence a pact brought, if it is still the caster's (a later shadow spell may have replaced it).
    // Returns the time the client plays a shadow self leaving.
    private static float EndWith(CombatDuelSubCircle caster, ShadowPactState pact) {
        if (pact.Presence is not { } presence || (caster.ShadowSelf != presence && caster.ShadowCreature != presence)) {
            return 0.0f;
        }

        End(caster, presence, announce: true);

        return presence.Kind == kSpellEffects.kShadowSelf
            ? SpellCinematics.GetUnShadowSelfTime(SpellFactory.GetBaseSpellName(presence.SpellTemplateId))
            : 0.0f;
    }

    private static void End(CombatDuelSubCircle circle, ShadowPresence presence, bool announce) {
        if (presence is null) {
            return;
        }

        var cheats = circle._duelActor.CombatResolver?.Cheats;
        foreach (var list in presence.Lists) {
            cheats?.RemoveList(circle, list);
        }

        if (presence.Kind == kSpellEffects.kShadowCreature) {
            circle.ShadowCreature = null;
            circle.ShadowTarget = null;
        }
        else {
            circle.ShadowSelf = null;
        }

        if (announce) {
            Logger.Debug("Duel {DuelId} | Slot {Slot} | Shadow {Kind} from spell {Spell} left.",
                Logger.Args(circle._duelActor.Duel.m_duelID.Full, circle.SlotIndex, presence.Kind, presence.SpellTemplateId));
        }
    }

}
