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
 * MONSTER TOME
 * ========================================================================
 *
 * PURPOSE:
 * The Monstrology tome (the client's "MonsterMagic") as the client reads it: MonsterMagicBehavior.m_monsterData and
 * MSG_REQUESTMONSTERTOME's MonsterData, each creature collected and the Animus collected from it.
 *
 * USAGE EXAMPLE:
 * behavior.m_monsterData = MonsterTome.Encode(wizard.MonsterTome);
 *
 * NOTE:
 * The format, as the client reads it, all little-endian:
 * a 4 byte identifier (0x1DEC0DED: anything else is "wrong identifier!"), a 4 byte version (1, else "wrong version!"),
 * a 2 byte count, then per creature a 4 byte key and a 2 byte Animus count, read into a map. The client takes at most
 * 20,000 bytes (about 3,300 creatures).
 *
 * The key is the creature's mob template ID: the tome shows the creature with its Animus, costs and description.
 * MSG_MONSTERMAGICUSETOME does not open the tome: it opens the client's Monstrology help pages. As on retail, a
 * creature stays in the tome once collected, also when its Animus is all spent.
 *
 * TODO:
 * A creature whose MobMonsterMagicBehaviorTemplate names m_collectedAsTemplateID is likely kept under that template.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Imcodec.IO;
using Imcodec.MessageLayer.Generated;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Monstrology;

internal static class MonsterTome {

    private const uint IDENTIFIER = 0x1DEC0DED;
    private const uint VERSION = 1;
    private const int MAX_BYTES = 20_000;
    private const int HEADER_BYTES = 10;
    private const int ENTRY_BYTES = 6;

    /// <summary>
    /// The tome the client reads: each creature (by its key) and its Animus, at most 65,535 each.
    /// </summary>
    internal static ByteString Encode(IReadOnlyDictionary<uint, int> tome) {
        // A creature stays in the tome once collected, with 0 Animus after it is all spent.
        var entries = (tome ?? new Dictionary<uint, int>())
            .OrderBy(entry => entry.Key)
            .Take((MAX_BYTES - HEADER_BYTES) / ENTRY_BYTES)
            .ToList();

        using var stream = new MemoryStream(HEADER_BYTES + entries.Count * ENTRY_BYTES);
        using var writer = new BinaryWriter(stream);
        writer.Write(IDENTIFIER);
        writer.Write(VERSION);
        writer.Write((ushort) entries.Count);
        foreach (var (key, animus) in entries) {
            writer.Write(key);
            writer.Write((ushort) Math.Min(animus, ushort.MaxValue));
        }

        writer.Flush();

        return new ByteString(stream.ToArray());
    }

    /// <summary>
    /// The wizard's tome, as the client asks for it (and is sent it when it changes).
    /// </summary>
    internal static WIZARD2_53_PROTOCOL.MSG_REQUESTMONSTERTOME TomeMessage(Wizard wizard)
        => new() { GlobalID = wizard.GameObjectID, MonsterData = Encode(wizard.MonsterTome) };

}
