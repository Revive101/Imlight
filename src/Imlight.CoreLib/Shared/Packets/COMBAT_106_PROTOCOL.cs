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
using Akka.Actor;
using Imcodec.Math;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.CoreLib.Game.Combat;
using Imlight.CoreLib.Game.Zone.Components;
using Imlight.CoreLib.Shared.Behaviors;
using Imlight.CoreLib.Shared.Networking;

namespace Imlight.CoreLib.Shared.Packets; 

public sealed class COMBAT_106_PROTOCOL : IServerProtocol {

    public byte ServiceID => 106;
    public string ProtocolType => "Wizard dueling messages";
    public int ProtocolVersion => 1;
    public string ProtocolDescription => "Internal messages for dueling.";

    public sealed class MSG_STARTDUEL : IServerMessage {

        public byte MessageOrder => 1;
        public byte ServiceID => 106;

        public Dictionary<IActorRef, CoreObject> Participants;
        public IActorRef SigilActor;
        public ulong SigilId;
        public Vector3 SigilLocation;
        public Vector3 SigilOrientation;
        public CombatSigilTemplate SigilTemplate;

    }

    public sealed class MSG_ENDDUEL : IServerMessage {

        public byte MessageOrder => 2;
        public byte ServiceID => 106;

        public Dictionary<IActorRef, CoreObject> Participants;

    }

    public sealed class MSG_DUELDETAILS : IServerMessage {

        public byte MessageOrder => 3;
        public byte ServiceID => 106;

        public IActorRef DuelActor;
        public Duel Duel;
        public byte CreatureCount;
        public byte PlayerCount;

    }

    public sealed class MSG_ADDPARTICIPANT : IServerMessage {

        public byte MessageOrder => 4;
        public byte ServiceID => 106;

        public IActorRef Participant;
        public CoreObject ParticipantObject;

    }

    public sealed class MSG_COMBATDEATH : IServerMessage {

        public byte MessageOrder => 5;
        public byte ServiceID => 106;

        // The creature leaves the duel alive (the players fled or lost, or the sigil had no slot for it):
        // it is removed without dying, and its spawn point puts it out again.
        public bool Survived;

    }

    public sealed class MSG_NEWROUND : IServerMessage {

        public byte MessageOrder => 8;
        public byte ServiceID => 106;

        public int Round;

    }

    internal sealed class MSG_ACTORADDEDTODUEL : IServerMessage {

        public byte MessageOrder => 9;
        public byte ServiceID => 106;

        public IActorRef DuelActor;
        public CombatDuelComponent Duel;
        public CombatDuelSubCircle SubCircle;
        public Vector3 SlotPosition;
        public float SlotOrientation;

    }

    public sealed class MSG_ACTORCOMBATMOVE : IServerMessage {

        public byte MessageOrder => 10;
        public byte ServiceID => 106;

        public IActorRef Actor;
        public byte MoveType;
        public byte SpellSelection;
        public uint SpellTarget;
        // The client's target as sent: for an enchantment card, the hand index of the card it enchants.
        public uint RawSpellTarget;
        public int TimeLeft;

    }

    public sealed class MSG_PLANNINGPHASEOVER : IServerMessage {

        public byte MessageOrder => 11;
        public byte ServiceID => 106;

    }

    public sealed class MSG_ROUNDRESOLUTION : IServerMessage {

        public byte MessageOrder => 12;
        public byte ServiceID => 106;

    }

    public sealed class MSG_QUERYCREATURESTATS : IServerMessage {

        public byte MessageOrder => 13;
        public byte ServiceID => 106;

    }

    public sealed class MSG_CREATURESTATS : IServerMessage {

        public byte MessageOrder => 14;
        public byte ServiceID => 106;

        public ServerWizGameStats GameStats;
        public float CombatIntelligence;
        public float CombatSelfishFactor;
        public float CombatAggressionFactor;
        public int CombatLevel;
        public MagicSchool MagicSchool;
        public List<SpellData> SpellList;
        public bool IsBoss;

    }

    public sealed class MSG_COMBATDEFEAT : IServerMessage {

        public byte MessageOrder => 15;
        public byte ServiceID => 106;

        /// <summary>
        /// The player left the duel by quitting the game: they log out where they are, not sent to the world hub,
        /// whose zone change would cut the logout short.
        /// </summary>
        public bool LoggingOut;

    }

    public sealed class MSG_COMBATWIN : IServerMessage {

        public byte MessageOrder => 16;
        public byte ServiceID => 106;

        public int UsedPips;
        public string[][] AdjectivesPerDefeatedMob;
        public ulong[] MobTemplateIds;

        /// <summary>
        /// Monstrology Animus this player extracted (by creature template) and the XP for it.
        /// </summary>
        public Dictionary<uint, int> ExtractedAnimus;
        public int MonstrologyXp;

        /// <summary>
        /// The creatures were a Monstrodome's echoes: the win pays their gold only.
        /// </summary>
        public bool EchoDuel;

        /// <summary>
        /// Character IDs of every player who fought in the duel, the winner included.
        /// </summary>
        public ulong[] AllyCharIds;

    }

    public sealed class MSG_COMBATEFFECT : IServerMessage {
        
        public byte MessageOrder => 17;
        public byte ServiceID => 106;

        public CombatDuelSubCircle Caster;
        public CombatDuelSubCircle[] Targets;
        public SpellEffect Effect;
        
    }

    public sealed class MSG_PLANNINGPHASEBEGIN : IServerMessage {
        
        public byte MessageOrder => 18;
        public byte ServiceID => 106;
        
    }

    public sealed class MSG_NOAGGROGRACEOVER : IServerMessage {
        
        public byte MessageOrder => 19;
        public byte ServiceID => 106;
        
    }

    public sealed class MSG_ACTORCOMBATDRAW : IServerMessage {

        public byte MessageOrder => 20;
        public byte ServiceID => 106;

        public IActorRef Actor;

    }

    internal sealed class MSG_CHEATINSTAWIN : IServerMessage {

        public byte MessageOrder => 21;
        public byte ServiceID => 106;

    }

    internal sealed class MSG_CHEATTOGGLECINEMATICS : IServerMessage {

        public byte MessageOrder => 22;
        public byte ServiceID => 106;

    }

    internal sealed class MSG_CHEATINSTANTCINEMATICS : IServerMessage {

        public byte MessageOrder => 23;
        public byte ServiceID => 106;

        public bool Enabled;

    }

    internal sealed class MSG_CHEATTOGGLENOFIZZLE : IServerMessage {

        public byte MessageOrder => 24;
        public byte ServiceID => 106;

    }

    internal sealed class MSG_CHEATNOFIZZLE : IServerMessage {

        public byte MessageOrder => 25;
        public byte ServiceID => 106;

        public bool Enabled;
        public IActorRef Actor;

    }

    /// <summary>
    /// Sent to each participant session when a PvP duel is over. Unlike a PvE win it grants no experience or loot.
    /// </summary>
    public sealed class MSG_PVPDUELENDED : IServerMessage {

        public byte MessageOrder => 26;
        public byte ServiceID => 106;

        public ulong MatchId;
        public int WinningTeam;
        public bool Forfeited;

    }

    /// <summary>
    /// Sent by a session to the duel of a PvP match when its client reports that it finished the victory scene.
    /// </summary>
    public sealed class MSG_PVPVICTORYSEEN : IServerMessage {

        public byte MessageOrder => 27;
        public byte ServiceID => 106;

        public IActorRef Actor;

    }

    /// <summary>
    /// A timer message of a PvP duel: the clients had enough time for the victory scene, end the duel.
    /// </summary>
    public sealed class MSG_PVPENDGRACEOVER : IServerMessage {

        public byte MessageOrder => 28;
        public byte ServiceID => 106;

    }

    internal sealed class MSG_ACTORSETARCHMASTERYSCHOOL : IServerMessage {

        public byte MessageOrder => 29;
        public byte ServiceID => 106;

        public IActorRef Actor;
        public uint School;

    }

    /// <summary>
    /// A player asks to dismiss their summoned minion (the client's MSG_DISMISS_SUMMON, with a sub-circle).
    /// </summary>
    internal sealed class MSG_ACTORDISMISSSUMMON : IServerMessage {

        public byte MessageOrder => 30;
        public byte ServiceID => 106;

        public IActorRef Actor;
        public uint SubCircle;

    }

}
