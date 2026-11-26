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
 * MONSTROLOGY EXTRACTION
 * ========================================================================
 *
 * PURPOSE:
 * Animus extraction in combat: a damage spell enchanted with an Extract card that hits a creature of the card's family
 * extracts its Animus, held by the caster's side of the duel until the duel is won.
 *
 * USAGE EXAMPLE:
 * MonstrologyExtraction.OnHit(caster, target, spell.m_enchantment, defeated: !target.IsAlive);
 *
 * NOTE:
 * An Extract card's family is its adjective "Collect_<X>": it extracts from creatures whose template has the adjective
 * <X> and a MobMonsterMagicBehaviorTemplate (Collect_Undead: the "Undead" mobs). A creature's rank is its
 * NPCBehaviorTemplate's m_nLevel. Retail's rules (the wiki): nothing more than 3 ranks below the creature, a chance
 * from 3 below (here 25%, 25% more for each rank closer); at its rank or above, 1 Animus for a hit, 1 more for a
 * defeating hit, and a small chance of a bonus one for the hit that grows with the wizard's rank, certain at 6 above.
 * XP stops at 6 above. XP per Animus follows Imlight's own curve (XpPerAnimus): at best 5 hits from rank 1 to 2, 3.5
 * more for each rank after, so each creature rank's Animus is worth what the Monstrology XP table asks of its rank
 * over that many hits. Kept only if the duel is won (CombatService). A creature is collected under
 * m_collectedAsTemplateID when it names one.
 *
 * TODO:
 * The chances are placeholders, and the XP curve Imlight's own: retail's numbers are not known. The collection
 * resistance (m_collectionResistance, 0 for the creatures seen) is not used.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.IO;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Types;
using Imlight.Common;
using Imlight.CoreLib.Game.Combat;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Monstrology;

internal static class MonstrologyExtraction {

    private const string FAMILY_ADJECTIVE_PREFIX = "Collect_";

    // A wizard up to this many ranks below the creature extracts with a chance BELOW_RANK_CHANCE_STEP lower for each
    // rank below (75%, 50%, 25%); further below, not at all.
    private const int MAX_RANKS_BELOW = 3;
    private const double BELOW_RANK_CHANCE_STEP = 0.25;

    // At this many ranks above the creature or more, the bonus Animus is certain (its chance grows from 1 in 7 at an
    // equal rank) and the wizard gains no Monstrology XP. XP is otherwise XpPerAnimus for each Animus.
    private const int MASTERED_RANKS_ABOVE = 6;

    private const uint ESSENCE_DATA_FLAGS = 4;

    // Imlight's XP curve, in the luckiest case (every hit a defeating one with the bonus Animus, on creatures of the
    // wizard's own rank): FIRST_RANK_HITS hits from rank 1 to 2, and HITS_PER_RANK more for each rank after.
    private const double FIRST_RANK_HITS = 5;
    private const double HITS_PER_RANK = 3.5;
    private const int BEST_HIT_ANIMUS = 3;

    /// <summary>
    /// The XP an Animus of a creature of this rank is worth: what a wizard of its rank needs for the next rank
    /// (the Monstrology XP table), over the Animus of the curve's hits for that rank. A fraction: a duel's XP is rounded
    /// once it is won.
    /// </summary>
    internal static double XpPerAnimus(int creatureRank) {
        var rank = Math.Clamp(creatureRank, 1, Math.Max(1, MonsterMagicLevels.MaxRank - 1));

        return MonsterMagicLevels.XpToNext(rank) / (BEST_HIT_ANIMUS * (FIRST_RANK_HITS + HITS_PER_RANK * (rank - 1)));
    }

    /// <summary>
    /// The client's CollectedEssenceTrackingList of Animus extracted: each creature's, and their total. The combat
    /// display ("Collected 2 Monster Animus", MSG_UPDATECOLLECTEDESSENCES) and the end of combat's chat lines
    /// (MSG_DISPLAYCOLLECTEDESSENCES) read it, serialized as the loot lists are.
    /// </summary>
    internal static ByteString EssenceData(ulong ownerGid, IReadOnlyDictionary<uint, int> animus) {
        var list = new CollectedEssenceTrackingList {
            m_essenceTrackingList = [.. animus.Select(entry => new CollectedEssenceTrackingData {
                m_ownerGID = (GID) ownerGid,
                m_essencesCollected = entry.Value,
                m_templateID = entry.Key,
            })],
            m_collectedEssenceCount = animus.Values.Sum(),
            m_failedToCollectReason = 0,
        };

        return new ObjectSerializer(Versionable: false).Serialize(list, ESSENCE_DATA_FLAGS, out var data) ? data : default;
    }

    /// <summary>
    /// Shows the circle's player the Animus extracted this round ("Collected 2 Monster Animus" under Draw). As on
    /// retail, the text is the last round's results only; the Monstrology icon's hover gives the total.
    /// </summary>
    internal static void SendCollected(CombatDuelSubCircle circle) {
        if (circle.RoundAnimus.Count == 0) {
            return;
        }

        circle.ParticipantActor?.Tell(new WIZARD2_53_PROTOCOL.MSG_UPDATECOLLECTEDESSENCES {
            EssenceData = EssenceData(circle.ParticipantObject.m_globalID, circle.RoundAnimus),
        }, ActorRefs.NoSender);
    }

    /// <summary>
    /// At a planning phase the next round counts from none. The client keeps the text the hits sent through this planning
    /// phase and clears it at the next one, so sending it again here would keep it a round too long.
    /// </summary>
    internal static void EndRound(CombatDuelSubCircle circle) => circle.RoundAnimus.Clear();

    /// <summary>
    /// The family an Extract card extracts from: its adjective "Collect_X" names X.
    /// </summary>
    internal static bool TryGetFamily(uint enchantmentTemplateId, out string family) {
        family = null;
        if (CoreObjectFactory.GetCoreTemplate(enchantmentTemplateId) is not SpellTemplate spell
                || !MonstrologyProgress.IsExtractSpell(spell)) {
            return false;
        }

        var adjective = spell.m_adjectives?.Select(a => (string) a)
            .FirstOrDefault(a => a?.StartsWith(FAMILY_ADJECTIVE_PREFIX, StringComparison.OrdinalIgnoreCase) == true);
        family = adjective?[FAMILY_ADJECTIVE_PREFIX.Length..];

        return !string.IsNullOrEmpty(family);
    }

    /// <summary>
    /// A damage spell enchanted with an Extract card hit a creature: its Animus (and the XP for it) is held by the
    /// caster until the duel is won.
    /// </summary>
    internal static void OnHit(CombatDuelSubCircle caster, CombatDuelSubCircle target, uint enchantmentTemplateId, bool defeated) {
        var wizard = caster._wizard;
        if (wizard is null || caster.IsSandboxed || target.OccupiedTeam != CombatTeam.Monster
                || !TryGetFamily(enchantmentTemplateId, out var family)) {
            return;
        }

        var templateId = (uint) target.ParticipantObject.m_templateID;
        if (CoreObjectFactory.GetCoreTemplate(templateId) is not GameObjectTemplate creatureTemplate
                || !MonstrologyProgress.TryGetCreature(templateId, out var creature)
                || creatureTemplate.m_adjectiveList?.Any(a => string.Equals((string) a, family, StringComparison.OrdinalIgnoreCase)) != true) {
            return;
        }

        int wizardRank = wizard.GameStats.m_monsterMagicLevel;
        var creatureRank = MonstrologyProgress.CreatureRank(creatureTemplate);
        var ranksAbove = wizardRank - creatureRank;
        if (ranksAbove < -MAX_RANKS_BELOW || (ranksAbove < 0 && Random.Shared.NextDouble() >= 1 + ranksAbove * BELOW_RANK_CHANCE_STEP)) {
            Logger.Debug("Slot {0} | Extraction from {1} (rank {2}) failed at Monstrology rank {3}",
                Logger.Args(caster.SlotIndex, templateId, creatureRank, wizardRank));

            return;
        }

        var animus = defeated ? 2 : 1;
        if (ranksAbove >= 0 && Random.Shared.NextDouble() < (ranksAbove + 1.0) / (MASTERED_RANKS_ABOVE + 1)) {
            animus++;
        }

        // A gradual climb. Against creatures of their own rank a rank takes, at best, 5 hits at rank 1
        // and 3.5 more for each rank after (37 at rank 10, 72 at 20, 89 at 25); typically about 8, 52, 101 and 125.
        // Creatures stop at rank 25, so ranks 26 to 30 are fought against those, and XP ends at 31 (6 above them).
        var xp = ranksAbove >= MASTERED_RANKS_ABOVE ? 0 : animus * XpPerAnimus(creatureRank);
        var key = creature.m_collectedAsTemplateID != 0 ? creature.m_collectedAsTemplateID : templateId;
        caster.ExtractedAnimus[key] = caster.ExtractedAnimus.GetValueOrDefault(key) + animus;
        caster.RoundAnimus[key] = caster.RoundAnimus.GetValueOrDefault(key) + animus;
        caster.ExtractedMonstrologyXp += xp;
        SendCollected(caster);

        Logger.Debug("Slot {0} | Extracted {1} Animus ({2:0.##} XP) from {3} (rank {4}) at Monstrology rank {5}{6}",
            Logger.Args(caster.SlotIndex, animus, xp, key, creatureRank, wizardRank, defeated ? ", defeated" : ""));
    }

}
