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
 * CANTRIP SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages player cantrip (minor magic) interactions, including spell casting, 
 * energy management, and special effect processing.
 * 
 * USAGE EXAMPLE:
 * Internal service handling various cantrip-related messages and actions 
 * within the game server's session management system.
 * 
 * NOTE:
 * - Handles multiple types of cantrip effects (emote, teleport, invisibility)
 * - Implements energy cost and cooldown management
 * 
 * TODO:
 * - Review and complete unhandled ritual cantrip scenarios
 * - Investigate string hash computations
 * - Refine energy shop and energy refill logic
 * 
 * Created by: Jeff
 * Version: KALI 1.0
 * Last Updated: 3/18/2025
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.CoreObject;
using Imcodec.Cryptography;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Cantrips;
using Imlight.CoreLib.Shared.Character;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Services;

internal class CantripService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const int CANTRIP_CAST_TIME = 3;

    private readonly TimeSpan _cantripCastTimeSpan = TimeSpan.FromSeconds(CANTRIP_CAST_TIME);

    // How long the player's cantrip animations play: the duration of their NiSequenceData (frequency 1, played once),
    // in _Shared-WorldData.wad Character/Players/Animations/<name>.kf. A cast's quest event waits for them.
    private const double CAST_SECONDS = 4.367;   // P_B_Cantrip_Cast_01: every cantrip cast plays it first (the client
                                                 // names only this cast animation, with FX_P_B_Cantrip_Casting_01)

    private static readonly Dictionary<string, double> s_emoteSeconds = new(StringComparer.OrdinalIgnoreCase) {
        ["P_B_Cantrip_Emote_Backflip"] = 7.533,
        ["P_B_Cantrip_Emote_Floating"] = 7.533,
        ["P_B_Cantrip_Emote_Reclining"] = 7.533,
        ["P_B_Cantrip_Emote_Spellbook"] = 4.967,
    };

    /// <summary>
    /// How long the cast plays: the cast animation, then the cantrip's own emote animation if it has one (Flip:
    /// 4.367 + 7.533 s). A ritual is counted from the moment its target is chosen, when its cast starts.
    /// </summary>
    private static TimeSpan AnimationTime(CantripsSpellTemplate cantrip) {
        var emote = cantrip.m_cantripsSpellEffect != CantripsSpellEffect.CSE_Ritual
            && cantrip.m_animationNames is { Count: > 0 } names
            && s_emoteSeconds.TryGetValue(names[0].ToString(), out var seconds) ? seconds : 0;

        return TimeSpan.FromSeconds(CAST_SECONDS + emote);
    }

    private readonly CoreObjectSerializer _effectSerializer = new(
        behaviors: SerializerFlags.None
    );

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new CantripService(parentActor));

    [MessageHandler(typeof(CANTRIPSMESSAGES_57_PROTOCOL.MSG_CANTRIPSSPELLCAST))]
    private void ReceiveCantripSpellCast(CANTRIPSMESSAGES_57_PROTOCOL.MSG_CANTRIPSSPELLCAST message) {
        var wizard = GetActiveWizard();
        CantripsSpellTemplate cantrip = CantripFactory.CreateCantripTemplateFromId(message.SpellTemplateID);
        if (cantrip is null) {
            return;
        }

        // Rituals require a target to be selected first, so don't use energy here
        if (cantrip.m_cantripsSpellEffect != CantripsSpellEffect.CSE_Ritual) {
            bool hasEnergy = CastCantrip(message.SpellTemplateID);

            if (!hasEnergy) {
                return;
            }
        }

        var castEffect = new CANTRIPSMESSAGES_57_PROTOCOL.MSG_CASTEFFECT {
            GameObjectID = wizard.GameObject.m_globalID,
            SpellTemplateID = (int) message.SpellTemplateID
        };

        switch (cantrip.m_cantripsSpellEffect) {
            case CantripsSpellEffect.CSE_Emote:
                CastEmoteCantrip(cantrip, ref castEffect);
                break;
            case CantripsSpellEffect.CSE_PlayEffect:
                CastPlayEffectCantrip(cantrip, ref castEffect);
                break;
            case CantripsSpellEffect.CSE_Teleport:
                CastTeleportCantrip(cantrip);
                break;
            case CantripsSpellEffect.CSE_Ritual:
                CastRitualCantrip((int) message.SpellTemplateID);
                return; // User needs to select a target first
            case CantripsSpellEffect.CSE_Invisibility:
                CastInvisCantrip(cantrip);
                break;
        }

        ZoneBroadcast(castEffect, isSelfless: false);
        PostCastQuestEvent(cantrip);
    }

    [MessageHandler(typeof(CANTRIPSMESSAGES_57_PROTOCOL.MSG_CASTRITUAL))]
    private void ReceiveCastRitual(CANTRIPSMESSAGES_57_PROTOCOL.MSG_CASTRITUAL message) {
        bool hasEnergy = CastCantrip((uint) message.SpellTemplateID);

        if (!hasEnergy) {
            return;
        }

        SendToSocket(message);
        if (message.TargetObjectID != 0
            && CantripFactory.CreateCantripTemplateFromId((uint) message.SpellTemplateID) is { } cantrip) {
            CastRitualOnTarget(message.TargetObjectID, cantrip);
        }
    }

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_ZONETRANSFER))]
    private void ReceiveZoneTransferRequest(ZONE_102_PROTOCOL.MSG_ZONETRANSFER message) {
        TellOtherServices(message);
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_ADDEFFECT))]
    private void ReceiveAddEffect(GAME_5_PROTOCOL.MSG_ADDEFFECT message) {
        SendToSocket(message);
    }

    [MessageHandler(typeof(CANTRIPSMESSAGES_57_PROTOCOL.MSG_CANCELINVISIBLITY))]
    private void ReceiveCancelInvisibility(CANTRIPSMESSAGES_57_PROTOCOL.MSG_CANCELINVISIBLITY message) {
        var wizard = GetActiveWizard();
        var effect = wizard.GameEffects.Find(e => e.m_effectNameID == StringHash.Compute("CantripsMajorInvisibilityEffect"));
        if (effect == null) {
            return;
        }

        wizard.GameEffects.Remove(effect);
        var removeEffect = new GAME_5_PROTOCOL.MSG_REMOVEEFFECT {
            GameObjectID = wizard.GameObject.m_globalID,
            EffectNameID = effect.m_effectNameID,
            InternalID = effect.m_internalID
        };

        SendToSocket(removeEffect);
    }

    [MessageHandler(typeof(WIZARD_12_PROTOCOL.MSG_ENERGYSHOPOPEN))]
    private void ReceiveEnergyShopOpen(WIZARD_12_PROTOCOL.MSG_ENERGYSHOPOPEN message) {
        // This would usually open a menu to spend crowns to refill energy
        // We aren't going to do that, but it will refill your energy if you are QA or above
        var wizard = GetActiveWizard();
        MaybeBackflip(wizard);
        if (wizard.Account.AuthLevel >= AuthLevel.QualityAssurance) {
            // The client has a max mana increase effect applied, so sending it here would double the mana client side.
            var magicSchool = wizard.MagicSchoolBehavior.MagicSchool;
            var level = wizard.MagicSchoolBehavior.Level;
            var baseStats = MagicLevelsConfig.GetPlayerLevelInfo(magicSchool, level);
            var normMaxEnergy = baseStats.m_petEnergy;

            wizard.UpdateEnergy(normMaxEnergy);

            // Inform the client of the change.
            var networkMessage = new PET_9_PROTOCOL.MSG_PETENERGYTICK() {
                GlobalID = wizard.GameObject.m_globalID,
                Energy = normMaxEnergy,
                MaxEnergy = normMaxEnergy,
                TickTime = (int) wizard.PetOwnerBehavior.LastEnergyTickEpoch
            };
            SendToSocket(networkMessage);
            InformGameClient("Refilled energy.");
        }
        else {
            InformGameClient("You cannot do that.");

            return;
        }
    }

    /// <summary>
    /// The ritual's target, a zone object with a RitualObjectBehavior, counts the cast (RitualObjectComponent) once the
    /// cast's animation has played, so the quest's next words wait for it.
    /// </summary>
    private void CastRitualOnTarget(ulong targetId, CantripsSpellTemplate cantrip) {
        var response = AskOtherService<ZONE_102_PROTOCOL.MSG_QUERYZONEENTITYRSP>(new ZONE_102_PROTOCOL.MSG_QUERYZONEENTITY {
            GlobalID = targetId
        });
        if (response?.ZoneObject?.SelfRef is not { } target) {
            return;
        }

        Context.System.Scheduler.ScheduleTellOnce(AnimationTime(cantrip), target, new ZONE_102_PROTOCOL.MSG_RITUALCAST {
            PlayerActor = SessionActor.ActorRef,
            PlayerGameObject = GetActiveGameObject(),
            PlayerWizard = GetActiveWizard(),
            CantripName = cantrip.m_name.ToString(),
        }, Self);
        PostCastQuestEvent(cantrip);
    }

    /// <summary>
    /// A cast cantrip is a quest event named after it ("CantripAirSomersault" for Flip), so a goal can wait for one.
    /// Imlight's own convention: no retail data says how live completes such a goal. It is posted once the cast's
    /// animation has played, so the goal's words do not cover the Flip.
    /// </summary>
    private void PostCastQuestEvent(CantripsSpellTemplate cantrip) {
        if (cantrip.m_name.IsEmpty) {
            return;
        }

        Context.System.Scheduler.ScheduleTellOnce(AnimationTime(cantrip), SessionActor.ActorRef,
            new ZONE_102_PROTOCOL.MSG_ZONEEVENTFORQUESTS { EventName = cantrip.m_name.ToString() }, Self);
    }

    private bool CastCantrip(uint spellTemplateID) {
        var wizard = GetActiveWizard();
        CantripsSpellTemplate cantrip = CantripFactory.CreateCantripTemplateFromId(spellTemplateID);

        // The template is shared by every player: a cast out of energy reports none used, without changing it.
        bool hasEnergy = UseEnergy(wizard, cantrip.m_energyCost);
        var cantripResponse = new CANTRIPSMESSAGES_57_PROTOCOL.MSG_CANTRIPSRESPONSE {
            EnergyUsed = hasEnergy ? (uint) cantrip.m_energyCost : 0,
            CooldownSeconds = (uint) cantrip.m_cooldownSeconds,
            OutOfEnergy = (byte) (hasEnergy ? 0 : 1)
        };
        SendToSocket(cantripResponse);

        if (hasEnergy) {
            AwardCantripXP(wizard, cantrip);
        }

        return hasEnergy;
    }

    /// <summary>
    /// Cantrip XP, as live gives it: only a cantrip of the wizard's own cantrip rank earns any, as much as its energy
    /// cost. The XP is a running total, as the client reads it: rank n ends once the total reaches the CantripXPConfig
    /// m_xpToLevel of ranks 0 to n added up (50, then 150, 350, ...), and the client shows the XP past the ranks below
    /// ("Cantrip XP $CURRENT$/$TOTAL$"). Reaching it raises the rank (the client says "$NAME$ is cantrip level $LEVEL$!")
    /// and awards that rank's badge, which the higher cantrips' purchase requirements ask for (Level02-Cantrips, ...).
    /// </summary>
    private void AwardCantripXP(Wizard wizard, CantripsSpellTemplate cantrip) {
        int rank = wizard.GameStats.m_cantripLevel;
        if (rank <= 0 || rank >= CantripFactory.GetMaxCantripLevel() || cantrip.m_spellRank?.m_spellRank != rank
            || cantrip.m_energyCost <= 0) {
            return;
        }

        int xp = wizard.GameStats.m_cantripXP + cantrip.m_energyCost;
        int rankEnd = Enumerable.Range(0, rank + 1).Sum(level => CantripFactory.GetCantripLevelInfo(level)?.m_xpToLevel ?? 0);
        if (xp >= rankEnd) {
            rank++;
            wizard.UpdateCantripLevel((byte) rank);
            SendToSocket(new CANTRIPSMESSAGES_57_PROTOCOL.MSG_CANTRIPLEVELUP {
                GlobalID = wizard.GameObjectID,
                NewLevel = rank,
            });
            SessionActor.ActorRef.Tell(new CHARACTER_103_PROTOCOL.MSG_BADGEEVENT {
                Kind = BadgeEventKind.Award,
                BadgeId = StringHash.Compute($"Level{rank:00}-Cantrips"),
            }, Self);
        }

        wizard.UpdateCantripXP(xp);
        SendCantripState(SessionActor.ActorRef, wizard);
    }

    /// <summary>
    /// Tells the client the wizard's cantrip XP and rank as they are saved now.
    /// </summary>
    internal static void SendCantripState(IActorRef session, Wizard wizard)
        => session.Tell(new CANTRIPSMESSAGES_57_PROTOCOL.MSG_UPDATECANTRIPXP {
            GlobalID = wizard.GameObjectID,
            XP = wizard.GameStats.m_cantripXP,
            Level = wizard.GameStats.m_cantripLevel,
        });

    private bool UseEnergy(Wizard wizard, int energyCost) {
        var newEnergy = wizard.PetOwnerBehavior.Energy - energyCost;
        if (newEnergy < 0) {
            return false;
        }
        wizard.UpdateEnergy(newEnergy);

        // The client has a max energy increase effect applied, so sending it here would double the energy client side.
        var magicSchool = wizard.MagicSchoolBehavior.MagicSchool;
        var level = wizard.MagicSchoolBehavior.Level;
        var baseStats = MagicLevelsConfig.GetPlayerLevelInfo(magicSchool, level);
        var normMaxEnergy = baseStats.m_petEnergy;

        var networkMessage = new PET_9_PROTOCOL.MSG_PETENERGYTICK() {
            GlobalID = wizard.GameObject.m_globalID,
            Energy = newEnergy,
            MaxEnergy = normMaxEnergy,
            TickTime = (int) wizard.PetOwnerBehavior.LastEnergyTickEpoch
        };

        SendToSocket(networkMessage);

        return true;
    }

    private void CastEmoteCantrip(CantripsSpellTemplate cantrip, ref CANTRIPSMESSAGES_57_PROTOCOL.MSG_CASTEFFECT castEffect) {
        castEffect.AnimationName = cantrip.m_animationNames[0];
    }

    private void CastPlayEffectCantrip(CantripsSpellTemplate cantrip, ref CANTRIPSMESSAGES_57_PROTOCOL.MSG_CASTEFFECT castEffect) {
        // note that the only cantrip from this section that needs rng is the dice roll one
        // all the other cantrips in this section only have 1 animation
        var rand = new Random();
        int num = rand.Next(cantrip.m_animationKFMs.Count);
        castEffect.AnimationKFM = cantrip.m_animationKFMs[num];
        castEffect.AnimationName = cantrip.m_animationNames[num];
    }

    private void CastTeleportCantrip(CantripsSpellTemplate cantrip) {
        // "<zone>" lands at the zone's start; "<zone>=<location>" at that location (Teleport to Buttersfield:
        // "Wysteria/PA_Hub=Target_TeleportToHampshireButtersfield").
        string destination = cantrip.m_effectParameter.ToString();
        int split = destination.IndexOf('=');
        var tpmsg = new ZONE_102_PROTOCOL.MSG_ZONETRANSFER {
            DestinationLocation = split < 0 ? "Start" : destination[(split + 1)..],
            DestinationZone = split < 0 ? destination : destination[..split],
            SendToClient = true,
            OwnerCharId = GetActiveWizard().CharId
        };
        Timers.StartSingleTimer("zonetransfer", tpmsg, _cantripCastTimeSpan);
    }

    private void CastRitualCantrip(int spellTemplateID) {
        var castRitualMsg = new CANTRIPSMESSAGES_57_PROTOCOL.MSG_CASTRITUAL {
            SpellTemplateID = spellTemplateID,
            Phase = 0
        };
        SendToSocket(castRitualMsg);
    }

    private void CastInvisCantrip(CantripsSpellTemplate cantrip) {
        var wizard = GetActiveWizard();
        GameEffectBase effect;
        if (cantrip.m_name == "CantripsMinorInvisibility") {
            effect = new NamedEffect {
                m_effectNameID = 1662424096, // if someone can find the string for this stringhash i will cum rapidly and forcefully, breaking the sound barrier in the process
                m_internalID = wizard.NextEffectInternalId(),
                m_endTime = (uint) DateTimeOffset.UtcNow.AddSeconds(60).ToUnixTimeSeconds()
            };
        }
        else if (cantrip.m_name == "CantripsMajorInvisibility") {
            effect = new CantripsMajorInvisibilityEffect {
                m_effectNameID = StringHash.Compute("CantripsMajorInvisibilityEffect"),
                m_internalID = wizard.NextEffectInternalId()
            };
        }
        else {
            return;
        }

        // Attempt to serialize the effect.
        var flags = PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
        if (!_effectSerializer.Serialize(effect, flags, out var serializedEffect)) {
            return;
        }

        var addEffect = new GAME_5_PROTOCOL.MSG_ADDEFFECT {
            GameObjectID = wizard.GameObject.m_globalID,
            EffectData = serializedEffect
        };

        Timers.StartSingleTimer("inviseffect", addEffect, _cantripCastTimeSpan);
    }

    private void MaybeBackflip(Wizard wizard) {
        // 1 in 20 chance the player does a backflip instead :D
        var rand = new Random();
        int num = rand.Next(20);
        if (num != 0) {
            return;
        }

        uint backflipID = 1521398842;
        CantripsSpellTemplate cantrip = CantripFactory.CreateCantripTemplateFromId(backflipID);
        var castEffect = new CANTRIPSMESSAGES_57_PROTOCOL.MSG_CASTEFFECT {
            GameObjectID = wizard.GameObject.m_globalID,
            SpellTemplateID = (int) backflipID
        };

        CastEmoteCantrip(cantrip, ref castEffect);
        SendToSocket(castEffect);
        InformGameClient("backflip!");
    }

}