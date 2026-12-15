using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace Dossier.Tests;

internal sealed record TestSseFrame(string? Name, string? Id, List<string> Data)
{
    public string Text => string.Join("\n", Data);

    public JsonElement Json => JsonDocument.Parse(Text).RootElement.Clone();
}

internal static class TestSse
{
    /// <summary>Reads complete SSE frames until <paramref name="wanted"/> arrived, skipping comments.</summary>
    public static async Task<List<TestSseFrame>> ReadFramesAsync(StreamReader reader, int wanted, CancellationToken token)
    {
        var frames = new List<TestSseFrame>();
        string? name = null;
        string? id = null;
        var data = new List<string>();
        while (frames.Count < wanted)
        {
            var line = await reader.ReadLineAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(20), token);
            if (line is null)
            {
                throw new InvalidOperationException($"the stream ended after {frames.Count} of {wanted} frames");
            }

            if (line.Length == 0)
            {
                if (name is not null || id is not null || data.Count > 0)
                {
                    frames.Add(new TestSseFrame(name, id, data));
                    name = null;
                    id = null;
                    data = new List<string>();
                }

                continue;
            }

            if (line.StartsWith(':'))
            {
                continue;
            }

            var colon = line.IndexOf(':');
            var field = colon < 0 ? line : line[..colon];
            var value = colon < 0 ? string.Empty : line[(colon + 1)..].TrimStart(' ');
            switch (field)
            {
                case "event":
                    name = value;
                    break;
                case "id":
                    id = value;
                    break;
                case "data":
                    data.Add(value);
                    break;
            }
        }

        return frames;
    }
}

internal static class TestMcpHttp
{
    public static HttpClient Client(WebServer server) =>
        new() { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}/"), Timeout = TimeSpan.FromSeconds(30) };

    public static HttpRequestMessage Post(
        string? body,
        string? sessionId = null,
        string accept = "application/json, text/event-stream",
        string? protocolVersion = "2025-06-18",
        string contentType = "application/json",
        string? traceparent = null,
        string? tracestate = null,
        string? authorization = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "mcp")
        {
            Content = new StringContent(body ?? string.Empty, Encoding.UTF8, contentType),
        };
        request.Headers.TryAddWithoutValidation("Accept", accept);
        if (sessionId is not null)
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        if (protocolVersion is not null)
        {
            request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", protocolVersion);
        }

        if (traceparent is not null)
        {
            request.Headers.TryAddWithoutValidation("traceparent", traceparent);
        }

        if (tracestate is not null)
        {
            request.Headers.TryAddWithoutValidation("tracestate", tracestate);
        }

        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        return request;
    }

    public static HttpRequestMessage Request(
        HttpMethod method,
        string? sessionId = null,
        string? accept = null,
        string? lastEventId = null,
        string? traceparent = null,
        string? authorization = null)
    {
        var request = new HttpRequestMessage(method, "mcp");
        if (sessionId is not null)
        {
            request.Headers.TryAddWithoutValidation("Mcp-Session-Id", sessionId);
        }

        if (accept is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept", accept);
        }

        if (lastEventId is not null)
        {
            request.Headers.TryAddWithoutValidation("Last-Event-ID", lastEventId);
        }

        if (traceparent is not null)
        {
            request.Headers.TryAddWithoutValidation("traceparent", traceparent);
        }

        if (authorization is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", authorization);
        }

        return request;
    }

    public static string InitializeBody(string protocolVersion = "2025-06-18", string clientName = "http-test") =>
        JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = 1,
            method = "initialize",
            @params = new
            {
                protocolVersion,
                capabilities = new { },
                clientInfo = new { name = clientName, version = "0" },
            },
        });

    public static string CallBody(int id, string method, object? parameters = null) =>
        JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters });

    /// <summary>Reads one JSON-RPC response body from either a plain JSON or an SSE response.</summary>
    public static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response)
    {
        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            using var stream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var frames = await TestSse.ReadFramesAsync(reader, 1, cts.Token);
            return JsonDocument.Parse(frames[0].Text).RootElement.Clone();
        }

        return JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
    }
}

internal sealed class TestRsaKey : IDisposable
{
    public TestRsaKey(string kid)
    {
        Kid = kid;
        Rsa = RSA.Create(2048);
    }

    public string Kid { get; }

    public RSA Rsa { get; }

    public string JwksEntry
    {
        get
        {
            var key = JsonWebKeyConverter.ConvertFromRSASecurityKey(new RsaSecurityKey(Rsa) { KeyId = Kid });
            return JsonSerializer.Serialize(new
            {
                kty = "RSA",
                use = "sig",
                kid = Kid,
                alg = "RS256",
                n = key.N,
                e = key.E,
            });
        }
    }

    public string Sign(
        string issuer,
        string audience,
        string? subject = "user-1",
        string? scope = null,
        string? role = null,
        DateTime? expires = null,
        string? issuerOverride = null,
        string? audienceOverride = null,
        string? keyIdOverride = null,
        string? azp = null,
        string? appid = null,
        string? clientId = null)
    {
        var claims = new List<Claim>();
        if (subject is not null)
        {
            claims.Add(new Claim("sub", subject));
        }

        if (azp is not null)
        {
            claims.Add(new Claim("azp", azp));
        }

        if (appid is not null)
        {
            claims.Add(new Claim("appid", appid));
        }

        if (clientId is not null)
        {
            claims.Add(new Claim("client_id", clientId));
        }

        if (scope is not null)
        {
            claims.Add(new Claim("scope", scope));
        }

        if (role is not null)
        {
            claims.Add(new Claim("roles", role));
        }

        var descriptor = new SecurityTokenDescriptor
        {
            Issuer = issuerOverride ?? issuer,
            Audience = audienceOverride ?? audience,
            NotBefore = DateTime.UtcNow.AddMinutes(-1),
            Expires = expires ?? DateTime.UtcNow.AddMinutes(5),
            Subject = new ClaimsIdentity(claims),
            SigningCredentials = new SigningCredentials(
                new RsaSecurityKey(Rsa) { KeyId = keyIdOverride ?? Kid },
                SecurityAlgorithms.RsaSha256),
        };
        return new JsonWebTokenHandler().CreateToken(descriptor);
    }

    public void Dispose() => Rsa.Dispose();
}

/// <summary>
/// Tiny loopback OIDC discovery + JWKS HTTP server for auth tests. TcpListener on port 0 gives an
/// ephemeral port without external network access.
/// </summary>
internal sealed class OidcTestServer : IDisposable
{
    private readonly TcpListener listener;
    private readonly CancellationTokenSource cancellation = new();
    private readonly Task loop;
    private readonly object gate = new();
    private readonly List<TestRsaKey> keys = new();
    private string pathPrefix = "/oidc";
    private int jwksRequests;

    public OidcTestServer(bool withKey = true)
    {
        listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        Issuer = $"http://127.0.0.1:{port}{pathPrefix}";
        if (withKey)
        {
            keys.Add(new TestRsaKey("k1"));
        }

        loop = Task.Run(() => AcceptLoopAsync(cancellation.Token));
    }

    public string Issuer { get; }

    public string Audience { get; set; } = "dossier";

    public string? MetadataIssuerOverride { get; set; }

    public bool FailJwks { get; set; }

    public bool FailDiscovery { get; set; }

    public int JwksRequests => Volatile.Read(ref jwksRequests);

    public string JwksJson
    {
        get
        {
            lock (gate)
            {
                return "{\"keys\":[" + string.Join(",", keys.Select(key => key.JwksEntry)) + "]}";
            }
        }
    }

    public void SetKeys(params TestRsaKey[] newKeys)
    {
        lock (gate)
        {
            keys.Clear();
            keys.AddRange(newKeys);
        }
    }

    public void AddKey(TestRsaKey key)
    {
        lock (gate)
        {
            keys.Add(key);
        }
    }

    public string Sign(
        TestRsaKey key,
        string? scope = null,
        string? role = null,
        DateTime? expires = null,
        string? issuerOverride = null,
        string? audienceOverride = null,
        string? keyIdOverride = null,
        string? subject = "user-1",
        string? azp = null,
        string? appid = null,
        string? clientId = null) =>
        key.Sign(Issuer, Audience, subject: subject, scope: scope, role: role, expires: expires,
            issuerOverride: issuerOverride, audienceOverride: audienceOverride, keyIdOverride: keyIdOverride,
            azp: azp, appid: appid, clientId: clientId);

    private async Task AcceptLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(token);
            }
            catch (Exception exception) when (exception is OperationCanceledException or ObjectDisposedException or SocketException)
            {
                return;
            }

            _ = Task.Run(() => ServeClientAsync(client, token), token);
        }
    }

    private async Task ServeClientAsync(TcpClient client, CancellationToken token)
    {
        using (client)
        {
            try
            {
                var stream = client.GetStream();
                var buffer = new byte[4096];
                var read = await stream.ReadAsync(buffer, token);
                if (read <= 0)
                {
                    return;
                }

                var text = Encoding.ASCII.GetString(buffer, 0, read);
                var firstLine = text.Split("\r\n", 2)[0];
                var parts = firstLine.Split(' ');
                var path = parts.Length > 1 ? parts[1] : string.Empty;

                int status;
                string body;
                if (path == pathPrefix + "/.well-known/openid-configuration")
                {
                    if (FailDiscovery)
                    {
                        status = 500;
                        body = "{}";
                    }
                    else
                    {
                        status = 200;
                        body = JsonSerializer.Serialize(new
                        {
                            issuer = MetadataIssuerOverride ?? Issuer,
                            jwks_uri = Issuer + "/jwks",
                        });
                    }
                }
                else if (path == pathPrefix + "/jwks")
                {
                    Interlocked.Increment(ref jwksRequests);
                    if (FailJwks)
                    {
                        status = 500;
                        body = "{}";
                    }
                    else
                    {
                        status = 200;
                        body = JwksJson;
                    }
                }
                else
                {
                    status = 404;
                    body = "{}";
                }

                var bodyBytes = Encoding.UTF8.GetBytes(body);
                var header = $"HTTP/1.1 {status} {(status == 200 ? "OK" : "Error")}\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\nConnection: close\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), token);
                await stream.WriteAsync(bodyBytes, token);
                await stream.FlushAsync(token);
            }
            catch (Exception exception) when (exception is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
        }
    }

    public void Dispose()
    {
        cancellation.Cancel();
        listener.Stop();
        try
        {
            loop.Wait(TimeSpan.FromSeconds(1));
        }
        catch (AggregateException)
        {
        }

        cancellation.Dispose();
        lock (gate)
        {
            foreach (var key in keys)
            {
                key.Dispose();
            }

            keys.Clear();
        }
    }
}

internal sealed class SpanCollector : IDisposable
{
    private readonly ActivityListener listener;
    private readonly ConcurrentQueue<ActivitySnapshot> captured = new();

    public SpanCollector(string? traceId = null)
    {
        DossierTelemetry.EnsureRedactionListener();
        TraceId = traceId;
        listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name is DossierTelemetry.SourceName or "Experimental.ModelContextProtocol" or "Microsoft.AspNetCore",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity =>
            {
                if (traceId is null || activity.TraceId.ToString() == traceId)
                {
                    captured.Enqueue(new ActivitySnapshot(activity));
                }
            },
        };
        ActivitySource.AddActivityListener(listener);
    }

    public string? TraceId { get; }

    public IReadOnlyList<ActivitySnapshot> All => captured.ToArray();

    public async Task<ActivitySnapshot> WaitForAsync(Func<ActivitySnapshot, bool> predicate, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(10));
        while (DateTime.UtcNow < deadline)
        {
            var match = captured.FirstOrDefault(predicate);
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(20);
        }

        var names = string.Join(", ", captured.Select(item => item.DisplayName));
        throw new TimeoutException($"expected span did not arrive; saw: {names}");
    }

    public void Dispose() => listener.Dispose();
}

internal sealed class ActivitySnapshot
{
    public ActivitySnapshot(Activity activity)
    {
        DisplayName = activity.DisplayName;
        Kind = activity.Kind;
        TraceId = activity.TraceId.ToString();
        SpanId = activity.SpanId.ToString();
        ParentSpanId = activity.ParentSpanId.ToString();
        Status = activity.Status;
        StatusDescription = activity.StatusDescription;
        Duration = activity.Duration;
        Tags = activity.TagObjects.ToDictionary(tag => tag.Key, tag => tag.Value);
        Events = activity.Events.Select(item => new ActivityEventSnapshot(
            item.Name,
            item.Tags?.ToDictionary(tag => tag.Key, tag => tag.Value) ?? new Dictionary<string, object?>())).ToList();
    }

    public string DisplayName { get; }
    public ActivityKind Kind { get; }
    public string TraceId { get; }
    public string SpanId { get; }
    public string ParentSpanId { get; }
    public ActivityStatusCode Status { get; }
    public string? StatusDescription { get; }
    public TimeSpan Duration { get; }
    public Dictionary<string, object?> Tags { get; }
    public List<ActivityEventSnapshot> Events { get; }

    public string? Tag(string key) => Tags.TryGetValue(key, out var value) ? value?.ToString() : null;

    /// <summary>Every string a listener can see on this span: name, status description, tags and events.</summary>
    public string SearchableText =>
        string.Join("\n",
            new[]
            {
                DisplayName,
                StatusDescription ?? string.Empty,
                Status.ToString(),
            }
            .Concat(Tags.SelectMany(pair => new[] { pair.Key, pair.Value?.ToString() ?? string.Empty }))
            .Concat(Events.SelectMany(item => new[] { item.Name }
                .Concat(item.Tags.SelectMany(pair => new[] { pair.Key, pair.Value?.ToString() ?? string.Empty })))));
}

internal sealed record ActivityEventSnapshot(string Name, Dictionary<string, object?> Tags);
