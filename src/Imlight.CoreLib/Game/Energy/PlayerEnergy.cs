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
 * PLAYER ENERGY
 * ========================================================================
 *
 * PURPOSE:
 * Spending a wizard's energy (the pet energy bar): cantrips and garden spells.
 *
 * USAGE EXAMPLE:
 * if (!PlayerEnergy.TrySpend(session, wizard, spell.m_energyCost)) { ... }
 *
 * NOTE:
 * The client is told the new energy against the level's base maximum: it applies a maximum energy increase effect
 * itself, so sending the raised maximum would double it.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using Akka.Actor;
using Imlight.CoreLib.Game.Pet.Games;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Energy;

internal static class PlayerEnergy {

    /// <summary>
    /// Spends energy, saving it and telling the client.
    /// </summary>
    /// <returns><c>false</c> when the wizard has too little; nothing is spent then.</returns>
    internal static bool TrySpend(IActorRef session, Wizard wizard, int cost) {
        var newEnergy = wizard.PetOwnerBehavior.Energy - cost;
        if (newEnergy < 0) {
            return false;
        }

        wizard.UpdateEnergy(newEnergy);
        session.Tell(PetGameEnergy.BuildTick(wizard));

        return true;
    }

}
