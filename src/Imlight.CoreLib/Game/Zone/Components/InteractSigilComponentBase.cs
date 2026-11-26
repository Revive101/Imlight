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
 *
 * ========================================================================
 * INTERACT SIGIL COMPONENT BASE
 * ========================================================================
 *
 * PURPOSE:
 * The press-X pad behavior that dungeon sigils and minigame sigils share: the service stubs, the
 * pad radius, the single Interact option, the lit state for each joining player and the pad location.
 *
 * USAGE EXAMPLE:
 * internal sealed class InteractDungeonSigilComponent(ZoneEntity entity) : InteractSigilComponentBase(entity)
 *
 * Created by: Jay
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.Math;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Requirements;
using Imlight.CoreLib.Game.Requirements.Contexts;
using Imlight.CoreLib.Game.WizBang;
using Imlight.CoreLib.Game.Zone.Core;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Zone.Components;

internal abstract class InteractSigilComponentBase(ZoneEntity entity) : ZoneEntityComponent(entity), IServiceComponent {

    protected const string LIT_STATE = "Glowy";

    private const string UNLIT_STATE = "Off";

    private const float DEFAULT_PAD_RADIUS = 370.0f;

    public string ServiceName => "Interact";
    public string NpcIcon => "";
    // The prompt names the sigil and says what it does ("Press X to Enter"), as the
    // client data has them: the sigil's own title and its template's interact text.
    public string NpcNameKey => SigilInfo?.m_sigilTitle.ToString() ?? "";
    public string NpcTextKey => (Entity.Template as GameObjectTemplate)?.m_behaviors?
        .OfType<BasicNPCServiceBehaviorTemplate>()
        .Select(behavior => behavior.m_interactTextOverride)
        .FirstOrDefault(text => !string.IsNullOrEmpty(text)) ?? "";
    public WizBangs WizBang => WizBangs.None;
    public string StateName => null;
    public string InteractWizBang => null;
    public string DisplayKey => null;

    public float DEFAULT_INTERACTION_RADIUS
        => SigilInfo is not null && SigilInfo.m_radius > 0 ? SigilInfo.m_radius : DEFAULT_PAD_RADIUS;

    protected MinigameSigilInfo SigilInfo
        => Entity.Info as MinigameSigilInfo;

    protected abstract bool IsAvailable { get; }

    // The players the sigil is lit for, because it is open to them.
    private readonly HashSet<IActorRef> _litFor = [];

    public IEnumerable<ServiceOptionBase> GetServiceOptions(Wizard wizard) {
        if (!IsAvailable || !MeetsRequirements(wizard, null)) {
            return [];
        }

        return [
            new InteractableOption { m_serviceName = ServiceName }
        ];
    }

    public override void OnPlayerJoin(CoreObject playerObj, IActorRef playerActor, Wizard playerWizard)
        => UpdateGlow(playerActor, playerWizard);

    public override void OnPlayerLeave(IActorRef playerActor, ulong id)
        => _litFor.Remove(playerActor);

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_PLAYERQUESTSCHANGED))]
    public void ReceivePlayerQuestsChanged(ZONE_102_PROTOCOL.MSG_PLAYERQUESTSCHANGED message)
        => UpdateGlow(message.PlayerActor, message.Wizard);

    /// <summary>
    /// Lights the sigil for a player it is open to, and turns it off for one it no longer is (a quest
    /// removed). The render component keeps the glow, so it survives the object being sent again.
    /// </summary>
    private void UpdateGlow(IActorRef playerActor, Wizard wizard) {
        if (playerActor is null) {
            return;
        }

        var render = Entity.GetComponentOfType<RenderComponent>();
        if (IsAvailable && MeetsRequirements(wizard, playerActor)) {
            if (_litFor.Add(playerActor)) {
                if (render is not null) {
                    render.SetPlayerFollowState(playerActor, LIT_STATE);
                }
                else {
                    Entity.ChangeStateExclusiveSender(LIT_STATE, playerActor);
                }
            }

            return;
        }

        if (_litFor.Remove(playerActor)) {
            render?.SetPlayerFollowState(playerActor, null);
            Entity.ChangeStateExclusiveSender(UNLIT_STATE, playerActor);
        }
    }

    public abstract void OnServiceInteraction(IActorRef playerActor, Wizard playerCharacter, CoreObject playerObject, uint serviceOptionIndex);

    /// <summary>
    /// Whether the wizard meets the sigil's own requirements (from the client's zone data), such as
    /// having the quest that opens a tower. A sigil without requirements is open to everyone.
    /// </summary>
    protected bool MeetsRequirements(Wizard wizard, IActorRef playerActor) {
        var requirements = SigilInfo?.m_requirements;
        if (requirements?.m_requirements is not { Count: > 0 }) {
            return true;
        }

        return wizard is not null && RequirementDispatcher.EvaluateRequirements(
            requirements,
            new ZoneRequirementContext(requirements, playerActor, null, wizard, Entity.ZoneRef));
    }

    protected string GetPadLocation() {
        var pad = Entity.ActiveGameObject;
        var location = pad.m_location;

        return Util.GetCompactStringFromVector(new Vector4(location.X, location.Y, location.Z, pad.m_orientation.Z));
    }

}
