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
 * COMBAT SPELL TARGETING SYSTEM
 * ========================================================================
 * 
 * PURPOSE:
 * Determines spell targets and processes the effects chain of combat actions,
 * bridging between the queued actions and their actual application to targets.
 * 
 * USAGE EXAMPLE:
 * bool spellWorthCasting = CombatActionResolver.ProcessedQueuedCombatAction(
 *     action, ref combatAction, ref cinematicTime);
 * 
 * NOTE:
 * Handles random spell selections, X-pip cost calculations, and manages
 * the effect stack for proper client synchronization. A pick-your-targets
 * spell's effects reach the circles the wizard picked (all it may when
 * none were picked), and a TargetCountSpellEffect takes its effect list
 * for how many there are.
 *
 * TODO:
 * - Whether the client wants the effect stack told which count's list a
 *   TargetCountSpellEffect used is unconfirmed.
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Requirements;
using Imlight.CoreLib.Game.Requirements.Contexts;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// Processes queued combat actions and determines their effects during spell resolution.
/// </summary>
/// <remarks>
/// This utility class handles the selection of targets for specific effect types, resolves 
/// random effect choices, and processes X-pip spell costs. It coordinates with the CombatEffectApplicator
/// to apply the actual effects to targets.
/// </remarks>
internal static class CombatActionResolver {

    /// <summary>
    /// Processes a queued combat action and determines if it is worth casting.
    /// </summary>
    /// <param name="action">The queued combat action to process.</param>
    /// <param name="combatAction">The combat action to be modified.</param>
    /// <param name="cinematicTime">The cinematic time to be updated.</param>
    /// <returns>True if the spell is worth casting, otherwise false.</returns>
    internal static bool ProcessedQueuedCombatAction(QueuedCombatAction action, ref CombatAction combatAction, ref float cinematicTime) {
        var spellWorthCasting = false;
        var effectStack = new CombatEffectStack();
        var charmsAffectingThisSpell = new List<SpellEffect>();
        var allEffects = action.SpellTemplate.m_effects.ToList();
        combatAction.m_xPipCost = GetXPipCost(action.Spell, action.SpellCaster);

        // One combined roll per cast: the target's block is part of the crit chance
        // (crit vs crit + K * block), so there is no separate block roll. The landed
        // multiplier varies by the crit/block ratio. Heals crit with no block side.
        var critMultiplier = 1f;
        var landedCrit = false;
        var critPrimaryTarget = action.SelectedTarget;
        // A duel whose rules forbid crits (m_noCrits) never rolls one.
        if (critPrimaryTarget is not null && action.SpellCaster._duelActor.Duel.m_duelModifier?.m_noCrits != true) {
            var spellSchool = MagicSchools.GetMagicSchool(action.Spell.m_magicSchoolID)?.m_schoolName;
            if (spellSchool is not null) {
                var isHealCast = action.SpellTemplate.m_effects
                    .Any(x => CombatCriticals.IsCritHeal(x.m_effectType));
                var isOffensiveCast = critPrimaryTarget.CurrentTeam != action.SpellCaster.CurrentTeam;
                if (isHealCast || isOffensiveCast) {
                    landedCrit = action.SpellCaster.HasCheat(CombatCheatFlags.AlwaysCrit)
                              || CombatCriticals.RollsCritical(action.SpellCaster, critPrimaryTarget, spellSchool, isHealCast);
                    if (landedCrit) {
                        critMultiplier = CombatCriticals.GetCritMultiplier(action.SpellCaster, critPrimaryTarget, spellSchool, isHealCast);
                    }
                }
            }
        }

        var state = new CastState {
            Action = action,
            AllEffects = allEffects,
            CritMultiplier = critMultiplier,
            IsAura = CombatAuras.IsAuraSpell(action.SpellTemplate),
            Picked = action.PickedTargets,
        };

        foreach (var spellEffect in action.SpellTemplate.m_effects) {
            // A pick-your-targets spell: its effects for the number of targets picked.
            if (spellEffect is TargetCountSpellEffect counted) {
                ApplyTargetCountEffect(state, counted, action.SelectedTarget, ref combatAction);

                continue;
            }

            // An afterlife hangs whole; what it holds happens after its target's defeat (CombatAfterlife).
            if (CombatAfterlife.IsAfterlife(spellEffect)) {
                ApplyEffectToTargets(state, spellEffect, action.SelectedTarget, false, ref combatAction);

                continue;
            }

            // A count-based list waits for the cast's other effects: it gives one of its effects per crit or defeat they made.
            if (spellEffect is CountBasedSpellEffect) {
                continue;
            }

            // A random per target rolls for each of its targets apart (Blade Dance), each roll sent in target order.
            if (spellEffect is RandomPerTargetSpellEffect perTarget) {
                ApplyRandomPerTarget(state, perTarget, action.SelectedTarget, ref combatAction);

                continue;
            }

            // A shadow wrapper (a pact too) applies every effect it holds, not one chosen by pips.
            if (spellEffect is ShadowSpellEffect shadow) {
                ApplyShadowEffect(state, shadow, action.SelectedTarget, ref combatAction);

                continue;
            }

            var chosenEffect = spellEffect;

            // A spell effect may ask us to choose a random effect from a list of effects.
            // If that's the case, we need to choose an effect and push the index of the chosen effect
            // to the effect stack.
            chosenEffect = spellEffect switch {
                RandomSpellEffect randomSpellEffect => ChooseRandomEffect(randomSpellEffect, effectStack),
                VariableSpellEffect variableSpellEffect => ChooseVariableEffect(variableSpellEffect, combatAction.m_xPipCost, effectStack),
                EffectListSpellEffect effectListSpellEffect => ChooseFromEffectList(effectListSpellEffect, combatAction.m_xPipCost, effectStack),
                _ => spellEffect,
            };

            if (chosenEffect is ConditionalSpellEffect conditionalEffect) {
                ApplyConditionalEffect(state, conditionalEffect, action.SelectedTarget, ref combatAction);

                continue;
            }

            ApplyEffectToTargets(state, chosenEffect, action.SelectedTarget, false, ref combatAction);
        }

        foreach (var counted in action.SpellTemplate.m_effects.OfType<CountBasedSpellEffect>()) {
            var count = counted.m_mode == CountBasedType.CBT_SpellKills
                ? state.DamagedTargets.Count(x => !x.IsAlive)
                : landedCrit ? state.CritEligibleTargetSlots.Count : 0;
            foreach (var given in (counted.m_effectList ?? []).Where(x => x is not null).Take(count)) {
                ApplyEffectToTargets(state, given, action.SelectedTarget, false, ref combatAction);
            }
        }

        spellWorthCasting = state.SpellWorthCasting;
        action.PlayedActs = state.PlayedActs;
        action.StealActs = state.StealActs;
        charmsAffectingThisSpell = state.Charms;

        cinematicTime += state.CinematicTime;
        var critEligibleTargetSlots = state.CritEligibleTargetSlots;

        // Each participant the spell reached gains what its pip auras give (Empowerment, Adapt).
        foreach (var slot in combatAction.m_targetSubcircleList.Distinct()) {
            CombatAuras.GrantIncomingPips(action.SpellCaster._duelActor.SubCircles.FirstOrDefault(x => x.SlotIndex == slot),
                action.Spell);
        }

        if (critEligibleTargetSlots.Count > 0) {
            // A blocked entry: the client crits only the heals on that target (its own check), as the server does.
            var circles = action.SpellCaster._duelActor.SubCircles;
            combatAction.m_CritHitList = [.. critEligibleTargetSlots.Select(slot => new TargetCritHit {
                m_target = slot,
                m_mult = landedCrit ? critMultiplier : 0f,
                m_blocked = circles.FirstOrDefault(x => x.SlotIndex == slot)?.CheatBlockCrit == true,
            })];

            if (landedCrit) {
                combatAction.m_spellHits = (char) 2;
            }
        }

        // Remove the charms applied to this spell from the caster (a multi-round one stays); each burns before the cast.
        cinematicTime += CombatHangingEffects.RemoveInstances(action.SpellCaster,
                             charmsAffectingThisSpell.Where(x => !CombatHangingEffects.IsMultiRound(x)))
                       * CombatHangingEffects.CharmBurnTime;
        cinematicTime += CombatCharms.ShadowSelfChargesFor(action.SpellCaster, action.SpellTemplate.m_effects)
                       * CombatHangingEffects.CharmBurnTime;
        combatAction.m_effectChosen = effectStack.GetStackAsUint();
        combatAction.m_handledRandomSpellPerTarget = true;

        CheckForPolarCombatActionTargets(ref combatAction, action.SpellTemplate);

        return spellWorthCasting;
    }

    private sealed class CastState {

        public QueuedCombatAction Action { get; init; }
        public List<SpellEffect> AllEffects { get; init; }
        public float CritMultiplier { get; init; }
        public List<SpellEffect> Charms { get; set; } = [];
        // An Aura spell: its modifiers become its targets' aura, and the targets it has given it so far.
        public bool IsAura { get; init; }
        // The targets of a pick-your-targets spell: those the wizard picked, then those its effects for that count take.
        public List<CombatDuelSubCircle> Picked { get; set; }
        public HashSet<CombatDuelSubCircle> AuraTargets { get; } = [];
        public List<int> CritEligibleTargetSlots { get; } = [];
        public HashSet<CombatDuelSubCircle> DamagedTargets { get; } = [];
        public bool SpellWorthCasting { get; set; }
        // Inside a shadow wrapper: the client keeps those effects with the shadow (its shadow list), never as the aura.
        public bool InShadow { get; set; }
        public float CinematicTime { get; set; }
        // The acts of the effects that reached a target: the client plays only those, not a list's other branches.
        public HashSet<int> PlayedActs { get; } = [];
        // The acts of the steal effects among them, which play their Take and Give stages instead.
        public HashSet<int> StealActs { get; } = [];

    }

    private static void ApplyEffectToTargets(CastState state, SpellEffect effect, CombatDuelSubCircle selectedTarget, bool isConditionalChild, ref CombatAction combatAction) {
        var action = state.Action;
        if (effect is HangingConversionSpellEffect conversion) {
            ApplyConversion(state, conversion, selectedTarget, ref combatAction);

            return;
        }

        state.AllEffects.Add(effect);
        state.Charms = CombatCharms.FindAppliedCharms(action.SpellCaster, [.. state.AllEffects]);

        // A global effect has no real targets; GetEffectTargets yields the caster so the cast is not skipped.
        var targets = isConditionalChild
            ? GetConditionalChildTargets(effect, action.SpellCaster, selectedTarget)
            : GetEffectTargets(effect, action.SpellCaster, selectedTarget, state.Picked);
        // An untargetable participant is out of reach, except for the effect that makes it targetable again (a Devour's
        // end spell starts with it; its later effects then reach the freed participant).
        if (effect.m_effectType != kSpellEffects.kForceTargetable) {
            targets = CombatParticipantStates.WithoutUntargetable(targets, action.SpellCaster);
        }

        if (targets.Length == 0) {
            return;
        }

        // If the spell has any targets that are alive or on the same team as the caster, it's worth casting.
        // If the spell has a global target, it's worth casting.
        if (!state.SpellWorthCasting && (targets.Any(x => x.IsAlive)
                                      || targets.Any(x => x.CurrentTeam == action.SpellCaster.CurrentTeam))
                                      || effect.m_effectTarget == kEffectTarget.kGlobal) {
            state.SpellWorthCasting = true;
        }

        // The client logs each effect it resolves alike ("EffectTargetPairList::ProcessTargets"): dev/temp/effect_compare.py.
        foreach (var target in targets) {
            Logger.Debug("Duel {DuelId} | Effects | Caster:{Caster} Target:{Target} Effect:{Effect} Param:{Param}",
                Logger.Args(action.SpellCaster._duelActor.Duel.m_duelID.Full, action.SpellCaster.SlotIndex, target.SlotIndex,
                    effect.m_effectType, effect.m_effectParam));
        }

        // Inform each of the targets of this spell that they've been targeted by this effect.
        UpdateCombatActionTargets(ref combatAction, targets);
        InformDuelParticipantsOfEffect(action.SpellCaster, targets, effect);

        if (effect.m_effectType is kSpellEffects.kDamage or kSpellEffects.kDamagePerTotalPipPower) {
            state.DamagedTargets.UnionWith(targets);
        }

        // The client multiplies every crit-eligible effect on a target in the crit list, as CombatEffectApplicator does.
        if (CombatCriticals.IsCritEligible(effect.m_effectType)) {
            foreach (var target in targets) {
                if (!state.CritEligibleTargetSlots.Contains(target.SlotIndex)) {
                    state.CritEligibleTargetSlots.Add(target.SlotIndex);
                }
            }
        }

        if (effect.m_effectType == kSpellEffects.kStun && combatAction.m_stunResistRoll == 0) {
            // The client's max stun cheat: the caster's roll is the highest, so only a full resist stops it.
            combatAction.m_stunResistRoll = (byte) (action.SpellCaster.HasCheat(CombatCheatFlags.MaxStun) ? 100 : Random.Shared.Next(1, 101));
        }

        var effectContext = new CombatEffectContext(action.Spell.m_templateID, state.CritMultiplier, combatAction.m_stunResistRoll);
        if (!state.InShadow && CombatAuras.PlaysAsAura(effect)) {
            state.PlayedActs.Add(effect.m_actNum);
            state.CinematicTime += CombatAuras.Apply(effect, action.SpellCaster, targets, effectContext, state.AuraTargets);

            return;
        }

        var effectTime = CombatEffectApplicator.ApplyEffect(effect,
                                                            [.. state.Charms],
                                                            action.SpellCaster,
                                                            targets,
                                                            effectContext);
        state.CinematicTime += effectTime;

        // A removal, steal, push or swap that found nothing plays no act (a Leviathan's charm removal on a target with none:
        // the client's log shows only its damage act).
        if (effect.m_effectType == kSpellEffects.kStealHealth) {
            state.StealActs.Add(effect.m_actNum);
        } else if (effectTime > 0 || CombatHangingEffects.GetKinds(effect.m_effectType) == CombatHangingEffects.HangingKind.None) {
            state.PlayedActs.Add(effect.m_actNum);
        }

        CombatHangingEffects.LogHangingState(action.SpellCaster, targets);
    }

    private static void ApplyRandomPerTarget(CastState state, RandomPerTargetSpellEffect perTarget, CombatDuelSubCircle selectedTarget,
                                             ref CombatAction combatAction) {
        var choices = perTarget.m_effectList?.Where(x => x is not null).ToList() ?? [];
        if (choices.Count == 0) {
            return;
        }

        combatAction.m_randomSpellEffectPerTargetRolls ??= [];
        foreach (var target in GetEffectTargets(perTarget, state.Action.SpellCaster, selectedTarget, state.Picked)) {
            var roll = Random.Shared.Next(choices.Count);
            combatAction.m_randomSpellEffectPerTargetRolls.Add(roll);
            ApplyConditionalChoice(state, choices[roll], target, ref combatAction);
        }
    }

    /// <summary>
    /// A hanging conversion (CombatConversions): what it takes from each carrier, then what it gives for it.
    /// </summary>
    private static void ApplyConversion(CastState state, HangingConversionSpellEffect conversion, CombatDuelSubCircle selectedTarget,
                                        ref CombatAction combatAction) {
        var caster = state.Action.SpellCaster;
        var carriers = CombatParticipantStates.WithoutUntargetable(
            GetEffectTargets(conversion, caster, selectedTarget, state.Picked), caster);
        var context = new CombatEffectContext(state.Action.Spell.m_templateID, state.CritMultiplier, combatAction.m_stunResistRoll);

        foreach (var carrier in carriers) {
            var taken = CombatConversions.Take(conversion, carrier, out var amount);
            if (taken == 0) {
                continue;
            }

            state.PlayedActs.Add(conversion.m_actNum);
            state.CinematicTime += taken * CombatHangingEffects.BurnTime;

            foreach (var output in CombatConversions.Outputs(conversion, taken, amount)) {
                var targets = TargetsOf(output, carrier);
                if (targets.Length == 0) {
                    continue;
                }

                foreach (var target in targets) {
                    Logger.Debug("Duel {DuelId} | Effects | Caster:{Caster} Target:{Target} Effect:{Effect} Param:{Param}",
                        Logger.Args(caster._duelActor.Duel.m_duelID.Full, caster.SlotIndex, target.SlotIndex, output.m_effectType,
                            output.m_effectParam));
                }

                UpdateCombatActionTargets(ref combatAction, targets);
                state.CinematicTime += CombatAuras.PlaysAsAura(output)
                    ? CombatAuras.Apply(output, caster, targets, context, state.AuraTargets)
                    : CombatEffectApplicator.ApplyEffect(output, [.. state.Charms], caster, targets, context);
            }
        }

        CombatDuelSubCircle[] TargetsOf(SpellEffect output, CombatDuelSubCircle carrier) => conversion.m_applyToEffectSource
            ? [carrier]
            : CombatParticipantStates.WithoutUntargetable(GetEffectTargets(output, caster, selectedTarget, state.Picked), caster);
    }

    /// <summary>
    /// A pick-your-targets spell (Ra Tier 2b): the effect list for the number of targets taken (its first for one, as
    /// many as it has at most), applied to them.
    /// </summary>
    private static void ApplyTargetCountEffect(CastState state, TargetCountSpellEffect counted, CombatDuelSubCircle selectedTarget,
                                               ref CombatAction combatAction) {
        var lists = counted.m_effectLists?.Where(x => x is not null).ToList() ?? [];
        var targets = MultiTargets(counted, state.Action.SpellCaster, state.Picked, lists.Count);
        if (targets.Length == 0) {
            return;
        }

        state.Picked = [.. targets];
        foreach (var child in lists[targets.Length - 1].m_effectList.Where(x => x is not null)) {
            ApplyConditionalChoice(state, child, selectedTarget, ref combatAction, conditional: false);
        }
    }

    /// <summary>
    /// Whether a spell has its caster pick its targets (a multi-target effect, as Ra Tier 2b or Scorching Scimitars).
    /// </summary>
    internal static bool PicksTargets(SpellTemplate template)
        => template?.m_effects is { } effects
           && CombatCheats.Effects(effects).Any(x => x.m_effectTarget is kEffectTarget.kMultiTargetEnemy
                                                                     or kEffectTarget.kMultiTargetFriendly
                                                                     or kEffectTarget.kAtLeastOneEnemy);

    /// <summary>
    /// The targets of a multi-target effect: the living ones of its side the caster picked, or, with none picked (a
    /// creature's cast, a cheat's), every living one of that side; at most <paramref name="max"/>, in circle order.
    /// </summary>
    private static CombatDuelSubCircle[] MultiTargets(SpellEffect effect, CombatDuelSubCircle caster,
                                                      IReadOnlyList<CombatDuelSubCircle> picked, int max = int.MaxValue) {
        var friendly = effect.m_effectTarget == kEffectTarget.kMultiTargetFriendly;
        var valid = caster._duelActor.ActiveSubCircles
            .Where(x => x.IsAlive && x.AddedToDuel && (x.CurrentTeam == caster.CurrentTeam) == friendly)
            .OrderBy(x => x.SlotIndex).ToList();
        var chosen = picked?.Where(valid.Contains).ToList() is { Count: > 0 } wanted ? wanted : valid;

        return [.. chosen.Take(Math.Max(0, max))];
    }

    private static void ApplyShadowEffect(CastState state, ShadowSpellEffect shadow, CombatDuelSubCircle selectedTarget, ref CombatAction combatAction) {
        var spellId = state.Action.Spell.m_templateID;
        var presence = CombatShadow.Begin(state.Action.SpellCaster, shadow, spellId);
        var wasInShadow = state.InShadow;
        state.InShadow = true;

        // A pact's tribute comes from its target (the caster for a self pact) at the caster's next turns. The client gives
        // its own copy of the pact its target from the action (m_shadowPactTarget; without one it plays no pact) and pairs
        // the pact with that target among the action's (Shadow Self Shepherd's enemy); it plays the pact's act and adding
        // (Shrike's Act1 4.00 s, then AddHanging1 1.00 s).
        if (shadow is ShadowPactSpellEffect pact) {
            var pactTarget = pact.m_effectTarget == kEffectTarget.kSelf ? state.Action.SpellCaster : selectedTarget;
            if (pactTarget is not null) {
                combatAction.m_shadowPactTarget = pactTarget.SlotIndex;
                UpdateCombatActionTargets(ref combatAction, [pactTarget]);
                state.PlayedActs.Add(pact.m_actNum);
                state.CinematicTime += SpellCinematics.GetAddHangingTime(SpellFactory.GetBaseSpellName(spellId), pact.m_actNum);
            }

            state.CinematicTime += CombatShadow.ApplyPact(pact, state.Action.SpellCaster, pactTarget, presence);
            state.SpellWorthCasting = true;
        }

        foreach (var child in shadow.m_effectList.Where(x => x is not null)) {
            // A shadow self holds its own modifiers apart, as an aura's are held.
            if (presence?.Kind == kSpellEffects.kShadowSelf && CombatShadow.IsHeld(child)) {
                presence.Held.Add(CombatHangingEffects.CopyForTarget(child, spellId));
                state.SpellWorthCasting = true;

                continue;
            }

            ApplyConditionalChoice(state, child, selectedTarget, ref combatAction, conditional: false);
        }

        state.InShadow = wasInShadow;
    }

    private static void ApplyConditionalEffect(CastState state, ConditionalSpellEffect conditional, CombatDuelSubCircle selectedTarget, ref CombatAction combatAction) {
        var caster = state.Action.SpellCaster;
        var targets = GetEffectTargets(conditional, caster, selectedTarget, state.Picked);

        // Every target picks its element before any of them is applied.
        var chosen = targets.Select(target => FindMatchingElement(conditional, caster, target)).ToArray();
        for (var i = 0; i < targets.Length; i++) {
            if (chosen[i]?.m_pEffect is null) {
                continue;
            }

            ApplyConditionalChoice(state, chosen[i].m_pEffect, targets[i], ref combatAction);
        }
    }

    private static ConditionalSpellElement FindMatchingElement(ConditionalSpellEffect conditional, CombatDuelSubCircle caster, CombatDuelSubCircle target) {
        if (conditional.m_elements is null) {
            return null;
        }

        foreach (var element in conditional.m_elements) {
            if (element is null) {
                continue;
            }

            // An element without requirements is the else branch.
            var context = new CombatRequirementContext(element.m_pReqs, caster, target, caster._duelActor);
            if (element.m_pReqs is null || RequirementDispatcher.EvaluateRequirements(element.m_pReqs, context)) {
                return element;
            }
        }

        return null;
    }

    /// <param name="conditional">Whether the effect is a conditional's choice, aimed at the target that chose it; else it
    /// finds its own targets from the cast's (a shadow wrapper's effects).</param>
    private static void ApplyConditionalChoice(CastState state, SpellEffect choice, CombatDuelSubCircle target, ref CombatAction combatAction,
                                               bool conditional = true) {
        switch (choice) {
            case ShadowSpellEffect shadow:
                // A shadow wrapper or pact inside a list (a pick-your-targets spell's): played as at the top.
                ApplyShadowEffect(state, shadow, target, ref combatAction);

                break;
            case EffectListSpellEffect list:
                foreach (var child in list.m_effectList) {
                    ApplyConditionalChoice(state, child, target, ref combatAction, conditional);
                }

                break;
            case ConditionalSpellEffect nested:
                ApplyConditionalEffect(state, nested, target, ref combatAction);

                break;
            case RandomSpellEffect or VariableSpellEffect:
                Logger.Debug("Conditional element holds a random or variable effect; skipped.");

                break;
            default:
                ApplyEffectToTargets(state, choice, target, conditional, ref combatAction);

                break;
        }
    }

    private static CombatDuelSubCircle[] GetConditionalChildTargets(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle target) {
        if (effect.m_effectTarget is kEffectTarget.kSelf or kEffectTarget.kGlobal) {
            return GetEffectTargets(effect, caster, target);
        }

        // A part aimed at the caster's or the target's minion goes to that participant's own minions (the client's minion
        // effects refuse any target that is not a minion; the Monstrology minion cards' kMinionRankDamage parts).
        if (effect.m_effectTarget is kEffectTarget.kCasterMinion or kEffectTarget.kTargetMinion) {
            var owner = effect.m_effectTarget == kEffectTarget.kCasterMinion ? caster : target;

            return owner is null ? [] : [.. caster._duelActor.ActiveSubCircles.Where(x => x.IsSummonedMinion && x.IsAlive
                && x.CombatParticipant?.m_minionSubCircle == owner.SlotIndex)];
        }

        // todo: team-wide children of a conditional are unconfirmed; they take the conditional's target only. A part's target
        // matches its conditional's in the game's spells but for some battleground and test spells.
        return [target];
    }

    private static SpellEffect ChooseRandomEffect(RandomSpellEffect randomSpellEffect, CombatEffectStack effectStack) {
        var count = randomSpellEffect.m_effectList.Count;
        var randomEffectIndex = Random.Shared.Next(0, count);
        var chosenEffect = randomSpellEffect.m_effectList[randomEffectIndex];

        effectStack.PushRandomEffectChoice(randomEffectIndex);

        return chosenEffect;
    }

    private static SpellEffect ChooseVariableEffect(VariableSpellEffect variableSpellEffect, int parameter, CombatEffectStack effectStack) {
        // X-pip spells carry one nested effect per pip tier, tagged by m_pipNum (1-based); resolve
        // the highest tier the pips paid can afford, for any list length.
        var effects = variableSpellEffect.m_effectList;
        if (effects is null || effects.Count == 0) {
            Logger.Warning("An X-pip spell effect has no pip tiers in the spell data, so it resolves without a tier.");

            return variableSpellEffect;
        }

        var pipsPaid = Math.Max(parameter, 0);
        var chosenEffect = effects
            .Where(e => e.m_pipNum > 0 && e.m_pipNum <= pipsPaid)
            .OrderByDescending(e => e.m_pipNum)
            .FirstOrDefault();
        if (chosenEffect is null) {
            // Defensive: no matching tier, clamp by index so a mistagged spell still resolves.
            var idx = Math.Clamp(pipsPaid == 0 ? 0 : pipsPaid - 1, 0, effects.Count - 1);
            chosenEffect = effects[idx];
        }

        // Tell the client which tier resolved; it re-simulates the spell.
        effectStack.PushRandomEffectChoice(effects.IndexOf(chosenEffect));

        return chosenEffect;
    }

    private static SpellEffect ChooseFromEffectList(EffectListSpellEffect effect, int pipCost, CombatEffectStack effectStack) {
        // Selects a nested effect from an EffectListSpellEffect by pip count.
        // EffectListSpellEffect entries are 1-indexed via m_pipNum: entry 0 = 1 pip, entry 4 = 5 pips.
        var idx = Math.Max(0, pipCost - 1);
        if (idx >= effect.m_effectList.Count) {
            idx = effect.m_effectList.Count - 1;
        }

        effectStack.PushRandomEffectChoice(idx);

        return effect.m_effectList[idx];
    }

    // X-pip spells are detected structurally: the template carries a VariableSpellEffect.
    internal static bool IsXPipSpell(Spell spell) {
        var template = CoreObjectFactory.GetCoreTemplate(spell.m_templateID) as SpellTemplate;

        return template?.m_effects?.Any(e => e is VariableSpellEffect) == true;
    }

    internal static byte GetXPipCost(Spell spell, CombatDuelSubCircle caster) {
        if (!IsXPipSpell(spell)) {
            return 0;
        }

        var pipCount = caster.CombatParticipant.m_pipCount;

        // All pips, capped at the spell's top tier (a minion stops at 4).
        var totalPips = (int) pipCount.m_genericPips;
        var isSpellMastered = caster.HasSchoolMastery(spell.m_magicSchoolID);
        totalPips += isSpellMastered ? pipCount.m_powerPips * 2 : pipCount.m_powerPips;

        return (byte) Math.Min(totalPips, GetMaxXPipTier(spell));
    }

    private static int GetMaxXPipTier(Spell spell) {
        // Highest pip tier (m_pipNum) an X-pip spell offers; int.MaxValue when there is none.
        var template = CoreObjectFactory.GetCoreTemplate(spell.m_templateID) as SpellTemplate;
        var variable = template?.m_effects?.OfType<VariableSpellEffect>().FirstOrDefault();
        if (variable?.m_effectList is null || variable.m_effectList.Count == 0) {
            return int.MaxValue;
        }

        return variable.m_effectList.Max(e => (int) e.m_pipNum);
    }

    private static void UpdateCombatActionTargets(ref CombatAction combatAction, IEnumerable<CombatDuelSubCircle> targets) {
        foreach (var target in targets) {
            if (!combatAction.m_targetSubcircleList.Contains(target.SlotIndex)) {
                combatAction.m_targetSubcircleList.Add(target.SlotIndex);
            }
        }
    }

    private static void CheckForPolarCombatActionTargets(ref CombatAction combatAction, SpellTemplate spellTemplate) {
        // Spells that target both the caster and target(s) should be treated as targeting the target(s) only.
        // If the caster is left as a target, they will receive the benefit/curse from the spell twice.
        var casterIndex = combatAction.m_spellCaster;
        if (combatAction.m_targetSubcircleList.Count > 1
            && spellTemplate.m_effects.Any(x => x.m_effectTarget == kEffectTarget.kSelf)) {
            combatAction.m_targetSubcircleList.Remove(casterIndex);
        }

        // A global effect (a bubble) aims at nobody, yet its cast lists the caster; beside real targets that shows the
        // spell hitting the caster too: Infestation (damage, then a global outgoing-damage bubble) struck its own
        // spider. A spell whose other effects reach the caster's side keeps it.
        var reachesOwnSide = spellTemplate.m_effects.Any(x => x.m_effectTarget is kEffectTarget.kFriendlyTeam
            or kEffectTarget.kFriendlyTeamAllAtOnce or kEffectTarget.kFriendlySingle or kEffectTarget.kFriendlySingleNotMe);
        if (combatAction.m_targetSubcircleList.Count > 1 && !reachesOwnSide
            && spellTemplate.m_effects.Any(x => x.m_effectTarget == kEffectTarget.kGlobal)) {
            combatAction.m_targetSubcircleList.Remove(casterIndex);
        }
    }

    private static void InformDuelParticipantsOfEffect(CombatDuelSubCircle caster, CombatDuelSubCircle[] targets, SpellEffect effect) {
        var allParticipants = caster._duelActor.ActiveSubCircles.Select(x => x.ParticipantActor).ToArray();
        var msg = new COMBAT_106_PROTOCOL.MSG_COMBATEFFECT {
            Caster = caster,
            Targets = targets,
            Effect = effect,
        };

        foreach (var participant in allParticipants) {
            participant.Tell(msg, null);
        }
    }

    private static CombatDuelSubCircle[] GetEffectTargets(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle target,
                                                          IReadOnlyList<CombatDuelSubCircle> picked = null) {
        var targets = Array.Empty<CombatDuelSubCircle>();
        var _activeSubCircles = caster._duelActor.ActiveSubCircles;

        switch (effect.m_effectTarget) {
            case kEffectTarget.kEnemySingle:
            case kEffectTarget.kFriendlySingle:
            case kEffectTarget.kPreselectedEnemySingle:
                targets = [target];
                break;
            case kEffectTarget.kMultiTargetEnemy:
            case kEffectTarget.kMultiTargetFriendly:
            case kEffectTarget.kAtLeastOneEnemy:
                targets = MultiTargets(effect, caster, picked);
                break;
            case kEffectTarget.kMinion:
            case kEffectTarget.kFriendlyMinion:
            case kEffectTarget.kCasterMinion:
                // The client drives minion selection; validate the pick belongs to the caster's team.
                targets = target is not null && target.IsSummonedMinion && target.CurrentTeam == caster.CurrentTeam
                    ? [target]
                    : [];
                break;
            case kEffectTarget.kEnemyMinion:
                targets = target is not null && target.IsSummonedMinion && target.CurrentTeam != caster.CurrentTeam
                    ? [target]
                    : [];
                break;
            case kEffectTarget.kTargetMinion:
                targets = target is not null && target.IsSummonedMinion
                    ? [target]
                    : [];
                break;
            case kEffectTarget.kSelf:
            case kEffectTarget.kInvalidTarget:
                targets = [caster];
                break;
            case kEffectTarget.kFriendlyTeam:
            case kEffectTarget.kFriendlyTeamAllAtOnce:
                targets = [.. _activeSubCircles.Where(x => x.CurrentTeam == caster.CurrentTeam)];
                break;
            case kEffectTarget.kEnemyTeam:
            case kEffectTarget.kEnemyTeamAllAtOnce:
                targets = [.. _activeSubCircles.Where(x => x.CurrentTeam != caster.CurrentTeam)];
                break;
            case kEffectTarget.kGlobal:
                // todo: the target list the client expects for a global cast is a guess; live AoE rows carry only the caster slot.
                targets = [caster];
                break;
        }

        return targets;
    }

}
