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
 * COMBAT POLYMORPH
 * ========================================================================
 *
 * PURPOSE:
 * Plays polymorphs: a kPolymorph effect turns its target into a form for the effect's rounds of the target's turns
 * (-1: for good), and kUnPolymorph turns it back. The form is a client polymorph template (WizPolymorphTemplate),
 * whose mob template gives the form's school, health and deck; its transformation names the form's Natural Attack.
 *
 * USAGE EXAMPLE:
 * CombatPolymorph.Apply(effect, targets, context);   // kPolymorph, m_effectParam the polymorph template
 * CombatPolymorph.End(target);                        // kUnPolymorph, the end of its rounds, or leaving the duel
 *
 * NOTE:
 * The participant's own deck, school and health are kept aside while the form stands in for them and put back when it
 * ends, however the duel goes on: a participant leaving the duel polymorphed is turned back first, so a wizard never
 * keeps the form's health. A form that falls leaves its carrier defeated. The client plays the transformation from the
 * spell's action; the participant's polymorph fields are kept for it.
 *
 * The form's deck: a SpiralDB spellbook named "Polymorph <template ID>" (a deck written for the form, a spell listed
 * once for each copy, as a statue's 76 pass cards and one Break Free); else its mob's own spell names or SpiralDB deck;
 * else its Natural Attack alone.
 *
 * TODO:
 * - Most forms have no deck written; the client keeps polymorph decks only by name.
 * - The form's gear (a rematch form's universal resist hat) is not worn.
 * - A creature's AI keeps casting from its own spells while polymorphed.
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
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.WizardData;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// What a polymorph put aside: the participant's own deck, school and health; the round the form came in, and the form
/// (its polymorph template).
/// </summary>
internal sealed record PolymorphSaved(CombatDeck Deck, int School, int Health, int MaxHealth, int Round, uint Form);

/// <summary>
/// The participants' polymorphs.
/// </summary>
internal static class CombatPolymorph {

    // A creature's spells never run out; how many of the form's Natural Attack a deck of nothing else holds.
    private const uint CREATURE_SPELL_COUNT = 9999;
    private const uint NATURAL_ATTACK_COUNT = 30;

    /// <summary>
    /// Turns each living target into the polymorph template the effect names, turning it back from any form it had.
    /// </summary>
    internal static void Apply(SpellEffect effect, CombatDuelSubCircle[] targets, CombatEffectContext context) {
        if (CoreObjectFactory.GetCoreTemplate((uint) effect.m_effectParam) is not WizPolymorphTemplate form) {
            Logger.Warning("Polymorph {Template} (spell {Spell}) is no client polymorph template; skipped.",
                Logger.Args(effect.m_effectParam, context.SpellTemplateId));

            return;
        }

        var mob = CoreObjectFactory.GetCoreTemplate(form.m_mobTemplateID) as GameObjectTemplate;
        var npc = mob?.m_behaviors?.OfType<NPCBehaviorTemplate>().FirstOrDefault();
        foreach (var target in targets.Where(x => x.IsAlive && x.CombatParticipant is not null)) {
            End(target);

            var participant = target.CombatParticipant;
            var stats = target.ParticipantGameStats;
            var duel = target._duelActor.Duel;
            target.PolymorphSaved = new PolymorphSaved(target._combatDeck, participant.m_primaryMagicSchoolID,
                stats.m_currentHitpoints, stats.m_baseHitpoints, duel.m_roundNum, form.m_templateID);
            target._combatDeck = new CombatDeck(FormDeck(form, mob), [], CombatDuelSubCircle.PLAYER_HAND_SIZE);

            participant.m_savedPrimaryMagicSchoolID = participant.m_primaryMagicSchoolID;
            if (Enum.TryParse<MagicSchool>(npc?.m_schoolOfFocus.ToString(), true, out var school)) {
                participant.m_primaryMagicSchoolID = (int) school;
            }

            if (npc?.m_nStartingHealth > 0) {
                stats.m_baseHitpoints = npc.m_nStartingHealth;
                stats.m_currentHitpoints = npc.m_nStartingHealth;
            }

            participant.m_polymorphEffect = CombatHangingEffects.CopyForTarget(effect, context.SpellTemplateId);
            participant.m_polymorphSpellTemplateID = context.SpellTemplateId;
            participant.m_nPolymorphTurnLength = effect.m_numRounds;
            Logger.Debug("Duel {DuelId} | Slot {Slot} | Polymorphed into {Form} ({Rounds} rounds).",
                Logger.Args(duel.m_duelID.Full, target.SlotIndex, form.m_templateID, effect.m_numRounds));
        }
    }

    /// <summary>
    /// Turns the participant back from its form, if it has one: its own deck, school and health again (a fallen form
    /// leaves it defeated).
    /// </summary>
    internal static void End(CombatDuelSubCircle target) {
        if (target?.PolymorphSaved is not { } saved || target.CombatParticipant is not { } participant) {
            return;
        }

        var stats = target.ParticipantGameStats;
        var standing = target.IsAlive;
        target._combatDeck = saved.Deck;
        participant.m_primaryMagicSchoolID = saved.School;
        stats.m_baseHitpoints = saved.MaxHealth;
        stats.m_currentHitpoints = standing ? Math.Min(saved.Health, saved.MaxHealth) : 0;
        participant.m_polymorphEffect = null;
        participant.m_polymorphSpellTemplateID = 0;
        participant.m_nPolymorphTurnLength = 0;
        target.PolymorphSaved = null;
        Logger.Debug("Duel {DuelId} | Slot {Slot} | Polymorph ended.", Logger.Args(target._duelActor.Duel.m_duelID.Full, target.SlotIndex));
    }

    /// <summary>
    /// Counts a turn of the form down at the start of the carrier's turn and turns it back once its rounds are spent.
    /// </summary>
    internal static void TickTurn(CombatDuelSubCircle carrier) {
        if (carrier.PolymorphSaved is not { } saved || carrier.CombatParticipant is not { } participant
            || participant.m_nPolymorphTurnLength < 0 || saved.Round == carrier._duelActor.Duel.m_roundNum) {
            return;
        }

        if (participant.m_nPolymorphTurnLength <= 0) {
            End(carrier);

            return;
        }

        participant.m_nPolymorphTurnLength--;
    }

    /// <summary>
    /// The form's cards: the deck written for it (its copies counted); else its mob's deck, as a creature's deck is made;
    /// else the form's Natural Attack.
    /// </summary>
    private static List<CombatDeckSpellData> FormDeck(WizPolymorphTemplate form, GameObjectTemplate mob) {
        if (SpiralDB.GetCreatureSpellbook($"Polymorph {form.m_templateID}") is { SpellTemplateIds.Length: > 0 } written) {
            return [.. written.SpellTemplateIds.GroupBy(id => id)
                .Select(x => new CombatDeckSpellData { TemplateId = x.Key, Quantity = (uint) x.Count() })];
        }

        var ids = CombatCreatureDeckComponent.SpellIdsOf(mob);
        if (ids.Count > 0) {
            return [.. ids.Select(id => new CombatDeckSpellData { TemplateId = id, Quantity = CREATURE_SPELL_COUNT })];
        }

        var naturalAttack = form.m_effects?.OfType<TransformationEffectInfo>()
            .Select(x => x.m_sNaturalAttack.ToString()).FirstOrDefault(x => !string.IsNullOrEmpty(x));

        return naturalAttack is not null && SpellFactory.GetSpell(naturalAttack) is { } spell
            ? [new CombatDeckSpellData { TemplateId = spell.m_templateID, Quantity = NATURAL_ATTACK_COUNT }]
            : [];
    }

}
