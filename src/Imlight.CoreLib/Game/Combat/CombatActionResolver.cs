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
 * the effect stack for proper client synchronization.
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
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
        if (critPrimaryTarget is not null) {
            var spellSchool = MagicSchools.GetMagicSchool(action.Spell.m_magicSchoolID)?.m_schoolName;
            if (spellSchool is not null) {
                var isHealCast = action.SpellTemplate.m_effects
                    .Any(x => x.m_effectType == kSpellEffects.kHeal);
                var isOffensiveCast = critPrimaryTarget.CurrentTeam != action.SpellCaster.CurrentTeam;
                if (isHealCast || isOffensiveCast) {
                    landedCrit = CombatCriticals.RollsCritical(action.SpellCaster, critPrimaryTarget, spellSchool, isHealCast);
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
        };

        foreach (var spellEffect in action.SpellTemplate.m_effects) {
            if (spellEffect is ShadowSpellEffect or ShadowPactSpellEffect) {
                Logger.Debug("Shadow effect {0} skipped; shadow mechanics are not implemented yet.", [spellEffect.GetType().Name]);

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

        // A damage spell enchanted with a Monstrology Extract card extracts Animus from the creatures it hit.
        if (action.Spell.m_enchantment != 0) {
            foreach (var damaged in state.DamagedTargets) {
                Monstrology.MonstrologyExtraction.OnHit(action.SpellCaster, damaged, action.Spell.m_enchantment, !damaged.IsAlive);
            }
        }

        spellWorthCasting = state.SpellWorthCasting;
        charmsAffectingThisSpell = state.Charms;

        // A charm is spent once per cast however many of the spell's effects it boosts.
        cinematicTime += state.CinematicTime + (charmsAffectingThisSpell.Count * CombatHangingEffects.HANGING_EFFECT_CONSUME_TIME);
        var critEligibleTargetSlots = state.CritEligibleTargetSlots;

        if (critEligibleTargetSlots.Count > 0) {
            combatAction.m_CritHitList = [.. critEligibleTargetSlots.Select(slot => new TargetCritHit {
                m_target = slot,
                m_mult = landedCrit ? critMultiplier : 0f,
                m_blocked = false,
            })];

            if (landedCrit) {
                combatAction.m_spellHits = (char) 2;
            }
        }

        // Remove all charms that were applied to this spell from the caster's hanging effects.
        CombatHangingEffects.RemoveInstances(action.SpellCaster, charmsAffectingThisSpell);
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
        public List<int> CritEligibleTargetSlots { get; } = [];
        public HashSet<CombatDuelSubCircle> DamagedTargets { get; } = [];
        public bool SpellWorthCasting { get; set; }
        public float CinematicTime { get; set; }

    }

    private static void ApplyEffectToTargets(CastState state, SpellEffect effect, CombatDuelSubCircle selectedTarget, bool isConditionalChild, ref CombatAction combatAction) {
        var action = state.Action;
        state.AllEffects.Add(effect);
        state.Charms = CombatCharms.FindAppliedCharms(action.SpellCaster, [.. state.AllEffects]);

        // A global effect has no real targets; GetEffectTargets yields the caster so the cast is not skipped.
        var targets = isConditionalChild
            ? GetConditionalChildTargets(effect, action.SpellCaster, selectedTarget)
            : GetEffectTargets(effect, action.SpellCaster, selectedTarget);
        targets = CombatParticipantStates.WithoutUntargetable(targets, action.SpellCaster);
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

        // Inform each of the targets of this spell that they've been targeted by this effect.
        UpdateCombatActionTargets(ref combatAction, targets);
        InformDuelParticipantsOfEffect(action.SpellCaster, targets, effect);

        if (effect.m_effectType is kSpellEffects.kDamage or kSpellEffects.kDamagePerTotalPipPower) {
            state.DamagedTargets.UnionWith(targets);
        }

        // The effect types CombatEffectApplicator applies critMultiplier to.
        if (effect.m_effectType is kSpellEffects.kDamage
                                or kSpellEffects.kDamagePerTotalPipPower
                                or kSpellEffects.kHeal) {
            foreach (var target in targets) {
                if (!state.CritEligibleTargetSlots.Contains(target.SlotIndex)) {
                    state.CritEligibleTargetSlots.Add(target.SlotIndex);
                }
            }
        }

        if (effect.m_effectType == kSpellEffects.kStun && combatAction.m_stunResistRoll == 0) {
            combatAction.m_stunResistRoll = (byte) Random.Shared.Next(1, 101);
        }

        var effectContext = new CombatEffectContext(action.Spell.m_templateID, state.CritMultiplier, combatAction.m_stunResistRoll);
        state.CinematicTime += CombatEffectApplicator.ApplyEffect(effect,
                                                                  [.. state.Charms],
                                                                  action.SpellCaster,
                                                                  targets,
                                                                  effectContext);
        CombatHangingEffects.LogHangingState(action.SpellCaster, targets);
    }

    private static void ApplyConditionalEffect(CastState state, ConditionalSpellEffect conditional, CombatDuelSubCircle selectedTarget, ref CombatAction combatAction) {
        var caster = state.Action.SpellCaster;
        var targets = GetEffectTargets(conditional, caster, selectedTarget);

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

    private static void ApplyConditionalChoice(CastState state, SpellEffect choice, CombatDuelSubCircle target, ref CombatAction combatAction) {
        switch (choice) {
            case EffectListSpellEffect list:
                foreach (var child in list.m_effectList) {
                    ApplyConditionalChoice(state, child, target, ref combatAction);
                }

                break;
            case ConditionalSpellEffect nested:
                ApplyConditionalEffect(state, nested, target, ref combatAction);

                break;
            case RandomSpellEffect or VariableSpellEffect:
                Logger.Debug("Conditional element holds a random or variable effect; skipped.");

                break;
            default:
                ApplyEffectToTargets(state, choice, target, true, ref combatAction);

                break;
        }
    }

    private static CombatDuelSubCircle[] GetConditionalChildTargets(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle target) {
        if (effect.m_effectTarget is kEffectTarget.kSelf or kEffectTarget.kGlobal) {
            return GetEffectTargets(effect, caster, target);
        }

        // todo: team-wide and minion children of a conditional are unconfirmed; they take the conditional's target only.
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
        // spell hitting the caster too (a damage spell that also casts a global bubble would strike its own caster).
        // A spell whose other effects reach the caster's side keeps it.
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

    private static CombatDuelSubCircle[] GetEffectTargets(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle target) {
        var targets = Array.Empty<CombatDuelSubCircle>();
        var _activeSubCircles = caster._duelActor.ActiveSubCircles;

        switch (effect.m_effectTarget) {
            case kEffectTarget.kEnemySingle:
            case kEffectTarget.kFriendlySingle:
                targets = [target];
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
