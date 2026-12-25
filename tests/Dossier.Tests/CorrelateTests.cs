using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Dossier.Tests;

public sealed class CorrelateTests
{
    private static List<string> Post(TempDb db, params FactInput[] facts) =>
        db.Store.PostFacts(Fixtures.Post("Widget", facts)).Response.Facts.Select(fact => fact.Id).ToList();

    private static CorrelateRequest Request(params string[] matchers) => new()
    {
        Subject = "Widget",
        Matchers = matchers.ToList(),
    };

    private static RefInput External(string target) => Fixtures.Ref(target, kind: "url");

    [Test]
    public async Task Correlate_SameRef_Proposes()
    {
        using var db = new TempDb();
        var ids = Post(
            db,
            Fixtures.Fact("first body", refs: new List<RefInput> { External("https://example.test/x") }),
            Fixtures.Fact("second body", refs: new List<RefInput> { External("https://example.test/x") }));

        var response = db.Store.Correlate(Request("same_ref"));

        await Assert.That(response.Proposed.Count).IsEqualTo(2);
        var pairs = response.Proposed.Select(proposal => (proposal.FactId, proposal.Ref.Target)).ToList();
        await Assert.That(pairs.Contains((ids[0], ids[1]))).IsTrue();
        await Assert.That(pairs.Contains((ids[1], ids[0]))).IsTrue();

        foreach (var proposal in response.Proposed)
        {
            await Assert.That(proposal.Ref.Rel).IsEqualTo("mentions");
            await Assert.That(proposal.Ref.Kind).IsEqualTo("fact");
            await Assert.That(proposal.Ref.Basis).IsEqualTo("derived");
        }
    }

    [Test]
    public async Task Correlate_SharedTag_Proposes()
    {
        using var db = new TempDb();
        var ids = Post(
            db,
            Fixtures.Fact("first tagged", tags: new List<string> { "alpha" }),
            Fixtures.Fact("second tagged", tags: new List<string> { "alpha" }));

        var response = db.Store.Correlate(Request("shared_tag"));

        await Assert.That(response.Proposed.Count).IsEqualTo(2);
        var pairs = response.Proposed.Select(proposal => (proposal.FactId, proposal.Ref.Target)).ToList();
        await Assert.That(pairs.Contains((ids[0], ids[1]))).IsTrue();
        await Assert.That(pairs.Contains((ids[1], ids[0]))).IsTrue();
    }

    [Test]
    public async Task Correlate_NeverEmitsObservedBasis()
    {
        using var db = new TempDb();
        Post(
            db,
            Fixtures.Fact(
                "first body",
                refs: new List<RefInput> { External("https://example.test/x") },
                tags: new List<string> { "shared" }),
            Fixtures.Fact(
                "second body",
                refs: new List<RefInput> { External("https://example.test/x") },
                tags: new List<string> { "shared" }));

        var response = db.Store.Correlate(Request());

        await Assert.That(response.Proposed.Count).IsGreaterThan(0);
        foreach (var proposal in response.Proposed)
        {
            await Assert.That(proposal.Ref.Basis).IsEqualTo("derived");
            await Assert.That(proposal.Ref.Basis == "observed").IsFalse();
        }
    }

    [Test]
    public async Task Correlate_WritesNothing()
    {
        using var db = new TempDb();
        Post(
            db,
            Fixtures.Fact("first body", refs: new List<RefInput> { External("https://example.test/x") }),
            Fixtures.Fact("second body", refs: new List<RefInput> { External("https://example.test/x") }));

        long factsBefore;
        long refsBefore;
        using (var connection = db.Store.OpenConnection())
        {
            factsBefore = Fixtures.Count(connection, "SELECT COUNT(*) FROM facts");
            refsBefore = Fixtures.Count(connection, "SELECT COUNT(*) FROM refs");
        }

        var response = db.Store.Correlate(Request("same_ref"));

        long factsAfter;
        long refsAfter;
        using (var connection = db.Store.OpenConnection())
        {
            factsAfter = Fixtures.Count(connection, "SELECT COUNT(*) FROM facts");
            refsAfter = Fixtures.Count(connection, "SELECT COUNT(*) FROM refs");
        }

        await Assert.That(response.Proposed.Count).IsGreaterThan(0);
        await Assert.That(factsAfter).IsEqualTo(factsBefore);
        await Assert.That(refsAfter).IsEqualTo(refsBefore);
    }

    [Test]
    public async Task Correlate_IsDeterministic()
    {
        using var db = new TempDb();
        Post(
            db,
            Fixtures.Fact(
                "first body",
                refs: new List<RefInput> { External("https://example.test/x") },
                tags: new List<string> { "shared" }),
            Fixtures.Fact(
                "second body",
                refs: new List<RefInput> { External("https://example.test/x") },
                tags: new List<string> { "shared" }),
            Fixtures.Fact("third body", tags: new List<string> { "shared" }));

        var first = JsonSerializer.Serialize(db.Store.Correlate(Request()), JsonCodec.Options);
        var second = JsonSerializer.Serialize(db.Store.Correlate(Request()), JsonCodec.Options);

        await Assert.That(second).IsEqualTo(first);
    }

    [Test]
    public async Task Correlate_CapsAt200()
    {
        using var db = new TempDb();
        var facts = Enumerable.Range(0, 21)
            .Select(index => Fixtures.Fact($"bulk fact number {index} with a distinct body", tags: new List<string> { "bulk" }))
            .ToArray();
        Post(db, facts);

        var response = db.Store.Correlate(Request("shared_tag"));

        await Assert.That(response.Proposed.Count).IsEqualTo(200);
        await Assert.That(response.Truncated == true).IsTrue();

        var ordered = response.Proposed
            .Select(proposal => (proposal.FactId, proposal.Ref.Target))
            .ToList();
        var sorted = ordered
            .OrderBy(pair => pair.FactId, StringComparer.Ordinal)
            .ThenBy(pair => pair.Target, StringComparer.Ordinal)
            .ToList();
        await Assert.That(ordered.SequenceEqual(sorted)).IsTrue();
    }

    [Test]
    public async Task Correlate_ExactlyAtCap_IsNotTruncated()
    {
        using var db = new TempDb();
        // 10 facts share tag a (90 pairs) and 11 others share tag b (110 pairs): exactly 200.
        var facts = Enumerable.Range(0, 21)
            .Select(index => Fixtures.Fact($"cap fact {index} with a distinct body", tags: new List<string> { index < 10 ? "a" : "b" }))
            .ToArray();
        Post(db, facts);

        var response = db.Store.Correlate(Request("shared_tag"));

        await Assert.That(response.Proposed.Count).IsEqualTo(200);
        await Assert.That(response.Truncated).IsNull();
    }

    [Test]
    [Arguments(12)]
    [Arguments(40)]
    public async Task Correlate_MatchesBruteForcePairs(int count)
    {
        using var db = new TempDb();
        var random = new Random(count);
        var facts = Enumerable.Range(0, count)
            .Select(index => Fixtures.Fact(
                $"overlap fact {index} with a distinct body",
                refs: new List<RefInput> { External($"https://example.test/{random.Next(4)}") },
                tags: new List<string> { $"t{random.Next(5)}", $"u{random.Next(3)}" }))
            .ToArray();
        var ids = Post(db, facts);

        var groups = new List<List<string>>();
        for (var index = 0; index < count; index++)
        {
            foreach (var key in new[] { facts[index].Refs![0].Target!, facts[index].Tags![0], facts[index].Tags![1] })
            {
                groups.Add(Enumerable.Range(0, count)
                    .Where(other => facts[other].Refs![0].Target == key || facts[other].Tags!.Contains(key))
                    .Select(other => ids[other])
                    .ToList());
            }
        }

        var expected = groups
            .SelectMany(group => group.SelectMany(fact => group.Where(other => other != fact).Select(other => (fact, other))))
            .Distinct()
            .OrderBy(pair => pair.fact, StringComparer.Ordinal)
            .ThenBy(pair => pair.other, StringComparer.Ordinal)
            .ToList();

        var response = db.Store.Correlate(Request());
        var actual = response.Proposed.Select(proposal => (proposal.FactId, proposal.Ref.Target!)).ToList();

        await Assert.That(actual.SequenceEqual(expected.Take(200))).IsTrue();
        await Assert.That(response.Truncated == true).IsEqualTo(expected.Count > 200);
    }
}
