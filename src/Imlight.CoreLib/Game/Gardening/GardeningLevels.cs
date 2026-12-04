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
 * GARDENING LEVELS
 * ========================================================================
 *
 * PURPOSE:
 * The gardening ranks of the client's gardening XP table: each rank's name, and the XP it takes.
 *
 * USAGE EXAMPLE:
 * var rank = GardeningLevels.RankFor(totalXp, wizard.GameStats.m_gardeningLevel);
 *
 * NOTE:
 * As in Monstrology's table, a rank's m_xpToLevel is the XP from it to the next rank (rank 1: 20, rank 2: 100), and a
 * wizard's XP is a running total: the client shows 250 XP at rank 3 as 130/200. Max rank 20.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Linq;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Gardening;

internal sealed class GardeningLevels : RootSingleResourceSingleton<GardeningLevels>, IMemoryStreamDisposable {

    protected override string ResourceName => "GardeningXPConfig.xml";

    private GardeningXPConfig _config;

    protected override void AfterLoad() {
        if (!new BindSerializer().Deserialize(Stream.ToArray(), out _config) || _config?.m_levelInfo is null) {
            Logger.Error("Failed to load GardeningXPConfig.xml; gardening ranks cannot rise.");

            return;
        }

        Logger.Information("Loaded {Count} gardening ranks.", Logger.Args(_config.m_levelInfo.Count));
    }

    /// <summary>
    /// The highest gardening rank.
    /// </summary>
    internal static int MaxRank => Instance._config?.m_maxLevel ?? 0;

    /// <summary>
    /// The total XP that reaching a rank takes: the XP of every rank below it (rank 2: 20, rank 3: 120...).
    /// </summary>
    internal static int XpToReach(int rank)
        => Instance._config?.m_levelInfo?.Where(info => info.m_level < Math.Min(rank, MaxRank)).Sum(info => info.m_xpToLevel) ?? 0;

    /// <summary>
    /// The rank a running total of XP reaches, at least the given rank (a rank set by a quest or command stays).
    /// </summary>
    internal static int RankFor(int totalXp, int atLeast) {
        var rank = atLeast;
        while (rank < MaxRank && totalXp >= XpToReach(rank + 1)) {
            rank++;
        }

        return rank;
    }

    public void DisposeStream()
        => Stream.Dispose();

}
