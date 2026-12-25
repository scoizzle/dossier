using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Dossier.Tests;

public sealed class StoreSchemaTests
{
    [Test]
    public async Task Schema_CreatesEveryTableAndIndexOnFirstUse()
    {
        using var db = new TempDb();
        using var connection = db.Store.OpenConnection();

        foreach (var table in new[] { "subjects", "slots", "facts", "refs", "attachments", "facts_fts", "meta" })
        {
            await Assert.That(Fixtures.Count(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = $name", ("$name", table)))
                .IsEqualTo(1);
        }

        foreach (var index in new[] { "idx_refs_target", "idx_refs_fact_id", "idx_facts_subject_id", "idx_facts_content_hash" })
        {
            await Assert.That(Fixtures.Count(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = $name", ("$name", index)))
                .IsEqualTo(1);
        }
    }

    [Test]
    public async Task Schema_MovesAContentStoringFtsIndexToTheContentlessOne()
    {
        using var db = new TempDb();
        var kept = db.Store.PostFacts(Fixtures.Post("Widget", Fixtures.Fact("the zeppelin hangar"))).Response.Facts[0].Id;
        var gone = db.Store.PostFacts(Fixtures.Post("Widget", Fixtures.Fact("the zeppelin mooring"))).Response.Facts[0].Id;
        using (var old = db.Store.OpenConnection())
        using (var downgrade = old.CreateCommand())
        {
            // The index as stores made before the contentless table hold it: a full copy of text and tags.
            downgrade.CommandText = """
                DROP TABLE facts_fts;
                CREATE VIRTUAL TABLE facts_fts USING fts5(text, tags);
                INSERT INTO facts_fts(rowid, text, tags) SELECT rowid, text, '' FROM facts;
                """;
            downgrade.ExecuteNonQuery();
        }

        var reopened = new DossierStore(db.DbPath);
        using (var connection = reopened.OpenConnection())
        {
            await Assert.That(Fixtures.Count(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'facts_fts' AND sql LIKE '%content=''''%'")).IsEqualTo(1);
            await Assert.That(Fixtures.Count(connection, "SELECT COUNT(*) FROM sqlite_master WHERE name = 'facts_fts_content'")).IsEqualTo(0);
        }

        // What was searchable stays searchable, and retract still takes a fact out of the index.
        var hits = reopened.Search(new SearchRequest { Q = "zeppelin" }).Hits.Select(hit => hit.Id).ToList();
        await Assert.That(hits).IsEquivalentTo(new[] { kept, gone });
        reopened.Retract(gone);
        await Assert.That(reopened.Search(new SearchRequest { Q = "zeppelin" }).Hits.Select(hit => hit.Id).ToList()).IsEquivalentTo(new[] { kept });
        await Assert.That(reopened.Search(new SearchRequest { Q = "mooring", Status = "retracted" }).Hits.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Schema_CreatesRevisionTriggersAndSeedRow()
    {
        using var db = new TempDb();
        using var connection = db.Store.OpenConnection();

        var expected = new List<string>();
        foreach (var table in new[] { "facts", "subjects", "refs", "slots" })
        {
            foreach (var op in new[] { "insert", "update", "delete" })
            {
                expected.Add($"trg_{table}_{op}");
            }
        }

        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'trigger' AND name LIKE 'trg_%' ORDER BY name";
        var actual = new List<string>();
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                actual.Add(reader.GetString(0));
            }
        }

        expected.Sort(StringComparer.Ordinal);
        await Assert.That(actual.Count).IsEqualTo(12);
        await Assert.That(string.Join(",", actual)).IsEqualTo(string.Join(",", expected));
        await Assert.That((string?)Fixtures.Scalar(connection, "SELECT value FROM meta WHERE key = 'revision'")).IsEqualTo("0");
    }

    [Test]
    public async Task Schema_EnablesWal()
    {
        using var db = new TempDb();
        using var connection = db.Store.OpenConnection();

        await Assert.That((string?)Fixtures.Scalar(connection, "PRAGMA journal_mode")).IsEqualTo("wal");
    }
}
