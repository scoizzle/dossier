using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Dossier.Tests;

/// <summary>Per-test database directory, deleted on dispose.</summary>
internal sealed class TempDb : IDisposable
{
    public TempDb()
    {
        Directory = Path.Combine(Path.GetTempPath(), "dossier-tests", Guid.NewGuid().ToString("N"));
        System.IO.Directory.CreateDirectory(Directory);
        DbPath = Path.Combine(Directory, "dossier.db");
        Store = new DossierStore(DbPath);
    }

    public string Directory { get; }

    public string DbPath { get; }

    public DossierStore Store { get; }

    /// <summary>
    /// Releases only this store's pooled handles. SqliteConnection.ClearAllPools() is
    /// process-wide and disposes handles that parallel tests are acquiring, which
    /// surfaced as intermittent ObjectDisposedException.
    /// </summary>
    internal static void ClearPool(DossierStore store)
    {
        using var connection = store.OpenConnection();
        SqliteConnection.ClearPool(connection);
    }

    public void Dispose()
    {
        ClearPool(Store);
        try
        {
            System.IO.Directory.Delete(Directory, recursive: true);
        }
        catch (IOException)
        {
            // A leaked handle on a temp dir is not a test failure.
        }
    }
}

internal static class Fixtures
{
    public static PostFactsRequest Post(string name, params FactInput[] facts) => new()
    {
        Subject = new SubjectInput { Name = name },
        Facts = facts.ToList(),
    };

    public static FactInput Fact(
        string text,
        string? key = null,
        string? localId = null,
        List<RefInput>? refs = null,
        JsonElement? data = null,
        List<string>? tags = null,
        List<AttachmentInput>? attachments = null) => new()
    {
        Kind = "note",
        Text = text,
        Key = key,
        LocalId = localId,
        Refs = refs,
        Data = data,
        Tags = tags,
        Attachments = attachments,
    };

    public static RefInput Ref(
        string target,
        string? basis = "observed",
        string kind = "fact",
        string rel = "mentions",
        string? rev = null) => new()
    {
        Rel = rel,
        Kind = kind,
        Target = target,
        Basis = basis,
        Rev = rev,
    };

    public static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    public static long Count(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return Convert.ToInt64(command.ExecuteScalar());
    }

    public static object? Scalar(SqliteConnection connection, string sql, params (string Name, object? Value)[] parameters)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command.ExecuteScalar();
    }
}

internal static class TestServers
{
    /// <summary>
    /// Starts a web server on a fresh random port. The previous pattern reserved an ephemeral
    /// port with a TcpListener, released it, then bound the same number, so another process could
    /// claim the port in the gap. Here the port is bound directly and a failed bind is retried on
    /// a new port, bounded and without sleeps. The range avoids the OS ephemeral range used by
    /// outgoing test connections.
    /// </summary>
    public static Task<WebServer> StartAsync(DossierStore store, TimeSpan? revisionPollInterval = null, WebServerOptions? options = null)
    {
        const int FirstPort = 20_000;
        const int LastPortExclusive = 32_000;
        const int Attempts = 50;

        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            var server = new WebServer(store, Random.Shared.Next(FirstPort, LastPortExclusive), revisionPollInterval, options);
            try
            {
                server.Start();
            }
            catch (Exception exception) when (exception is IOException or SocketException or HttpListenerException)
            {
                server.Dispose();
                continue;
            }

            return Task.FromResult(server);
        }

        throw new InvalidOperationException($"could not bind a loopback port after {Attempts} attempts");
    }
}
