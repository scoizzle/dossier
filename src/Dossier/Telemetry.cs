using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Dossier;

/// <summary>
/// Opt-in stderr span output for Dossier's hosting stack. Spans come from the official MCP SDK
/// ("Experimental.ModelContextProtocol"), ASP.NET Core ("Microsoft.AspNetCore") and any remaining
/// Dossier source; the listener only prints allowlisted tag keys, so request bodies, tool arguments,
/// results, fact text and Authorization headers never reach stderr.
/// </summary>
public static class DossierTelemetry
{
    public const string SourceName = "Dossier";
    public const string TraceEnvironmentVariable = "DOSSIER_TRACE";

    private static readonly HashSet<string> ListenedSources = new(StringComparer.Ordinal)
    {
        SourceName,
        "Experimental.ModelContextProtocol",
        "Microsoft.AspNetCore",
    };

    public static readonly ActivitySource Source = new(SourceName, AppVersion.Current);

    /// <summary>
    /// Always-on redaction listener. The MCP SDK copies an <c>isError</c> tool result into
    /// <see cref="Activity.StatusDescription"/>, names resource spans after the resource URI and tags
    /// them with <c>mcp.resource.uri</c>. Scrubbing those before any span leaves the process keeps
    /// tool errors, arguments, results and subject names out of every Activity listener, not just the
    /// opt-in stderr writer. Registered from the static constructor so it comes before opt-in listeners.
    /// </summary>
    private static readonly ActivityListener RedactionListener = CreateRedactionListener();

    static DossierTelemetry()
    {
        ActivitySource.AddActivityListener(RedactionListener);
    }

    /// <summary>Forces the always-on redaction listener to be registered before other listeners.</summary>
    internal static void EnsureRedactionListener()
    {
    }

    private static ActivityListener CreateRedactionListener()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = static source => source.Name is SourceName or "Experimental.ModelContextProtocol" or "Microsoft.AspNetCore",
            Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            SampleUsingParentId = static (ref ActivityCreationOptions<string> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStarted = ScrubActivity,
            ActivityStopped = ScrubActivity,
        };
        return listener;
    }

    /// <summary>Removes sensitive values the SDK puts on a span: status descriptions, resource URIs and resource names.</summary>
    internal static void ScrubActivity(Activity activity)
    {
        if (activity.StatusDescription is not null)
        {
            activity.SetStatus(activity.Status, null);
        }

        if (activity.DisplayName.StartsWith("resources/read ", StringComparison.Ordinal))
        {
            activity.DisplayName = "resources/read";
        }

        foreach (var key in activity.TagObjects.Select(tag => tag.Key).ToArray())
        {
            if (key == "mcp.resource.uri" || key.Contains("resource.uri", StringComparison.OrdinalIgnoreCase))
            {
                activity.SetTag(key, null);
            }
        }
    }

    private static readonly HashSet<string> AllowedTags = new(StringComparer.Ordinal)
    {
        "http.request.method",
        "url.path",
        "url.scheme",
        "server.address",
        "server.port",
        "http.route",
        "network.protocol.version",
        "network.protocol.name",
        "network.transport",
        "client.address",
        "http.response.status_code",
        "mcp.method.name",
        "mcp.tool.name",
        "mcp.session.id",
        "mcp.protocol.version",
        "jsonrpc.request.id",
        "rpc.system",
        "rpc.jsonrpc.version",
        "gen_ai.tool.name",
        "gen_ai.operation.name",
        "enduser.id",
        "error.type",
    };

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
            ShouldListenTo = static source => source.Name is SourceName or "Experimental.ModelContextProtocol" or "Microsoft.AspNetCore",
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

            var displayName = activity.DisplayName.StartsWith("resources/read ", StringComparison.Ordinal)
                ? "resources/read"
                : activity.DisplayName;
            builder.Append(" kind=").Append(activity.Kind)
                .Append(" name=").Append(displayName)
                .Append(" status=").Append(activity.Status)
                .Append(" duration_ms=").Append(activity.Duration.TotalMilliseconds.ToString("0.###", CultureInfo.InvariantCulture));

            if (activity.TagObjects.Any())
            {
                builder.Append(" tags={");
                var first = true;
                foreach (var tag in activity.TagObjects)
                {
                    if (!AllowedTags.Contains(tag.Key))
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
                            if (!AllowedTags.Contains(tag.Key) && tag.Key != "exception.type")
                            {
                                continue;
                            }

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

        var builder = new StringBuilder(text.Length + 2);
        builder.Append('"');
        foreach (var character in text)
        {
            switch (character)
            {
                case '\\':
                    builder.Append("\\\\");
                    break;
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\r':
                    builder.Append("\\r");
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (char.IsControl(character))
                    {
                        builder.Append("\\u").Append(((int)character).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(character);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }
}
