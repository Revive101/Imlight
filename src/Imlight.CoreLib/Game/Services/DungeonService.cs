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
 * DUNGEON SERVICE
 * ========================================================================
 *
 * PURPOSE:
 * Runs a player's dungeon the way the client's help describes it: "Logging out, leaving through the
 * Dungeon entrance, or going to another Dungeon will reset the Dungeon you started. Leaving any other way gives
 * you 30 minutes to return before it resets." Leaving another way shows the client's Dungeon Recall button
 * (MSG_SETRESUMEINSTANCE), which brings the player back to where they left (MSG_RESUMEINSTANCETELEPORTPLAYER).
 *
 * USAGE EXAMPLE:
 * A dungeon sigil starts a run (MSG_DUNGEONENTERING from ZoneService); every attach after it decides whether the
 * player is still in the dungeon.
 *
 * NOTE:
 * - The run lives in DungeonRuns, by character: the client opens a new session for every zone it enters, so a
 *   session ending is a zone change, not a logout (that is MSG_CLIENT_DISCONNECT). A session that ends without one
 *   and is not followed by another within a minute was a dropped connection: the next login counts as the logout.
 * - A gauntlet (its first room's encounter group is "Gauntlet") resets however the player leaves it, as the
 *   client's help says, so it has no Dungeon Recall.
 * - The dungeon is the sigil's zone and every instance zone reached from it without going through a public zone.
 *   Its zones stay loaded while the run lasts (DungeonRuns), so the dungeon does not reset room by room.
 * - A reset drops the dungeon's zones that stand empty and removes its unfinished quests (QuestService), so the
 *   next entry builds it fresh and grants them again. Logging out inside also moves the saved position back to
 *   the sigil, as the dungeon is gone.
 * - The client's ExpireTime is taken to be a Unix time, as the server time the client gets at attach is.
 *
 * TODO:
 * - MSG_COMPLETEINSTANCE2 (the client's "dungeon completed") is not sent: nothing says when it should be.
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imcodec.ObjectProperty.TypeCache;
using Imlight.Common;
using Imlight.CoreLib.Game.Housing.Houses;
using Imlight.CoreLib.Game.World;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;
using Imlight.CoreLib.Shared.Resources;
using Imlight.CoreLib.WizardData.Collections;
using Imlight.CoreLib.WizardData.Models.Player;
using System;
using System.Collections.Generic;
using System.Linq;

namespace Imlight.CoreLib.Game.Services;

internal class DungeonService(SessionActor sessionActor) : MessageService(sessionActor) {

    private const string RECALL_TIMER = "dungeon-recall";
    // The client's help: 30 minutes. The client takes its Dungeon Recall button away about 8 seconds before the
    // ExpireTime it is told, so the dungeon resets that much earlier, with the button.
    private static readonly TimeSpan s_recallWindow
        = TimeSpan.FromMinutes(Math.Max(1, ConfigurationManager.GetValue("Game Server.DungeonRecallMinutes", 30)));
    private static readonly TimeSpan s_recallResetLead
        = TimeSpan.FromSeconds(Math.Max(0, ConfigurationManager.GetValue("Game Server.DungeonRecallResetLeadSeconds", 8)));
    private static readonly TimeSpan s_reconnectGrace = TimeSpan.FromMinutes(1);  // a zone change takes seconds
    private static readonly TimeSpan s_zoneQueryTimeout = TimeSpan.FromSeconds(2);

    private bool _loggedOut;

    protected static Props Props(SessionActor parentActor)
        => Akka.Actor.Props.Create(() => new DungeonService(parentActor));

    private DungeonRun Run => DungeonRuns.Get(GetActiveWizard()?.CharId ?? 0);

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_DUNGEONENTERING))]
    private void ReceiveDungeonEntering(SERVICE_101_PROTOCOL.MSG_DUNGEONENTERING message) {
        var wizard = GetActiveWizard();

        // Back by the sigil while the run waits for them: it goes on where it was (ZoneService keeps its zones).
        if (DungeonRuns.CanResume(wizard.CharId, message.DestinationZone)) {
            CloseRecall(Run);
            Logger.Information("Character {CharId} entered their waiting dungeon run in {Zone} again by its sigil.",
                Logger.Args(wizard.CharId, message.DestinationZone));

            return;
        }

        // Going to another dungeon resets the one started before; so does entering by the sigil once it is over.
        if (Run is { } old) {
            Reset(old, "they entered a dungeon again");
        }

        var run = new DungeonRun(wizard.CharId, message.OwnerCharId, message.ReturnZone, wizard.ZoneDisplayName ?? "",
            message.ReturnLocation);
        DungeonRuns.Start(run);
        Hold(run, message.DestinationZone);

        Logger.Information("Character {CharId} started a dungeon run in {Zone} (instance owner {OwnerId}), entered from {ReturnZone}.",
            Logger.Args(wizard.CharId, message.DestinationZone, message.OwnerCharId, message.ReturnZone));
    }

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_ATTACHCOMPLETE))]
    private void ReceivePostAttach(SERVICE_101_PROTOCOL.MSG_ATTACHCOMPLETE message) {
        var run = Run ?? AdoptRun();
        if (run is null) {
            return;
        }

        var wizard = GetActiveWizard();
        var zone = wizard.Zone;

        // The connection dropped inside and the player is back later: that was a logout.
        if (run.SessionEnded is { } ended && DateTimeOffset.UtcNow - ended > s_reconnectGrace) {
            var wasInside = run.Zones.Contains(zone);
            Reset(run, "they lost their connection and came back later");
            if (wasInside) {
                Teleport(run.ReturnZone, doTeleportEffects: false, destinationLocation: ReturnSpot(run));
            }

            return;
        }

        run.SessionEnded = null;
        var inside = run.Zones.Contains(zone)
                  || (run.Inside && run.Zones.Contains(wizard.PreviousZone ?? "") && !HouseZoneIndex.IsHouseZone(zone)
                      && QueryZone() is { IsInstance: true });
        if (inside) {
            // A sigil also leads to rooms that are no dungeon (a quest's own room): a dungeon's zone lists its
            // dungeon quests (m_encounterNames). Such a room has no run, so no warning on its way out and no
            // Dungeon Recall.
            if (run.IsGauntlet is null) {
                var data = QueryZoneData();
                if (data is not null && data.m_encounterNames is not { Count: > 0 } && run.Zones.Count <= 1) {
                    Reset(run, "its zone is no dungeon (it lists no dungeon quests)");

                    return;
                }

                run.IsGauntlet = data?.m_encounterGroup.ToString().Contains("Gauntlet", StringComparison.OrdinalIgnoreCase) == true;
            }

            Hold(run, zone);
            run.Inside = true;
            NoteWhere(run, wizard);
            if (run.RecallOpen) {
                CloseRecall(run);
                Logger.Debug("Character {CharId} returned to their dungeon in {Zone}.", Logger.Args(wizard.CharId, zone));
            }

            return;
        }

        if (run.Inside) {
            run.Inside = false;
            if (run.IsGauntlet == true) {
                Reset(run, "they left a gauntlet");
            }
            else if (run.Finished) {
                Reset(run, "they finished it and left");
            }
            else if (string.Equals(zone, run.ReturnZone, StringComparison.OrdinalIgnoreCase)) {
                Reset(run, "they left through its entrance");
            }
            else {
                OpenRecall(run, wizard);
            }

            return;
        }

        // Away while the dungeon waits: this session counts down what is left of the time to return.
        if (run.RecallOpen) {
            var left = ResetTime(run) - DateTimeOffset.UtcNow;
            if (left <= TimeSpan.Zero) {
                Reset(run, "the time to return passed");
            }
            else {
                // The client forgets the Dungeon Recall button at each zone change.
                SendRecall(run, wizard);
                Timers.StartSingleTimer(RECALL_TIMER, new SERVICE_101_PROTOCOL.MSG_DUNGEONRECALLEXPIRED(), left);
            }
        }
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_CLIENTMOVE))]
    private void ReceiveClientMove(GAME_5_PROTOCOL.MSG_CLIENTMOVE message) {
        if (Run is { Inside: true } run) {
            NoteWhere(run, GetActiveWizard());
        }
    }

    [MessageHandler(typeof(WIZARD2_53_PROTOCOL.MSG_RESUMEINSTANCETELEPORTPLAYER))]
    private void ReceiveResumeInstance(WIZARD2_53_PROTOCOL.MSG_RESUMEINSTANCETELEPORTPLAYER message) {
        var run = Run;
        if (run is not { RecallOpen: true } || string.IsNullOrEmpty(run.LastZone)) {
            Logger.Debug("Character {CharId} asked to return to a dungeon, but there is none to return to.",
                Logger.Args(GetActiveWizard()?.CharId));
            SendToSocket(new WIZARD2_53_PROTOCOL.MSG_CLEARRESUMEINSTANCE());

            return;
        }

        Logger.Debug("Character {CharId} returns to their dungeon in {Zone} by Dungeon Recall.",
            Logger.Args(run.CharId, run.LastZone));
        Teleport(run.LastZone, doTeleportEffects: true, makePrivate: true, ownerCharId: run.OwnerCharId,
            destinationLocation: run.LastLocation ?? "");
    }

    [MessageHandler(typeof(SERVICE_101_PROTOCOL.MSG_DUNGEONRECALLEXPIRED))]
    private void ReceiveRecallExpired(SERVICE_101_PROTOCOL.MSG_DUNGEONRECALLEXPIRED message) {
        if (Run is { RecallOpen: true } run && ResetTime(run) <= DateTimeOffset.UtcNow) {
            Reset(run, "the time to return passed");
        }
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT))]
    private void ReceiveClientDisconnect(GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT message) {
        var run = Run;
        if (_loggedOut || run is null) {
            return;
        }

        _loggedOut = true;

        // The dungeon resets, so the next login starts at its sigil, not in a fresh copy of the room.
        if (run.Inside) {
            ReturnToSigil(run, GetActiveWizard());
        }

        Reset(run, "they logged out", sessionEnding: true);
    }

    protected override void OnPreDispose() {
        // Most sessions end because the player went to another zone; one that ends with no next one is a dropped
        // connection, which the next login finds out (ReceivePostAttach).
        if (!_loggedOut && Run is { } run) {
            run.SessionEnded = DateTimeOffset.UtcNow;
        }

        base.OnPreDispose();
    }

    /// <summary>
    /// A run for a player found in a dungeon without one (the server restarted while they were inside): without it the
    /// dungeon's rooms drop as the player leaves them, and its quest with them. Its way out is the dungeon's exit door.
    /// </summary>
    private DungeonRun AdoptRun() {
        var wizard = GetActiveWizard();
        var progress = wizard is null ? null : QueryZone();
        if (progress is not { IsInstance: true } || DungeonQuestIndex.GetQuestsForZones(progress.Zones).Count == 0) {
            return null;
        }

        var zones = progress.Zones.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var folder = wizard.Zone.Contains('/') ? wizard.Zone[..wizard.Zone.LastIndexOf('/')] : wizard.Zone;
        var exit = TeleportsOf(zones)
            .FirstOrDefault(t => !string.IsNullOrEmpty(t.m_destinationZone)
                              && !zones.Contains(t.m_destinationZone)
                              && !t.m_destinationZone.StartsWith(folder, StringComparison.OrdinalIgnoreCase));
        if (exit is null) {
            return null;
        }

        var run = new DungeonRun(wizard.CharId, wizard.CharId, exit.m_destinationZone, "", exit.m_destinationLoc ?? "");
        foreach (var zone in zones) {
            Hold(run, zone);
        }

        DungeonRuns.Start(run);
        Logger.Information("Character {CharId} was in dungeon {Zone} with no run (after a restart?): started one, leading out to {ReturnZone}.",
            Logger.Args(wizard.CharId, wizard.Zone, run.ReturnZone));

        return run;
    }

    /// <summary>
    /// Where a reset dungeon puts the player back: where its exit door leads, a spot made for arriving; else where they stood on the sigil, which can leave
    /// them caught in the sigil's own geometry.
    /// </summary>
    private static string ReturnSpot(DungeonRun run) {
        var exit = TeleportsOf(run.Zones)
            .FirstOrDefault(t => !string.IsNullOrEmpty(t.m_destinationLoc)
                              && string.Equals(t.m_destinationZone, run.ReturnZone, StringComparison.OrdinalIgnoreCase));

        return exit?.m_destinationLoc ?? run.ReturnLocation ?? "";
    }

    /// <summary>The doors of the zones, as the zone data lists them.</summary>
    private static IEnumerable<ResTeleport> TeleportsOf(IEnumerable<string> zones)
        => zones
            .Select(ZoneDataCollection.GetZoneData)
            .SelectMany(zone => zone?.Teleports ?? [])
            .Select(t => t?.Teleport)
            .Where(t => t is not null);

    private static void ReturnToSigil(DungeonRun run, Wizard wizard) {
        if (wizard is null || string.IsNullOrEmpty(run.ReturnZone)) {
            return;
        }

        wizard.SetZone(run.ReturnZone, run.ReturnZoneDisplayName);

        var location = Util.GetVectorFromCompactString(ReturnSpot(run));
        if (location.X != 0 || location.Y != 0 || location.Z != 0) {
            wizard.SetPersistentLocation(new Imcodec.Math.Vector3(location.X, location.Y, location.Z));
            wizard.SetPersistentOrientation(location.W);
        }
    }

    private void OpenRecall(DungeonRun run, Wizard wizard) {
        // On a whole second, as the client's ExpireTime is: the button goes and the dungeon resets together.
        run.RecallExpires = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.Add(s_recallWindow).ToUnixTimeSeconds());
        SendRecall(run, wizard);
        Timers.StartSingleTimer(RECALL_TIMER, new SERVICE_101_PROTOCOL.MSG_DUNGEONRECALLEXPIRED(),
            ResetTime(run) - DateTimeOffset.UtcNow);

        Logger.Information("Character {CharId} left their dungeon for {Zone}: it waits until {Expires} (Dungeon Recall to {LastZone}).",
            Logger.Args(wizard.CharId, wizard.Zone, run.RecallExpires.Value.ToLocalTime().ToString("HH:mm:ss"), run.LastZone));
    }

    /// <summary>When the waiting dungeon resets: its ExpireTime, less the client's early removal of the button.</summary>
    private static DateTimeOffset ResetTime(DungeonRun run)
        => run.RecallExpires.Value - s_recallResetLead;

    private void SendRecall(DungeonRun run, Wizard wizard)
        => SendToSocket(new WIZARD2_53_PROTOCOL.MSG_SETRESUMEINSTANCE {
            CharacterGID = wizard.CharId,
            ClusterGID = run.ClusterId,
            ZoneDisplayNameID = run.LastZoneDisplayName ?? "",
            ExpireTime = (uint) run.RecallExpires.Value.ToUnixTimeSeconds(),
            Source = 0,
            StartingZoneName = run.LastZone ?? "",
            StartingZoneLocation = run.LastLocation ?? "",
            ClusterTemplate = "",
        });

    private void CloseRecall(DungeonRun run, bool tellClient = true) {
        Timers.Cancel(RECALL_TIMER);
        run.RecallExpires = null;
        if (tellClient) {
            SendToSocket(new WIZARD2_53_PROTOCOL.MSG_CLEARRESUMEINSTANCE());
        }
    }

    private void Reset(DungeonRun run, string reason, bool sessionEnding = false) {
        if (run.RecallOpen) {
            CloseRecall(run, tellClient: !sessionEnding);
        }

        DungeonRuns.End(run);
        SessionActor.ServerRef?.Tell(new ZONE_102_PROTOCOL.MSG_RELEASEDUNGEONZONES {
            OwnerCharId = run.OwnerCharId,
            ZoneNames = [.. run.Zones],
        });

        // A session that is closing removes the quests on the next login, which does not find the player in the dungeon.
        if (!sessionEnding) {
            TellOtherServices(new SERVICE_101_PROTOCOL.MSG_DUNGEONRESET());
        }

        Logger.Information("Reset the dungeon run of character {CharId} ({Zones}): {Reason}.",
            Logger.Args(run.CharId, string.Join(", ", run.Zones), reason));
    }

    private static void Hold(DungeonRun run, string zone) {
        if (!string.IsNullOrEmpty(zone) && run.Zones.Add(zone)) {
            DungeonRuns.Hold(run.OwnerCharId, zone);
            DungeonRuns.SetRunZones(run.CharId, run.Zones);
        }
    }

    private static void NoteWhere(DungeonRun run, Wizard wizard) {
        if (wizard is null) {
            return;
        }

        run.LastZone = wizard.Zone;
        run.LastZoneDisplayName = wizard.ZoneDisplayName;
        run.LastLocation = Util.GetCompactStringFromVector(wizard.Location, wizard.Orientation);
    }

    private WizZoneData QueryZoneData()
        => AskZone<ZONE_102_PROTOCOL.MSG_QUERYZONEDATARSP>(new ZONE_102_PROTOCOL.MSG_QUERYZONEDATA(),
            "for its data, so the dungeon run is taken for a dungeon, not a gauntlet")?.ZoneData;

    private ZONE_102_PROTOCOL.MSG_QUERYINSTANCEQUESTSRSP QueryZone()
        => AskZone<ZONE_102_PROTOCOL.MSG_QUERYINSTANCEQUESTSRSP>(new ZONE_102_PROTOCOL.MSG_QUERYINSTANCEQUESTS(),
            "whether it is an instance, so the dungeon run counts it as outside");

    /// <summary>
    /// Asks the player's zone, or null when there is none or it does not answer (logged: "The zone could not be asked
    /// {what}").
    /// </summary>
    private TResponse AskZone<TResponse>(object question, string what) where TResponse : class {
        var zoneActor = SessionActor.GetZoneActor();
        if (zoneActor is null) {
            return null;
        }

        try {
            return zoneActor.Ask<TResponse>(question, s_zoneQueryTimeout).Result;
        }
        catch (Exception ex) {
            Logger.Warning("The zone could not be asked " + what + ". {Exception}", Logger.Args(ex));

            return null;
        }
    }

}
