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
 * ABSTRACT PROCESS MANAGEMENT SYSTEM
 * ========================================================================
 * 
 * PURPOSE:
 * Provides a base implementation for managing game processes with automatic 
 * lifecycle management and activity tracking mechanisms.
 * 
 * USAGE EXAMPLE:
 * Inherit from Process and implement specific process behaviors in derived classes.
 * Override message handlers and process-specific logic as needed.
 * 
 * NOTE:
 * Uses Akka.NET actor system for process management.
 * Implements automatic process termination after 10 minutes of inactivity.
 * 
 * TODO:
 * 
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 3/18/2025
 */

using System;
using System.Collections.Generic;
using Akka.Actor;
using Imcodec.MessageLayer.Generated;
using Imlight.Common;
using Imlight.CoreLib.Shared.Networking;
using Imlight.CoreLib.Shared.Packets;

namespace Imlight.CoreLib.Game.Processes;

/// <summary>
/// Abstract base class for managing game processes with automated lifecycle and activity tracking.
/// </summary>
internal abstract class Process : ReceiveProtocolDispatcher, IWithTimers {

    private const string ACTIVITY_CHECK_LOCK = "activity-check";
    private const uint ACTIVITY_CHECK_INTERVAL_IN_SECONDS = 600; // 10 Minutes

    public ITimerScheduler Timers { get; set; }

    protected readonly string ProcessName;
    protected readonly uint ProcessId;
    protected List<IActorRef> Participants { get; set; } = [];
    protected bool HadActivity;

    // ctor
    protected Process(string processName, uint processId, params IActorRef[] participants) {
        this.ProcessName = processName;
        this.ProcessId = processId;
        this.HadActivity = false;
        this.Participants.AddRange(participants);

        // Start a periodic timer to check for activity.
        var timespan = TimeSpan.FromSeconds(ACTIVITY_CHECK_INTERVAL_IN_SECONDS);
        var msg = new PROCESS_107_PROTOCOL.MSG_PROCESS_ACTIVITY_CHECK();
        Timers.StartPeriodicTimer(ACTIVITY_CHECK_LOCK, msg, timespan);
    }

    [MessageHandler(typeof(PROCESS_107_PROTOCOL.MSG_PROCESS_ACTIVITY_CHECK))]
    private void ReceiveProcessLifeCycle() {
        if (!HadActivity) {
            KillProcess();

            Logger.Debug("Process {0} killed after {1} seconds of inactivity.",
                Logger.Args(ProcessName, ACTIVITY_CHECK_INTERVAL_IN_SECONDS));

            return;
        }

        HadActivity = false;
    }

    [MessageHandler(typeof(GAME_5_PROTOCOL.MSG_CLIENT_PROCESS_TERMINATED))]
    internal void ReceiveClientKilledProcess(GAME_5_PROTOCOL.MSG_CLIENT_PROCESS_TERMINATED message) {
        if (message.JobID == ProcessId) {
            Logger.Debug("Process {0} killed by client.", Logger.Args(ProcessName));
            
            KillProcess();
        }
    }

    /// <summary>
    /// Ends the process, telling its supervisor, its participants and <paramref name="requester"/> (by default the
    /// sender of the message being handled: a timer's has none, so it names the player it ends the process for).
    /// </summary>
    protected void KillProcess(IActorRef requester = null) {
        // Inform the supervisor that the process has been killed.
        var supervisor = Context.Parent;
        var killedMsg = new PROCESS_107_PROTOCOL.MSG_PROCESS_KILLED {
            ProcessId = ProcessId
        };
        supervisor.Tell(killedMsg);

        // Inform the participants that the process has been killed.
        (requester ?? Sender).Tell(killedMsg);
        foreach (var participant in Participants) {
            participant.Tell(killedMsg);
        }

        Timers.Cancel(ACTIVITY_CHECK_LOCK);
        Context.Stop(Self);
    }

}