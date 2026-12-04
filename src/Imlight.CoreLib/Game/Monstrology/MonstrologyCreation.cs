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
 * MONSTROLOGY CREATION
 * ========================================================================
 *
 * PURPOSE:
 * Creating from the tome (MSG_MONSTERMAGICREQUESTCREATE): a creature's Summon or Expel treasure card, or its House
 * Guest, for the Animus and gold its MobMonsterMagicBehaviorTemplate asks.
 *
 * USAGE EXAMPLE:
 * var result = MonstrologyCreation.Create(session, wizard, CreateKind.SummonCard, mobTemplateId);
 *
 * NOTE:
 * The client's tome page sends RequestType 1 for a Summon card, 2 for a House Guest and 3 for an Expel
 * card, with the creature's tome key as MobTemplate; the server answers with the same message, its RequestType the
 * result: 0 "Monstrology Creation Failed!", else the kind created ("A Summon Monster treasure card was created!"...).
 * The cards are the Monstrology treasure cards: a Summon card's kSummonCreature effect and an Expel card's kKillCreature
 * effect name the creature's template in m_effectParam. A cost of 0 Animus means the creature has none of that kind.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Bank;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Monstrology;

internal enum CreateKind {
    Failed = 0,
    SummonCard = 1,
    HouseGuest = 2,
    ExpelCard = 3,
}

internal static class MonstrologyCreation {

    private const string CARDS_FOLDER = "Spells/MonsterMagicTC/";

    // Each creature template's Summon and Expel cards, by the template their effect names.
    private static readonly Lazy<(Dictionary<uint, (uint Id, SpellTemplate Spell)> Summon,
                                  Dictionary<uint, (uint Id, SpellTemplate Spell)> Expel)> s_cards = new(() => {
        var summon = new Dictionary<uint, (uint, SpellTemplate)>();
        var expel = new Dictionary<uint, (uint, SpellTemplate)>();
        foreach (var (templateId, spell) in SpellFactory.TemplatesIn(CARDS_FOLDER)) {
            foreach (var effect in spell.m_effects ?? []) {
                var cards = effect?.m_effectType switch {
                    kSpellEffects.kSummonCreature => summon,
                    kSpellEffects.kKillCreature => expel,
                    _ => null,
                };
                if (cards is not null && effect.m_effectParam > 0) {
                    cards.TryAdd((uint) effect.m_effectParam, (templateId, spell));
                }
            }
        }

        Logger.Information("Monstrology: {0} Summon cards and {1} Expel cards.", Logger.Args(summon.Count, expel.Count));

        return (summon, expel);
    });

    /// <summary>
    /// Creates what the client asked for, if the wizard has the Animus and the gold: pays them, grants it, and tells
    /// the client (the tome, gold, the card or item, the result). The kind created, or Failed.
    /// </summary>
    internal static CreateKind Create(IActorRef session, Wizard wizard, CreateKind kind, uint creatureKey) {
        var result = TryCreate(session, wizard, kind, creatureKey, out var reason) ? kind : CreateKind.Failed;
        Logger.Information("{0} {1} {2} of creature {3}{4}.", Logger.Args(wizard.PlayerNameBehavior.GetWizardName(),
            result == CreateKind.Failed ? "could not create a" : "created a", kind, creatureKey,
            result == CreateKind.Failed ? $": {reason}" : ""));

        session.Tell(new WIZARD2_53_PROTOCOL.MSG_MONSTERMAGICREQUESTCREATE {
            GlobalID = wizard.GameObjectID,
            RequestType = (int) result,
            MobTemplate = creatureKey,
        });

        return result;
    }

    private static bool TryCreate(IActorRef session, Wizard wizard, CreateKind kind, uint creatureKey, out string reason) {
        if (!MonstrologyProgress.TryGetCreature(creatureKey, out var creature)) {
            reason = "not a Monstrology creature";
            return false;
        }

        var (animus, gold) = kind switch {
            CreateKind.SummonCard => ((int) creature.m_essencesPerSummonTC, (int) creature.m_goldPerSummonTC),
            CreateKind.ExpelCard => ((int) creature.m_essencesPerKillTC, (int) creature.m_goldPerKillTC),
            CreateKind.HouseGuest => ((int) creature.m_essencesPerHouseGuest, (int) creature.m_goldPerHouseGuest),
            _ => (0, 0),
        };
        if (animus <= 0) {
            reason = "the creature has none of that kind";
            return false;
        }

        var collected = wizard.MonsterTome?.GetValueOrDefault(creatureKey) ?? 0;
        if (collected < animus || wizard.GameStats.m_currentGold < gold) {
            reason = $"has {collected} of {animus} Animus and {wizard.GameStats.m_currentGold} of {gold} gold";
            return false;
        }

        if (!Grant(session, wizard, kind, creatureKey, creature, out reason)) {
            return false;
        }

        wizard.AddMonsterAnimus(creatureKey, -animus);
        session.Tell(MonsterTome.TomeMessage(wizard));
        LootGranter.UpdateWizardGold(session, wizard, -gold);

        return true;
    }

    private static bool Grant(IActorRef session, Wizard wizard, CreateKind kind, uint creatureKey,
                              MobMonsterMagicBehaviorTemplate creature, out string reason) {
        reason = null;
        if (kind == CreateKind.HouseGuest) {
            if (creature.m_houseGuestTemplateID == 0 || !wizard.TryCreateItem(creature.m_houseGuestTemplateID, out var guest)) {
                reason = $"no house guest item ({creature.m_houseGuestTemplateID})";
                return false;
            }

            var placement = ItemPlacement.Place(wizard, guest);
            ItemPlacement.Announce(session, wizard, guest, placement);

            if (placement == Placement.Lost) {
                reason = "no room for the house guest";
                return false;
            }

            return true;
        }

        var cards = kind == CreateKind.SummonCard ? s_cards.Value.Summon : s_cards.Value.Expel;
        if (!cards.TryGetValue(creatureKey, out var card)
                && (creature.m_alternateMobTemplateID == 0
                    || !cards.TryGetValue((uint) creature.m_alternateMobTemplateID, out card))) {
            reason = "no card names the creature";
            return false;
        }

        LootGranter.GrantTreasureCards(session, wizard, card.Spell, card.Id, 1);

        return true;
    }

}
