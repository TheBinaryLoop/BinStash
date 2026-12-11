// Copyright (C) 2025-2026  Lukas Eßmann
//
//     This program is free software: you can redistribute it and/or modify
//     it under the terms of the GNU Affero General Public License as published
//     by the Free Software Foundation, either version 3 of the License, or
//     (at your option) any later version.
//
//     This program is distributed in the hope that it will be useful,
//     but WITHOUT ANY WARRANTY; without even the implied warranty of
//     MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//     GNU Affero General Public License for more details.
//
//     You should have received a copy of the GNU Affero General Public License
//     along with this program.  If not, see <https://www.gnu.org/licenses/>.

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BinStash.Cli.Auth;

/// <summary>
/// A one-shot HTTP listener on <c>127.0.0.1</c> that receives the browser's redirect at the end of
/// an SSO login (RFC 8252 loopback redirect).
/// </summary>
/// <remarks>
/// <para>
/// Deliberately a raw <see cref="TcpListener"/> rather than <c>HttpListener</c>: on Windows the
/// latter goes through http.sys, which refuses to bind <c>127.0.0.1</c> for a non-admin user without
/// a URL ACL. Only a single GET request line has to be understood, and nothing here uses reflection,
/// so it stays AOT-clean.
/// </para>
/// <para>
/// Connections are served concurrently, each with a short read deadline: browsers open speculative
/// sockets that never send a request, and one of those must not hold up the real redirect.
/// </para>
/// </remarks>
internal sealed class SsoLoopbackListener : IDisposable
{
    private static readonly TimeSpan ConnectionReadTimeout = TimeSpan.FromSeconds(10);

    private readonly TcpListener _listener;

    public SsoLoopbackListener()
    {
        // Port 0: the OS picks a free ephemeral port, which is what the server is told to redirect to.
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>
    /// Waits for the redirect carrying <paramref name="expectedState"/> and returns its query
    /// parameters. Requests for other paths, or with a different state (a stray tab, a port
    /// scanner), are answered and ignored.
    /// </summary>
    public async Task<IReadOnlyDictionary<string, string>> WaitForCallbackAsync(string expectedState, CancellationToken ct)
    {
        var result = new TaskCompletionSource<IReadOnlyDictionary<string, string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var acceptLoop = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(stop.Token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    return;
                }

                _ = HandleConnectionAsync(client, expectedState, result, stop.Token);
            }
        }, CancellationToken.None);

        try
        {
            return await result.Task.WaitAsync(ct);
        }
        finally
        {
            await stop.CancelAsync();
            await acceptLoop;
        }
    }

    private static async Task HandleConnectionAsync(TcpClient client, string expectedState, TaskCompletionSource<IReadOnlyDictionary<string, string>> result, CancellationToken ct)
    {
        using var _ = client;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(ConnectionReadTimeout);

        try
        {
            await using var stream = client.GetStream();

            var requestLine = await ReadRequestLineAsync(stream, deadline.Token);
            var parts = requestLine?.Split(' ');
            if (parts is not { Length: >= 2 } || parts[0] != "GET")
            {
                await RespondAsync(stream, 400, "Bad request.", deadline.Token);
                return;
            }

            var target = parts[1];
            var queryStart = target.IndexOf('?');
            var path = queryStart >= 0 ? target[..queryStart] : target;
            var query = ParseQuery(queryStart >= 0 ? target[(queryStart + 1)..] : string.Empty);

            if (path != "/callback" || !query.TryGetValue("state", out var state) || state != expectedState)
            {
                await RespondAsync(stream, 404, "Not found.", deadline.Token);
                return;
            }

            var ok = !query.ContainsKey("error") && query.ContainsKey("code");
            await RespondAsync(stream, 200,
                ok
                    ? "Signed in. You can close this window and return to the terminal."
                    : "Single sign-on failed. Return to the terminal for details.",
                deadline.Token);
            result.TrySetResult(query);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
            // An idle, reset or half-open connection is not our callback; keep listening.
        }
    }

    private static async Task<string?> ReadRequestLineAsync(NetworkStream stream, CancellationToken ct)
    {
        // Read the request head (bounded) and keep only the first line.
        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total), ct);
            if (read == 0)
                break;
            total += read;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            if (text.Contains("\r\n\r\n", StringComparison.Ordinal))
                break;
        }

        var head = Encoding.ASCII.GetString(buffer, 0, total);
        var end = head.IndexOf("\r\n", StringComparison.Ordinal);
        return end > 0 ? head[..end] : null;
    }

    private static async Task RespondAsync(NetworkStream stream, int status, string message, CancellationToken ct)
    {
        var body = $"<!DOCTYPE html><html><head><meta charset=\"utf-8\"><title>BinStash CLI</title></head>" +
                   $"<body style=\"font-family:sans-serif;margin:3rem\"><p>{WebUtility.HtmlEncode(message)}</p></body></html>";
        var bodyBytes = Encoding.UTF8.GetBytes(body);
        var reason = status switch { 200 => "OK", 400 => "Bad Request", _ => "Not Found" };
        var head = $"HTTP/1.1 {status} {reason}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bodyBytes.Length}\r\n" +
                   "Cache-Control: no-store\r\nConnection: close\r\n\r\n";

        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), ct);
        await stream.WriteAsync(bodyBytes, ct);
        await stream.FlushAsync(ct);
    }

    internal static Dictionary<string, string> ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in query.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = pair.IndexOf('=');
            var key = Uri.UnescapeDataString((eq >= 0 ? pair[..eq] : pair).Replace('+', ' '));
            var value = eq >= 0 ? Uri.UnescapeDataString(pair[(eq + 1)..].Replace('+', ' ')) : string.Empty;
            result.TryAdd(key, value);
        }

        return result;
    }

    public void Dispose() => _listener.Stop();
}
