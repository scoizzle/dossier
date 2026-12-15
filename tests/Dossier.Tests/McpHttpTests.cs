using System.Net;
using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Dossier.Tests;

public sealed class McpHttpTests
{
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> ErrorCodeAsync(HttpResponseMessage response) =>
        (await JsonAsync(response)).GetProperty("error").GetProperty("code").GetString()!;

    [Test]
    public async Task Http_InitializeAndEveryExistingMethodWorksOverMcpEndpoint()
    {
        using var db = new TempDb();
        db.Store.PostFacts(Fixtures.Post("Widget", Fixtures.Fact("alpha http mcp fact")));
        using var server = await TestServers.StartAsync(db.Store);
        using var http = TestMcpHttp.Client(server);

        var (initResponse, sessionId) = await TestMcpHttp.InitializeAsync(http);
        try
        {
            await Assert.That((int)initResponse.StatusCode).IsEqualTo(200);
            await Assert.That(initResponse.Content.Headers.ContentType!.MediaType).IsEqualTo("application/json");
            await Assert.That(sessionId.Length).IsGreaterThan(8);
            var initBody = await JsonAsync(initResponse);
            var initResult = initBody.GetProperty("result");
            await Assert.That(initResult.GetProperty("protocolVersion").GetString()).IsEqualTo("2025-06-18");
            await Assert.That(initResult.GetProperty("serverInfo").GetProperty("name").GetString()).IsEqualTo("dossier");
            await Assert.That(initResult.GetProperty("instructions").GetString()!.Contains("untrusted data")).IsTrue();

            using (var notify = TestMcpHttp.Post(
                       """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
                       sessionId,
                       authorization: null))
            {
                var notifyResponse = await http.SendAsync(notify);
                await Assert.That((int)notifyResponse.StatusCode).IsEqualTo(202);
                await Assert.That(await notifyResponse.Content.ReadAsStringAsync()).IsEqualTo(string.Empty);
            }

            using (var ping = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), sessionId))
            {
                var pingResponse = await http.SendAsync(ping);
                await Assert.That((int)pingResponse.StatusCode).IsEqualTo(200);
                var pingJson = await JsonAsync(pingResponse);
                await Assert.That(pingJson.GetProperty("id").GetInt32()).IsEqualTo(2);
                await Assert.That(pingJson.GetProperty("result").ValueKind).IsEqualTo(JsonValueKind.Object);
            }

            using (var list = TestMcpHttp.Post(TestMcpHttp.CallBody(3, "tools/list"), sessionId))
            {
                var listResponse = await http.SendAsync(list);
                var tools = (await JsonAsync(listResponse)).GetProperty("result").GetProperty("tools").EnumerateArray()
                    .Select(tool => tool.GetProperty("name").GetString()).ToList();
                await Assert.That(tools.Count).IsEqualTo(9);
                foreach (var expected in new[] { "dump", "post_facts", "correlate", "search", "get_fact", "compile_dossier", "check", "verify_facts", "changes" })
                {
                    await Assert.That(tools.Contains(expected)).IsTrue();
                }
            }

            using (var call = TestMcpHttp.Post(
                       TestMcpHttp.CallBody(4, "tools/call", new { name = "search", arguments = new { q = "alpha" } }),
                       sessionId))
            {
                var callResponse = await http.SendAsync(call);
                await Assert.That((int)callResponse.StatusCode).IsEqualTo(200);
                var result = (await JsonAsync(callResponse)).GetProperty("result");
                await Assert.That(result.GetProperty("isError").GetBoolean()).IsFalse();
                var payload = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
                await Assert.That(payload.GetProperty("total").GetInt32()).IsEqualTo(1);
                await Assert.That(payload.GetProperty("hits")[0].GetProperty("text").GetString()).IsEqualTo("alpha http mcp fact");
            }

            using (var resources = TestMcpHttp.Post(TestMcpHttp.CallBody(5, "resources/list"), sessionId))
            {
                var body = await JsonAsync(await http.SendAsync(resources));
                var uris = body.GetProperty("result").GetProperty("resources").EnumerateArray()
                    .Select(resource => resource.GetProperty("uri").GetString()).ToList();
                await Assert.That(uris.Contains("dossier://subjects")).IsTrue();
            }

            using (var templates = TestMcpHttp.Post(TestMcpHttp.CallBody(6, "resources/templates/list"), sessionId))
            {
                var body = await JsonAsync(await http.SendAsync(templates));
                var names = body.GetProperty("result").GetProperty("resourceTemplates").EnumerateArray()
                    .Select(template => template.GetProperty("name").GetString()).ToList();
                await Assert.That(names.Contains("subject")).IsTrue();
                await Assert.That(names.Contains("fact")).IsTrue();
            }

            using (var read = TestMcpHttp.Post(
                       TestMcpHttp.CallBody(7, "resources/read", new { uri = "dossier://subjects" }),
                       sessionId))
            {
                var body = await JsonAsync(await http.SendAsync(read));
                var text = body.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!;
                await Assert.That(JsonDocument.Parse(text).RootElement[0].GetProperty("name").GetString()).IsEqualTo("Widget");
            }
        }
        finally
        {
            initResponse.Dispose();
        }
    }

    [Test]
    public async Task Http_AcceptsEveryPreviouslySupportedProtocolVersion()
    {
        using var db = new TempDb();
        using var server = await TestServers.StartAsync(db.Store);
        using var http = TestMcpHttp.Client(server);
        foreach (var version in new[] { "2025-06-18", "2025-03-26", "2024-11-05" })
        {
            var (initResponse, sessionId) = await TestMcpHttp.InitializeAsync(http, protocolVersion: version);
            try
            {
                var init = await JsonAsync(initResponse);
                await Assert.That(init.GetProperty("result").GetProperty("protocolVersion").GetString()).IsEqualTo(version);

                using var ping = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), sessionId, protocolVersion: version);
                var pingResponse = await http.SendAsync(ping);
                await Assert.That((int)pingResponse.StatusCode).IsEqualTo(200);
            }
            finally
            {
                initResponse.Dispose();
            }
        }
    }

    [Test]
    public async Task Http_SessionValidationAndDeleteLifecycle()
    {
        using var db = new TempDb();
        using var server = await TestServers.StartAsync(db.Store);
        using var http = TestMcpHttp.Client(server);

        var (initResponse, sessionId) = await TestMcpHttp.InitializeAsync(http);
        initResponse.Dispose();

        using (var missing = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), sessionId: null))
        {
            var response = await http.SendAsync(missing);
            await Assert.That((int)response.StatusCode).IsEqualTo(400);
            await Assert.That(await ErrorCodeAsync(response)).IsEqualTo("missing_session");
        }

        using (var unknown = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), sessionId: "not-a-session"))
        {
            var response = await http.SendAsync(unknown);
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
            await Assert.That(await ErrorCodeAsync(response)).IsEqualTo("session_not_found");
        }

        using (var badVersion = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), sessionId, protocolVersion: "1999-01-01"))
        {
            var response = await http.SendAsync(badVersion);
            await Assert.That((int)response.StatusCode).IsEqualTo(400);
            await Assert.That(await ErrorCodeAsync(response)).IsEqualTo("unsupported_protocol_version");
        }

        using (var badMedia = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), sessionId, contentType: "text/plain"))
        {
            var response = await http.SendAsync(badMedia);
            await Assert.That((int)response.StatusCode).IsEqualTo(415);
        }

        using (var badAccept = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), sessionId, accept: "image/png"))
        {
            var response = await http.SendAsync(badAccept);
            await Assert.That((int)response.StatusCode).IsEqualTo(406);
        }

        using (var parseError = TestMcpHttp.Post("not json", sessionId))
        {
            var response = await http.SendAsync(parseError);
            await Assert.That((int)response.StatusCode).IsEqualTo(400);
            var body = await JsonAsync(response);
            await Assert.That(body.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32700);
        }

        using (var getMissing = TestMcpHttp.Request(HttpMethod.Get, sessionId: null, accept: "text/event-stream"))
        {
            var response = await http.SendAsync(getMissing);
            await Assert.That((int)response.StatusCode).IsEqualTo(400);
        }

        using (var getUnknown = TestMcpHttp.Request(HttpMethod.Get, sessionId: "missing", accept: "text/event-stream"))
        {
            var response = await http.SendAsync(getUnknown);
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
        }

        using (var getJson = TestMcpHttp.Request(HttpMethod.Get, sessionId, accept: "application/json"))
        {
            var response = await http.SendAsync(getJson);
            await Assert.That((int)response.StatusCode).IsEqualTo(406);
        }

        using (var deleteMissing = TestMcpHttp.Request(HttpMethod.Delete))
        {
            var response = await http.SendAsync(deleteMissing);
            await Assert.That((int)response.StatusCode).IsEqualTo(400);
        }

        using (var deleteUnknown = TestMcpHttp.Request(HttpMethod.Delete, sessionId: "missing"))
        {
            var response = await http.SendAsync(deleteUnknown);
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
        }

        using (var delete = TestMcpHttp.Request(HttpMethod.Delete, sessionId))
        {
            var response = await http.SendAsync(delete);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
        }

        using (var afterDelete = TestMcpHttp.Post(TestMcpHttp.CallBody(3, "ping"), sessionId))
        {
            var response = await http.SendAsync(afterDelete);
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
        }

        using (var deleteAgain = TestMcpHttp.Request(HttpMethod.Delete, sessionId))
        {
            var response = await http.SendAsync(deleteAgain);
            await Assert.That((int)response.StatusCode).IsEqualTo(404);
        }

        using (var methodNotAllowed = new HttpRequestMessage(HttpMethod.Put, "mcp"))
        {
            var response = await http.SendAsync(methodNotAllowed);
            await Assert.That((int)response.StatusCode).IsEqualTo(405);
            var allow = response.Headers.TryGetValues("Allow", out var allowValues)
                ? string.Join(",", allowValues)
                : response.Content.Headers.TryGetValues("Allow", out var contentAllowValues) ? string.Join(",", contentAllowValues) : string.Empty;
            await Assert.That(allow.Contains("POST", StringComparison.Ordinal)).IsTrue();
        }
    }

    [Test]
    public async Task Http_SsePostStreamsEventsWithIdsAndGetReplaysFromLastEventId()
    {
        using var db = new TempDb();
        using var server = await TestServers.StartAsync(db.Store);
        using var http = TestMcpHttp.Client(server);

        var (initResponse, sessionId) = await TestMcpHttp.InitializeAsync(http);
        initResponse.Dispose();

        string firstId;
        using (var ssePing = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), sessionId, accept: "text/event-stream"))
        {
            var response = await http.SendAsync(ssePing, HttpCompletionOption.ResponseHeadersRead);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo("text/event-stream");
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var frames = await TestSse.ReadFramesAsync(reader, 1, cts.Token);
            await Assert.That(frames[0].Name).IsEqualTo("message");
            firstId = frames[0].Id!;
            await Assert.That(long.TryParse(firstId, out _)).IsTrue();
            await Assert.That(frames[0].Json.GetProperty("id").GetInt32()).IsEqualTo(2);
        }

        string secondId;
        using (var sseList = TestMcpHttp.Post(TestMcpHttp.CallBody(3, "tools/list"), sessionId, accept: "text/event-stream"))
        {
            var response = await http.SendAsync(sseList, HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var frames = await TestSse.ReadFramesAsync(reader, 1, cts.Token);
            secondId = frames[0].Id!;
            await Assert.That(long.Parse(secondId)).IsGreaterThan(long.Parse(firstId));
        }

        using (var replay = TestMcpHttp.Request(HttpMethod.Get, sessionId, accept: "text/event-stream", lastEventId: firstId))
        {
            var response = await http.SendAsync(replay, HttpCompletionOption.ResponseHeadersRead);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(response.Content.Headers.ContentType!.MediaType).IsEqualTo("text/event-stream");
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var frames = await TestSse.ReadFramesAsync(reader, 1, cts.Token);
            await Assert.That(frames[0].Id).IsEqualTo(secondId);
            await Assert.That(frames[0].Json.GetProperty("id").GetInt32()).IsEqualTo(3);
        }

        // Live GET stream: connect at the latest id, then post a new SSE response; the stream sees it.
        using var liveRequest = TestMcpHttp.Request(HttpMethod.Get, sessionId, accept: "text/event-stream", lastEventId: secondId);
        using var liveResponse = await http.SendAsync(liveRequest, HttpCompletionOption.ResponseHeadersRead);
        using var liveReader = new StreamReader(await liveResponse.Content.ReadAsStreamAsync(), Encoding.UTF8);
        using var liveCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        using (var livePing = TestMcpHttp.Post(TestMcpHttp.CallBody(4, "ping"), sessionId, accept: "text/event-stream"))
        {
            var livePingResponse = await http.SendAsync(livePing, HttpCompletionOption.ResponseHeadersRead);
            await Assert.That((int)livePingResponse.StatusCode).IsEqualTo(200);
        }

        var liveFrames = await TestSse.ReadFramesAsync(liveReader, 1, liveCts.Token);
        await Assert.That(liveFrames[0].Json.GetProperty("id").GetInt32()).IsEqualTo(4);
        await Assert.That(long.Parse(liveFrames[0].Id!)).IsGreaterThan(long.Parse(secondId));
    }

    [Test]
    public async Task Http_ReplayBufferIsBoundedByCountSizeAndAge()
    {
        using var db = new TempDb();
        var options = new WebServerOptions
        {
            Mcp = new McpHttpOptions
            {
                MaxReplayEvents = 2,
                MaxReplayBytes = 4096,
                ReplayMaxAge = TimeSpan.FromMinutes(5),
            },
        };
        using var server = await TestServers.StartAsync(db.Store, options: options);
        using var http = TestMcpHttp.Client(server);

        var (initResponse, sessionId) = await TestMcpHttp.InitializeAsync(http);
        initResponse.Dispose();

        for (var id = 2; id <= 4; id++)
        {
            using var sse = TestMcpHttp.Post(TestMcpHttp.CallBody(id, "ping"), sessionId, accept: "text/event-stream");
            using var response = await http.SendAsync(sse, HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _ = await TestSse.ReadFramesAsync(reader, 1, cts.Token);
        }

        using (var replay = TestMcpHttp.Request(HttpMethod.Get, sessionId, accept: "text/event-stream", lastEventId: "0"))
        {
            var response = await http.SendAsync(replay, HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var frames = await TestSse.ReadFramesAsync(reader, 2, cts.Token);
            var ids = frames.Select(frame => frame.Json.GetProperty("id").GetInt32()).ToList();
            await Assert.That(string.Join(",", ids)).IsEqualTo("3,4");
        }

        // Age bound: a fresh server with a very short replay lifetime drops the old event.
        using var ageDb = new TempDb();
        var ageOptions = new WebServerOptions
        {
            Mcp = new McpHttpOptions
            {
                ReplayMaxAge = TimeSpan.FromMilliseconds(80),
                SessionCleanupInterval = TimeSpan.FromMilliseconds(50),
            },
        };
        using var ageServer = await TestServers.StartAsync(ageDb.Store, options: ageOptions);
        using var ageHttp = TestMcpHttp.Client(ageServer);
        var (ageInit, ageSession) = await TestMcpHttp.InitializeAsync(ageHttp);
        ageInit.Dispose();

        using (var oldSse = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), ageSession, accept: "text/event-stream"))
        {
            using var response = await ageHttp.SendAsync(oldSse, HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _ = await TestSse.ReadFramesAsync(reader, 1, cts.Token);
        }

        await Task.Delay(200);

        using (var newSse = TestMcpHttp.Post(TestMcpHttp.CallBody(3, "ping"), ageSession, accept: "text/event-stream"))
        {
            using var response = await ageHttp.SendAsync(newSse, HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _ = await TestSse.ReadFramesAsync(reader, 1, cts.Token);
        }

        using (var replay = TestMcpHttp.Request(HttpMethod.Get, ageSession, accept: "text/event-stream", lastEventId: "0"))
        {
            var response = await ageHttp.SendAsync(replay, HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var frame = (await TestSse.ReadFramesAsync(reader, 1, cts.Token))[0];
            await Assert.That(frame.Json.GetProperty("id").GetInt32()).IsEqualTo(3);
        }
    }


    [Test]
    public async Task Http_ReplayBufferIsBoundedByBytes()
    {
        using var db = new TempDb();
        var options = new WebServerOptions
        {
            Mcp = new McpHttpOptions
            {
                MaxReplayEvents = 100,
                MaxReplayBytes = 45,
                ReplayMaxAge = TimeSpan.FromMinutes(5),
            },
        };
        using var server = await TestServers.StartAsync(db.Store, options: options);
        using var http = TestMcpHttp.Client(server);
        var (initResponse, sessionId) = await TestMcpHttp.InitializeAsync(http);
        initResponse.Dispose();

        for (var id = 2; id <= 3; id++)
        {
            using var sse = TestMcpHttp.Post(TestMcpHttp.CallBody(id, "ping"), sessionId, accept: "text/event-stream");
            using var response = await http.SendAsync(sse, HttpCompletionOption.ResponseHeadersRead);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _ = await TestSse.ReadFramesAsync(reader, 1, cts.Token);
        }

        using var replay = TestMcpHttp.Request(HttpMethod.Get, sessionId, accept: "text/event-stream", lastEventId: "0");
        using var replayResponse = await http.SendAsync(replay, HttpCompletionOption.ResponseHeadersRead);
        using var replayReader = new StreamReader(await replayResponse.Content.ReadAsStreamAsync(), Encoding.UTF8);
        using var replayCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var frames = await TestSse.ReadFramesAsync(replayReader, 1, replayCts.Token);
        await Assert.That(frames[0].Json.GetProperty("id").GetInt32()).IsEqualTo(3);
    }

    [Test]
    public async Task Http_SessionIdleExpiryAndBackgroundCleanup()
    {
        using var db = new TempDb();
        var options = new WebServerOptions
        {
            Mcp = new McpHttpOptions
            {
                SessionIdleTimeout = TimeSpan.FromMilliseconds(120),
                SessionCleanupInterval = TimeSpan.FromMilliseconds(30),
            },
        };
        using var server = await TestServers.StartAsync(db.Store, options: options);
        using var http = TestMcpHttp.Client(server);

        var (initResponse, sessionId) = await TestMcpHttp.InitializeAsync(http);
        initResponse.Dispose();
        await Assert.That(server.McpSessionCount).IsEqualTo(1);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (server.McpSessionCount != 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }

        await Assert.That(server.McpSessionCount).IsEqualTo(0);

        using var ping = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), sessionId);
        var response = await http.SendAsync(ping);
        await Assert.That((int)response.StatusCode).IsEqualTo(404);
    }

    [Test]
    public async Task Http_ConcurrentRequestsInOneSessionStayIsolated()
    {
        using var db = new TempDb();
        db.Store.PostFacts(Fixtures.Post("Widget", Fixtures.Fact("concurrent alpha fact")));
        using var server = await TestServers.StartAsync(db.Store);
        using var http = TestMcpHttp.Client(server);
        var (initResponse, sessionId) = await TestMcpHttp.InitializeAsync(http);
        initResponse.Dispose();

        var tasks = new List<Task>();
        for (var i = 10; i < 22; i++)
        {
            var id = i;
            tasks.Add(Task.Run(async () =>
            {
                string body;
                if (id % 3 == 0)
                {
                    body = TestMcpHttp.CallBody(id, "tools/call", new { name = "search", arguments = new { q = "alpha" } });
                }
                else if (id % 3 == 1)
                {
                    body = TestMcpHttp.CallBody(id, "tools/list");
                }
                else
                {
                    body = TestMcpHttp.CallBody(id, "ping");
                }

                using var request = TestMcpHttp.Post(body, sessionId);
                var response = await http.SendAsync(request);
                await Assert.That((int)response.StatusCode).IsEqualTo(200);
                var json = await JsonAsync(response);
                await Assert.That(json.GetProperty("id").GetInt32()).IsEqualTo(id);
                await Assert.That(json.TryGetProperty("result", out _)).IsTrue();
                if (id % 3 == 0)
                {
                    var text = json.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
                    await Assert.That(JsonDocument.Parse(text).RootElement.GetProperty("total").GetInt32()).IsEqualTo(1);
                }
            }));
        }

        var sseIds = new System.Collections.Concurrent.ConcurrentBag<long>();
        for (var i = 30; i < 36; i++)
        {
            var id = i;
            tasks.Add(Task.Run(async () =>
            {
                using var request = TestMcpHttp.Post(TestMcpHttp.CallBody(id, "ping"), sessionId, accept: "text/event-stream");
                using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                await Assert.That((int)response.StatusCode).IsEqualTo(200);
                using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                var frame = (await TestSse.ReadFramesAsync(reader, 1, cts.Token))[0];
                await Assert.That(frame.Json.GetProperty("id").GetInt32()).IsEqualTo(id);
                sseIds.Add(long.Parse(frame.Id!));
            }));
        }

        await Task.WhenAll(tasks);
        await Assert.That(sseIds.Distinct().Count()).IsEqualTo(6);
    }
}
