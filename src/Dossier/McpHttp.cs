using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Dossier;

/// <summary>Transport limits and timeouts for the streamable HTTP MCP endpoint.</summary>
public sealed class McpHttpOptions
{
    public TimeSpan SessionIdleTimeout { get; init; } = TimeSpan.FromMinutes(30);
    public TimeSpan SessionCleanupInterval { get; init; } = TimeSpan.FromMinutes(1);
    public TimeSpan SseKeepaliveInterval { get; init; } = TimeSpan.FromSeconds(15);
    public int MaxReplayEvents { get; init; } = 256;
    public long MaxReplayBytes { get; init; } = 1024 * 1024;
    public TimeSpan ReplayMaxAge { get; init; } = TimeSpan.FromMinutes(5);
    public int MaxBodyBytes { get; init; } = 1024 * 1024;
    public int MaxSessions { get; init; } = 1024;
}

public sealed class WebServerOptions
{
    /// <summary>IP address to bind; loopback by default. Non-loopback requires <see cref="Auth"/>.</summary>
    public string BindAddress { get; init; } = "127.0.0.1";
    public McpAuthOptions? Auth { get; init; }
    public IMcpTokenAuthenticator? Authenticator { get; init; }
    public McpHttpOptions Mcp { get; init; } = new();
}

/// <summary>One JSON-RPC message sent over an SSE stream, retained for Last-Event-ID replay.</summary>
internal sealed record McpSseEvent(long Id, string Data, int SizeBytes, long CreatedAtMs);

/// <summary>One in-memory streamable HTTP MCP session and its bounded replay buffer.</summary>
internal sealed class McpSession
{
    private readonly object gate = new();
    private readonly List<McpSseEvent> events = new();
    private readonly List<TaskCompletionSource<bool>> waiters = new();
    private readonly McpHttpOptions options;
    private long nextEventId;
    private long totalBytes;
    private long lastActivityMs = Environment.TickCount64;
    private int closedFlag;
    private bool closed;

    public McpSession(string id, McpServer server, McpHttpOptions options)
    {
        Id = id;
        Server = server;
        this.options = options;
    }

    public string Id { get; }

    public McpServer Server { get; }

    public string ProtocolVersion { get; set; } = McpServer.SupportedVersions[0];

    public bool IsClosed => Volatile.Read(ref closedFlag) != 0;

    public bool IsIdle(long nowMs, TimeSpan idleTimeout) =>
        nowMs - Volatile.Read(ref lastActivityMs) > (long)idleTimeout.TotalMilliseconds;

    public void Touch() => Volatile.Write(ref lastActivityMs, Environment.TickCount64);

    public long CurrentEventId
    {
        get
        {
            lock (gate)
            {
                return nextEventId;
            }
        }
    }

    public McpSseEvent? AppendEvent(string data)
    {
        var nowMs = Environment.TickCount64;
        var size = Encoding.UTF8.GetByteCount(data);
        lock (gate)
        {
            if (closed)
            {
                return null;
            }

            var item = new McpSseEvent(++nextEventId, data, size, nowMs);
            events.Add(item);
            totalBytes += size;
            Prune(nowMs);
            SignalWaiters();
            return item;
        }
    }

    public List<McpSseEvent> GetEventsAfter(long afterId)
    {
        lock (gate)
        {
            var result = new List<McpSseEvent>();
            foreach (var item in events)
            {
                if (item.Id > afterId)
                {
                    result.Add(item);
                }
            }

            return result;
        }
    }

    public async Task<bool> WaitForEventAsync(long afterId, TimeSpan timeout, CancellationToken cancellationToken)
    {
        TaskCompletionSource<bool> waiter;
        lock (gate)
        {
            if (closed || events.Any(item => item.Id > afterId))
            {
                return true;
            }

            waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            waiters.Add(waiter);
        }

        try
        {
            await waiter.Task.WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
        finally
        {
            lock (gate)
            {
                waiters.Remove(waiter);
            }
        }
    }

    public void Close(string reason)
    {
        if (Interlocked.Exchange(ref closedFlag, 1) != 0)
        {
            return;
        }

        using var activity = DossierTelemetry.StartSessionClose(Id, reason);
        lock (gate)
        {
            closed = true;
            events.Clear();
            totalBytes = 0;
            SignalWaiters();
        }
    }

    private void Prune(long nowMs)
    {
        var maxAgeMs = (long)options.ReplayMaxAge.TotalMilliseconds;
        while (events.Count > 0
               && (events.Count > options.MaxReplayEvents
                   || totalBytes > options.MaxReplayBytes
                   || nowMs - events[0].CreatedAtMs > maxAgeMs))
        {
            totalBytes -= events[0].SizeBytes;
            events.RemoveAt(0);
        }
    }

    private void SignalWaiters()
    {
        if (waiters.Count == 0)
        {
            return;
        }

        var pending = waiters.ToArray();
        waiters.Clear();
        foreach (var waiter in pending)
        {
            waiter.TrySetResult(true);
        }
    }
}

/// <summary>
/// Streamable HTTP MCP transport (MCP 2025-06-18) mounted at <c>/mcp</c> on the existing
/// HttpListener host. Session management, content negotiation, SSE buffering/replay and auth live
/// here; every JSON-RPC method still runs through the single <see cref="McpServer.Handle(string)"/>
/// protocol core.
/// </summary>
internal sealed class McpHttpTransport : IDisposable
{
    private readonly DossierStore store;
    private readonly IMcpTokenAuthenticator? authenticator;
    private readonly McpHttpOptions options;
    private readonly ConcurrentDictionary<string, McpSession> sessions = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource cleanupCancellation = new();
    private Task? cleanup;
    private int started;
    private int stopped;

    public McpHttpTransport(DossierStore store, IMcpTokenAuthenticator? authenticator, McpHttpOptions? options = null)
    {
        this.store = store;
        this.authenticator = authenticator;
        this.options = options ?? new McpHttpOptions();
    }

    public void Start()
    {
        if (Interlocked.Exchange(ref started, 1) != 0)
        {
            return;
        }

        cleanup = Task.Run(() => CleanupLoopAsync(cleanupCancellation.Token));
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0)
        {
            return;
        }

        try
        {
            cleanupCancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        foreach (var entry in sessions.ToArray())
        {
            if (sessions.TryRemove(entry.Key, out var session))
            {
                session.Close("server_shutdown");
            }
        }

        try
        {
            cleanup?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
    }

    public void Dispose()
    {
        Stop();
        cleanupCancellation.Dispose();
    }

    private async Task CleanupLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var delay = options.SessionCleanupInterval;
                if (delay <= TimeSpan.Zero)
                {
                    delay = TimeSpan.FromMilliseconds(50);
                }

                await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            SweepExpired();
        }
    }

    internal int SweepExpired()
    {
        var now = Environment.TickCount64;
        var removed = 0;
        foreach (var entry in sessions.ToArray())
        {
            var session = entry.Value;
            if (!session.IsClosed && !session.IsIdle(now, options.SessionIdleTimeout))
            {
                continue;
            }

            if (sessions.TryRemove(entry.Key, out var removedSession))
            {
                removedSession.Close(removedSession.IsClosed ? "closed" : "idle_timeout");
                removed++;
            }
        }

        return removed;
    }

    internal int SessionCount => sessions.Count;

    private McpSession CreateSession()
    {
        if (sessions.Count >= options.MaxSessions)
        {
            SweepExpired();
            if (sessions.Count >= options.MaxSessions)
            {
                throw new InvalidOperationException("too many active MCP sessions");
            }
        }

        for (var attempt = 0; attempt < 4; attempt++)
        {
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var session = new McpSession(id, new McpServer(store), options);
            if (sessions.TryAdd(id, session))
            {
                return session;
            }
        }

        throw new InvalidOperationException("could not allocate a unique MCP session id");
    }

    private McpSession? TryGetSession(string? id, bool touch)
    {
        if (string.IsNullOrEmpty(id) || !sessions.TryGetValue(id, out var session))
        {
            return null;
        }

        if (session.IsClosed || session.IsIdle(Environment.TickCount64, options.SessionIdleTimeout))
        {
            if (sessions.TryRemove(id, out _))
            {
                session.Close(session.IsClosed ? "closed" : "idle_timeout");
            }

            return null;
        }

        if (touch)
        {
            session.Touch();
        }

        return session;
    }

    public async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        if (authenticator is not null)
        {
            var auth = await authenticator.AuthenticateAsync(request.Headers["Authorization"], cancellationToken).ConfigureAwait(false);
            if (!auth.Allowed)
            {
                var challenge = BuildChallenge(auth);
                WriteJson(context, 401, Ops.Serialize(ErrorEnvelope.Of(auth.ErrorCode ?? "unauthorized", auth.ErrorDescription ?? "authentication required")),
                    new Dictionary<string, string> { ["WWW-Authenticate"] = challenge });
                return;
            }

            if (auth.Subject is { } subject && Activity.Current is { } activity)
            {
                activity.SetTag("enduser.id", subject);
            }
        }

        switch (request.HttpMethod)
        {
            case "POST":
                await HandlePostAsync(context, cancellationToken).ConfigureAwait(false);
                break;
            case "GET":
                await HandleGetAsync(context, cancellationToken).ConfigureAwait(false);
                break;
            case "DELETE":
                HandleDelete(context);
                break;
            default:
                WriteJson(context, 405, Ops.Serialize(ErrorEnvelope.Of("method_not_allowed", "method not allowed")),
                    new Dictionary<string, string> { ["Allow"] = "GET, POST, DELETE" });
                break;
        }
    }

    private async Task HandlePostAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        var acceptsJson = Accepts(request, "application/json");
        var acceptsSse = Accepts(request, "text/event-stream");
        if (!acceptsJson && !acceptsSse)
        {
            WriteJson(context, 406, Ops.Serialize(ErrorEnvelope.Of("not_acceptable", "Accept must allow application/json or text/event-stream")));
            return;
        }

        var contentType = request.ContentType ?? string.Empty;
        if (!contentType.StartsWith("application/json", StringComparison.OrdinalIgnoreCase))
        {
            WriteJson(context, 415, Ops.Serialize(ErrorEnvelope.Of("unsupported_media_type", "Content-Type must be application/json")));
            return;
        }

        if (request.ContentLength64 > options.MaxBodyBytes)
        {
            WriteJson(context, 413, Ops.Serialize(ErrorEnvelope.Of("payload_too_large", "request body too large")));
            return;
        }

        string body;
        try
        {
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = await request.InputStream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
            {
                if (buffer.Length + read > options.MaxBodyBytes)
                {
                    WriteJson(context, 413, Ops.Serialize(ErrorEnvelope.Of("payload_too_large", "request body too large")));
                    return;
                }

                buffer.Write(chunk, 0, read);
            }

            body = Encoding.UTF8.GetString(buffer.GetBuffer(), 0, (int)buffer.Length);
        }
        catch (Exception exception) when (exception is IOException or HttpListenerException or OperationCanceledException)
        {
            return;
        }

        JsonNode? parsed;
        try
        {
            parsed = JsonNode.Parse(body);
        }
        catch (JsonException)
        {
            // Delegate the parse error to the protocol core; it is not tied to a session.
            var reply = new McpServer(store).Handle(body);
            WriteJson(context, 400, reply?.ToJsonString() ?? Ops.Serialize(ErrorEnvelope.Of("parse_error", "parse error")));
            return;
        }

        if (parsed is not JsonObject envelope)
        {
            var reply = new McpServer(store).Handle(body);
            WriteJson(context, 400, reply?.ToJsonString() ?? Ops.Serialize(ErrorEnvelope.Of("invalid_request", "invalid request")));
            return;
        }

        string? method;
        try
        {
            method = envelope["method"]?.GetValue<string>();
        }
        catch (InvalidOperationException)
        {
            method = null;
        }

        if (method is null)
        {
            var reply = new McpServer(store).Handle(body);
            WriteJson(context, reply is null ? 202 : 400, reply?.ToJsonString() ?? string.Empty);
            return;
        }

        var isInitialize = method == "initialize";
        var hasId = envelope["id"] is not null;
        McpSession? session = null;
        JsonObject? response;

        if (isInitialize && hasId)
        {
            try
            {
                session = CreateSession();
            }
            catch (InvalidOperationException)
            {
                WriteJson(context, 503, Ops.Serialize(ErrorEnvelope.Of("busy", "too many active MCP sessions")));
                return;
            }

            using (var createActivity = DossierTelemetry.StartSessionCreate(session.Id))
            {
                response = session.Server.Handle(body);
                if (response is null || response.ContainsKey("error"))
                {
                    DossierTelemetry.SetError(createActivity, "McpException", "initialize failed");
                    if (sessions.TryRemove(session.Id, out _))
                    {
                        session.Close("initialize_failed");
                    }

                    session = null;
                }
                else
                {
                    if (response["result"]?["protocolVersion"]?.GetValue<string>() is { } negotiated)
                    {
                        session.ProtocolVersion = negotiated;
                    }

                    session.Touch();
                }
            }
        }
        else if (isInitialize)
        {
            response = new McpServer(store).Handle(body);
        }
        else
        {
            if (ValidateSessionRequest(request, context, out var sessionId, out var protocolError) is { } errorStatus)
            {
                return;
            }

            session = TryGetSession(sessionId, touch: true);
            if (session is null)
            {
                WriteJson(context, 404, Ops.Serialize(ErrorEnvelope.Of("session_not_found", "MCP session not found or expired")));
                return;
            }

            response = session.Server.Handle(body);
        }

        if (response is null)
        {
            WriteEmpty(context, 202);
            return;
        }

        var useSse = acceptsSse && session is not null;
        var sessionHeader = isInitialize && session is not null
            ? new Dictionary<string, string> { ["Mcp-Session-Id"] = session.Id }
            : null;

        if (useSse)
        {
            var data = response.ToJsonString();
            var item = session!.AppendEvent(data);
            if (item is null)
            {
                WriteJson(context, 404, Ops.Serialize(ErrorEnvelope.Of("session_not_found", "MCP session not found or expired")));
                return;
            }

            try
            {
                var responseStream = context.Response;
                responseStream.StatusCode = 200;
                responseStream.ContentType = "text/event-stream; charset=utf-8";
                responseStream.SendChunked = true;
                responseStream.KeepAlive = true;
                responseStream.AddHeader("Cache-Control", "no-store");
                responseStream.AddHeader("X-Content-Type-Options", "nosniff");
                if (sessionHeader is not null)
                {
                    foreach (var header in sessionHeader)
                    {
                        responseStream.AddHeader(header.Key, header.Value);
                    }
                }

                await responseStream.OutputStream.WriteAsync(SseFrame(item), cancellationToken).ConfigureAwait(false);
                await responseStream.OutputStream.FlushAsync(cancellationToken).ConfigureAwait(false);
                responseStream.Close();
            }
            catch (Exception exception) when (exception is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException or OperationCanceledException or SocketException)
            {
                TryAbort(context.Response);
            }

            return;
        }

        WriteJson(context, 200, response.ToJsonString(), sessionHeader);
    }

    private async Task HandleGetAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var request = context.Request;
        if (!Accepts(request, "text/event-stream"))
        {
            WriteJson(context, 406, Ops.Serialize(ErrorEnvelope.Of("not_acceptable", "Accept must allow text/event-stream")));
            return;
        }

        if (ValidateSessionRequest(request, context, out var sessionId, out _) is { } errorStatus)
        {
            return;
        }

        var lastEventIdText = request.Headers["Last-Event-ID"];
        long? lastEventId = null;
        if (!string.IsNullOrWhiteSpace(lastEventIdText))
        {
            if (!long.TryParse(lastEventIdText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsedId))
            {
                WriteJson(context, 400, Ops.Serialize(ErrorEnvelope.Of("invalid_last_event_id", "Last-Event-ID must be a non-negative integer")));
                return;
            }

            lastEventId = parsedId;
        }

        var session = TryGetSession(sessionId, touch: true);
        if (session is null)
        {
            WriteJson(context, 404, Ops.Serialize(ErrorEnvelope.Of("session_not_found", "MCP session not found or expired")));
            return;
        }

        using var streamActivity = DossierTelemetry.StartSseStream(session.Id);
        if (lastEventId is { } resumedFrom)
        {
            streamActivity?.SetTag("mcp.sse.resumed_from", resumedFrom);
        }

        var sent = 0;
        try
        {
            var response = context.Response;
            response.StatusCode = 200;
            response.ContentType = "text/event-stream; charset=utf-8";
            response.SendChunked = true;
            response.KeepAlive = true;
            response.AddHeader("Cache-Control", "no-store");
            response.AddHeader("X-Content-Type-Options", "nosniff");

            var output = response.OutputStream;
            await output.WriteAsync(Encoding.UTF8.GetBytes(": connected\n\n"), cancellationToken).ConfigureAwait(false);
            await output.FlushAsync(cancellationToken).ConfigureAwait(false);

            var cursor = lastEventId ?? session.CurrentEventId;
            while (!cancellationToken.IsCancellationRequested && !session.IsClosed)
            {
                var pending = session.GetEventsAfter(cursor);
                if (pending.Count > 0)
                {
                    foreach (var item in pending)
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            break;
                        }

                        await output.WriteAsync(SseFrame(item), cancellationToken).ConfigureAwait(false);
                        cursor = item.Id;
                        sent++;
                        session.Touch();
                    }

                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                    continue;
                }

                var signaled = await session.WaitForEventAsync(cursor, options.SseKeepaliveInterval, cancellationToken).ConfigureAwait(false);
                if (!signaled)
                {
                    await output.WriteAsync(Encoding.UTF8.GetBytes(": keepalive\n\n"), cancellationToken).ConfigureAwait(false);
                    await output.FlushAsync(cancellationToken).ConfigureAwait(false);
                    session.Touch();
                }
            }

            streamActivity?.SetTag("mcp.sse.events_sent", sent);
        }
        catch (OperationCanceledException)
        {
            DossierTelemetry.SetError(streamActivity, "OperationCanceledException", "SSE stream canceled");
            TryAbort(context.Response);
        }
        catch (Exception exception) when (exception is IOException or HttpListenerException or ObjectDisposedException or InvalidOperationException or SocketException)
        {
            DossierTelemetry.SetError(streamActivity, exception.GetType().Name, "SSE stream ended with a write failure");
            TryAbort(context.Response);
        }
        finally
        {
            try
            {
                context.Response.Close();
            }
            catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or HttpListenerException)
            {
            }
        }
    }

    private void HandleDelete(HttpListenerContext context)
    {
        var request = context.Request;
        if (ValidateSessionRequest(request, context, out var sessionId, out _) is { } errorStatus)
        {
            return;
        }

        if (string.IsNullOrEmpty(sessionId) || !sessions.TryRemove(sessionId, out var session))
        {
            WriteJson(context, 404, Ops.Serialize(ErrorEnvelope.Of("session_not_found", "MCP session not found or expired")));
            return;
        }

        session.Close("client_delete");
        WriteEmpty(context, 200);
    }

    /// <summary>
    /// Validates the session header (400 when missing) and MCP-Protocol-Version header (400 when
    /// present and unsupported). Returns non-null HTTP status when it already wrote an error response.
    /// </summary>
    private int? ValidateSessionRequest(HttpListenerRequest request, HttpListenerContext context, out string? sessionId, out string? error)
    {
        sessionId = request.Headers["Mcp-Session-Id"];
        error = null;
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            WriteJson(context, 400, Ops.Serialize(ErrorEnvelope.Of("missing_session", "Mcp-Session-Id header is required")));
            error = "missing_session";
            return 400;
        }

        var version = request.Headers["MCP-Protocol-Version"];
        if (!string.IsNullOrWhiteSpace(version) && !McpServer.IsSupportedVersion(version.Trim()))
        {
            WriteJson(context, 400, Ops.Serialize(ErrorEnvelope.Of("unsupported_protocol_version", "unsupported MCP-Protocol-Version")));
            error = "unsupported_protocol_version";
            return 400;
        }

        return null;
    }

    private static bool Accepts(HttpListenerRequest request, string mediaType)
    {
        var header = request.Headers["Accept"];
        if (string.IsNullOrWhiteSpace(header))
        {
            return true;
        }

        var type = mediaType.Split('/')[0];
        foreach (var raw in header.Split(','))
        {
            var part = raw.Trim();
            if (part.Length == 0)
            {
                continue;
            }

            var segments = part.Split(';');
            var range = segments[0].Trim();
            var quality = 1.0;
            for (var i = 1; i < segments.Length; i++)
            {
                var parameter = segments[i].Trim();
                if (parameter.StartsWith("q=", StringComparison.OrdinalIgnoreCase)
                    && double.TryParse(parameter[2..].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var q))
                {
                    quality = q;
                }
            }

            if (quality <= 0)
            {
                continue;
            }

            if (range == "*/*"
                || range.Equals(mediaType, StringComparison.OrdinalIgnoreCase)
                || range.Equals(type + "/*", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static string BuildChallenge(McpAuthResult auth)
    {
        var builder = new StringBuilder("Bearer realm=\"dossier\"");
        if (auth.ErrorCode is { } code)
        {
            builder.Append(", error=\"").Append(Escape(code)).Append('"');
        }

        if (auth.ErrorDescription is { } description)
        {
            builder.Append(", error_description=\"").Append(Escape(description)).Append('"');
        }

        return builder.ToString();
    }

    private static string Escape(string value) =>
        value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);

    private static byte[] SseFrame(McpSseEvent item)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"id: {item.Id}\nevent: message\ndata: {item.Data}\n\n");
        return Encoding.UTF8.GetBytes(text);
    }

    private static void WriteJson(HttpListenerContext context, int status, string body, Dictionary<string, string>? headers = null) =>
        Write(context, status, "application/json; charset=utf-8", body, headers);

    private static void WriteEmpty(HttpListenerContext context, int status) =>
        Write(context, status, null, string.Empty, null);

    private static void Write(HttpListenerContext context, int status, string? contentType, string body, Dictionary<string, string>? headers)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var response = context.Response;
        response.StatusCode = status;
        if (contentType is not null)
        {
            response.ContentType = contentType;
        }

        response.ContentLength64 = bytes.Length;
        response.AddHeader("Cache-Control", "no-store");
        response.AddHeader("X-Content-Type-Options", "nosniff");
        if (headers is not null)
        {
            foreach (var header in headers)
            {
                response.AddHeader(header.Key, header.Value);
            }
        }

        if (bytes.Length > 0)
        {
            response.OutputStream.Write(bytes, 0, bytes.Length);
        }

        response.Close();
    }

    private static void TryAbort(HttpListenerResponse response)
    {
        try
        {
            response.Abort();
        }
        catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or HttpListenerException)
        {
        }
    }
}
