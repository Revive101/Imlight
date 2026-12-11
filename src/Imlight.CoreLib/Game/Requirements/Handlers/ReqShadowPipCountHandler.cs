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
 * REQ SHADOW PIP COUNT
 * ========================================================================
 *
 * PURPOSE:
 * Answers ReqShadowPipCount: whether the participant's shadow pips lie within the range (a boss's attack that grows
 * with its shadow pips).
 *
 * USAGE EXAMPLE:
 * Found by reflection in RequirementDispatcher; runs for every requirement list that holds one.
 *
 * NOTE:
 * Shadow pips are kept apart from the pip count (CombatShadowPips).
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 12/08/2026
 */

using Imcodec.ObjectProperty.TypeCache;

namespace Imlight.CoreLib.Game.Requirements.Handlers;

/// <summary>
/// ReqShadowPipCount: the participant's shadow pips within the range.
/// </summary>
internal sealed class ReqShadowPipCountHandler : BaseRequirementHandler<ReqShadowPipCount> {

    public override bool Evaluate(IRequirementContext context) {
        var participant = CombatRequirement.GetParticipant(context, Requirement);
        if (participant?.CombatParticipant?.m_pipCount is not { } pips) {
            return false;
        }

        return pips.m_shadowPips >= Requirement.m_minPips && pips.m_shadowPips <= Requirement.m_maxPips;
    }

}
