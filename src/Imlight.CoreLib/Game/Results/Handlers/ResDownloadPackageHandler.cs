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
 * RESULT SYSTEM
 * ========================================================================
 *
 * PURPOSE:
 * Executes ResDownloadPackage: asks the client to queue packages (zones, sound packages) for download, so the places a
 * quest leads to are ready before the player gets there.
 *
 * USAGE EXAMPLE:
 * Executed by the result dispatcher. Zone uses TryBuildMessage for the download of its adjacent zones.
 *
 * NOTE:
 * - The client takes the list as a serialized StringListObj; a client with patching off ignores it.
 * - Handlers are discovered by reflection.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.IO;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imcodec.MessageLayer.Generated;
using Imlight.Common;

namespace Imlight.CoreLib.Game.Results.Handlers;

/// <summary>
/// Asks the client to queue packages (zones such as "Wysteria/PA_Hub", or sound packages such as
/// "Sound_Dialogue_WYS/WorldData") for download, so the places a quest leads to are ready before the player
/// gets there. The client takes the list as a serialized StringListObj; a client with patching off ignores it.
/// </summary>
internal sealed class ResDownloadPackageHandler : BaseResultHandler<ResDownloadPackage> {

    private static readonly ObjectSerializer s_serializer = new(false);

    public override bool Execute(IResultContext context) {
        var packages = Result.m_packageList?.Where(p => !p.IsEmpty).Select(p => (string) p).ToList();
        if (packages is not { Count: > 0 }) {
            return true;
        }

        if (!TryBuildMessage(packages, out var message)) {
            return false;
        }

        context.GetPlayerRef()?.Tell(message);

        return true;
    }

    /// <summary>
    /// The message that asks the client to queue packages for download (zone paths, sound packages).
    /// </summary>
    internal static bool TryBuildMessage(IReadOnlyCollection<string> packages, out GAME_5_PROTOCOL.MSG_DOWNLOADPACKAGE message) {
        message = null;
        var list = new StringListObj { m_stringList = [.. packages.Select(p => (ByteString) p)] };
        if (!s_serializer.Serialize(list, 1, out var data)) {
            Logger.Error("The package list {Packages} could not be serialized, so it is not downloaded.",
                Logger.Args(string.Join(", ", packages)));

            return false;
        }

        message = new GAME_5_PROTOCOL.MSG_DOWNLOADPACKAGE { Data = data };

        return true;
    }

}
