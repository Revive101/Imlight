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
 */

using System;
using Akka.Actor;
using Imlight.CoreLib.Game.Combat;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Commands.Protocols;

internal class CommandCheatProtocol : CommandProtocol {

    internal override string Group { get; set; } = "cheat";

    [Command("win")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void InstaWinCommand() 
        => Context.SessionActor.Tell(new COMBAT_106_PROTOCOL.MSG_CHEATINSTAWIN());

    [Command("cinematic")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void ToggleInstantCinematicsCommand() 
        => Context.SessionActor.Tell(new COMBAT_106_PROTOCOL.MSG_CHEATTOGGLECINEMATICS());

    [Command("nofizzle")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void ToggleNoFizzleCommand()
        => ToggleSetting(CombatCheatFlags.NoFizzle);

    [Command("alwaysfizzle")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void ToggleAlwaysFizzleCommand()
        => ToggleSetting(CombatCheatFlags.AlwaysFizzle);

    [Command("godmode")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void ToggleGodModeCommand()
        => ToggleSetting(CombatCheatFlags.Invincible);

    [Command("alwayscrit")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void ToggleAlwaysCritCommand()
        => ToggleSetting(CombatCheatFlags.AlwaysCrit);

    [Command("blockcrit")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void ToggleBlockCritCommand()
        => ToggleSetting(CombatCheatFlags.BlockCrit);

    [Command("maxstun")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void ToggleMaxStunCommand()
        => ToggleSetting(CombatCheatFlags.MaxStun);

    [Command("pipconvert")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void TogglePipConvertCommand()
        => ToggleSetting(CombatCheatFlags.PipConvert);

    [Command("shadow")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void UnlockShadowCommand() {
        // As the game's own grant of shadow magic does, on the session's own character (a copy would be saved over).
        var response = Context.SessionActor
            .Ask<CHARACTER_103_PROTOCOL.MSG_CHARACTER>(new CHARACTER_103_PROTOCOL.MSG_QUERYACTIVEWIZARD(), TimeSpan.FromSeconds(5))
            .GetAwaiter().GetResult();
        if (response?.Wizard is not Wizard wizard) {
            InformSenderClient("Could not find your character.");

            return;
        }

        wizard.GameStats.UnlockShadowMagic();
        WizardCollection.UpdateCharacterGameStats(wizard);
        InformSenderClient($"Shadow magic unlocked (up to {wizard.GameStats.m_shadowPipMax} shadow pips). Relog if the shadow gauge does not show in your next duel.");
    }

    private void ToggleSetting(CombatCheatFlags flag)
        => Context.SessionActor.Tell(new COMBAT_106_PROTOCOL.MSG_CHEATTOGGLESETTING { Flag = (uint) flag });

}
