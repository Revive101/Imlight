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
 * MONSTROLOGY PROGRESS
 * ========================================================================
 *
 * PURPOSE:
 * A wizard's Monstrology rank and XP: XP gained, ranks risen (the rank badges with them), and the client told.
 *
 * USAGE EXAMPLE:
 * MonstrologyProgress.AddXp(session, wizard, 10);    MonstrologyProgress.RaiseRank(session, wizard, 1);
 *
 * NOTE:
 * XP is a running total (MonsterMagicLevels). A rank badge is "LevelNN-MonsterMagic" (one of the client's badge
 * templates), awarded for every rank reached. The Extract spells are the spells with a kCollectEssence effect. The
 * client announces a level-up when the rank MSG_UPDATEMONSTERMAGICXP sends differs from the one it had, so
 * MSG_MONSTERMAGICLEVELUP is not sent: with it, the client would show the level-up twice.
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
using Imcodec.Cryptography;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Monstrology;

internal static class MonstrologyProgress {

    /// <summary>
    /// The badge count event of Animus collected, toward the Animus badges (CollectEssence100 to 20000).
    /// </summary>
    internal const string ANIMUS_BADGE_EVENT = "CollectEssence";

    /// <summary>
    /// A creature's Monstrology entry: its mob template's MobMonsterMagicBehaviorTemplate (world, collection resistance,
    /// boss, the Animus and gold each creation costs, its house guest). False for a creature that cannot be collected.
    /// </summary>
    internal static bool TryGetCreature(uint templateId, out MobMonsterMagicBehaviorTemplate creature) {
        creature = (CoreObjectFactory.GetCoreTemplate(templateId) as GameObjectTemplate)?
            .m_behaviors?.OfType<MobMonsterMagicBehaviorTemplate>().FirstOrDefault();

        return creature is not null;
    }

    /// <summary>
    /// A creature's rank, as Monstrology ranks it: its NPCBehaviorTemplate's m_nLevel (1 when it has none).
    /// </summary>
    internal static int CreatureRank(GameObjectTemplate template)
        => template?.m_behaviors?.OfType<NPCBehaviorTemplate>().FirstOrDefault()?.m_nLevel ?? 1;

    /// <summary>
    /// True for an Extract (Animus) spell: one with a kCollectEssence effect.
    /// </summary>
    internal static bool IsExtractSpell(SpellTemplate spell)
        => spell?.m_effects?.Any(effect => effect.m_effectType == kSpellEffects.kCollectEssence) == true;

    /// <summary>
    /// Adds Monstrology XP, rising as many ranks as it reaches.
    /// </summary>
    internal static void AddXp(IActorRef session, Wizard wizard, int xp) {
        if (xp <= 0) {
            return;
        }

        int before = wizard.GameStats.m_monsterMagicLevel;
        var total = Math.Max(wizard.GameStats.m_monsterMagicXP, MonsterMagicLevels.XpToReach(before)) + xp;

        Set(session, wizard, (byte) MonsterMagicLevels.RankFor(total, before), total);
    }

    // Each rank's badge ID ("LevelNN-MonsterMagic"), by rank, once the ranks are loaded.
    private static readonly Lazy<uint[]> s_rankBadgeIds = new(() => [.. Enumerable.Range(0, MonsterMagicLevels.MaxRank + 1)
        .Select(rank => StringHash.Compute($"Level{rank:00}-MonsterMagic"))]);
    private static readonly Lazy<Dictionary<uint, byte>> s_badgeRanks = new(() => Enumerable.Range(1, MonsterMagicLevels.MaxRank)
        .ToDictionary(rank => s_rankBadgeIds.Value[rank], rank => (byte) rank));

    /// <summary>
    /// The rank a rank badge stands for: a wizard given one (by a quest's results) is that rank.
    /// </summary>
    internal static bool TryGetBadgeRank(uint badgeId, out byte rank) => s_badgeRanks.Value.TryGetValue(badgeId, out rank);

    /// <summary>
    /// Makes the wizard at least this rank (a rank badge given), with the XP that reaching it takes.
    /// </summary>
    internal static void RaiseRank(IActorRef session, Wizard wizard, byte rank) {
        if (wizard.GameStats.m_monsterMagicLevel >= rank) {
            return;
        }

        var reached = Math.Min(rank, (byte) MonsterMagicLevels.MaxRank);
        Set(session, wizard, reached, Math.Max(wizard.GameStats.m_monsterMagicXP, MonsterMagicLevels.XpToReach(reached)));
    }

    /// <summary>
    /// Sets the rank and the XP's running total outright, with the rank badges of every rank up to it. The client
    /// announces a new rank itself, from the XP update.
    /// </summary>
    internal static void Set(IActorRef session, Wizard wizard, byte rank, int xp) {
        wizard.UpdateMonsterMagic(rank, xp);
        SendState(session, wizard);

        var badgeIds = s_rankBadgeIds.Value;
        for (var reached = 1; reached <= Math.Min(rank, badgeIds.Length - 1); reached++) {
            session.Tell(new CHARACTER_103_PROTOCOL.MSG_BADGEEVENT {
                Kind = BadgeEventKind.Award,
                BadgeId = badgeIds[reached],
            });
        }
    }

    /// <summary>
    /// Tells the client the wizard's rank and XP (the backpack's Activities page).
    /// </summary>
    internal static void SendState(IActorRef session, Wizard wizard)
        => session.Tell(new WIZARD2_53_PROTOCOL.MSG_UPDATEMONSTERMAGICXP {
            GlobalID = wizard.GameObjectID,
            XP = wizard.GameStats.m_monsterMagicXP,
            Level = wizard.GameStats.m_monsterMagicLevel,
        });

}
