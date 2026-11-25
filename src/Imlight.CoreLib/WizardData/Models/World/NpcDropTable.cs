/*
 * Imlight
 * Copyright (C) 2025 Revive101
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

using System.Collections.Generic;

namespace Imlight.CoreLib.WizardData.Models.World;

public class NpcDropTable {

    /// <summary>
    /// The NPC template ID this drop table belongs to.
    /// </summary>
    public ulong TemplateID { get; set; }

    /// <summary>
    /// Names of the drop tables this NPC rolls after a combat win.
    /// Resolved through DropTableCollection at roll time.
    /// </summary>
    public List<string> DropTableNames { get; set; } = [];

    /// <summary>
    /// The world whose zones this entry is for (a zone path's first part, such as "Darkmoor"), or none for every zone.
    /// A chest template many worlds place (Wizard City's silver chest) gets one entry per world that has its own
    /// loot; an entry for the chest's world comes before the template's own.
    /// </summary>
    public string World { get; set; }

}
