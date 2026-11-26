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
 * COMBAT SERVICE
 * ========================================================================
 * 
 * PURPOSE:
 * Manages player combat interactions, including duel mechanics, 
 * mount equipment, and post-combat state management.
 * 
 * USAGE EXAMPLE:
 * Internal service handling combat-related messages and player 
 * state transitions during battles.
 * 
 * NOTE:
 * - Handles duel entry, combat moves, and victory/defeat scenarios
 * - Manages mount equipment and unequipment during combat
 * - Implements no-aggro grace period after combat
 * 
 * TODO:
 * - Improve error handling for equipment transfers
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Imcodec.CoreObject;
using Imcodec.IO;
using Imcodec.Math;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Combat;
using Imlight.CoreLib.Game.DropTables;
using Imlight.CoreLib.Game.Spells;
using Imlight.CoreLib.Game.Pet.Progression;
using Imlight.CoreLib.Shared.Items;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;

namespace Imlight.CoreLib.Game.Services;

internal class CombatService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const uint NO_AGGRO_EFFECT_STRINGID = 1618528611;
    private const uint NO_AGGRO_EFFECT_DURATION_IN_SECONDS = 5;
    // A Monstrodome echo's gold, for each rank of the creature (Imlight's own numbers).
    private const int ECHO_GOLD_MIN = 20;
    private const int ECHO_GOLD_MAX = 50;
    private const string EXTRACT_EVENT_PREFIX = "ExtractAnimus_";

    private readonly CoreObjectSerializer _effectSerializer = new(
        behaviors: SerializerFlags.None
    );
    private readonly CoreObjectSerializer _itemSerializer = new(
        behaviors: SerializerFlags.None
    );

    private IActorRef _currentDuelActor;
    private bool _cheatInstantCinematics;
    private bool _cheatNoFizzle;
    private ulong _cachedMountId;

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new CombatService(parentActor));

    protected override void OnDispose() {
        var message = new GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT();
        _currentDuelActor?.Tell(message, SessionActor.ActorRef);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_ACTORADDEDTODUEL))]
    private void RecieveDuelAdd(COMBAT_106_PROTOCOL.MSG_ACTORADDEDTODUEL message) {
        _currentDuelActor = message.DuelActor;

        if (_cheatInstantCinematics) {
            _currentDuelActor.Tell(new COMBAT_106_PROTOCOL.MSG_CHEATINSTANTCINEMATICS {
                Enabled = true
            });
        }

        if (_cheatNoFizzle) {
            _currentDuelActor.Tell(new COMBAT_106_PROTOCOL.MSG_CHEATNOFIZZLE {
                Enabled = true,
                Actor = SessionActor.ActorRef
            });
        }

        // Unequip mounts if the player has one equipped
        UnEquipMount();

        // Set the persistent location and orientation of the wizard
        var wizard = GetActiveWizard();
        wizard.IsInDuel = true;
        wizard.SetPersistentLocation(message.SlotPosition);

        // Orientation is given in radians. It must be converted to degrees and then to a byte.
        var orientationRadians = message.SlotOrientation;
        var orientationDegrees = (float) (orientationRadians * (180 / Math.PI));
        var orientation = (byte) (orientationDegrees / 360 * 256);
        wizard.SetPersistentOrientation(orientation);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_COMBATDEFEAT))]
    private void ReceiveCombatDefeat(COMBAT_106_PROTOCOL.MSG_COMBATDEFEAT message) {
        GetActiveWizard().IsInDuel = false;
        _currentDuelActor = null;
        EquipMountSubtle();

        // Quitting the game mid-duel: the client logs out from here.
        if (message.LoggingOut) {
            return;
        }

        // We've fled or have been defeated in this duel. Send us back to the world hub.
        var hubMsg = new ZONE_102_PROTOCOL.MSG_SENDTOHUB();
        TellOtherServices(hubMsg);
    }

    [MessageHandler(typeof(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATVICTORY))]
    private void ReceiveVictorySceneDone(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATVICTORY message) {
        // The client sends this when its victory scene is over; a PvP duel waits for it before it lets everyone go.
        _currentDuelActor?.Tell(new COMBAT_106_PROTOCOL.MSG_PVPVICTORYSEEN { Actor = SessionActor.ActorRef });
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_PVPDUELENDED))]
    private void ReceivePvPDuelEnded(COMBAT_106_PROTOCOL.MSG_PVPDUELENDED message) {
        // A PvP duel grants no experience or loot and sends nobody to a hub; the director sends the players back.
        GetActiveWizard().IsInDuel = false;
        _currentDuelActor = null;
        EquipMount();
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_COMBATWIN))]
    private void ReceiveCombatVictory(COMBAT_106_PROTOCOL.MSG_COMBATWIN message) {
        GetActiveWizard().IsInDuel = false;
        _currentDuelActor = null;
        EquipMount();
        SetNoAggroGrace();

        Timers.StartSingleTimer(
            "NoAggroGraceOver",
            new COMBAT_106_PROTOCOL.MSG_NOAGGROGRACEOVER(),
            TimeSpan.FromSeconds(NO_AGGRO_EFFECT_DURATION_IN_SECONDS));

        // A Monstrodome's echoes give gold only, and the Animus extracted from them.
        if (message.EchoDuel) {
            GrantEchoGold(message.MobTemplateIds);
            KeepExtractedAnimus(message.ExtractedAnimus, message.MonstrologyXp);

            return;
        }

        // Gain 3 XP per pip used in the duel.
        var usedPips = message.UsedPips;
        var xpGained = usedPips * 3;

        var msg = new CHARACTER_103_PROTOCOL.MSG_GAINXP {
            XP = xpGained,
        };
        TellOtherServices(msg);

        PetCombatXp.Award(SessionActor.ActorRef, GetActiveGameObject(), GetActiveWizard());

        GrantMobLoot(message.MobTemplateIds);
        KeepExtractedAnimus(message.ExtractedAnimus, message.MonstrologyXp);
    }

    /// <summary>
    /// The Monstrology Animus extracted in a won duel goes into the tome, with its XP.
    /// </summary>
    private void KeepExtractedAnimus(Dictionary<uint, int> animus, int xp) {
        if (animus is not { Count: > 0 }) {
            return;
        }

        var wizard = GetActiveWizard();
        foreach (var (creature, count) in animus) {
            wizard.AddMonsterAnimus(creature, count);
        }

        var total = animus.Values.Sum();

        SendToSocket(new WIZARD2_53_PROTOCOL.MSG_DISPLAYCOLLECTEDESSENCES {
            EssenceData = Monstrology.MonstrologyExtraction.EssenceData(wizard.GameObjectID, animus),
        });
        SendToSocket(Monstrology.MonsterTome.TomeMessage(wizard));
        TellOtherServices(new CHARACTER_103_PROTOCOL.MSG_BADGEEVENT {
            Kind = BadgeEventKind.Count,
            Adjective = Monstrology.MonstrologyProgress.ANIMUS_BADGE_EVENT,
            Amount = (uint) total,
        });
        Monstrology.MonstrologyProgress.AddXp(SessionActor.ActorRef, wizard, xp);
        PostExtractQuestEvents(animus);
        Logger.Information("{Wizard} kept {Animus} Animus of {Creatures} creatures and {Xp} Monstrology XP.",
            Logger.Args(wizard.PlayerNameBehavior.GetWizardName(), total, animus.Count, xp));
    }

    /// <summary>
    /// Imlight's own convention, for a quest's event goal (no retail data says how live completes a goal to extract
    /// Animus): Animus kept from a creature posts "ExtractAnimus_<adjective>" for each of its adjectives
    /// ("ExtractAnimus_Undead", "ExtractAnimus_Lost_Soul") and "ExtractAnimus_<template ID>".
    /// </summary>
    private void PostExtractQuestEvents(Dictionary<uint, int> animus) {
        var events = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (creature, count) in animus) {
            if (count <= 0) {
                continue;
            }

            events.Add($"{EXTRACT_EVENT_PREFIX}{creature}");
            var adjectives = (CoreObjectFactory.GetCoreTemplate(creature) as GameObjectTemplate)?.m_adjectiveList ?? [];
            foreach (var adjective in adjectives) {
                events.Add($"{EXTRACT_EVENT_PREFIX}{(string) adjective}");
            }
        }

        foreach (var eventName in events) {
            SessionActor.ActorRef.Tell(new ZONE_102_PROTOCOL.MSG_ZONEEVENTFORQUESTS { EventName = eventName }, Self);
        }
    }

    private void GrantEchoGold(ulong[] echoTemplateIds) {
        // 20 to 50 gold times the creature's rank, for each echo (its NPC level, as Monstrology ranks it).
        var gold = 0;
        foreach (var templateId in echoTemplateIds ?? []) {
            var rank = Monstrology.MonstrologyProgress.CreatureRank(CoreObjectFactory.GetCoreTemplate((uint) templateId) as GameObjectTemplate);
            gold += Random.Shared.Next(ECHO_GOLD_MIN, ECHO_GOLD_MAX + 1) * Math.Max(1, rank);
        }

        if (gold > 0) {
            LootGranter.GrantAndDisplay(SessionActor.ActorRef, GetActiveWizard(), new WizardData.Models.World.DropTableResult { GoldAmount = gold });
        }
    }

    private void GrantMobLoot(ulong[] defeatedMobTemplateIds) {
        // Rolls and grants drop-table loot for the defeated mobs (raw template ids). Each mob's tables
        // come from NpcDropTableCollection; a single roll across all of a mob's tables yields one combined
        // loot popup for that mob.
        if (defeatedMobTemplateIds is not { Length: > 0 }) {
            return;
        }

        var wizard = GetActiveWizard();
        var playerRef = SessionActor.ActorRef;
        var playerObj = GetActiveGameObject();

        foreach (var templateId in defeatedMobTemplateIds) {
            if (!NpcDropTableCollection.TryGetDropTable(templateId, out var npcDropTable)) {
                continue;
            }

            var loot = DropTableRoller.Roll(npcDropTable.DropTableNames.ToArray(), playerRef, playerObj, wizard);
            LootGranter.GrantAndDisplay(playerRef, wizard, loot);
        }
    }

    [MessageHandler(typeof(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATDRAW))]
    private void ReceiveCombatDraw(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATDRAW message) {
        if (_currentDuelActor == null) {
            return;
        }

        var msg = new COMBAT_106_PROTOCOL.MSG_ACTORCOMBATDRAW {
            Actor = SessionActor.ActorRef
        };
        _currentDuelActor.Tell(msg);
    }

    [MessageHandler(typeof(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_DISMISS_SUMMON))]
    private void ReceiveDismissSummon(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_DISMISS_SUMMON message)
        => _currentDuelActor?.Tell(new COMBAT_106_PROTOCOL.MSG_ACTORDISMISSSUMMON {
            Actor = SessionActor.ActorRef,
            SubCircle = message.Subcircle,
        });

    [MessageHandler(typeof(WIZARD3_56_PROTOCOL.MSG_SetDeckArchmastery))]
    private void ReceiveSetDeckArchmastery(WIZARD3_56_PROTOCOL.MSG_SetDeckArchmastery message) {
        if (!CombatPipPayment.IsSchoolPipSchool(message.School)) {
            return;
        }

        DeckArchmastery.SetSchool(GetActiveWizard(), message.ItemGID, message.School);
        _currentDuelActor?.Tell(new COMBAT_106_PROTOCOL.MSG_ACTORSETARCHMASTERYSCHOOL {
            Actor = SessionActor.ActorRef,
            School = message.School
        });
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATINSTAWIN))]
    private void ReceiveCheatInstaWin(COMBAT_106_PROTOCOL.MSG_CHEATINSTAWIN message) {
        if (_currentDuelActor is null) {
            InformGameClient("You are not in a duel.");

            return;
        }

        _currentDuelActor.Tell(message);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATTOGGLECINEMATICS))]
    private void ReceiveCheatToggleCinematics(COMBAT_106_PROTOCOL.MSG_CHEATTOGGLECINEMATICS message) {
        _cheatInstantCinematics = !_cheatInstantCinematics;

        _currentDuelActor?.Tell(new COMBAT_106_PROTOCOL.MSG_CHEATINSTANTCINEMATICS {
            Enabled = _cheatInstantCinematics
        });

        InformGameClient(_cheatInstantCinematics
            ? "Instant spell cinematics enabled for your duels."
            : "Instant spell cinematics disabled for your duels.");
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_CHEATTOGGLENOFIZZLE))]
    private void ReceiveCheatToggleNoFizzle(COMBAT_106_PROTOCOL.MSG_CHEATTOGGLENOFIZZLE message) {
        _cheatNoFizzle = !_cheatNoFizzle;

        _currentDuelActor?.Tell(new COMBAT_106_PROTOCOL.MSG_CHEATNOFIZZLE {
            Enabled = _cheatNoFizzle,
            Actor = SessionActor.ActorRef
        });

        InformGameClient(_cheatNoFizzle
            ? "Spell fizzling disabled for your duels."
            : "Spell fizzling enabled for your duels.");
    }

    [MessageHandler(typeof(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATMOVE))]
    private void ReceiveCombatMove(DOODLEDOUG_MESSAGES_51_PROTOCOL.MSG_COMBATMOVE message) {
        if (_currentDuelActor == null) {
            // A move can arrive after the duel has ended (e.g. COMBATWIN or COMBATDEFEAT already cleared it).
            Logger.Debug("Session {SessionId} sent a combat move with no active duel; dropping it.",
                Logger.Args(SessionActor.SessionID));

            return;
        }

        Logger.Debug("Session {SessionId} combat move: type {Type}, card {Card}, raw target {Target} (0x{TargetHex}), " +
                     "shadow pact target {ShadowPact}, tiered spell {Tiered}",
            Logger.Args(SessionActor.SessionID, message.MoveType, message.SpellSelection, message.SpellTarget,
                message.SpellTarget.ToString("X"), message.ShadowPactTarget, message.SelectedTieredSpellID));

        // The spell target given by the client is logarithmic. We need to convert it to a linear scale.
        // A selection of 0 means a target of self.
        int actualSelection = (int) Math.Log(message.SpellTarget, 2);

        var msg = new COMBAT_106_PROTOCOL.MSG_ACTORCOMBATMOVE {
            Actor = SessionActor.ActorRef,
            MoveType = message.MoveType,
            SpellSelection = message.SpellSelection,
            SpellTarget = (uint) actualSelection,
            RawSpellTarget = message.SpellTarget,
            TimeLeft = message.TimeLeft
        };
        _currentDuelActor.Tell(msg);
    }

    [MessageHandler(typeof(COMBAT_106_PROTOCOL.MSG_NOAGGROGRACEOVER))]
    private void ReceiveNoAggroGraceOver()
        => RemoveNoAggroEffect();

    // Moving or jumping does not end the grace: it is there so the player can walk out of harm's way.

    [MessageHandler(typeof(ZONE_102_PROTOCOL.MSG_SENDTOHUB))]
    private void ReceiveSendToHub(ZONE_102_PROTOCOL.MSG_SENDTOHUB message) {
        if (GetActiveWizard()?.IsInCombatGrace == true) {
            RemoveNoAggroEffect();
        }
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT))]
    private void ReceiveClientDisconnect(GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT message) {
        if (_currentDuelActor != null) {
            GetActiveWizard().IsInDuel = false;
        }
        _currentDuelActor?.Tell(message, SessionActor.ActorRef);
    }

    [MessageHandler(typeof(TUTORIAL_108_PROTOCOL.MSG_TUTORIALREBUILDDUELHAND))]
    private void ReceiveTutorialRebuildDuelHand(TUTORIAL_108_PROTOCOL.MSG_TUTORIALREBUILDDUELHAND message) {
        // Sender is forced to SessionActor.ActorRef so the duel matches it to this player's sub-circle; null out
        // of combat is a harmless no-op.
        _currentDuelActor?.Tell(message, SessionActor.ActorRef);
    }

    [MessageHandler(typeof(TUTORIAL_108_PROTOCOL.MSG_TUTORIALGRANTPIPS))]
    private void ReceiveTutorialGrantPips(TUTORIAL_108_PROTOCOL.MSG_TUTORIALGRANTPIPS message) {
        _currentDuelActor?.Tell(message, SessionActor.ActorRef);
    }

    private void EquipMount() {
        if (_cachedMountId == 0) {
            // We don't have a cached mount.
            return;
        }

        var wizard = GetActiveWizard();
        if (!wizard.InventoryBehavior.HasItem(_cachedMountId)) {
            _cachedMountId = 0;

            return;
        }

        var wizEquipmentBehavior = wizard.EquipmentBehavior;
        var slot = wizEquipmentBehavior.GetSlotOfItem(_cachedMountId);

        // We can discard the removed effects because we know for sure they are not present.
        if (!wizard.InventoryToEquipmentTransfer(_cachedMountId, out var addedEffects, out var _)) {
            // If this fails, there is perhaps desync between the server and the client.
            // Send a message to the client to assure them that the server does not have the item equipped.
            SendUnequipItem("Mount", slot, _cachedMountId);

            Logger.Warning("Mount {ItemId} of {Wizard} could not be equipped again after combat.", Logger.Args(_cachedMountId, wizard.PlayerNameBehavior.GetWizardName()));
            return;
        }

        var item = wizEquipmentBehavior.GetItemInSlot(EquipmentSlotType.Mount);

        SendAddEffects(addedEffects);
        BroadcastEquipItem(item);
        _cachedMountId = 0;
        SyncPetForMount();
    }

    private void EquipMountSubtle() {
        // If we have a cached mount, equip it.
        // Don't inform the client of it.
        if (_cachedMountId == 0) {
            return;
        }

        var wizard = GetActiveWizard();
        if (!wizard.InventoryBehavior.HasItem(_cachedMountId)) {
            _cachedMountId = 0;

            return;
        }

        if (!wizard.InventoryToEquipmentTransfer(_cachedMountId, out var addedEffects, out var _)) {
            Logger.Warning("Mount {ItemId} of {Wizard} could not be equipped again after combat.", Logger.Args(_cachedMountId, wizard.PlayerNameBehavior.GetWizardName()));
            return;
        }

        var item = wizard.EquipmentBehavior.GetItemInSlot(EquipmentSlotType.Mount);

        SendAddEffects(addedEffects);
        if (item != null) {
            BroadcastEquipItem(item);
        }

        _cachedMountId = 0;
        SyncPetForMount();
    }

    private void SyncPetForMount() {
        if (EquipmentService.HidePetWhileMounted) {
            SessionActor.ActorRef.Tell(new SERVICE_101_PROTOCOL.MSG_SYNC_PET_FOR_MOUNT());
        }
    }

    private void UnEquipMount() {
        var wizard = GetActiveWizard();
        var wizEquipmentBehavior = wizard.EquipmentBehavior;

        var item = wizEquipmentBehavior.GetItemInSlot(EquipmentSlotType.Mount);
        if (item == null) {
            // We don't have a mount equipped.
            return;
        }

        _cachedMountId = item.m_globalID;
        var slot = wizEquipmentBehavior.GetSlotOfItem(_cachedMountId);

        if (!wizard.EquipmentToInventoryTransfer(_cachedMountId, out var removedEffects)) {
            // If this fails, there is perhaps desync between the server and the client.
            // Send a message to the client to assure them that the server does not have the item equipped.
            SendUnequipItem("Mount", slot, _cachedMountId);

            Logger.Warning("Mount {ItemId} of {Wizard} could not be put away for combat.", Logger.Args(_cachedMountId, wizard.PlayerNameBehavior.GetWizardName()));
            return;
        }

        SendRemoveEffects(removedEffects);
        BroadcastUnequipItem(slot);
        SyncPetForMount();
    }

    private void BroadcastEquipItem(WizClientObjectItem item) {
        // Serialize item and broadcast equip action to other players.
        var pubItem = ItemHelper.GetPublicItem(item);

        if (!_itemSerializer.Serialize(pubItem, PropertyFlags.Prop_Transmit, out var data)) {
            Logger.Error("Item {ItemId} could not be serialized, so other players do not see it equipped.", Logger.Args(item.m_globalID));

            return;
        }
        ZoneBroadcast(new GAME_5_PROTOCOL.MSG_EQUIPMENTBEHAVIOR_PUBLICEQUIPITEM() {
            GlobalID = GetActiveGameObject().m_globalID,
            SerializedInfo = data
        }, false);
    }

    private void SendUnequipItem(ByteString slotName, byte slot, ulong itemId) {
        SendToSocket(new GAME_5_PROTOCOL.MSG_EQUIPITEM() {
            ItemID = itemId,
            SlotName = slotName,
            IsEquip = 0
        });

        BroadcastUnequipItem(slot);
    }

    private void BroadcastUnequipItem(byte slot) {
        ZoneBroadcast(new GAME_5_PROTOCOL.MSG_EQUIPMENTBEHAVIOR_PUBLICUNEQUIPITEM() {
            GlobalID = GetActiveGameObject().m_globalID,
            IndexToRemove = slot
        }, false);
    }

    private void SendAddEffects(List<GameEffectBase> effects) {
        if (effects is null || effects.Count == 0) {
            return;
        }

        // This may fail since it is accessed immediately after attach. This means the CharacterService
        // hasn't had enough time to set its Wizard reference yet.
        var wizardObj = GetActiveGameObject();
        if (wizardObj is null) {
            wizardObj = GetActiveWizard()?.GetInitializedGameObject();

            if (wizardObj is null) {
                Logger.Warning("Session {SessionId} has no character in the zone yet, so its equipment effects are not sent.",
                    Logger.Args(SessionActor.SessionID));
                return;
            }
        }

        var charObjId = wizardObj.m_globalID;

        foreach (var effect in effects) {
            var flags = PropertyFlags.Prop_Transmit | PropertyFlags.Prop_AuthorityTransmit;
            if (!_effectSerializer.Serialize(effect, flags, out var effectSerializedData)) {
                Logger.Error("Effect {Effect} could not be serialized, so the client does not get it.", Logger.Args(effect.m_effectNameID));

                continue;
            }

            SendToSocket(new GAME_5_PROTOCOL.MSG_ADDEFFECT() {
                GameObjectID = charObjId,
                EffectData = effectSerializedData
            });
        }
    }

    private void SendRemoveEffects(List<GameEffectBase> effects) {
        var charObjId = GetActiveGameObject().m_globalID;

        foreach (var effect in effects) {
            SendToSocket(new GAME_5_PROTOCOL.MSG_REMOVEEFFECT() {
                GameObjectID = charObjId,
                EffectNameID = effect.m_effectNameID,
                InternalID = effect.m_internalID,
            });
        }
    }

    private void SetNoAggroGrace() {
        var wizard = GetActiveWizard();
        var charObj = GetActiveGameObject();
        if (wizard is null || charObj is null) {
            return;
        }

        var charObjId = charObj.m_globalID;
        var effectInternalId = wizard.NextEffectInternalId();

        var epoch = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var endTime = epoch + NO_AGGRO_EFFECT_DURATION_IN_SECONDS;

        var effect = new NamedEffect {
            m_effectNameID = NO_AGGRO_EFFECT_STRINGID,
            m_internalID = effectInternalId,
            m_endTime = (uint) endTime,
            m_overrideName = "NoAggro"
        };

        wizard.GameEffects.Add(effect);
        wizard.IsInCombatGrace = true;

        if (!_effectSerializer.Serialize(effect, PropertyFlags.Prop_Transmit, out var effectSerializedData)) {
            Logger.Error("Effect {Effect} could not be serialized, so the client does not get it.", Logger.Args(effect.m_effectNameID));

            return;
        }

        SendToSocket(new GAME_5_PROTOCOL.MSG_ADDEFFECT() {
            GameObjectID = charObjId,
            EffectData = effectSerializedData
        });
    }

    private void RemoveNoAggroEffect() {
        Timers.Cancel("NoAggroGraceOver");

        var wizard = GetActiveWizard();
        if (wizard is null) {
            return;
        }

        wizard.IsInCombatGrace = false;

        var charObj = GetActiveGameObject();
        if (charObj is null) {
            return;
        }

        var effect = wizard.GameEffects.Find(e => e.m_effectNameID == NO_AGGRO_EFFECT_STRINGID);
        if (effect is null) {
            return;
        }

        wizard.GameEffects.Remove(effect);

        SendToSocket(new GAME_5_PROTOCOL.MSG_REMOVEEFFECT() {
            GameObjectID = charObj.m_globalID,
            EffectNameID = effect.m_effectNameID,
            InternalID = effect.m_internalID,
        });
    }

}
