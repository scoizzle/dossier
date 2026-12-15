using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;

namespace Dossier;

/// <summary>
/// OpenTelemetry-compatible spans for Dossier's HTTP and MCP surfaces. One ActivitySource named
/// "Dossier", versioned with the build. Span output to stderr is opt-in through DOSSIER_TRACE=1
/// (stdout stays protocol-only for stdio MCP).
/// </summary>
public static class DossierTelemetry
{
    public const string SourceName = "Dossier";
    public const string TraceEnvironmentVariable = "DOSSIER_TRACE";

    public static readonly ActivitySource Source = new(SourceName, AppVersion.Current);

    private static readonly string[] AllowedHeaderNames =
    [
        "http.request.method",
        "url.path",
        "url.scheme",
        "server.address",
        "server.port",
        "http.route",
        "network.protocol.version",
        "client.address",
        "http.response.status_code",
    ];

    /// <summary>
    /// Starts the inbound HTTP server span. A valid incoming W3C traceparent (and optional
    /// tracestate) becomes the parent context; otherwise this is a new root span.
    /// </summary>
    public static Activity? StartHttpServer(HttpListenerRequest request)
    {
        var traceparent = request.Headers["traceparent"];
        var tracestate = request.Headers["tracestate"];
        ActivityContext parent = default;
        var hasParent = traceparent is not null && ActivityContext.TryParse(traceparent, tracestate, isRemote: true, out parent);

        var method = request.HttpMethod;
        var path = request.Url?.AbsolutePath ?? "/";
        var tags = new ActivityTagsCollection
        {
            ["http.request.method"] = method,
            ["url.path"] = path,
            ["url.scheme"] = request.Url?.Scheme ?? "http",
            ["server.port"] = PortOf(request),
            ["http.route"] = path,
            ["network.protocol.version"] = request.ProtocolVersion is { } version ? $"{version.Major}.{version.Minor}" : "1.1",
        };

        if (!string.IsNullOrEmpty(request.Url?.Host))
        {
            tags["server.address"] = request.Url!.Host;
        }

        if (request.RemoteEndPoint is { } remote)
        {
            tags["client.address"] = remote.Address.ToString();
        }

        var name = $"{method} {path}";
        return Source.StartActivity(name, ActivityKind.Server, hasParent ? parent : default, tags);
    }

    private static int PortOf(HttpListenerRequest request)
    {
        if (request.Url is { } url && url.Port > 0)
        {
            return url.Port;
        }

        return request.LocalEndPoint?.Port ?? 0;
    }

    public static void CompleteHttpServer(Activity? activity, int statusCode)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetTag("http.response.status_code", statusCode);
        if (statusCode >= 500)
        {
            SetError(activity, "HttpError", $"HTTP {statusCode}");
        }
    }

    /// <summary>Records an error without ever copying request bodies, headers, tool arguments or results.</summary>
    public static void SetError(Activity? activity, string type, string safeMessage)
    {
        if (activity is null)
        {
            return;
        }

        activity.SetStatus(ActivityStatusCode.Error);
        activity.AddEvent(new ActivityEvent("exception", tags: new ActivityTagsCollection
        {
            ["exception.type"] = type,
            ["exception.message"] = safeMessage,
        }));
    }

    public static Activity? StartMcpMethod(string method, System.Text.Json.Nodes.JsonNode? id)
    {
        var tags = new ActivityTagsCollection
        {
            ["mcp.method.name"] = method,
            ["rpc.system"] = "jsonrpc",
            ["rpc.jsonrpc.version"] = "2.0",
        };
        if (id is System.Text.Json.Nodes.JsonValue value
            && value.TryGetValue<string>(out var stringId))
        {
            tags["jsonrpc.request.id"] = stringId;
        }
        else if (id is System.Text.Json.Nodes.JsonValue numeric && numeric.TryGetValue<long>(out var longId))
        {
            tags["jsonrpc.request.id"] = longId;
        }

        return StartInternal("mcp." + method, tags);
    }

    private static Activity? StartInternal(string name, ActivityTagsCollection tags) =>
        Source.StartActivity(name, ActivityKind.Internal, Activity.Current?.Context ?? default, tags);

    public static Activity? StartToolCall(string toolName) =>
        StartInternal("mcp.tool", new ActivityTagsCollection
        {
            ["mcp.tool.name"] = toolName,
            ["mcp.method.name"] = "tools/call",
        });

    public static Activity? StartSessionCreate(string sessionId) =>
        StartInternal("mcp.session.create", new ActivityTagsCollection
        {
            ["mcp.session.id"] = sessionId,
        });

    public static Activity? StartSessionClose(string sessionId, string reason) =>
        StartInternal("mcp.session.close", new ActivityTagsCollection
        {
            ["mcp.session.id"] = sessionId,
            ["mcp.session.close_reason"] = reason,
        });

    public static Activity? StartSseStream(string sessionId) =>
        StartInternal("mcp.sse.stream", new ActivityTagsCollection
        {
            ["mcp.session.id"] = sessionId,
        });

    /// <summary>
    /// Registers the stderr span printer when the environment variable is set to 1/true. The
    /// listener never writes to stdout. Returns null when tracing is off.
    /// </summary>
    public static ActivityListener? EnableStderrTraceIfRequested(string? value, TextWriter? output = null)
    {
        if (value is null
            || !(value.Equals("1", StringComparison.Ordinal)
                 || value.Equals("true", StringComparison.OrdinalIgnoreCase)
                 || value.Equals("yes", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return EnableStderrTrace(output ?? Console.Error);
    }

    public static ActivityListener EnableStderrTrace(TextWriter output)
    {
        var writer = TextWriter.Synchronized(output);
        var listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == SourceName,
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => WriteSpan(writer, activity),
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private static void WriteSpan(TextWriter writer, Activity activity)
    {
        try
        {
            var builder = new StringBuilder(256);
            builder.Append("[Dossier] trace=").Append(activity.TraceId.ToString())
                .Append(" span=").Append(activity.SpanId.ToString());
            if (activity.ParentSpanId != default)
            {
                builder.Append(" parent=").Append(activity.ParentSpanId.ToString());
            }

            builder.Append(" kind=").Append(activity.Kind)
                .Append(" name=").Append(activity.DisplayName)
                .Append(" status=").Append(activity.Status)
                .Append(" duration_ms=").Append(activity.Duration.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture));

            if (activity.TagObjects.Any())
            {
                builder.Append(" tags={");
                var first = true;
                foreach (var tag in activity.TagObjects)
                {
                    if (!AllowedHeaderNames.Contains(tag.Key) && !tag.Key.StartsWith("mcp.", StringComparison.Ordinal)
                        && !tag.Key.StartsWith("jsonrpc.", StringComparison.Ordinal)
                        && !tag.Key.StartsWith("rpc.", StringComparison.Ordinal)
                        && tag.Key != "enduser.id")
                    {
                        continue;
                    }

                    if (!first)
                    {
                        builder.Append(", ");
                    }

                    first = false;
                    builder.Append(tag.Key).Append('=').Append(FormatValue(tag.Value));
                }

                builder.Append('}');
            }

            if (activity.Events.Any())
            {
                builder.Append(" events=[");
                var first = true;
                foreach (var item in activity.Events)
                {
                    if (!first)
                    {
                        builder.Append(", ");
                    }

                    first = false;
                    builder.Append(item.Name);
                    if (item.Tags is { } eventTags && eventTags.Any())
                    {
                        builder.Append('{');
                        var firstTag = true;
                        foreach (var tag in eventTags)
                        {
                            if (!firstTag)
                            {
                                builder.Append(", ");
                            }

                            firstTag = false;
                            builder.Append(tag.Key).Append('=').Append(FormatValue(tag.Value));
                        }

                        builder.Append('}');
                    }
                }

                builder.Append(']');
            }

            builder.AppendLine();
            writer.Write(builder.ToString());
            writer.Flush();
        }
        catch (ObjectDisposedException)
        {
        }
        catch (IOException)
        {
        }
    }

    private static string FormatValue(object? value)
    {
        var text = value switch
        {
            null => "null",
            string s => s,
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };
        return '"' + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + '"';
    }
}
