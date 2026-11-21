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
 * DUNGEON RUNS
 * ========================================================================
 *
 * PURPOSE:
 * What the dungeon runs of DungeonService need others to know: which instance zones a run holds (its instance
 * container keeps them while they stand empty, so a dungeon does not reset room by room), and which zones each
 * character's run has (QuestService keeps that dungeon's quests while the run lasts, also while the player is
 * away and may still return).
 *
 * USAGE EXAMPLE:
 * DungeonRuns.Hold(ownerCharId, zoneName);
 * if (DungeonRuns.IsHeld(ownerCharId, zoneName)) { ... }
 *
 * NOTE:
 * - In memory only, like ZoneInstanceOwners: a run cannot outlive the server.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;

namespace Imlight.CoreLib.Game.World;

/// <summary>
/// The instance zones dungeon runs hold, and the zones of each character's run.
/// </summary>
internal static class DungeonRuns {

    private static readonly ConcurrentDictionary<(ulong OwnerCharId, string ZoneName), byte> s_held
        = new(new OwnerZoneComparer());
    private static readonly ConcurrentDictionary<ulong, string[]> s_runZones = new();
    private static readonly ConcurrentDictionary<ulong, DungeonRun> s_runs = new();

    /// <summary>
    /// The character's dungeon run, or null. It lives here, not in a session: the client opens a new session for
    /// every zone it enters.
    /// </summary>
    internal static DungeonRun Get(ulong charId)
        => s_runs.TryGetValue(charId, out var run) ? run : null;

    /// <summary>
    /// Starts the character's dungeon run (replacing one that was reset).
    /// </summary>
    internal static void Start(DungeonRun run)
        => s_runs[run.CharId] = run;

    /// <summary>
    /// Ends the character's dungeon run.
    /// </summary>
    internal static void End(DungeonRun run) {
        s_runs.TryRemove(new KeyValuePair<ulong, DungeonRun>(run.CharId, run));
        s_runZones.TryRemove(run.CharId, out _);
        Release(run.OwnerCharId, run.Zones);
    }

    /// <summary>
    /// Whether the character's dungeon run waits for them outside (its 30 minutes are running) and holds this zone:
    /// entering it by the sigil again goes back into that run, not a fresh copy.
    /// </summary>
    internal static bool CanResume(ulong charId, string zoneName) {
        var run = Get(charId);
        return run is { Inside: false, RecallOpen: true } && zoneName is not null && run.Zones.Contains(zoneName);
    }

    /// <summary>
    /// Whether a teleport from the character's dungeon to this zone leaves the dungeon through its entrance (back to
    /// the zone of its sigil), which the client confirms first (MSG_EXITCONFIRMTELEPORT).
    /// </summary>
    internal static bool IsExit(ulong charId, string fromZone, string toZone) {
        // A finished dungeon has nothing left to lose, so its way out asks nothing.
        var run = Get(charId);
        return run is { Finished: false } && run.Zones.Contains(fromZone ?? "") && !run.Zones.Contains(toZone ?? "")
            && string.Equals(toZone, run.ReturnZone, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Keeps a zone of the owner's instance container loaded while it stands empty.
    /// </summary>
    internal static void Hold(ulong ownerCharId, string zoneName)
        => s_held[(ownerCharId, zoneName)] = 0;

    /// <summary>
    /// Lets the owner's instance container drop these zones again.
    /// </summary>
    internal static void Release(ulong ownerCharId, IEnumerable<string> zoneNames) {
        foreach (var zoneName in zoneNames ?? []) {
            s_held.TryRemove((ownerCharId, zoneName), out _);
        }
    }

    /// <summary>
    /// Whether a dungeon run holds the zone of the owner's instance container.
    /// </summary>
    internal static bool IsHeld(ulong ownerCharId, string zoneName)
        => zoneName is not null && s_held.ContainsKey((ownerCharId, zoneName));

    /// <summary>
    /// Records the zones of the character's dungeon run, inside it or away from it while it waits: a copy, read by
    /// other sessions while the run's own set changes.
    /// </summary>
    internal static void SetRunZones(ulong charId, IEnumerable<string> zoneNames)
        => s_runZones[charId] = [.. zoneNames ?? []];

    /// <summary>
    /// The zones of the character's dungeon run; empty when there is none.
    /// </summary>
    internal static IReadOnlyList<string> RunZones(ulong charId)
        => s_runZones.TryGetValue(charId, out var zones) ? zones : [];

    private sealed class OwnerZoneComparer : IEqualityComparer<(ulong OwnerCharId, string ZoneName)> {

        public bool Equals((ulong OwnerCharId, string ZoneName) x, (ulong OwnerCharId, string ZoneName) y)
            => x.OwnerCharId == y.OwnerCharId && string.Equals(x.ZoneName, y.ZoneName, StringComparison.OrdinalIgnoreCase);

        public int GetHashCode((ulong OwnerCharId, string ZoneName) key)
            => HashCode.Combine(key.OwnerCharId, StringComparer.OrdinalIgnoreCase.GetHashCode(key.ZoneName ?? ""));

    }

}

/// <summary>
/// One character's run through a dungeon, from its sigil until it resets.
/// </summary>
internal sealed class DungeonRun(ulong charId, ulong ownerCharId, string returnZone, string returnZoneDisplayName,
                                 string returnLocation) {

    public ulong CharId { get; } = charId;
    public ulong OwnerCharId { get; } = ownerCharId;
    public ulong ClusterId { get; } = (ulong) Random.Shared.NextInt64(1, long.MaxValue);
    public string ReturnZone { get; } = returnZone;
    public string ReturnZoneDisplayName { get; } = returnZoneDisplayName;
    public string ReturnLocation { get; } = returnLocation;
    public HashSet<string> Zones { get; } = new(StringComparer.OrdinalIgnoreCase);
    public bool Inside { get; set; }
    /// <summary>A gauntlet resets however the player leaves it, as the client's help says.</summary>
    public bool? IsGauntlet { get; set; }
    /// <summary>Its quest is complete: leaving resets it (once nobody is left inside, its rooms drop).</summary>
    public bool Finished { get; set; }
    public DateTimeOffset? RecallExpires { get; set; }
    public bool RecallOpen => RecallExpires is not null;
    /// <summary>When the character's last session ended without a logout; a zone change opens the next at once.</summary>
    public DateTimeOffset? SessionEnded { get; set; }
    public string LastZone { get; set; }
    public string LastZoneDisplayName { get; set; }
    public string LastLocation { get; set; }

}
