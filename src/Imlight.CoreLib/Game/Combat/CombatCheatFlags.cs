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
 * COMBAT CHEAT FLAGS
 * ========================================================================
 *
 * PURPOSE:
 * The bits of a combat participant's cheat settings (CombatCheatSettings.m_settings), as the client's console commands
 * set them. The server keeps them on the participant, which sends them to the client.
 *
 * USAGE EXAMPLE:
 * if (caster.HasCheat(CombatCheatFlags.AlwaysCrit)) { ... }
 *
 * NOTE:
 * Read from the client: SetInvincible, SetNoCinema, SetNoFizzle, SetYesFizzle, SetAlwaysCrit, SetAlwaysBlockCrit and
 * SetAlwaysMaxStun each set one bit. The client itself reads Invincible (its health change puts health back to full),
 * NoFizzle (accuracy 100), BlockCrit (no crit on damage), MaxStun (the caster's stun roll is 100) and PipConvert (a pip
 * at full pips always converts). The client's SetAlwaysPipConvert sets the MaxStun bit by mistake, so nothing in the
 * client sets PipConvert. The rest (AlwaysFizzle, AlwaysCrit) only the server reads.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 12/09/2026
 */

using System;

namespace Imlight.CoreLib.Game.Combat;

/// <summary>
/// A combat participant's cheat settings.
/// </summary>
[Flags]
internal enum CombatCheatFlags : uint {
    None = 0,
    Invincible = 1 << 0,
    NoCinema = 1 << 1,
    NoFizzle = 1 << 2,
    AlwaysFizzle = 1 << 3,
    AlwaysCrit = 1 << 4,
    BlockCrit = 1 << 5,
    MaxStun = 1 << 6,
    PipConvert = 1 << 7,
}
