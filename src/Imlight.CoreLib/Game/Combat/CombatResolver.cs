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
 * COMBAT ACTION RESOLUTION SYSTEM
 * ========================================================================
 *
 * PURPOSE:
 * Serves as the entry point for resolving all combat actions, coordinating
 * the sequence of spells cast during a round and implementing the core
 * mathematical resolution of combat effects.
 *
 * USAGE EXAMPLE:
 * var resolver = new CombatResolver(duel, subCircles);
 * resolver.Reset();
 * resolver.AddCombatMove(CombatMoveType.Attack, caster, target, spell);
 * float cinematicTime = resolver.ApplyQueuedCombatActions(out combatActionListObj);
 *
 * NOTE:
 * This system works in conjunction with several specialized combat classes:
 *
 * - CombatDuelComponent:    Orchestrates the overall duel, manages participants and phases
 * - CombatResolver:         Processes and resolves combat actions during the execution phase
 * - CombatDuelSubCircle:    Handles individual participant state and position
 * - CombatActionResolver:   Processes queued actions and resolves target selection
 * - CombatEffectApplicator: Applies spell effects with proper modifications
 * - CombatCharms:           Manages offensive modifiers that affect outgoing damage/healing
 * - CombatWards:            Handles defensive modifiers that affect incoming damage
 * - CombatDeck:             Controls spell deck management, drawing and discarding
 * - CombatEffectStack:      Tracks random/variable effect selection using bit-packing
 * - CombatCheats:           Plays the creatures' cheats as interrupts between the moves (the line and
 *                           pose an interrupt action, the spell an ordinary action after it)
 *
 * The resolver determines hit/fizzle mechanics, processes spell accuracy,
 * manages the execution order, and coordinates timing of animations.
 *
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imlight.CoreLib.Game.Spells;
using Imlight.Common;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.Cryptography;

namespace Imlight.CoreLib.Game.Combat;

public class QueuedCombatAction {

    public CombatDuelSubCircle SpellCaster;
    public CombatDuelSubCircle SelectedTarget;
    public Spell Spell;
    public SpellTemplate SpellTemplate;

    // A move a cheat set in place of the caster's own: no card of its hand, no pips spent.
    internal bool Scripted;

    // The circles a wizard picked for a pick-your-targets spell (Ra Tier 2b); null when none were picked, and the spell
    // takes every target it may.
    internal List<CombatDuelSubCircle> PickedTargets;

    // The act numbers of the effects the cast applied (SpellEffect.m_actNum), for the acts the client plays.
    internal HashSet<int> PlayedActs;

    // The act numbers of the steal effects the cast applied, which the client plays as Take and Give stages.
    internal HashSet<int> StealActs;

    // What became of the move, set as it resolves: the creatures' cheats react to it.
    internal CombatMoveOutcome Outcome;
    internal List<int> TargetSlots = [];

}

internal enum CombatMoveOutcome {
    None,
    Passed,
    Fizzled,
    Cast,
}

/// <summary>
/// Processes and resolves combat actions during the execution phase of a duel round.
/// </summary>
/// <remarks>
/// Responsible for determining the order of combat actions, handling fizzles, and coordinating
/// the effects of spells on targets. Manages the flow of a combat turn by processing queued
/// actions and calculating cinematic timing for visual feedback.
/// </remarks>
public class CombatResolver(Duel duel, CombatDuelSubCircle[] actorSubCircles) {

    // The planning phase is sent this long after the round's estimate: a margin for the estimate's own error (a tenth of a
    // second or two per action against the client's log), so the last action is never cut short. The client starts playing
    // a round within 0.03 s of receiving it, so the margin is all it waits after its last action.
    private const float EXECUTION_PHASE_FIXED_OVERHEAD_SECONDS = 1.0f;

    private readonly Duel _duel = duel;

    internal Duel Duel => _duel;

    private readonly CombatDuelSubCircle[] _subCircles = actorSubCircles;
    private CombatDuelSubCircle[] ActiveSubCircles => [.. _subCircles.Where(x => x.Occupied)];
    private List<QueuedCombatAction> _queuedCombatActions;
    private Dictionary<CombatDuelSubCircle, int> _mindControlSnapshot = [];
    /// <summary>The cheats of the duel's participants.</summary>
    internal CombatCheats Cheats { get; } = new(duel, actorSubCircles);

    /// <summary>
    /// The team that plans and acts now. When set, the other team queues no moves and is not made to pass. When
    /// <c>null</c>, every team acts in the same round.
    /// </summary>
    internal CombatTeam? ActingTeam { get; set; }

    public void Reset() =>
        _queuedCombatActions = [];

    /// <summary>
    /// Applies queued combat actions to the duel, processing each action in order.
    /// </summary>
    /// <param name="combatActionListObj">The object that will hold the list of combat actions.</param>
    /// <returns>The total cinematic time for the actions applied.</returns>
    public float ApplyQueuedCombatActions(out CombatActionListObj combatActionListObj) {
        Logger.Debug("Duel {0} | Applying combat actions..",
            Logger.Args(_duel.m_duelID.Full, _duel.m_roundNum));

        combatActionListObj = new CombatActionListObj { m_actionList = [] };

        // Some subcircles may not have queued actions. Ensure they do by adding a pass action.
        AddCasterPassActionIfNeeded();
        SortQueuedActions();

        _mindControlSnapshot = _subCircles
            .Where(x => x?.CombatParticipant is not null)
            .ToDictionary(x => x, x => x.CombatParticipant.m_mindcontrolled);

        var cinematicTime = ProcessQueuedActions(combatActionListObj);

        return cinematicTime;
    }

    /// <summary>
    /// Adds a combat move to the queue for processing.
    /// </summary>
    /// <param name="type">The type of combat move (e.g., Attack, ChangeMind).</param>
    /// <param name="caster">The caster of the spell.</param>
    /// <param name="target">The target of the spell.</param>
    /// <param name="spell">The spell being cast.</param>
    /// <param name="pickedTargets">The circles a wizard picked for a pick-your-targets spell, or null.</param>
    public void AddCombatMove(CombatMoveType type,
                              CombatDuelSubCircle caster,
                              CombatDuelSubCircle target,
                              Spell spell,
                              List<CombatDuelSubCircle> pickedTargets = null) {
        if (!IsActing(caster)) {
            Logger.Debug("Duel {0} | Slot {1} | Move dropped, the other team is acting.",
                Logger.Args(_duel.m_duelID.Full, caster.SlotIndex));

            return;
        }

        // If this spell is already queued by the same caster, remove all of their queued actions.
        _queuedCombatActions.RemoveAll(x => x.SpellCaster == caster);

        if (type == CombatMoveType.ChangeMind) {
            // We can immediately return here. Anytime a caster doesn't have a queued action, they will pass their turn.
            return;
        }

        // Get the spell template.
        SpellTemplate spellTemplate = null;
        if (spell is not null) {
            spellTemplate = (SpellTemplate) CoreObjectFactory.GetCoreTemplate(spell.m_templateID);

            if (spellTemplate is null) {
                Logger.Error("Duel {0} | Slot {1} | Spell template {2} not found",
                    Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, spell.m_templateID));
                return;
            }

            // An enchanted card resolves with its enchantment (CombatEnchantments).
            spellTemplate = CombatEnchantments.Enchanted(spellTemplate, spell);
        }

        var queuedAction = new QueuedCombatAction {
            SpellCaster = caster,
            Spell = type == CombatMoveType.Attack ? spell : null,
            SpellTemplate = spellTemplate,
            SelectedTarget = target,
            PickedTargets = pickedTargets,
        };
        _queuedCombatActions.Add(queuedAction);

        LogQueuedCombatAction(type, caster, target, spell);
    }

    /// <summary>
    /// Checks if all participants have enqueued actions.
    /// </summary>
    /// <returns>True if all participants have enqueued actions, false otherwise.</returns>
    public bool HaveAllParticipantsEnqueuedActions() {
        var enqueuedPlayers = _subCircles.Where(circle => circle.AddedToDuel && circle.IsAlive && IsActing(circle));

        return enqueuedPlayers.Count() == _queuedCombatActions.Count;
    }

    /// <summary>The move a given caster has queued this round, or null if none. Used to re-broadcast a
    /// summoned minion's AI-chosen move at planning-phase start so the client telegraphs it.</summary>
    public QueuedCombatAction GetQueuedAction(CombatDuelSubCircle caster)
        => _queuedCombatActions.FirstOrDefault(a => a.SpellCaster == caster);

    private bool IsActing(CombatDuelSubCircle circle)
        => ActingTeam is null || circle.OccupiedTeam == ActingTeam;

    private void AddCasterPassActionIfNeeded() {
        var castersWithoutActions = ActiveSubCircles
            .Where(subCircle => subCircle.AddedToDuel && subCircle.IsAlive && IsActing(subCircle))
            .Except(_queuedCombatActions.Select(action => action.SpellCaster))
            .ToList();

        foreach (var subCircle in castersWithoutActions) {
            var queuedAction = new QueuedCombatAction {
                SpellCaster = subCircle,
                SelectedTarget = null,
                Spell = null
            };
            _queuedCombatActions.Add(queuedAction);
        }
    }

    private void SortQueuedActions() => _queuedCombatActions.Sort((a, b) => {
        var aSlot = a.SpellCaster.SlotIndex;
        var bSlot = b.SpellCaster.SlotIndex;

        var aTeam = (int) a.SpellCaster.OccupiedTeam;
        var bTeam = (int) b.SpellCaster.OccupiedTeam;

        // Check if both actions belong to the same team
        if (aTeam == bTeam) {
            // Within the same team, sort by slot index (ascending)
            return aSlot.CompareTo(bSlot);
        }
        else {
            // Teams are different, prioritize team who acts first
            if (aTeam == _duel.m_firstTeamToAct) {
                return -1; // Team a acts first
            }
            else if (bTeam == _duel.m_firstTeamToAct) {
                return 1; // Team b acts first
            }
            else {
                return 0; // This should not happen.
            }
        }
    });

    private float ProcessQueuedActions(CombatActionListObj combatActionList) {
        var cinematicTime = 0.0f;
        var instantCinematics = _subCircles[0]._duelActor.CheatInstantCinematics;

        cinematicTime += Cheats.RoundStart(this, combatActionList, cinematicTime);
        CombatAfterlife.Revive(ActiveSubCircles);

        foreach (var action in _queuedCombatActions) {
            // If the caster is dead, skip this action.
            if (!action.SpellCaster.IsAlive) {
                Logger.Debug("Duel {0} | Slot {1} | Caster is dead. Skipping action.",
                    Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex));

                continue;
            }

            // Every participant this action kills plays a death before the next action.
            var healthBeforeAction = CombatCheats.Health(ActiveSubCircles);
            Cheats.BeforeMove(ActiveSubCircles);
            var moveStart = cinematicTime;
            var moveTime = ProcessQueuedAction(action, combatActionList, cinematicTime);
            cinematicTime += moveTime;
            CombatAfterlife.Revive(ActiveSubCircles);
            CombatParticipantStates.EndTurn(action.SpellCaster);
            var deathTime = healthBeforeAction.Count(x => x.Value > 0 && !x.Key.IsAlive) * SpellCinematics.GetDeathTime();
            cinematicTime += deathTime;
            // For comparing with the client's own log, action by action (dev/temp/timing_compare.py).
            Logger.Debug("Duel {DuelId} | Timing | Slot {Slot} | {Outcome} {SpellId} ({Base}) | at {Start:0.00}s: move {Move:0.00}s + deaths {Deaths:0.00}s",
                Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex, action.Outcome, action.Spell?.m_templateID ?? 0,
                    action.Spell is null ? "" : SpellFactory.GetBaseSpellName(action.Spell.m_templateID), moveStart, moveTime, deathTime));
            cinematicTime += Cheats.AfterMove(this, action, healthBeforeAction, combatActionList, cinematicTime);
            CombatAfterlife.Revive(ActiveSubCircles);
        }

        cinematicTime += Cheats.RoundEnd(this, combatActionList, cinematicTime);
        CombatDelayedCasts.RoundEnd(this);

        // Multi-round charms and wards count down; those that run out burn.
        cinematicTime += CombatHangingEffects.TickMultiRound(ActiveSubCircles);

        // Shadow creatures and selves whose rounds are spent leave, and their side's cheats may answer.
        var shadowsEnded = CombatShadow.TickRound(ActiveSubCircles.Where(x => x.AddedToDuel));
        cinematicTime += Cheats.ShadowsEnded(this, shadowsEnded, combatActionList, cinematicTime);
        CombatAfterlife.Revive(ActiveSubCircles);
        Logger.Debug("Duel {DuelId} | Round {Round} | Cinematics: {Time:0.00}s for {Count} actions.",
            Logger.Args(_duel.m_duelID.Full, _duel.m_roundNum, cinematicTime, combatActionList.m_actionList.Count));

        return instantCinematics ? 0 : cinematicTime + EXECUTION_PHASE_FIXED_OVERHEAD_SECONDS;
    }

    private float ProcessQueuedAction(QueuedCombatAction action, CombatActionListObj combatActionList, float actionStartTime) {
        // We want to invoke the overtime effects after we check for death.
        // This is because the overtime effects can kill a participant, and we want to see the animation.
        var cinematicTime = InvokeOverTimeEffects(action.SpellCaster);
        cinematicTime += CombatTurnStart.Apply(action);

        // The caster's delayed casts count down and those due are cast, before its move (the client's CheckDelayCasts).
        cinematicTime += CombatDelayedCasts.TurnStart(this, action.SpellCaster, combatActionList, actionStartTime + cinematicTime);

        // Then mind control counts down, before the move (the client's order: ticks, delayed casts, mind control, stun).
        TickMindControl(action.SpellCaster);

        // A caster an over-time tick kills loses its action; the client moves straight on to the next one.
        if (!action.SpellCaster.IsAlive) {
            Logger.Debug("Duel {0} | Slot {1} | Caster died to an over-time effect. Skipping action.",
                Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex));

            return cinematicTime;
        }

        // A stunned caster loses this action whether or not a spell was queued. As the client's ResolveCombatRound, a stunned
        // turn sets m_stunnedDisplay, and the first turn after it plays the Unstunned stage before the move.
        // todo: confirm whether a stunned client sends a move (else queue a pass at planning begin).
        var participant = action.SpellCaster.CombatParticipant;
        if (participant.m_stunned > 0) {
            participant.m_stunned--;
            participant.m_stunnedDisplay = true;

            Logger.Debug("Duel {0} | Slot {1} | Caster is stunned. Passing.",
                Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex));

            return cinematicTime + HandlePassAction(action, combatActionList);
        }

        if (participant.m_stunnedDisplay) {
            participant.m_stunnedDisplay = false;
            cinematicTime += SpellCinematics.GetUnstunnedTime();
        }

        // A null spell indicates the caster is passing their turn.
        if (action.Spell is null || action.SelectedTarget is null) {
            Logger.Debug("Duel {0} | Slot {1} | Caster is passing their turn.",
                Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex));

            return cinematicTime + HandlePassAction(action, combatActionList);
        }

        // If our target is gone, pass the turn.
        if (!action.SelectedTarget.IsAlive || !action.SelectedTarget.AddedToDuel) {
            Logger.Debug("Duel {0} | Slot {1} | Spell cannot occur because target is dead.",
                Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex));

            return cinematicTime + HandlePassAction(action, combatActionList);
        }

        // Determine if this spell hits or fizzles. The accuracy charms and dispel it spends burn either way.
        var hits = SpellHits(action.SpellCaster, action.Spell, out var burned);
        cinematicTime += burned * CombatHangingEffects.CharmBurnTime;
        if (!hits) {
            // Increase pips used counter by 1, even if the spell fizzled.
            action.SpellCaster._usedPipsForExperienceGain++;

            return cinematicTime + HandleFizzleAction(action, combatActionList);
        }

        // Record when this caster's cinematic begins so a summoned minion appears with its cast.
        action.SpellCaster._duelActor.CurrentActionCinematicOffsetSeconds = actionStartTime + cinematicTime;

        return cinematicTime + HandleSuccessfulAction(action, combatActionList);
    }

    private void TickMindControl(CombatDuelSubCircle caster) {
        var turns = caster.CombatParticipant.m_mindcontrolled;
        if (turns < 1 || !_mindControlSnapshot.TryGetValue(caster, out var snapshot) || snapshot != turns) {
            return;
        }

        // As the client: only a count unchanged since the round began goes down; at 0 the participant returns to its team.
        // todo: whether a controlled caster's AoE resolves by current team is unconfirmed.
        caster.EndMindControlTick();

        Logger.Debug("Duel {0} | Slot {1} | Mind control ticked to {2} | Team {3}",
            Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, caster.CombatParticipant.m_mindcontrolled,
                caster.CombatParticipant.m_teamID));
    }

    private float HandleFizzleAction(QueuedCombatAction action, CombatActionListObj combatActionList) {
        action.Outcome = CombatMoveOutcome.Fizzled;
        action.TargetSlots = [action.SelectedTarget.SlotIndex];
        var fizzleAction = InitializeCombatAction(action);
        fizzleAction.m_spellHits = (char) 0;
        fizzleAction.m_targetSubcircleList.Add(action.SelectedTarget.SlotIndex);
        combatActionList.m_actionList.Add(fizzleAction);

        Logger.Debug("Duel {0} | Slot {1} | Spell fizzled.",
            Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex));

        return SpellCinematics.GetFizzleTime(SpellFactory.GetBaseSpellName(action.Spell.m_templateID));
    }

    private float HandleSuccessfulAction(QueuedCombatAction action, CombatActionListObj combatActionList) {
        var cinematicTime = 0.0f;
        var combatAction = InitializeCombatAction(action);
        var spellWorthCasting = CombatActionResolver.ProcessedQueuedCombatAction(action, ref combatAction, ref cinematicTime);

        LogCombatAction(action, combatAction, spellWorthCasting);

        combatActionList.m_actionList.Add(combatAction);
        action.Outcome = combatAction.m_spell is null ? CombatMoveOutcome.Passed : CombatMoveOutcome.Cast;
        action.TargetSlots = [.. combatAction.m_targetSubcircleList];

        if (action.Spell is null) {
            return SpellCinematics.GetPassTime();
        }

        if (!action.Scripted) {
            DoSpellCastConsequences(action.SpellCaster, combatAction);
        }

        // A spell not worth casting goes out without its spell, which the client plays as a pass.
        if (combatAction.m_spell is null) {
            return SpellCinematics.GetPassTime();
        }

        var castTime = GetActionCinematicTime(action, combatAction);
        Logger.Debug("Duel {DuelId} | Timing | Slot {Slot} | spell {SpellId}: cast and play {Cast:0.00}s (acts {Acts}; steals {Steals}) + effects {Effects:0.00}s",
            Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex, action.Spell.m_templateID, castTime,
                string.Join(",", action.PlayedActs ?? []), string.Join(",", action.StealActs ?? []), cinematicTime));

        return castTime + cinematicTime;
    }

    private float HandlePassAction(QueuedCombatAction action, CombatActionListObj combatActionList) {
        action.Outcome = CombatMoveOutcome.Passed;
        var passCombatAction = InitializeCombatAction(action);
        passCombatAction.m_spell = null;
        passCombatAction.m_spellHits = (char) 0;
        combatActionList.m_actionList.Add(passCombatAction);

        return SpellCinematics.GetPassTime();
    }

    /// <summary>
    /// Sets a participant's move this round in place of the one it chose: a spell cast in its turn (a scripted cast order),
    /// or a pass when the spell is null. Its turn must still be to come.
    /// </summary>
    /// <returns>Whether it had a move to replace.</returns>
    internal bool ReplaceMove(CombatDuelSubCircle caster, Spell spell, CombatDuelSubCircle target) {
        var move = _queuedCombatActions.FirstOrDefault(x => x.SpellCaster == caster);
        if (move is null || move.Outcome != CombatMoveOutcome.None) {
            return false;
        }

        move.Spell = spell;
        move.SpellTemplate = spell is null ? null
            : CombatEnchantments.Enchanted(CoreObjectFactory.GetCoreTemplate(spell.m_templateID) as SpellTemplate, spell);
        move.SelectedTarget = spell is null ? null : target;
        move.Scripted = true;
        Logger.Debug("Duel {DuelId} | Slot {Slot} | A cheat sets its move: {Move}.",
            Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, spell is null ? "pass" : spell.m_templateID.ToString()));

        return true;
    }

    /// <summary>
    /// Adds a creature's cheat to the round: an interrupt, in which the caster says its line, then the spell it casts out of
    /// turn, sure to hit and costing nothing. With no spell it only says the line.
    /// </summary>
    /// <param name="target">The spell's target; ignored without a spell.</param>
    /// <param name="startTime">When in the round's cinematics it plays.</param>
    /// <returns>Its cinematic time, or null when the spell had nothing to act on and nothing was added.</returns>
    /// <remarks>
    /// The client plays an interrupt action as the caster's line and pose only, never its spell, so the spell goes out as an
    /// ordinary action right after it.
    /// </remarks>
    internal float? AddInterrupt(CombatDuelSubCircle caster, CombatDuelSubCircle target, Spell spell, string line, string sound,
                                 CombatActionListObj combatActionList, float startTime) {
        var hasLine = !string.IsNullOrEmpty(line);
        var lineTime = SpellCinematics.GetInterruptTime(hasLine);
        var interrupt = InitializeCombatAction(new QueuedCombatAction { SpellCaster = caster });
        interrupt.m_interrupt = true;
        interrupt.m_spell = null;
        interrupt.m_spellHits = (char) 0;
        interrupt.m_stringKeyMessage = line ?? "";
        interrupt.m_soundFileName = sound ?? "";

        var action = new QueuedCombatAction {
            SpellCaster = caster,
            SelectedTarget = target,
            Spell = spell,
            SpellTemplate = spell is null ? null : CoreObjectFactory.GetCoreTemplate(spell.m_templateID) as SpellTemplate,
        };
        if (action.SpellTemplate is null) {
            combatActionList.m_actionList.Add(interrupt);

            return lineTime;
        }

        var alive = ActiveSubCircles.Where(x => x.IsAlive).ToArray();
        caster._duelActor.CurrentActionCinematicOffsetSeconds = startTime + lineTime;
        var combatAction = InitializeCombatAction(action);
        var effectTime = 0f;
        if (!CombatActionResolver.ProcessedQueuedCombatAction(action, ref combatAction, ref effectTime)) {
            return null;
        }

        combatActionList.m_actionList.Add(interrupt);
        combatActionList.m_actionList.Add(combatAction);
        var castTime = GetActionCinematicTime(action, combatAction);
        var deathTime = alive.Count(x => !x.IsAlive) * SpellCinematics.GetDeathTime();
        Logger.Debug("Duel {DuelId} | Slot {Slot} | Interrupt: spell {SpellId} hits targets [{Targets}] | at {Start:0.00}s: " +
                     "interrupt {Line:0.00}s + cast {Cast:0.00}s + effects {Effects:0.00}s + deaths {Deaths:0.00}s",
            Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, spell.m_templateID, string.Join(", ", combatAction.m_targetSubcircleList),
                startTime, lineTime, castTime, effectTime, deathTime));

        return lineTime + castTime + effectTime + deathTime;
    }

    private float InvokeOverTimeEffects(CombatDuelSubCircle caster) {
        // Get all DoT and HoT effects. Clone the list to avoid concurrent modification.
        var dotEffects = caster._hangingEffects
            .Where(x => x.m_effectType == kSpellEffects.kDamageOverTime)
            .ToList();
        var hotEffects = caster._hangingEffects
            .Where(x => x.m_effectType == kSpellEffects.kHealOverTime)
            .ToList();
        var cinematicTime = 0.0f;

        foreach (var effect in dotEffects.Concat(hotEffects)) {
            var amount = CombatHangingEffects.AdvanceOverTime(effect);
            cinematicTime += CombatHangingEffects.ApplyOverTimeTick(caster, effect, amount);

            // Remove the effect once its ticks are used up; the client burns it after its last tick.
            if (effect.m_effectParam <= 0) {
                caster._hangingEffects.Remove(effect);
                cinematicTime += CombatHangingEffects.BurnTime;
            }
        }

        return cinematicTime;
    }

    private void LogQueuedCombatAction(CombatMoveType type, CombatDuelSubCircle caster, CombatDuelSubCircle target, Spell spell) {
        if (type == CombatMoveType.ChangeMind) {
            Logger.Debug("Duel {0} | Slot {1} | Caster changed their mind and is not casting a spell",
                Logger.Args(_duel.m_duelID.Full, caster.SlotIndex));

            return;
        }

        var targetOrSelf = target is null
            ? "null" : (target.SlotIndex == caster.SlotIndex ? "self" : target.SlotIndex.ToString());
        var spellOrPass = spell is null ? "pass" : spell.m_templateID.ToString();
        Logger.Debug("Duel {0} | Slot {1} | Caster is casting spell {2} against target {3}",
            Logger.Args(_duel.m_duelID.Full, caster.SlotIndex, spellOrPass, targetOrSelf));
    }

    private void LogCombatAction(QueuedCombatAction action, CombatAction combatAction, bool spellWorthCasting) {
        if (spellWorthCasting) {
            var targetsStringForLog = string.Join(", ", combatAction.m_targetSubcircleList);
            var critSuffix = combatAction.m_CritHitList?.Any(x => x.m_mult > 0f) == true ? " (Crits!)" : "";
            Logger.Debug("Duel {0} | Slot {1} | Spell {2} hits targets [{3}]{4}",
                Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex, action.Spell.m_templateID, targetsStringForLog, critSuffix));
        }
        else {
            Logger.Debug("Duel {DuelId} | Slot {Slot} | Spell {SpellId} is not worth casting; passing the turn.",
                Logger.Args(_duel.m_duelID.Full, action.SpellCaster.SlotIndex, action.Spell.m_templateID));
            combatAction.m_spell = null;
        }
    }

    private static CombatAction InitializeCombatAction(QueuedCombatAction action) => new() {
        m_spellCaster = action.SpellCaster.SlotIndex,
        m_targetSubcircleList = [],
        m_showCast = true,
        m_spellHits = (char) 1,
        m_spell = action.Spell,
        m_serializedBlocks = "\u0000\u0000",
        m_shadowPactTarget = -1,
        m_petCastTarget = -1,
        m_CritHitList = [],
    };

    private static float GetActionCinematicTime(QueuedCombatAction action, CombatAction combatAction) {
        var spellName = SpellFactory.GetBaseSpellName(action.Spell.m_templateID);
        var castTime = SpellCinematics.GetCastTime(spellName) + SpellCinematics.GetSpellPlayTime(spellName, action.PlayedActs, action.StealActs);

        // The client queues one critical hit event per action, not one per critted target.
        var landedCritical = combatAction.m_CritHitList?.Any(x => x.m_mult > 0f) ?? false;
        if (!landedCritical) {
            return castTime;
        }

        return castTime + SpellCinematics.GetCriticalHitTime(spellName);
    }

    private static bool SpellHits(CombatDuelSubCircle caster, Spell spell, out int burned) {
        burned = 0;
        if (caster is null || spell is null) {
            return false;
        }

        if (ConsumeDispell(caster, spell.m_magicSchoolID)) {
            burned = 1;

            return false;
        }

        if (caster.HasCheat(CombatCheatFlags.NoFizzle)) {
            return true;
        }

        if (caster.HasCheat(CombatCheatFlags.AlwaysFizzle)) {
            return false;
        }

        var spellAccuracy = (int) spell.m_accuracy;
        var stats = caster.ResolverGameStats;
        var school = MagicSchools.GetMagicSchool(spell.m_magicSchoolID);
        var schoolName = school.m_schoolName;

        var percentIncrease = caster.GetStatBySchool(stats.m_accBonusPercent, schoolName);
        var percentIncreaseAll = stats.m_accBonusPercentAll;
        var percentDecrease = caster.GetStatBySchool(stats.m_accReducePercent, schoolName);
        var percentDecreaseAll = stats.m_accReducePercentAll;

        // Convert to percentages for calculation
        var totalIncrease = (percentIncrease + percentIncreaseAll) * 100;
        var totalDecrease = (percentDecrease + percentDecreaseAll) * 100;

        // Apply percentages to the spell accuracy
        spellAccuracy *= (int) Math.Floor((1 + totalIncrease / 100.0) * (1 - totalDecrease / 100.0));

        // Apply any hanging accuracy effects
        spellAccuracy = ConsumeHangingAccuracyEffects(spellAccuracy, caster, spell.m_magicSchoolID, out burned);

        var hitChance = Random.Shared.Next(0, 100);

        return hitChance <= spellAccuracy;
    }

    /// <summary>
    /// Spends a card played from the hand (cast, or used to enchant another): a treasure card is permanently consumed
    /// (and removed from the player's saved cards and deck), a regular spell is discarded and returns on reshuffle.
    /// </summary>
    internal static void SpendCard(CombatDuelSubCircle caster, Spell spell) {
        // Treasure cards are permanently consumed on successful cast.
        // Regular spells are discarded and return to the deck on reshuffle.
        if (spell.m_treasureCard) {
            var consumedTemplateId = caster.ConsumeFromVault(spell);
            if (consumedTemplateId != 0 && caster._wizard != null && !caster.IsSandboxed) {
                // Persist the removal from the player's treasure card book.
                caster._wizard.SpellbookBehavior.RemoveTreasureCard(consumedTemplateId);
                WizardCollection.RemoveTreasureCard(caster._wizard, consumedTemplateId);

                // Also remove from the equipped deck's spell list so it doesn't
                // reappear when the player re-opens their deck after combat.
                var deckSlot = caster._wizard.EquipmentBehavior.SlotList
                    .FirstOrDefault(s => s.SlotType == EquipmentSlotType.Deck);
                if (deckSlot?.ItemId != null) {
                    caster._wizard.RemoveSpellFromDeck(consumedTemplateId, deckSlot.ItemId.Value);

                    // Tell the client to remove the TC from the deck UI.
                    var spellTemplate = CoreObjectFactory.GetCoreTemplate(consumedTemplateId) as SpellTemplate;
                    if (spellTemplate != null) {
                        var spellHash = StringHash.Compute(spellTemplate.m_name);
                        caster.ParticipantActor.Tell(
                            new WIZARD_12_PROTOCOL.MSG_REMOVETREASURESPELLFROMDECK {
                                SpellID = (int) spellHash,
                                EnchantmentID = 0,
                                DeckID = deckSlot.ItemId.Value,
                                Success = 1,
                                Destroy = 0
                            }, ActorRefs.NoSender);
                    }
                }
            }
        }
        else {
            caster.DiscardCard(spell);
        }
    }

    private static void DoSpellCastConsequences(CombatDuelSubCircle caster, CombatAction action) {
        if (action.m_spell is null) {
            return;
        }

        SpendCard(caster, action.m_spell);

        // Deduce the player's mana by the rank of the spell.
        // The client sync is delayed to prevent revealing if a spell fizzles or not
        // before the animation plays.
        var spellName = SpellFactory.GetBaseSpellName(action.m_spell.m_templateID);
        var manaSyncDelay = SpellCinematics.GetCastTime(spellName);
        caster.DeductMana(action.m_spell.m_pipCost.m_spellRank, manaSyncDelay);
        CombatShadowPips.DeductShadowPips(caster, action.m_spell);

        // X-pip spells spend what they used (same GetXPipCost that chose the tier).
        if (CombatActionResolver.IsXPipSpell(action.m_spell)) {
            var xCost = CombatActionResolver.GetXPipCost(action.m_spell, caster);
            caster._usedPipsForExperienceGain += xCost;

            caster.DeductPips((MagicSchool) action.m_spell.m_magicSchoolID, xCost);
        }
        else {
            // Increase the used pips for experience gain by the rank of the spell.
            // Even 0-rank spells will give the caster 1 pip for experience gain.
            caster._usedPipsForExperienceGain += Math.Max((byte) 1, action.m_spell.m_pipCost.m_spellRank);

            caster.DeductPips((MagicSchool) action.m_spell.m_magicSchoolID, action.m_spell.m_pipCost.m_spellRank);
        }
    }

    private static bool ConsumeDispell(CombatDuelSubCircle caster, uint magicSchoolId) {
        var dispellHangingEffect = caster._hangingEffects
            .FirstOrDefault(x => x.m_effectType == kSpellEffects.kDispel
                     && StringHash.Compute(x.m_sDamageType) == magicSchoolId);

        if (dispellHangingEffect is not null) {
            caster._hangingEffects.Remove(dispellHangingEffect);
            return true;
        }
        else {
            return false;
        }
    }

    /// <summary>
    /// The spell's accuracy after the caster's accuracy charms, which a cast spends (a Smoke Screen's -50 takes 50
    /// points), and what it holds as an aura (CombatAuras.Held), which counts on every cast. Each counts for its school's spells, or all of them.
    /// </summary>
    private static int ConsumeHangingAccuracyEffects(int startingAccuracy, CombatDuelSubCircle caster, uint magicSchoolId,
                                                     out int spent) {
        bool ForSchool(SpellEffect x) => x.m_effectType == kSpellEffects.kModifyAccuracy
                                         && (x.m_damageType == magicSchoolId || x.m_sDamageType == "All");
        var accuracyHangingEffects = caster._hangingEffects.Where(ForSchool).ToList();
        spent = accuracyHangingEffects.Count;

        foreach (var effect in accuracyHangingEffects) {
            startingAccuracy += effect.m_effectParam;
            caster._hangingEffects.Remove(effect);
        }

        return startingAccuracy + CombatAuras.Held(caster).Where(ForSchool).Sum(x => x.m_effectParam);
    }

}
