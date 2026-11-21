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
 * DIALOG SPEAKERS
 * ========================================================================
 *
 * PURPOSE:
 * Resolves the persona named by a dialog line to its NPC template, so a line shows
 * that NPC's name and portrait, and a quest is offered by the NPC who speaks it.
 *
 * USAGE EXAMPLE:
 * Serialize DialogSpeakers.ForClient(dialog) instead of the template's own dialog.
 *
 * NOTE:
 * Quest data names the speaker only by persona; live fills the name and portrait
 * when it sends the dialog. A persona is "<object name>_Persona" of the NPC whose
 * questing behavior carries it; the behavior is checked, so the name only finds candidates.
 *
 * TODO:
 *
 * Created by: Jay
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Imcodec.Cryptography;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Shared.Resources;

namespace Imlight.CoreLib.Game.Madlibs;

internal static class DialogSpeakers {

    private const string PERSONA_NAME_SUFFIX = "_Persona";

    private static readonly ConcurrentDictionary<string, GameObjectTemplate> s_speakerByPersona = new();
    private static Dictionary<string, List<ulong>> s_templateIdsByObjectName;

    /// <summary>
    /// The dialog as the client must get it: a persona line that names no speaker gets the
    /// persona NPC's name and, when it has none, its portrait. The template is left untouched.
    /// The name is given both ways the client reads one: as the line's name override (a dialog shown
    /// in play), and as retail quests do, a name format on the line plus the persona's NPC madlib block
    /// on the dialog (the quest log's dialog review only reads this one).
    /// </summary>
    public static ActorDialog ForClient(ActorDialog dialog) {
        if (dialog?.m_dialogEntries is null || !dialog.m_dialogEntries.Any(NamesNoSpeaker)) {
            return dialog;
        }

        var madlibs = new List<ActorMadlib>(dialog.m_madlibs ?? []);
        var entries = dialog.m_dialogEntries.Select(entry => WithSpeaker(entry, madlibs)).ToList();

        return dialog with { m_dialogEntries = entries, m_madlibs = madlibs };
    }

    /// <summary>
    /// The dialog for the quest log's review. The review names a line's speaker only through its persona's NPC
    /// madlib block, so a line that names its own speaker (a mob, an item handed over by the giver, a narrator)
    /// is given a persona of its own, with a block naming it by its name override (a narrator: no name). Without one the review shows no
    /// name, or keeps the previous line's. Only for the review: in play the client may look a persona up.
    /// </summary>
    public static ActorDialog ForReview(ActorDialog dialog) {
        dialog = ForClient(dialog);
        if (dialog?.m_dialogEntries is null) {
            return dialog;
        }

        // A line with no picture (a narrator's) keeps the previous line's, as the client shows it in play (beside the
        // NPC who spoke before it); the review shows a line's own picture only.
        var previousPicture = string.Empty;
        var pictured = dialog.m_dialogEntries.Select(entry => {
            if (entry is not NPCDialogEntry line) {
                return entry;
            }

            if (!string.IsNullOrEmpty(line.m_picture)) {
                previousPicture = line.m_picture;

                return entry;
            }

            return string.IsNullOrEmpty(previousPicture) ? entry : line with { m_picture = previousPicture };
        }).ToList();

        var madlibs = new List<ActorMadlib>(dialog.m_madlibs ?? []);
        var entries = pictured.Select((entry, i) => {
            // ForClient gave every NPC speaker a name format; a line still without one names its own speaker
            // (a mob, an item handed over by the giver) by its name override, or no one (a narrator).
            if (entry is not NPCDialogEntry line || !string.IsNullOrEmpty(line.m_nameSTKey)) {
                return entry;
            }

            var name = string.IsNullOrEmpty(line.m_nameOverride) ? NO_NAME : (string) line.m_nameOverride;
            var persona = $"QuestDialogReview_{i}{PERSONA_NAME_SUFFIX}";
            madlibs.Add(NameBlock(persona, name, string.Empty, FIRST_ONLY_FORMAT));

            return (ActorDialogEntry) (line with { m_personaName = persona, m_nameSTKey = FIRST_ONLY_FORMAT });
        }).Select(Reviewable).ToList();

        return dialog with { m_dialogEntries = entries, m_madlibs = madlibs };
    }

    /// <summary>
    /// A review line marked as one the player was shown: the review leaves out every line whose m_meetsRequirements is
    /// false, as much of the quest data has it. Retail's server sets it on the lines it sends. A line with requirements
    /// of its own keeps the data's value (no quest line has any).
    /// </summary>
    private static ActorDialogEntry Reviewable(ActorDialogEntry entry)
        => entry is null || entry.m_meetsRequirements || entry.m_requirements?.m_requirements is { Count: > 0 }
            ? entry
            : entry with { m_meetsRequirements = true };

    /// <summary>
    /// True when the NPC speaks the line: by persona when both have one, else by template id.
    /// </summary>
    public static bool IsSpokenBy(ActorDialogEntry entry, CoreTemplate npcTemplate) {
        if (entry is null || npcTemplate is not GameObjectTemplate npc) {
            return false;
        }

        var npcPersona = PersonaOf(npc);
        if (!string.IsNullOrEmpty(npcPersona) && entry is NPCDialogEntry { m_personaName: { Length: > 0 } personaName }) {
            return npcPersona == personaName;
        }

        return entry.m_actorTemplateID == npc.m_templateID;
    }

    /// <summary>
    /// True when a persona goal targets the NPC, by the persona on its questing behavior or by its object name.
    /// </summary>
    public static bool IsPersonaGoalTarget(PersonaGoalTemplate goal, GameObjectTemplate npc) {
        if (string.IsNullOrEmpty(goal.m_personaName)) {
            return false;
        }

        return goal.m_personaName == npc.m_objectName || goal.m_personaName == PersonaOf(npc);
    }

    /// <summary>
    /// The NPC a persona goal sends the player to, by persona or by the goal's own dialog lines.
    /// </summary>
    public static GameObjectTemplate FindPersonaGoalNpc(PersonaGoalTemplate goal) {
        string personaName = goal.m_personaName;
        if (string.IsNullOrEmpty(personaName)) {
            return null;
        }

        if (FindSpeaker(personaName) is { } speaker) {
            return speaker;
        }

        var actorTemplateId = (goal.m_dialogList as ActorDialogList)?.m_dialogs?
            .SelectMany(dialog => dialog.m_dialogEntries ?? [])
            .OfType<NPCDialogEntry>()
            .FirstOrDefault(entry => entry.m_personaName == personaName && entry.m_actorTemplateID != 0)?
            .m_actorTemplateID ?? 0;

        return actorTemplateId == 0 ? null : CoreObjectFactory.GetCoreTemplate(actorTemplateId) as GameObjectTemplate;
    }

    private static bool NamesNoSpeaker(ActorDialogEntry entry)
        => entry is NPCDialogEntry npcEntry
           && !string.IsNullOrEmpty(npcEntry.m_personaName)
           && string.IsNullOrEmpty(npcEntry.m_nameSTKey)
           && string.IsNullOrEmpty(npcEntry.m_nameOverride);

    // The name of a review line with no speaker (a narrator line): a blank. The client shows a string key whose
    // text is empty as the key itself.
    private const string NO_NAME = " ";

    private const string FIRST_ONLY_FORMAT = "NPCFormats_First_Only";
    private const string FIRST_LAST_FORMAT = "NPCFormats_First_Last";

    private static ActorDialogEntry WithSpeaker(ActorDialogEntry entry, List<ActorMadlib> madlibs) {
        if (!NamesNoSpeaker(entry)) {
            return entry;
        }

        var npcEntry = (NPCDialogEntry) entry;
        var speaker = FindSpeaker(npcEntry.m_personaName);

        if (speaker is null) {
            return entry;
        }

        var format = AddNameBlock(madlibs, npcEntry.m_personaName, speaker.m_displayName);

        return npcEntry with {
            m_nameOverride = speaker.m_displayName,
            m_nameSTKey = format,
            m_picture = string.IsNullOrEmpty(npcEntry.m_picture) ? speaker.m_sIcon : npcEntry.m_picture,
        };
    }

    /// <summary>
    /// Adds the persona's NPC madlib block to the dialog's madlibs, as retail quests carry it: indexed by the
    /// hash of the persona name, with the name's parts. A name the client has no separate first and last name
    /// strings for is the first name, whole.
    /// </summary>
    /// <returns>The name format for the persona's lines.</returns>
    private static string AddNameBlock(List<ActorMadlib> madlibs, string personaName, string displayName) {
        var (firstName, lastName) = Locale.GetEnglishNameKeys(displayName);
        if (string.IsNullOrEmpty(firstName) && string.IsNullOrEmpty(lastName)) {
            (firstName, lastName) = (displayName ?? string.Empty, string.Empty);
        }

        var format = string.IsNullOrEmpty(lastName) ? FIRST_ONLY_FORMAT : FIRST_LAST_FORMAT;
        var block = NameBlock(personaName, firstName, lastName, format);
        if (!madlibs.Any(madlib => madlib?.m_index == block.m_index)) {
            madlibs.Add(block);
        }

        return format;
    }

    /// <summary>
    /// A persona's NPC madlib block, as retail dialogs carry it: indexed by the hash of the persona name.
    /// </summary>
    private static ActorMadlib NameBlock(string personaName, string firstName, string lastName, string format)
        => new() {
            m_index = StringHash.Compute(personaName),
            m_madlibBlock = new MadlibBlock {
                m_blockToken = "NPC",
                m_madlibs = [
                    new MadlibArgT_ByteString { m_madlibToken = "FIRSTNAME", m_madlibArgument = firstName },
                    new MadlibArgT_ByteString { m_madlibToken = "LASTNAME", m_madlibArgument = lastName },
                    new MadlibArgT_ByteString { m_madlibToken = "TITLE", m_madlibArgument = string.Empty },
                    new MadlibArgT_ByteString { m_madlibToken = "NICKNAME", m_madlibArgument = string.Empty },
                    new MadlibArgT_ByteString { m_madlibToken = "FULLNAME", m_madlibArgument = format },
                ],
            },
        };

    private static GameObjectTemplate FindSpeaker(string personaName)
        => s_speakerByPersona.GetOrAdd(personaName, ResolveSpeaker);

    private static GameObjectTemplate ResolveSpeaker(string personaName) {
        if (!personaName.EndsWith(PERSONA_NAME_SUFFIX, StringComparison.Ordinal)) {
            return null;
        }

        var objectName = personaName[..^PERSONA_NAME_SUFFIX.Length];
        if (!TemplateIdsByObjectName().TryGetValue(objectName, out var templateIds)) {
            return null;
        }

        return templateIds
            .Select(id => CoreObjectFactory.GetCoreTemplate(id) as GameObjectTemplate)
            .FirstOrDefault(template => template is not null && PersonaOf(template) == personaName);
    }

    private static string PersonaOf(GameObjectTemplate npc)
        => npc.m_behaviors?.OfType<WizardQuestingBehaviorTemplate>().FirstOrDefault()?.m_personaName;

    private static Dictionary<string, List<ulong>> TemplateIdsByObjectName()
        => LazyInitializer.EnsureInitialized(ref s_templateIdsByObjectName, IndexTemplateIdsByObjectName);

    private static Dictionary<string, List<ulong>> IndexTemplateIdsByObjectName() {
        var index = new Dictionary<string, List<ulong>>(StringComparer.Ordinal);
        foreach (var location in CoreObjectFactory.TemplateManifest.m_serializedTemplates) {
            if (location?.m_filename is null) {
                continue;
            }

            var objectName = Path.GetFileNameWithoutExtension(location.m_filename);
            if (!index.TryGetValue(objectName, out var templateIds)) {
                templateIds = [];
                index[objectName] = templateIds;
            }

            templateIds.Add(location.m_id);
        }

        return index;
    }

}
