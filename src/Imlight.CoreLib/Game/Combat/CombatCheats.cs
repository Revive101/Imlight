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
 * ========================================================================
 * COMBAT CHEATS
 * ========================================================================
 *
 * PURPOSE:
 * Plays the cheats of the creatures in a duel: when a creature's condition is met (a round comes, a wizard casts a
 * trap, its last ally falls), it says its line and casts out of turn.
 *
 * USAGE EXAMPLE:
 * CombatResolver asks at the start of a round (RoundStart), after every move (AfterMove), at the end (RoundEnd) and,
 * once shadow creatures and selves have counted down, for those that left (ShadowsEnded); each returns the cinematic time
 * of what it added to the round's actions.
 *
 * NOTE:
 * A creature's cheats are the SpiralDB combat trigger list its template names (NPCBehavior m_triggerList). A spell can
 * add a list to anyone in the duel, a wizard too (kAddCombatTriggerList, the list's name in m_sDamageType), or take one
 * away (kRemoveCombatTriggerList; "All" takes every list, "Shadow" the shadow creature's): a polymorph's new form, a
 * boss's "give triggers" spell, a shadow creature (CombatShadow).
 * A cheat's cast is an interrupt: a combat action with m_interrupt and the line's key and sound, which the client plays
 * as the caster's line and pose, then the spell as an ordinary action after it, resolved like any spell but sure to hit
 * and paid for by nobody (CombatResolver.AddInterrupt). Cheats react to the duel's moves, never to each other's casts.
 * Shadow magic (CombatShadow) gives cheats more to watch: a creature's shadow pips and backlash, whether its shadow
 * creature is out, the round of a spell-added list's own time (a shadow creature's), and a shadow creature or self leaving.
 * A "smart cast" is not an interrupt: the cheat sets the creature's own move (CombatResolver.ReplaceMove), cast in its
 * turn, free, but able to fizzle; when its turn has already gone, the move is its next round's.
 * PvP and scripted (tutorial) duels have none.
 *
 * TODO:
 * - Some polymorphs add a list with no name: perhaps the new form's own list. They are skipped.
 * - Damage over time ticks are no moves, so no cheat sees them (a boss answering DoT damage).
 * - A spell that hits a creature several times sets off its cheats once.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 12/11/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData;
using Imlight.CoreLib.WizardData.Models.World;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// The cheats of one duel's creatures, and what they have done so far.
/// </summary>
internal sealed class CombatCheats(Duel duel, CombatDuelSubCircle[] subCircles) {

    // Per participant (by its global ID): the names of the trigger lists it has now, the round each of its flags was set
    // in, and how often each of its cheats has fired.
    private readonly Dictionary<ulong, List<string>> _lists = [];
    // The round each of a participant's lists came in (for ListRounds).
    private readonly Dictionary<(ulong Creature, string List), int> _listAdded = [];
    private readonly Dictionary<ulong, Dictionary<string, int>> _flags = [];
    private readonly Dictionary<(ulong Creature, string List, int Cheat), int> _fired = [];
    private readonly Dictionary<(ulong Creature, string List, int Cheat), (int Round, int Count)> _firedThisRound = [];
    private readonly Dictionary<(ulong Creature, CombatDuelSubCircle Enemy), int> _damageDone = [];
    private readonly Dictionary<ulong, CombatDuelSubCircle> _lastAttacker = [];
    // Damage each creature has taken this duel, and the total when each of its cheats last fired (for DamageTaken).
    private readonly Dictionary<ulong, int> _damageTaken = [];
    // The last round each creature took damage in (for UndamagedLastRound).
    private readonly Dictionary<ulong, int> _lastDamagedRound = [];
    private readonly Dictionary<(ulong Creature, string List, int Cheat), int> _damageAtFire = [];
    // The damage the move being resolved did each creature (for HitBelow), and how many of each side it felled
    // (for SideFallenAtLeast).
    private readonly Dictionary<CombatDuelSubCircle, int> _hitByMove = [];
    private Dictionary<CombatTeam, int> _fallenByMove = [];
    // The schools of the damage that landed on each creature in the move being resolved, after its prisms (for HitSchools).
    private readonly Dictionary<CombatDuelSubCircle, HashSet<string>> _hitSchools = [];
    private HashSet<ulong> _wizardsSeen;
    // The participants whose move this round is an all-enemies attack, noted at the round's start.
    private List<CombatDuelSubCircle> _queuedAoE = [];
    // The hanging effects each participant carried before the move being resolved (for HadEffects and LackedEffects), and
    // how many of each kind (for HadExactly and TriggerHadExactly).
    private Dictionary<CombatDuelSubCircle, HashSet<string>> _effectsBefore = [];
    private Dictionary<CombatDuelSubCircle, Dictionary<string, int>> _countsBefore = [];
    // Moves cheats set for a creature whose turn had gone: its move of the next round.
    private readonly List<(CombatDuelSubCircle Creature, CombatDuelSubCircle Caster, CheatAction Step, CombatDuelSubCircle Trigger, QueuedCombatAction Move)> _nextMoves = [];

    /// <summary>The state of the duel's zone, for the encounter variables cheats read.</summary>
    internal ZoneScriptState ZoneState { get; set; }

    private int Round => duel.m_roundNum;
    private CombatDuelComponent DuelActor => subCircles[0]._duelActor;
    private bool HasCheats => !DuelActor.IsPvPDuel && !DuelActor.IsScriptedDuel();

    /// <summary>
    /// The health of every participant before a move, to compare with after it.
    /// </summary>
    internal static Dictionary<CombatDuelSubCircle, int> Health(IEnumerable<CombatDuelSubCircle> circles)
        => circles.ToDictionary(x => x, x => x.IsAlive ? x.ParticipantGameStats.m_currentHitpoints : 0);

    /// <summary>
    /// Notes what everyone carries before a move, for the cheats it sets off.
    /// </summary>
    internal void BeforeMove(IEnumerable<CombatDuelSubCircle> circles) {
        if (HasCheats) {
            var all = circles.ToList();
            _effectsBefore = all.ToDictionary(x => x, Carried);
            _countsBefore = all.ToDictionary(x => x, Counts);
            // The schools a move's hits land in are its own: not those of a round's start or end cheat before it.
            _hitSchools.Clear();
        }
    }

    /// <summary>
    /// The kinds of what a participant carries: its hanging effects', "Aura" (with the placing spell) for its aura, and
    /// "Polymorph" (with the form's template) while it is polymorphed.
    /// </summary>
    private static HashSet<string> Carried(CombatDuelSubCircle circle)
        => (circle._hangingEffects ?? []).SelectMany(EffectKinds)
            .Concat(CombatAuras.Of(circle).SelectMany(x => new[] { "Aura", x.m_spellTemplateID.ToString() }))
            .Concat(circle.PolymorphSaved is { } form ? ["Polymorph", form.Form.ToString()] : [])
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// How many of a participant's hanging effects are of each kind (see EffectKinds).
    /// </summary>
    private static Dictionary<string, int> Counts(CombatDuelSubCircle circle)
        => (circle._hangingEffects ?? []).SelectMany(EffectKinds).GroupBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(x => x.Key, x => x.Count(), StringComparer.OrdinalIgnoreCase);

    internal float RoundStart(CombatResolver resolver, CombatActionListObj actions, float startTime) {
        if (!HasCheats) {
            return 0;
        }

        var joined = WizardsJoinedSinceLastRound();
        _queuedAoE = [.. subCircles.Where(x => x.Occupied && x.AddedToDuel && x.IsAlive
            && resolver.GetQueuedAction(x)?.SpellTemplate is { } spell
            && Effects(spell.m_effects).Any(e => e.m_effectType is kSpellEffects.kDamage or kSpellEffects.kDamageOverTime
                                                && e.m_effectTarget is kEffectTarget.kEnemyTeam or kEffectTarget.kEnemyTeamAllAtOnce))];
        foreach (var (creature, caster, step, trigger, move) in _nextMoves) {
            if (caster.IsAlive) {
                SetMove(resolver, creature, caster, step, trigger, move, later: false);
            }
        }

        _nextMoves.Clear();
        var time = 0f;
        foreach (var (creature, list) in Cheaters()) {
            var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < list.Cheats.Count; i++) {
                var cheat = list.Cheats[i];
                if (cheat.When == CheatEvent.RoundStart) {
                    time += TryFire(resolver, creature, list, cheat, i, null, null, groups, actions, startTime + time);
                }
                else if (cheat.When == CheatEvent.EnemyJoins) {
                    foreach (var wizard in joined.Where(x => x.CurrentTeam != creature.CurrentTeam)) {
                        time += TryFire(resolver, creature, list, cheat, i, wizard, null, groups, actions, startTime + time);
                    }
                }
            }
        }

        return time;
    }

    internal float RoundEnd(CombatResolver resolver, CombatActionListObj actions, float startTime) {
        if (!HasCheats) {
            return 0;
        }

        var time = 0f;
        foreach (var (creature, list) in Cheaters()) {
            var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < list.Cheats.Count; i++) {
                if (list.Cheats[i].When == CheatEvent.RoundEnd) {
                    time += TryFire(resolver, creature, list, list.Cheats[i], i, null, null, groups, actions, startTime + time);
                }
            }
        }

        return time;
    }

    /// <summary>
    /// The cheats of the side whose shadow creatures or selves left at the end of this round (CombatShadow.TickRound).
    /// </summary>
    internal float ShadowsEnded(CombatResolver resolver, List<CombatDuelSubCircle> ended, CombatActionListObj actions,
                                float startTime) {
        if (!HasCheats || ended.Count == 0) {
            return 0;
        }

        var time = 0f;
        foreach (var (creature, list) in Cheaters()) {
            var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < list.Cheats.Count; i++) {
                var cheat = list.Cheats[i];
                var carriers = cheat.When switch {
                    CheatEvent.ShadowEnds => ended.Where(x => x == creature),
                    CheatEvent.AllyShadowEnds => ended.Where(x => x != creature && x.CurrentTeam == creature.CurrentTeam
                                                                  && (cheat.Allies.Count == 0 || cheat.Allies.Contains(TemplateOf(x)))),
                    _ => [],
                };
                foreach (var carrier in carriers) {
                    time += TryFire(resolver, creature, list, cheat, i, carrier, null, groups, actions, startTime + time);
                }
            }
        }

        return time;
    }

    /// <summary>
    /// Notes the school a hit landed on a participant in, after its prisms (for HitSchools).
    /// </summary>
    internal void NoteHit(CombatDuelSubCircle target, string school) {
        if (HasCheats) {
            if (!_hitSchools.TryGetValue(target, out var schools)) {
                _hitSchools[target] = schools = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            schools.Add(school);
        }
    }

    /// <summary>
    /// The cheats a move sets off: a cast, fizzle or pass of the other side, the damage and defeats it caused.
    /// </summary>
    /// <param name="before">Everyone's health before the move (<see cref="Health"/>).</param>
    internal float AfterMove(CombatResolver resolver, QueuedCombatAction move, Dictionary<CombatDuelSubCircle, int> before,
                             CombatActionListObj actions, float startTime) {
        if (!HasCheats) {
            return 0;
        }

        var mover = move.SpellCaster;
        var time = 0f;
        _hitByMove.Clear();
        foreach (var (circle, hp) in before) {
            _hitByMove[circle] = Math.Max(0, hp - (circle.IsAlive ? circle.ParticipantGameStats.m_currentHitpoints : 0));
        }

        _fallenByMove = before.Where(x => x.Value > 0 && !x.Key.IsAlive && x.Key.CombatParticipant is not null)
            .GroupBy(x => x.Key.CurrentTeam).ToDictionary(x => x.Key, x => x.Count());

        foreach (var (creature, list) in Cheaters()) {
            var enemyMove = mover.CombatParticipant is not null && mover.CurrentTeam != creature.CurrentTeam;
            var ownSide = mover.CombatParticipant is not null && !enemyMove;
            // For a move of its own side, the enemy that move reached is the one who "triggered" it.
            var trigger = enemyMove
                ? mover
                : move.TargetSlots.Select(slot => creature._duelActor.SubCircles.FirstOrDefault(x => x.SlotIndex == slot))
                    .FirstOrDefault(x => x is { Occupied: true } && x.CurrentTeam != creature.CurrentTeam);
            var hpBefore = before.GetValueOrDefault(creature);
            var hpAfter = creature.IsAlive ? creature.ParticipantGameStats.m_currentHitpoints : 0;
            var allies = before.Keys.Where(x => x != creature && x.CombatParticipant is not null
                                                && x.CurrentTeam == creature.CurrentTeam).ToList();
            var fallen = allies.Where(x => before[x] > 0 && !x.IsAlive).ToList();
            var alliesHurt = enemyMove ? allies.Count(x => x.IsAlive && before[x] > x.ParticipantGameStats.m_currentHitpoints) : 0;
            // A wizard who fell, not to their own damage over time (which ticks in their own move).
            var wizardsDown = before.Keys.Count(x => x != mover && x.IsHumanPlayer && x.CurrentTeam != creature.CurrentTeam
                                                     && before[x] > 0 && !x.IsAlive);
            if (hpAfter < hpBefore) {
                var id = creature.ParticipantObject.m_globalID.Full;
                _damageTaken[id] = _damageTaken.GetValueOrDefault(id) + (hpBefore - hpAfter);
                _lastDamagedRound[id] = Round;
                if (enemyMove) {
                    _damageDone[(id, mover)] = _damageDone.GetValueOrDefault((id, mover)) + (hpBefore - hpAfter);
                    _lastAttacker[id] = mover;
                }
            }

            var groups = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < list.Cheats.Count; i++) {
                var cheat = list.Cheats[i];
                if (cheat.When == CheatEvent.AllyDamaged) {
                    for (var hurt = 0; hurt < alliesHurt; hurt++) {
                        time += TryFire(resolver, creature, list, cheat, i, trigger, move, groups, actions, startTime + time);
                    }

                    continue;
                }

                if (cheat.When == CheatEvent.AllyDefeated) {
                    foreach (var _ in fallen.Where(x => cheat.Allies.Count == 0 || cheat.Allies.Contains(TemplateOf(x)))) {
                        time += TryFire(resolver, creature, list, cheat, i, trigger, move, groups, actions, startTime + time);
                    }

                    continue;
                }

                var fires = cheat.When switch {
                    // The cast filter itself is TryFire's, as for every cheat a move sets off.
                    CheatEvent.EnemyCasts => enemyMove && move.Outcome == CombatMoveOutcome.Cast,
                    CheatEvent.EnemyFizzles => enemyMove && move.Outcome == CombatMoveOutcome.Fizzled,
                    CheatEvent.SelfFizzles => mover == creature && move.Outcome == CombatMoveOutcome.Fizzled,
                    CheatEvent.SelfCasts => mover == creature && move.Outcome == CombatMoveOutcome.Cast,
                    CheatEvent.AllyCasts => ownSide && mover != creature && move.Outcome == CombatMoveOutcome.Cast && !move.Scripted
                        && (cheat.Allies.Count == 0 || cheat.Allies.Contains(TemplateOf(mover))),
                    CheatEvent.EnemyPasses => enemyMove && move.Outcome == CombatMoveOutcome.Passed,
                    CheatEvent.Damaged => enemyMove && hpAfter < hpBefore,
                    CheatEvent.EnemyDefeated => wizardsDown > 0,
                    CheatEvent.HealthBelow => cheat.HealthBelow > 0
                        && hpBefore >= cheat.HealthBelow * MaxHealth(creature) && hpAfter < cheat.HealthBelow * MaxHealth(creature),
                    CheatEvent.AlliesDefeated => fallen.Count > 0 && !allies.Any(x => x.IsAlive),
                    CheatEvent.Defeated => hpBefore > 0 && !creature.IsAlive,
                    _ => false,
                };
                if (fires) {
                    time += TryFire(resolver, creature, list, cheat, i, trigger, move, groups, actions, startTime + time);
                }
            }
        }

        _hitByMove.Clear();
        _hitSchools.Clear();
        _fallenByMove = [];

        return time;
    }

    /// <summary>
    /// Fires a cheat whose moment has come, if its conditions hold and no cheat of its group fired at this moment.
    /// </summary>
    /// <param name="trigger">The enemy who set it off, or null.</param>
    /// <param name="move">The move that set it off, or null.</param>
    /// <param name="groups">The groups whose cheat fired at this moment.</param>
    private float TryFire(CombatResolver resolver, CombatDuelSubCircle creature, CombatTriggerList list, CombatCheat cheat, int index,
                          CombatDuelSubCircle trigger, QueuedCombatAction move, HashSet<string> groups,
                          CombatActionListObj actions, float startTime) {
        // A defeated creature still acts on its own defeat; for anything else it must stand.
        if ((!creature.IsAlive && cheat.When != CheatEvent.Defeated)
            || (!string.IsNullOrEmpty(cheat.Group) && groups.Contains(cheat.Group))
            || (cheat.BySelf && move?.SpellCaster != creature)
            || !Holds(creature, list, cheat, index) || !TriggerHolds(cheat, trigger)
            || (move is not null && HasCastFilter(cheat) && (move.Spell is null || !CastMatches(cheat, move, creature)))) {
            return 0;
        }

        if (move is not null && (cheat.HadEffects.Count > 0 || cheat.LackedEffects.Count > 0)) {
            var had = _effectsBefore.GetValueOrDefault(creature) ?? Carried(creature);
            if ((cheat.HadEffects.Count > 0 && !cheat.HadEffects.Any(had.Contains)) || cheat.LackedEffects.Any(had.Contains)) {
                return 0;
            }
        }

        // Counts before the move: what it used up still counts (a hit that spent the blades it had to match).
        if (move is not null && (!HadExactly(cheat.HadExactly, creature)
                                 || (cheat.TriggerHadExactly.Count > 0 && (trigger is null || !HadExactly(cheat.TriggerHadExactly, trigger))))) {
            return 0;
        }

        var time = Fire(resolver, creature, list, cheat, index, trigger, move, actions, startTime);
        if (time is not { } fired) {
            return 0;
        }

        if (!string.IsNullOrEmpty(cheat.Group)) {
            groups.Add(cheat.Group);
        }

        return fired;
    }

    /// <summary>
    /// Whether a participant carried exactly so many of each kind before the move being resolved.
    /// </summary>
    private bool HadExactly(Dictionary<string, int> wanted, CombatDuelSubCircle circle) {
        if (wanted.Count == 0) {
            return true;
        }

        var had = _countsBefore.GetValueOrDefault(circle) ?? Counts(circle);

        return wanted.All(x => had.GetValueOrDefault(x.Key) == x.Value);
    }

    /// <summary>
    /// Gives a participant a trigger list (a kAddCombatTriggerList effect).
    /// </summary>
    internal void AddList(CombatDuelSubCircle circle, string name) {
        if (string.IsNullOrEmpty(name) || circle?.ParticipantObject is null) {
            Logger.Debug("Duel {DuelId} | A spell added a trigger list with no name; skipped.", Logger.Args(duel.m_duelID.Full));

            return;
        }

        var lists = ListsOf(circle);
        if (!lists.Contains(name, StringComparer.OrdinalIgnoreCase)) {
            // A list given again starts over: its cheats' counts and its rounds count from now.
            var id = circle.ParticipantObject.m_globalID.Full;
            lists.Add(name);
            _listAdded[(id, ListKey(name))] = Round;
            foreach (var key in _fired.Keys.Where(x => x.Creature == id && string.Equals(x.List, name, StringComparison.OrdinalIgnoreCase)).ToList()) {
                _fired.Remove(key);
            }
        }

        Logger.Debug("Duel {DuelId} | Slot {Slot} | Trigger list {List} added{Missing}.",
            Logger.Args(duel.m_duelID.Full, circle.SlotIndex, name,
                SpiralDB.GetCombatTriggerList(name) is null ? " (no cheats in SpiralDB)" : ""));
    }

    /// <summary>
    /// Takes a trigger list from a participant (a kRemoveCombatTriggerList effect): "All" takes every list, "Shadow" sends
    /// its shadow creature away with the lists it brought.
    /// </summary>
    internal void RemoveList(CombatDuelSubCircle circle, string name) {
        if (circle?.ParticipantObject is null) {
            return;
        }

        if (string.Equals(name, "Shadow", StringComparison.OrdinalIgnoreCase)) {
            CombatShadow.Dismiss(circle);

            return;
        }

        var lists = ListsOf(circle);
        var removed = string.Equals(name, "All", StringComparison.OrdinalIgnoreCase)
            ? lists.RemoveAll(_ => true)
            : lists.RemoveAll(x => string.Equals(x, name, StringComparison.OrdinalIgnoreCase));
        Logger.Debug("Duel {DuelId} | Slot {Slot} | Trigger list {List} removed ({Count}).",
            Logger.Args(duel.m_duelID.Full, circle.SlotIndex, name, removed));
    }

    private IEnumerable<(CombatDuelSubCircle Creature, CombatTriggerList List)> Cheaters() {
        foreach (var circle in subCircles.Where(x => x.Occupied && x.AddedToDuel).ToList()) {
            foreach (var name in ListsOf(circle).ToList()) {
                if (SpiralDB.GetCombatTriggerList(name) is { Cheats.Count: > 0 } list) {
                    yield return (circle, list);
                }
            }
        }
    }

    /// <summary>
    /// The names of the trigger lists a participant has now: at first, the one its template names (a wizard has none).
    /// </summary>
    private List<string> ListsOf(CombatDuelSubCircle circle) {
        var id = circle.ParticipantObject.m_globalID.Full;
        if (!_lists.TryGetValue(id, out var lists)) {
            var name = circle.IsHumanPlayer
                ? null
                : (CoreObjectFactory.GetCoreTemplate(circle.ParticipantObject.m_templateID) as GameObjectTemplate)?
                    .m_behaviors?.OfType<NPCBehaviorTemplate>().Select(x => x.m_triggerList.ToString())
                    .FirstOrDefault(x => !string.IsNullOrEmpty(x));
            lists = name is null ? [] : [name];
            _lists[id] = lists;
            if (name is not null) {
                _listAdded[(id, ListKey(name))] = Math.Max(1, Round);
                if (SpiralDB.GetCombatTriggerList(name) is null) {
                    Logger.Debug("Duel {DuelId} | Slot {Slot} | Trigger list {List} has no cheats in SpiralDB.",
                        Logger.Args(duel.m_duelID.Full, circle.SlotIndex, name));
                }
            }
        }

        return lists;
    }

    private List<CombatDuelSubCircle> WizardsJoinedSinceLastRound() {
        var now = subCircles.Where(x => x.Occupied && x.AddedToDuel && x.IsHumanPlayer).ToList();
        var first = _wizardsSeen is null;
        var joined = first ? [] : now.Where(x => !_wizardsSeen.Contains(x.ParticipantObject.m_globalID.Full)).ToList();
        _wizardsSeen = [.. now.Select(x => x.ParticipantObject.m_globalID.Full)];

        return joined;
    }

    private bool Holds(CombatDuelSubCircle creature, CombatTriggerList list, CombatCheat cheat, int index) {
        var id = creature.ParticipantObject.m_globalID.Full;
        // Those standing against it and with it, looked up once and only when a condition asks.
        List<CombatDuelSubCircle> enemies = null, allies = null;
        List<CombatDuelSubCircle> Enemies() => enemies ??= LivingEnemies(creature).ToList();
        List<CombatDuelSubCircle> Allies() => allies ??= LivingAllies(creature).ToList();
        if (cheat.Times > 0 && _fired.GetValueOrDefault((id, list.Name, index)) >= cheat.Times) {
            return false;
        }

        if (cheat.TimesPerRound > 0 && _firedThisRound.GetValueOrDefault((id, list.Name, index)) is var (firedIn, count)
            && firedIn == Round && count >= cheat.TimesPerRound) {
            return false;
        }

        if (cheat.ForMobs.Count > 0 && !cheat.ForMobs.Contains(TemplateOf(creature))) {
            return false;
        }

        if (cheat.Lead && Allies().Any(x => x.SlotIndex < creature.SlotIndex
                                                          && ListsOf(x).Contains(list.Name, StringComparer.OrdinalIgnoreCase))) {
            return false;
        }

        // Within a repeating cycle, the round counts from the cycle's start (the flag counting below does not).
        var round = cheat.Period > 0 ? (Round - 1) % cheat.Period + 1 : Round;
        if (cheat.Rounds.Count > 0 && !cheat.Rounds.Contains(round)) {
            return false;
        }

        var flags = FlagsOf(creature);
        if (!string.IsNullOrEmpty(cheat.FromFlag)) {
            // Counted from the round after the flag was set: From rounds on (Every by default), then every Every.
            var first = cheat.From > 0 ? cheat.From : cheat.Every;
            if (!flags.TryGetValue(cheat.FromFlag, out var setIn) || Round < setIn + first
                || (cheat.Every > 0 && (Round - setIn - first) % cheat.Every != 0)) {
                return false;
            }
        }
        else if (cheat.Every > 0) {
            var from = cheat.From > 0 ? cheat.From : cheat.Every;
            if (round < from || (round - from) % cheat.Every != 0) {
                return false;
            }
        }
        else if (round < cheat.From) {
            return false;
        }

        if ((!string.IsNullOrEmpty(cheat.Flag) && !flags.ContainsKey(cheat.Flag))
            || cheat.Flags.Any(x => !flags.ContainsKey(x))
            || (!string.IsNullOrEmpty(cheat.NotFlag) && flags.ContainsKey(cheat.NotFlag))
            || cheat.NotFlags.Any(x => flags.ContainsKey(x))) {
            return false;
        }

        var health = creature.IsAlive ? creature.ParticipantGameStats.m_currentHitpoints / (double) MaxHealth(creature) : 0;
        if ((cheat.When != CheatEvent.HealthBelow && cheat.HealthBelow > 0 && health >= cheat.HealthBelow)
            || (cheat.HealthAbove > 0 && health < cheat.HealthAbove)) {
            return false;
        }

        if (cheat.WizardsAtLeast > 0 || cheat.WizardsAtMost > 0) {
            var wizards = Enemies().Count(x => x.IsHumanPlayer);
            if ((cheat.WizardsAtLeast > 0 && wizards < cheat.WizardsAtLeast) || (cheat.WizardsAtMost > 0 && wizards > cheat.WizardsAtMost)) {
                return false;
            }
        }

        if (cheat.EnemiesAtLeast > 0 && Enemies().Count < cheat.EnemiesAtLeast) {
            return false;
        }

        if ((cheat.WithEnemies.Count > 0 && !Enemies().Any(x => cheat.WithEnemies.Contains(TemplateOf(x))))
            || Enemies().Any(x => cheat.WithoutEnemies.Contains(TemplateOf(x)))) {
            return false;
        }

        if (cheat.HitBelow > 0 && _hitByMove.GetValueOrDefault(creature) >= cheat.HitBelow * MaxHealth(creature)) {
            return false;
        }

        // Damage that landed on it; for AllyDamaged, on its allies.
        if (cheat.HitSchools.Count > 0
            && !(cheat.When == CheatEvent.AllyDamaged ? Allies() : [creature])
                .Any(x => _hitSchools.TryGetValue(x, out var schools) && cheat.HitSchools.Any(schools.Contains))) {
            return false;
        }

        if (cheat.SideFallenAtLeast > 0 && _fallenByMove.GetValueOrDefault(creature.CurrentTeam) < cheat.SideFallenAtLeast) {
            return false;
        }

        if (cheat.DamageTaken > 0
            && _damageTaken.GetValueOrDefault(id) - _damageAtFire.GetValueOrDefault((id, list.Name, index)) < cheat.DamageTaken) {
            return false;
        }

        if (cheat.WithoutAllies.Count > 0 && Allies().Any(x => cheat.WithoutAllies.Contains(TemplateOf(x)))) {
            return false;
        }

        if (cheat.WithAllies.Count > 0 && !Allies().Any(x => cheat.WithAllies.Contains(TemplateOf(x)))) {
            return false;
        }

        if ((cheat.AlliesAtLeast >= 0 && Allies().Count < cheat.AlliesAtLeast) || (cheat.AlliesAtMost >= 0 && Allies().Count > cheat.AlliesAtMost)) {
            return false;
        }

        if (cheat.TeamFull is { } full && full != !HasOpenCircle(creature)) {
            return false;
        }

        if (cheat.AllyHealthBelow > 0 && !Allies().Append(creature)
                .Any(x => x.IsAlive && x.ParticipantGameStats.m_currentHitpoints < cheat.AllyHealthBelow * MaxHealth(x))) {
            return false;
        }

        if (cheat.EnemyHealthBelow > 0 || cheat.EnemyHealthAbove > 0) {
            // The weakest enemy by share: the one closest to falling.
            var weakest = Enemies().Select(x => x.ParticipantGameStats.m_currentHitpoints / (double) MaxHealth(x))
                .DefaultIfEmpty(0).Min();
            if ((cheat.EnemyHealthBelow > 0 && weakest >= cheat.EnemyHealthBelow) || (cheat.EnemyHealthAbove > 0 && weakest < cheat.EnemyHealthAbove)) {
                return false;
            }
        }

        if (cheat.EnemiesHaveEffects.Count > 0 || cheat.EnemiesLackEffects.Count > 0) {
            var onEnemies = Enemies().SelectMany(Carried).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if ((cheat.EnemiesHaveEffects.Count > 0 && !cheat.EnemiesHaveEffects.Any(onEnemies.Contains))
                || cheat.EnemiesLackEffects.Any(onEnemies.Contains)) {
                return false;
            }
        }

        if ((cheat.GlobalSpell != 0 && !GlobalIs(cheat.GlobalSpell)) || (cheat.NotGlobalSpell != 0 && GlobalIs(cheat.NotGlobalSpell))) {
            return false;
        }

        if (cheat.SideHasEffects.Count > 0 || cheat.SideLacksEffects.Count > 0) {
            var onSide = Allies().Append(creature).SelectMany(Carried).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if ((cheat.SideHasEffects.Count > 0 && !cheat.SideHasEffects.Any(onSide.Contains)) || cheat.SideLacksEffects.Any(onSide.Contains)) {
                return false;
            }
        }

        if (cheat.EncounterVars.Count > 0 && (ZoneState is null || !cheat.EncounterVars.All(ZoneState.IsVariableSetForAnyQuest))) {
            return false;
        }

        if (cheat.HasEffects.Count > 0 || cheat.LacksEffects.Count > 0) {
            var carried = Carried(creature);
            if ((cheat.HasEffects.Count > 0 && !cheat.HasEffects.Any(carried.Contains)) || cheat.LacksEffects.Any(carried.Contains)) {
                return false;
            }
        }

        if ((cheat.HasAtLeast.Count > 0 && !cheat.HasAtLeast.All(x => CountOf(creature, x.Key) >= x.Value))
            || cheat.HasFewerThan.Any(x => CountOf(creature, x.Key) >= x.Value)) {
            return false;
        }

        if (cheat.EnemyHasAtLeast.Count > 0
            && !Enemies().Any(x => cheat.EnemyHasAtLeast.All(kind => CountOf(x, kind.Key) >= kind.Value))) {
            return false;
        }

        if (cheat.SchoolPipsAtLeast.Count > 0 && (creature.CombatParticipant?.m_pipCount is not { } schoolPips
                || cheat.SchoolPipsAtLeast.Any(x => SchoolPips(schoolPips, x.Key) < x.Value))) {
            return false;
        }

        if (cheat.EnemiesTotalAtLeast.Any(kind => Enemies().Sum(x => CountOf(x, kind.Key)) < kind.Value)
            || cheat.SideTotalAtLeast.Any(kind => Allies().Append(creature).Where(x => x.IsAlive)
                                                      .Sum(x => CountOf(x, kind.Key)) < kind.Value)) {
            return false;
        }

        if (cheat.Positions.Count > 0 && !cheat.Positions.Contains(PositionOf(creature))) {
            return false;
        }

        if (cheat.Forms.Count > 0 && !cheat.Forms.Contains(creature.PolymorphSaved?.Form ?? 0)) {
            return false;
        }

        if (cheat.UndamagedLastRound && _lastDamagedRound.GetValueOrDefault(id, -1) == Round - 1) {
            return false;
        }

        if (cheat.UndamagedThisRound && _lastDamagedRound.GetValueOrDefault(id, -1) == Round) {
            return false;
        }

        if (cheat.EnemyPipsAtLeast > 0 && !Enemies().Any(x => PipsOf(x) >= cheat.EnemyPipsAtLeast)) {
            return false;
        }

        if (cheat.EnemyShadowPipsAtLeast > 0
            && !Enemies().Any(x => (x.CombatParticipant?.m_pipCount?.m_shadowPips ?? 0) >= cheat.EnemyShadowPipsAtLeast)) {
            return false;
        }

        if (cheat.ListRounds.Count > 0 && !cheat.ListRounds.Contains(Round - _listAdded.GetValueOrDefault((id, ListKey(list.Name)), 1) + 1)) {
            return false;
        }

        var shadow = creature.CombatParticipant;
        if ((cheat.ShadowPipsAtLeast > 0 && (shadow?.m_pipCount?.m_shadowPips ?? 0) < cheat.ShadowPipsAtLeast)
            || (cheat.BacklashAtLeast > 0 && (shadow?.m_backlash ?? 0) < cheat.BacklashAtLeast)
            || (cheat.ShadowCreature is { } hasCreature && hasCreature != (creature.ShadowCreature is not null))) {
            return false;
        }

        if (PipsOf(creature) is var pips && (pips < cheat.PipsAtLeast || (cheat.PipsIn.Count > 0 && !cheat.PipsIn.Contains(pips)))) {
            return false;
        }

        return cheat.Chance >= 1 || Random.Shared.NextDouble() < cheat.Chance;
    }

    /// <summary>
    /// Whether the participant who triggered a cheat meets its trigger conditions (with none, any or nobody does).
    /// </summary>
    private static bool TriggerHolds(CombatCheat cheat, CombatDuelSubCircle trigger) {
        if (cheat.TriggerHasEffects.Count == 0 && cheat.TriggerLacksEffects.Count == 0 && cheat.TriggerPositions.Count == 0
            && cheat.TriggerPipsAtLeast == 0 && cheat.TriggerWizard is null) {
            return true;
        }

        if (trigger?.ParticipantObject is null) {
            return false;
        }

        var carried = Carried(trigger);

        return (cheat.TriggerHasEffects.Count == 0 || cheat.TriggerHasEffects.Any(carried.Contains))
            && !cheat.TriggerLacksEffects.Any(carried.Contains)
            && (cheat.TriggerPositions.Count == 0 || cheat.TriggerPositions.Contains(PositionOf(trigger)))
            && PipsOf(trigger) >= cheat.TriggerPipsAtLeast
            && (cheat.TriggerWizard is not { } wizard || trigger.IsHumanPlayer == wizard);
    }

    /// <summary>
    /// A participant's position on its side: 0 for the first circle (the sun's, or the creatures' first) to 3.
    /// </summary>
    private static int PositionOf(CombatDuelSubCircle circle)
        => circle.SlotIndex % 4;

    /// <summary>
    /// The pips of a school (by name) a participant holds; none for a school that has no school pips.
    /// </summary>
    private static int SchoolPips(PipCount pips, string school)
        => SchoolPipIndex(school) is var index and >= 0 ? CombatPipPayment.GetSchoolPips(pips, index) : 0;

    /// <summary>
    /// Where a school's pips are kept (by name), or -1 for a school that has no school pips.
    /// </summary>
    private static int SchoolPipIndex(string school)
        => Enum.TryParse<Shared.Behaviors.MagicSchool>(school, true, out var parsed) && CombatPipPayment.IsSchoolPipSchool((uint) parsed)
            ? CombatPipPayment.SchoolIndexOf((uint) parsed)
            : -1;

    /// <summary>
    /// The pips a participant holds, a power pip counting two.
    /// </summary>
    private static int PipsOf(CombatDuelSubCircle circle)
        => circle.CombatParticipant?.m_pipCount is { } pips ? pips.m_genericPips + 2 * pips.m_powerPips : 0;

    /// <summary>
    /// How many of the participant's hanging effects are of this kind (see EffectKinds).
    /// </summary>
    private static int CountOf(CombatDuelSubCircle circle, string kind)
        => circle._hangingEffects?.Count(effect => EffectKinds(effect).Contains(kind, StringComparer.OrdinalIgnoreCase)) ?? 0;

    /// <returns>The cinematic time of what it did, or null when it did nothing (a summon with no open circle, a spell with
    /// nobody to cast at, or chances that all failed).</returns>
    private float? Fire(CombatResolver resolver, CombatDuelSubCircle creature, CombatTriggerList list, CombatCheat cheat, int index,
                        CombatDuelSubCircle trigger, QueuedCombatAction move, CombatActionListObj actions, float startTime) {
        var caster = cheat.Caster == 0
            ? creature
            : LivingAllies(creature).FirstOrDefault(x => TemplateOf(x) == cheat.Caster);
        if (caster is null || (!caster.IsAlive && !(caster == creature && cheat.When == CheatEvent.Defeated))) {
            return null;
        }

        var key = (creature.ParticipantObject.m_globalID.Full, list.Name, index);
        var line = cheat.Line;
        var time = 0f;
        var acted = false;
        CombatDuelSubCircle lastTarget = null;
        var cheatCaster = caster;
        foreach (var step in Chosen(cheat, _fired.GetValueOrDefault(key))) {
            if (step.Chance < 1 && Random.Shared.NextDouble() >= step.Chance) {
                continue;
            }

            // An action of another boss (a pair's second): cast by it, while it stands. One the trigger casts: a card of the
            // server's that the wizard played (a Blindfolded Hit).
            // At a round's start or end nobody triggered it: a random wizard plays the card.
            caster = step.ByTrigger ? (trigger is { IsAlive: true } ? trigger
                    : trigger is null ? RandomOf([.. LivingEnemies(creature).Where(x => x.IsHumanPlayer)]) : null)
                : step.Caster == 0 || TemplateOf(cheatCaster) == step.Caster
                    ? cheatCaster
                    : LivingAllies(creature).FirstOrDefault(x => TemplateOf(x) == step.Caster);
            if (caster is null) {
                continue;
            }

            if (step.Pass) {
                acted |= SetMove(resolver, creature, caster, step, trigger, move, later: true);

                continue;
            }

            if (step.Spawn != 0) {
                acted |= DuelActor.SpawnCheatCreatures(step.Spawn, caster, Math.Max(1, step.Count)) > 0;
            }

            if (step.Spell == 0) {
                continue;
            }

            if (SpellFactory.GetSpell(step.Spell) is null) {
                Logger.Warning("Combat trigger list {List}: cheat {Cheat} casts spell {Spell}, which is not a spell.",
                    Logger.Args(list.Name, cheat.Name, step.Spell));

                continue;
            }

            if (step.Instead) {
                acted |= SetMove(resolver, creature, caster, step, trigger, move, later: true);

                continue;
            }

            // Played by the wizards for each of them, every wizard casts it at themselves (a blessing for every wizard).
            var casts = step.ByTrigger && step.Target == CheatTarget.EachEnemy
                ? LivingEnemies(creature).Where(x => x.IsHumanPlayer && Fits(step, x)).Select(x => (By: x, At: x)).ToList()
                : Targets(step, creature, caster, trigger, move, lastTarget).Select(x => (By: caster, At: x)).ToList();
            foreach (var (by, target) in casts) {
                lastTarget = target;
                // Each cast is a spell of its own: a charm spent by one is not there for the next.
                var cast = resolver.AddInterrupt(by, target, SpellFactory.GetSpell(step.Spell), line, cheat.Sound, actions,
                                                 startTime + time);
                if (cast is { } castTime) {
                    time += castTime;
                    line = null;
                    acted = true;
                }
            }
        }

        caster = cheatCaster;

        // A cheat that casts or summons did nothing when none of that happened; one that only says a line and sets flags
        // always does.
        if (!acted && cheat.Actions.Any(Acts)) {
            return null;
        }

        foreach (var step in cheat.Actions) {
            if (!string.IsNullOrEmpty(step.SetFlag)) {
                FlagsOf(creature)[step.SetFlag] = Round;
            }

            if (!string.IsNullOrEmpty(step.ClearFlag)) {
                FlagsOf(creature).Remove(step.ClearFlag);
            }

            if (step.ShadowPips != 0 && caster.CombatParticipant?.m_pipCount is { } pips) {
                pips.m_shadowPips = (byte) Math.Clamp(pips.m_shadowPips + step.ShadowPips, 0, byte.MaxValue);
            }

            if (step.SchoolPips.Count > 0 && caster.CombatParticipant?.m_pipCount is { } held) {
                foreach (var (school, change) in step.SchoolPips) {
                    if (SchoolPipIndex(school) is var slot and >= 0) {
                        CombatPipPayment.SetSchoolPips(held, slot,
                            (byte) Math.Clamp(CombatPipPayment.GetSchoolPips(held, slot) + change, 0, byte.MaxValue));
                    }
                }
            }
        }

        // A line not spoken with a cast is spoken alone.
        if (!string.IsNullOrEmpty(line)) {
            time += resolver.AddInterrupt(caster, null, null, line, cheat.Sound, actions, startTime + time) ?? 0;
        }

        _fired[key] = _fired.GetValueOrDefault(key) + 1;
        var (lastRound, inRound) = _firedThisRound.GetValueOrDefault(key);
        _firedThisRound[key] = (Round, lastRound == Round ? inRound + 1 : 1);
        _damageAtFire[key] = _damageTaken.GetValueOrDefault(key.Item1);
        Logger.Debug("Duel {DuelId} | Round {Round} | Slot {Slot} | Cheat {List}/{Cheat} fired ({Trigger}).",
            Logger.Args(duel.m_duelID.Full, Round, caster.SlotIndex, list.Name,
                string.IsNullOrEmpty(cheat.Name) ? index.ToString() : cheat.Name,
                trigger is null ? cheat.When.ToString() : $"{cheat.When}, slot {trigger.SlotIndex}"));

        return time;
    }

    /// <summary>
    /// Sets the caster's own move to the step's spell (or a pass): this round's if its turn is still to come, else, when
    /// <paramref name="later"/>, the next round's.
    /// </summary>
    private bool SetMove(CombatResolver resolver, CombatDuelSubCircle creature, CombatDuelSubCircle caster, CheatAction step,
                         CombatDuelSubCircle trigger, QueuedCombatAction move, bool later) {
        var target = step.Pass ? null : Targets(step, creature, caster, trigger, move).FirstOrDefault();
        if (!step.Pass && target is null) {
            return false;
        }

        if (resolver.ReplaceMove(caster, step.Pass ? null : SpellFactory.GetSpell(step.Spell), target)) {
            return true;
        }

        if (later) {
            _nextMoves.Add((creature, caster, step, trigger, move));
        }

        return later;
    }

    private static bool Acts(CheatAction step)
        => step.Spell != 0 || step.Spawn != 0 || step.Pass;

    /// <summary>
    /// The casting, summoning and passing actions a firing does: all of them; with Cycle the next in turn; with Pick that
    /// many, chosen by weight.
    /// </summary>
    /// <param name="fired">How many times the cheat has fired before.</param>
    private static List<CheatAction> Chosen(CombatCheat cheat, int fired) {
        var acts = cheat.Actions.Where(Acts).ToList();
        if (acts.Count == 0) {
            return acts;
        }

        if (cheat.Cycle) {
            return [acts[fired % acts.Count]];
        }

        if (cheat.Pick <= 0 || cheat.Pick >= acts.Count) {
            return acts;
        }

        var left = acts.ToList();
        var chosen = new List<CheatAction>();
        while (chosen.Count < cheat.Pick && left.Count > 0) {
            var roll = Random.Shared.NextDouble() * left.Sum(x => Math.Max(0, x.Weight));
            var pick = left.FirstOrDefault(x => (roll -= Math.Max(0, x.Weight)) < 0) ?? left[^1];
            chosen.Add(pick);
            left.Remove(pick);
        }

        // In the order the spec gives them.
        return [.. acts.Where(chosen.Contains)];
    }

    private IEnumerable<CombatDuelSubCircle> Targets(CheatAction step, CombatDuelSubCircle creature, CombatDuelSubCircle caster,
                                                     CombatDuelSubCircle trigger, QueuedCombatAction move,
                                                     CombatDuelSubCircle lastTarget = null) {
        var enemies = LivingEnemies(caster).ToList();
        var allies = LivingAllies(caster).ToList();
        // A random pick is drawn among those the action's TargetHas and TargetLacks keep (a form not yet given out).
        CombatDuelSubCircle Pick(List<CombatDuelSubCircle> from) => RandomOf([.. from.Where(x => Fits(step, x))]);
        var triggerOrAny = trigger is { IsAlive: true } ? trigger : Pick(enemies);

        // The one enemy the triggering spell reached; its caster when it reached several, or the cheating side.
        var reached = move?.TargetSlots.Select(slot => enemies.FirstOrDefault(x => x.SlotIndex == slot)).ToList() ?? [];
        var recipient = reached.Count == 1 && reached[0] is not null ? reached[0] : triggerOrAny;

        // The enemy who has dealt the creature the most damage this duel.
        var id = creature.ParticipantObject.m_globalID.Full;
        var threat = enemies.Where(x => _damageDone.ContainsKey((id, x)))
            .OrderByDescending(x => _damageDone[(id, x)]).FirstOrDefault() ?? Pick(enemies);

        IEnumerable<CombatDuelSubCircle> targets = step.Target switch {
            CheatTarget.Self => [caster],
            CheatTarget.Creature => [creature.IsAlive ? creature : null],
            CheatTarget.Trigger => [triggerOrAny],
            CheatTarget.Recipient => [recipient],
            CheatTarget.Threat => [threat],
            CheatTarget.RandomEnemy => [Pick(enemies)],
            CheatTarget.EachEnemy => enemies.Where(x => PositionOf(x) != step.Position),
            CheatTarget.EnemyAt => [enemies.FirstOrDefault(x => PositionOf(x) == step.Position)],
            CheatTarget.WeakestEnemy => [enemies.OrderBy(x => x.ParticipantGameStats.m_currentHitpoints).FirstOrDefault()],
            CheatTarget.QueuedAoE => [Pick([.. _queuedAoE.Where(enemies.Contains)])],
            CheatTarget.MostBlades => [enemies.Select(x => (Enemy: x, Blades: CountOf(x, step.Effect)))
                .Where(x => x.Blades > 0).OrderByDescending(x => x.Blades).Select(x => x.Enemy).FirstOrDefault() ?? Pick(enemies)],
            CheatTarget.ReachedAlly => [move?.TargetSlots.Select(slot => allies.Append(caster).FirstOrDefault(x => x.SlotIndex == slot))
                .FirstOrDefault(x => x is not null) ?? caster],
            CheatTarget.SameTarget => [lastTarget is { IsAlive: true } ? lastTarget : null],
            CheatTarget.Mover => [move?.SpellCaster is { IsAlive: true } mover ? mover : null],
            CheatTarget.LastAttacker => [_lastAttacker.GetValueOrDefault(id) is { IsAlive: true } last && enemies.Contains(last)
                ? last : null],
            CheatTarget.RandomAlly => [Pick(allies) ?? caster],
            CheatTarget.RandomOfSide => [Pick([.. allies.Append(caster)])],
            CheatTarget.MostPips => [enemies.OrderByDescending(PipsOf).FirstOrDefault()],
            CheatTarget.ShadowTarget => [caster.ShadowTarget is { IsAlive: true } marked && enemies.Contains(marked) ? marked : Pick(enemies)],
            CheatTarget.EachAlly => step.Ally == 0 ? allies : allies.Where(x => TemplateOf(x) == step.Ally),
            // A fallen one when none stands, so a heal can raise it again (a boss healed back by its partner).
            CheatTarget.Ally => [allies.FirstOrDefault(x => TemplateOf(x) == step.Ally)
                                 ?? subCircles.FirstOrDefault(x => x.Occupied && x.AddedToDuel && x != caster
                                                                   && x.CurrentTeam == caster.CurrentTeam && TemplateOf(x) == step.Ally)],
            CheatTarget.WeakestAlly => [allies.Append(caster).Where(x => x.IsAlive)
                .OrderBy(x => x.ParticipantGameStats.m_currentHitpoints / (double) MaxHealth(x)).FirstOrDefault()],
            _ => [],
        };

        return targets.Where(x => x is not null && Fits(step, x));
    }

    /// <summary>
    /// Whether a target is what the action's WizardsOnly, TargetHas and TargetLacks ask.
    /// </summary>
    private static bool Fits(CheatAction step, CombatDuelSubCircle target) {
        if (step.WizardsOnly && !target.IsHumanPlayer) {
            return false;
        }

        if (step.TargetHas.Count == 0 && step.TargetLacks.Count == 0) {
            return true;
        }

        var carried = Carried(target);

        return (step.TargetHas.Count == 0 || step.TargetHas.Any(carried.Contains)) && !step.TargetLacks.Any(carried.Contains);
    }

    /// <summary>
    /// One of them at random, or null for none.
    /// </summary>
    private static CombatDuelSubCircle RandomOf(List<CombatDuelSubCircle> from)
        => from.Count == 0 ? null : from[Random.Shared.Next(from.Count)];

    private IEnumerable<CombatDuelSubCircle> LivingEnemies(CombatDuelSubCircle creature)
        => subCircles.Where(x => x.Occupied && x.AddedToDuel && x.IsAlive && x.CurrentTeam != creature.CurrentTeam);

    private IEnumerable<CombatDuelSubCircle> LivingAllies(CombatDuelSubCircle creature)
        => subCircles.Where(x => x != creature && x.Occupied && x.AddedToDuel && x.IsAlive && x.CurrentTeam == creature.CurrentTeam);

    private bool HasOpenCircle(CombatDuelSubCircle creature)
        => subCircles.Any(x => !x.Occupied && x.SlotType == creature.SlotType);

    /// <summary>
    /// A creature's flags: its own, and, under the names "team:...", those its whole side shares.
    /// </summary>
    private FlagView FlagsOf(CombatDuelSubCircle creature) {
        var id = creature.ParticipantObject.m_globalID.Full;
        if (!_flags.TryGetValue(id, out var own)) {
            own = new(StringComparer.OrdinalIgnoreCase);
            _flags[id] = own;
        }

        // A side's shared flags are kept under a key no global ID takes: the side's number.
        var side = (ulong) creature.OccupiedTeam;
        if (!_flags.TryGetValue(side, out var team)) {
            team = new(StringComparer.OrdinalIgnoreCase);
            _flags[side] = team;
        }

        return new FlagView(own, team);
    }

    private readonly struct FlagView(Dictionary<string, int> own, Dictionary<string, int> team) {

        private Dictionary<string, int> For(string name)
            => name.StartsWith("team:", StringComparison.OrdinalIgnoreCase) ? team : own;

        public int this[string name] {
            set => For(name)[name] = value;
        }

        public bool TryGetValue(string name, out int round) => For(name).TryGetValue(name, out round);

        public bool ContainsKey(string name) => For(name).ContainsKey(name);

        public bool Remove(string name) => For(name).Remove(name);

    }

    // List names match whatever their case (a spell may name a list in another case than SpiralDB keeps it in).
    private static string ListKey(string name)
        => name.ToLowerInvariant();

    private static uint TemplateOf(CombatDuelSubCircle circle)
        => (uint) circle.ParticipantObject.m_templateID.Full;

    private static int MaxHealth(CombatDuelSubCircle circle)
        => Math.Max(1, circle.ParticipantGameStats?.m_baseHitpoints ?? 1);

    /// <summary>
    /// Whether an enemy's cast is one the cheat watches for (<see cref="CombatCheat.Casts"/>, <see cref="CombatCheat.OnSelf"/>,
    /// <see cref="CombatCheat.SingleTarget"/>).
    /// </summary>
    private static bool HasCastFilter(CombatCheat cheat)
        => cheat.Casts.Count > 0 || cheat.ExceptCasts.Count > 0 || cheat.CastsCount.Count > 0 || cheat.CastsPipsAtLeast > 0
           || cheat.CastsPipsBelow > 0 || cheat.CastsOwnSchool is not null
           || cheat.OnSelf is not null
           || cheat.OnAllies || cheat.SingleTarget || cheat.MultiTarget || cheat.OnCaster is not null || cheat.OnMobs.Count > 0;

    private bool CastMatches(CombatCheat cheat, QueuedCombatAction move, CombatDuelSubCircle creature) {
        if ((cheat.OnSelf is { } onSelf && onSelf != move.TargetSlots.Contains(creature.SlotIndex))
            || (cheat.SingleTarget && move.TargetSlots.Count != 1)) {
            return false;
        }

        if ((cheat.MultiTarget && move.TargetSlots.Count < 2)
            || (cheat.OnCaster is { } onCaster && onCaster != move.TargetSlots.Contains(move.SpellCaster.SlotIndex))) {
            return false;
        }

        if (cheat.OnMobs.Count > 0 && !move.TargetSlots.Any(slot => subCircles.Any(
                x => x.SlotIndex == slot && x.Occupied && x.CurrentTeam == creature.CurrentTeam && cheat.OnMobs.Contains(TemplateOf(x))))) {
            return false;
        }

        if (cheat.OnAllies && !move.TargetSlots.Any(slot => subCircles.Any(
                x => x.SlotIndex == slot && x.Occupied && x.CurrentTeam == creature.CurrentTeam))) {
            return false;
        }

        if ((cheat.CastsPipsAtLeast > 0 && move.Spell.m_pipCost.m_spellRank < cheat.CastsPipsAtLeast)
            || (cheat.CastsPipsBelow > 0 && move.Spell.m_pipCost.m_spellRank >= cheat.CastsPipsBelow)) {
            return false;
        }

        var template = move.SpellTemplate;
        // The caster's own school against the spell's (a wizard's Fire spell, or another school's).
        if (cheat.CastsOwnSchool is { } own) {
            var school = MagicSchools.GetMagicSchool((uint) (move.SpellCaster.CombatParticipant?.m_primaryMagicSchoolID ?? 0))?.m_schoolName;
            if (template is null || school is null
                || own != string.Equals(school.ToString(), template.m_sMagicSchoolName.ToString(), StringComparison.OrdinalIgnoreCase)) {
                return false;
            }
        }

        if (cheat.CastsCount.Count > 0) {
            var kinds = Effects(template?.m_effects).Select(x => EffectKinds(x).ToHashSet(StringComparer.OrdinalIgnoreCase)).ToList();
            if (!cheat.CastsCount.All(x => kinds.Count(k => k.Contains(x.Key)) == x.Value)) {
                return false;
            }
        }

        if (cheat.Casts.Count == 0 && cheat.ExceptCasts.Count == 0) {
            return true;
        }

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            move.Spell.m_templateID.ToString(),
            template is null ? "" : template.m_sTypeName.ToString(),
            template is null ? "" : template.m_sMagicSchoolName.ToString(),
            template is null ? "" : SpellFactory.GetBaseSpellName(move.Spell.m_templateID) ?? "",
        };
        names.UnionWith(Effects(template?.m_effects).SelectMany(EffectKinds));
        // An enchanted card goes by its enchantment's ID too.
        if (move.Spell.m_enchantment != 0) {
            names.Add(move.Spell.m_enchantment.ToString());
        }

        // A shadow spell: one that costs shadow pips, or holds a shadow wrapper.
        if (move.Spell.m_pipCost?.m_shadowPips > 0 || Effects(template?.m_effects).Any(x => x is ShadowSpellEffect)) {
            names.Add("Shadow");
        }

        return (cheat.Casts.Count == 0 || cheat.Casts.Any(names.Contains)) && !cheat.ExceptCasts.Any(names.Contains);
    }

    /// <summary>
    /// Whether the global in play is one of this spell's effects.
    /// </summary>
    private bool GlobalIs(uint spellTemplateId) {
        var global = duel.m_duelModifier?.m_battlefieldEffects?.FirstOrDefault();
        var template = CoreObjectFactory.GetCoreTemplate(spellTemplateId) as SpellTemplate;
        if (global is null || template is null) {
            return false;
        }

        return Effects(template.m_effects).Any(x => ReferenceEquals(x, global)
            || (x.m_effectTarget == kEffectTarget.kGlobal && x.m_effectType == global.m_effectType
                && x.m_effectParam == global.m_effectParam && x.m_sDamageType == global.m_sDamageType));
    }

    /// <summary>
    /// Every effect of a spell, with those nested in random, variable, list, conditional, shadow and target-count effects.
    /// </summary>
    internal static IEnumerable<SpellEffect> Effects(IEnumerable<SpellEffect> effects) => CombatEnchantments.Walk(effects);

    /// <summary>
    /// The names a spell effect, cast or hanging, goes by in a cheat: the spell that placed it; Blade, Weakness and Charm;
    /// Trap, Shield and Ward (with their school, "Blade:All"); Dispel, Accuracy, Prism, Global; DoT, HoT, Heal, Damage,
    /// Minion, Pacify, Taunt.
    /// </summary>
    private static IEnumerable<string> EffectKinds(SpellEffect effect) {
        // The spell that placed a hanging effect names it too (a boss's own "lock" traps).
        if (effect.m_spellTemplateID != 0) {
            yield return effect.m_spellTemplateID.ToString();
        }

        // Charms and wards go by their school too ("Blade:All", a universal blade; "Trap:Fire").
        if (CombatHangingEffects.IsCharm(effect)) {
            var kind = CombatHangingEffects.IsHarmful(effect) ? "Weakness" : "Blade";
            yield return "Charm";
            yield return kind;
            yield return $"{kind}:{effect.m_sDamageType}";
        }

        if (CombatHangingEffects.IsWard(effect)) {
            var kind = CombatHangingEffects.IsHarmful(effect) ? "Trap" : "Shield";
            yield return "Ward";
            yield return kind;
            yield return $"{kind}:{effect.m_sDamageType}";
        }

        if (effect.m_effectType == kSpellEffects.kDispel) {
            yield return "Dispel";
        }

        if (effect.m_effectType == kSpellEffects.kModifyAccuracy) {
            yield return "Accuracy";
        }

        // A prism turns the damage its carrier takes to another school.
        if (effect.m_effectType == kSpellEffects.kModifyIncomingDamageType) {
            yield return "Prism";
        }

        if (effect.m_effectTarget == kEffectTarget.kGlobal) {
            yield return "Global";
        }

        switch (effect.m_effectType) {
            case kSpellEffects.kDamageOverTime:
                yield return "DoT";
                break;
            case kSpellEffects.kHealOverTime:
                yield return "HoT";
                break;
            case kSpellEffects.kHeal:
            case kSpellEffects.kHealPercent:
                yield return "Heal";
                break;
            case kSpellEffects.kDamage:
            case kSpellEffects.kDamagePerTotalPipPower:
            case kSpellEffects.kMaxHealthDamage:
                yield return "Damage";
                break;
            case kSpellEffects.kSummonCreature:
                yield return "Minion";
                break;
            case kSpellEffects.kPacify:
                yield return "Pacify";
                break;
            case kSpellEffects.kTaunt:
                yield return "Taunt";
                break;
        }
    }

}
