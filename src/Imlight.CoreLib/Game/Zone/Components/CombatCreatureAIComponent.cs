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
 * JOURNEYMAN COMBAT AI
 * ========================================================================
 *
 * PURPOSE:
 * Provides AI decision-making for NPCs in combat, handling targeting, spell selection,
 * and behavioral traits based on configurable personality factors.
 *
 * USAGE EXAMPLE:
 * // Component is automatically attached to qualifying entities
 *
 * NOTE:
 * Requires PathMovementComponent, NpcComponent, and StatsComponent to be attached to the entity.
 * Uses ConfigurationManager for combat behavior settings.
 *
 * TODO:
 *
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 12/03/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Combat;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;

namespace Imlight.CoreLib.Game.Zone.Components;

/// <summary>
/// Handles AI decision-making at a "journeyman" level for NPC entities during combat encounters.
/// </summary>
internal sealed class CombatCreatureAIComponent(ZoneEntity entity) : ZoneEntityComponent(entity), IComponentFactory, IWithTimers {

    private const int COMBAT_DEATH_ANIMATION_IN_MS = 2000;

    public ITimerScheduler Timers { get; set; }

    private readonly float _healingThreshold     = ConfigurationManager.Settings["Combat.HealingThreshold"].AsFloat();
    private readonly float _healingPercentChance = ConfigurationManager.Settings["Combat.HealingPercentChance"].AsFloat();
    private readonly float _preparePassChance    = ConfigurationManager.Settings["Combat.PreparePassChance"].AsFloat();
    private readonly int _damagedAggroIncrease   = ConfigurationManager.Settings["Combat.DamagedAggroIncrease"].AsInt();
    private readonly int _healingAggroIncrease   = ConfigurationManager.Settings["Combat.HealingAggroIncrease"].AsInt();
    private readonly int _provokeAggroIncrease   = ConfigurationManager.Settings["Combat.ProvokeAggroIncrease"].AsInt();
    private readonly int _pacifyAggroDecrease    = ConfigurationManager.Settings["Combat.PacifyAggroDecrease"].AsInt();
    private readonly Dictionary<int, int> _hateTable = [];
    private readonly Random _random = new();

    private PathMovementComponent _pathMovementComponent;
    private NpcComponent _npcComponent;
    private StatsComponent _stats;
    private CombatDuelComponent _currentDuelComponent;
    private CombatDuelSubCircle _currentSubCircle;

    // The chance that the creature will use a spell that is the most damaging spell in its hand.
    private float _intelligenceFactor;
    private bool _determinedSmartThisTurn;

    // The chance that the creature will attack the enemy team. If not, it will "prepare." (blade/heal/shield/trap/etc.)
    private float _aggressivenessFactor;
    private bool _determinedAggressiveThisTurn;

    // The chance that when a creature is preparing, it will buff itself rather than a teammate.
    private float _selfishnessFactor;
    private bool _determinedSelfishThisTurn;

    private Hand _roundHand;
    private string _passReason = "nothing castable";
    private CombatDuelSubCircle[] _friendlySubcircles
        => [.. _currentDuelComponent.ActiveSubCircles.Where(x => x.CurrentTeam == _currentSubCircle.CurrentTeam)];
    private bool _isHealingViable
        => _friendlySubcircles.Any(x => HealthFraction(x.ParticipantGameStats) < _healingThreshold);
    private bool _sentFinalKill;
    private bool _isInDuel;

    internal bool IsDefeated => _sentFinalKill;

    public static bool ShouldAttachToEntity(CoreTemplate template)
        => template is GameObjectTemplate gameObjectTemplate
        && gameObjectTemplate.m_behaviors.Any(x => x is NPCBehaviorTemplate)
        && gameObjectTemplate.m_behaviors.Any(x => x is DuelistBehaviorTemplate);

    public override void OnStart() {
        // Optional for a summoned minion, which must not roam or trip the sigil's OnCreatureMove.
        _pathMovementComponent = Entity.GetComponentOfType<PathMovementComponent>();
        if (_pathMovementComponent is null && !Entity.IsCombatOnlyMinion) {
            Logger.Warning(
                "{0} requires component of type {1} to be attached to the entity. Found on GameObject {2}",
                Logger.Args(
                    nameof(CombatCreatureAIComponent),
                    nameof(PathMovementComponent),
                    Entity.ActiveGameObject.m_debugName
                )
            );
        }

        _npcComponent = Entity.GetComponentOfType<NpcComponent>();
        if (_npcComponent is null) {
            Logger.Warning(
                "{0} requires component of type {1} to be attached to the entity. Found on GameObject {2}",
                Logger.Args(
                    nameof(CombatCreatureAIComponent),
                    nameof(NpcComponent),
                    Entity.ActiveGameObject.m_debugName
                )
            );

            return;
        }

        _intelligenceFactor = _npcComponent.IntelligenceFactor;
        _aggressivenessFactor = _npcComponent.AggressiveFactor;
        _selfishnessFactor = _npcComponent.SelfishnessFactor;

        _stats = Entity.GetComponentOfType<StatsComponent>();
        if (_stats is null) {
            Logger.Warning(
                "{0} requires component of type {1} to be attached to the entity. Found on GameObject {2}",
                Logger.Args(
                    nameof(CombatCreatureAIComponent),
                    nameof(StatsComponent),
                    Entity.ActiveGameObject.m_debugName
                )
            );

            return;
        }
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_ACTORADDEDTODUEL))]
    private void ReceiveCombatAdded(COMBAT_106_PROTOCOL.MSG_ACTORADDEDTODUEL message) {
        if (_sentFinalKill) {
            return;
        }

        _isInDuel = true;
        _currentDuelComponent = message.Duel;
        _currentSubCircle = message.SubCircle;
        _pathMovementComponent?.Stop(); // null for a summoned minion, which has no world movement
        InitiatizeHateTable();
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_NEWROUND))]
    private void ReceiveNewCombatRound(COMBAT_106_PROTOCOL.MSG_NEWROUND message) {
        if (_sentFinalKill) {
            return;
        }

        if (_currentDuelComponent.IsScriptedDuel()) {
            return;
        }

        _roundHand = _currentSubCircle.DrawHand();
        DiscardDeadCards();

        DetermineAttitude();
        var action = DetermineTurnAction();

        // Send the action to the duel actor.
        _currentDuelComponent.ActorRef.Tell(action, Self);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_COMBATEFFECT))]
    private void ReceiveCombatEffect(COMBAT_106_PROTOCOL.MSG_COMBATEFFECT message) {
        if (_sentFinalKill) {
            return;
        }

        // Determine if I am included in the target array.
        var isTarget = message.Targets.Any(x => x.SlotIndex == _currentSubCircle.SlotIndex);
        var isHealing = message.Effect.m_effectType is kSpellEffects.kHeal
                                                    or kSpellEffects.kHealOverTime
                                                    or kSpellEffects.kHealPercent;

        // Ignore if the caster is on my team.
        var isOnMyTeam = message.Caster.CurrentTeam == _currentSubCircle.CurrentTeam;
        if (isOnMyTeam) {
            return;
        }

        if (isTarget) {
            var isPacify = message.Effect.m_effectType is kSpellEffects.kPacify;
            var isProvoke = message.Effect.m_effectType is kSpellEffects.kTaunt;

            int hateValue;
            if (message.Effect.m_effectType == kSpellEffects.kModifyHate) {
                hateValue = message.Effect.m_effectParam;
            }
            else if (isPacify) {
                hateValue = -_pacifyAggroDecrease;
            }
            else if (isProvoke) {
                hateValue = _provokeAggroIncrease;
            }
            else {
                hateValue = _damagedAggroIncrease;
            }

            UpdateHateTable(message.Caster.SlotIndex, hateValue);
        }
        else if (isHealing) {
            UpdateHateTable(message.Caster.SlotIndex, _healingAggroIncrease);
        }
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_COMBATDEATH))]
    private void ReceiveCombatDeath(COMBAT_106_PROTOCOL.MSG_COMBATDEATH message) {
        // Leaving the duel alive: no death animation, and the spawn point is told so it does not count
        // as defeated (told before the delete, which reaches it later through the zone).
        if (message.Survived && !_sentFinalKill && _currentSubCircle?.IsSummonedMinion != true) {
            _sentFinalKill = true;
            Entity.SupervisorRef?.Tell(new ZONE_102_PROTOCOL.MSG_CREATURESURVIVED {
                GameObjectID = Entity.ActiveGameObject.m_globalID,
            });
            Entity.DeleteObject();

            return;
        }

        if (_sentFinalKill || !_isInDuel) {
            Entity.DeleteObject();

            return;
        }

        // A minion has no world to return to: remove and delete now, no death-animation timer. Its own ID: at the end of
        // the duel the circle may already have been emptied.
        if (_currentSubCircle?.IsSummonedMinion == true) {
            _currentDuelComponent.ZoneBroadcast(new DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATREMOVE {
                DuelID = _currentDuelComponent.SigilId,
                ParticipantID = Entity.ActiveGameObject.m_globalID
            });
            _sentFinalKill = true;
            Entity.DeleteObject();

            // Free the sub-circle so a future summon can reuse the slot, unless a newer minion holds it already.
            var holder = _currentSubCircle.ParticipantObject;
            if (holder is null || holder.m_globalID == Entity.ActiveGameObject.m_globalID) {
                CombatDuelComponent.OnMinionRemoved(_currentSubCircle);
            }

            return;
        }

        // I have died. Remove myself from the current duel: by my own ID, as the duel may have ended and emptied my
        // circle before this reached me (the last creatures falling together).
        _currentDuelComponent.ZoneBroadcast(new DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATREMOVE {
            DuelID = _currentDuelComponent.SigilId,
            ParticipantID = Entity.ActiveGameObject.m_globalID
        });

        // Send this message to ourselves again after a delay to delete the entity. This lets the combat death animation play out,
        // and then the entity will be deleted.
        _sentFinalKill = true;
        var delay = TimeSpan.FromMilliseconds(COMBAT_DEATH_ANIMATION_IN_MS);
        Timers.StartSingleTimer("FinalKill", new COMBAT_106_PROTOCOL.MSG_COMBATDEATH(), delay);
    }

    private void DiscardDeadCards() {
        var deadCards = _roundHand.m_spellList.Where(IsDeadCard).ToList();
        if (deadCards.Count == 0) {
            return;
        }

        foreach (var card in deadCards) {
            _currentSubCircle.DiscardCard(card);
        }

        // Refill once only, so a deck of nothing but dead cards cannot loop.
        _roundHand = _currentSubCircle.DrawHand();
    }

    private bool IsDeadCard(Spell spell)
        => !SpellEffectFilter.HasAiRole(spell) || !_currentSubCircle.CanEverAffordSpell(spell);

    private void DetermineAttitude() {
        _determinedSmartThisTurn = _random.NextDouble() < _intelligenceFactor;
        _determinedAggressiveThisTurn = _random.NextDouble() < _aggressivenessFactor;
        _determinedSelfishThisTurn = _random.NextDouble() < _selfishnessFactor;

        Logger.Debug("Duel {0} | Slot {1} | Smart: {2} | Aggressive: {3} | Selfish: {4}",
            Logger.Args(_currentDuelComponent.SigilId,
                _currentSubCircle.SlotIndex,
                _determinedSmartThisTurn,
                _determinedAggressiveThisTurn,
                _determinedSelfishThisTurn));
    }

    private COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE DetermineTurnAction() {
        // If I'm stunned, pass. The resolver ticks the stun down when the action resolves.
        if (_currentSubCircle.CombatParticipant.m_stunned > 0) {
            Logger.Debug("Duel {0} | Slot {1} | Stunned. Passing.",
                Logger.Args(_currentDuelComponent.SigilId, _currentSubCircle.SlotIndex));

            return new COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE {
                Actor = Entity.SelfRef,
                MoveType = (byte) CombatMoveType.Pass,
                SpellSelection = 0,
                SpellTarget = 0,
            };
        }

        // todo: a lone controlled creature has no enemy to pick and passes (guess, unconfirmed).
        if (_currentSubCircle.IsMindControlled && !GetControlledEnemies().Any()) {
            Logger.Debug("Duel {0} | Slot {1} | Mind controlled with no enemy. Passing.",
                Logger.Args(_currentDuelComponent.SigilId, _currentSubCircle.SlotIndex));

            return new COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE {
                Actor = Entity.SelfRef,
                MoveType = (byte) CombatMoveType.Pass,
                SpellSelection = 0,
                SpellTarget = 0,
            };
        }

        _passReason = "nothing castable";
        var action = ChooseCastAction();
        if (action.MoveType == (byte) CombatMoveType.Pass) {
            LogPass();
        }

        return action;
    }

    private COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE ChooseCastAction() {
        // If we want to be aggressive and we have something to cast, do it.
        var hasDamageSpells = GetCastableDamageSpells(_roundHand.m_spellList).Count > 0;
        if (_determinedAggressiveThisTurn && hasDamageSpells) {
            return DetermineAggressiveBehavior();
        }

        return DetermineDefensiveBehavior();
    }

    private void LogPass() {
        var hand = _roundHand.m_spellList;
        var dead = hand.Count(IsDeadCard);
        var notAffordable = hand.Count(x => !IsDeadCard(x) && !_currentSubCircle.HasPipsForSpell(x));

        Logger.Debug(
            "Duel {0} | Slot {1} | Passing ({2}) | Smart: {3} | Aggressive: {4} | Selfish: {5} | Generic pips: {6} | Power pips: {7} | Hand: {8} | Castable damage: {9}, heal: {10}, buff: {11}, debuff: {12} | Dead: {13} | Not affordable: {14}",
            Logger.Args(_currentDuelComponent.SigilId,
                _currentSubCircle.SlotIndex,
                _passReason,
                _determinedSmartThisTurn,
                _determinedAggressiveThisTurn,
                _determinedSelfishThisTurn,
                _currentSubCircle.CombatParticipant.m_pipCount.m_genericPips,
                _currentSubCircle.CombatParticipant.m_pipCount.m_powerPips,
                hand.Count,
                GetCastableDamageSpells(hand).Count,
                GetCastableHealingSpells(hand).Count,
                GetCastableBuffSpells(hand).Count,
                GetCastableDebuffSpells(hand).Count,
                dead,
                notAffordable));
    }

    private COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE DetermineAggressiveBehavior() {
        // We want to cast a spell.
        var msg = new COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE {
            Actor = Entity.SelfRef,
            MoveType = (byte) CombatMoveType.Attack,
            SpellSelection = 0,
            SpellTarget = 0,
        };

        var castableDamageSpells = GetCastableDamageSpells(_roundHand.m_spellList);

        // If we have no castable damage spells, we'll just pass.
        if (castableDamageSpells.Count == 0) {
            Logger.Debug("Duel {0} | Slot {1} | No castable damage spells.",
                Logger.Args(_currentDuelComponent.SigilId, _currentSubCircle.SlotIndex));

            _passReason = "no castable damage";
            msg.MoveType = (byte) CombatMoveType.Pass;
            return msg;
        }

        var targetIdx = GetMostHatedTarget();
        if (targetIdx < 0) {
            _passReason = "no enemy to target";
            msg.MoveType = (byte) CombatMoveType.Pass;
            return msg;
        }

        msg.SpellTarget = (byte) targetIdx;

        // Are we smart enough to use our highest pip spell?
        if (_determinedSmartThisTurn) {
            var highestPipSpell = castableDamageSpells
                .OrderByDescending(x => x.m_pipCost.m_spellRank)
                .FirstOrDefault();
            if (highestPipSpell is not null) {
                msg.SpellSelection = (byte) _roundHand.m_spellList.IndexOf(highestPipSpell);
                return msg;
            }
        }

        // Otherwise, choose a random spell.
        var randomIdx = _random.Next(castableDamageSpells.Count);
        var selectedSpell = castableDamageSpells[randomIdx];
        msg.SpellSelection = (byte) _roundHand.m_spellList.IndexOf(selectedSpell);

        return msg;
    }

    private COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE DetermineDefensiveBehavior() {
        var msg = new COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE {
            Actor = Entity.SelfRef,
            MoveType = (byte) CombatMoveType.Attack,
            SpellSelection = 0,
            SpellTarget = 0,
        };

        // There's a very low chance that we just pass on a prepare turn.
        if (_random.NextDouble() < _preparePassChance) {
            Logger.Debug("Duel {0} | Slot {1} | Preparing, but passing.",
                Logger.Args(_currentDuelComponent.SigilId, _currentSubCircle.SlotIndex));

            _passReason = "defensive pass roll";
            msg.MoveType = (byte) CombatMoveType.Pass;

            return msg;
        }

        // Healing is the highest priority defensive action.
        if (_isHealingViable && _random.NextDouble() < _healingPercentChance) {
            var healingSpells = GetCastableHealingSpells(_roundHand.m_spellList);
            if (healingSpells.Count > 0) {
                return DetermineHealingBehavior();
            }
        }

        // Check what we have available to "prepare" with.
        var buffSpells = GetCastableBuffSpells(_roundHand.m_spellList);
        var debuffSpells = GetCastableDebuffSpells(_roundHand.m_spellList);

        // If we have nothing to prepare with, fall back to attacking.
        // Otherwise damage-only creatures pass every time the aggressiveness RNG fails.
        if (buffSpells.Count == 0 && debuffSpells.Count == 0) {
            return DetermineAggressiveBehavior();
        }

        // We have buffs or debuffs available. There's a small chance we pass anyway.
        if (_random.NextDouble() < _preparePassChance) {
            Logger.Debug("Duel {0} | Slot {1} | Preparing, but passing.",
                Logger.Args(_currentDuelComponent.SigilId, _currentSubCircle.SlotIndex));

            _passReason = "defensive pass roll";
            msg.MoveType = (byte) CombatMoveType.Pass;
            return msg;
        }

        // Flip a coin to either cast a buff or a debuff.
        var coinFlip = _random.NextDouble();
        if (coinFlip < 0.5 && buffSpells.Count > 0) {
            // Cast a buff.
            var randomIdx = _random.Next(buffSpells.Count);
            var selectedSpell = buffSpells[randomIdx];
            msg.SpellSelection = (byte) _roundHand.m_spellList.IndexOf(selectedSpell);

            // Are we selfish? If so, cast it on ourselves.
            if (_determinedSelfishThisTurn) {
                msg.SpellTarget = (uint) _currentSubCircle.SlotIndex;
            }
            else {
                // Otherwise, select a random teammate.
                var randomTeammate = _friendlySubcircles[_random.Next(_friendlySubcircles.Length)];
                msg.SpellTarget = (uint) randomTeammate.SlotIndex;
            }
        }
        else if (debuffSpells.Count > 0) {
            // Cast a debuff on our most hated enemy.
            var randomIdx = _random.Next(debuffSpells.Count);
            var selectedSpell = debuffSpells[randomIdx];
            msg.SpellSelection = (byte) _roundHand.m_spellList.IndexOf(selectedSpell);

            var targetIdx = GetMostHatedTarget();
            if (targetIdx < 0) {
                _passReason = "no enemy to target";
                msg.MoveType = (byte) CombatMoveType.Pass;
                return msg;
            }

            msg.SpellTarget = (byte) targetIdx;
        }

        return msg;
    }

    private COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE DetermineHealingBehavior() {
        // We've determined that we want to heal. Either us or a teammate.
        var castableHealingSpells = GetCastableHealingSpells(_roundHand.m_spellList);
        var msg = new COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE {
            Actor = Entity.SelfRef,
            MoveType = (byte) CombatMoveType.Attack,
            SpellSelection = 0,
            SpellTarget = 0,
        };

        // Determine if we're smart enough to use the highest pip healing spell. Otherwise, choose a random one.
        var selectedSpell = _determinedSmartThisTurn
            ? castableHealingSpells.OrderByDescending(x => x.m_pipCost.m_spellRank).First()
            : castableHealingSpells[_random.Next(castableHealingSpells.Count)];
        msg.SpellSelection = (byte) _roundHand.m_spellList.IndexOf(selectedSpell);

        // If we're below the healing threshold, and selfish enough, heal ourselves.
        var selfThresholdMatched = HealthFraction(_stats.Stats) < _healingThreshold;
        if (selfThresholdMatched && _determinedSelfishThisTurn) {
            msg.SpellTarget = (uint) _currentSubCircle.SlotIndex;
        }
        else {
            // Otherwise, heal the teammate with the lowest health percentage.
            var lowestHealthTeammate = _friendlySubcircles
                .OrderBy(x => HealthFraction(x.ParticipantGameStats))
                .First();

            msg.SpellTarget = (uint) lowestHealthTeammate.SlotIndex;
        }

        return msg;
    }

    private static float HealthFraction(ServerWizGameStats stats)
        => (float) stats.m_currentHitpoints / stats.m_baseHitpoints;

    private List<Spell> GetCastableSpells(List<Spell> spells) {
        var castableSpells = new List<Spell>();
        foreach (var spell in spells) {
            if (!_currentSubCircle.HasPipsForSpell(spell)) {
                continue;
            }

            castableSpells.Add(spell);
        }

        return castableSpells;
    }

    private List<Spell> GetCastableDamageSpells(List<Spell> spells) {
        var castableSpells = GetCastableSpells(spells);

        return SpellEffectFilter.FilterSpellsByOutgoingDamage(castableSpells);
    }

    private List<Spell> GetCastableHealingSpells(List<Spell> spells) {
        var castableSpells = GetCastableSpells(spells);

        return SpellEffectFilter.FilterSpellsByHealing(castableSpells);
    }

    private List<Spell> GetCastableBuffSpells(List<Spell> spells) {
        var castableSpells = GetCastableSpells(spells);

        return SpellEffectFilter.FilterSpellsByBuff(castableSpells);
    }

    private List<Spell> GetCastableDebuffSpells(List<Spell> spells) {
        var castableSpells = GetCastableSpells(spells);

        return SpellEffectFilter.FilterSpellsByDebuff(castableSpells);
    }

    private void InitiatizeHateTable() {
        // Create the hate table, afresh for each duel.
        _hateTable.Clear();
        int start = (_currentSubCircle.SlotIndex < 4) ? 4 : 0;
        int end = (_currentSubCircle.SlotIndex < 4) ? _currentDuelComponent.SubCircles.Length : _currentDuelComponent.SubCircles.Length / 2;

        for (int i = start; i < end; i++) {
            _hateTable.Add(i, 0);
        }

        // Our initial target will be whomever is across from us. The wrap matters for a summoned
        // minion, which sits in a player slot (4-7): +4 alone would land outside the hate table.
        var targetIdx = (_currentSubCircle.SlotIndex + 4) % _currentDuelComponent.SubCircles.Length;
        UpdateHateTable(targetIdx, 1);
    }

    private IEnumerable<CombatDuelSubCircle> GetControlledEnemies()
        => _currentDuelComponent.ActiveSubCircles
            .Where(x => x.IsAlive && x.CurrentTeam != _currentSubCircle.CurrentTeam && CombatParticipantStates.CanBeTargeted(x));

    private int GetMostHatedTarget() {
        // A controlled creature picks a random enemy of its current team instead of using its hate table.
        if (_currentSubCircle.IsMindControlled) {
            var enemies = GetControlledEnemies().ToArray();

            return enemies.Length == 0 ? -1 : enemies[_random.Next(enemies.Length)].SlotIndex;
        }

        var orderedHateTable = _hateTable.OrderByDescending(x => x.Value);

        // Pick the highest hated target that is still alive.
        foreach (var (targetIdx, hateValue) in orderedHateTable) {
            var target = _currentDuelComponent.SubCircles[targetIdx];
            if (target is null || !target.Occupied) {
                continue;
            }

            if (target.IsAlive && CombatParticipantStates.CanBeTargeted(target)) {
                return targetIdx;
            }
        }

        // No enemy can be targeted (all out of reach this round): none, so the creature passes rather than turning on
        // the creature in slot 0.
        return -1;
    }

    private void UpdateHateTable(int targetIdx, int hateValue) {
        // Make sure we aren't targeting ourselves.
        if (targetIdx == _currentSubCircle.SlotIndex) {
            Logger.Error("Creature tried to target itself.");
            return;
        }

        _hateTable[targetIdx] += hateValue;
    }

}
