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
 * HANGING AURA REQUIREMENT HANDLER
 * ========================================================================
 *
 * PURPOSE:
 * Answers ReqHangingAura: whether the participant's aura holds an effect of the type (or any, with m_anyType) and the
 * disposition.
 *
 * USAGE EXAMPLE:
 * Found by reflection in RequirementDispatcher; runs for every requirement list that holds one.
 *
 * NOTE:
 * Answers false when the context is not a combat context.
 *
 * TODO:
 * - m_globalEffect is not read.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 12/07/2026
 */

using System.Linq;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Combat;

namespace Imlight.CoreLib.Game.Requirements.Handlers;

/// <summary>
/// ReqHangingAura: the participant's aura holds an effect of the type and disposition.
/// </summary>
internal sealed class ReqHangingAuraHandler : BaseRequirementHandler<ReqHangingAura> {

    public override bool Evaluate(IRequirementContext context) {
        var participant = CombatRequirement.GetParticipant(context, Requirement);
        if (participant is null) {
            return false;
        }

        return CombatAuras.Of(participant).Any(x => (Requirement.m_anyType || x.m_effectType == Requirement.m_effectType)
                                                    && CombatHangingEffects.MatchesDisposition(x, Requirement.m_disposition));
    }

}
