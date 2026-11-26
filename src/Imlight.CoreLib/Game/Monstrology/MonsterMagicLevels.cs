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
 * MONSTER MAGIC LEVELS
 * ========================================================================
 *
 * PURPOSE:
 * The Monstrology ranks of the client's Monstrology XP table: each rank's name, and the XP to go from it to the next.
 *
 * USAGE EXAMPLE:
 * var xpToNext = MonsterMagicLevels.XpToNext(rank);
 *
 * NOTE:
 * The table's m_xpToLevel is per rank (rank 1 needs 10 to rank 2, rank 2 needs 20...: the wiki's "XP Required to Next
 * Rank"), but a wizard's XP is a running total: the client shows it as XP minus what reaching the rank took, over the
 * rank's m_xpToLevel (rank 2 sent 5 XP shows "-5/20").
 *
 * TODO:

 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System.Linq;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Monstrology;

internal sealed class MonsterMagicLevels : RootSingleResourceSingleton<MonsterMagicLevels>, IMemoryStreamDisposable {

    protected override string ResourceName => "MonsterMagicXPConfig.xml";

    private MonsterMagicXPConfig _config;

    protected override void AfterLoad() {
        if (!new BindSerializer().Deserialize(Stream.ToArray(), out _config) || _config?.m_levelInfo is null) {
            Logger.Error("Failed to load MonsterMagicXPConfig.xml; Monstrology ranks cannot rise.");

            return;
        }

        Logger.Information("Loaded {Count} Monstrology ranks.", Logger.Args(_config.m_levelInfo.Count));
    }

    /// <summary>
    /// The highest Monstrology rank.
    /// </summary>
    internal static int MaxRank => Instance._config?.m_maxLevel ?? 0;

    /// <summary>
    /// The running total of XP that reaching a rank takes (rank 2: 10, rank 3: 30...).
    /// </summary>
    internal static int XpToReach(int rank) {
        var total = 0;
        for (var below = 0; below < rank; below++) {
            total += XpToNext(below);
        }

        return total;
    }

    /// <summary>
    /// The rank a running total of XP reaches, at least the given rank (a rank a quest gave stays).
    /// </summary>
    internal static int RankFor(int totalXp, int atLeast) {
        var rank = atLeast;
        while (XpToNext(rank) is > 0 and var next && totalXp >= XpToReach(rank) + next) {
            rank++;
        }

        return rank;
    }

    /// <summary>
    /// The XP from a rank to the next (0 at the highest rank, or when unknown).
    /// </summary>
    internal static int XpToNext(int rank)
        => rank >= MaxRank ? 0 : Instance._config?.m_levelInfo?.FirstOrDefault(info => info.m_level == rank)?.m_xpToLevel ?? 0;

    public void DisposeStream()
        => Stream.Dispose();

}
