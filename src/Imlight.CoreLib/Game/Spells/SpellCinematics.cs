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
 * SPELL CINEMATICS MANAGEMENT SYSTEM
 * ========================================================================
 * 
 * PURPOSE:
 * Provides centralized loading and retrieval of spell cinematic templates
 * with methods to extract timing information for different spell stages
 * as they are defined in the Root.wad
 * 
 * USAGE EXAMPLE:
 * var castTime = SpellCinematics.GetCastTime(spellBaseName);
 * var playTime = SpellCinematics.GetSpellPlayTime(spellBaseName);
 * 
 * NOTE:
 * A stage a spell's template lacks is read from the fallback template, as the
 * client's cinematic manager does when it builds a combat cinematic.
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Spells;

/// <summary>
/// Loads the cinematic templates and reads the stage durations the client plays for a combat action.
/// </summary>
internal class SpellCinematics : RootDirectoryResourceSingleton<SpellCinematics>, IMemoryStreamDisposable {

    private const string FALLBACK_CINEMATIC_NAME = "Master";
    private const string TURN_INDICATOR_STAGE = "TurnIndicator";
    private const string FOCUS_STAGE = "Focus";
    private const string STARTING_STAGE = "Starting";
    private const string TARGET_STAGE = "Target";
    private const string CASTING_STAGE = "Casting";
    private const string MISS_STAGE = "Miss";
    private const string SUMMON_STAGE = "Summon";
    private const string ACT_STAGE_PREFIX = "Act";
    private const string STEAL_TAKE_STAGE_PREFIX = "Take";
    private const string STEAL_GIVE_STAGE_PREFIX = "Give";
    private const string AREA_START_STAGE_PREFIX = "StartAOE";
    private const string AREA_STOP_STAGE_PREFIX = "StopAOE";
    private const string RELEASE_STAGE = "Release";
    private const string DEATH_STAGE = "Death";
    private const string CRITICAL_HIT_STAGE = "CriticalHit";
    private const string ACTIVATE_HANGING_STAGE = "ActivateHanging";
    private const string STUN_RESISTED_STAGE = "StunResisted";
    private const string STUN_IMMUNE_STAGE = "StunImmune";
    private const string ADD_GLOBAL_STAGE = "AddGlobal";
    private const string GLOBAL_REMOVED_STAGE = "GlobalEffectRemoved";
    private const string TEXT_MESSAGE_STAGE = "TextMessage";
    private const string ROUNDS_MODIFIED_STAGE = "HangingEffectRoundsModified";
    private const string SHOW_DAMAGE_STAGE = "ShowDamage";
    private const string UNSTUNNED_STAGE = "Unstunned";
    private const string GROW_SHADOW_STAGE = "IncreaseShadowCreatureLevel";
    private const string UN_SHADOW_SELF_STAGE = "UnShadowSelf";
    private const string REMOVE_SHADOW_CREATURE_STAGE = "RemoveShadowCreature";
    private const string SHADOW_CREATURE_END_STAGE = "ShadowCreatureEnd";
    private const string BACKLASH_CINEMATIC_NAME = "Shadow Backlash Damage";
    private const string ADD_HANGING_STAGE_PREFIX = "AddHanging";
    // Adding a hanging effect whose spell gives its add stage no length: 1.00 s from one add's camera cut to the next in
    // the client's log (its spell text at 0.9 s). The spells' 0 s AddHanging stages, and the master's, still take it.
    private const float DEFAULT_ADD_HANGING_SECONDS = 1.0f;
    private const string OUTGOING_STAGE = "Outgoing";
    private const string INCOMING_STAGE = "Incoming";

    protected override string DirectoryName => "Cinematics";

    private static readonly Dictionary<string, CinematicTemplate> s_cinematicTemplates = [];
    // Stage durations already looked up (by cinematic and stage): read on every hit, tick and burn.
    private static readonly ConcurrentDictionary<(string Cinematic, string Stage), float> s_stageDurations = new();

    protected override void AfterLoad() {
        foreach (var (fileRecord, cinematicTemplate) in ReadTemplates<CinematicTemplate>(PropertyFlags.Prop_Save)) {
            // Templates can share a name; the one whose file carries that name is the one the spell plays.
            var name = cinematicTemplate.m_name.ToString();
            var fileCarriesName = Path.GetFileNameWithoutExtension(fileRecord.FileName) == name;
            if (s_cinematicTemplates.ContainsKey(name) && !fileCarriesName) {
                continue;
            }

            s_cinematicTemplates[name] = cinematicTemplate;
        }

        Logger.Information("Loaded {Count} cinematic templates.", Logger.Args(s_cinematicTemplates.Count));
    }

    /// <summary>
    /// Retrieves a cinematic template based on its name.
    /// </summary>
    /// <param name="name">The name of the cinematic.</param>
    /// <returns>The <see cref="CinematicTemplate"/>, or null when there is none.</returns>
    internal static CinematicTemplate GetCinematicTemplate(string name) {
        if (name is not null && s_cinematicTemplates.TryGetValue(name, out var cinematicTemplate)) {
            return cinematicTemplate;
        }

        return null;
    }

    /// <summary>
    /// Reads a stage's duration from a cinematic, falling back to the shared template when the cinematic lacks it.
    /// </summary>
    /// <param name="cinematicName">The cinematic's name, which is the spell's base name.</param>
    /// <param name="stageName">The stage's name.</param>
    /// <returns>The stage's duration in seconds, or 0 when neither template has it.</returns>
    internal static float GetStageDuration(string cinematicName, string stageName)
        => s_stageDurations.GetOrAdd((cinematicName, stageName), key => {
            var stage = FindStage(GetCinematicTemplate(key.Cinematic), key.Stage)
                        ?? FindStage(GetCinematicTemplate(FALLBACK_CINEMATIC_NAME), key.Stage);

            return stage?.m_duration ?? 0.0f;
        });

    /// <summary>
    /// The time the client takes to hand a turn to a participant who passes.
    /// </summary>
    /// <returns>The pass time in seconds.</returns>
    internal static float GetPassTime()
        => GetStageDuration(FALLBACK_CINEMATIC_NAME, TURN_INDICATOR_STAGE)
           + GetStageDuration(FALLBACK_CINEMATIC_NAME, FOCUS_STAGE);

    /// <summary>
    /// The time the client takes to turn to a caster and play the cast, before the spell's own stages.
    /// Only a pass plays the focus stage.
    /// </summary>
    /// <param name="cinematicName">The spell's base name.</param>
    /// <returns>The cast time in seconds.</returns>
    internal static float GetCastTime(string cinematicName)
        => GetStageDuration(cinematicName, TURN_INDICATOR_STAGE)
           + GetStageDuration(cinematicName, STARTING_STAGE)
           + GetStageDuration(cinematicName, TARGET_STAGE)
           + GetStageDuration(cinematicName, CASTING_STAGE);

    /// <summary>
    /// The time a fizzled cast takes: the cast, then the miss.
    /// </summary>
    /// <param name="cinematicName">The spell's base name.</param>
    /// <returns>The fizzle time in seconds.</returns>
    internal static float GetFizzleTime(string cinematicName)
        => GetCastTime(cinematicName) + GetStageDuration(cinematicName, MISS_STAGE);

    /// <summary>
    /// The time a spell's own stages take once it lands: the summon, then either its area stages or the acts its applied
    /// effects play, then the release. Hanging effects, crits and deaths add their own stages on top.
    /// </summary>
    /// <param name="cinematicName">The spell's base name.</param>
    /// <param name="acts">The act numbers of the effects the cast applied (SpellEffect.m_actNum): act 0 plays stage "Act",
    /// act n "Act{n}". Leviathan's damage and charm removal play Act and Act2; Celestial Blast's school, one of Act1 to
    /// Act3. Null or none: the cinematic's first act.</param>
    /// <param name="stealActs">The act numbers of the steal effects the cast applied. As the client's
    /// Cinematic::ConfigureCombatCinematic, a steal's results (kResult_StealTake, kResult_StealGive) play its Take then Give
    /// stages ("Take{n}", "Give{n}" for act n) in place of an Act stage: a Ghoul's 4.03 s Take and 1.63 s Give.</param>
    /// <returns>The play time in seconds.</returns>
    internal static float GetSpellPlayTime(string cinematicName, IReadOnlyCollection<int> acts = null,
                                           IReadOnlyCollection<int> stealActs = null) {
        var summon = GetStageDuration(cinematicName, SUMMON_STAGE);
        var release = GetStageDuration(cinematicName, RELEASE_STAGE);
        var stages = GetCinematicTemplate(cinematicName)?.m_stages;
        if (stages is null) {
            return summon + release;
        }

        // An area spell plays its acts inside start and stop stages that carry the time; others play one act.
        var areaStages = stages.Where(x => x is not null && IsAreaStage(x.m_name.ToString())).ToList();
        if (areaStages.Count > 0) {
            return summon + areaStages.Sum(x => x.m_duration) + release;
        }

        var actStages = stages.Where(x => x is not null && IsActStage(x.m_name.ToString())).ToList();
        var first = actStages.FirstOrDefault();
        // An act number the cinematic has no stage for (act 0 of a spell whose acts are Act1 to Act3) plays nothing of its own;
        // the first act stands in only when none of the cast's acts has a stage.
        var played = (acts ?? []).Select(n => actStages.FirstOrDefault(x => x.m_name.ToString().Trim() == ForAct(ACT_STAGE_PREFIX, n)))
            .Concat((stealActs ?? []).SelectMany(n => new[] { STEAL_TAKE_STAGE_PREFIX, STEAL_GIVE_STAGE_PREFIX }
                .Select(prefix => stages.FirstOrDefault(x => x is not null && x.m_name.ToString().Trim() == ForAct(prefix, n)))))
            .Where(x => x is not null).Distinct().ToList();
        if (played.Count == 0 && first is not null) {
            played.Add(first);
        }

        return summon + played.Sum(x => x.m_duration) + release;
    }

    /// <summary>
    /// The time the client plays a hanging effect's rounds being lengthened or shortened.
    /// </summary>
    internal static float GetRoundsModifiedTime()
        => GetStageDuration(FALLBACK_CINEMATIC_NAME, ROUNDS_MODIFIED_STAGE);

    /// <summary>
    /// The time the client takes on a cheat's interrupt: the line's text (its TextMessage stage, 0.75 s, as the client's
    /// log shows between the interrupt and the next turn); nothing for an interrupt without a line.
    /// </summary>
    internal static float GetInterruptTime(bool withLine)
        => withLine ? GetStageDuration(FALLBACK_CINEMATIC_NAME, TEXT_MESSAGE_STAGE) : 0.0f;

    /// <summary>
    /// The time the client plays an unpaid pact growing its caster's shadow ("Grow Shadow"): the master's
    /// IncreaseShadowCreatureLevel, 3.80 s (3.74 s before the caster's turn in the client's log).
    /// </summary>
    internal static float GetShadowGrowTime()
        => GetStageDuration(FALLBACK_CINEMATIC_NAME, GROW_SHADOW_STAGE);

    /// <summary>
    /// The time the client plays a shadow self leaving: its spell's UnShadowSelf stage (Shadow Self Shepherd's 2.20 s, as the
    /// client's log shows when its pact came due).
    /// </summary>
    internal static float GetUnShadowSelfTime(string cinematicName)
        => FindStage(GetCinematicTemplate(cinematicName), UN_SHADOW_SELF_STAGE)?.m_duration ?? 0.0f;

    /// <summary>
    /// The time the client plays a pact's backlash: its "Shadow Backlash Damage" (Act1, 1.66 s), when the pact comes due or
    /// is replaced by another.
    /// </summary>
    internal static float GetBacklashTime()
        => GetSpellPlayTime(BACKLASH_CINEMATIC_NAME, [1]);

    /// <summary>
    /// The time the client plays a pact coming due, before the caster's turn, as its log shows: the backlash spell
    /// ("Shadow Backlash Damage", Act1 1.66 s) when the pact went unpaid, then the pact leaving (1.00 s, with its text) and
    /// the shadow ending (ShadowCreatureEnd, 1.66 s).
    /// </summary>
    internal static float GetPactDueTime(bool backlash)
        => (backlash ? GetBacklashTime() : 0.0f)
           + GetStageDuration(FALLBACK_CINEMATIC_NAME, REMOVE_SHADOW_CREATURE_STAGE)
           + GetStageDuration(FALLBACK_CINEMATIC_NAME, SHADOW_CREATURE_END_STAGE);

    /// <summary>
    /// The time the client plays a participant's death.
    /// </summary>
    /// <returns>The death time in seconds.</returns>
    internal static float GetDeathTime()
        => GetStageDuration(FALLBACK_CINEMATIC_NAME, DEATH_STAGE);

    /// <summary>
    /// The time the client plays a critical hit, once for an action however many targets it crits.
    /// </summary>
    /// <param name="cinematicName">The spell's base name.</param>
    /// <returns>The critical hit time in seconds.</returns>
    internal static float GetCriticalHitTime(string cinematicName)
        => GetStageDuration(cinematicName, CRITICAL_HIT_STAGE);

    /// <summary>
    /// The time the client plays a hanging effect being added: the spell's AddHanging stage for the effect's act
    /// ("AddHanging" for act 0, "AddHanging2" for act 2, like the Act stages) when it gives one a length (a Troll Yellow's
    /// trap: 3.00 s, as the client's log shows), else the client's own 1.00 s.
    /// </summary>
    /// <param name="cinematicName">The spell's base name.</param>
    /// <param name="act">The adding effect's act number.</param>
    internal static float GetAddHangingTime(string cinematicName, int act) {
        var stage = FindStage(GetCinematicTemplate(cinematicName), ForAct(ADD_HANGING_STAGE_PREFIX, act));

        return stage is { m_duration: > 0 } ? stage.m_duration : DEFAULT_ADD_HANGING_SECONDS;
    }

    /// <summary>
    /// The time the client shows an over-time tick's amount before the tick activates: the master ShowDamage stage, whose
    /// damage event ends it.
    /// </summary>
    internal static float GetShowDamageTime()
        => GetStageDuration(FALLBACK_CINEMATIC_NAME, SHOW_DAMAGE_STAGE);

    /// <summary>
    /// The time the client plays a hanging effect burning away: the master Outgoing stage for a charm a cast spends, the
    /// Incoming stage for a ward a hit or tick uses (and an effect removed or run out), 1.0 s each, as the client's log
    /// shows. A spell's own stage of the name is not used: most set it to 0 s, and 0 s stages (AddHanging too) still play.
    /// </summary>
    /// <param name="charm">A charm a cast spends, else a ward or another effect.</param>
    internal static float GetBurnTime(bool charm)
        => GetStageDuration(FALLBACK_CINEMATIC_NAME, charm ? OUTGOING_STAGE : INCOMING_STAGE);

    /// <summary>
    /// The time the client plays a participant coming out of a stun (the master Unstunned stage), on its first turn after.
    /// </summary>
    internal static float GetUnstunnedTime()
        => GetStageDuration(FALLBACK_CINEMATIC_NAME, UNSTUNNED_STAGE);

    /// <summary>
    /// The time the client plays one over-time tick.
    /// </summary>
    /// <returns>The tick time in seconds.</returns>
    internal static float GetOverTimeTickTime()
        => GetStageDuration(FALLBACK_CINEMATIC_NAME, ACTIVATE_HANGING_STAGE);

    /// <summary>
    /// The time the client plays a target resisting a stun.
    /// </summary>
    /// <param name="cinematicName">The spell's base name.</param>
    /// <returns>The resist time in seconds.</returns>
    internal static float GetStunResistedTime(string cinematicName)
        => GetStageDuration(cinematicName, STUN_RESISTED_STAGE);

    /// <summary>
    /// The time the client plays a target that is immune to a stun.
    /// </summary>
    /// <param name="cinematicName">The spell's base name.</param>
    /// <returns>The immunity time in seconds.</returns>
    internal static float GetStunImmuneTime(string cinematicName)
        => GetStageDuration(cinematicName, STUN_IMMUNE_STAGE);

    /// <summary>
    /// The time the client plays a global effect entering the battlefield, and the one it replaces leaving.
    /// </summary>
    /// <param name="cinematicName">The spell's base name.</param>
    /// <param name="replacesGlobal">Whether a global effect was already in play.</param>
    /// <returns>The global effect time in seconds.</returns>
    internal static float GetGlobalEffectTime(string cinematicName, bool replacesGlobal) {
        var added = GetStageDuration(cinematicName, ADD_GLOBAL_STAGE);
        if (!replacesGlobal) {
            return added;
        }

        return added + GetStageDuration(cinematicName, GLOBAL_REMOVED_STAGE);
    }

    private static CinematicStageTemplate FindStage(CinematicTemplate template, string stageName)
        => template?.m_stages?.FirstOrDefault(x => x?.m_name.ToString() == stageName);

    // A stage played for an act: the bare name for act 0, the name and number for the rest ("Act", "Act2").
    private static string ForAct(string prefix, int act)
        => act == 0 ? prefix : $"{prefix}{act}";

    private static bool IsAreaStage(string stageName)
        => stageName.StartsWith(AREA_START_STAGE_PREFIX) || stageName.StartsWith(AREA_STOP_STAGE_PREFIX);

    private static bool IsActStage(string stageName)
        => stageName.StartsWith(ACT_STAGE_PREFIX)
           && stageName[ACT_STAGE_PREFIX.Length..].Trim().All(char.IsDigit);

    public void DisposeStream() {
        s_cinematicTemplates.Clear();
        s_stageDurations.Clear();
    }

}
