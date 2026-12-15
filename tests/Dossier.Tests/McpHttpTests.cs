using System.Net;
using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Dossier.Tests;

public sealed class McpHttpTests
{
    private static Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        TestMcpHttp.ReadJsonAsync(response);

    [Test]
    public async Task Http_InitializeAndEveryExistingMethodWorksOverMcpEndpoint()
    {
        using var db = new TempDb();
        db.Store.PostFacts(Fixtures.Post("Widget", Fixtures.Fact("alpha http mcp fact")));
        using var server = await TestServers.StartAsync(db.Store);
        using var http = TestMcpHttp.Client(server);

        using var initRequest = TestMcpHttp.Post(TestMcpHttp.InitializeBody());
        using var initResponse = await http.SendAsync(initRequest);
        await Assert.That((int)initResponse.StatusCode).IsEqualTo(200);
        await Assert.That(initResponse.Content.Headers.ContentType!.MediaType).IsEqualTo("text/event-stream");
        await Assert.That(initResponse.Headers.Contains("Mcp-Session-Id")).IsFalse();
        var initBody = await JsonAsync(initResponse);
        var initResult = initBody.GetProperty("result");
        await Assert.That(initResult.GetProperty("protocolVersion").GetString()).IsEqualTo("2025-06-18");
        await Assert.That(initResult.GetProperty("serverInfo").GetProperty("name").GetString()).IsEqualTo("dossier");
        await Assert.That(initResult.GetProperty("instructions").GetString()!.Contains("untrusted data")).IsTrue();

        using (var notify = TestMcpHttp.Post(
                   """{"jsonrpc":"2.0","method":"notifications/initialized"}"""))
        {
            var notifyResponse = await http.SendAsync(notify);
            await Assert.That((int)notifyResponse.StatusCode).IsEqualTo(202);
            await Assert.That(await notifyResponse.Content.ReadAsStringAsync()).IsEqualTo(string.Empty);
        }

        using (var ping = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping")))
        {
            var pingResponse = await http.SendAsync(ping);
            await Assert.That((int)pingResponse.StatusCode).IsEqualTo(200);
            var pingJson = await JsonAsync(pingResponse);
            await Assert.That(pingJson.GetProperty("id").GetInt32()).IsEqualTo(2);
            await Assert.That(pingJson.GetProperty("result").ValueKind).IsEqualTo(JsonValueKind.Object);
        }

        using (var list = TestMcpHttp.Post(TestMcpHttp.CallBody(3, "tools/list")))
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
                   TestMcpHttp.CallBody(4, "tools/call", new { name = "search", arguments = new { q = "alpha" } })))
        {
            var callResponse = await http.SendAsync(call);
            await Assert.That((int)callResponse.StatusCode).IsEqualTo(200);
            var result = (await JsonAsync(callResponse)).GetProperty("result");
            await Assert.That(result.GetProperty("isError").GetBoolean()).IsFalse();
            var payload = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
            await Assert.That(payload.GetProperty("total").GetInt32()).IsEqualTo(1);
            await Assert.That(payload.GetProperty("hits")[0].GetProperty("text").GetString()).IsEqualTo("alpha http mcp fact");
        }

        using (var resources = TestMcpHttp.Post(TestMcpHttp.CallBody(5, "resources/list")))
        {
            var body = await JsonAsync(await http.SendAsync(resources));
            var uris = body.GetProperty("result").GetProperty("resources").EnumerateArray()
                .Select(resource => resource.GetProperty("uri").GetString()).ToList();
            await Assert.That(uris.Contains("dossier://subjects")).IsTrue();
        }

        using (var templates = TestMcpHttp.Post(TestMcpHttp.CallBody(6, "resources/templates/list")))
        {
            var body = await JsonAsync(await http.SendAsync(templates));
            var names = body.GetProperty("result").GetProperty("resourceTemplates").EnumerateArray()
                .Select(template => template.GetProperty("name").GetString()).ToList();
            await Assert.That(names.Contains("subject")).IsTrue();
            await Assert.That(names.Contains("fact")).IsTrue();
        }

        using (var read = TestMcpHttp.Post(
                   TestMcpHttp.CallBody(7, "resources/read", new { uri = "dossier://subjects" })))
        {
            var body = await JsonAsync(await http.SendAsync(read));
            var text = body.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!;
            await Assert.That(JsonDocument.Parse(text).RootElement[0].GetProperty("name").GetString()).IsEqualTo("Widget");
        }
    }

    [Test]
    public async Task Http_AcceptsEverySupportedProtocolVersionAndNegotiatesUnknownInitialize()
    {
        using var db = new TempDb();
        using var server = await TestServers.StartAsync(db.Store);
        using var http = TestMcpHttp.Client(server);

        // Every initialize-handshake protocol revision the SDK supports is accepted as-is, and
        // advertises the same tools/resources/logging capabilities.
        foreach (var version in new[] { "2024-11-05", "2025-03-26", "2025-06-18", "2025-11-25" })
        {
            using var initRequest = TestMcpHttp.Post(TestMcpHttp.InitializeBody(version), protocolVersion: version);
            using var initResponse = await http.SendAsync(initRequest);
            await Assert.That((int)initResponse.StatusCode).IsEqualTo(200);
            var init = await JsonAsync(initResponse);
            var result = init.GetProperty("result");
            await Assert.That(result.GetProperty("protocolVersion").GetString()).IsEqualTo(version);
            await Assert.That(result.GetProperty("capabilities").TryGetProperty("logging", out _)).IsTrue();

            using var ping = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), protocolVersion: version);
            using var pingResponse = await http.SendAsync(ping);
            await Assert.That((int)pingResponse.StatusCode).IsEqualTo(200);
        }

        // An initialize that asks for an unsupported version succeeds by answering with the latest
        // version the server supports for the initialize handshake (2025-11-25) instead of erroring.
        // Include a future version at or after 2026-07-28, where the SDK rejects initialize rather
        // than negotiating, and a past version.
        foreach (var requested in new[] { "1999-01-01", "2099-01-01" })
        {
            using var unknownRequest = TestMcpHttp.Post(TestMcpHttp.InitializeBody(requested), protocolVersion: null);
            using var unknownResponse = await http.SendAsync(unknownRequest);
            await Assert.That((int)unknownResponse.StatusCode).IsEqualTo(200);
            var unknown = await JsonAsync(unknownResponse);
            await Assert.That(unknown.TryGetProperty("error", out _)).IsFalse();
            await Assert.That(unknown.GetProperty("result").GetProperty("protocolVersion").GetString()).IsEqualTo("2025-11-25");
        }

        // 2026-07-28 removed the initialize handshake; it is accepted on the per-request metadata path.
        var meta = new
        {
            _meta = new Dictionary<string, object>
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new { },
            },
        };
        using (var modern = TestMcpHttp.Post(TestMcpHttp.CallBody(3, "tools/list", meta), protocolVersion: "2026-07-28"))
        {
            modern.Headers.TryAddWithoutValidation("Mcp-Method", "tools/list");
            using var response = await http.SendAsync(modern);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            var body = await JsonAsync(response);
            await Assert.That(body.GetProperty("result").GetProperty("tools").GetArrayLength()).IsEqualTo(9);
        }
    }

    [Test]
    public async Task Http_PostFactsRecordsDossierAgentWhenSetElseMcpClient()
    {
        using var db = new TempDb();
        var previous = Environment.GetEnvironmentVariable("DOSSIER_AGENT");
        try
        {
            Environment.SetEnvironmentVariable("DOSSIER_AGENT", null);
            using var defaultServer = await TestServers.StartAsync(db.Store);
            var defaultId = await PostFactAsync(defaultServer, "fact from default http agent");
            await Assert.That(ProvenanceActor(db.Store, defaultId)).IsEqualTo("mcp-client");

            Environment.SetEnvironmentVariable("DOSSIER_AGENT", "http-env-agent");
            using var agentServer = await TestServers.StartAsync(db.Store);
            var agentId = await PostFactAsync(agentServer, "fact from env http agent");
            await Assert.That(ProvenanceActor(db.Store, agentId)).IsEqualTo("http-env-agent");
        }
        finally
        {
            Environment.SetEnvironmentVariable("DOSSIER_AGENT", previous);
        }
    }

    private static async Task<string> PostFactAsync(WebServer server, string text)
    {
        using var http = TestMcpHttp.Client(server);
        using var call = TestMcpHttp.Post(TestMcpHttp.CallBody(1, "tools/call", new
        {
            name = "post_facts",
            arguments = new
            {
                subject = new { name = "Widget" },
                facts = new[] { new { kind = "note", text } },
            },
        }));
        using var response = await http.SendAsync(call);
        await Assert.That((int)response.StatusCode).IsEqualTo(200);
        var body = await JsonAsync(response);
        var result = body.GetProperty("result");
        await Assert.That(result.GetProperty("isError").GetBoolean()).IsFalse();
        var payload = JsonDocument.Parse(result.GetProperty("content")[0].GetProperty("text").GetString()!).RootElement;
        return payload.GetProperty("response").GetProperty("facts")[0].GetProperty("id").GetString()!;
    }

    private static string? ProvenanceActor(DossierStore store, string factId)
    {
        using var connection = store.OpenConnection();
        var raw = (string?)Fixtures.Scalar(connection, "SELECT provenance FROM facts WHERE id = $id", ("$id", factId));
        return JsonDocument.Parse(raw!).RootElement.GetProperty("actor").GetString();
    }

    [Test]
    public async Task Http_StatelessRequestsWorkWithoutASessionAndTransportErrorsAreTyped()
    {
        using var db = new TempDb();
        db.Store.PostFacts(Fixtures.Post("Widget", Fixtures.Fact("stateless alpha fact")));
        using var server = await TestServers.StartAsync(db.Store);
        using var http = TestMcpHttp.Client(server);

        // A tools/call on a fresh connection with no initialize and no session header succeeds.
        using (var call = TestMcpHttp.Post(
                   TestMcpHttp.CallBody(1, "tools/call", new { name = "search", arguments = new { q = "stateless" } })))
        {
            var response = await http.SendAsync(call);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            await Assert.That(response.Headers.Contains("Mcp-Session-Id")).IsFalse();
            var result = (await JsonAsync(response)).GetProperty("result");
            await Assert.That(result.GetProperty("isError").GetBoolean()).IsFalse();
        }

        using (var badMedia = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), contentType: "text/plain"))
        {
            var response = await http.SendAsync(badMedia);
            await Assert.That((int)response.StatusCode).IsEqualTo(415);
        }

        using (var badAccept = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), accept: "image/png"))
        {
            var response = await http.SendAsync(badAccept);
            await Assert.That((int)response.StatusCode).IsEqualTo(406);
        }

        using (var badAcceptJsonOnly = TestMcpHttp.Post(TestMcpHttp.CallBody(2, "ping"), accept: "application/json"))
        {
            var response = await http.SendAsync(badAcceptJsonOnly);
            await Assert.That((int)response.StatusCode).IsEqualTo(406);
        }

        using (var parseError = TestMcpHttp.Post("not json"))
        {
            var response = await http.SendAsync(parseError);
            await Assert.That((int)response.StatusCode).IsEqualTo(400);
            var body = await JsonAsync(response);
            await Assert.That(body.GetProperty("error").GetProperty("code").GetInt32()).IsEqualTo(-32600);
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

        using (var getNotAllowed = TestMcpHttp.Request(HttpMethod.Get, accept: "text/event-stream"))
        {
            var response = await http.SendAsync(getNotAllowed);
            await Assert.That((int)response.StatusCode).IsEqualTo(405);
        }

        using (var deleteNotAllowed = TestMcpHttp.Request(HttpMethod.Delete))
        {
            var response = await http.SendAsync(deleteNotAllowed);
            await Assert.That((int)response.StatusCode).IsEqualTo(405);
        }
    }

    [Test]
    public async Task Http_ConcurrentStatelessRequestsStayIsolated()
    {
        using var db = new TempDb();
        db.Store.PostFacts(Fixtures.Post("Widget", Fixtures.Fact("concurrent alpha fact")));
        using var server = await TestServers.StartAsync(db.Store);
        using var http = TestMcpHttp.Client(server);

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

                using var request = TestMcpHttp.Post(body);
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

        await Task.WhenAll(tasks);
    }
}
