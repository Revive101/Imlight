using System;
using System.Collections.Generic;
using System.Linq;
using Imlight.CoreLib.WizardData.Models.Player;
using Imlight.Common;

namespace Imlight.CoreLib.Game.Zone.Core;

/// <summary>
/// The spawners a character's quest results switched on (<c>ResSpawn</c>), kept in the character's
/// quest registry so they persist. The zone brings them back when the character joins a zone instance
/// again; a later <c>ResDespawn</c> of the spawner marks it despawned, so an instance of that zone the
/// character kept (still holding the creature) removes it when they come back. 0 means forgotten.
/// </summary>
public static class RememberedSpawns {

    private const string PREFIX = "ResSpawn:";
    private const ulong SPAWNED = 1;
    private const ulong DESPAWNED = 2;

    public static void Remember(Wizard wizard, string zone, ulong spawnId) {
        if (wizard is null || string.IsNullOrEmpty(zone)) {
            return;
        }

        wizard.SetRegistryValue(Key(zone, spawnId), SPAWNED);
        Logger.Debug("Remembered quest spawner {Spawner} in {Zone} for character {Character}.",
            Logger.Args(spawnId, zone, wizard.CharId));
    }

    public static void Forget(Wizard wizard, string zone, ulong spawnId) {
        if (wizard is null || string.IsNullOrEmpty(zone)) {
            return;
        }

        var key = Key(zone, spawnId);
        if (wizard.HasRegistryValue(key) && wizard.GetRegistryValue(key) != 0) {
            wizard.SetRegistryValue(key, 0);
        }
    }

    /// <summary>
    /// Marks spawner <paramref name="spawnId"/> despawned in whichever zones the character has it remembered:
    /// the despawn usually runs from another zone, while an instance of the spawner's zone may still hold
    /// the creature.
    /// </summary>
    public static void DespawnEverywhere(Wizard wizard, ulong spawnId) {
        if (wizard?.QuestBehavior is null) {
            return;
        }

        var suffix = $":{spawnId}";
        foreach (var (key, value) in wizard.QuestBehavior.Registry.ToArray()) {
            if (value == SPAWNED
                && key.StartsWith(PREFIX, StringComparison.OrdinalIgnoreCase)
                && key.EndsWith(suffix, StringComparison.Ordinal)) {
                wizard.SetRegistryValue(key, DESPAWNED);
                Logger.Debug("Quest spawner {Spawner} marked despawned ({Key}) for character {Character}.",
                    Logger.Args(spawnId, key, wizard.CharId));
            }
        }
    }

    /// <summary>The spawners the character's quests switched on in <paramref name="zone"/> and still want up.</summary>
    public static List<ulong> Get(Wizard wizard, string zone) => WithValue(wizard, zone, SPAWNED);

    /// <summary>The spawners the character's quests switched on in <paramref name="zone"/> and later despawned.</summary>
    public static List<ulong> GetDespawned(Wizard wizard, string zone) => WithValue(wizard, zone, DESPAWNED);

    private static List<ulong> WithValue(Wizard wizard, string zone, ulong wanted) {
        var result = new List<ulong>();
        if (wizard?.QuestBehavior is null || string.IsNullOrEmpty(zone)) {
            return result;
        }

        var zonePrefix = $"{PREFIX}{zone}:";
        foreach (var (key, value) in wizard.QuestBehavior.Registry.ToArray()) {
            if (value == wanted
                && key.StartsWith(zonePrefix, StringComparison.OrdinalIgnoreCase)
                && ulong.TryParse(key.AsSpan(zonePrefix.Length), out var spawnId)) {
                result.Add(spawnId);
            }
        }

        return result;
    }

    private static string Key(string zone, ulong spawnId) => $"{PREFIX}{zone}:{spawnId}";

}
