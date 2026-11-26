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
 * GOAL NAME IDS
 * ========================================================================
 *
 * PURPOSE:
 * Finds the ID the client tells a quest's goals apart by.
 *
 * USAGE EXAMPLE:
 * var id = GoalNameIds.Of(goalTemplate);
 *
 * NOTE:
 * Retail data sets m_goalNameID to the string hash of the goal's name. Older quests (and new ones made
 * without it) leave it at 0, and the client then shows the same goal on every page of a step with
 * several goals. Those get the hash of their name, which is what retail data holds.
 * A quest's m_questNameID is the same for the quest: the client finds its quest arrows by it. A quest that keeps a
 * name of its own sets m_questNameID to the hash its arrows are kept under.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using Imcodec.Cryptography;
using Imcodec.ObjectProperty.TypeCache;

namespace Imlight.CoreLib.Game.Madlibs;

internal static class GoalNameIds {

    internal static uint Of(GoalTemplate goal)
        => goal.m_goalNameID != 0 ? goal.m_goalNameID : StringHash.Compute(goal.m_goalName);

    internal static uint Of(QuestTemplate quest)
        => quest.m_questNameID != 0 ? quest.m_questNameID : StringHash.Compute(quest.m_questName);

}
