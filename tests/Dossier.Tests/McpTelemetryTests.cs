using System.Diagnostics;
using System.Text;
using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Dossier.Tests;

public sealed class McpTelemetryTests
{
    private static Task<JsonElement> JsonAsync(HttpResponseMessage response) =>
        TestMcpHttp.ReadJsonAsync(response);

    [Test]
    public async Task Telemetry_HttpMcpSpansStayParentedAndRedacted()
    {
        using var db = new TempDb();
        const string SecretFact = "SECRET_FACT_BODY_987654321";
        const string SecretQuery = "SECRET_QUERY_654321";
        db.Store.PostFacts(Fixtures.Post("Widget", Fixtures.Fact(SecretFact + " " + SecretQuery)));
        using var server = await TestServers.StartAsync(db.Store);
        using var http = TestMcpHttp.Client(server);

        const string TraceId = "4bf92f3577b34da6a3ce929d0e0e4736";
        const string InitParent = "00f067aa0ba902b7";
        const string ToolsParent = "00f067aa0ba902b8";
        const string ErrorParent = "00f067aa0ba902b9";

        using var spans = new SpanCollector(TraceId);

        using (var init = TestMcpHttp.Post(
                   TestMcpHttp.InitializeBody(),
                   traceparent: $"00-{TraceId}-{InitParent}-01",
                   tracestate: "vendor=value"))
        {
            var response = await http.SendAsync(init);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            _ = await JsonAsync(response);
        }

        var httpInit = await spans.WaitForAsync(span => span.Kind == ActivityKind.Server && span.ParentSpanId == InitParent);
        await Assert.That(httpInit.TraceId).IsEqualTo(TraceId);
        var initializeMethod = await spans.WaitForAsync(span => span.DisplayName == "initialize" && span.Tag("mcp.method.name") == "initialize");
        await Assert.That(initializeMethod.TraceId).IsEqualTo(TraceId);

        using (var call = TestMcpHttp.Post(
                   TestMcpHttp.CallBody(2, "tools/call", new { name = "search", arguments = new { q = SecretQuery } }),
                   traceparent: $"00-{TraceId}-{ToolsParent}-01"))
        {
            var response = await http.SendAsync(call);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            var body = await JsonAsync(response);
            var text = body.GetProperty("result").GetProperty("content")[0].GetProperty("text").GetString()!;
            await Assert.That(text.Contains(SecretFact, StringComparison.Ordinal)).IsTrue();
        }

        var httpTools = await spans.WaitForAsync(span => span.Kind == ActivityKind.Server && span.ParentSpanId == ToolsParent);
        var methodTools = await spans.WaitForAsync(span => span.Tag("mcp.method.name") == "tools/call" && span.DisplayName.Contains("search", StringComparison.Ordinal));
        await Assert.That(methodTools.TraceId).IsEqualTo(TraceId);
        var toolSpan = await spans.WaitForAsync(span => span.Tag("gen_ai.tool.name") == "search");
        await Assert.That(toolSpan.Tag("mcp.method.name")).IsEqualTo("tools/call");
        await Assert.That(httpTools.SpanId).IsNotEqualTo(toolSpan.SpanId);

        // A tool-level error is reported as a normal isError result (not an exception with arguments).
        using (var errorCall = TestMcpHttp.Post(
                   TestMcpHttp.CallBody(3, "tools/call", new { name = "get_fact", arguments = new { id = "nope" } }),
                   traceparent: $"00-{TraceId}-{ErrorParent}-01"))
        {
            var response = await http.SendAsync(errorCall);
            var body = await JsonAsync(response);
            await Assert.That(body.GetProperty("result").GetProperty("isError").GetBoolean()).IsTrue();
        }

        _ = await spans.WaitForAsync(span => span.Kind == ActivityKind.Server && span.ParentSpanId == ErrorParent);
        _ = await spans.WaitForAsync(span => span.Tag("gen_ai.tool.name") == "get_fact");

        // No span name, status description, tag or event carries fact text, query text, tool arguments/results or auth headers.
        foreach (var span in spans.All)
        {
            var blob = span.SearchableText;
            await Assert.That(blob.Contains(SecretFact, StringComparison.Ordinal)).IsFalse();
            await Assert.That(blob.Contains(SecretQuery, StringComparison.Ordinal)).IsFalse();
            await Assert.That(blob.Contains("Authorization", StringComparison.OrdinalIgnoreCase)).IsFalse();
            await Assert.That(span.StatusDescription).IsNull();
            await Assert.That(span.Tags.ContainsKey("q")).IsFalse();
            await Assert.That(span.Tags.ContainsKey("arguments")).IsFalse();
            await Assert.That(span.Tags.ContainsKey("gen_ai.tool.call.arguments")).IsFalse();
            await Assert.That(span.Tags.ContainsKey("mcp.tool.arguments")).IsFalse();
        }
    }

    [Test]
    public async Task Telemetry_ErrorToolCallAndResourceReadLeakNothingForAnyListener()
    {
        using var db = new TempDb();
        const string SecretSubject = "SECRET_SUBJECT_NAME_11223344";
        const string SecretFact = "SECRET_FACT_BODY_55667788";
        const string SecretArgument = "SECRET_TOOL_ARGUMENT_99001122";
        db.Store.PostFacts(Fixtures.Post(SecretSubject, Fixtures.Fact(SecretFact)));
        using var server = await TestServers.StartAsync(db.Store);
        using var http = TestMcpHttp.Client(server);

        const string TraceId = "abcdef0123456789abcdef0123456789";
        const string ErrorParent = "abcdef0123456789";
        const string ReadParent = "abcdef0123456788";
        using var spans = new SpanCollector(TraceId);

        // An isError tool result whose argument is a secret: the SDK would copy the result into
        // Activity.StatusDescription, and the tool message must not echo the argument either.
        using (var errorCall = TestMcpHttp.Post(
                   TestMcpHttp.CallBody(1, "tools/call", new { name = "get_fact", arguments = new { id = SecretArgument } }),
                   traceparent: $"00-{TraceId}-{ErrorParent}-01"))
        {
            var response = await http.SendAsync(errorCall);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            var body = await JsonAsync(response);
            var result = body.GetProperty("result");
            await Assert.That(result.GetProperty("isError").GetBoolean()).IsTrue();
            var text = result.GetProperty("content")[0].GetProperty("text").GetString()!;
            await Assert.That(text.Contains(SecretArgument, StringComparison.Ordinal)).IsFalse();
        }

        // resources/read of a subject whose name is secret: the SDK names the span and tags it with
        // mcp.resource.uri, both of which must be scrubbed before any listener sees the span.
        using (var read = TestMcpHttp.Post(
                   TestMcpHttp.CallBody(2, "resources/read", new { uri = "dossier://subject/" + SecretSubject }),
                   traceparent: $"00-{TraceId}-{ReadParent}-01"))
        {
            var response = await http.SendAsync(read);
            await Assert.That((int)response.StatusCode).IsEqualTo(200);
            var body = await JsonAsync(response);
            var text = body.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString()!;
            await Assert.That(text.Contains(SecretFact, StringComparison.Ordinal)).IsTrue();
        }

        _ = await spans.WaitForAsync(span => span.Tag("gen_ai.tool.name") == "get_fact");
        _ = await spans.WaitForAsync(span => span.Tag("mcp.method.name") == "resources/read");

        foreach (var span in spans.All)
        {
            var blob = span.SearchableText;
            await Assert.That(blob.Contains(SecretFact, StringComparison.Ordinal)).IsFalse();
            await Assert.That(blob.Contains(SecretSubject, StringComparison.Ordinal)).IsFalse();
            await Assert.That(blob.Contains(SecretArgument, StringComparison.Ordinal)).IsFalse();
            await Assert.That(span.StatusDescription).IsNull();
            await Assert.That(span.Tags.ContainsKey("mcp.resource.uri")).IsFalse();
            await Assert.That(span.DisplayName.Contains("dossier://", StringComparison.Ordinal)).IsFalse();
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

        var httpSpan = await spans.WaitForAsync(span => span.Kind == ActivityKind.Server && span.ParentSpanId == Parent);
        await Assert.That(httpSpan.Tag("enduser.id")).IsEqualTo("user-1");
        foreach (var span in spans.All)
        {
            var blob = span.SearchableText;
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
    public async Task Telemetry_StderrListenerEscapesControlCharactersInTagValues()
    {
        using var writer = new StringWriter();
        using var listener = DossierTelemetry.EnableStderrTraceIfRequested("1", writer);
        using (var activity = DossierTelemetry.Source.StartActivity("test.span", ActivityKind.Internal))
        {
            activity?.SetTag("mcp.tool.name", "bad\r\nname\tvalue");
        }

        var output = writer.ToString();
        var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains("test.span", StringComparison.Ordinal))
            .ToArray();
        await Assert.That(lines.Length).IsEqualTo(1);
        await Assert.That(lines[0].Contains("bad\\r\\nname\\tvalue", StringComparison.Ordinal)).IsTrue();
        await Assert.That(lines[0].Contains('\r')).IsFalse();
        await Assert.That(lines[0].Contains('\t')).IsFalse();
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
        await Assert.That(stderr.Contains("name=initialize", StringComparison.Ordinal)).IsTrue();
        await Assert.That(stderr.Contains("name=ping", StringComparison.Ordinal)).IsTrue();
    }
}
