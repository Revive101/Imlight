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
 * STATE SET MANAGEMENT SYSTEM
 * ========================================================================
 * 
 * PURPOSE:
 * Provides centralized loading and retrieval of object state sets
 * from resource files as they are defined in the Root.wad
 * 
 * USAGE EXAMPLE:
 * var stateSet = StateFactory.GetStateSet("Player");
 * 
 * NOTE:
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 11/18/2026
 */

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.States;

internal class StateFactory : RootDirectoryResourceSingleton<StateFactory>, IMemoryStreamDisposable {

    protected override string DirectoryName => "StateData/";

    private static readonly Dictionary<string, ObjStateSet> s_objectStateSets = [];

    protected override void AfterLoad() {
        var serializer = new BindSerializer();
        var counter = 0;

        foreach (var file in base.Files) {
            var fileRecord = file.Key;
            var fileStream = file.Value;

            if (!serializer.Deserialize<ObjStateSet>(fileStream?.ToArray(), 1, out var set)) {
                Logger.Error("Could not deserialize {0} as {1}", 
                    Logger.Args(fileRecord.FileName, nameof(ObjStateSet)));

                continue;
            }

            s_objectStateSets.Add(set.m_stateSetName, set);
            counter++;
        }

        Logger.Information("Loaded {0} state sets.", 
            Logger.Args(counter));
    }

    /// <summary>
    /// Get the state set by name.
    /// </summary>  
    /// <param name="setName">The name of the state set.</param>
    /// <returns>The state set.</returns>
    internal static ObjStateSet GetStateSet(string setName) {
        if (s_objectStateSets.TryGetValue(setName, out var set)) {
            return set;
        }

        return null;
    }

    /// <summary>
    /// The state an object state ends in: a state that moves on by itself (the Strange Portal's
    /// "StrangePortalClosing", which plays its closing and becomes "StrangePortalOff") ends in its last automatic
    /// state, any other state in itself. A state kept for a player (a dynamod) is kept as where it ends: built into
    /// the object or sent again on every return, its start would play the closing again, or hold the object there.
    /// A quest should name the end state itself: the client refuses a state it has no transition to (the portal
    /// goes from on to "StrangePortalOff", playing "StrangePortalClosing" on the way, never to the closing).
    /// </summary>
    /// <param name="stateName">The state.</param>
    /// <param name="setName">The object's state set, or null to look in every set: when sets that have the state
    /// disagree on where it ends, the state is kept as it is.</param>
    internal static string SettledState(string stateName, string setName = null)
        => string.IsNullOrEmpty(stateName)
            ? stateName
            : s_settledStates.GetOrAdd((stateName, setName ?? string.Empty), key => FindSettledState(key.State, setName));

    // The answers of SettledState: they depend only on the state sets, loaded once.
    private static readonly ConcurrentDictionary<(string State, string Set), string> s_settledStates = new();

    private static string FindSettledState(string stateName, string setName) {
        IEnumerable<ObjStateSet> sets = setName is not null && GetStateSet(setName) is { } named
            ? [named]
            : s_objectStateSets.Values;
        var ends = new HashSet<string>();
        foreach (var category in sets.SelectMany(set => set.m_categories ?? [])) {
            if (category?.m_states?.Any(state => state.m_stateName == stateName) == true) {
                ends.Add(EndOf(category, stateName));
            }
        }

        return ends.Count == 1 ? ends.First() : stateName;
    }

    private static string EndOf(ObjStateCategory category, string stateName) {
        var seen = new HashSet<string>();
        while (seen.Add(stateName)) {
            var state = category.m_states.FirstOrDefault(s => s.m_stateName == stateName);
            string next = state?.m_autoState;
            if (state is null || !state.m_autoTransition || string.IsNullOrEmpty(next)
                || !category.m_states.Any(s => s.m_stateName == next)) {
                break;
            }

            stateName = next;
        }

        return stateName;
    }

    public void DisposeStream()
        => s_objectStateSets.Clear();
    
}
