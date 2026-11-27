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
 * Executes ResSetGardeningLevel: the wizard becomes a gardener, at rank 1 with its badge, as the quest that teaches
 * gardening ends.
 *
 * USAGE EXAMPLE:
 * Executed by the result dispatcher.
 *
 * NOTE:
 * - The result names no rank: it starts gardening. A wizard already at rank 1 or above is left as they are.
 * - Handlers are discovered by reflection.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using Akka.Actor;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Gardening;
using Imlight.CoreLib.Shared.Packets;

namespace Imlight.CoreLib.Game.Results.Handlers;

internal sealed class ResSetGardeningLevelHandler : BaseResultHandler<ResSetGardeningLevel> {

    private const float QUERY_WIZARD_TIMEOUT_SECONDS = 5.0f;
    private const byte FIRST_RANK = 1;

    public override bool Execute(IResultContext context) {
        // Context does not ship with a wizard reference, so we need to query for it.
        var queryResponse = context
            .GetPlayerRef()
            .Ask<CHARACTER_103_PROTOCOL.MSG_CHARACTER>(new CHARACTER_103_PROTOCOL.MSG_QUERYACTIVEWIZARD(),
                TimeSpan.FromSeconds(QUERY_WIZARD_TIMEOUT_SECONDS)).Result;
        var wizard = queryResponse?.Wizard;
        if (wizard is null) {
            Logger.Warning("Result {Result} was skipped: the character could not be read, most likely because the player logged out.",
                Logger.Args(nameof(ResSetGardeningLevel)));

            return false;
        }

        if (wizard.GameStats.m_gardeningLevel < FIRST_RANK) {
            GardeningProgress.Set(context.GetPlayerRef(), wizard, FIRST_RANK,
                Math.Max(wizard.GameStats.m_gardeningXP, GardeningLevels.XpToReach(FIRST_RANK)));
        }

        return true;
    }

}
