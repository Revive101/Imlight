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
 * COMBAT TRIGGER LIST
 * ========================================================================
 *
 * PURPOSE:
 * A creature's cheats: what it watches for in a duel, and what it says and casts when that happens.
 *
 * USAGE EXAMPLE:
 * SpiralDB's CombatTriggers/combattriggers_notrapheal.json is the list a creature names in its template's
 * NPCBehavior m_triggerList ("NoTrapHeal"). CombatCheats reads it through SpiralDB.GetCombatTriggerList.
 *
 * NOTE:
 * The client names the list but never holds it: the cheats themselves were the server's.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 12/11/2026
 */

using System;
using System.Collections.Generic;

namespace Imlight.CoreLib.WizardData.Models.World;

public class CombatTriggerList {

    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public List<CombatCheat> Cheats { get; set; } = [];
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedAt { get; set; } = DateTime.UtcNow;
    public string CreatedBy { get; set; } = Environment.UserName;
    public string ModifiedBy { get; set; } = Environment.UserName;

}

/// <summary>
/// One cheat: the moment it is checked at, the conditions it needs, and what it does. Every condition left at its default
/// is not checked.
/// </summary>
public class CombatCheat {

    /// <summary>A label for the logs.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>Cheats of one group are alternatives: at any moment, only the first of them that fires does.</summary>
    public string Group { get; set; } = string.Empty;

    /// <summary>Only these creatures (template IDs) play this cheat: in a list several bosses share, the one it belongs
    /// to.</summary>
    public List<uint> ForMobs { get; set; } = [];

    /// <summary>Only the first standing creature of its side that carries this list (the lowest circle) plays this cheat:
    /// one answer for a side whose creatures share a list.</summary>
    public bool Lead { get; set; }

    /// <summary>Counts rounds within a cycle this long that starts over (14: round 15 is the cycle's round 1), for
    /// <see cref="Rounds"/>, <see cref="Every"/> and <see cref="From"/>; 0 for none.</summary>
    public int Period { get; set; }

    /// <summary>The moment the cheat is checked at.</summary>
    public CheatEvent When { get; set; } = CheatEvent.RoundStart;

    /// <summary>The rounds it may fire in (round 1 is the first).</summary>
    public List<int> Rounds { get; set; } = [];

    /// <summary>Fires every this many rounds from <see cref="From"/>. Zero for every round.</summary>
    public int Every { get; set; }

    /// <summary>The first round of <see cref="Every"/>; it defaults to <see cref="Every"/> itself (every 3 rounds: 3, 6, 9).
    /// Without Every, the first round it may fire in ("after the second round": 3). With <see cref="FromFlag"/>, how many
    /// rounds after the flag's.</summary>
    public int From { get; set; }

    /// <summary>Counts <see cref="From"/> and <see cref="Every"/> from the round this flag was set in, and fires only while it
    /// is set.</summary>
    public string FromFlag { get; set; } = string.Empty;

    /// <summary>For a cheat a move sets off: what the move's spell must be, any of these. A spell type as the client names it (Charm, Ward,
    /// Jinx, Curse, Heal, Damage, AOE, Aura, Global, Steal, Polymorph, Manipulation), an effect kind (Blade, Weakness, Charm,
    /// Trap, Shield, Ward, with a school or not, "Trap:Fire"; Prism, Dispel, Accuracy, DoT, HoT, Heal, Damage, Minion,
    /// Pacify, Taunt, Global), Shadow (a spell that costs shadow pips or holds a shadow effect), a school (Fire), a spell's
    /// name (Berserk), or a spell's template ID (an enchanted card's enchantment's too).</summary>
    public List<string> Casts { get; set; } = [];

    /// <summary>For a cheat a move sets off: true, only a spell that reached the cheating creature; false, only one that
    /// did not (a spell at another brother).</summary>
    public bool? OnSelf { get; set; }

    /// <summary>For a cheat a move sets off: what the move's spell must not be (as <see cref="Casts"/>; drain spells).</summary>
    public List<string> ExceptCasts { get; set; } = [];

    /// <summary>For a cheat a move sets off: true, only a spell of its caster's own school; false, only one of another
    /// school (a Fire wizard's Lifeblade); unset, either.</summary>
    public bool? CastsOwnSchool { get; set; }

    /// <summary>For a cheat a move sets off: only a spell of at least this many pips.</summary>
    public int CastsPipsAtLeast { get; set; }

    /// <summary>For a cheat a move sets off: only a spell of fewer than this many pips (3: "too small"); 0 for any.</summary>
    public int CastsPipsBelow { get; set; }

    /// <summary>For a cheat a move sets off: how many effects of each kind the spell carries, exactly ({ Blade = 2 }: a
    /// double blade).</summary>
    public Dictionary<string, int> CastsCount { get; set; } = [];

    /// <summary>For a cheat a move sets off: only a spell that reached one of these creatures (template IDs) of its side.</summary>
    public List<uint> OnMobs { get; set; } = [];

    /// <summary>For a cheat a move sets off: only a spell that reached the creature or one of its allies.</summary>
    public bool OnAllies { get; set; }

    /// <summary>For a cheat a move sets off: only a spell that reached several participants (an all-enemies spell).</summary>
    public bool MultiTarget { get; set; }

    /// <summary>For a cheat a move sets off: true, only a spell that reached the one who cast it (a heal on themselves);
    /// false, only one that did not (a charm on a teammate).</summary>
    public bool? OnCaster { get; set; }

    /// <summary>For a cheat a move sets off: only a spell that reached one participant (a trap on one, not Windstorm).</summary>
    public bool SingleTarget { get; set; }

    /// <summary>For AllyDefeated, AllyCasts and AllyShadowEnds: only these creatures (template IDs).</summary>
    public List<uint> Allies { get; set; } = [];

    /// <summary>Health under this share of the maximum (0.5 for half). For HealthBelow, the share whose crossing fires it.</summary>
    public double HealthBelow { get; set; }

    /// <summary>Health at or above this share of the maximum.</summary>
    public double HealthAbove { get; set; }

    /// <summary>Some living ally, or the creature itself, has health under this share of its maximum.</summary>
    public double AllyHealthBelow { get; set; }

    /// <summary>The weakest living enemy (by share of its maximum) has health under this share.</summary>
    public double EnemyHealthBelow { get; set; }

    /// <summary>The weakest living enemy (by share of its maximum) has health at or above this share.</summary>
    public double EnemyHealthAbove { get; set; }

    /// <summary>Hanging effects some living enemy must carry, any of these (as <see cref="HasEffects"/>).</summary>
    public List<string> EnemiesHaveEffects { get; set; } = [];

    /// <summary>Hanging effects no living enemy may carry.</summary>
    public List<string> EnemiesLackEffects { get; set; } = [];

    /// <summary>At least this many wizards (not minions) standing against it; 0 for any.</summary>
    public int WizardsAtLeast { get; set; }

    /// <summary>At most this many wizards standing against it; 0 for any.</summary>
    public int WizardsAtMost { get; set; }

    /// <summary>At least this many standing against it, wizards and minions alike; 0 for any.</summary>
    public int EnemiesAtLeast { get; set; }

    /// <summary>One of these creatures (template IDs) stands against it: a helper fighting for the wizards.</summary>
    public List<uint> WithEnemies { get; set; } = [];

    /// <summary>None of these creatures (template IDs) stands against it.</summary>
    public List<uint> WithoutEnemies { get; set; } = [];

    /// <summary>For Damaged: only once the creature has taken this much damage since the cheat last fired (or the duel
    /// began).</summary>
    public int DamageTaken { get; set; }

    /// <summary>For a cheat a move sets off: the move took less than this share of the creature's maximum health from it
    /// (0.5: a hit under half; none at all counts).</summary>
    public double HitBelow { get; set; }

    /// <summary>For a cheat a move sets off: the move's damage landed on it (for AllyDamaged, on an ally) in one of these
    /// schools, as its prisms made it ("Life"): "damaged by Fire", not "attacked with a Fire spell".</summary>
    public List<string> HitSchools { get; set; } = [];

    /// <summary>One of these creatures (template IDs) must still stand on its side: a cheat that ends when it falls (several
    /// IDs for the versions of one creature, a challenge mode's).</summary>
    public List<uint> WithAllies { get; set; } = [];

    /// <summary>None of these creatures (template IDs) may still stand on its side: a boss that takes over once those
    /// before it have fallen.</summary>
    public List<uint> WithoutAllies { get; set; } = [];

    /// <summary>At least this many living allies beside the creature itself; -1 for any.</summary>
    public int AlliesAtLeast { get; set; } = -1;

    /// <summary>At most this many living allies beside the creature itself; -1 for any.</summary>
    public int AlliesAtMost { get; set; } = -1;

    /// <summary>True: only when its side has no open circle. False: only when it has one.</summary>
    public bool? TeamFull { get; set; }

    /// <summary>Hanging effects the creature must carry, any of these: Blade, Weakness, Charm, Trap, Shield, Ward (with a
    /// school or not, "Blade:All"), Prism, Dispel, Accuracy, DoT, HoT, Aura (its aura), Polymorph (its form, or the form's
    /// template ID), or the template ID of the spell that placed it.</summary>
    public List<string> HasEffects { get; set; } = [];

    /// <summary>Hanging effects the creature must not carry, none of these.</summary>
    public List<string> LacksEffects { get; set; } = [];

    /// <summary>Hanging effects someone of its side (the creature or a living ally) must carry, any of these.</summary>
    public List<string> SideHasEffects { get; set; } = [];

    /// <summary>Hanging effects no one of its side may carry.</summary>
    public List<string> SideLacksEffects { get; set; } = [];

    /// <summary>
    /// Encounter variables that must be on in the duel's zone, each of them, for any quest: a choice made before the
    /// fight, such as a page placed in a journal.
    /// </summary>
    public List<string> EncounterVars { get; set; } = [];

    /// <summary>For a cheat a move sets off: hanging effects the creature carried before the move (a trap its hit used up).</summary>
    public List<string> HadEffects { get; set; } = [];

    /// <summary>For a cheat a move sets off: hanging effects the creature did not carry before the move.</summary>
    public List<string> LackedEffects { get; set; } = [];

    /// <summary>For a cheat a move sets off: hanging effects the creature carried exactly so many of before the move, each
    /// kind (those the move used up count).</summary>
    public Dictionary<string, int> HadExactly { get; set; } = [];

    /// <summary>For a cheat a move sets off: hanging effects the participant who triggered it carried exactly so many of
    /// before the move, each kind.</summary>
    public Dictionary<string, int> TriggerHadExactly { get; set; } = [];

    /// <summary>The global in play must be this spell's (template ID).</summary>
    public uint GlobalSpell { get; set; }

    /// <summary>The global in play must not be this spell's: someone replaced it, or there is none.</summary>
    public uint NotGlobalSpell { get; set; }

    /// <summary>Hanging effects the participant who triggered it must carry, any of these.</summary>
    public List<string> TriggerHasEffects { get; set; } = [];

    /// <summary>Hanging effects the participant who triggered it must not carry.</summary>
    public List<string> TriggerLacksEffects { get; set; } = [];

    /// <summary>The participant who triggered it must hold at least this many pips (a power pip counts two); 0 for any.</summary>
    public int TriggerPipsAtLeast { get; set; }

    /// <summary>For a cheat a move sets off: true, only a wizard's move (not a minion's); false, only a minion's; unset,
    /// either.</summary>
    public bool? TriggerWizard { get; set; }

    /// <summary>The positions (0 for the first, the sun's, to 3) the participant who triggered it must stand in.</summary>
    public List<int> TriggerPositions { get; set; } = [];

    /// <summary>The positions (0 for the first to 3) the creature must stand in: one of several alike creatures whose
    /// cheats differ by circle.</summary>
    public List<int> Positions { get; set; } = [];

    /// <summary>The creature must hold at least this many pips (a power pip counts two); 0 for any.</summary>
    public int PipsAtLeast { get; set; }

    /// <summary>The form the creature must be polymorphed into, one of these (polymorph template IDs; 0: not polymorphed). A
    /// boss whose forms share its list cheats as the form it is in.</summary>
    public List<uint> Forms { get; set; } = [];

    /// <summary>True: only when the creature took no damage in the round before this one.</summary>
    public bool UndamagedLastRound { get; set; }

    /// <summary>True: only when the creature has taken no damage this round (for RoundEnd).</summary>
    public bool UndamagedThisRound { get; set; }

    /// <summary>For a cheat a move sets off: only a move the creature made itself (the boss whose attack felled a wizard).</summary>
    public bool BySelf { get; set; }

    /// <summary>For a cheat a move sets off: at least this many of the creature's side (it too) fell to the move.</summary>
    public int SideFallenAtLeast { get; set; }

    /// <summary>The creature's pips (a power pip counts two) must be one of these (an odd count: 5 and 7).</summary>
    public List<int> PipsIn { get; set; } = [];

    /// <summary>Hanging effects the creature must carry at least so many of, each kind (four Blades: a gambit).</summary>
    public Dictionary<string, int> HasAtLeast { get; set; } = [];

    /// <summary>Hanging effects the creature must carry fewer than so many of, each kind.</summary>
    public Dictionary<string, int> HasFewerThan { get; set; } = [];

    /// <summary>Some enemy must hold at least this many pips (a power pip counts two); 0 for any.</summary>
    public int EnemyPipsAtLeast { get; set; }

    /// <summary>Hanging effects some one enemy must carry at least so many of, each kind (two Weaknesses on a wizard).</summary>
    public Dictionary<string, int> EnemyHasAtLeast { get; set; } = [];

    /// <summary>Hanging effects the enemies must carry at least so many of between them, each kind (four blades over the
    /// wizards).</summary>
    public Dictionary<string, int> EnemiesTotalAtLeast { get; set; } = [];

    /// <summary>Hanging effects the creature's side (itself too) must carry at least so many of between them, each
    /// kind.</summary>
    public Dictionary<string, int> SideTotalAtLeast { get; set; } = [];

    /// <summary>Some enemy must hold at least this many shadow pips; 0 for any.</summary>
    public int EnemyShadowPipsAtLeast { get; set; }

    /// <summary>The creature must hold at least this many shadow pips; 0 for any.</summary>
    public int ShadowPipsAtLeast { get; set; }

    /// <summary>School pips the creature must hold at least so many of, each school ({ Fire = 2 }).</summary>
    public Dictionary<string, int> SchoolPipsAtLeast { get; set; } = [];

    /// <summary>The creature's backlash must be at least this; 0 for any.</summary>
    public int BacklashAtLeast { get; set; }

    /// <summary>True: only while the creature has a shadow creature out; false: only while it has none.</summary>
    public bool? ShadowCreature { get; set; }

    /// <summary>The round of this list's own time it must be, one of these: 1 for the round the list was added in (a spell's
    /// list counts from its cast; a creature's own, from its first round).</summary>
    public List<int> ListRounds { get; set; } = [];

    /// <summary>A flag that must be set (by an action of one of the creature's cheats). A flag named "team:..." belongs to
    /// the creature's whole side, so a fight's bosses share it.</summary>
    public string Flag { get; set; } = string.Empty;

    /// <summary>More flags that must all be set.</summary>
    public List<string> Flags { get; set; } = [];

    /// <summary>A flag that must not be set.</summary>
    public string NotFlag { get; set; } = string.Empty;

    /// <summary>More flags that must not be set, none of them.</summary>
    public List<string> NotFlags { get; set; } = [];

    /// <summary>The chance it fires when everything else holds.</summary>
    public double Chance { get; set; } = 1.0;

    /// <summary>How many times it may fire in a duel; 0 for no limit.</summary>
    public int Times { get; set; }

    /// <summary>How many times it may fire in a round; 0 for no limit.</summary>
    public int TimesPerRound { get; set; }

    /// <summary>Who acts: 0 for the creature itself, or the template ID of an ally that does.</summary>
    public uint Caster { get; set; }

    /// <summary>The line the caster says (a lang key, WizardBossFights_00000122).</summary>
    public string Line { get; set; } = string.Empty;

    /// <summary>The voice of the line, a sound file of the client's.</summary>
    public string Sound { get; set; } = string.Empty;

    /// <summary>Does only this many of its casting, summoning and passing actions, chosen at random by their weights ("one
    /// of the following"); 0 for all of them. Flags and shadow pips are always set.</summary>
    public int Pick { get; set; }

    /// <summary>Does one of its casting, summoning and passing actions each time it fires, the next in turn ("in this
    /// order", a cycle that repeats).</summary>
    public bool Cycle { get; set; }

    public List<CheatAction> Actions { get; set; } = [];

}

/// <summary>
/// One thing a cheat does: cast a spell (out of turn, or as the caster's move), pass, bring creatures into the duel, set or
/// clear a flag, or change the caster's shadow pips.
/// </summary>
public class CheatAction {

    /// <summary>The template ID of the spell cast, or 0.</summary>
    public uint Spell { get; set; }

    /// <summary>Who the spell is cast at.</summary>
    public CheatTarget Target { get; set; } = CheatTarget.Self;

    /// <summary>For Target Ally: the ally's template ID (a fallen one when none stands). For EachAlly: only allies of this
    /// template.</summary>
    public uint Ally { get; set; }

    /// <summary>Who casts this action: 0 for the cheat's caster, or the template ID of an ally (the second boss of a
    /// pair); the action is left out while it does not stand.</summary>
    public uint Caster { get; set; }

    /// <summary>The one who triggered the cheat casts this action, not the creature: what a card of the server's did when a
    /// wizard played it (a Blindfolded Hit). At a round's start or end, where nobody triggered it, a random wizard; with
    /// target EachEnemy, every wizard (never a minion) casts it at themselves. Left out when the one who triggered it has
    /// fallen.</summary>
    public bool ByTrigger { get; set; }

    /// <summary>Keeps only wizards among the action's targets, never their minions (a timer only a wizard carries).</summary>
    public bool WizardsOnly { get; set; }

    /// <summary>For Target EnemyAt: the enemy's position (0 for the first, the sun's, to 3). For EachEnemy: a position
    /// left out, or -1 for none.</summary>
    public int Position { get; set; } = -1;

    /// <summary>For Target MostBlades: the kind of hanging effect counted (Weakness: the most cursed enemy).</summary>
    public string Effect { get; set; } = "Blade";

    /// <summary>Only targets carrying one of these hanging effects (kinds as <see cref="CombatCheat.HasEffects"/>).</summary>
    public List<string> TargetHas { get; set; } = [];

    /// <summary>Only targets carrying none of these hanging effects (the wizards without a boss's mark).</summary>
    public List<string> TargetLacks { get; set; } = [];

    /// <summary>The template ID of a creature brought into an open circle of the caster's side, or 0.</summary>
    public uint Spawn { get; set; }

    /// <summary>How many creatures are brought in, as many as there are open circles.</summary>
    public int Count { get; set; } = 1;

    /// <summary>The chance this action happens when the cheat fires.</summary>
    public double Chance { get; set; } = 1.0;

    /// <summary>Its share when the cheat picks (<see cref="CombatCheat.Pick"/>).</summary>
    public double Weight { get; set; } = 1.0;

    /// <summary>The spell is the caster's own move, in its turn, instead of what it chose; not an interrupt ("smart
    /// casts"). This round's if its turn is still to come, else the next round's.</summary>
    public bool Instead { get; set; }

    /// <summary>The caster passes instead of what it chose, this round or (its turn gone) the next.</summary>
    public bool Pass { get; set; }

    /// <summary>A flag of the creature's (or, "team:...", its side's) set when the cheat fires, to the round it fired in.</summary>
    public string SetFlag { get; set; } = string.Empty;

    /// <summary>A flag cleared when the cheat fires.</summary>
    public string ClearFlag { get; set; } = string.Empty;

    /// <summary>Shadow pips the caster gains (or, negative, loses) when the cheat fires: a boss's shadow spell paid for.</summary>
    public int ShadowPips { get; set; }

    /// <summary>School pips the caster gains (or, negative, loses) when the cheat fires, each school ({ Fire = -2 }): school
    /// pips a boss's cheat spends.</summary>
    public Dictionary<string, int> SchoolPips { get; set; } = [];

}

public enum CheatEvent {
    /// <summary>Before the round's first move.</summary>
    RoundStart,
    /// <summary>After the round's last move.</summary>
    RoundEnd,
    /// <summary>After an enemy's spell is cast (filtered by Casts and OnSelf); the enemy is the one who triggered it.</summary>
    EnemyCasts,
    /// <summary>After the creature's own move cast a spell (filtered by Casts); the enemy it reached triggered it.</summary>
    SelfCasts,
    /// <summary>After an ally's own move (not the creature's) cast a spell (filtered by Casts); the enemy it reached triggered
    /// it (one boss answering another's move on the same wizard).</summary>
    AllyCasts,
    /// <summary>After an enemy's spell fizzles.</summary>
    EnemyFizzles,
    /// <summary>After the creature's own spell fizzles.</summary>
    SelfFizzles,
    /// <summary>After an enemy passes.</summary>
    EnemyPasses,
    /// <summary>After a move of the other side lowered the creature's health.</summary>
    Damaged,
    /// <summary>After a move of the other side lowered an ally's health (not the creature's own): once for each ally hurt.</summary>
    AllyDamaged,
    /// <summary>After a move defeated a wizard, other than by their own damage over time; the one who moved triggered it.</summary>
    EnemyDefeated,
    /// <summary>After a move took the creature's health under HealthBelow.</summary>
    HealthBelow,
    /// <summary>After a move defeated one of its allies (filtered by Allies).</summary>
    AllyDefeated,
    /// <summary>After a move defeated its last ally.</summary>
    AlliesDefeated,
    /// <summary>After a move defeated the creature itself; it may still act.</summary>
    Defeated,
    /// <summary>At the start of a round after the first, for each enemy who joined since the last.</summary>
    EnemyJoins,
    /// <summary>At the end of the round the creature's shadow creature or shadow self left in.</summary>
    ShadowEnds,
    /// <summary>At the end of the round an ally's shadow creature or shadow self left in (filtered by Allies); the ally
    /// triggered it.</summary>
    AllyShadowEnds,
}

public enum CheatTarget {
    /// <summary>The action's caster.</summary>
    Self,
    /// <summary>The creature whose cheat it is (a wizard's cast, ByTrigger, aimed at the boss).</summary>
    Creature,
    /// <summary>The enemy who triggered the cheat; a random enemy when nobody did.</summary>
    Trigger,
    /// <summary>The one enemy the triggering spell reached (the wizard given a blade); the enemy who cast it when it reached
    /// several, or none of the enemies.</summary>
    Recipient,
    /// <summary>The enemy who has dealt the creature the most damage this duel; a random enemy before anyone has.</summary>
    Threat,
    RandomEnemy,
    /// <summary>Every living enemy, but the one in Position.</summary>
    EachEnemy,
    /// <summary>A random living ally; the creature itself when it has none.</summary>
    RandomAlly,
    /// <summary>A random one of its side, itself included.</summary>
    RandomOfSide,
    /// <summary>The enemy holding the most pips.</summary>
    MostPips,
    /// <summary>Every living ally, or those of the Ally template.</summary>
    EachAlly,
    /// <summary>The living ally named by Ally; a fallen one when none stands (a partner healed back up).</summary>
    Ally,
    /// <summary>The living ally, or the creature itself, with the least health for its maximum.</summary>
    WeakestAlly,
    /// <summary>The enemy who last damaged the creature, while it stands; nobody otherwise.</summary>
    LastAttacker,
    /// <summary>The enemy standing in Position.</summary>
    EnemyAt,
    /// <summary>The enemy with the least health left.</summary>
    WeakestEnemy,
    /// <summary>The enemy carrying the most blades (or of the action's Effect); a random enemy when none carries one.</summary>
    MostBlades,
    /// <summary>At the start of a round, an enemy whose move this round is an all-enemies attack; nobody when none is.</summary>
    QueuedAoE,
    /// <summary>The one of its own side the triggering spell reached (the ally cursed); the creature itself otherwise.</summary>
    ReachedAlly,
    /// <summary>Whoever the cheat's previous spell was cast at.</summary>
    SameTarget,
    /// <summary>Whoever made the move that set it off, of either side (who landed the defeating blow).</summary>
    Mover,
    /// <summary>The enemy the caster's shadow creature was set on (a Dark Nova's mark); a random enemy when none.</summary>
    ShadowTarget,
}
