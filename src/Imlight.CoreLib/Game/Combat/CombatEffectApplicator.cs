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
 * COMBAT EFFECT APPLICATION SYSTEM
 * ========================================================================
 * 
 * PURPOSE:
 * Applies spell effects to targets with appropriate stat-based modifications,
 * handling damage calculation, healing, and status effects.
 * 
 * USAGE EXAMPLE:
 * float cinematicTime = CombatEffectApplicator.ApplyEffect(
 *     effect, charms, caster, targets, context);
 * 
 * NOTE:
 * 
 * TODO:
 * - Implement correct damage percent max as a limit function
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 12/11/2026
 */

using System.Collections.Generic;
using Imlight.Common;
using Imlight.CoreLib.Game.Spells;
using Imcodec.Cryptography;
using Imcodec.ObjectProperty.TypeCache;
using System;
using System.Linq;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// Applies the effects of spells to targets in combat, handling damage, healing, and status effects.
/// </summary>
/// <remarks>
/// This static utility class processes all spell effect types by applying appropriate modifiers based on 
/// caster and target stats, hanging effects, and global duel modifiers. It handles complex calculations
/// for damage scaling, resistances, healing, and various utility effects like stuns, steals, and wards.
/// </remarks>
internal static class CombatEffectApplicator {


    /// <summary>
    /// Applies the specified spell effect to the targets, modifying their stats and applying damage or healing as necessary.
    /// </summary>
    /// <param name="effect">The spell effect to apply.</param>
    /// <param name="charms">The charms currently applied to the caster.</param>
    /// <param name="caster">The caster of the spell.</param>
    /// <param name="targets">The targets of the spell effect.</param>
    /// <param name="context">The per-action values: source spell template id, crit multiplier and stun resist roll.</param>
    /// <returns>The cinematic time required for the effect to be applied.</returns>
    internal static float ApplyEffect(SpellEffect effect,
                                      SpellEffect[] charms,
                                      CombatDuelSubCircle caster,
                                      CombatDuelSubCircle[] targets,
                                      CombatEffectContext context) {
        var cinematicTime = 0.0f;

        if (effect.m_effectTarget == kEffectTarget.kGlobal) {
            return ApplyGlobalEffect(effect, caster._duelActor.Duel, context);
        }

        switch (effect.m_effectType) {
            case kSpellEffects.kDamage:
                cinematicTime += ApplyFlatDamageEffect(effect, charms, caster, targets, context.CritMultiplier);
                break;
            case kSpellEffects.kDeferredDamage:
            case kSpellEffects.kDamageOverTime:
                cinematicTime += ApplyDamageOverTime(effect, charms, caster, targets, context);
                break;
            case kSpellEffects.kHeal:
                ApplyFlatHealEffect(effect, charms, caster, targets, context.CritMultiplier);
                break;
            case kSpellEffects.kHealOverTime:
                cinematicTime += ApplyHealOverTime(effect, charms, caster, targets, context);
                break;
            case kSpellEffects.kStealHealth:
                cinematicTime += ApplyStealHealthEffect(effect, charms, caster, targets, context.CritMultiplier);
                break;
            case kSpellEffects.kDamageNoCrit:
            case kSpellEffects.kDamagePerTotalPipPower:
            case kSpellEffects.kDivideDamage:
            case kSpellEffects.kHealPercent:
            case kSpellEffects.kHealByWard:
                cinematicTime += CombatScaledEffects.Apply(effect, charms, caster, targets, context);
                break;
            case kSpellEffects.kDelayCast:
                CombatDelayedCasts.Delay(effect, caster, targets);
                break;
            case kSpellEffects.kDispel:
            case kSpellEffects.kConfusion:
            case kSpellEffects.kAutoPass:
            case kSpellEffects.kClue:
            case kSpellEffects.kForceTargetable:
                cinematicTime += CombatStatusEffects.Apply(effect, caster, targets, context);
                break;
            case kSpellEffects.kModifyOutgoingDamage:
            case kSpellEffects.kModifyIncomingDamage:
            case kSpellEffects.kModifyAccuracy:
            case kSpellEffects.kModifyOutgoingHeal:
            case kSpellEffects.kModifyOutgoingHealFlat:
            case kSpellEffects.kModifyIncomingHeal:
            case kSpellEffects.kModifyIncomingHealFlat:
            case kSpellEffects.kModifyIncomingDamageType:
            case kSpellEffects.kAbsorbDamage:
            case kSpellEffects.kCritBoost:
            case kSpellEffects.kCritBlock:
            case kSpellEffects.kCritBoostSchoolSpecific:
            case kSpellEffects.kDispelBlock:
            case kSpellEffects.kConfusionBlock:
                cinematicTime += ApplyHangingEffect(effect, targets, context);
                break;
            case kSpellEffects.kStun:
                cinematicTime += ApplyStunEffect(effect, caster, targets, context);
                break;
            case kSpellEffects.kStunBlock:
                cinematicTime += ApplyStunBlockEffect(effect, targets, context);
                break;
            case kSpellEffects.kMindControl:
                ApplyMindControlEffect(effect, caster, targets);
                break;
            case kSpellEffects.kSummonCreature:
            case kSpellEffects.kSpawnCreature:
                ApplySummonCreature(effect, caster);
                break;
            case kSpellEffects.kInstantKill:
            case kSpellEffects.kKillCreature:
                cinematicTime += ApplyKillCreatureEffect(effect, targets);
                break;
            case kSpellEffects.kModifyPips:
                ApplyModifyPipsEffect(effect, targets);
                break;
            case kSpellEffects.kModifyPowerPips:
                ApplyModifyPowerPipsEffect(effect, targets);
                break;
            case kSpellEffects.kModifyShadowPips:
                CombatShadowPips.ApplyModifyShadowPips(effect, targets);
                break;
            case kSpellEffects.kModifySchoolPips:
                ApplyModifySchoolPipsEffect(effect, targets);
                break;
            case kSpellEffects.kMaxHealthDamage:
                cinematicTime += ApplyMaxHealthDamageEffect(effect, charms, caster, targets);
                break;
            case kSpellEffects.kPacify:
            case kSpellEffects.kTaunt:
                // If you're looking for the implementation, we don't do it here. It happens in the CombatEffectProcessor, when the
                // actor is informed an effect has happened. The handler is in the CombatAIActor.
                break;
            case kSpellEffects.kAddSpellToHand:
            case kSpellEffects.kAddSpellToDeck:
                ApplyAddSpellEffect(effect, targets);
                break;
            case kSpellEffects.kReshuffle:
                ApplyReshuffleEffect(targets[0]);
                break;
            case kSpellEffects.kRemoveCharm:
            case kSpellEffects.kRemoveWard:
            case kSpellEffects.kRemoveOverTime:
                cinematicTime += ApplyRemoveHangingEffect(effect, targets);
                break;
            case kSpellEffects.kStealCharm:
            case kSpellEffects.kStealWard:
            case kSpellEffects.kStealOverTime:
            case kSpellEffects.kPushCharm:
            case kSpellEffects.kPushWard:
            case kSpellEffects.kPushOverTime:
            case kSpellEffects.kSwapCharm:
            case kSpellEffects.kSwapWard:
            case kSpellEffects.kSwapOverTime:
            case kSpellEffects.kSwapAll:
                cinematicTime += ApplyMoveHangingEffect(effect, caster, targets);
                break;
            case kSpellEffects.kDetonateOverTime:
                cinematicTime += ApplyDetonateOverTimeEffect(effect, targets);
                break;
            case var _ when CombatDamageModifiers.IsHungModifier(effect.m_effectType):
                cinematicTime += CombatDamageModifiers.Hang(effect, targets, context);
                break;
            case var _ when CombatPercentHeals.Handles(effect.m_effectType):
                CombatPercentHeals.Apply(effect, targets);
                break;
            case var _ when CombatOverTimeDurations.Handles(effect.m_effectType):
                cinematicTime += CombatOverTimeDurations.Apply(effect, targets);
                break;
            case kSpellEffects.kMinionRankDamage:
                ApplyMinionRankDamage(effect, targets);
                break;
            case kSpellEffects.kModifyPipRoundRate:
                // Quicken and Impede: a pip round rate change on each target for the effect's rounds.
                foreach (var target in targets.Where(x => x.IsAlive)) {
                    target.AddPipRoundRate(effect.m_effectParam, Math.Max(1, effect.m_numRounds));
                }

                cinematicTime += targets.Count(x => x.IsAlive) * CombatHangingEffects.AddTime(effect, context);
                break;
            case kSpellEffects.kExitCombat:
                foreach (var target in targets) {
                    target.LeavesAtRoundEnd = true;
                }

                break;
            case kSpellEffects.kAfterlife:
                cinematicTime += CombatAfterlife.Apply(effect, targets, context);

                break;
            case kSpellEffects.kRemoveAura:
                CombatAuras.Remove(targets);

                break;
            case kSpellEffects.kPolymorph:
                CombatPolymorph.Apply(effect, targets, context);

                break;
            case kSpellEffects.kUnPolymorph:
                foreach (var target in targets) {
                    CombatPolymorph.End(target);
                }

                break;
            case kSpellEffects.kAddCombatTriggerList:
                foreach (var target in targets) {
                    caster._duelActor.CombatResolver.Cheats.AddList(target, effect.m_sDamageType.ToString());
                }

                break;
            case kSpellEffects.kRemoveCombatTriggerList:
                foreach (var target in targets) {
                    caster._duelActor.CombatResolver.Cheats.RemoveList(target, effect.m_sDamageType.ToString());
                }

                break;
            case var _ when CombatShadow.Handles(effect.m_effectType):
                CombatShadow.Apply(effect, caster, targets);
                break;
            case var _ when CombatParticipantStates.Handles(effect.m_effectType):
                cinematicTime += CombatParticipantStates.Apply(effect, targets);
                break;
            default:
                break;
        }

        return cinematicTime;
    }

    /// <summary>
    /// Damage the caster's charms, damage stats and globals never reach: only the target's wards, resist and a crit.
    /// </summary>
    internal static float ApplyUnboostedDamage(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle[] targets,
                                               float critMultiplier) {
        var cinematicTime = ApplyDamageEffect(effect, [], caster, targets, critMultiplier, casterBoosts: false);

        return cinematicTime;
    }

    /// <summary>
    /// Damage boosted whole by the caster, then split evenly over its targets before their wards and resist.
    /// </summary>
    internal static float ApplyDividedDamage(SpellEffect effect, SpellEffect[] charms, CombatDuelSubCircle caster,
                                             CombatDuelSubCircle[] targets, float critMultiplier) {
        var cinematicTime = ApplyDamageEffect(effect, charms, caster, targets, critMultiplier, divideBy: targets.Length);

        return cinematicTime;
    }

    private static float ApplyFlatDamageEffect(SpellEffect effect,
                                               SpellEffect[] charms,
                                               CombatDuelSubCircle caster,
                                               CombatDuelSubCircle[] targets,
                                               float critMultiplier = 1) {
        var cinematicTime = ApplyDamageEffect(effect, charms, caster, targets, critMultiplier);

        return cinematicTime;
    }

    private static float ApplyDamageOverTime(SpellEffect effect,
                                             SpellEffect[] charms,
                                             CombatDuelSubCircle caster,
                                             CombatDuelSubCircle[] targets,
                                             CombatEffectContext context) {
        var damageFromCaster = effect.m_effectParam;

        // Charms first, then the caster's damage stats through the duel's curve, as the client's passes go.
        damageFromCaster = CombatCharms.GetOutgoingDamageFromCharms(charms, effect, damageFromCaster);
        damageFromCaster = CombatDamageModifiers.ApplyOutgoingFlat(charms, effect.m_sDamageType, damageFromCaster);
        damageFromCaster = ApplyCasterDamageStats(caster, effect.m_sDamageType, damageFromCaster);

        // Calculate damage from current bubble
        var duel = caster._duelActor.Duel;
        damageFromCaster = ApplyGlobalDamage(duel, effect.m_sDamageType, damageFromCaster);

        foreach (var target in targets) {
            // The target's wards and resist meet each tick (CombatHangingEffects.ApplyOverTimeTick), not the cast: the
            // client hangs the boosted total as it is.

            // The hanging copy holds the total (a crit multiplies it); the first tick works out the per-round amount.
            var effectClone = CombatHangingEffects.CopyForTarget(effect, context.SpellTemplateId);
            effectClone.m_effectParam = CombatCriticals.ApplyToDamage(target, damageFromCaster, context.CritMultiplier);
            effectClone.m_numRounds = Math.Max(effect.m_numRounds, 1);
            effectClone.m_paramPerRound = 0;
            target._hangingEffects.Add(effectClone);
        }

        return targets.Count(x => x.IsAlive) * CombatHangingEffects.AddTime(effect, context);
    }

    private static float ApplyHealOverTime(SpellEffect effect,
                                           SpellEffect[] charms,
                                           CombatDuelSubCircle caster,
                                           CombatDuelSubCircle[] targets,
                                           CombatEffectContext context) {
        var healFromCaster = BoostOutgoingHeal(effect, charms, caster, effect.m_effectParam);

        foreach (var target in targets) {
            // The client hangs the boosted total; the target's heal wards meet each tick, its heal bonus never does. The
            // hanging copy holds the total (a crit multiplies it); the first tick works out the per-round amount.
            var effectClone = CombatHangingEffects.CopyForTarget(effect, context.SpellTemplateId);
            effectClone.m_effectParam = CombatCriticals.Apply(healFromCaster, context.CritMultiplier);
            effectClone.m_numRounds = Math.Max(effect.m_numRounds, 1);
            effectClone.m_paramPerRound = 0;
            target._hangingEffects.Add(effectClone);
        }

        return targets.Count(x => x.IsAlive) * CombatHangingEffects.AddTime(effect, context);
    }

    private static float ApplyStealHealthEffect(SpellEffect effect,
                                                SpellEffect[] charms,
                                                CombatDuelSubCircle caster,
                                                CombatDuelSubCircle[] targets,
                                                float critMultiplier) {
        // The client's ProcessStealHealth, per target: the damage dealt to it times the heal modifier, truncated, straight
        // to the caster's health (no heal wards or bonus). The duel's m_stealHealthCap rule holds each to half the target's
        // health after the hit, truncated.
        var capped = caster._duelActor.Duel.m_duelModifier?.m_stealHealthCap == true;

        var cinematicTime = ApplyDamageEffect(effect, charms, caster, targets, critMultiplier, (target, dealt) => {
            var heal = (int) ((float) dealt * effect.m_healModifier);
            if (capped) {
                heal = Math.Min(heal, (int) (target.ParticipantGameStats.m_currentHitpoints * 0.5));
            }

            caster.HealParticipant(heal);
        });

        return cinematicTime;
    }

    private static float ApplyDamageEffect(SpellEffect effect,
                                                                            SpellEffect[] charms,
                                                                            CombatDuelSubCircle caster,
                                                                            CombatDuelSubCircle[] targets,
                                                                            float critMultiplier = 1,
                                                                            Action<CombatDuelSubCircle, int> onHit = null,
                                                                            bool casterBoosts = true,
                                                                            int divideBy = 1,
                                                                            bool maxHealthPercent = false) {
        int damageFromCaster = effect.m_effectParam;
        var cinematicTime = 0.0f;

        // Charms first, then the caster's damage stats through the duel's curve, as the client's passes go.
        if (casterBoosts) {
            damageFromCaster = CombatCharms.GetOutgoingDamageFromCharms(charms, effect, damageFromCaster);
            damageFromCaster = CombatDamageModifiers.ApplyOutgoingFlat(charms, effect.m_sDamageType, damageFromCaster);
            damageFromCaster = ApplyCasterDamageStats(caster, effect.m_sDamageType, damageFromCaster);
            damageFromCaster = ApplyGlobalDamage(caster._duelActor.Duel, effect.m_sDamageType, damageFromCaster);
        }

        // A divided hit splits the boosted amount over its targets, in whole numbers (the client's preparation of it).
        if (divideBy > 1) {
            damageFromCaster /= divideBy;
        }

        var outgoingArmorPiercing = CombatDamageModifiers.GetOutgoingArmorPiercing(charms, effect);
        var outgoingSchool = CombatDamageModifiers.GetOutgoingSchool(charms, effect.m_sDamageType);

        // Apply damage to each target
        foreach (var target in targets) {
            var damage = damageFromCaster;

            // Calculate damage changes from target hanging effects.
            var wards = CombatWards.FindAppliedWards(target, effect);
            wards = CombatWards.GetWardsBySchool([.. wards], outgoingSchool, out var finalSchool);
            var armorPiercing = CombatDamageModifiers.PierceWards(wards, outgoingArmorPiercing);
            damage = CombatWards.GetIncomingDamageFromWards(wards, damage);
            damage = CombatDamageModifiers.ApplyIncomingCaps(wards, damage);

            int dealt;
            if (maxHealthPercent) {
                var percent = Math.Min(ApplyTargetResist(target, finalSchool, damage, armorPiercing), 100);
                dealt = target.PercentOfMaxHealth(percent);
                target.DamageParticipant(dealt);
            }
            else {
                dealt = DoDamageToTarget(target, damage, finalSchool, armorPiercing, critMultiplier);
            }

            onHit?.Invoke(target, dealt);
            caster._duelActor.CombatResolver.Cheats.NoteHit(target, finalSchool);

            // Each ward the hit used up burns after the act.
            cinematicTime += CombatWards.RemoveSpentWards(target, wards) * CombatHangingEffects.BurnTime;
        }

        return cinematicTime;
    }

    private static void ApplyFlatHealEffect(SpellEffect effect,
                                            SpellEffect[] charms,
                                            CombatDuelSubCircle caster,
                                            CombatDuelSubCircle[] targets,
                                            float critMultiplier = 1) {
        var healFromCaster = BoostOutgoingHeal(effect, charms, caster, effect.m_effectParam);

        foreach (var target in targets) {
            _ = DoHealToTarget(target, healFromCaster, effect.m_sDamageType, critMultiplier: critMultiplier);
        }
    }

    /// <summary>
    /// A heal's caster-side passes, as the client's: charms (CombatCharms.ScaleByPercent), the caster's heal bonus for the
    /// heal's school and all schools, then each healing global of its school or all schools.
    /// </summary>
    private static int BoostOutgoingHeal(SpellEffect effect, SpellEffect[] charms, CombatDuelSubCircle caster, int heal) {
        heal = ApplyHealingCharms(charms, effect, heal);
        heal = CombatCharms.ScaleByPercent(heal, GetPercentOutgoingHealIncrease(caster, effect.m_sDamageType));
        foreach (var global in GetCurrentGlobalEffects(caster._duelActor.Duel).Where(x => x.m_effectType == kSpellEffects.kModifyOutgoingHeal
                                                                                  && (x.m_sDamageType == effect.m_sDamageType || x.m_sDamageType == "All"))) {
            heal = CombatCharms.ScaleByPercent(heal, global.m_effectParam / 100.0f);
        }

        return heal;
    }

    private static void ApplyAddSpellEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        var onTop = effect.m_effectType == kSpellEffects.kAddSpellToHand;

        foreach (var target in targets) {
            if (!target.AddBattleCards((uint) effect.m_effectParam, effect.m_numRounds, onTop)) {
                Logger.Warning("Could not add spell {0} to a participant's deck.", Logger.Args(effect.m_effectParam));
            }
        }
    }

    private static void ApplyReshuffleEffect(CombatDuelSubCircle caster) 
        => caster.Reshuffle();

    private static float ApplyRemoveHangingEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        var kinds = CombatHangingEffects.GetKinds(effect.m_effectType);
        var cinematicTime = 0.0f;

        foreach (var target in targets) {
            var removed = TakeFor(effect, target, kinds);
            cinematicTime += removed.Count * CombatHangingEffects.BurnTime;
        }

        return cinematicTime;
    }

    private static float ApplyMoveHangingEffect(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle[] targets) {
        var kinds = CombatHangingEffects.GetKinds(effect.m_effectType);
        var isPush = effect.m_effectType is kSpellEffects.kPushCharm or kSpellEffects.kPushWard or kSpellEffects.kPushOverTime;
        var isSwap = effect.m_effectType is kSpellEffects.kSwapCharm or kSpellEffects.kSwapWard or kSpellEffects.kSwapOverTime
                                         or kSpellEffects.kSwapAll;
        var cinematicTime = 0.0f;

        foreach (var target in targets) {
            if (target == caster) {
                continue;
            }

            var fromTarget = isPush ? new List<SpellEffect>() : TakeFor(effect, target, kinds);
            var fromCaster = isPush || isSwap ? TakeFor(effect, caster, kinds) : new List<SpellEffect>();

            // Both sets are taken before either is added, so nothing moves twice.
            target._hangingEffects.AddRange(fromCaster);
            caster._hangingEffects.AddRange(fromTarget);
            cinematicTime += (fromTarget.Count + fromCaster.Count) * CombatHangingEffects.BurnTime;
        }

        return cinematicTime;
    }

    private static float ApplyDetonateOverTimeEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        var cinematicTime = 0.0f;

        foreach (var target in targets) {
            cinematicTime += DetonateOverTimeOn(effect, target);
        }

        return cinematicTime;
    }

    private static float DetonateOverTimeOn(SpellEffect effect, CombatDuelSubCircle target) {
        var detonated = CombatHangingEffects.Take(target, CombatHangingEffects.HangingKind.OverTime,
            effect.m_disposition, effect.m_effectParam, effect.m_bypassProtection);
        var cinematicTime = 0.0f;

        foreach (var overTime in detonated) {
            if (overTime.m_effectType == kSpellEffects.kDeferredDamage) {
                Logger.Debug("Detonate skipped a deferred damage effect; the server does not track them.");

                continue;
            }

            // A detonation plays as a tick (the client's tick routine): its wards pass as on any hit.
            var amount = (int) (CombatHangingEffects.GetRemainingOverTime(overTime) * effect.m_healModifier);
            cinematicTime += CombatHangingEffects.ApplyOverTimeTick(target, overTime, amount);
        }

        return cinematicTime;
    }

    private static List<SpellEffect> TakeFor(SpellEffect effect,
                                              CombatDuelSubCircle from,
                                              CombatHangingEffects.HangingKind kinds)
        => CombatHangingEffects.Take(from, kinds, effect.m_disposition, effect.m_effectParam, effect.m_bypassProtection);

    private static float ApplyHangingEffect(SpellEffect effect, CombatDuelSubCircle[] targets, CombatEffectContext context) {
        foreach (var target in targets) {
            var hangingCopy = CombatHangingEffects.CopyForTarget(effect, context.SpellTemplateId);

            // An absorb keeps its pool in m_effectParam, so each copy shrinks on its own.
            if (hangingCopy.m_effectType == kSpellEffects.kAbsorbDamage) {
                hangingCopy.m_paramPerRound = 0;
            }

            target._hangingEffects.Add(hangingCopy);
        }

        return targets.Count(x => x.IsAlive) * CombatHangingEffects.AddTime(effect, context);
    }

    /// <summary>
    /// The client's ProcessMinionRankDamage: each minion target loses m_effectParam ranks of its health, a rank being its
    /// starting health over its template's level (NPCBehaviorTemplate.m_nLevel), rounded up; anything but a living minion
    /// is passed over.
    /// </summary>
    private static void ApplyMinionRankDamage(SpellEffect effect, CombatDuelSubCircle[] targets) {
        foreach (var target in targets.Where(x => x.IsSummonedMinion && x.IsAlive && x.CombatParticipant is not null)) {
            var level = (CoreObjectFactory.GetCoreTemplate(target.ParticipantObject.m_templateID) as GameObjectTemplate)?
                .m_behaviors?.OfType<NPCBehaviorTemplate>().FirstOrDefault()?.m_nLevel ?? 0;
            if (level <= 0) {
                continue;
            }

            var damage = (int) Math.Ceiling(effect.m_effectParam * ((double) target.CombatParticipant.m_minionStartingHealth / level));
            target.DamageParticipant(damage);
        }
    }

    /// <summary>
    /// The client's ProcessDamage for kMaxHealthDamage: the effect's amount is a percent of the target's maximum health, and
    /// it meets the caster's charms, damage stats and globals and the target's wards and resist as a damage amount does
    /// (the client's damage passes take the type); then, capped at 100, it is that share of the target's maximum health,
    /// truncated. It never crits.
    /// </summary>
    private static float ApplyMaxHealthDamageEffect(SpellEffect effect, SpellEffect[] charms, CombatDuelSubCircle caster,
                                                    CombatDuelSubCircle[] targets) {
        var cinematicTime = ApplyDamageEffect(effect, charms, caster, targets, maxHealthPercent: true);

        return cinematicTime;
    }

    private static void ApplyModifyPipsEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        // Adds or removes generic pips (signed m_effectParam). Gains respect the 7-pip cap; steals
        // only take generic pips, so a power-pip-only target keeps them.
        foreach (var target in targets) {
            if (!target.IsAlive) {
                continue;
            }

            var pipCount = target.CombatParticipant.m_pipCount;
            var genericPips = pipCount.m_genericPips;
            if (effect.m_effectParam >= 0) {
                pipCount.m_genericPips = (byte) Math.Min(genericPips + effect.m_effectParam,
                                                        CombatDuelSubCircle.MAX_PIP_COUNT - pipCount.m_powerPips);
            }
            else {
                pipCount.m_genericPips = (byte) Math.Max(genericPips + effect.m_effectParam, 0);
            }
        }
    }

    private static void ApplyModifySchoolPipsEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        // Adds or removes pips of the effect's school (signed m_effectParam); "All" is the target's archmastery school. Gains
        // respect the seven-pip cap, which school pips count toward; losses clamp at zero.
        foreach (var target in targets) {
            if (!target.IsAlive || target.CombatParticipant?.m_pipCount is not { } pips) {
                continue;
            }

            var school = effect.m_sDamageType.ToString() == "All" ? target.CombatParticipant.m_archmasterySchool : StringHash.Compute(effect.m_sDamageType);
            var index = CombatPipPayment.SchoolIndexOf(school);
            if (index >= CombatPipPayment.SCHOOL_PIP_SCHOOL_COUNT) {
                continue;
            }

            var current = CombatPipPayment.GetSchoolPips(pips, index);
            var room = CombatDuelSubCircle.MAX_PIP_COUNT - CombatPipPayment.TotalPips(pips);
            var change = effect.m_effectParam >= 0 ? Math.Min(effect.m_effectParam, Math.Max(room, 0)) : Math.Max(effect.m_effectParam, -current);
            CombatPipPayment.SetSchoolPips(pips, index, (byte) (current + change));
        }
    }

    private static void ApplyModifyPowerPipsEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        // Adds or removes power pips (signed m_effectParam). Skipped while pips are suspended; gains clamp
        // to the remaining pip capacity and losses clamp at zero.
        if (effect.m_effectParam == 0) {
            return;
        }

        foreach (var target in targets) {
            if (!target.IsAlive || target.CombatParticipant.m_PipsSuspended) {
                continue;
            }

            var pipCount = target.CombatParticipant.m_pipCount;
            var capacity = CombatDuelSubCircle.MAX_PIP_COUNT - pipCount.m_genericPips - pipCount.m_powerPips;
            var change = Math.Min(effect.m_effectParam, capacity);
            pipCount.m_powerPips = (byte) Math.Max(pipCount.m_powerPips + change, 0);
        }
    }

    private static float ApplyKillCreatureEffect(SpellEffect effect, CombatDuelSubCircle[] targets) {
        // Kills the effect's targets outright; the round cleanup sends MSG_COMBATDEATH for the corpse.
        // kKillCreature only kills the named creature: m_effectParam is the template id to match.
        foreach (var target in targets) {
            if (target is null || target.ParticipantObject is null || !target.IsAlive) {
                continue;
            }

            if (effect.m_effectType == kSpellEffects.kKillCreature
                && target.ParticipantObject.m_templateID.Full != (ulong) effect.m_effectParam) {
                continue;
            }

            target.DamageParticipant(target.ParticipantGameStats.m_currentHitpoints);
        }

        return 0.0f;
    }

    private static void ApplySummonCreature(SpellEffect effect, CombatDuelSubCircle caster) {
        // m_effectParam is the creature template id to spawn.
        if (effect.m_effectParam <= 0 || caster?._duelActor is null) {
            return;
        }

        caster._duelActor.SummonMinion((uint) effect.m_effectParam, caster);
    }

    private static float ApplyStunEffect(SpellEffect effect,
                                         CombatDuelSubCircle caster,
                                         CombatDuelSubCircle[] targets,
                                         CombatEffectContext context) {
        var stunResistRoll = context.StunResistRoll;
        var cinematicName = SpellFactory.GetBaseSpellName(context.SpellTemplateId);
        var cinematicTime = 0.0f;

        foreach (var target in targets) {
            if (!target.IsAlive) {
                continue;
            }

            var resist = (int) (target.ParticipantGameStats.m_stunResistancePercent * 100);
            var spellBlock = target._hangingEffects.FirstOrDefault(x => x.m_effectType == kSpellEffects.kStunBlock);
            if (spellBlock is not null) {
                target._hangingEffects.Remove(spellBlock);
                cinematicTime += CombatHangingEffects.ActivateTime;
                LogStunAttempt(caster, target, stunResistRoll, resist, "blocked");

                continue;
            }

            if (resist >= stunResistRoll) {
                cinematicTime += SpellCinematics.GetStunResistedTime(cinematicName);
                LogStunAttempt(caster, target, stunResistRoll, resist, "resisted");

                continue;
            }

            if (!target.TryStun(Math.Max(1, effect.m_effectParam))) {
                cinematicTime += SpellCinematics.GetStunImmuneTime(cinematicName);
                LogStunAttempt(caster, target, stunResistRoll, resist, "immune");

                continue;
            }

            var blockCount = GetStunBlockCount(caster, target);
            for (var i = 0; i < blockCount; i++) {
                target._hangingEffects.Add(CreateStunBlock(context.SpellTemplateId));
            }

            LogStunAttempt(caster, target, stunResistRoll, resist,
                $"stunned {target.CombatParticipant.m_stunned}, blocks given {blockCount}");
        }

        return cinematicTime;
    }

    private static void ApplyMindControlEffect(SpellEffect effect, CombatDuelSubCircle caster, CombatDuelSubCircle[] targets) {
        foreach (var target in targets) {
            if (!target.IsAlive) {
                continue;
            }

            var controlled = target.TryMindControl(Math.Max(1, effect.m_effectParam), caster.CurrentTeam);
            Logger.Debug("Duel {0} | Slot {1} | Mind control {2} turns | Team {3} | {4}",
                Logger.Args(caster._duelActor.Duel.m_duelID.Full, target.SlotIndex, effect.m_effectParam,
                    target.CombatParticipant.m_teamID, controlled ? "controlled" : "failed"));
        }
    }

    private static int GetStunBlockCount(CombatDuelSubCircle caster, CombatDuelSubCircle target) {
        if (caster._duelActor.Duel.m_bBattleground) {
            return 0;
        }

        if (target._wizard is null) {
            return 1;
        }

        var teamPlayers = caster._duelActor.ActiveSubCircles
            .Count(x => x._wizard is not null && x.CurrentTeam == caster.CurrentTeam);

        return Math.Max(1, teamPlayers);
    }

    private static SpellEffect CreateStunBlock(uint spellTemplateId) {
        return new SpellEffect {
            m_effectType = kSpellEffects.kStunBlock,
            m_disposition = kHangingDisposition.kBeneficial,
            m_spellTemplateID = spellTemplateId,
        };
    }

    private static float ApplyStunBlockEffect(SpellEffect effect, CombatDuelSubCircle[] targets, CombatEffectContext context) {
        var blockCount = Math.Max(1, effect.m_effectParam);

        foreach (var target in targets) {
            for (var i = 0; i < blockCount; i++) {
                target._hangingEffects.Add(CreateStunBlock(context.SpellTemplateId));
            }
        }

        return targets.Count(x => x.IsAlive) * blockCount * CombatHangingEffects.AddTime(effect, context);
    }

    private static void LogStunAttempt(CombatDuelSubCircle caster,
                                       CombatDuelSubCircle target,
                                       int roll,
                                       int resist,
                                       string result) {
        Logger.Debug("Duel {0} | Slot {1} | Stun roll {2} | Resist {3} | {4}",
            Logger.Args(caster._duelActor.Duel.m_duelID.Full, target.SlotIndex, roll, resist, result));
    }

    private static float ApplyGlobalEffect(SpellEffect spellEffect, Duel duel, CombatEffectContext context) {
        // As the client's resolver: one global slot holding the effect as cast (a wrapper stays whole, its children read as
        // the global's); a new global replaces the one in play, which is reported removed. The client reads a global's
        // m_numRounds only to grow it by m_paramPerRound each round, which no spell's global has, so the rounds some carry
        // (the Spider spells' 3) do nothing.
        var replacesGlobal = duel.m_duelModifier.m_battlefieldEffects.Count > 0;
        duel.m_duelModifier.m_battlefieldEffects.Clear();
        duel.m_duelModifier.m_battlefieldEffects.Add(spellEffect);

        return SpellCinematics.GetGlobalEffectTime(SpellFactory.GetBaseSpellName(context.SpellTemplateId), replacesGlobal);
    }

    /// <summary>
    /// The caster's heal charms on a heal, as the client's: a percent charm scales it (CombatCharms.ScaleByPercent), a flat
    /// charm adds its amount (in single precision, truncated, within +-1,000,000).
    /// </summary>
    internal static int ApplyHealingCharms(SpellEffect[] charms, SpellEffect effect, int heal) {
        foreach (var charm in charms) {
            if (CombatDamageModifiers.IsOutgoingModifier(charm.m_effectType) || !CombatCharms.Applies(charm, effect)) {
                continue;
            }

            heal = charm.m_effectType == kSpellEffects.kModifyOutgoingHealFlat
                ? Math.Clamp((int) (Math.Clamp(heal, -1_000_000, 1_000_000) + (float) charm.m_effectParam), -1_000_000, 1_000_000)
                : CombatCharms.ScaleByPercent(heal, charm.m_effectParam / 100.0f);
        }

        return heal;
    }

    private static int DoDamageToTarget(CombatDuelSubCircle target, int damage, string damageType, int armorPiercing = 0,
                                        float critMultiplier = 1) {
        // The target's resist, then a landed critical, last of the hit's passes as in the client (ProcessCriticalHitEffect).
        var reducedDamage = ApplyTargetResist(target, damageType, damage, armorPiercing);
        reducedDamage = CombatCriticals.ApplyToDamage(target, reducedDamage, critMultiplier);

        target.DamageParticipant(reducedDamage);

        return reducedDamage;
    }

    /// <summary>
    /// The target's resist on a hit, through the duel's curve (CombatStatCurve), its armor piercing first.
    /// </summary>
    internal static int ApplyTargetResist(CombatDuelSubCircle target, string damageType, int damage, int armorPiercing) {
        var multiplier = CombatStatCurve.ResistMultiplier(target._duelActor.Duel, GetPercentDamageReduction(target, damageType),
            armorPiercing);

        return CombatStatCurve.ApplyResist(damage, multiplier, GetFlatDamageReduction(target, damageType));
    }

    /// <summary>
    /// A heal's target-side passes, as the client's: the target's heal wards (CombatWards.ApplyIncomingHealWards), its
    /// incoming heal bonus for the heal's school and all schools, then a landed critical.
    /// </summary>
    private static int DoHealToTarget(CombatDuelSubCircle target, int heal, string school = "All", float critMultiplier = 1) {
        heal = CombatWards.ApplyIncomingHealWards(target, heal, school);
        heal = CombatCharms.ScaleByPercent(heal, GetPercentIncomingHealIncrease(target, school));
        heal = CombatCriticals.Apply(heal, critMultiplier);

        target.HealParticipant(heal);

        return heal;
    }

    private static int ApplyCasterDamageStats(CombatDuelSubCircle caster, string damageType, int damage) {
        var multiplier = CombatStatCurve.DamageMultiplier(caster._duelActor.Duel, GetPercentDamageIncrease(caster, damageType));

        return CombatStatCurve.ApplyDamageStats(damage, multiplier, GetFlatDamageIncrease(caster, damageType));
    }

    private static float GetFlatDamageIncrease(CombatDuelSubCircle caster, string damageType) {
        var damageFlatIncrease = caster.GetStatBySchool(caster.ParticipantGameStats.m_dmgBonusFlat, damageType);

        return damageFlatIncrease + caster.ParticipantGameStats.m_dmgBonusFlatAll;
    }

    private static float GetPercentDamageIncrease(CombatDuelSubCircle caster, string damageType) {
        var damagePercentIncrease = caster.GetStatBySchool(caster.ParticipantGameStats.m_dmgBonusPercent, damageType);
        damagePercentIncrease += caster.ParticipantGameStats.m_dmgBonusPercentAll;

        return damagePercentIncrease;
    }

    private static float GetFlatDamageReduction(CombatDuelSubCircle target, string damageType) {
        var damageReductionFlat = target.GetStatBySchool(target.ParticipantGameStats.m_dmgReduceFlat, damageType);

        return damageReductionFlat + target.ParticipantGameStats.m_dmgReduceFlatAll;
    }

    private static float GetPercentDamageReduction(CombatDuelSubCircle target, string damageType) {
        var damageReductionPercent = target.GetStatBySchool(target.ParticipantGameStats.m_dmgReducePercent, damageType);

        return damageReductionPercent + target.ParticipantGameStats.m_dmgReducePercentAll;
    }

    private static float GetPercentOutgoingHealIncrease(CombatDuelSubCircle caster, string school)
        => caster.GetStatBySchool(caster.ParticipantGameStats.m_healBonusPercent, school) + caster.ParticipantGameStats.m_healBonusPercentAll;

    private static float GetPercentIncomingHealIncrease(CombatDuelSubCircle target, string school)
        => target.GetStatBySchool(target.ParticipantGameStats.m_healIncBonusPercent, school)
         + target.ParticipantGameStats.m_healIncBonusPercentAll;

    internal static IEnumerable<SpellEffect> GetCurrentGlobalEffects(Duel duel) {
        foreach (var effect in duel.m_duelModifier.m_battlefieldEffects) {
            var children = effect switch {
                RandomSpellEffect random => random.m_effectList,
                VariableSpellEffect variable => variable.m_effectList,
                EffectListSpellEffect list => list.m_effectList,
                _ => null,
            };

            if (children is not { Count: > 0 }) {
                yield return effect;

                continue;
            }

            foreach (var child in children) {
                yield return child;
            }
        }
    }

    /// <summary>
    /// The global effects on a hit, as the client plays them: each outgoing damage global of the hit's school or of all
    /// schools, in turn, as a charm (CombatCharms.ScaleByPercent), after the caster's gear.
    /// </summary>
    private static int ApplyGlobalDamage(Duel duel, string damageType, int damage) {
        foreach (var global in GetCurrentGlobalEffects(duel).Where(x => x.m_effectType == kSpellEffects.kModifyOutgoingDamage
                                                                    && (x.m_sDamageType == damageType || x.m_sDamageType == "All"))) {
            damage = CombatCharms.ScaleByPercent(damage, global.m_effectParam / 100.0f);
        }

        return damage;
    }

}
