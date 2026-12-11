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

using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace BinStash.Cli.Tests.TestSupport;

/// <summary>
/// A minimal HTTP server on a free loopback port that answers fixed routes, so CLI commands can
/// be run end to end — argument parsing, HTTP, exit code — without a real BinStash server.
/// </summary>
internal sealed class FakeBinStashServer : IAsyncDisposable
{
    private readonly HttpListener _listener = new();
    private readonly ConcurrentDictionary<string, Response> _routes = new(StringComparer.OrdinalIgnoreCase);
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _loop;

    /// <param name="AbortAfterBytes">Send this many body bytes, then cut the connection (as the server does on a failure mid-stream).</param>
    public sealed record Response(int Status, string ContentType, byte[] Body, IReadOnlyDictionary<string, string>? Headers = null, int? AbortAfterBytes = null);

    public FakeBinStashServer()
    {
        var port = FreePort();
        Url = $"http://localhost:{port}/";
        _listener.Prefixes.Add(Url);
        _listener.Start();
        _loop = Task.Run(LoopAsync);
    }

    /// <summary>The server root, as passed to the CLI's <c>--url</c>.</summary>
    public string Url { get; }

    /// <summary>Every request path seen, in order.</summary>
    public ConcurrentQueue<string> Requests { get; } = new();

    public void Json(string path, string json, int status = 200, string contentType = "application/json")
        => _routes[path] = new Response(status, contentType, Encoding.UTF8.GetBytes(json));

    public void Bytes(string path, byte[] body, int status = 200, string contentType = "application/zstd", IReadOnlyDictionary<string, string>? headers = null, int? abortAfterBytes = null)
        => _routes[path] = new Response(status, contentType, body, headers, abortAfterBytes);

    private async Task LoopAsync()
    {
        while (!_stop.IsCancellationRequested)
        {
            HttpListenerContext context;
            try
            {
                context = await _listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception) when (_stop.IsCancellationRequested)
            {
                return;
            }
            catch (HttpListenerException)
            {
                return;
            }

            var path = context.Request.Url!.AbsolutePath;
            Requests.Enqueue(path);

            var response = _routes.TryGetValue(path, out var route)
                ? route
                : new Response(404, "application/problem+json", Encoding.UTF8.GetBytes("{\"title\":\"Not Found\",\"status\":404}"));

            try
            {
                context.Response.StatusCode = response.Status;
                context.Response.ContentType = response.ContentType;
                context.Response.ContentLength64 = response.Body.Length;
                foreach (var (name, value) in response.Headers ?? new Dictionary<string, string>())
                    context.Response.Headers[name] = value;

                if (response.AbortAfterBytes is { } cutAt)
                {
                    await context.Response.OutputStream.WriteAsync(response.Body.AsMemory(0, cutAt)).ConfigureAwait(false);
                    await context.Response.OutputStream.FlushAsync().ConfigureAwait(false);
                    context.Response.Abort();
                    continue;
                }

                await context.Response.OutputStream.WriteAsync(response.Body).ConfigureAwait(false);
                context.Response.Close();
            }
            catch (Exception ex) when (ex is HttpListenerException or IOException or ObjectDisposedException)
            {
                // The client went away; nothing to answer.
            }
        }
    }

    private static int FreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        var port = ((IPEndPoint)probe.LocalEndpoint).Port;
        probe.Stop();
        return port;
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        _listener.Stop();
        _listener.Close();
        try { await _loop; }
        catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or OperationCanceledException) { }
        _stop.Dispose();
    }
}
