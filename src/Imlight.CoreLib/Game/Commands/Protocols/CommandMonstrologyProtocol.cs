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
 * MONSTROLOGY COMMANDS
 * ========================================================================
 *
 * PURPOSE:
 * Monstrology test commands: add a creature's Animus to the tome, set the Monstrology rank and XP, add XP.
 *
 * USAGE EXAMPLE:
 * .mm add <creature template id> [animus]    .mm level <rank> [xp]    .mm xp <amount>    .mm tome
 *
 * NOTE:
 * A creature is keyed by its template ID (MonsterTome).
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using Akka.Actor;
using System;
using Imcodec.MessageLayer.Generated;
using Imlight.CoreLib.Game.Monstrology;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Commands.Protocols;

internal class CommandMonstrologyProtocol : CommandProtocol {

    internal override string Group { get; set; } = "mm";

    [Command("add")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void AddAnimusCommand([Remainder] string arguments) {
        var parts = (arguments ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !uint.TryParse(parts[0], out var creature)) {
            InformSenderClient("Usage: .mm add <creature template id> [animus]");

            return;
        }

        var animus = parts.Length > 1 && int.TryParse(parts[1], out var count) ? count : 1;
        Context.Character.AddMonsterAnimus(creature, animus);
        Context.SessionActor.Tell(MonsterTome.TomeMessage(Context.Character));
        InformSenderClient($"Creature {creature} now has {Context.Character.MonsterTome[creature]} Animus in the tome.");
    }

    [Command("level")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void SetLevelCommand([Remainder] string arguments) {
        var parts = (arguments ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || !byte.TryParse(parts[0], out var level)) {
            InformSenderClient("Usage: .mm level <level> [xp]");

            return;
        }

        var xp = parts.Length > 1 && int.TryParse(parts[1], out var given) ? given : 0;
        // The XP given is into the rank; the wizard keeps a running total.
        MonstrologyProgress.Set(Context.SessionActor, Context.Character, level, MonsterMagicLevels.XpToReach(level) + xp);
        InformSenderClient($"Monstrology rank {level}, {xp} XP into it ({Context.Character.GameStats.m_monsterMagicXP} in all).");
    }

    [Command("xp")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void AddXpCommand(string amount) {
        if (!int.TryParse(amount, out var xp) || xp <= 0) {
            InformSenderClient("Usage: .mm xp <amount>");

            return;
        }

        MonstrologyProgress.AddXp(Context.SessionActor, Context.Character, xp);
        InformSenderClient($"Monstrology rank {Context.Character.GameStats.m_monsterMagicLevel}, " +
                           $"{Context.Character.GameStats.m_monsterMagicXP} XP.");
    }

    [Command("tome")]
    [AuthRequired(AuthLevel.QualityAssurance)]
    private void SendTomeCommand() {
        Context.SessionActor.Tell(MonsterTome.TomeMessage(Context.Character));
        InformSenderClient($"Sent the tome: {Context.Character.MonsterTome?.Count ?? 0} creatures.");
    }

}
