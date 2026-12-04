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
 * PATCH FILE PROXY
 * ========================================================================
 *
 * PURPOSE:
 * The address the client downloads game files from (the URLPrefix of the patch cache properties). Every request is
 * passed on to the patch server endpoint (PatchServerInternalUrl, such as Aurorium), byte ranges included, except a
 * wad's header, "<wad>.hdr.gz", which the endpoint may not have: the proxy builds it from the wad itself.
 *
 * USAGE EXAMPLE:
 * var prefix = PatchFileProxy.Start(port, publicHost, endpointUrl, revisionPath, latestFileList, userAgent);
 *
 * NOTE:
 * The client fetches a wad of file type 5 (the Sound_Dialogue wads) in game header first: "<wad>.hdr.gz" is the gzip
 * of the wad's first HeaderSize bytes, whose CRC (CRC-32, reflected, init 0, no final XOR) is the file list's
 * HeaderCRC, and it reads exactly the file list's CompressedHeaderSize bytes of it. Without it the download never
 * starts, and a zone that plays that dialogue fails to load.
 *
 * TODO:
 *
 * Created by: WonderlandWorkshop
 * Version: KALI 1.0
 * Last Updated: 11/28/2026
 */

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading.Tasks;
using Imlight.Common;
using Imlight.CoreLib.Shared.Cryptography;

namespace Imlight.CoreLib.Patch;

internal static class PatchFileProxy {

    private const string HEADER_SUFFIX = ".hdr.gz";
    private const int HEADER_COMPRESSION_LEVEL = 6;

    private static readonly HttpClient s_client = new() { Timeout = TimeSpan.FromMinutes(10) };
    private static readonly ConcurrentDictionary<string, Task<byte[]>> s_headers = new(StringComparer.OrdinalIgnoreCase);
    private static HttpListener s_listener;
    private static string s_endpointUrl;
    private static Dictionary<string, LatestFile> s_filesByName = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Starts listening on a port, and gives the URL prefix the client should download from (or null when the
    /// listener could not start, so the client keeps downloading from the endpoint itself).
    /// </summary>
    internal static string Start(ushort port, string publicHost, string endpointUrl, string revisionPath,
        LatestFileList fileList, string userAgent) {
        s_endpointUrl = endpointUrl.TrimEnd('/');
        s_filesByName = (fileList?.Files ?? [])
            .Where(file => !string.IsNullOrEmpty(file.SourceFileName))
            .GroupBy(file => file.SourceFileName, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrEmpty(userAgent)) {
            s_client.DefaultRequestHeaders.UserAgent.ParseAdd(userAgent);
        }

        // Every address first; a system that refuses that without rights (Windows) still allows the local one.
        foreach (var host in new[] { "+", publicHost }) {
            var listener = new HttpListener();
            listener.Prefixes.Add($"http://{host}:{port}/");
            try {
                listener.Start();
            } catch (Exception e) when (e is HttpListenerException or PlatformNotSupportedException) {
                Logger.Debug("The patch file proxy could not listen on {Host}:{Port}: {Reason}",
                    Logger.Args(host, port, e.Message));
                listener.Close();

                continue;
            }

            s_listener = listener;
            _ = Task.Run(AcceptLoop);
            var prefix = $"http://{publicHost}:{port}/{revisionPath}";
            Logger.Information("Players download game files through {Prefix} (from {Endpoint}).",
                Logger.Args(prefix, s_endpointUrl));

            return prefix;
        }

        Logger.Warning("The patch file proxy could not listen on port {Port}; players download straight from the " +
            "patch server, and dialogue wads they lack fail to load.", Logger.Args(port));

        return null;
    }

    private static async Task AcceptLoop() {
        while (s_listener.IsListening) {
            HttpListenerContext context;
            try {
                context = await s_listener.GetContextAsync();
            } catch (Exception) when (!s_listener.IsListening) {
                return;
            } catch (Exception e) {
                Logger.Warning("The patch file proxy failed to accept a request: {Reason}", Logger.Args(e.Message));

                continue;
            }

            _ = Task.Run(() => Handle(context));
        }
    }

    private static async Task Handle(HttpListenerContext context) {
        var path = context.Request.Url?.AbsolutePath ?? "/";
        try {
            if (path.EndsWith(HEADER_SUFFIX, StringComparison.OrdinalIgnoreCase)) {
                await ServeHeader(context, path);
            } else {
                await Forward(context, path);
            }
        } catch (Exception e) {
            Logger.Warning("The patch file proxy failed to serve {Path}: {Reason}", Logger.Args(path, e.Message));
            TrySetStatus(context.Response, HttpStatusCode.BadGateway);
        } finally {
            try {
                context.Response.Close();
            } catch (Exception) {
                // The client went away.
            }
        }
    }

    /// <summary>
    /// Passes a request on to the endpoint, with its byte range, and streams the answer back.
    /// </summary>
    private static async Task Forward(HttpListenerContext context, string path) {
        var request = context.Request;
        using var message = new HttpRequestMessage(
            request.HttpMethod == "HEAD" ? HttpMethod.Head : HttpMethod.Get, s_endpointUrl + path);
        if (request.Headers["Range"] is { } range) {
            message.Headers.TryAddWithoutValidation("Range", range);
        }

        using var answer = await s_client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead);
        var response = context.Response;
        response.StatusCode = (int) answer.StatusCode;
        var content = answer.Content.Headers;
        if (content.ContentType is { } type) {
            response.ContentType = type.ToString();
        }

        if (content.ContentRange is { } contentRange) {
            response.Headers["Content-Range"] = contentRange.ToString();
        }

        if (answer.Headers.AcceptRanges.Count > 0) {
            response.Headers["Accept-Ranges"] = string.Join(", ", answer.Headers.AcceptRanges);
        }

        if (content.ContentLength is { } length) {
            response.ContentLength64 = length;
        }

        if (message.Method == HttpMethod.Head) {
            return;
        }

        await using var body = await answer.Content.ReadAsStreamAsync();
        await body.CopyToAsync(response.OutputStream);
    }

    private static async Task ServeHeader(HttpListenerContext context, string path) {
        var wadPath = path[..^HEADER_SUFFIX.Length];
        var header = await s_headers.GetOrAdd(wadPath, BuildHeader);
        if (header is null) {
            s_headers.TryRemove(wadPath, out _);
            await Forward(context, path);

            return;
        }

        var response = context.Response;
        response.StatusCode = (int) HttpStatusCode.OK;
        response.ContentType = "application/octet-stream";
        response.ContentLength64 = header.Length;
        if (context.Request.HttpMethod != "HEAD") {
            await response.OutputStream.WriteAsync(header);
        }
    }

    /// <summary>
    /// The gzip of a wad's first HeaderSize bytes, fetched from the endpoint as a byte range (null when the file list
    /// names no header for it, or the bytes don't match its HeaderCRC).
    /// </summary>
    private static async Task<byte[]> BuildHeader(string wadPath) {
        // "/V_<revision>/Data/GameData/<wad>.wad": the file list names it from "Data/".
        var dataIndex = wadPath.IndexOf("/Data/", StringComparison.OrdinalIgnoreCase);
        var fileName = dataIndex >= 0 ? wadPath[(dataIndex + 1)..] : wadPath.TrimStart('/');
        if (!s_filesByName.TryGetValue(fileName, out var file) || file.HeaderSize == 0) {
            return null;
        }

        using var message = new HttpRequestMessage(HttpMethod.Get, s_endpointUrl + wadPath);
        message.Headers.Range = new RangeHeaderValue(0, file.HeaderSize - 1);
        using var answer = await s_client.SendAsync(message);
        answer.EnsureSuccessStatusCode();
        var bytes = await answer.Content.ReadAsByteArrayAsync();
        if (bytes.Length > file.HeaderSize) {
            // The endpoint ignored the range and sent the whole wad.
            bytes = bytes[..(int) file.HeaderSize];
        }

        if (bytes.Length != file.HeaderSize || Crc32.Calculate(0, bytes) != file.HeaderCrc) {
            Logger.Warning("The header of {File} does not match the file list's HeaderCRC; it is not served.",
                Logger.Args(fileName));

            return null;
        }

        var header = Compress(bytes, (int) file.CompressedHeaderSize);
        if (header is null) {
            Logger.Warning("The header of {File} does not compress to the file list's {Size} bytes; it is not served.",
                Logger.Args(fileName, file.CompressedHeaderSize));

            return null;
        }

        Logger.Information("Built the header of {File} ({Size} bytes).", Logger.Args(fileName, header.Length));

        return header;
    }

    /// <summary>
    /// A gzip of the bytes exactly <paramref name="size"/> long, as the client reads exactly CompressedHeaderSize
    /// bytes. .NET's deflate does not match the bytes the file list was made with, so the smallest compression that
    /// fits is padded with an empty gzip comment (FCOMMENT), which readers skip (null when none fits).
    /// </summary>
    private static byte[] Compress(byte[] bytes, int size) {
        byte[] best = null;
        foreach (var level in new[] { HEADER_COMPRESSION_LEVEL, 9, 8, 7 }) {
            foreach (var strategy in new[] { ZLibCompressionStrategy.Default, ZLibCompressionStrategy.Filtered }) {
                using var output = new MemoryStream();
                using (var gzip = new GZipStream(output,
                           new ZLibCompressionOptions { CompressionLevel = level, CompressionStrategy = strategy })) {
                    gzip.Write(bytes);
                }

                var gz = output.ToArray();
                if (gz.Length == size) {
                    return gz;
                }

                if (gz.Length < size && (best is null || gz.Length > best.Length)) {
                    best = gz;
                }
            }
        }

        if (best is null) {
            return null;
        }

        // The 10 byte gzip header, then the comment: (padding - 1) spaces and its terminating zero.
        const int GZIP_HEADER_SIZE = 10;
        const byte FCOMMENT = 0x10;
        var padding = size - best.Length;
        var padded = new byte[size];
        best.AsSpan(0, GZIP_HEADER_SIZE).CopyTo(padded);
        padded[3] |= FCOMMENT;
        padded.AsSpan(GZIP_HEADER_SIZE, padding - 1).Fill((byte) ' ');
        padded[GZIP_HEADER_SIZE + padding - 1] = 0;
        best.AsSpan(GZIP_HEADER_SIZE).CopyTo(padded.AsSpan(GZIP_HEADER_SIZE + padding));

        return padded;
    }

    private static void TrySetStatus(HttpListenerResponse response, HttpStatusCode status) {
        try {
            response.StatusCode = (int) status;
        } catch (Exception) {
            // The answer had already started.
        }
    }

}
