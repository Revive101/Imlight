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
 * MONSTRODOME
 * ========================================================================
 *
 * PURPOSE:
 * The Monstrodome's arena (MonsterArenaBehavior): the creatures added to it from Summon Monster cards, at most four.
 *
 * USAGE EXAMPLE:
 * if (Monstrodome.TryGetCreature(spellId, out var spellTemplateId, out var creature)) { ... }
 * var creatures = Monstrodome.Creatures(charId, placed.ItemGid);
 *
 * NOTE:
 * - The client's arena window sends MSG_MONSTERMAGICADDMONSTER with the arena object and the card's spell,
 *   and MSG_MONSTERMAGICERASEMONSTER with a creature. As on retail, a card added is used up ("can't be recovered"),
 *   at most four creatures.
 * - Entering: a player near a placed Monstrodome is offered its interaction (HousingService), and using it takes them into
 *   its arena zone (its ExtraHousingZoneBehavior's m_lotWorldZone, a zone of type HousingExtra), the item's instance. The
 *   arena's HousingReturn object takes them back to where they stood (HousingReturnComponent).
 * - The creatures are kept on the item document (WizardItemCollection.SaveMonsterArena), so they stay with the item when it
 *   is picked up; the house's entry string (PlacedItem.Custom) is built from them.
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
using System.Linq;
using Akka.Actor;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;

namespace Imlight.CoreLib.Game.Housing.Items;

internal static class Monstrodome {

    internal const int MAX_CREATURES = 4;

    // Where each player who entered an arena came from: the house zone and their place in it.
    private static readonly ConcurrentDictionary<ulong, (string Zone, string Location)> s_returns = new();

    /// <summary>
    /// The arena zone a Monstrodome leads into, from its template.
    /// </summary>
    internal static string ArenaZone(uint templateId)
        => (CoreObjectFactory.GetCoreTemplate(templateId) as GameObjectTemplate)?.m_behaviors?
            .OfType<ExtraHousingZoneBehaviorTemplate>().FirstOrDefault()?.m_lotWorldZone.ToString();

    // The Monstrodome templates, each with an arena of its own: HOUSE_SP_MonsterMagicArena (Monstrodome),
    // HOUSE_SP_KrampusMagicArena (Frostbitedome), HOUSE_SP_TomeFallArena (Autumn) and HOUSE_SP_TomeSummerArena (Summer).
    private static readonly uint[] s_monstrodomeTemplates = [1392778, 1448461, 1507090, 1507091];
    private static readonly Lazy<HashSet<string>> s_arenaZones = new(() => [.. s_monstrodomeTemplates
        .Select(ArenaZone).Where(zone => !string.IsNullOrEmpty(zone))]);

    // The echoes standing in arenas now: each echo's global id, its arena zone, actor and object.
    private static readonly ConcurrentDictionary<ulong, (IActorRef Zone, IActorRef Actor, CoreObject Object)> s_echoes = new();

    /// <summary>
    /// True for the zone a Monstrodome leads into.
    /// </summary>
    internal static bool IsArenaZone(string zonePath) => zonePath is not null && s_arenaZones.Value.Contains(zonePath);

    // The arenas entered: each instance owner (the Monstrodome item's global ID) and the item's owner.
    private static readonly ConcurrentDictionary<ulong, ulong> s_arenaOwners = new();

    /// <summary>
    /// The instance owner of a placed Monstrodome's arena: its item, so that each has an arena of its own.
    /// </summary>
    internal static ulong ArenaInstance(ulong ownerCharId, ulong itemGid) {
        if (itemGid == 0) {
            return ownerCharId;
        }

        s_arenaOwners[itemGid] = ownerCharId;

        return itemGid;
    }

    /// <summary>
    /// The creatures standing in an arena instance: those of its Monstrodome item.
    /// </summary>
    internal static List<uint> CreaturesOf(ulong instanceOwner)
        => s_arenaOwners.TryGetValue(instanceOwner, out var ownerCharId) ? Creatures(ownerCharId, instanceOwner) : [];

    internal static void RegisterEcho(IActorRef zone, IActorRef actor, CoreObject echo) => s_echoes[echo.m_globalID.Full] = (zone, actor, echo);

    internal static void UnregisterEcho(ulong gid) => s_echoes.TryRemove(gid, out _);

    internal static bool IsEcho(ulong gid) => s_echoes.ContainsKey(gid);

    // The arenas whose echoes are in a fight now, until the last of them has left.
    private static readonly ConcurrentDictionary<IActorRef, byte> s_fightingArenas = new();

    /// <summary>
    /// Marks the arena of an echo as fighting: its echoes are not replaced until the fight is over.
    /// </summary>
    internal static void BeginFight(ulong gid) {
        if (s_echoes.TryGetValue(gid, out var echo)) {
            s_fightingArenas[echo.Zone] = 0;
        }
    }

    internal static void EndFight(IActorRef zone) => s_fightingArenas.TryRemove(zone, out _);

    internal static bool IsFighting(IActorRef zone) => s_fightingArenas.ContainsKey(zone);

    /// <summary>
    /// The other echoes of the arena an echo stands in, which fight beside it.
    /// </summary>
    internal static IEnumerable<(IActorRef Actor, CoreObject Object)> OtherEchoes(ulong gid)
        => s_echoes.TryGetValue(gid, out var echo)
            ? s_echoes.Where(other => other.Key != gid && other.Value.Zone.Equals(echo.Zone)).Select(other => (other.Value.Actor, other.Value.Object))
            : [];

    /// <summary>
    /// Remembers where a player entering an arena stood, for its HousingReturn.
    /// </summary>
    internal static void SetReturn(ulong charId, string zone, string location) => s_returns[charId] = (zone, location);

    /// <summary>
    /// Where a player leaving an arena goes back to, if they entered one.
    /// </summary>
    internal static bool TryTakeReturn(ulong charId, out string zone, out string location) {
        var found = s_returns.TryRemove(charId, out var entry);
        (zone, location) = entry;

        return found;
    }

    /// <summary>
    /// The creature a Summon Monster card summons: its kSummonCreature effect's template. The client names the card by its
    /// template ID, or else by its name hash.
    /// </summary>
    internal static bool TryGetCreature(uint spellId, out uint spellTemplateId, out uint creature) {
        spellTemplateId = CoreObjectFactory.GetCoreTemplate(spellId) is SpellTemplate ? spellId : SpellFactory.GetTemplateIdByHash(spellId);
        var spell = CoreObjectFactory.GetCoreTemplate(spellTemplateId) as SpellTemplate;
        creature = (uint) (spell?.m_effects?
            .FirstOrDefault(effect => effect?.m_effectType == kSpellEffects.kSummonCreature && effect.m_effectParam > 0)?
            .m_effectParam ?? 0);

        return creature != 0;
    }

    /// <summary>
    /// The creatures in a Monstrodome, from its item document (none without one).
    /// </summary>
    internal static List<uint> Creatures(WizClientObjectItem item) => [.. HousingItems.ArenaBehaviorOf(item).m_mobList ?? []];

    internal static List<uint> Creatures(ulong charId, ulong itemGid)
        => Creatures(itemGid == 0 ? null : WizardItemCollection.GetItem(charId, itemGid));

}
