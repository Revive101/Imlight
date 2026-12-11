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
 * COMBAT ENCHANTMENTS
 * ========================================================================
 *
 * PURPOSE:
 * Plays what an enchantment card does to the card it enchants. The card itself
 * carries its accuracy, rank and cloak, so those change when it is enchanted
 * (the client shows them in the hand); the rest changes the card's effects,
 * which are copied and changed when it is cast.
 *
 * USAGE EXAMPLE:
 * CombatEnchantments.EnchantCard(card, enchantmentTemplate);  // when a card is enchanted
 * var template = CombatEnchantments.Enchanted(template, card); // the template a cast resolves
 *
 * NOTE:
 * Every enchantment's effects target the card (kSpell). A Monstrology Extract
 * card is one: its kModifyCardDamage plays here like any damage enchantment,
 * and its kCollectEssence is MonstrologyExtraction's, which reads the card's
 * m_enchantment when the cast hits.
 *
 * TODO:
 * - Which blades or traps a blade or trap bonus covers is the client's matcher's (a jump table not read through); the
 *   ones of the bonus's own kind are taken here.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// Applies enchantment cards to the cards they enchant.
/// </summary>
internal static class CombatEnchantments {

    private static readonly MethodInfo s_memberwiseClone =
        typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    // The damage effects a damage enchantment adds to.
    private static readonly HashSet<kSpellEffects> s_damageTypes = [
        kSpellEffects.kDamage, kSpellEffects.kDamageNoCrit, kSpellEffects.kDamageOverTime, kSpellEffects.kStealHealth,
        kSpellEffects.kDeferredDamage, kSpellEffects.kDivideDamage,
    ];

    // The heal effects a heal enchantment adds to.
    private static readonly HashSet<kSpellEffects> s_healTypes = [kSpellEffects.kHeal, kSpellEffects.kHealOverTime];

    /// <summary>
    /// Changes what the card itself carries: its accuracy, its rank and whether it is cloaked.
    /// </summary>
    /// <param name="card">The card enchanted.</param>
    /// <param name="enchantment">The enchantment card's template.</param>
    internal static void EnchantCard(Spell card, SpellTemplate enchantment) {
        foreach (var effect in enchantment?.m_effects ?? []) {
            switch (effect?.m_effectType) {
                case kSpellEffects.kModifyCardAccuracy:
                    card.m_accuracy = (byte) Math.Clamp(card.m_accuracy + effect.m_effectParam, 0, byte.MaxValue);

                    break;
                case kSpellEffects.kModifyCardRank:
                    card.m_pipCost.m_spellRank = (byte) Math.Clamp(card.m_pipCost.m_spellRank + effect.m_effectParam, 0, byte.MaxValue);

                    break;
                case kSpellEffects.kModifyCardCloak:
                    card.m_cloaked = true;

                    break;
            }
        }
    }

    /// <summary>
    /// The template a cast of the card resolves: the card's own, or for an enchanted card a copy whose effects carry the
    /// enchantment.
    /// </summary>
    /// <param name="template">The card's template.</param>
    /// <param name="card">The card cast.</param>
    /// <returns>The template to resolve.</returns>
    internal static SpellTemplate Enchanted(SpellTemplate template, Spell card) {
        if (template is null || card is null || card.m_enchantment == 0
                || CoreObjectFactory.GetCoreTemplate(card.m_enchantment) is not SpellTemplate enchantment) {
            return template;
        }

        var changes = (enchantment.m_effects ?? []).Where(x => x is not null).ToList();
        var copy = (SpellTemplate) s_memberwiseClone.Invoke(template, null)!;
        copy.m_effects = [.. (template.m_effects ?? []).Select(x => x is null ? null : CopyEffect(x))];

        foreach (var change in changes) {
            Apply(change, copy.m_effects, card);
        }

        foreach (var effect in Walk(copy.m_effects)) {
            effect.m_enchantmentSpellTemplateID = card.m_enchantment;
        }

        return copy;
    }

    // As the client's enchantment handlers do (the registry its CombatResolver builds, one handler per kModifyCard type):
    // a damage or heal bonus is split evenly over the card's effects of those types, a wrapper (random, variable,
    // conditional list) counting once; a blade or trap bonus over the blades or traps it modifies, an absorb's pool scaled
    // by it as a percent; armor piercing is added to each damage effect, protection set on each effect it covers.
    private static void Apply(SpellEffect change, List<SpellEffect> effects, Spell card) {
        var param = change.m_effectParam;

        switch (change.m_effectType) {
            case kSpellEffects.kModifyCardDamage:
                Split(effects, s_damageTypes, param);

                break;
            case kSpellEffects.kModifyCardDamagebyRank:
                // Solar Surge: per pip of the card's rank (the field the client reads, else the param), capped at m_numRounds.
                int rank = card.m_pipCost.m_spellRank;
                var perPip = change.m_chancePerTarget != 0 ? change.m_chancePerTarget : param;
                var byRank = rank > 0 ? rank * perPip : param;
                Split(effects, s_damageTypes, change.m_numRounds > 0 ? Math.Min(byRank, change.m_numRounds) : byRank);

                break;
            case kSpellEffects.kModifyCardHeal:
                Split(effects, s_healTypes, param);

                break;
            case kSpellEffects.kModifyCardArmorPiercing:
                foreach (var effect in Walk(effects).Where(x => s_damageTypes.Contains(x.m_effectType))) {
                    effect.m_armorPiercingParam += param;
                }

                break;
            case kSpellEffects.kModifyCardOutgoingDamage:
                SplitOver([.. Walk(effects).Where(x => x.m_effectType == kSpellEffects.kModifyOutgoingDamage && x.m_effectParam > 0)], param);

                break;
            case kSpellEffects.kModifyCardIncomingDamage:
                // Potent Trap (+10) strengthens traps, Potent Ward (-10) shields.
                SplitOver([.. Walk(effects).Where(x => x.m_effectType is kSpellEffects.kModifyIncomingDamage or kSpellEffects.kAbsorbDamage
                                                    && (x.m_effectType == kSpellEffects.kAbsorbDamage || Math.Sign(x.m_effectParam) == Math.Sign(param)))],
                    param);

                break;
            case kSpellEffects.kModifyCardCloak:
                foreach (var effect in Walk(effects).Where(x => CombatHangingEffects.IsCharm(x) || CombatHangingEffects.IsWard(x))) {
                    effect.m_cloaked = true;
                }

                break;
            case kSpellEffects.kProtectCardBeneficial:
            case kSpellEffects.kProtectCardHarmful:
                var harmful = change.m_effectType == kSpellEffects.kProtectCardHarmful;
                foreach (var effect in Walk(effects).Where(x => CombatHangingEffects.IsHarmful(x) == harmful)) {
                    effect.m_protected = true;
                }

                break;
        }
    }

    // Splits an amount over the effects of the types: the count is, per type, the top-level effects that are of it or (a
    // wrapper) hold one; each effect of the types, at any depth, gains the share.
    private static void Split(List<SpellEffect> effects, HashSet<kSpellEffects> types, int amount) {
        var count = types.Sum(type => effects.Count(x => x is not null && Walk([x]).Any(e => e.m_effectType == type)));
        var share = (int) (amount / (float) Math.Max(count, 1));

        foreach (var effect in Walk(effects).Where(x => types.Contains(x.m_effectType))) {
            effect.m_effectParam += share;
        }
    }

    // Splits an amount over the given effects; an absorb's pool is scaled by the share as a percent instead.
    private static void SplitOver(List<SpellEffect> effects, int amount) {
        var share = amount / (float) Math.Max(effects.Count, 1);

        foreach (var effect in effects) {
            effect.m_effectParam = effect.m_effectType is kSpellEffects.kAbsorbDamage or kSpellEffects.kAbsorbHeal
                ? (int) (effect.m_effectParam * (1 + share / 100f))
                : effect.m_effectParam + (int) share;
        }
    }

    /// <summary>
    /// Every effect of a list, nested ones too.
    /// </summary>
    internal static IEnumerable<SpellEffect> Walk(IEnumerable<SpellEffect> effects) {
        foreach (var effect in effects ?? []) {
            if (effect is null) {
                continue;
            }

            yield return effect;

            foreach (var child in Walk(Children(effect))) {
                yield return child;
            }
        }
    }

    private static IEnumerable<SpellEffect> Children(SpellEffect effect) => effect switch {
        TargetCountSpellEffect counted => counted.m_effectLists?.Cast<SpellEffect>() ?? [],
        EffectListSpellEffect list => list.m_effectList ?? [],
        RandomSpellEffect random => random.m_effectList ?? [],
        VariableSpellEffect variable => variable.m_effectList ?? [],
        ConditionalSpellEffect conditional => conditional.m_elements?.Where(x => x is not null).Select(x => x.m_pEffect) ?? [],
        _ => [],
    };

    /// <summary>
    /// A copy of an effect and everything it holds, so changing the copy leaves the template alone.
    /// </summary>
    internal static SpellEffect CopyEffect(SpellEffect effect) => (SpellEffect) CopyDeep(effect);

    private static object CopyDeep(object source) {
        var copy = s_memberwiseClone.Invoke(source, null)!;

        foreach (var property in copy.GetType().GetProperties(BindingFlags.Instance | BindingFlags.Public)) {
            if (!property.CanRead || !property.CanWrite || property.GetIndexParameters().Length > 0) {
                continue;
            }

            var value = property.GetValue(copy);
            if (value is SpellEffect or ConditionalSpellElement) {
                property.SetValue(copy, CopyDeep(value));
            }
            else if (value is IList list && property.PropertyType.IsGenericType
                     && property.PropertyType.GetGenericArguments()[0] is var item
                     && (typeof(SpellEffect).IsAssignableFrom(item) || item == typeof(ConditionalSpellElement))) {
                var copied = (IList) Activator.CreateInstance(property.PropertyType)!;
                foreach (var x in list) {
                    copied.Add(x is null ? null : CopyDeep(x));
                }

                property.SetValue(copy, copied);
            }
        }

        return copy;
    }

}
