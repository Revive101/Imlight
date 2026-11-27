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
 */

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.MessageLayer.Generated;
using Imlight.Common;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;
using Imlight.CoreLib.WizardData.Models.World;

namespace Imlight.CoreLib.Game.Spells;

/// <summary>
/// The outcome of <see cref="SpellTeacher.TryTeach"/>.
/// </summary>
internal enum SpellTeachResult {
    Learned,
    AlreadyKnown,
    Failed,
}

/// <summary>
/// Teaches a spell to a wizard and informs the game client. Shared by the ResLearnSpell
/// result handler and the loot granter so both use the same learn path.
/// </summary>
internal static class SpellTeacher {

    /// <summary>
    /// Teaches the spell with the given template ID to the wizard and pushes it to the client's spellbook.
    /// </summary>
    /// <param name="playerActor">The player's SessionActor, which routes the message.</param>
    /// <param name="wizard">The wizard to teach.</param>
    /// <param name="spellTemplateId">The spell template ID.</param>
    /// <returns>Learned, AlreadyKnown (nothing changed), or Failed (no spell for that template).</returns>
    internal static SpellTeachResult TryTeach(IActorRef playerActor, Wizard wizard, uint spellTemplateId) {
        var spell = SpellFactory.GetSpell(spellTemplateId);
        if (spell is null) {
            Logger.Error("Could not resolve a spell for template ID {0}.",
                Logger.Args(spellTemplateId));

            return SpellTeachResult.Failed;
        }

        if (wizard.SpellbookBehavior.HasSpell(spell.m_templateID)) {
            // Already known; teaching is idempotent.
            return SpellTeachResult.AlreadyKnown;
        }

        if (!wizard.LearnSpell(spell)) {
            return SpellTeachResult.AlreadyKnown;
        }

        // The attach payload with the spellbook was already sent, so push the new spell to the client.
        playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_ADDSPELLTOBOOK {
            SpellID = (int) spellTemplateId,
        });

        // A badge for knowing spells ("Learn all the Balance spells up to Level 50") may be earned now.
        playerActor.Tell(new CHARACTER_103_PROTOCOL.MSG_BADGEEVENT { Kind = BadgeEventKind.Recheck });

        return SpellTeachResult.Learned;
    }

    /// <summary>
    /// True for a spell trained for gold (its template's m_baseCost), not training points, at a rank its trainer entry's
    /// Level gives: a cantrip (cantrip rank), a Monstrology Extract spell (Monstrology rank) or a garden spell (gardening
    /// rank). Their trainers are the client's MonsterMagicTrainingService (a gardening vendor's: GardenTrainingService),
    /// whose window prices in gold.
    /// </summary>
    internal static bool IsTrainedForGold(SpellTemplate spell)
        => spell is CantripsSpellTemplate or GardenSpellTemplate || Monstrology.MonstrologyProgress.IsExtractSpell(spell);

    /// <summary>
    /// True when the wizard can pay for a spell trained for gold, has the rank its trainer entry's Level gives (a garden
    /// spell's: the gardening rank) and knows the spell the entry requires, if any. The trainer window and the purchase
    /// both ask this.
    /// </summary>
    internal static bool MeetsGoldTerms(Wizard wizard, NPCSpellEntry entry, SpellTemplate spell) {
        if (entry.RequiredSpellID != 0 && !wizard.SpellbookBehavior.HasSpell((uint) entry.RequiredSpellID)) {
            return false;
        }

        int rank = spell switch {
            CantripsSpellTemplate => wizard.GameStats.m_cantripLevel,
            GardenSpellTemplate => wizard.GameStats.m_gardeningLevel,
            _ => wizard.GameStats.m_monsterMagicLevel,
        };

        return rank >= entry.Level && wizard.GameStats.m_currentGold >= spell.m_baseCost;
    }

    /// <summary>
    /// Shows the client's loot window listing spells just learned ("You learned: ..." in the chat), for spells taught
    /// outside a quest's rewards: those a quest teaches as it is accepted.
    /// </summary>
    internal static void AnnounceLearned(IActorRef playerActor, Wizard wizard, IEnumerable<uint> spellTemplateIds) {
        var lootList = DropTableConverter.CreateEmpty();
        lootList.m_loot = [.. spellTemplateIds.Select(LootInfo)];
        if (!new ObjectSerializer(Versionable: false).Serialize(lootList, 4, out var serialized)) {
            Logger.Error("Failed to serialize the learned-spells loot list.");

            return;
        }

        playerActor.Tell(new WIZARD_12_PROTOCOL.MSG_LOOT {
            GlobalID = wizard.GameObjectID,
            LootList = serialized,
        });
    }

    /// <summary>
    /// A loot entry for a learned spell, named: the client's "You learned: $REWARD_NAME$" (Chat_RewardNewSpellMessage)
    /// and the loot window take the name from it, and show nothing without one.
    /// </summary>
    internal static AddSpellLootInfo LootInfo(uint spellTemplateId) {
        var template = CoreObjectFactory.GetCoreTemplate(spellTemplateId) as SpellTemplate;

        return new AddSpellLootInfo {
            m_lootType = LOOT_TYPE.LOOT_TYPE_ADD_SPELL,
            m_spellID = spellTemplateId,
            m_spellName = template?.m_displayName.ToString() ?? string.Empty,
            m_internalName = template?.m_name.ToString() ?? string.Empty,
        };
    }

}
