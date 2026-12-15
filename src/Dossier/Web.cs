using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Dossier;

public sealed class WebServerOptions
{
    /// <summary>IP address to bind; loopback by default. Non-loopback requires <see cref="Auth"/>.</summary>
    public string BindAddress { get; init; } = "127.0.0.1";
    public McpAuthOptions? Auth { get; init; }
}

/// <summary>
/// Web UI, <c>/api/*</c> JSON endpoints and the stateless Streamable HTTP MCP endpoint at
/// <c>/mcp</c>, hosted on Kestrel. Defaults to loopback (127.0.0.1; <c>localhost</c> resolves to
/// loopback addresses too). Every request on a loopback bind whose Host header is not called
/// 127.0.0.1, localhost or [::1] for the serve port is refused (DNS-rebinding protection).
/// </summary>
public sealed class WebServer : IDisposable
{
    /// <summary>Concurrent event streams per server; the next one gets <c>503 busy</c>.</summary>
    private const int MaxEventStreams = 8;

    /// <summary>Journal rows per <c>changes</c> frame.</summary>
    private const int ChangePageSize = 200;

    /// <summary>Journal rows one tick may deliver before the client is told to reset instead.</summary>
    private const int ChangeDrainCap = 5000;

    private static readonly TimeSpan DefaultRevisionPollInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan DefaultKeepaliveInterval = TimeSpan.FromSeconds(5);

    /// <summary>The SSE preamble: EventSource reconnects after one second.</summary>
    private static readonly byte[] RetryFrame = Encoding.UTF8.GetBytes("retry: 1000\n\n");

    /// <summary>A comment line long enough to keep idle proxies from closing the stream.</summary>
    private static readonly byte[] KeepaliveFrame = Encoding.UTF8.GetBytes(": keepalive " + new string(' ', 1024) + "\n\n");

    private readonly DossierStore store;
    private readonly WebServerOptions options;
    private readonly IPAddress bindAddress;
    private readonly bool loopbackOnly;
    private readonly IPAddress? extraLocalhostAddress;
    private readonly TimeSpan revisionPollInterval;
    private readonly CancellationTokenSource shutdown = new();
    private readonly ConcurrentDictionary<Task, byte> handlers = new();

    private readonly object revisionLock = new();
    private long revision;
    private TaskCompletionSource revisionChanged = NewSignal();

    private WebApplication? app;
    private Task? poller;
    private int openStreams;
    private int stopped;
    private int disposed;

    /// <param name="revisionPollInterval">
    /// How often the background poller reads <see cref="DossierStore.Revision"/>. Short values keep tests
    /// fast; the default is what a person running <c>dossier serve</c> gets.
    /// </param>
    public WebServer(DossierStore store, int port, TimeSpan? revisionPollInterval = null, WebServerOptions? options = null)
    {
        this.store = store;
        this.revisionPollInterval = revisionPollInterval ?? DefaultRevisionPollInterval;
        this.options = options ?? new WebServerOptions();
        if (!IPAddress.TryParse(this.options.BindAddress, out var parsedBind))
        {
            throw new ArgumentException($"--bind must be an IP address, got \"{this.options.BindAddress}\"");
        }

        if (this.options.Auth is { } auth && auth.Validate() is { } authError)
        {
            throw new InvalidOperationException(authError);
        }

        bindAddress = parsedBind;
        loopbackOnly = IPAddress.IsLoopback(bindAddress);

        if (!loopbackOnly && this.options.Auth is null)
        {
            throw new InvalidOperationException(
                $"refusing to bind to non-loopback address {bindAddress} without MCP bearer authentication; configure --issuer and --audience (or DOSSIER_MCP_ISSUER and DOSSIER_MCP_AUDIENCE)");
        }

        if (bindAddress.Equals(IPAddress.Loopback))
        {
            var localhost = ResolveLocalhost();
            if (ShouldAddLocalhostPrefix(localhost, CanBind) && !localhost[0].Equals(bindAddress))
            {
                extraLocalhostAddress = localhost[0];
            }
            else if (!ShouldAddLocalhostPrefix(localhost, CanBind))
            {
                Console.Error.WriteLine("warning: 'localhost' is not served (it does not resolve solely to bindable loopback addresses); serving 127.0.0.1 only");
            }
        }
        else if (bindAddress.Equals(IPAddress.IPv6Loopback))
        {
            var localhost = ResolveLocalhost();
            if (!ShouldAddLocalhostPrefix(localhost, CanBind))
            {
                throw new InvalidOperationException("refusing to bind to [::1]: localhost does not resolve to a bindable loopback address");
            }

            if (!localhost[0].Equals(bindAddress))
            {
                extraLocalhostAddress = localhost[0];
            }
        }

        Port = port;
    }

    private static IPAddress[] ResolveLocalhost()
    {
        try
        {
            return Dns.GetHostAddresses("localhost");
        }
        catch (Exception exception) when (exception is SocketException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>
    /// Registers the <c>localhost</c> address only when the name is safe and usable: it resolved to
    /// at least one address, every address is loopback, and the first address can actually be bound.
    /// </summary>
    internal static bool ShouldAddLocalhostPrefix(IPAddress[] addresses, Func<IPAddress, bool> canBind) =>
        addresses.Length > 0 && addresses.All(IPAddress.IsLoopback) && canBind(addresses[0]);

    private static bool CanBind(IPAddress address) => CanBind(address, CreateSocket);

    private static Socket CreateSocket(IPAddress address) => new(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);

    internal static bool CanBind(IPAddress address, Func<IPAddress, Socket> createSocket)
    {
        Socket? socket = null;
        try
        {
            socket = createSocket(address);
            socket.Bind(new IPEndPoint(address, 0));
            return true;
        }
        catch (Exception exception) when (exception is SocketException or PlatformNotSupportedException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            socket?.Dispose();
        }
    }

    /// <summary>
    /// Checks the raw Host header: loopback name (localhost, 127.0.0.1, [::1]) with the serve port
    /// or no port. A missing Host (HTTP/1.0) is accepted because the sockets are loopback-bound.
    /// </summary>
    internal static bool IsLoopbackHost(string? hostHeader, int port)
    {
        if (string.IsNullOrEmpty(hostHeader))
        {
            return true;
        }

        string name = hostHeader;
        string? portText = null;
        if (hostHeader.StartsWith('['))
        {
            var close = hostHeader.IndexOf(']');
            if (close < 0)
            {
                return false;
            }

            name = hostHeader[..(close + 1)];
            var rest = hostHeader[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':')
                {
                    return false;
                }

                portText = rest[1..];
            }
        }
        else
        {
            var colon = hostHeader.IndexOf(':');
            if (colon >= 0)
            {
                name = hostHeader[..colon];
                portText = hostHeader[(colon + 1)..];
            }
        }

        if (portText is not null && !(int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) && parsed == port))
        {
            return false;
        }

        return name.Equals("localhost", StringComparison.OrdinalIgnoreCase) || name == "127.0.0.1" || name == "[::1]";
    }

    private bool IsAllowedHost(string? hostHeader, int port) => !loopbackOnly || IsLoopbackHost(hostHeader, port);

    public int Port { get; private set; }

    /// <summary>Test seam: the counter read behind the poller.</summary>
    internal Func<long>? RevisionReader { get; set; }

    /// <summary>Test seam: the journal read behind an event stream.</summary>
    internal Func<long, int, ChangesPage>? ChangesReader { get; set; }

    /// <summary>How long an idle stream waits before writing a keepalive comment.</summary>
    internal TimeSpan KeepaliveInterval { get; set; } = DefaultKeepaliveInterval;

    public void Start()
    {
        DossierTelemetry.EnsureRedactionListener();
        revision = ReadRevision();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.Listen(bindAddress, Port);
            if (extraLocalhostAddress is { } extra)
            {
                kestrel.Listen(extra, Port);
            }
        });

        if (options.Auth is { } auth)
        {
            McpAuthConfiguration.AddMcpAuth(builder.Services, auth);
        }

        builder.Services
            .AddMcpServer(DossierMcp.ConfigureOptions)
            .WithHttpTransport(transport => transport.SessionMode = ModelContextProtocol.AspNetCore.HttpServerSessionMode.Stateless)
            .WithDossier(store, Environment.GetEnvironmentVariable("DOSSIER_AGENT"));

        var application = builder.Build();
        app = application;

        application.Use(async (context, next) =>
        {
            if (!IsAllowedHost(context.Request.Headers.Host.ToString(), Port))
            {
                await WriteAsync(context, 421, "application/json", Ops.Serialize(ErrorEnvelope.Of("invalid_host", "host not allowed")));
                return;
            }

            await next().ConfigureAwait(false);
        });

        if (options.Auth is not null)
        {
            application.UseAuthentication();
            application.Use(async (context, next) =>
            {
                if (context.User.Identity?.IsAuthenticated != true)
                {
                    await context.ChallengeAsync().ConfigureAwait(false);
                    return;
                }

                await next().ConfigureAwait(false);
            });
        }

        application.Use(async (context, next) =>
        {
            if (context.Request.Path == "/mcp")
            {
                await next().ConfigureAwait(false);
                return;
            }

            await HandleWebAsync(context).ConfigureAwait(false);
        });

        application.MapMcp("/mcp");
        application.Start();
        poller = Task.Run(PollRevisionAsync);
    }

    public void Stop()
    {
        if (Interlocked.Exchange(ref stopped, 1) != 0)
        {
            return;
        }

        try
        {
            shutdown.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        if (app is { } application)
        {
            try
            {
                application.StopAsync(new CancellationTokenSource(TimeSpan.FromSeconds(2)).Token).GetAwaiter().GetResult();
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or InvalidOperationException)
            {
            }
        }

        try
        {
            poller?.Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
    }

    public void Dispose()
    {
        Stop();
        if (Interlocked.Exchange(ref disposed, 1) == 0)
        {
            if (app is { } application)
            {
                try
                {
                    application.DisposeAsync().AsTask().GetAwaiter().GetResult();
                }
                catch (Exception exception) when (exception is ObjectDisposedException or InvalidOperationException or IOException)
                {
                }
            }

            shutdown.Dispose();
        }
    }

    private async Task HandleWebAsync(HttpContext context)
    {
        var request = context.Request;
        if (request.Method != "GET")
        {
            await WriteAsync(context, 405, "application/json", Ops.Serialize(ErrorEnvelope.Of("read_only", "GET only"))).ConfigureAwait(false);
            return;
        }

        var query = request.Query;
        string? Q(string name) => query.TryGetValue(name, out var values) && values.Count > 0 && !string.IsNullOrEmpty(values[0]) ? values[0] : null;

        try
        {
            switch (request.Path.Value)
            {
                case "/":
                    await WriteAsync(context, 200, "text/html; charset=utf-8", IndexHtml()).ConfigureAwait(false);
                    break;

                case "/api/revision":
                    await WriteAsync(context, 200, "application/json", Ops.Serialize(new RevisionResponse(store.Revision()))).ConfigureAwait(false);
                    break;

                case "/api/events":
                    await StreamEventsAsync(context).ConfigureAwait(false);
                    break;

                case "/api/changes":
                    await WriteAsync(context, 200, "application/json", ReadChangesPage(Q("since"), Q("limit"), Q("last"), Q("subject"))).ConfigureAwait(false);
                    break;

                case "/api/search":
                    await WriteAsync(context, 200, "application/json", Ops.Search(store, new SearchRequest
                    {
                        Q = Q("q"),
                        Subject = Q("subject"),
                        Kind = Q("kind"),
                        Key = Q("key"),
                        Tag = Q("tag"),
                        Actor = Q("actor"),
                        Status = Q("status"),
                        Since = Q("since"),
                        RefTarget = Q("ref_target"),
                        Direction = Q("direction"),
                        Cursor = Q("cursor"),
                        Limit = Q("limit") is { } limit ? int.Parse(limit) : null,
                    })).ConfigureAwait(false);
                    break;

                case "/api/compile":
                    if (Q("subject") is not { } subject)
                    {
                        await WriteAsync(context, 400, "application/json", Ops.Serialize(ErrorEnvelope.Of("invalid_request", "subject is required"))).ConfigureAwait(false);
                        break;
                    }

                    await WriteAsync(context, 200, Q("format") == "markdown" ? "text/markdown; charset=utf-8" : "application/json", Ops.Compile(store, new CompileRequest
                    {
                        Subject = subject,
                        Budget = Q("budget") is { } budget ? int.Parse(budget) : null,
                        Depth = Q("depth"),
                        Order = Q("order"),
                        Descendants = Q("descendants") is "true" or "1" ? true : null,
                        Needs = query.TryGetValue("need", out var needs) ? needs.Select(value => value ?? string.Empty).ToList() : null,
                        Rank = Q("recency") is { } recency
                            ? new RankOptions { Recency = double.Parse(recency, CultureInfo.InvariantCulture) }
                            : null,
                        Format = Q("format"),
                        BudgetMode = Q("budget_mode"),
                    })).ConfigureAwait(false);
                    break;

                case "/api/graph":
                    await WriteAsync(context, 200, "application/json", Ops.Graph(store, GraphRequest.FromQuery(Q("subject"), Q("depth"), Q("facts"), Q("max_nodes")))).ConfigureAwait(false);
                    break;

                case "/api/subjects":
                    await WriteAsync(context, 200, "application/json", Ops.Subjects(store)).ConfigureAwait(false);
                    break;

                case "/api/fact":
                    await WriteAsync(context, 200, "application/json", Ops.GetFact(store, Q("id") ?? throw new DossierRequestException("invalid_request", "id is required"))).ConfigureAwait(false);
                    break;

                case "/app.js" or "/graph.js" or "/feed.js":
                    await WriteAsync(context, 200, "text/javascript; charset=utf-8", Asset(request.Path.Value!)).ConfigureAwait(false);
                    break;

                default:
                    await WriteAsync(context, 404, "application/json", Ops.Serialize(ErrorEnvelope.Of("not_found", "not found"))).ConfigureAwait(false);
                    break;
            }
        }
        catch (DossierRequestException exception)
        {
            var status = exception.Code is "subject_not_found" or "fact_not_found" ? 404 : 400;
            await WriteAsync(context, status, "application/json", Ops.Serialize(ErrorEnvelope.Of(exception.Code, exception.Message))).ConfigureAwait(false);
        }
        catch (FormatException exception)
        {
            await WriteAsync(context, 400, "application/json", Ops.Serialize(ErrorEnvelope.Of("invalid_request", exception.Message))).ConfigureAwait(false);
        }
    }

    private string ReadChangesPage(string? since, string? limit, string? last, string? subject)
    {
        var style = NumberStyles.Integer;
        var culture = CultureInfo.InvariantCulture;

        int? count = null;
        if (limit is not null)
        {
            if (!int.TryParse(limit, style, culture, out var parsed))
            {
                throw new DossierRequestException("invalid_request", "limit must be an integer");
            }

            count = parsed;
        }

        int? newest = null;
        if (last is not null)
        {
            if (!int.TryParse(last, style, culture, out var parsed))
            {
                throw new DossierRequestException("invalid_request", "last must be an integer");
            }

            newest = parsed;
        }

        long? cursor = null;
        if (since is not null)
        {
            if (!long.TryParse(since, style, culture, out var parsed))
            {
                throw new DossierRequestException("invalid_request", "since must be a non-negative integer");
            }

            cursor = parsed;
        }

        return Ops.Changes(store, new ChangesRequest { Since = cursor, Last = newest, Limit = count, Subject = subject });
    }

    private async Task StreamEventsAsync(HttpContext context)
    {
        if (Interlocked.Increment(ref openStreams) > MaxEventStreams)
        {
            Interlocked.Decrement(ref openStreams);
            await WriteAsync(context, 503, "application/json", Ops.Serialize(ErrorEnvelope.Of("busy", $"at most {MaxEventStreams} live event streams"))).ConfigureAwait(false);
            return;
        }

        try
        {
            var request = context.Request;
            var response = context.Response;
            response.StatusCode = 200;
            response.ContentType = "text/event-stream; charset=utf-8";
            response.Headers.CacheControl = "no-store";
            response.Headers.ContentSecurityPolicy = ContentSecurityPolicy;
            response.Headers["X-Content-Type-Options"] = "nosniff";

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token, context.RequestAborted);
            var token = linked.Token;
            var output = response.Body;

            long sent;
            Task changed;
            lock (revisionLock)
            {
                sent = revision;
                changed = revisionChanged.Task;
            }

            var journal = ReadResumePoint(request, sent);
            var journalBehind = false;

            await output.WriteAsync(RetryFrame, token).ConfigureAwait(false);
            await output.FlushAsync(token).ConfigureAwait(false);
            await WriteRevisionAsync(output, sent, token).ConfigureAwait(false);
            (journal, journalBehind) = await DrainChangesAsync(output, sent, journal, token).ConfigureAwait(false);

            while (!token.IsCancellationRequested)
            {
                try
                {
                    await changed.WaitAsync(KeepaliveInterval, token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    await output.WriteAsync(KeepaliveFrame, token).ConfigureAwait(false);
                    await output.FlushAsync(token).ConfigureAwait(false);
                    if (journalBehind)
                    {
                        (journal, journalBehind) = await DrainChangesAsync(output, sent, journal, token).ConfigureAwait(false);
                    }

                    continue;
                }

                long current;
                lock (revisionLock)
                {
                    current = revision;
                    changed = revisionChanged.Task;
                }

                var advanced = current != sent;
                if (advanced)
                {
                    sent = current;
                    await WriteRevisionAsync(output, sent, token).ConfigureAwait(false);
                }

                if (advanced || journalBehind)
                {
                    (journal, journalBehind) = await DrainChangesAsync(output, sent, journal, token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or ObjectDisposedException or InvalidOperationException or SocketException)
        {
            context.Abort();
        }
        finally
        {
            Interlocked.Decrement(ref openStreams);
        }
    }

    private static long ReadResumePoint(HttpRequest request, long current)
    {
        var style = NumberStyles.Integer;
        var culture = CultureInfo.InvariantCulture;
        var header = request.Headers["Last-Event-ID"].ToString();
        if (long.TryParse(header, style, culture, out var resumed) && resumed >= 0)
        {
            return resumed;
        }

        var query = request.Query["since"];
        var since = query.Count > 0 ? query[0] : null;
        return long.TryParse(since, style, culture, out var fromQuery) && fromQuery >= 0 ? fromQuery : current;
    }

    private async Task<(long Journal, bool Behind)> DrainChangesAsync(Stream output, long revision, long journal, CancellationToken token)
    {
        var drained = 0;
        while (drained < ChangeDrainCap)
        {
            ChangesPage page;
            try
            {
                page = ChangesReader is { } reader ? reader(journal, ChangePageSize) : store.ReadChanges(journal, ChangePageSize);
            }
            catch (Exception)
            {
                return (journal, true);
            }

            if (page.Reset)
            {
                await WriteResetAsync(output, revision, token).ConfigureAwait(false);
                return (revision, false);
            }

            if (page.Changes.Count == 0)
            {
                return (journal, false);
            }

            await WriteChangesAsync(output, page, token).ConfigureAwait(false);
            journal = page.Next;
            drained += page.Changes.Count;

            if (!page.Truncated)
            {
                return (journal, false);
            }

            if (drained >= ChangeDrainCap)
            {
                await WriteResetAsync(output, revision, token).ConfigureAwait(false);
                return (revision, false);
            }
        }

        return (journal, false);
    }

    private static async Task WriteRevisionAsync(Stream output, long value, CancellationToken token)
    {
        var frame = Encoding.UTF8.GetBytes($"event: revision\ndata: {value.ToString(CultureInfo.InvariantCulture)}\n\n");
        await output.WriteAsync(frame, token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task WriteChangesAsync(Stream output, ChangesPage page, CancellationToken token)
    {
        var cursor = page.Next.ToString(CultureInfo.InvariantCulture);
        var frame = Encoding.UTF8.GetBytes($"id: {cursor}\nevent: changes\ndata: {Ops.Serialize(page)}\n\n");
        await output.WriteAsync(frame, token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
    }

    private static async Task WriteResetAsync(Stream output, long revision, CancellationToken token)
    {
        var value = revision.ToString(CultureInfo.InvariantCulture);
        var frame = Encoding.UTF8.GetBytes($"id: {value}\nevent: reset\ndata: {value}\n\n");
        await output.WriteAsync(frame, token).ConfigureAwait(false);
        await output.FlushAsync(token).ConfigureAwait(false);
    }

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    private async Task PollRevisionAsync()
    {
        var token = shutdown.Token;
        while (!token.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(revisionPollInterval, token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            long value;
            try
            {
                value = RevisionReader is { } reader ? reader() : store.Revision();
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (Exception)
            {
                continue;
            }

            TaskCompletionSource? signal = null;
            lock (revisionLock)
            {
                if (value != revision)
                {
                    revision = value;
                    signal = revisionChanged;
                    revisionChanged = NewSignal();
                }
            }

            signal?.TrySetResult();
        }
    }

    private long ReadRevision()
    {
        try
        {
            return store.Revision();
        }
        catch (Exception exception) when (exception is SqliteException or ObjectDisposedException)
        {
            return 0;
        }
    }

    private static string IndexHtml() => Asset("/");

    private static readonly Dictionary<string, string> Assets = new(StringComparer.Ordinal)
    {
        ["/"] = "index.html",
        ["/app.js"] = "app.js",
        ["/graph.js"] = "graph.js",
        ["/feed.js"] = "feed.js",
    };

    private static readonly ConcurrentDictionary<string, string> AssetCache = new(StringComparer.Ordinal);

    private static string Asset(string path) => AssetCache.GetOrAdd(path, static key =>
    {
        var name = Assets[key];
        using var stream = typeof(WebServer).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"{name} resource missing");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });

    private const string ContentSecurityPolicy =
        "default-src 'none'; script-src 'self'; style-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    private static async Task WriteAsync(HttpContext context, int status, string? contentType, string body)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        var response = context.Response;
        response.StatusCode = status;
        if (contentType is not null)
        {
            response.ContentType = contentType;
        }

        response.Headers.ContentSecurityPolicy = ContentSecurityPolicy;
        response.Headers["X-Content-Type-Options"] = "nosniff";
        response.ContentLength = bytes.Length;
        if (bytes.Length > 0 && !HttpMethods.IsHead(context.Request.Method))
        {
            await response.Body.WriteAsync(bytes, context.RequestAborted).ConfigureAwait(false);
        }
    }
}
