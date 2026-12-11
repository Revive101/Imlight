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
 * COMBAT PARTICIPANT CONTROLLER
 * ========================================================================
 *
 * PURPOSE:
 * Manages individual participant data and state within a duel, providing
 * methods to modify health, mana, pips, and track spell effects on the participant.
 *
 * USAGE EXAMPLE:
 * var subCircle = new CombatDuelSubCircle(duelActor, radius, rotation, color, index);
 * subCircle.AssignParticipant(actor, participantObject);
 * subCircle.DamageParticipant(damage);
 *
 * NOTE:
 * Each subcircle handles deck management, spell casting costs, and
 * participant-specific stat calculations during effect resolution.
 *
 * TODO:
 * - This should derive from ZoneEntityComponent
 * - Check if creature can be stunned
 *
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using Akka.Actor;
using Imcodec.Cryptography;
using Imcodec.Math;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Effects;
using Imlight.CoreLib.Game.PvP.Data;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace Imlight.CoreLib.Game.Combat;

internal enum CombatSlotType {

    Creature,
    Player

}

/// <summary>
/// Represents a position in the combat duel for a single participant, managing their combat state, spells, and effects.
/// </summary>
/// <remarks>
/// Each subcircle maintains a participant's combat data including their position in the duel, stats, cards, pips,
/// and hanging effects. It provides methods to manipulate the participant's state through damage, healing, and
/// spell effects. Subcircles are assigned to either the player or monster team and positioned within the duel
/// according to the sigil template.
/// </remarks>
public class CombatDuelSubCircle {

    private const float AGGRO_TIME_IN_SECONDS = 0.75f;
    internal const byte MAX_PIP_COUNT = 7;
    private const int MAX_PIP_ROUND_RATE = 10;
    internal const byte PLAYER_HAND_SIZE = 7;
    private const int PARTICIPANT_QUERY_TIMEOUT_SECONDS = 5;
    private const int FIRST_PLAYER_SLOT_INDEX = 4;

    internal string SlotName { get; set; }
    internal CombatSlotType SlotType { get; set; }
    internal int SlotIndex { get; private set; }
    internal Vector3 WorldPosition { get; set; }
    internal float WorldRotation { get; set; }
    internal IActorRef ParticipantActor { get; private set; }
    internal CoreObject ParticipantObject { get; private set; }
    internal ServerWizGameStats ParticipantGameStats { get; private set; }
    // The stats the client gets. A duel that scales stats sends them unscaled and lets the client scale them itself.
    internal WizGameStats ClientGameStats => _clientGameStats ?? ParticipantGameStats?.GetCombatGameStats();
    internal WizGameStats ResolverGameStats => _resolverGameStats ?? CombatParticipant?.m_pGameStats;
    internal CombatParticipant CombatParticipant {
        get => _combatParticipant;
        private set {
            _combatParticipant = value;
            ApplyCheatSettings();
        }
    }

    private CombatParticipant _combatParticipant;
    internal bool IsBoss => CombatParticipant?.m_bossMob == true;
    internal bool AddedToDuel { get; set;}
    internal bool IsSummonedMinion { get; private set; }
    // A creature a cheat brought in: it leaves its circle when it falls, like a minion, and is no kill of its own.
    internal bool SpawnedByCheat { get; set; }
    // Cast out of the duel (an Exit Combat spell): it leaves, standing, when the round ends.
    internal bool LeavesAtRoundEnd { get; set; }
    // While a polymorph stands in for the participant: its own deck, school and health (see CombatPolymorph).
    internal PolymorphSaved PolymorphSaved { get; set; }
    // Its shadow creature and shadow self, and the enemy its shadow creature is set on (see CombatShadow).
    internal ShadowPresence ShadowCreature { get; set; }
    internal ShadowPresence ShadowSelf { get; set; }
    internal ShadowPactState Pact { get; set; }
    internal CombatDuelSubCircle ShadowTarget { get; set; }
    // A sandboxed wizard fights with a copy of their stats, so nothing of the duel reaches the saved wizard.
    internal bool IsSandboxed { get; private set; }
    internal List<SpellEffect> _hangingEffects { get {
        if (CombatParticipant is null) {
            return null;
        }
        if (CombatParticipant is not null && CombatParticipant.m_hangingEffects is null) {
            CombatParticipant.m_hangingEffects = [];
        }

        return CombatParticipant.m_hangingEffects;
    }}
    public uint AvailableSpells {
        get {
            if (_combatDeck is null) {
                return 0;
            }

            return (uint) _combatDeck.RemainingCardCount;
        }
    }
    public uint TotalSpells {
        get {
            if (_combatDeck is null) {
                return 0;
            }

            return (uint) _combatDeck.TotalCardCount;
        }
    }
    internal bool Occupied => ParticipantObject is not null;
    internal bool IsHumanPlayer => ParticipantObject?.m_templateID == 1;
    // A creature of the AI: neither a wizard nor a minion that a wizard or creature summoned.
    internal bool IsAiCreature => Occupied && !IsHumanPlayer && !IsSummonedMinion;
    // The side of the circle the participant stands on; a minion stands on the side of its summoner.
    internal CombatTeam OccupiedTeam => SlotType == CombatSlotType.Creature && Occupied ? CombatTeam.Monster : CombatTeam.Player;
    /// <summary>
    /// The side this participant fights for right now. Differs from <see cref="OccupiedTeam"/> while mind controlled.
    /// </summary>
    internal CombatTeam CurrentTeam => CombatParticipant is null
        ? OccupiedTeam
        : (CombatTeam) CombatParticipant.m_teamID;
    internal bool IsMindControlled => CombatParticipant?.m_mindcontrolled > 0;
    internal bool IsAlive => ParticipantGameStats?.m_currentHitpoints > 0;
    /// <summary>
    /// The participant's cheat settings (the client's CombatCheatSettings), kept in its participant for the client too.
    /// </summary>
    internal CombatCheatFlags CheatFlags { get; private set; }

    internal bool HasCheat(CombatCheatFlags flag) => (CheatFlags & flag) != 0;
        internal bool CheatBlockCrit => HasCheat(CombatCheatFlags.BlockCrit);

    internal void SetCheatFlags(CombatCheatFlags flags) {
        CheatFlags = flags;
        ApplyCheatSettings();
    }

    private void ApplyCheatSettings() {
        if (_combatParticipant is null || (CheatFlags == CombatCheatFlags.None && _combatParticipant.m_cheatSettings is null)) {
            return;
        }

        (_combatParticipant.m_cheatSettings ??= new CombatCheatSettings()).m_settings = (uint) CheatFlags;
    }

    internal CombatDeck _combatDeck;
    private WizGameStats _clientGameStats;
    private WizGameStats _resolverGameStats;
    internal readonly CombatDuelComponent _duelActor;
    internal Wizard _wizard;
    internal int _usedPipsForExperienceGain = 0;

    private readonly float _radius;
    private readonly float _rotation;
    private readonly Color _color;

    // ctor
    internal CombatDuelSubCircle(CombatDuelComponent duelActor, float radius, float rotation, Color color, int index) {
        _duelActor = duelActor;
        _radius = radius;
        _rotation = rotation;
        _color = color;
        SlotIndex = index;
    }

    internal CombatParticipant AssignParticipant(IActorRef actor, CoreObject participantObject, bool isSummonedMinion = false,
                                                 int minionOwnerSubCircle = 0) {
        ParticipantActor = actor;
        ParticipantObject = participantObject;
        IsSummonedMinion = isSummonedMinion;

        // Set the CombatParticipant based on what team they are. A participant that does not answer is dropped.
        var initialized = IsHumanPlayer
            ? InitializePlayerSubCircle()
            : InitializeCreatureSubCircle(isSummonedMinion, minionOwnerSubCircle);
        if (!initialized) {
            Logger.Warning("Duel {0} | Slot {1} | Participant did not answer its stats query; slot left empty.",
                Logger.Args(_duelActor.Duel?.m_duelID.Full, SlotIndex));
            RemoveParticipant();

            return null;
        }

        // Inform the actor that they've been added to a duel.
        var msg = new COMBAT_106_PROTOCOL.MSG_ACTORADDEDTODUEL {
            DuelActor = _duelActor.ActorRef,
            Duel = _duelActor,
            SubCircle = this,
            SlotPosition = WorldPosition,
            SlotOrientation = WorldRotation
        };
        ParticipantActor.Tell(msg);

        // We don't need to await this.
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
        PlayEntranceAnimation(participantObject, actor);
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed

        return this.CombatParticipant;
    }

    internal void RemoveParticipant() {
        // A polymorphed participant leaves as itself, so a wizard never keeps the form's health.
        CombatPolymorph.End(this);
        PolymorphSaved = null;
        CombatShadow.Clear(this);
        ParticipantActor = null;
        ParticipantObject = null;
        CombatParticipant = null;
        AddedToDuel = false;
        SpawnedByCheat = false;
        LeavesAtRoundEnd = false;
    }

    internal Hand DrawHand() {
        var newHand = _combatDeck.GetHand();
        CombatParticipant.m_pHand = newHand;

        return newHand;
    }

    internal Hand GetCurrentHand() {
        // As-is, no draw or refill: a discard frees a slot this turn and the client must see it open.
        return new() { m_spellList = _combatDeck.LastGivenHand ?? [] };
    }

    /// <summary>
    /// Appends the given spells to the current hand, created from the template IDs.
    /// </summary>
    internal void AddSpellsToHand(uint[] spellTemplateIds) {
        if (_combatDeck is null) {
            return;
        }

        foreach (var tid in spellTemplateIds ?? []) {
            var spell = SpellFactory.GetSpell(tid);
            if (spell is not null) {
                _combatDeck.AddCardToHand(spell);
            }
        }
    }

    /// <summary>
    /// Empties the current hand.
    /// </summary>
    internal void ClearHand() {
        _combatDeck?.ClearHand();
    }

    /// <summary>
    /// Sets this participant's pips to exactly the given count of generic pips, no power pips, capped at
    /// the max.
    /// </summary>
    internal void SetPips(int count) {
        if (CombatParticipant is null) {
            return;
        }

        CombatParticipant.m_pipCount.m_genericPips = (byte) Math.Clamp(count, 0, MAX_PIP_COUNT);
        CombatParticipant.m_pipCount.m_powerPips = 0;
    }

    internal void DiscardCard(Spell spell) {
        _combatDeck.Discard(spell);
    }

    internal Spell GetSpellFromLastHand(byte index) {
        if (_combatDeck.LastGivenHand is null || index >= _combatDeck.LastGivenHand.Count) {
            return null;
        }

        return _combatDeck.LastGivenHand[index];
    }

    /// <summary>
    /// What the last pip gain did, as the client's Duel::UpdateOnePip records it: 0 nothing, 1 a pip, 2 a power pip,
    /// 4 a pip converted to a power pip at full pips, 5 no pips to gain.
    /// </summary>
    internal uint AcquiredPipType { get; private set; } = 1;

    /// <summary>
    /// The round's pip gain, as the client's Duel::UpdateOnePip: nothing at a Dampen-style cap; at full pips a roll to
    /// convert a pip to a power pip; else one pip, power on the power pip roll.
    /// </summary>
    internal void DoPipGain() {
        AcquiredPipType = 0;
        var globalEffects = CombatEffectApplicator.GetCurrentGlobalEffects(_duelActor.Duel).ToList();
        GainPips(globalEffects);
        CountDownPipRoundRates();
    }

    private void GainPips(List<SpellEffect> globalEffects) {
        var totalPips = CombatPipPayment.TotalPips(CombatParticipant.m_pipCount);
        var cap = globalEffects.FirstOrDefault(x => x.m_effectType == kSpellEffects.kDampen)?.m_effectParam ?? 0;
        if (cap != 0 && totalPips >= cap) {
            return;
        }

        if (totalPips >= MAX_PIP_COUNT) {
            ConvertPip();

            return;
        }

        var chance = DeterminePowerPipChance(globalEffects);
        var count = PipRoundRate(globalEffects);
        if (count <= 0) {
            AcquiredPipType = 5;

            return;
        }

        // One roll for the round: every pip it gives is a power pip or every one a pip, none past full.
        var roll = Random.Shared.NextSingle() * 100.0f;
        var gainedPowerPip = chance > roll;
        Logger.Debug("Slot {0} | Pip gain | Chance {1} | Roll {2} | Type {3} | Count {4}",
            Logger.Args(SlotIndex, chance, roll, gainedPowerPip ? 2 : 1, count));

        AcquiredPipType = gainedPowerPip ? 2u : 1u;
        for (var i = 0; i < count && CombatPipPayment.TotalPips(CombatParticipant.m_pipCount) < MAX_PIP_COUNT; i++) {
            if (gainedPowerPip) {
                CombatParticipant.m_pipCount.m_powerPips++;
            }
            else {
                CombatParticipant.m_pipCount.m_genericPips++;
            }
        }
    }

    /// <summary>
    /// Adds a pip round rate change (Quicken, Impede): the client's AddPipRoundRate, a delta for a number of rounds.
    /// </summary>
    internal void AddPipRoundRate(int delta, int rounds) {
        if (CombatParticipant is null) {
            return;
        }

        (CombatParticipant.m_pipRoundRates ??= []).Add(new ModifyPipRoundRateData { m_delta = delta, m_rounds = rounds });
    }

    // The pips a round gives, as the client's: 1 plus the participant's rate changes and a global's, from 0 to 10.
    private int PipRoundRate(List<SpellEffect> globalEffects) {
        var rate = 1 + (CombatParticipant.m_pipRoundRates?.Where(x => x is not null).Sum(x => x.m_delta) ?? 0)
                     + globalEffects.Where(x => x.m_effectType == kSpellEffects.kModifyPipRoundRate).Sum(x => x.m_effectParam);

        return Math.Clamp(rate, 0, MAX_PIP_ROUND_RATE);
    }

    // After the round's pip gain each rate change counts a round down and those spent go (the client's own pass).
    private void CountDownPipRoundRates() {
        var rates = CombatParticipant.m_pipRoundRates;
        if (rates is null) {
            return;
        }

        foreach (var rate in rates.Where(x => x is not null)) {
            rate.m_rounds--;
        }

        rates.RemoveAll(x => x is null || x.m_rounds <= 0);
    }

    // At full pips: a pip becomes a power pip on the pip conversion roll (0 to 99) or the pip convert cheat.
    private void ConvertPip() {
        var chance = PipConversionPercent();
        var roll = Random.Shared.NextSingle() * 99.0f;
        if (!(chance > roll) && !HasCheat(CombatCheatFlags.PipConvert)) {
            return;
        }

        Logger.Debug("Slot {0} | Pip conversion | Chance {1} | Roll {2}", Logger.Args(SlotIndex, chance, roll));
        AcquiredPipType = 4;
        if (CombatParticipant.m_pipCount.m_genericPips > 0) {
            CombatParticipant.m_pipCount.m_genericPips--;
            CombatParticipant.m_pipCount.m_powerPips++;
        }
    }

    /// <summary>
    /// The chance, in percent, that a pip converts at full pips: the client's CalcPipConversionPercent. For each school,
    /// its rating (all-school base and rating plus the school's) through the level's values in WizStatisticEffectConfig:
    /// min(cap, scalarBase * rating - max(0, (level - threshold) * scalingFactor)), at least 0.01 for any rating; the best.
    /// </summary>
    private float PipConversionPercent() {
        var stats = ResolverGameStats;
        var config = WizStatisticEffectConfigLoader.Config;
        var perSchool = stats?.m_pipConversionRatingPerSchool;
        if (config?.m_pipConversionLevelData is null || perSchool is null) {
            return 0.0f;
        }

        var level = ParticipantGameStats?.Level ?? 0;
        var values = config.m_pipConversionLevelData.FirstOrDefault(x => x is not null && level >= x.m_minLevel)?.m_levelValues;
        if (values is null) {
            return 0.0f;
        }

        var best = 0.0f;
        for (var i = 0; i < perSchool.Count; i++) {
            var rating = stats.m_pipConversionBaseAllSchools + stats.m_pipConversionRatingAll + perSchool[i];
            if (stats.m_pipConversionBasePerSchool is { } basePerSchool && i < basePerSchool.Count) {
                rating += basePerSchool[i];
            }

            var school = rating > 0 ? 0.01f : 0.0f;
            foreach (var value in values.Where(x => x is not null)) {
                var penalty = Math.Max(0.0f, (level - config.m_pipConversionLevelThreshold) * value.m_scalingFactor);
                var percent = Math.Max(0.0f, value.m_scalarBase * rating - penalty);
                if (rating != 0) {
                    percent = Math.Max(0.01f, percent);
                }

                school = Math.Max(Math.Min(value.m_capValue, percent), school);
            }

            best = Math.Max(best, school);
        }

        return best * 100.0f;
    }

    internal bool HasSchoolMastery(uint magicSchoolID) {
        if (ParticipantGameStats.m_schoolID == magicSchoolID) {
            return true;
        }

        return (MagicSchool) magicSchoolID switch {
            MagicSchool.Storm   => ParticipantGameStats.m_stormMastery   > 0,
            MagicSchool.Fire    => ParticipantGameStats.m_fireMastery    > 0,
            MagicSchool.Ice     => ParticipantGameStats.m_iceMastery     > 0,
            MagicSchool.Myth    => ParticipantGameStats.m_mythMastery    > 0,
            MagicSchool.Life    => ParticipantGameStats.m_lifeMastery    > 0,
            MagicSchool.Death   => ParticipantGameStats.m_deathMastery   > 0,
            MagicSchool.Balance => ParticipantGameStats.m_balanceMastery > 0,
            _ => false,
        };
    }

    internal bool HasSchoolMastery(string school) {
        if (Enum.TryParse<MagicSchool>(school, out var magicSchool)) {
            return HasSchoolMastery((uint)magicSchool);
        }

        Logger.Warning("Unknown magic school \"{School}\" on a spell or item; mastery is treated as absent.", Logger.Args(school));

        return false;
    }

    internal T GetStatBySchool<T>(List<T> list, string magicSchool) {
        if (list is null) {
            return default;
        }
        if (!typeof(T).IsPrimitive && !typeof(T).IsEnum) {
            throw new ArgumentException("List items must be primitive types or enums");
        }

        // Check if we're over the max index.
        var maxIndex = MagicSchools.GetMaxMagicSchoolIndex();
        if (list.Count < maxIndex) {
            throw new ArgumentException("List must have a count equal to the max magic school index.");
        }

        var school = MagicSchools.GetMagicSchool(magicSchool);
        if (school is null) {
            Logger.Error("Duel {DuelId} | Slot {Slot} | Unknown magic school \"{School}\"; its stat counts as zero.",
                Logger.Args(_duelActor.Duel?.m_duelID.Full, SlotIndex, magicSchool));

            return default;
        }

        return list[school.m_schoolIndex];
    }

    internal bool HasPipsForSpell(Spell spell) {
        if (!CombatShadowPips.HasShadowPipsFor(this, spell)) {
            return false;
        }

        // X-pip spells scale to any pip count; no fixed minimum.
        if (CombatActionResolver.IsXPipSpell(spell)) {
            return true;
        }

        return CombatPipPayment.CanPay(this, spell);
    }

    /// <summary>
    /// Whether this participant could ever hold enough pips for the spell, counting school mastery.
    /// </summary>
    internal bool CanEverAffordSpell(Spell spell) {
        if (!CombatShadowPips.CanEverHoldShadowPipsFor(this, spell)) {
            return false;
        }

        if (CombatActionResolver.IsXPipSpell(spell)) {
            return true;
        }

        var maxPips = HasSchoolMastery(spell.m_magicSchoolID)
            ? MAX_PIP_COUNT * 2
            : MAX_PIP_COUNT;

        return maxPips >= spell.m_pipCost.m_spellRank;
    }

    internal bool TryStun(int rounds) {
        if (IsBoss) {
            return false;
        }

        CombatParticipant.m_stunned = rounds;

        return true;
    }

    internal bool TryMindControl(int turns, CombatTeam newTeam) {
        if (IsBoss || newTeam > CombatTeam.Monster || newTeam == CurrentTeam) {
            return false;
        }

        CombatParticipant.m_mindcontrolled = turns;
        CombatParticipant.m_teamID = (int) newTeam;

        return true;
    }

    internal void EndMindControlTick() {
        CombatParticipant.m_mindcontrolled--;
        if (CombatParticipant.m_mindcontrolled > 0) {
            return;
        }

        CombatParticipant.m_mindcontrolled = 0;
        CombatParticipant.m_teamID = CombatParticipant.m_originalTeam;
    }

    /// <summary>
    /// A percent of the participant's maximum health, as the client works it out: truncated, in single precision.
    /// </summary>
    internal int PercentOfMaxHealth(int percent) => (int) ((float) (percent * ParticipantGameStats.m_baseHitpoints) / 100.0f);

    internal void DamageParticipant(int damage) {
        // Each hit counts this participant's delayed casts down (the client's CheckDelayCasts).
        CombatDelayedCasts.OnDamage(this, damage);

        // God mode (the client's Invincible cheat): every change to health puts it back to full.
        if (HasCheat(CombatCheatFlags.Invincible)) {
            damage = ParticipantGameStats.m_currentHitpoints - ParticipantGameStats.m_baseHitpoints;
        }

        // If the participant is a player, update their health.
        if (_wizard is not null && !IsSandboxed) {
            var currentHealth = ParticipantGameStats.m_currentHitpoints;
            var newHealth = currentHealth - damage;

            // Make sure the health doesn't go below 0.
            if (newHealth < 0) {
                newHealth = 0;
            }

            // Update the health of the player.
            _wizard.UpdateHealth(newHealth);
        }
        else {
            // Make sure the health doesn't go below 0.
            if (ParticipantGameStats.m_currentHitpoints - damage < 0) {
                ParticipantGameStats.m_currentHitpoints = 0;
            }
            else {
                ParticipantGameStats.m_currentHitpoints -= damage;
            }
        }
    }

    internal void HealParticipant(int heal) {
        // If the participant is a player, update their health.
        if (_wizard is not null && !IsSandboxed) {
            var currentHealth = ParticipantGameStats.m_currentHitpoints;
            var newHealth = currentHealth + heal;

            // Make sure the health doesn't go above the max health.
            if (newHealth > ParticipantGameStats.m_baseHitpoints) {
                newHealth = ParticipantGameStats.m_baseHitpoints;
            }

            // Update the health of the player.
            _wizard.UpdateHealth(newHealth);
        }
        else {
            // Make sure the health doesn't go above the max health.
            if (ParticipantGameStats.m_currentHitpoints + heal > ParticipantGameStats.m_baseHitpoints) {
                ParticipantGameStats.m_currentHitpoints = ParticipantGameStats.m_baseHitpoints;
            }
            else {
                ParticipantGameStats.m_currentHitpoints += heal;
            }
        }
    }

    internal void DeductMana(int mana, float clientSyncDelaySeconds = 0f) {
        // If the participant is a player, update their mana.
        // Creature's don't have mana.
        if (_wizard is not null && IsSandboxed) {
            ParticipantGameStats.m_currentMana = Math.Max(0, ParticipantGameStats.m_currentMana - mana);
        } else if (_wizard is not null) {
            var currentMana = ParticipantGameStats.m_currentMana;
            var newMana = currentMana - mana;

            // Make sure the mana doesn't go below 0.
            if (newMana < 0) {
                newMana = 0;
            }

            // Update the mana of the player.
            _wizard.UpdateMana(newMana);

            // Update the client mana display.
            _duelActor?.ScheduleManaSync(this, newMana, clientSyncDelaySeconds);
        }
    }

    internal void DeductPips(MagicSchool school, byte spellRank) {
        CombatPipPayment.Pay(this, (uint) school, spellRank);
    }

    internal void DeductAllPips() {
        var ourPipCount = CombatParticipant.m_pipCount;
        ourPipCount.m_powerPips = 0;
        ourPipCount.m_genericPips = 0;
        CombatPipPayment.ClearSchoolPips(ourPipCount);
    }

    internal void Reshuffle() => _combatDeck.Reshuffle();

    /// <summary>
    /// Adds copies of a battle card to this participant's deck.
    /// </summary>
    /// <param name="templateId">The template id of the spell to add.</param>
    /// <param name="copies">How many copies to add.</param>
    /// <param name="onTop">Whether the copies go on top of the draw pile instead of the random pool.</param>
    /// <returns>True if the copies were added.</returns>
    internal bool AddBattleCards(uint templateId, int copies, bool onTop)
        => _combatDeck is not null && _combatDeck.AddBattleCards(templateId, copies, onTop);

    /// <summary>
    /// Draws a random treasure card from the vault and adds it to the current hand.
    /// </summary>
    /// <returns>The drawn spell, or null if no vault cards available or hand is full.</returns>
    internal Spell DrawFromVault() => _combatDeck.DrawFromVault();

    /// <summary>
    /// Gets the number of treasure cards remaining in the vault.
    /// </summary>
    internal int VaultRemainingCount => _combatDeck.VaultRemainingCount;

    /// <summary>
    /// Gets the number of treasure cards currently in the hand.
    /// </summary>
    internal int TreasureCardsInHand => _combatDeck.TreasureCardsInHand;

    /// <summary>
    /// Permanently consumes a successfully cast treasure card from the vault.
    /// </summary>
    internal uint ConsumeFromVault(Spell spell) => _combatDeck.ConsumeFromVault(spell);

    private bool InitializePlayerSubCircle() {
        // todo: this method is a mess.
        // todo: the duel flow needs the participant before it continues, so this still waits (bounded) on the player.
        var queryCharacterMsg = new CHARACTER_103_PROTOCOL.MSG_QUERYACTIVEWIZARD();
        if (!TryAskParticipant<CHARACTER_103_PROTOCOL.MSG_CHARACTER>(queryCharacterMsg, out var characterResponse)) {
            return false;
        }

        _wizard = characterResponse.Wizard;
        IsSandboxed = _duelActor.Duel.m_bPVP;
        ParticipantGameStats = IsSandboxed ? _wizard.GameStats.CopyForDuel() : _wizard.GameStats;
        var combatStats = ParticipantGameStats.GetCombatGameStats();
        if (IsSandboxed && PvPLeagueScaling.TryScaleDuelStats(_duelActor.PvPLeagueId, ParticipantGameStats)) {
            _clientGameStats = combatStats;
            _resolverGameStats = ParticipantGameStats.GetCombatGameStats();
        }

        // Collage spells the player has learned and temporary spells (perhaps from equipment)
        // into one list to create the combat hand. Treasure cards go into a separate vault.
        var allSpells = new List<CombatDeckSpellData>();
        var vaultSpells = new List<CombatDeckSpellData>();
        if (_wizard.SpellbookBehavior.SpellList is not null) {
            foreach (var spell in _wizard.SpellbookBehavior.SpellList) {
                var template = CoreObjectFactory.GetCoreTemplate(spell.m_templateID);
                var isTreasureCard = template is SpellTemplate spellTemplate
                    && (spellTemplate.m_Treasure || ((string)spellTemplate.m_name).EndsWith(" TC"));

                // A deck entry the player hasn't learned can only be a treasure card (item cards live in
                // TemporarySpells). Guarded on a populated list so an empty list can't misclassify the deck.
                if (!isTreasureCard
                    && _wizard.SpellbookBehavior.LearnedSpellTemplateIds is { Count: > 0 }
                    && !_wizard.SpellbookBehavior.LearnedSpellTemplateIds.Contains(spell.m_templateID)) {
                    isTreasureCard = true;
                }

                if (isTreasureCard) {
                    // Treasure cards go to the vault (separate pool, drawn on demand).
                    vaultSpells.Add(new CombatDeckSpellData {
                        TemplateId = spell.m_templateID,
                        Quantity = spell.m_quantity,
                        IsTreasureCard = true
                    });
                }
                else {
                    // Regular spells go to the main deck.
                    allSpells.Add(new CombatDeckSpellData {
                        TemplateId = spell.m_templateID,
                        Quantity = spell.m_quantity,
                    });
                }
            }
        }

        // Count temporary spells as 1 quantity, skipping any that the player
        // has excluded via the spell deck UI (MSG_UPDATEITEMSPELLEXCLUSIONLIST).
        var temporarySpells = new List<CombatDeckSpellData>();
        var equippedDeckId = _wizard.EquipmentBehavior.SlotList
            .FirstOrDefault(s => s.SlotType == EquipmentSlotType.Deck)?.ItemId;
        // Each excluded copy leaves one copy of its card out: the rest still go in.
        var excludedLeft = new Dictionary<uint, int>();
        foreach (var tempSpell in _wizard.SpellbookBehavior.TemporarySpells) {
            if (equippedDeckId != null && !excludedLeft.ContainsKey(tempSpell.m_templateID)) {
                excludedLeft[tempSpell.m_templateID]
                    = _wizard.SpellbookBehavior.ExcludedItemSpellCount(equippedDeckId.Value, tempSpell.m_templateID);
            }

            if (excludedLeft.GetValueOrDefault(tempSpell.m_templateID) > 0) {
                excludedLeft[tempSpell.m_templateID]--;
                continue;
            }

            // If the spell data already exists, increase the quantity.. otherwise add it.
            var existingSpell = temporarySpells.Find(s => s.TemplateId == tempSpell.m_templateID);
            if (existingSpell is not null) {
                existingSpell.Quantity++;
            }
            else {
                temporarySpells.Add(new CombatDeckSpellData {
                    TemplateId = tempSpell.m_templateID,
                    Quantity = 1,
                    IsItemCard = true
                });
            }
        }
        allSpells.AddRange(temporarySpells);
        Logger.Debug("Slot {0} | Deck: {1} spells, {2} item cards of {3} ({4} excluded), {5} treasure cards",
            Logger.Args(SlotIndex, allSpells.Count - temporarySpells.Count, temporarySpells.Sum(s => s.Quantity),
                _wizard.SpellbookBehavior.TemporarySpells.Count,
                _wizard.SpellbookBehavior.TemporarySpells.Count - temporarySpells.Sum(s => s.Quantity), vaultSpells.Count));
        _combatDeck = new CombatDeck(allSpells, vaultSpells, PLAYER_HAND_SIZE);

        CombatParticipant = new CombatParticipant {
            m_ownerID = ParticipantObject.m_globalID,
            m_templateID = 219902325553, // recorded from live
            m_isPlayer = true,
            m_zoneID = _duelActor.SigilId,
            m_isMonster = 0,
            m_teamID = (int) OccupiedTeam,
            m_primaryMagicSchoolID = (int) _wizard.MagicSchoolBehavior.MagicSchool,
            m_pipCount = DetermineStartingPips(),
            m_pipRoundRates = new(),
            m_originalTeam = (int) OccupiedTeam,
            m_maxHandSize = PLAYER_HAND_SIZE,
            m_playerHealth = ParticipantGameStats.m_currentHitpoints,
            m_maxPlayerHealth = ParticipantGameStats.m_baseHitpoints,
            // The client's crit sim reads the participant level from m_mobLevel (it zeroes its
            // crit chance below the level threshold when this is missing).
            m_mobLevel = ParticipantGameStats.Level,
            m_myTeamTurn = _duelActor.Duel.m_firstTeamToAct == (int) OccupiedTeam,
            m_pGameStats = combatStats,
            m_pPlayDeck = new PlayDeck(),
            m_subcircle = SlotIndex,
            m_dynamicSymbol = DynamicSymbol,
            m_PipsSuspended = false,
            m_pvp = IsSandboxed,

            m_color = _color,
            m_rotation = _rotation,
            m_radius = _radius,
        };

        // The player's QA cheats, in the participant before the client is sent it (its own copy of the fight reads them).
        if (TryAskParticipant<COMBAT_106_PROTOCOL.MSG_CHEATSETTINGS>(new COMBAT_106_PROTOCOL.MSG_QUERYCHEATSETTINGS(), out var cheats)) {
            SetCheatFlags((CombatCheatFlags) cheats.Flags);
        }
        CombatArchmastery.InitializeForPlayer(this);

        return true;
    }

    private bool TryAskParticipant<T>(object message, out T response) where T : class {
        try {
            response = ParticipantActor
                .Ask<T>(message, TimeSpan.FromSeconds(PARTICIPANT_QUERY_TIMEOUT_SECONDS))
                .GetAwaiter()
                .GetResult();
        }
        catch (Exception) {
            response = null;
        }

        return response is not null;
    }

    private bool InitializeCreatureSubCircle(bool asMinion = false, int minionOwnerSubCircle = 0) {
        var queryGameStatsMsg = new COMBAT_106_PROTOCOL.MSG_QUERYCREATURESTATS();
        if (!TryAskParticipant<COMBAT_106_PROTOCOL.MSG_CREATURESTATS>(queryGameStatsMsg, out var creatureStats)) {
            return false;
        }

        // Convert the creature stats to a combat deck.
        var spellData = new List<CombatDeckSpellData>();
        foreach (var spell in creatureStats.SpellList) {
            if (spell is null) {
                continue;
            }

            spellData.Add(new CombatDeckSpellData {
                TemplateId = spell.m_templateID,
                Quantity = spell.m_quantity
            });
        }

        _combatDeck = new CombatDeck(spellData, [], PLAYER_HAND_SIZE);

        ParticipantGameStats = creatureStats.GameStats;
        CombatParticipant = new CombatParticipant {
            m_ownerID = ParticipantObject.m_globalID,
            m_templateID = 2199023290637, // Captured 2199023290637 from live
            m_isPlayer = false,
            m_zoneID = _duelActor.SigilId,
            m_isMonster = 0, // Live server sends 0
            // Minions are creatures on the player team; m_isPlayer stays false.
            m_teamID = (int) OccupiedTeam,
            m_originalTeam = asMinion ? (int) OccupiedTeam : 0,
            m_bossMob = creatureStats.IsBoss,
            m_isMinion = asMinion,
            m_maxHandSize = PLAYER_HAND_SIZE,
            m_primaryMagicSchoolID = (int) creatureStats.MagicSchool,
            m_pipCount = DetermineStartingPips(),
            m_pipRoundRates = new(),
            m_playerHealth = creatureStats.GameStats.m_currentHitpoints,
            m_maxPlayerHealth = creatureStats.GameStats.m_baseHitpoints,
            // todo: a PvE minion has always been told it acts with the creatures, is that right?
            m_myTeamTurn = _duelActor.Duel.m_firstTeamToAct == (int) (_duelActor.Duel.m_bPVP ? OccupiedTeam : CombatTeam.Monster),
            m_pGameStats = creatureStats.GameStats.GetCombatGameStats(),
            m_mobLevel = creatureStats.CombatLevel,

            m_minionStartingHealth = asMinion ? creatureStats.GameStats.m_currentHitpoints : 0,
            m_curMaxHP = asMinion ? creatureStats.GameStats.m_baseHitpoints : 0,
            // The client links a minion to its owner through this sub-circle.
            m_minionSubCircle = asMinion ? minionOwnerSubCircle : 0,

            m_subcircle = SlotIndex,
            m_dynamicSymbol = (DynamicSigilSymbol) (SlotIndex + 1),
            m_pvp = _duelActor.Duel.m_bPVP,

            m_color = _color,
            m_rotation = _rotation,
            m_radius = _radius,
        };
        CombatArchmastery.InitializeForCreature(this, spellData);

        Logger.Debug("Slot {0} | Creature added | Team {1} | Original team {2} | Boss {3}",
            Logger.Args(SlotIndex, CombatParticipant.m_teamID, CombatParticipant.m_originalTeam, CombatParticipant.m_bossMob));

        return true;
    }

    private async Task PlayEntranceAnimation(CoreObject participantObject, IActorRef participantActor) {
        // Send the "Sigil" state to the zone so the client transitions the object.
        _duelActor.ZoneBroadcast(new GAME_5_PROTOCOL.MSG_ENTERSTATE {
            GameObjectID = participantObject.m_globalID,
            State = StringHash.Compute("Sigil")
        });

        // Send aggro to the participant.
        _duelActor.ZoneBroadcast(new WIZARD_12_PROTOCOL.MSG_AGGRO {
            GlobalID = participantObject.m_globalID,
            LocX = WorldPosition.X,
            LocY = WorldPosition.Y,
            LocZ = WorldPosition.Z,
            Yaw = WorldRotation,
            SigilGID = _duelActor.SigilId
        });

        // Set the actual position of the game object to the sigil.
        participantObject.m_location = new Vector3(WorldPosition.X, WorldPosition.Y, WorldPosition.Z);
        participantObject.m_orientation = new Vector3(0, 0, WorldRotation);

        // Wait the amount of time it takes for the actor to enter the sigil, then set
        // their state to stationary.
        await Task.Delay((int) (AGGRO_TIME_IN_SECONDS * 1000));

        // Broadcast the "Stationary" state to the zone so the client knows the
        // entrance animation is complete and the participant is now at the sigil.
        _duelActor.ZoneBroadcast(new GAME_5_PROTOCOL.MSG_ENTERSTATE {
            GameObjectID = participantObject.m_globalID,
            State = StringHash.Compute("Stationary")
        });
    }

    private DynamicSigilSymbol DynamicSymbol
        => SlotType == CombatSlotType.Creature
            ? (DynamicSigilSymbol) (SlotIndex + 1)
            : DynamicSigilSymbol.Sun + (SlotIndex - FIRST_PLAYER_SLOT_INDEX);

    private PipCount DetermineStartingPips() {
        CombatShadowPips.ResetGauge(ParticipantGameStats);
        var pipCount = new PipCount() {
            m_powerPips = ParticipantGameStats.m_startingPowerPips,
            m_genericPips = ParticipantGameStats.m_startingPips
        };

        // Ensure that the total number of pips does not exceed MAX_PIP_COUNT.
        if (pipCount.m_genericPips + pipCount.m_powerPips > MAX_PIP_COUNT) {
            int excessPips = pipCount.m_genericPips + pipCount.m_powerPips - MAX_PIP_COUNT;

            // Reduce generic pips first if there is an excess
            if (excessPips <= pipCount.m_genericPips) {
                pipCount.m_genericPips -= (byte) excessPips;
            }
            else {
                // If excess pips are more than generic pips, set generic pips to 0
                // and adjust power pips accordingly
                excessPips -= pipCount.m_genericPips;
                pipCount.m_genericPips = 0;
                pipCount.m_powerPips -= (byte) excessPips;
            }
        }

        return pipCount;
    }

    private float DeterminePowerPipChance(List<SpellEffect> globalEffects) {
        // Scripted duels never grant power pips.
        if (_duelActor.IsScriptedDuel()) {
            return -0.0001f;
        }

        var stats = ResolverGameStats;
        var chance = 100.0f * (stats.m_powerPipBase + stats.m_powerPipBonusPercentAll);
        foreach (var effect in globalEffects.Concat(CombatAuras.Held(this)).Where(x => x.m_effectType == kSpellEffects.kModifyPowerPipChance)) {
            chance += effect.m_effectParam;
        }

        return chance;
    }

}
