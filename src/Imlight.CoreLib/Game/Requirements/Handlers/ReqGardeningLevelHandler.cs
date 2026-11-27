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
 * REQUIREMENT SYSTEM
 * ========================================================================
 *
 * PURPOSE:
 * Evaluates ReqGardeningLevel: the player's gardening rank against a number (seeds, garden spells and their vendors).
 *
 * USAGE EXAMPLE:
 * Evaluated by RequirementDispatcher.
 *
 * NOTE:
 * Handlers are discovered by reflection.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using Imcodec.ObjectProperty.TypeCache;

namespace Imlight.CoreLib.Game.Requirements.Handlers;

internal sealed class ReqGardeningLevelHandler : BaseRequirementHandler<ReqGardeningLevel> {

    public override bool Evaluate(IRequirementContext context) {
        var stats = context.GetWizard()?.GameStats;

        return stats is not null && NumericRequirement.Compare(Requirement, stats.m_gardeningLevel);
    }

}
