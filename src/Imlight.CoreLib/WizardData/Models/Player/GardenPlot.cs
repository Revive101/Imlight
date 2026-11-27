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
 * GARDEN PLOT
 * ========================================================================
 *
 * PURPOSE:
 * One plant of a house's garden, as the house document stores it.
 *
 * USAGE EXAMPLE:
 * var plot = new GardenPlot { X = x, Y = y, Z = z, TemplateId = seedId, Flags = 1, StageStart = now };
 *
 * NOTE:
 * - The position is where the client keeps the plant (whole units in X and Y), the template is its current stage, and
 *   StageStart (Unix seconds) is when that stage began.
 * - Flags are the client's plant flags: bit 0 (1) soil, not a plant; bit 1 (2) ready to harvest; bits 2-6 (4 to 0x40)
 *   needs water, sun, pollination, magic, music; 0x80 a pest; 0x100 a shield; 0x400 the pest is a good one; 0x800 in
 *   stasis; bits 13-17 needs a shield provides.
 * - PestTemplate is the pest on the plant (0 for none); PestUntil when a bad pest wilts it or a good one leaves;
 *   PestCheckAt when the plant next rolls for a pest. ProtectionTemplate is its shield, until ProtectionUntil.
 * - WaterAt ... MusicAt (Unix seconds) are when each need comes next, or came while it is shown; 0 for a need the stage
 *   does not have.
 * - HarvestAt (Unix seconds) is when a mature plant is next ready, 0 for none; HarvestCount the harvests it has given.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

namespace Imlight.CoreLib.WizardData.Models.Player;

public sealed record GardenPlot {

    public float X { get; init; }
    public float Y { get; init; }
    public float Z { get; init; }
    public uint TemplateId { get; init; }
    public uint Flags { get; init; }
    public long StageStart { get; init; }
    public long HarvestAt { get; init; }
    public uint HarvestCount { get; init; }
    public long WaterAt { get; init; }
    public long SunAt { get; init; }
    public long PollinationAt { get; init; }
    public long MagicAt { get; init; }
    public long MusicAt { get; init; }
    public uint PestTemplate { get; init; }
    public long PestUntil { get; init; }
    public long PestCheckAt { get; init; }
    public uint ProtectionTemplate { get; init; }
    public long ProtectionUntil { get; init; }

}
