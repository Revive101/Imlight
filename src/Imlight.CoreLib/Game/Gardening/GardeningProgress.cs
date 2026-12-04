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
 * GARDENING PROGRESS
 * ========================================================================
 *
 * PURPOSE:
 * A wizard's gardening rank and XP: XP gained, ranks risen (the rank badges with them), and the client told.
 *
 * USAGE EXAMPLE:
 * GardeningProgress.AddXp(session, wizard, 300);
 *
 * NOTE:
 * XP is a running total (GardeningLevels). A rank badge is "LevelNNGardener" (SpiralDB's BadgeDefinitions). Whether the
 * client announces a new rank from MSG_UPDATEGARDENINGXP alone, as it does Monstrology's, or needs MSG_GARDENLEVELUP, is
 * not known yet: only the XP update is sent.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Linq;
using Akka.Actor;
using Imcodec.Cryptography;
using Imcodec.MessageLayer.Generated;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Gardening;

internal static class GardeningProgress {

    // Each rank's badge ID ("LevelNNGardener"), by rank, once the ranks are loaded.
    private static readonly Lazy<uint[]> s_rankBadgeIds = new(() => [.. Enumerable.Range(0, GardeningLevels.MaxRank + 1)
        .Select(rank => StringHash.Compute($"Level{rank:00}Gardener"))]);

    /// <summary>
    /// Adds gardening XP, rising as many ranks as it reaches.
    /// </summary>
    internal static void AddXp(IActorRef session, Wizard wizard, int xp) {
        if (xp <= 0) {
            return;
        }

        int before = wizard.GameStats.m_gardeningLevel;
        var total = Math.Max(wizard.GameStats.m_gardeningXP, GardeningLevels.XpToReach(before)) + xp;

        Set(session, wizard, (byte) GardeningLevels.RankFor(total, before), total);
    }

    /// <summary>
    /// Sets the rank and the XP's running total outright, with the rank badges of every rank up to it.
    /// </summary>
    internal static void Set(IActorRef session, Wizard wizard, byte rank, int xp) {
        wizard.UpdateGardening(rank, xp);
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
    /// Tells the client the wizard's gardening rank and XP.
    /// </summary>
    internal static void SendState(IActorRef session, Wizard wizard)
        => session.Tell(new WIZARDHOUSING_50_PROTOCOL.MSG_UPDATEGARDENINGXP {
            GlobalID = wizard.GameObjectID,
            XP = wizard.GameStats.m_gardeningXP,
            Level = wizard.GameStats.m_gardeningLevel,
            IsPet = 0,
        });

}
