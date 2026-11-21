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
 * SOCKET LISTENER
 * ========================================================================
 *
 * PURPOSE:
 * Manages socket-level packet receiving, frame reassembly and decoding, and
 * rate-limiting for network sessions using a token bucket algorithm.
 *
 * USAGE EXAMPLE:
 * // Socket listener is typically created by SessionActor
 * // Handles network packet reception and processing
 *
 * NOTE:
 * - Implements token bucket rate limiting
 * - One socket read can hold several frames or part of one; MessageStreamDecoder keeps the tail
 *
 * TODO:
 * - Hardcoded suppressed packets list, consider making it configurable
 *
 * Created by: Jooty
 * Version: KALI 1.0
 * Last Updated: 10/25/2026
 */

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using Akka.Actor;
using Imcodec.MessageLayer;
using Imcodec.MessageLayer.Generated;
using Imlight.Common;
using Imlight.CoreLib.Shared.Packets;

namespace Imlight.CoreLib.Shared.Networking;

internal sealed class SocketListener : ReceiveActor, IDisposable {

    private const int MaxPendingBytes = 64 * 1024;
    private const int MaxFramesPerRead = 1024;
    private const int HexPreviewBytes = 8;

    private const int DefaultTokenBucketMax = 1000;
    private const int DefaultTokenBucketPerSecond = 200;
    private const byte DefaultTokenBucketFailedAcquisitionLimit = 5;
    private const int DefaultRequirementBucketMax = 20000;
    private const int DefaultRequirementBucketPerSecond = 5000;

    private readonly int _bufferSize = ConfigurationManager.Settings["Advanced.SessionActorBufferSize"].AsInt();
    private readonly bool _closeOnSocketException = ConfigurationManager.Settings["Advanced.SessionActorCloseOnException"].AsBool();
    private readonly int _tokenBucketMax = ConfigurationManager.GetValue("Advanced.SessionTokenBucketMax", DefaultTokenBucketMax);
    private readonly int _tokenBucketPerSecond = ConfigurationManager.GetValue("Advanced.SessionTokenBucketPerSecond", DefaultTokenBucketPerSecond);
    private readonly byte _tokenBucketFailedAcquisitionLimit = ConfigurationManager.GetValue("Advanced.SessionTokenBucketFailedAcquisitionLimit", DefaultTokenBucketFailedAcquisitionLimit);
    private readonly IActorRef _sessionActorRef;
    private readonly Socket _socket;
    private readonly ushort _sessionid;
    private readonly TokenBucket _tokenBucket;
    private readonly TokenBucket _requirementBucket = new(
        ConfigurationManager.GetValue("Advanced.SessionRequirementBucketMax", DefaultRequirementBucketMax),
        ConfigurationManager.GetValue("Advanced.SessionRequirementBucketPerSecond", DefaultRequirementBucketPerSecond));
    private readonly Dictionary<string, int> _droppedMessages = [];
    private readonly MessageStreamDecoder _decoder;
    private readonly List<Type> _suppressedPackets = [
            typeof(GAME_5_PROTOCOL.MSG_CLIENTMOVE),
            typeof(GAME_5_PROTOCOL.MSG_CLIENTMOVESTATE),
            typeof(GAME_5_PROTOCOL.MSG_SERVERMOVE),
            typeof(GAME_5_PROTOCOL.MSG_NEWOBJECT),
            typeof(GAME_5_PROTOCOL.MSG_REMOVEOBJECT),
            typeof(GAME_5_PROTOCOL.MSG_MOVESTATE),
            typeof(LOGIN_7_PROTOCOL.MSG_LOGIN_NOT_AFK),
            typeof(ControlMessageProtocol.KeepAlive),
            typeof(ControlMessageProtocol.KeepAliveResponse)
        ];
    private bool _isDisposed;

    private sealed class SocketReadCompleted {
        public byte[] Buffer;
        public int ByteCount;
    }

    private sealed class SocketReadFailed {
        public Exception Error;
    }

    // ctor
    public SocketListener(IActorRef sessionActor, Socket socket, ushort sessionid) {
        this._sessionActorRef = sessionActor;
        this._socket = socket;
        this._sessionid = sessionid;
        this._tokenBucket = new TokenBucket(_tokenBucketMax, _tokenBucketPerSecond);
        this._decoder = new MessageStreamDecoder(OnDecodeFailure);

        Receive<string>(x => x == "Close", x => Dispose());
        Receive<SocketReadCompleted>(OnSocketReadCompleted);
        Receive<SocketReadFailed>(OnSocketReadFailed);

        StartReceive();
    }

    public void Dispose() {
        if (_isDisposed) {
            return;
        }

        _isDisposed = true;

        _socket?.Close();
        _socket?.Dispose();
    }

    protected override void PostStop() {
        Dispose();
        base.PostStop();
    }

    private void DisposeAfterSocketEnded() {
        if (_isDisposed) {
            return;
        }

        _sessionActorRef.Tell("Close");
        Dispose();
    }

    private void StartReceive() {
        if (_isDisposed) {
            return;
        }

        // The sender shares this socket and may have closed it already.
        if (_socket.SafeHandle.IsClosed) {
            DisposeAfterSocketEnded();

            return;
        }

        var buffer = new byte[_bufferSize];
        try {
            _socket.ReceiveAsync(new ArraySegment<byte>(buffer), SocketFlags.None)
                .ContinueWith(t => {
                    if (t.IsFaulted) {
                        return (object) new SocketReadFailed {
                            Error = t.Exception?.InnerException ?? t.Exception!
                        };
                    }
                    return new SocketReadCompleted {
                        Buffer = buffer,
                        ByteCount = t.Result
                    };
                })
                .PipeTo(Self);
        }
        catch (ObjectDisposedException) {
            DisposeAfterSocketEnded();
        }
    }

    private void OnSocketReadCompleted(SocketReadCompleted result) {
        ProcessReceivedData(result.Buffer, result.ByteCount);
    }

    private void OnSocketReadFailed(SocketReadFailed result) {
        if (_isDisposed) {
            return;
        }

        if (_closeOnSocketException) {
            LogReceiveFailure(result.Error);
            DisposeAfterSocketEnded();

            return;
        }

        StartReceive();
    }

    private void ProcessReceivedData(byte[] buffer, int bytesReceived) {
        try {
            if (bytesReceived <= 0) {
                // If the bytes transferred is 0, the socket has disconnected.
                DisposeAfterSocketEnded();

                return;
            }

            var packets = GetPacketsFromBuffer(buffer, bytesReceived);
            if (packets.Count > MaxFramesPerRead || _decoder.PendingBytes > MaxPendingBytes) {
                Logger.Warning("SessionActor {SessionId} exceeded the receive limits: {FrameCount} frames, {PendingBytes} pending bytes.",
                    Logger.Args(_sessionid, packets.Count, _decoder.PendingBytes));
                DisposeAfterSocketEnded();

                return;
            }

            foreach (var packet in packets) {
                // Requirement questions come in bursts the size of the client's item and quest lists (finishing a
                // quest with a level-up re-asks them all), so they have a bucket of their own.
                var bucket = packet is GAME_5_PROTOCOL.MSG_REQASKSERVER ? _requirementBucket : _tokenBucket;
                if (IsCriticalPacket(packet)) {
                    _tokenBucket.Spend();
                } else if (!bucket.TryAcquire()) {
                    var droppedName = GetScopedMessageName(packet);
                    Logger.Debug("SessionActor {SessionId} is over its message rate limit; dropped {MessageName}.",
                        Logger.Args(_sessionid, droppedName));
                    _droppedMessages[droppedName] = _droppedMessages.GetValueOrDefault(droppedName) + 1;

                    var failedAcquisitionCount = bucket.GetFailedAcquisitionCount();
                    if (failedAcquisitionCount >= _tokenBucketFailedAcquisitionLimit) {
                        // Which messages flooded in, so a client loop can be found without debug logging.
                        Logger.Warning("SessionActor {SessionId} sent too many messages too fast ({FailedAcquisitionCount} " +
                                       "over the rate limit, dropped: {Dropped}) and was disconnected.",
                            Logger.Args(_sessionid, failedAcquisitionCount,
                                string.Join(", ", _droppedMessages.OrderByDescending(kv => kv.Value).Select(kv => $"{kv.Key} x{kv.Value}"))));
                        DisposeAfterSocketEnded();

                        return;
                    }

                    // Whole messages are dropped, never raw bytes, so the framing stays intact.
                    continue;
                }

                LogReceivedPacket(packet);

                var msgPacket = new SERVER_100_PROTOCOL.MSG_RECEIVEDPACKET { Packet = packet };
                _sessionActorRef.Tell(msgPacket);
            }

        }
        catch (Exception ex) {
            Logger.Error("SessionActor {SessionId} closed after an unexpected error while reading. {Exception}",
                Logger.Args(_sessionid, ex));
            DisposeAfterSocketEnded();
        }
        finally {
            StartReceive();
        }
    }

    private IReadOnlyList<IMessage> GetPacketsFromBuffer(byte[] buffer, int bytesReceived) {
        var pendingBefore = _decoder.PendingBytes;
        var packets = _decoder.Feed(new ReadOnlySpan<byte>(buffer, 0, bytesReceived));

        if (_decoder.SkippedBytes > 0) {
            var firstBytes = Convert.ToHexString(buffer, 0, int.Min(HexPreviewBytes, bytesReceived));
            Logger.Warning("SessionActor {SessionId} skipped {SkippedBytes}B of unframed data ({ByteCount}B read, first bytes {FirstBytes}, pending before {PendingBytes}).",
                Logger.Args(_sessionid, _decoder.SkippedBytes, bytesReceived, firstBytes, pendingBefore));
        }

        LogRead(bytesReceived, pendingBefore, packets);

        return packets;
    }

    private void OnDecodeFailure(byte serviceId, byte messageId, Exception error) {
        Logger.Debug("SessionActor {SessionId} could not decode service {ServiceId} message {MessageId}: {ErrorType} {ErrorMessage}",
            Logger.Args(_sessionid, serviceId, messageId, error.GetType().Name, error.InnerException?.Message ?? error.Message));
    }

    private void LogRead(int bytesReceived, int pendingBefore, IReadOnlyList<IMessage> packets) {
        var firstName = packets.Count > 0 ? packets[0].GetType().Name : "none";
        Logger.Verbose("SessionActor {SessionId} read {ByteCount}B, frames {FrameCount}, pending {PendingBytes}, first {FirstName}",
            Logger.Args(_sessionid, bytesReceived, packets.Count, _decoder.PendingBytes, firstName));

        if ((packets.Count > 1 || pendingBefore > 0) && packets.Any(IsCriticalPacket)) {
            var names = string.Join(", ", packets.Select(GetScopedMessageName));
            Logger.Debug("SessionActor {SessionId} coalesced critical read: {Names}", Logger.Args(_sessionid, names));
        }
    }

    private static bool IsCriticalPacket(IMessage packet)
        => packet is ControlMessageProtocol.SessionAccept
            or GAME_5_PROTOCOL.MSG_ATTACH
            or GAME_5_PROTOCOL.MSG_QUERY_LOGOUT
            or GAME_5_PROTOCOL.MSG_CLIENT_DISCONNECT
            or GAME_5_PROTOCOL.MSG_ZONETRANSFERACK
            or GAME_5_PROTOCOL.MSG_ZONETRANSFERNACK
            or GAME_5_PROTOCOL.MSG_RETRYTELEPORT
            or WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTDEEDZONE
            or WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONETELEPORT
            or WIZARDHOUSING_50_PROTOCOL.MSG_REQUESTHOUSINGZONE
            or LOGIN_7_PROTOCOL.MSG_USER_VALIDATE
            or LOGIN_7_PROTOCOL.MSG_USER_AUTHEN_V3;

    private static string GetScopedMessageName(IMessage packet)
        => packet
            .GetType()
            .ToString()
            .Split('.')[^1]
            .Replace('+', '.');

    private void LogReceivedPacket(IMessage packet) {
        if (!_suppressedPackets.Contains(packet.GetType())) {
            Logger.Verbose("SessionActor {SessionId} received KiNP packet {ScopedMessageName}",
                Logger.Args(_sessionid, GetScopedMessageName(packet)));
        }
    }

    private void LogReceiveFailure(Exception error) {
        if (error is SocketException { SocketErrorCode: SocketError.ConnectionReset or SocketError.Shutdown }) {
            Logger.Debug("SessionActor {SessionId} connection closed by the client: {Message}",
                Logger.Args(_sessionid, error.Message));

            return;
        }

        Logger.Error("SessionActor {SessionId} receive failed: {Message}", Logger.Args(_sessionid, error.Message));
    }

}
