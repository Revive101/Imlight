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
 * MONSTROLOGY SERVICE
 * ========================================================================
 *
 * PURPOSE:
 * Monstrology (the client's "MonsterMagic"): answers the client's asks for the tome and to create from it.
 *
 * USAGE EXAMPLE:
 * Internal service; the client sends MSG_REQUESTMONSTERTOME when it opens the Monstrology tome.
 *
 * NOTE:
 * The tome's format is MonsterTome's.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imlight.CoreLib.Game.Monstrology;
using Imlight.CoreLib.Shared.Networking;

namespace Imlight.CoreLib.Game.Services;

internal class MonstrologyService(SessionActor sessionActor) : MessageService(sessionActor) {

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new MonstrologyService(parentActor));

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_REQUESTMONSTERTOME))]
    private void ReceiveRequestMonsterTome(WIZARD2_53_PROTOCOL.MSG_REQUESTMONSTERTOME _)
        => SendToSocket(MonsterTome.TomeMessage(GetActiveWizard()));

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_MONSTERMAGICREQUESTCREATE))]
    private void ReceiveRequestCreate(WIZARD2_53_PROTOCOL.MSG_MONSTERMAGICREQUESTCREATE message) {
        var wizard = GetActiveWizard();
        if (wizard is null) {
            return;
        }

        var kind = Enum.IsDefined(typeof(CreateKind), message.RequestType) ? (CreateKind) message.RequestType : CreateKind.Failed;
        MonstrologyCreation.Create(SessionActor.ActorRef, wizard, kind, message.MobTemplate);
    }

}
