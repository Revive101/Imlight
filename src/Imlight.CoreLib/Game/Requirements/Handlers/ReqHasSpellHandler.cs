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
 * REQ HAS SPELL HANDLER
 * ========================================================================
 *
 * PURPOSE:
 * Answers ReqHasSpell: whether the player has learned the spell it names (badges such as "Learn all the Balance
 * spells up to Level 50", and the quests and items that ask for a known spell).
 *
 * USAGE EXAMPLE:
 * Picked up by RequirementDispatcher for every ReqHasSpell.
 *
 * NOTE:
 * The requirement names the spell by its template's m_name. Treasure cards do not count: only spells learned into
 * the spellbook. A name no spell template has is never met.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Spells;

namespace Imlight.CoreLib.Game.Requirements.Handlers;

internal sealed class ReqHasSpellHandler : BaseRequirementHandler<ReqHasSpell> {

    public override bool Evaluate(IRequirementContext context) {
        var templateId = SpellFactory.GetTemplateIdByName(Requirement.m_spellName);

        return templateId != 0 && context.GetWizard()?.SpellbookBehavior.HasSpell(templateId) == true;
    }

}
