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
 * COMBAT CREATURE DECK
 * ========================================================================
 * 
 * PURPOSE:
 * Manages spelldecks for combat-enabled creature entities, initializing 
 * their spellbooks from both client spell names and SpiralDB deck data.
 * 
 * USAGE EXAMPLE:
 * var deckComponent = new CombatCreatureDeckComponent(zoneEntity);
 * var availableSpells = deckComponent.Spells;
 * 
 * NOTE:
 * Requires prior initialization of CoreObjectFactory and SpellFactory.
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 12/08/2026
 */

using System.Collections.Generic;
using System.Linq;
using Imcodec.IO;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.World;

namespace Imlight.CoreLib.Game.Zone.Components;

internal sealed class CombatCreatureDeckComponent : ZoneEntityComponent, IComponentFactory {

    public List<SpellData> Spells { get; } = [];

    public static bool ShouldAttachToEntity(CoreTemplate template)
        => template is GameObjectTemplate gameObjectTemplate
        && gameObjectTemplate.m_behaviors.Any(x => x is NPCBehaviorTemplate)
        && gameObjectTemplate.m_behaviors.Any(x => x is DuelistBehaviorTemplate);

    // ctor
    public CombatCreatureDeckComponent(ZoneEntity entity) : base(entity) {
        foreach (var spellId in SpellIdsOf(entity.Template)) {
            AddSpell(spellId);
        }

        // A creature with an empty deck (no usable client names and no SpiralDB deck) falls
        // back to the default spellbook so it can cast instead of passing every round.
        if (Spells.Count == 0) {
            Logger.Warning(
                "{0} {1} has no usable spells from its client deck or SpiralDB deck, falling back to the default spellbook.",
                Logger.Args(nameof(ZoneEntity), entity.ActiveGameObject.m_debugName)
            );
            AddSpellbookSpells(CreatureSpellbookCollection.GetDefaultCreatureSpellbook());
        }
    }

    /// <summary>
    /// The spells a creature template's deck holds: the client's spell names (MobDeckBehavior) and the SpiralDB spellbook
    /// its deck behavior names, from the template or its equipment. Either source may be missing; unknown spells are left
    /// out. A polymorph's form takes its deck from here too.
    /// </summary>
    internal static List<uint> SpellIdsOf(CoreTemplate template) {
        // Combine equipment item behaviors with the template's own behaviors: both may hold the deck.
        var ownBehaviors = template?.m_behaviors ?? [];
        var allBehaviors = ownBehaviors.Concat(ownBehaviors
            .OfType<EquipmentBehaviorTemplate>()
            .SelectMany(x => x.m_itemList ?? [])
            .Select(x => CoreObjectFactory.GetCoreTemplate(x))
            .Where(x => x != null)
            .SelectMany(x => x.m_behaviors ?? [])).ToList();

        var ids = new List<uint>();

        // MobDeckBehaviorTemplate stores spell names directly; unknown names are skipped (SpellFactory logs the miss).
        foreach (var spellName in allBehaviors.OfType<MobDeckBehaviorTemplate>().SelectMany(x => x.m_spellList ?? [])) {
            if (spellName.ToString().Length > 0 && SpellFactory.GetSpell(spellName.ToString()) is { } spell) {
                ids.Add(spell.m_templateID);
            }
        }

        // DeckBehaviorTemplate stores a deck name that maps to a SpiralDB spellbook.
        var deckBehavior = allBehaviors.OfType<DeckBehaviorTemplate>().FirstOrDefault();
        if (deckBehavior is not null && !string.IsNullOrEmpty(deckBehavior.m_defaultDeck)
            && CreatureSpellbookCollection.GetCreatureSpellbook(deckBehavior.m_defaultDeck) is { } spellbook) {
            ids.AddRange(spellbook.SpellTemplateIds);
        }

        return [.. ids.Distinct()];
    }

    private void AddSpellbookSpells(CreatureSpellbook spellbook) {
        foreach (var spellId in spellbook.SpellTemplateIds) {
            AddSpell(spellId);
        }
    }

    private void AddSpell(uint spellId) {
        // Both sources may list the same spell; creatures carry one entry per spell.
        if (Spells.Any(x => x.m_templateID == spellId)) {
            return;
        }

        // Unknown spell ids are skipped; SpellFactory logs the miss.
        if (SpellFactory.GetSpell(spellId) is null) {
            return;
        }

        // Creatures have infinite spells in their spellbook.
        Spells.Add(new SpellData {
            m_templateID = spellId,
            m_quantity = 9999,
        });
    }

}