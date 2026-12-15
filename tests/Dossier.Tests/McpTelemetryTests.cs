using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Dossier.Tests;

public sealed class McpTelemetryTests
{
    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static async Task<string> SseSingleAsync(HttpClient http, HttpRequestMessage request)
    {
        using (request)
        using (var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead))
        {
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(), Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var frames = await TestSse.ReadFramesAsync(reader, 1, cts.Token);
            return frames[0].Id!;
        }
    }

    [Test]
    public async Task Telemetry_HttpMcpToolSessionSseSpansTagsParentingAndRedaction()
    {
        using var db = new TempDb();
        const string SecretFact = "SECRET_FACT_BODY_987654321";
        const string SecretQuery = "SECRET_QUERY_654321";
        db.Store.PostFacts(Fixtures.Post("Widget", Fixtures.Fact(SecretFact + " " + SecretQuery)));
        var options = new WebServerOptions
        {
            Mcp = new McpHttpOptions { SseKeepaliveInterval = TimeSpan.FromMilliseconds(200) },
        };
        using var server = await TestServers.StartAsync(db.Store, options: options);
        using var http = TestMcpHttp.Client(server);

        const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        const string InitParent = "00f067aa0ba902b7";
        const string ToolsParent = "00f067aa0ba902b8";
        const string ErrorParent = "00f067aa0ba902b9";
        const string SsePostParent = "00f067aa0ba902ba";
        const string GetParent = "00f067aa0ba902bb";
        const string DeleteParent = "00f067aa0ba902bc";

        using var spans = new SpanCollector(TraceId);

        string sessionId;
        using (var init = TestMcpHttp.Post(
                   TestMcpHttp.InitializeBody(),
                   traceparent: $"00-{TraceId}-{InitParent}-01",
                   tracestate: "vendor=value"))
        {
            var response = await http.SendAsync(init);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            _ = await JsonAsync(response);
            sessionId = response.Headers.GetValues("Mcp-Session-Id").Single();
        }

        var httpInit = await spans.WaitForAsync(span => span.DisplayName == "POST /mcp" && span.ParentSpanId == InitParent);
        await Assert.That(httpInit.Kind).IsEqualTo(ActivityKind.Server);
        await Assert.That(httpInit.TraceId).IsEqualTo(TraceId);
        await Assert.That(httpInit.Tag("http.request.method")).IsEqualTo("POST");
        await Assert.That(httpInit.Tag("url.path")).IsEqualTo("/mcp");
        await Assert.That(httpInit.Tag("http.response.status_code")).IsEqualTo("200");
        await Assert.That(httpInit.Tag("http.route")).IsEqualTo("/mcp");
        await Assert.That(httpInit.Tag("server.port")).IsNotNull();

        var sessionCreate = await spans.WaitForAsync(span => span.DisplayName == "mcp.session.create" && span.ParentSpanId == httpInit.SpanId);
        await Assert.That(sessionCreate.Tag("mcp.session.id")).IsEqualTo(sessionId);

        var initializeMethod = await spans.WaitForAsync(span => span.DisplayName == "mcp.initialize" && span.ParentSpanId == sessionCreate.SpanId);
        await Assert.That(initializeMethod.Kind).IsEqualTo(ActivityKind.Internal);
        await Assert.That(initializeMethod.Tag("mcp.method.name")).IsEqualTo("initialize");
        await Assert.That(initializeMethod.Tag("mcp.session.id")).IsNull();

        using (var call = TestMcpHttp.Post(
                   TestMcpHttp.CallBody(2, "tools/call", new { name = "search", arguments = new { q = SecretQuery } }),
                   sessionId,
                   traceparent: $"00-{TraceId}-{ToolsParent}-01"))
        {
            var response = await http.SendAsync(call);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            var body = await JsonAsync(response);
            var text = body.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            await Assert.That(text.Contains(SecretFact, StringComparison.Ordinal)).IsTrue();
        }

        var httpTools = await spans.WaitForAsync(span => span.DisplayName == "POST /mcp" && span.ParentSpanId == ToolsParent);
        var methodTools = await spans.WaitForAsync(span => span.DisplayName == "mcp.tools/call" && span.ParentSpanId == httpTools.SpanId);
        await Assert.That(methodTools.Tag("mcp.method.name")).IsEqualTo("tools/call");
        var toolSpan = await spans.WaitForAsync(span => span.DisplayName == "mcp.tool" && span.ParentSpanId == methodTools.SpanId);
        await Assert.That(toolSpan.Tag("mcp.tool.name")).IsEqualTo("search");

        // A tool-level error sets Error status and an exception event without leaking arguments.
        using (var errorCall = TestMcpHttp.Post(
                   TestMcpHttp.CallBody(3, "tools/call", new { name = "get_fact", arguments = new { id = "nope" } }),
                   sessionId,
                   traceparent: $"00-{TraceId}-{ErrorParent}-01"))
        {
            var response = await http.SendAsync(errorCall);
            var body = await JsonAsync(response);
            await Assert.That(body.GetProperty("result").GetProperty("isError").GetBoolean()).IsTrue();
        }

        var httpError = await spans.WaitForAsync(span => span.DisplayName == "POST /mcp" && span.ParentSpanId == ErrorParent);
        var methodError = await spans.WaitForAsync(span => span.DisplayName == "mcp.tools/call" && span.ParentSpanId == httpError.SpanId);
        var toolError = await spans.WaitForAsync(span => span.DisplayName == "mcp.tool" && span.ParentSpanId == methodError.SpanId);
        await Assert.That(toolError.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(methodError.Status).IsEqualTo(ActivityStatusCode.Error);
        await Assert.That(toolError.Events.Any(item => item.Name == "exception")).IsTrue();
        await Assert.That(methodError.Events.Any(item => item.Name == "exception")).IsTrue();

        // SSE POST event, then GET stream replay, then DELETE closes both the session and its stream.
        _ = await SseSingleAsync(
            http,
            TestMcpHttp.Post(TestMcpHttp.CallBody(4, "ping"), sessionId, accept: "text/event-stream",
                traceparent: $"00-{TraceId}-{SsePostParent}-01"));

        using (var get = TestMcpHttp.Request(HttpMethod.Get, sessionId, accept: "text/event-stream", lastEventId: "0",
                   traceparent: $"00-{TraceId}-{GetParent}-01"))
        using (var getResponse = await http.SendAsync(get, HttpCompletionOption.ResponseHeadersRead))
        {
            using var reader = new StreamReader(await getResponse.Content.ReadAsStreamAsync(), Encoding.UTF8);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            _ = await TestSse.ReadFramesAsync(reader, 1, cts.Token);

            using var delete = TestMcpHttp.Request(HttpMethod.Delete, sessionId, traceparent: $"00-{TraceId}-{DeleteParent}-01");
            var deleteResponse = await http.SendAsync(delete);
            await Assert.That((int)deleteResponse.StatusCode).IsEqualTo(200);
        }

        var httpGet = await spans.WaitForAsync(span => span.DisplayName == "GET /mcp" && span.ParentSpanId == GetParent);
        await Assert.That(httpGet.Kind).IsEqualTo(ActivityKind.Server);

        var sseStream = await spans.WaitForAsync(span => span.DisplayName == "mcp.sse.stream");
        await Assert.That(sseStream.Tag("mcp.session.id")).IsEqualTo(sessionId);
        await Assert.That(sseStream.Tags.ContainsKey("mcp.sse.events_sent")).IsTrue();
        await Assert.That(sseStream.Duration).IsGreaterThan(TimeSpan.Zero);

        var httpDelete = await spans.WaitForAsync(span => span.DisplayName == "DELETE /mcp" && span.ParentSpanId == DeleteParent);
        var sessionClose = await spans.WaitForAsync(span => span.DisplayName == "mcp.session.close" && span.ParentSpanId == httpDelete.SpanId);
        await Assert.That(sessionClose.Tag("mcp.session.id")).IsEqualTo(sessionId);
        await Assert.That(sessionClose.Tag("mcp.session.close_reason")).IsEqualTo("client_delete");

        // No span tag or event carries fact text, query text, tool arguments/results or auth headers.
        foreach (var span in spans.All)
        {
            var blob = string.Join("\n", span.Tags.SelectMany(pair => new[] { pair.Key, pair.Value?.ToString() ?? string.Empty }))
                + "\n" + string.Join("\n", span.Events.SelectMany(item => item.Tags.SelectMany(pair => new[] { pair.Key, pair.Value?.ToString() ?? string.Empty })));
            await Assert.That(blob.Contains(SecretFact, StringComparison.Ordinal)).IsFalse();
            await Assert.That(blob.Contains(SecretQuery, StringComparison.Ordinal)).IsFalse();
            await Assert.That(blob.Contains("Authorization", StringComparison.OrdinalIgnoreCase)).IsFalse();
            await Assert.That(span.Tags.ContainsKey("q")).IsFalse();
            await Assert.That(span.Tags.ContainsKey("arguments")).IsFalse();
        }
    }

    [Test]
    public async Task Telemetry_AuthDoesNotRecordBearerToken()
    {
        using var db = new TempDb();
        using var key = new TestRsaKey("k1");
        using var oidc = new OidcTestServer(withKey: false);
        oidc.AddKey(key);
        var options = new WebServerOptions
        {
            Auth = new McpAuthOptions { Issuer = oidc.Issuer, Audience = "dossier" },
        };
        using var server = await TestServers.StartAsync(db.Store, options: options);
        using var http = TestMcpHttp.Client(server);

        const string TraceId = "1234567890abcdef1234567890abcdef";
        const string Parent = "1234567890abcdef";
        using var spans = new SpanCollector(TraceId);
        var token = oidc.Sign(key, scope: "dossier.read", role: "dossier-user");
        using (var init = TestMcpHttp.Post(
                   TestMcpHttp.InitializeBody(),
                   authorization: "Bearer " + token,
                   traceparent: $"00-{TraceId}-{Parent}-01"))
        {
            var response = await http.SendAsync(init);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            _ = await JsonAsync(response);
        }

        var httpSpan = await spans.WaitForAsync(span => span.DisplayName == "POST /mcp" && span.ParentSpanId == Parent);
        await Assert.That(httpSpan.Tag("enduser.id")).IsEqualTo("user-1");
        foreach (var span in spans.All)
        {
            var blob = string.Join("\n", span.Tags.SelectMany(pair => new[] { pair.Key, pair.Value?.ToString() ?? string.Empty }))
                + "\n" + string.Join("\n", span.Events.SelectMany(item => item.Tags.SelectMany(pair => new[] { pair.Key, pair.Value?.ToString() ?? string.Empty })));
            await Assert.That(blob.Contains(token, StringComparison.Ordinal)).IsFalse();
            await Assert.That(blob.Contains("Bearer ", StringComparison.OrdinalIgnoreCase)).IsFalse();
        }
    }

    [Test]
    public async Task Telemetry_StderrListenerIsOptInAndFiltersTags()
    {
        using var writer = new StringWriter();
        await Assert.That(DossierTelemetry.EnableStderrTraceIfRequested(null, writer)).IsNull();
        await Assert.That(DossierTelemetry.EnableStderrTraceIfRequested("0", writer)).IsNull();
        await Assert.That(writer.ToString()).IsEqualTo(string.Empty);

        using var listener = DossierTelemetry.EnableStderrTraceIfRequested("1", writer);
        await Assert.That(listener).IsNotNull();
        using (var activity = DossierTelemetry.Source.StartActivity("test.span", ActivityKind.Internal, default(ActivityContext),
                   new ActivityTagsCollection
                   {
                       ["http.request.method"] = "GET",
                       ["custom.secret"] = "SECRET_NOT_FOR_TRACE",
                   }))
        {
            activity?.SetTag("mcp.tool.name", "search");
        }

        var output = writer.ToString();
        await Assert.That(output.Contains("[Dossier]", StringComparison.Ordinal)).IsTrue();
        await Assert.That(output.Contains("test.span", StringComparison.Ordinal)).IsTrue();
        await Assert.That(output.Contains("http.request.method", StringComparison.Ordinal)).IsTrue();
        await Assert.That(output.Contains("mcp.tool.name", StringComparison.Ordinal)).IsTrue();
        await Assert.That(output.Contains("SECRET_NOT_FOR_TRACE", StringComparison.Ordinal)).IsFalse();
    }

    [Test]
    public async Task Telemetry_StdioTraceWritesSpansToStderrAndKeepsStdoutProtocolOnly()
    {
        using var db = new TempDb();
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "Dossier.dll"));
        info.ArgumentList.Add("mcp");
        info.Environment["DOSSIER_DB"] = db.DbPath;
        info.Environment["DOSSIER_TRACE"] = "1";
        using var process = Process.Start(info)!;
        var stderrTask = process.StandardError.ReadToEndAsync();

        await process.StandardInput.WriteLineAsync(TestMcpHttp.InitializeBody());
        await process.StandardInput.WriteLineAsync(TestMcpHttp.CallBody(2, "ping"));
        await process.StandardInput.FlushAsync();
        var first = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var second = await process.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(20));
        process.StandardInput.Close();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await process.WaitForExitAsync(cts.Token);
        var stderr = await stderrTask;

        await Assert.That(process.ExitCode).IsEqualTo(0);
        foreach (var line in new[] { first, second })
        {
            await Assert.That(line).IsNotNull();
            await Assert.That(line!.Contains("[Dossier]", StringComparison.Ordinal)).IsFalse();
            var parsed = JsonDocument.Parse(line).RootElement;
            await Assert.That(parsed.GetProperty("jsonrpc").GetString()).IsEqualTo("2.0");
        }

        await Assert.That(stderr.Contains("[Dossier]", StringComparison.Ordinal)).IsTrue();
        await Assert.That(stderr.Contains("mcp.initialize", StringComparison.Ordinal)).IsTrue();
        await Assert.That(stderr.Contains("mcp.ping", StringComparison.Ordinal)).IsTrue();
    }
}
