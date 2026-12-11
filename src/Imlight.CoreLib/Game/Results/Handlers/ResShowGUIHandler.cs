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
 * RESULT SYSTEM
 * ========================================================================
 *
 * PURPOSE:
 * Executes ResShowGUI: shows the player the GUI page a result names (MSG_SHOWGUI), or a tournament's ranking after
 * each of its duels.
 *
 * USAGE EXAMPLE:
 * Executed by the result dispatcher.
 *
 * NOTE:
 * - A result that names no file is a tournament arena's ranking, at the stage it names.
 * - Handlers are discovered by reflection.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;

namespace Imlight.CoreLib.Game.Results.Handlers;

/// <summary>
/// Shows the player the GUI page a result names (MSG_SHOWGUI), or a tournament's ranking after each of its duels.
/// </summary>
internal sealed class ResShowGUIHandler : BaseResultHandler<ResShowGUI> {

    // A tournament arena's triggers name no file, only the stage the ranking has reached: the client's ranking page
    // is the one GUI with those stages.
    private const string TOURNAMENT_RANKING_GUI = "FakeRanking.gui";

    public override bool Execute(IResultContext context) {
        if (Result is null) {
            return false;
        }

        var file = (string) Result.m_guiFile;
        context.GetPlayerRef().Tell(new WIZARD_12_PROTOCOL.MSG_SHOWGUI {
            GUIFileName = string.IsNullOrEmpty(file) ? TOURNAMENT_RANKING_GUI : file,
            StageIndex = Result.m_guiDisplay,
            AllowMovement = 0,
        });

        return true;
    }

}
