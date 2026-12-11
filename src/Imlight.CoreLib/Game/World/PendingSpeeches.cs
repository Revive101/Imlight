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
 * PENDING SPEECHES
 * ========================================================================
 *
 * PURPOSE:
 * Tracks the players a zone trigger is showing a speech to, such as a boss's words before its duel, so the boss's
 * creatures do not start the duel until the speech is over.
 *
 * USAGE EXAMPLE:
 * ZoneTrigger calls Begin as it shows a speech, ZoneService calls End when the client reports it closed, and
 * ResInitiateCombatHandler waits while IsShowing.
 *
 * NOTE:
 * - Keyed by the player's game object; in memory only.
 * - A speech the client never reports closed ends on its own, 60 seconds after the trigger's waits.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Concurrent;

namespace Imlight.CoreLib.Game.World;

/// <summary>
/// Players a zone trigger is showing a speech to, such as a boss's words before its duel: the boss's creatures do not
/// start the duel until the speech is over (a trigger that waits a moment before speaking gives the player time to
/// walk into the duel first). Keyed by the player's game object; in memory only.
/// </summary>
internal static class PendingSpeeches {

    // In case the client never reports the speech closed.
    private static readonly TimeSpan s_longest = TimeSpan.FromSeconds(60);
    private static readonly ConcurrentDictionary<ulong, DateTime> s_until = new();

    /// <summary>
    /// A speech is coming for the player, after the trigger's waits.
    /// </summary>
    internal static void Begin(ulong playerGlobalId, double waitSeconds)
        => s_until[playerGlobalId] = DateTime.UtcNow + TimeSpan.FromSeconds(waitSeconds) + s_longest;

    /// <summary>
    /// The client reports the speech closed.
    /// </summary>
    internal static void End(ulong playerGlobalId)
        => s_until.TryRemove(playerGlobalId, out _);

    /// <summary>
    /// Whether a speech is being shown to the player.
    /// </summary>
    internal static bool IsShowing(ulong playerGlobalId) {
        if (!s_until.TryGetValue(playerGlobalId, out var until)) {
            return false;
        }

        if (DateTime.UtcNow < until) {
            return true;
        }

        s_until.TryRemove(playerGlobalId, out _);

        return false;
    }

}
