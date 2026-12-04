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
 * TUTORIAL TIP SERVICE
 * ========================================================================
 *
 * PURPOSE:
 * Keeps each wizard's log of the tutorial tips shown (the client's pop-up notes), so a tip that is not repeatable is
 * shown once, not on every login.
 *
 * USAGE EXAMPLE:
 * Created for each game session by GameServiceFactory; answers the client's tutorial tip messages.
 *
 * NOTE:
 * The client decides when to show a tip, from its events and requirements; it asks the server about the
 * requirements it cannot judge (ClientService, MSG_REQASKSERVER). It reports a tip shown (MSG_READTUTORIALTIP),
 * asks for the log at login (MSG_REQUESTTUTORIALTIPLOG) and may send its whole log (MSG_UPDATETUTORIALTIPLOG).
 *
 * The log, TutorialLogBehavior.m_tutorialTipData, as the client reads it: uint32 0x2DEC0DED, uint32 version 1,
 * uint16 count, then count uint32 tip ids (TipData.m_id), little-endian.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.IO;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imlight.Common;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Collections;

namespace Imlight.CoreLib.Game.Services;

internal sealed class TutorialTipService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const uint TIP_LOG_MAGIC = 0x2DEC0DED;
    private const uint TIP_LOG_VERSION = 1;

    internal static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new TutorialTipService(parentActor));

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_REQUESTTUTORIALTIPLOG))]
    private void ReceiveRequestTipLog(WIZARD2_53_PROTOCOL.MSG_REQUESTTUTORIALTIPLOG message) {
        var wizard = GetActiveWizard();
        if (wizard is null) {
            return;
        }

        Logger.Debug("The client asked for the tip log of {CharId} (it has {ClientCount}; the server has {ServerCount}).",
            Logger.Args(wizard.CharId, message.TutorialTipCount, wizard.TutorialTipsRead.Count));

        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_UPDATETUTORIALTIPLOG {
            GlobalID = message.GlobalID,
            TutorialTipData = Encode(wizard.TutorialTipsRead),
        });
    }

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_READTUTORIALTIP))]
    private void ReceiveReadTip(WIZARD2_53_PROTOCOL.MSG_READTUTORIALTIP message) {
        var wizard = GetActiveWizard();
        Logger.Debug("The client showed tutorial tip {TipId} to {CharId}.", Logger.Args(message.TutorialTipID, wizard?.CharId));
        if (wizard is null || message.TutorialTipID == 0 || wizard.TutorialTipsRead.Contains(message.TutorialTipID)) {
            return;
        }

        wizard.TutorialTipsRead.Add(message.TutorialTipID);
        Persist(wizard);
    }

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_UPDATETUTORIALTIPLOG))]
    private void ReceiveUpdateTipLog(WIZARD2_53_PROTOCOL.MSG_UPDATETUTORIALTIPLOG message) {
        // The client sends its whole log after it drops tips from one the server sent: it replaces the stored one.
        var wizard = GetActiveWizard();
        byte[] data = message.TutorialTipData;
        if (wizard is null || !TryDecode(data, out var tips)) {
            Logger.Debug("The client sent a tip log that could not be read: {Data}", Logger.Args(Convert.ToHexString(data ?? [])));

            return;
        }

        Logger.Debug("The client sent its tip log for {CharId}: {Count} tips.", Logger.Args(wizard.CharId, tips.Count));

        wizard.TutorialTipsRead = tips;
        Persist(wizard);
    }

    internal static byte[] Encode(IReadOnlyCollection<uint> tips) {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(TIP_LOG_MAGIC);
        writer.Write(TIP_LOG_VERSION);

        var count = Math.Min(tips?.Count ?? 0, ushort.MaxValue);
        writer.Write((ushort) count);
        foreach (var tip in tips ?? []) {
            if (count-- <= 0) {
                break;
            }

            writer.Write(tip);
        }

        writer.Flush();

        return stream.ToArray();
    }

    internal static bool TryDecode(byte[] data, out List<uint> tips) {
        tips = [];
        if (data is null || data.Length < 10) {
            return false;
        }

        using var reader = new BinaryReader(new MemoryStream(data));
        if (reader.ReadUInt32() != TIP_LOG_MAGIC || reader.ReadUInt32() != TIP_LOG_VERSION) {
            return false;
        }

        int count = reader.ReadUInt16();
        if (data.Length < 10 + count * 4) {
            return false;
        }

        for (var i = 0; i < count; i++) {
            var tip = reader.ReadUInt32();
            if (!tips.Contains(tip)) {
                tips.Add(tip);
            }
        }

        return true;
    }

    private static void Persist(WizardData.Models.Player.Wizard wizard) {
        if (!WizardCollection.UpdateCharacterTutorialTips(wizard)) {
            Logger.Error("The tutorial tip log of character {CharId} could not be saved.", Logger.Args(wizard.CharId));
        }
    }

}
