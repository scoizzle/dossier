using System.Diagnostics;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Dossier.Tests;

public sealed class CompileTests
{
    private static void Exec(TempDb db, string sql, params (string Name, object? Value)[] parameters)
    {
        using var connection = db.Store.OpenConnection();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        command.ExecuteNonQuery();
        SqliteConnection.ClearPool(connection);
    }

    private static string At(int minutes) => new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero).AddMinutes(minutes).ToString("O");

    private static void SetCreated(TempDb db, string id, int minutes) =>
        Exec(db, "UPDATE facts SET created_at = $c WHERE id = $id", ("$c", At(minutes)), ("$id", id));

    private static CompileRequest Full(string subject = "Widget", int? budget = null) =>
        new() { Subject = subject, Depth = "full", Budget = budget, BudgetMode = "strict" };

    private static List<string> Post(TempDb db, string subject, params FactInput[] facts) =>
        db.Store.PostFacts(Fixtures.Post(subject, facts)).Response.Facts.Select(f => f.Id).ToList();

    [Test]
    public async Task Compile_IsDeterministic()
    {
        using var db = new TempDb();
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact("alpha beta gamma delta epsilon"),
            Fixtures.Fact("zeta eta theta iota kappa"),
            Fixtures.Fact("lambda mu nu xi omicron"));
        for (var i = 0; i < ids.Count; i++)
        {
            SetCreated(db, ids[i], i);
        }

        var request = Full();
        request.Needs = new List<string> { "alpha", "missing thing" };
        var first = JsonSerializer.Serialize(db.Store.Compile(request), JsonCodec.Options);
        var second = JsonSerializer.Serialize(db.Store.Compile(request), JsonCodec.Options);

        await Assert.That(second).IsEqualTo(first);
    }

    [Test]
    public async Task CandidateSet_ExcludesSupersededAndRetracted()
    {
        using var db = new TempDb();
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact("live one here"),
            Fixtures.Fact("superseded one here"),
            Fixtures.Fact("retracted one here"),
            Fixtures.Fact("contested one here"),
            Fixtures.Fact("stale one here"));
        Exec(db, "UPDATE facts SET status = 'superseded' WHERE id = $id", ("$id", ids[1]));
        Exec(db, "UPDATE facts SET status = 'retracted' WHERE id = $id", ("$id", ids[2]));
        Exec(db, "UPDATE facts SET status = 'contested' WHERE id = $id", ("$id", ids[3]));
        Exec(db, "UPDATE facts SET status = 'stale' WHERE id = $id", ("$id", ids[4]));

        var emitted = db.Store.Compile(Full()).Facts.Select(f => f.Id).ToHashSet();

        await Assert.That(emitted.SetEquals(new[] { ids[0], ids[3], ids[4] })).IsTrue();
    }

    [Test]
    public async Task CandidateSet_ExcludesDossierKind()
    {
        using var db = new TempDb();
        var ids = Post(db, "Widget", Fixtures.Fact("a normal fact"), Fixtures.Fact("a compiled dossier fact"));
        Exec(db, "UPDATE facts SET kind = 'dossier' WHERE id = $id", ("$id", ids[1]));

        var emitted = db.Store.Compile(Full()).Facts.Select(f => f.Id).ToList();

        await Assert.That(emitted.Count).IsEqualTo(1);
        await Assert.That(emitted[0]).IsEqualTo(ids[0]);
    }

    [Test]
    public async Task Descendants_IncludesChildFactsToDepth3()
    {
        using var db = new TempDb();
        var rootFacts = db.Store.PostFacts(Fixtures.Post("Root", Fixtures.Fact("root fact text")));
        var chain = new List<string> { rootFacts.Response.Subject.Id };
        var factIds = new List<string> { rootFacts.Response.Facts[0].Id };
        for (var level = 1; level <= 4; level++)
        {
            var posted = db.Store.PostFacts(new PostFactsRequest
            {
                Subject = new SubjectInput { Name = $"Level{level}", Parent = chain[^1] },
                Facts = new List<FactInput> { Fixtures.Fact($"level {level} fact text") },
            });
            chain.Add(posted.Response.Subject.Id);
            factIds.Add(posted.Response.Facts[0].Id);
        }

        var without = db.Store.Compile(Full("Root")).Facts.Select(f => f.Id).ToList();
        var request = Full("Root");
        request.Descendants = true;
        var with = db.Store.Compile(request).Facts.Select(f => f.Id).ToHashSet();

        await Assert.That(without.Count).IsEqualTo(1);
        await Assert.That(with.SetEquals(factIds.Take(4))).IsTrue();
        await Assert.That(with.Contains(factIds[4])).IsFalse();
    }

    [Test]
    public async Task Ranking_ConfidenceAndCentralityOrderFacts()
    {
        using var db = new TempDb();
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact("plain fact number one"),
            Fixtures.Fact("plain fact number two"),
            Fixtures.Fact("plain fact number three"));
        SetCreated(db, ids[0], 0);
        SetCreated(db, ids[1], 0);
        SetCreated(db, ids[2], 0);
        Exec(db, "UPDATE facts SET confidence = 0.2 WHERE id = $id", ("$id", ids[0]));
        Exec(db, "UPDATE facts SET confidence = 1.0 WHERE id = $id", ("$id", ids[1]));
        Exec(db, "UPDATE facts SET confidence = 0.2 WHERE id = $id", ("$id", ids[2]));
        // Two inbound refs make ids[2] central; it should beat ids[0] at equal confidence.
        Post(db, "Other", Fixtures.Fact("points at it", refs: new List<RefInput> { Fixtures.Ref(ids[2]) }));
        Post(db, "Other", Fixtures.Fact("also points", refs: new List<RefInput> { Fixtures.Ref(ids[2]) }));

        var order = db.Store.Compile(Full()).Facts.Select(f => f.Id).ToList();

        // ids[2]: 0.2 + 1.0 centrality beats ids[1]: 1.0 confidence beats ids[0]: 0.2.
        await Assert.That(order.SequenceEqual(new[] { ids[2], ids[1], ids[0] })).IsTrue();
    }

    [Test]
    public async Task RecencyWeight_ZeroRemovesRecencyEffect()
    {
        using var db = new TempDb();
        var ids = Post(db, "Widget", Fixtures.Fact("older fact with text"), Fixtures.Fact("newer fact with text"));
        SetCreated(db, ids[0], 0);
        SetCreated(db, ids[1], 100);
        Exec(db, "UPDATE facts SET confidence = 0.8 WHERE id = $id", ("$id", ids[0]));
        Exec(db, "UPDATE facts SET confidence = 0.75 WHERE id = $id", ("$id", ids[1]));

        var zero = Full();
        zero.Rank = new RankOptions { Recency = 0 };
        var heavy = Full();
        heavy.Rank = new RankOptions { Recency = 1 };

        var zeroOrder = db.Store.Compile(zero).Facts.Select(f => f.Id).ToList();
        var heavyOrder = db.Store.Compile(heavy).Facts.Select(f => f.Id).ToList();

        await Assert.That(zeroOrder[0]).IsEqualTo(ids[0]);
        await Assert.That(heavyOrder[0]).IsEqualTo(ids[1]);
    }

    [Test]
    public async Task Dedupe_ClustersAtJaccardThresholdAndKeepsCites()
    {
        using var db = new TempDb();
        // 20 shared tokens vs 17 of them: Jaccard 17/20 = 0.85 exactly, so it clusters.
        var shared = string.Join(' ', Enumerable.Range(1, 17).Select(i => $"w{i}"));
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact(shared + " x1 x2 x3"),
            Fixtures.Fact(shared),
            Fixtures.Fact(shared + " y1 y2 y3 y4 y5 y6"),
            Fixtures.Fact("one two three"),
            Fixtures.Fact("three two one"));
        Exec(db, "UPDATE facts SET confidence = 0.5 WHERE id = $id", ("$id", ids[0]));
        Exec(db, "UPDATE facts SET confidence = 0.5 WHERE id = $id", ("$id", ids[2]));

        var dossier = db.Store.Compile(Full());
        var head = dossier.Facts.Single(f => f.Id == ids[1]);

        // ids[0] (17/20 = 0.85) collapses into ids[1]; ids[2] (17/23) does not.
        await Assert.That(head.Cites![0]).IsEqualTo(ids[1]);
        await Assert.That(head.Cites!.Skip(1).SequenceEqual(new[] { ids[0] })).IsTrue();
        await Assert.That(dossier.Facts.Any(f => f.Id == ids[0])).IsFalse();
        await Assert.That(dossier.Facts.Any(f => f.Id == ids[2])).IsTrue();
        // Short facts (<4 tokens) are never clustered, even when identical.
        await Assert.That(dossier.Facts.Count(f => f.Text is "one two three" or "three two one")).IsEqualTo(2);
    }

    [Test]
    [Arguments(1)]
    [Arguments(2)]
    public async Task Dedupe_RandomNearDuplicates_MatchGreedyClustering(int seed)
    {
        using var db = new TempDb();
        var random = new Random(seed);
        var template = Enumerable.Range(1, 20).Select(i => $"w{i}").ToList();
        var facts = new List<FactInput>();
        for (var index = 0; index < 160; index++)
        {
            var tokens = index % 4 == 3
                ? Enumerable.Range(0, random.Next(3, 8)).Select(_ => $"r{random.Next(40)}").Distinct().ToList()
                : template.Where(_ => random.Next(10) > 0).Concat(Enumerable.Range(0, random.Next(4)).Select(_ => $"x{random.Next(6)}")).Distinct().ToList();
            var fact = Fixtures.Fact(string.Join(' ', tokens) + $" n{index}");
            fact.Confidence = random.Next(1, 10) / 10.0;
            facts.Add(fact);
        }

        var ids = Post(db, "Widget", facts.ToArray());
        var tokensById = ids
            .Select((id, index) => (id, set: facts[index].Text!.Split(' ').ToHashSet(StringComparer.Ordinal)))
            .ToDictionary(pair => pair.id, pair => pair.set, StringComparer.Ordinal);
        static double J(HashSet<string> a, HashSet<string> b) =>
            (double)a.Count(b.Contains) / (a.Count + b.Count - a.Count(b.Contains));

        var reps = db.Store.Compile(Full(budget: 10_000_000)).Facts;
        var covered = reps.SelectMany(f => f.Cites!).ToList();
        await Assert.That(covered.Count).IsEqualTo(ids.Count);
        await Assert.That(covered.ToHashSet().SetEquals(ids)).IsTrue();
        await Assert.That(reps.Sum(f => f.Cites!.Count - 1)).IsGreaterThan(20);

        for (var p = 0; p < reps.Count; p++)
        {
            var head = tokensById[reps[p].Id];
            foreach (var cited in reps[p].Cites!.Skip(1))
            {
                // Absorbed by the first earlier representative it is near, never a later one.
                await Assert.That(J(head, tokensById[cited]) >= 0.85).IsTrue();
                for (var q = 0; q < p; q++)
                {
                    var earlier = tokensById[reps[q].Id];
                    await Assert.That(earlier.Count >= 4 && J(earlier, tokensById[cited]) >= 0.85).IsFalse();
                }
            }

            for (var q = 0; q < p; q++)
            {
                // A representative is never near an earlier one, or it would have been absorbed.
                var earlier = tokensById[reps[q].Id];
                await Assert.That(earlier.Count >= 4 && head.Count >= 4 && J(earlier, head) >= 0.85).IsFalse();
            }
        }
    }

    [Test]
    public async Task Compile_StrictDedupeKeepsContestedAndLiveNearDuplicatesApart()
    {
        using var db = new TempDb();
        // 20 shared tokens plus one each: Jaccard 20/22 (~0.91), above the 0.85 cluster threshold.
        var shared = string.Join(' ', Enumerable.Range(1, 20).Select(i => $"d{i}"));
        var live = Post(db, "Widget", Fixtures.Fact(shared + " alpha"))[0];
        var contested = Post(db, "Widget", Fixtures.Fact(shared + " bravo"))[0];
        var refuter = Post(
            db,
            "Widget",
            Fixtures.Fact("an independent objection", refs: new List<RefInput> { Fixtures.Ref(contested, rel: "refutes") }))[0];

        var dossier = db.Store.Compile(Full(budget: 1_000_000));
        var lines = DossierStore.RenderMarkdown(dossier).Split('\n');

        // A contested fact and a live near-duplicate are different derived statuses: neither may
        // collapse into the other and hide its dispute behind a shared line.
        await Assert.That(dossier.Facts.Any(f => f.Id == live)).IsTrue();
        await Assert.That(dossier.Facts.Any(f => f.Id == contested)).IsTrue();
        var liveLine = lines.Single(line => line.Contains("[" + live + "]", StringComparison.Ordinal));
        var contestedLine = lines.Single(line => line.Contains("[" + contested + "]", StringComparison.Ordinal));
        await Assert.That(liveLine.Contains("contested:", StringComparison.Ordinal)).IsFalse();
        await Assert.That(contestedLine.Contains("contested:", StringComparison.Ordinal)).IsTrue();
        await Assert.That(contestedLine.Contains(refuter, StringComparison.Ordinal)).IsTrue();
    }

    /// <summary>Three facts with pairwise Jaccard 20/22 (~0.91), above the 0.85 cluster threshold.</summary>
    private static FactInput[] NearDuplicateCorpus()
    {
        var shared = string.Join(' ', Enumerable.Range(1, 20).Select(i => $"t{i}"));
        return new[]
        {
            Fixtures.Fact(shared + " alpha"),
            Fixtures.Fact(shared + " bravo"),
            Fixtures.Fact(shared + " charlie"),
        };
    }

    [Test]
    public async Task Compile_CompleteModeDoesNotClusterNearDuplicates()
    {
        using var db = new TempDb();
        var ids = Post(db, "Widget", NearDuplicateCorpus());

        var dossier = db.Store.Compile(new CompileRequest { Subject = "Widget", Depth = "full", Budget = 1_000_000 });

        await Assert.That(dossier.BudgetMode).IsEqualTo("complete");
        await Assert.That(dossier.Facts.Count).IsEqualTo(3);
        await Assert.That(dossier.Facts.Select(f => f.Id).OrderBy(f => f, StringComparer.Ordinal)
            .SequenceEqual(ids.OrderBy(f => f, StringComparer.Ordinal))).IsTrue();
        foreach (var fact in dossier.Facts)
        {
            await Assert.That(fact.Cites!.Count).IsEqualTo(1);
            await Assert.That(fact.Cites[0]).IsEqualTo(fact.Id);
        }

        await Assert.That(dossier.Dropped.Count).IsEqualTo(0);
    }

    [Test]
    public async Task Compile_StrictModeStillClustersNearDuplicates()
    {
        using var db = new TempDb();
        Post(db, "Widget", NearDuplicateCorpus());

        var dossier = db.Store.Compile(new CompileRequest
        {
            Subject = "Widget",
            Depth = "full",
            Budget = 1_000_000,
            BudgetMode = "strict",
        });

        await Assert.That(dossier.BudgetMode).IsEqualTo("strict");
        await Assert.That(dossier.Facts.Count).IsEqualTo(1);
        await Assert.That(dossier.Facts[0].Cites!.Count).IsGreaterThan(1);
    }

    [Test]
    public async Task Compile_CompleteModeHeaderReportsNoHoldingBack()
    {
        using var db = new TempDb();
        Post(db, "Widget", Fixtures.Fact("alpha beta gamma delta"), Fixtures.Fact("epsilon zeta eta theta"));

        var outDir = Path.Combine(db.Directory, "bundle");
        db.Store.Publish(new PublishOptions { Out = outDir });
        var index = Directory.EnumerateFiles(Path.Combine(outDir, "subjects"), "index.md", SearchOption.AllDirectories).Single();
        var line = File.ReadAllLines(index).Single(l => l.StartsWith("- Facts shown: ", StringComparison.Ordinal));

        await Assert.That(line).DoesNotContain(" of ");
        await Assert.That(line).Contains("facts");
    }

    [Test]
    public async Task Budget_DropsOverflowAndRecordsIds()
    {
        using var db = new TempDb();
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact("alpha one with some more words " + new string('a', 60)),
            Fixtures.Fact("bravo two with some more words " + new string('b', 60)),
            Fixtures.Fact("charlie three with some more words " + new string('c', 60)));
        for (var i = 0; i < 3; i++)
        {
            Exec(db, "UPDATE facts SET confidence = $c WHERE id = $id", ("$c", 0.9 - (i * 0.1)), ("$id", ids[i]));
            SetCreated(db, ids[i], 0);
        }

        var everything = db.Store.Compile(Full(budget: 10000));
        var perFact = everything.UsedTokens / 3;
        var tight = db.Store.Compile(Full(budget: (int)Math.Ceiling((perFact * 2 + 2) / 0.75)));

        await Assert.That(everything.Dropped.Count).IsEqualTo(0);
        await Assert.That(tight.Facts.Count).IsEqualTo(2);
        await Assert.That(tight.Facts.Select(f => f.Id).SequenceEqual(new[] { ids[0], ids[1] })).IsTrue();
        await Assert.That(tight.Dropped.SequenceEqual(new[] { ids[2] })).IsTrue();
    }

    [Test]
    public async Task Packing_SkipsOversizedCandidateAndEmitsLaterSmallerOnes()
    {
        using var db = new TempDb();
        var oversized = "oversized " + string.Join(' ', Enumerable.Range(0, 120).Select(i => $"blob{i}"));
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact(oversized),
            Fixtures.Fact("small one alpha beta"),
            Fixtures.Fact("small two gamma delta"));
        Exec(db, "UPDATE facts SET confidence = 0.95 WHERE id = $id", ("$id", ids[0]));
        Exec(db, "UPDATE facts SET confidence = 0.90 WHERE id = $id", ("$id", ids[1]));
        Exec(db, "UPDATE facts SET confidence = 0.85 WHERE id = $id", ("$id", ids[2]));
        for (var i = 0; i < 3; i++)
        {
            SetCreated(db, ids[i], 0);
        }

        // Rank order is the oversized fact, then the two small ones.
        var everything = db.Store.Compile(Full(budget: 1_000_000));
        await Assert.That(everything.Facts.Select(f => f.Id).SequenceEqual(ids)).IsTrue();
        var cost = everything.Facts.ToDictionary(
            f => f.Id,
            f => DossierStore.EstimateTokens(JsonSerializer.Serialize(f, JsonCodec.Options)));
        var slice = cost[ids[1]] + cost[ids[2]];
        await Assert.That(cost[ids[0]] > slice).IsTrue();

        var tight = db.Store.Compile(Full(budget: (int)Math.Ceiling(slice / 0.75)));

        // The large fact was skipped, not fatal: both later small facts are emitted in rank order.
        await Assert.That(tight.Facts.Select(f => f.Id).SequenceEqual(new[] { ids[1], ids[2] })).IsTrue();
        await Assert.That(tight.Dropped.SequenceEqual(new[] { ids[0] })).IsTrue();
    }

    [Test]
    public async Task Packing_StopsWhenRemainingBudgetCannotFitSmallestCandidate()
    {
        using var db = new TempDb();
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact("alpha bravo charlie delta"),
            Fixtures.Fact("echo foxtrot golf hotel"),
            Fixtures.Fact("india juliet kilo lima"),
            Fixtures.Fact("mike november oscar papa"),
            Fixtures.Fact("quebec romeo sierra tango"));
        for (var i = 0; i < ids.Count; i++)
        {
            Exec(db, "UPDATE facts SET confidence = 0.5 WHERE id = $id", ("$id", ids[i]));
            SetCreated(db, ids[i], 0);
        }

        var everything = db.Store.Compile(Full(budget: 1_000_000));
        var rankIds = everything.Facts.Select(f => f.Id).ToList();
        await Assert.That(rankIds.Count).IsEqualTo(5);
        var costs = everything.Facts
            .Select(f => DossierStore.EstimateTokens(JsonSerializer.Serialize(f, JsonCodec.Options)))
            .ToList();
        var slice = costs[0] + costs[1];

        var tight = db.Store.Compile(Full(budget: (int)Math.Ceiling(slice / 0.75)));

        await Assert.That(tight.Facts.Select(f => f.Id).SequenceEqual(rankIds.Take(2))).IsTrue();
        await Assert.That(tight.Facts.Count).IsEqualTo(2);
        await Assert.That(tight.Dropped.Count).IsEqualTo(3);
    }

    [Test]
    public async Task Packing_DroppedHasNoDuplicatesAndIsRankOrdered()
    {
        using var db = new TempDb();
        var facts = Enumerable.Range(1, 6)
            .Select(i => Fixtures.Fact($"pack{i} alpha{i} bravo{i} charlie{i}"))
            .ToArray();
        var ids = Post(db, "Widget", facts);
        for (var i = 0; i < ids.Count; i++)
        {
            Exec(db, "UPDATE facts SET confidence = $c WHERE id = $id", ("$c", 0.9 - (i * 0.1)), ("$id", ids[i]));
            SetCreated(db, ids[i], 0);
        }

        var everything = db.Store.Compile(Full(budget: 1_000_000));
        var rankIds = everything.Facts.Select(f => f.Id).ToList();
        await Assert.That(rankIds.Count).IsEqualTo(6);
        var costs = everything.Facts
            .Select(f => DossierStore.EstimateTokens(JsonSerializer.Serialize(f, JsonCodec.Options)))
            .ToList();
        var slice = costs[0] + costs[1];

        var tight = db.Store.Compile(Full(budget: (int)Math.Ceiling(slice / 0.75)));

        await Assert.That(tight.Dropped.Count).IsGreaterThan(0);
        await Assert.That(tight.Dropped.Distinct(StringComparer.Ordinal).Count()).IsEqualTo(tight.Dropped.Count);
        var expected = rankIds.Where(id => tight.Dropped.Contains(id)).ToList();
        await Assert.That(tight.Dropped.SequenceEqual(expected)).IsTrue();
    }

    [Test]
    public async Task Conflicts_ExemptFromBudgetAndExceedSlice()
    {
        using var db = new TempDb();
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact("first config", data: Fixtures.Json("""{"a":1,"b":1,"c":1,"d":1}""")),
            Fixtures.Fact("second config", data: Fixtures.Json("""{"a":2,"b":2,"c":2,"d":2}""")));

        var dossier = db.Store.Compile(Full(budget: 20));

        await Assert.That(dossier.Conflicts.Count).IsEqualTo(4);
        await Assert.That(dossier.UsedTokens).IsGreaterThan(dossier.BudgetTokens);
        await Assert.That(dossier.SelfCheck.ConflictsSurfaced).IsEqualTo(4);
        await Assert.That(dossier.Facts.Count).IsEqualTo(0);
        await Assert.That(dossier.Dropped.Count).IsEqualTo(ids.Count);
    }

    [Test]
    public async Task Conflict_FromSamePathDifferentValues()
    {
        using var db = new TempDb();
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact("first", data: Fixtures.Json("""{"cfg":{"port":80,"host":"x"}}""")),
            Fixtures.Fact("second", data: Fixtures.Json("""{"cfg":{"port":81,"host":"x"}}""")));

        var dossier = db.Store.Compile(Full());
        var conflict = dossier.Conflicts.Single();
        var json = JsonSerializer.Serialize(dossier, JsonCodec.Options);

        await Assert.That(conflict.Field).IsEqualTo("cfg.port");
        await Assert.That(conflict.Values.Select(v => v.Fact).SequenceEqual(ids.OrderBy(i => db.Store.Show(i)!.Fact.Text, StringComparer.Ordinal))).IsTrue();
        await Assert.That(conflict.Resolution).IsNull();
        await Assert.That(json.Contains("\"resolution\":null")).IsTrue();
    }

    [Test]
    public async Task Gap_EmittedForUnmetNeed()
    {
        using var db = new TempDb();
        Post(db, "Widget", Fixtures.Fact("the widget renders charts"));

        var request = Full();
        request.Needs = new List<string> { "deployment pipeline" };
        var dossier = db.Store.Compile(request);

        await Assert.That(dossier.Gaps.Count).IsEqualTo(1);
        await Assert.That(dossier.Gaps[0].Need).IsEqualTo("deployment pipeline");
        await Assert.That(dossier.Gaps[0].Reason).IsEqualTo("no fact");
    }

    [Test]
    public async Task Need_CoveredByTokensInTextOrTags()
    {
        using var db = new TempDb();
        Post(
            db,
            "Widget",
            Fixtures.Fact("the widget renders charts", tags: new List<string> { "frontend" }));

        var request = Full();
        request.Needs = new List<string> { "Renders the CHARTS", "frontend", "backend" };
        var dossier = db.Store.Compile(request);

        await Assert.That(dossier.Gaps.Select(g => g.Need).SequenceEqual(new[] { "backend" })).IsTrue();
    }

    [Test]
    public async Task IndexDepth_Under300Tokens()
    {
        using var db = new TempDb();
        var facts = Enumerable.Range(1, 20)
            .Select(i => Fixtures.Fact($"fact {i} " + string.Join(' ', Enumerable.Range(0, 60).Select(w => $"word{i}x{w}"))))
            .ToArray();
        Post(db, "Widget", facts);

        var dossier = db.Store.Compile(new CompileRequest { BudgetMode = "strict", Subject = "Widget" });
        // The index cap bounds the fact content, not the serialized envelope.
        var factTokens = dossier.Facts.Sum(f => DossierStore.EstimateIndexFactTokens(f, "json"));

        await Assert.That(dossier.Depth).IsEqualTo("index");
        await Assert.That(factTokens).IsLessThanOrEqualTo(300);
        await Assert.That(dossier.Facts.Count).IsLessThanOrEqualTo(8);
        await Assert.That(dossier.Facts.Count).IsGreaterThanOrEqualTo(3);
        await Assert.That(dossier.Facts.All(f => f.Text.Length <= 120)).IsTrue();
    }

    [Test]
    public async Task Budget_IsMeasuredInRenderedForm()
    {
        using var db = new TempDb();
        var facts = Enumerable.Range(1, 20)
            .Select(i => Fixtures.Fact($"rendered cost probe {i} " + string.Join(' ', Enumerable.Range(0, 8).Select(w => $"tok{i}x{w}"))))
            .ToArray();
        Post(db, "Widget", facts);

        var json = Full(budget: 1200);
        json.Format = "json";
        var markdown = Full(budget: 1200);
        markdown.Format = "markdown";

        var jsonDossier = db.Store.Compile(json);
        var markdownDossier = db.Store.Compile(markdown);

        // Same store and budget: markdown lines cost less than serialized FactViews, so more fit.
        await Assert.That(markdownDossier.Facts.Count).IsGreaterThan(jsonDossier.Facts.Count);
        await Assert.That(markdownDossier.UsedTokens).IsLessThan(jsonDossier.UsedTokens);
    }

    [Test]
    public async Task Markdown_StaysWithinBudget()
    {
        using var db = new TempDb();
        var facts = Enumerable.Range(1, 12)
            .Select(i => Fixtures.Fact($"budget probe {i} " + string.Join(' ', Enumerable.Range(0, 10).Select(w => $"word{i}x{w}"))))
            .ToArray();
        Post(db, "Widget", facts);

        var budget = 200;
        var request = Full(budget: budget);
        request.Format = "markdown";
        var dossier = db.Store.Compile(request);

        var factTokens = dossier.Facts.Sum(f => DossierStore.EstimateFactTokens(f, "markdown"));
        await Assert.That(factTokens).IsLessThanOrEqualTo((int)Math.Floor(budget * 0.75));
        await Assert.That(dossier.UsedTokens).IsLessThanOrEqualTo(budget);

        // Conflicts are exempt from the fact slice: when they alone exceed the budget the dossier
        // may overrun it, but every conflict is still surfaced and the facts still fit the slice.
        using var conflictedDb = new TempDb();
        Post(
            conflictedDb,
            "Widget",
            Fixtures.Fact("first config", data: Fixtures.Json("""{"a":1,"b":1,"c":1,"d":1}""")),
            Fixtures.Fact("second config", data: Fixtures.Json("""{"a":2,"b":2,"c":2,"d":2}""")));

        var conflictedRequest = Full(budget: 20);
        conflictedRequest.Format = "markdown";
        var conflicted = conflictedDb.Store.Compile(conflictedRequest);

        var conflictedFactTokens = conflicted.Facts.Sum(f => DossierStore.EstimateFactTokens(f, "markdown"));
        await Assert.That(conflicted.Conflicts.Count).IsEqualTo(4);
        await Assert.That(conflicted.SelfCheck.ConflictsSurfaced).IsEqualTo(4);
        await Assert.That(conflictedFactTokens).IsLessThanOrEqualTo((int)Math.Floor(20 * 0.75));
        await Assert.That(conflicted.UsedTokens).IsGreaterThan(conflicted.BudgetTokens);
    }

    [Test]
    public async Task IndexDepth_UsesRenderedCost()
    {
        using var db = new TempDb();
        var facts = Enumerable.Range(1, 20)
            .Select(i => Fixtures.Fact($"fact {i} " + string.Join(' ', Enumerable.Range(0, 60).Select(w => $"word{i}x{w}"))))
            .ToArray();
        Post(db, "Widget", facts);

        var dossier = db.Store.Compile(new CompileRequest { BudgetMode = "strict", Subject = "Widget", Format = "markdown" });
        var rendered = DossierStore.RenderMarkdown(dossier);

        await Assert.That(dossier.Depth).IsEqualTo("index");
        await Assert.That(DossierStore.EstimateTokens(rendered)).IsLessThanOrEqualTo(300);
        await Assert.That(DossierStore.EstimateRenderedTokens(dossier, "markdown")).IsLessThanOrEqualTo(300);
        await Assert.That(dossier.Facts.Count).IsGreaterThan(0);
    }

    [Test]
    public async Task Index_EmitsFactsEvenWhenConflictsFillTheEnvelope()
    {
        using var db = new TempDb();
        Post(
            db,
            "Widget",
            Fixtures.Fact("first config", data: Fixtures.Json("""{"a":1,"b":1,"c":1}""")),
            Fixtures.Fact("second config", data: Fixtures.Json("""{"a":2,"b":2,"c":2}""")),
            Fixtures.Fact("third config", data: Fixtures.Json("""{"a":3,"b":3,"c":3}""")),
            Fixtures.Fact("ordinary alpha fact"),
            Fixtures.Fact("ordinary bravo fact"),
            Fixtures.Fact("ordinary charlie fact"),
            Fixtures.Fact("ordinary delta fact"),
            Fixtures.Fact("ordinary echo fact"));

        var dossier = db.Store.Compile(new CompileRequest { BudgetMode = "strict", Subject = "Widget", Depth = "index", Format = "json" });

        await Assert.That(dossier.Conflicts.Count).IsEqualTo(3);
        await Assert.That(dossier.Facts.Count).IsGreaterThanOrEqualTo(3);
        await Assert.That(dossier.Facts.Count).IsLessThanOrEqualTo(8);
    }

    [Test]
    public async Task Index_JsonAndMarkdownBothReturnFacts()
    {
        using var db = new TempDb();
        Post(
            db,
            "Widget",
            Fixtures.Fact("first config", data: Fixtures.Json("""{"a":1,"b":1,"c":1}""")),
            Fixtures.Fact("second config", data: Fixtures.Json("""{"a":2,"b":2,"c":2}""")),
            Fixtures.Fact("third config", data: Fixtures.Json("""{"a":3,"b":3,"c":3}""")),
            Fixtures.Fact("ordinary alpha fact"),
            Fixtures.Fact("ordinary bravo fact"),
            Fixtures.Fact("ordinary charlie fact"),
            Fixtures.Fact("ordinary delta fact"),
            Fixtures.Fact("ordinary echo fact"));

        var json = db.Store.Compile(new CompileRequest { BudgetMode = "strict", Subject = "Widget", Depth = "index", Format = "json" });
        var markdown = db.Store.Compile(new CompileRequest { BudgetMode = "strict", Subject = "Widget", Depth = "index", Format = "markdown" });

        await Assert.That(json.Facts.Count).IsGreaterThan(0);
        await Assert.That(markdown.Facts.Count).IsGreaterThan(0);
        await Assert.That(markdown.Facts.Count).IsGreaterThanOrEqualTo(json.Facts.Count);
    }

    [Test]
    public async Task Index_HardCapOfEightStillHolds()
    {
        using var db = new TempDb();
        var facts = Enumerable.Range(1, 20)
            .Select(i => Fixtures.Fact($"ordinary fact {i} alpha{i}"))
            .ToArray();
        Post(db, "Widget", facts);

        var json = db.Store.Compile(new CompileRequest { BudgetMode = "strict", Subject = "Widget", Depth = "index", Format = "json" });
        var markdown = db.Store.Compile(new CompileRequest { BudgetMode = "strict", Subject = "Widget", Depth = "index", Format = "markdown" });

        await Assert.That(json.Facts.Count).IsEqualTo(8);
        await Assert.That(markdown.Facts.Count).IsEqualTo(8);
        await Assert.That(json.Conflicts.Count).IsEqualTo(0);
        await Assert.That(json.Facts.Sum(f => DossierStore.EstimateIndexFactTokens(f, "json"))).IsLessThanOrEqualTo(300);
        await Assert.That(markdown.Facts.Sum(f => DossierStore.EstimateIndexFactTokens(f, "markdown"))).IsLessThanOrEqualTo(300);
    }

    [Test]
    public async Task SeqOrder_IsChronological()
    {
        using var db = new TempDb();
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact("first by confidence text"),
            Fixtures.Fact("second by confidence text"),
            Fixtures.Fact("third by confidence text"));
        SetCreated(db, ids[0], 30);
        SetCreated(db, ids[1], 10);
        SetCreated(db, ids[2], 20);
        Exec(db, "UPDATE facts SET confidence = 1.0 WHERE id = $id", ("$id", ids[0]));
        Exec(db, "UPDATE facts SET confidence = 0.1 WHERE id = $id", ("$id", ids[1]));

        var request = Full();
        request.Order = "seq";
        var order = db.Store.Compile(request).Facts.Select(f => f.Id).ToList();

        await Assert.That(order.SequenceEqual(new[] { ids[1], ids[2], ids[0] })).IsTrue();
    }

    [Test]
    public async Task Compile_SeqCompleteHighlightsPreferCurrentOverEarlierStale()
    {
        using var db = new TempDb();
        var input = Post(db, "Widget", Fixtures.Fact("input one", key: "input"))[0];
        var stale = Post(
            db,
            "Widget",
            Fixtures.Fact(
                "stale conclusion about the old input",
                refs: new List<RefInput> { Fixtures.Ref(input, basis: "derived", rel: "derived_from") }))[0];
        var live = Post(db, "Widget", Fixtures.Fact("current observation stands on its own"))[0];
        Post(db, "Widget", Fixtures.Fact("input two", key: "input"));
        // With order=seq the older stale fact sorts ahead of the newer current fact.
        SetCreated(db, stale, 10);
        SetCreated(db, live, 20);

        var everything = db.Store.Compile(new CompileRequest
        {
            Subject = "Widget", Depth = "full", Order = "seq", Format = "markdown", Budget = 1_000_000,
        });
        var staleCost = DossierStore.EstimateFactTokens(everything.Facts.Single(f => f.Id == stale), "markdown");
        var budget = (int)Math.Ceiling(staleCost / 0.75);

        var dossier = db.Store.Compile(new CompileRequest
        {
            Subject = "Widget", Depth = "full", Order = "seq", Format = "markdown", Budget = budget,
        });
        var highlights = DossierStore.HighlightIndexes(dossier);

        // The budget fits the stale line if taken first, so a display-order pick spends it on the
        // stale fact and leaves the current one out of the highlights.
        await Assert.That(highlights).IsNotNull();
        var highlighted = highlights!.Select(index => dossier.Facts[index].Id).ToList();
        await Assert.That(highlighted.Contains(live)).IsTrue();
        await Assert.That(highlighted.Contains(stale)).IsFalse();

        var lines = DossierStore.RenderMarkdown(dossier).Split('\n');
        var liveLine = lines.Single(line => line.Contains("[" + live + "]", StringComparison.Ordinal));
        var staleLine = lines.Single(line => line.Contains("[" + stale + "]", StringComparison.Ordinal));
        await Assert.That(liveLine.StartsWith("- ", StringComparison.Ordinal) && !liveLine.StartsWith("- [", StringComparison.Ordinal)).IsTrue();
        // The stale fact is still listed under All facts, never ahead of the current highlight.
        await Assert.That(staleLine.StartsWith("- [", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task UncitedClaims_IsZero()
    {
        using var db = new TempDb();
        Post(db, "Widget", Fixtures.Fact("some fact here"), Fixtures.Fact("another fact there"));

        var dossier = db.Store.Compile(Full());

        await Assert.That(dossier.Facts.Count).IsEqualTo(2);
        await Assert.That(dossier.Facts.All(f => f.Cites is { Count: > 0 } && f.Cites[0] == f.Id)).IsTrue();
        await Assert.That(dossier.SelfCheck.UncitedClaims).IsEqualTo(0);
    }

    [Test]
    public async Task Markdown_ContainsEveryFactId()
    {
        using var db = new TempDb();
        Post(
            db,
            "Widget",
            Fixtures.Fact("renders charts", data: Fixtures.Json("""{"v":1}""")),
            Fixtures.Fact("draws graphs", data: Fixtures.Json("""{"v":2}""")),
            Fixtures.Fact("third distinct statement"));

        var request = Full();
        request.Needs = new List<string> { "nonexistent topic" };
        var dossier = db.Store.Compile(request);
        var markdown = DossierStore.RenderMarkdown(dossier);

        await Assert.That(markdown.StartsWith("# Widget")).IsTrue();
        foreach (var fact in dossier.Facts)
        {
            await Assert.That(markdown.Contains($"[{fact.Id}]")).IsTrue();
        }

        await Assert.That(markdown.Contains("## Conflicts")).IsTrue();
        await Assert.That(markdown.Contains("## Gaps")).IsTrue();
    }

    [Test]
    public async Task Relevance_Bm25RanksMatchingNeedFirst()
    {
        using var db = new TempDb();
        // Three facts with disjoint token sets (Jaccard 0, no clustering) and no refs, so only the
        // bm25 relevance term can separate the fact that carries the need tokens.
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact("deployment pipeline runs nightly builds"),
            Fixtures.Fact("widget renders charts quickly"),
            Fixtures.Fact("database stores user records"));
        // Make the relevant fact the oldest: without relevance it ranks last on recency, so the
        // bm25 term alone can move it to position 1 (deterministic, unlike a GUID tie-break).
        SetCreated(db, ids[0], 0);
        SetCreated(db, ids[1], 50);
        SetCreated(db, ids[2], 100);

        var withoutNeeds = db.Store.Compile(Full()).Facts.Select(f => f.Id).ToList();
        await Assert.That(withoutNeeds.SequenceEqual(new[] { ids[2], ids[1], ids[0] })).IsTrue();

        var request = Full();
        request.Needs = new List<string> { "deployment pipeline" };
        var dossier = db.Store.Compile(request);
        var order = dossier.Facts.Select(f => f.Id).ToList();

        await Assert.That(order.Count).IsEqualTo(3);
        // Position 1 in the score-ordered facts array is the only fact whose tokens match the need.
        await Assert.That(order[0]).IsEqualTo(ids[0]);
        await Assert.That(dossier.Facts[0].Text.Contains("deployment pipeline")).IsTrue();
    }

    [Test]
    public async Task Relevance_AbsentWhenNoRelevance()
    {
        using var db = new TempDb();
        var ids = Post(
            db,
            "Widget",
            Fixtures.Fact("alpha beta gamma delta"),
            Fixtures.Fact("zeta eta theta iota"),
            Fixtures.Fact("kappa lambda mu nu"));
        SetCreated(db, ids[0], 0);
        SetCreated(db, ids[1], 50);
        SetCreated(db, ids[2], 100);
        foreach (var id in ids)
        {
            Exec(db, "UPDATE facts SET confidence = 0.5 WHERE id = $id", ("$id", id));
        }

        // Empty needs: bm25 has no terms, so relevance is 0 and the other four terms decide.
        // With equal confidence, equal explicitness, no inbound refs, and the default recency
        // weight, only recency differs, so the newest fact ranks first and the oldest last.
        var none = Full();
        none.Needs = new List<string>();
        var ranked = db.Store.Compile(none).Facts.Select(f => f.Id).ToList();
        await Assert.That(ranked.SequenceEqual(new[] { ids[2], ids[1], ids[0] })).IsTrue();

        // Control: same store, empty needs, recency weight 0 and all confidences equal. Every
        // remaining term is then an identical constant, so any residual bm25 ordering would show
        // up here; instead the result is the pure text tie-break, proving relevance is exactly 0.
        var flat = Full();
        flat.Needs = new List<string>();
        flat.Rank = new RankOptions { Recency = 0 };
        var flattened = db.Store.Compile(flat).Facts.Select(f => f.Id).ToList();
        var idOrder = ids.OrderBy(id => db.Store.Show(id)!.Fact.Text, StringComparer.Ordinal).ToList();
        await Assert.That(flattened.SequenceEqual(idOrder)).IsTrue();
    }

    [Test]
    public async Task Descendants_CycleInParentsDoesNotHang()
    {
        using var db = new TempDb();
        var a = db.Store.PostFacts(Fixtures.Post("CycleA", Fixtures.Fact("cycle alpha fact")));
        var b = db.Store.PostFacts(new PostFactsRequest
        {
            Subject = new SubjectInput { Name = "CycleB", Parent = a.Response.Subject.Id },
            Facts = new List<FactInput> { Fixtures.Fact("cycle bravo fact") },
        });

        // Close the loop: A's parent becomes B, so A -> B -> A.
        Exec(
            db,
            "UPDATE subjects SET parent_id = $parent WHERE id = $id",
            ("$parent", b.Response.Subject.Id),
            ("$id", a.Response.Subject.Id));

        var request = Full("CycleA");
        request.Descendants = true;
        var stopwatch = Stopwatch.StartNew();
        var dossier = db.Store.Compile(request);
        stopwatch.Stop();

        await Assert.That(stopwatch.Elapsed < TimeSpan.FromSeconds(5)).IsTrue();
        await Assert.That(dossier.Facts.Count).IsEqualTo(2);
        await Assert.That(dossier.Subject.Id).IsEqualTo(a.Response.Subject.Id);
    }

    private const int LogicalFactCount = 40;
    private const int HubCount = 10;

    private static FactInput LogicalFact(int i)
    {
        var padding = string.Join(' ', Enumerable.Range(0, (i % 7) + 1).Select(k => $"pad{i}x{k}"));
        var text = $"fact number {i} concerning area{i} aspect{i} detail{i} {padding}";
        var localId = i < HubCount ? $"h{i}" : null;
        var refs = i >= HubCount && i % 3 != 0
            ? new List<RefInput> { Fixtures.Ref($"@h{i % HubCount}", basis: i % 2 == 0 ? "observed" : "derived") }
            : null;
        JsonElement? data = i is >= 10 and < 20 ? Fixtures.Json($"{{\"price\": {i % 3}, \"name\": \"n{i % 2}\"}}") : null;
        var key = i is >= 20 and < 30 ? $"k{i}" : null;
        return Fixtures.Fact(text, key: key, localId: localId, refs: refs, data: data);
    }

    /// <summary>Posts the 40 logical facts in the given order (hubs must come before their referrers) with one shared created_at, so recency is equal and most scores tie: the tie-break decides the selection.</summary>
    private static TempDb BuildLogicalStore(IEnumerable<int> order)
    {
        var db = new TempDb();
        var inputs = order.Select(LogicalFact).ToArray();
        db.Store.PostFacts(Fixtures.Post("Widget", inputs));
        Exec(db, "UPDATE facts SET created_at = $c", ("$c", At(0)));

        return db;
    }

    /// <summary>Posts the 40 logical facts in the given order, giving logical fact i a distinct created_at of At(offsetMinutes + i), so two stores can hold the same logical facts six hours apart yet in the same relative order.</summary>
    private static TempDb BuildStaggeredLogicalStore(IEnumerable<int> order, int offsetMinutes)
    {
        var db = new TempDb();
        var indices = order.ToList();
        var posted = db.Store.PostFacts(Fixtures.Post("Widget", indices.Select(LogicalFact).ToArray()));
        for (var j = 0; j < indices.Count; j++)
        {
            Exec(
                db,
                "UPDATE facts SET created_at = $c WHERE id = $id",
                ("$c", At(offsetMinutes + indices[j])),
                ("$id", posted.Response.Facts[j].Id));
        }

        return db;
    }

    private static string TextOf(TempDb db, string id) => db.Store.Show(id)!.Fact.Text ?? string.Empty;

    private static CompileRequest ReproRequest() => new()
    {
        Subject = "Widget",
        BudgetMode = "strict",
        Depth = "full",
        Format = "json",
        Needs = new List<string> { "aspect7", "detail12" },
    };

    [Test]
    public async Task Reproducible_SelectionAcrossIndependentStores()
    {
        // Store A: ascending. Store B: hubs reversed first, then the rest descending. Different
        // insertion order and different GUIDs, same logical facts.
        using var a = BuildLogicalStore(Enumerable.Range(0, LogicalFactCount));
        using var b = BuildLogicalStore(
            Enumerable.Range(0, HubCount).Reverse().Concat(Enumerable.Range(HubCount, LogicalFactCount - HubCount).Reverse()));

        var left = a.Store.Compile(ReproRequest());
        var right = b.Store.Compile(ReproRequest());

        var leftFacts = left.Facts.Select(f => f.Text).ToList();
        var rightFacts = right.Facts.Select(f => f.Text).ToList();
        var leftDropped = left.Dropped.Select(id => TextOf(a, id)).ToList();
        var rightDropped = right.Dropped.Select(id => TextOf(b, id)).ToList();

        await Assert.That(leftDropped.Count).IsGreaterThan(0);
        await Assert.That(left.Facts.Select(f => f.Id).SequenceEqual(right.Facts.Select(f => f.Id))).IsFalse();
        await Assert.That(rightFacts.SequenceEqual(leftFacts)).IsTrue();
        await Assert.That(rightDropped.SequenceEqual(leftDropped)).IsTrue();
        await Assert.That(right.UsedTokens).IsEqualTo(left.UsedTokens);
        await Assert.That(right.Conflicts.Select(c => c.Field).SequenceEqual(left.Conflicts.Select(c => c.Field))).IsTrue();
    }

    [Test]
    public async Task Reproducible_RepeatedCompileIsByteIdentical()
    {
        using var db = BuildLogicalStore(Enumerable.Range(0, LogicalFactCount));

        var runs = Enumerable.Range(0, 3)
            .Select(_ => JsonSerializer.Serialize(db.Store.Compile(ReproRequest()), JsonCodec.Options))
            .ToList();

        await Assert.That(runs[1]).IsEqualTo(runs[0]);
        await Assert.That(runs[2]).IsEqualTo(runs[0]);
    }

    [Test]
    public async Task Reproducible_WithRecencyDisabled_IgnoresWallClock()
    {
        // Same 40 logical facts, same relative created_at order, but store B's wall clock is six
        // hours later and its insertion order differs. With recency weighted 0 the differing
        // created_at cannot move any score, so both stores must agree exactly.
        using var a = BuildStaggeredLogicalStore(Enumerable.Range(0, LogicalFactCount), 0);
        using var b = BuildStaggeredLogicalStore(
            Enumerable.Range(0, HubCount).Reverse().Concat(Enumerable.Range(HubCount, LogicalFactCount - HubCount).Reverse()),
            360);

        var request = ReproRequest();
        request.Rank = new RankOptions { Recency = 0 };

        var left = a.Store.Compile(request);
        var right = b.Store.Compile(request);

        var leftFacts = left.Facts.Select(f => f.Text).ToList();
        var rightFacts = right.Facts.Select(f => f.Text).ToList();
        var leftDropped = left.Dropped.Select(id => TextOf(a, id)).ToList();
        var rightDropped = right.Dropped.Select(id => TextOf(b, id)).ToList();

        await Assert.That(leftDropped.Count).IsGreaterThan(0);
        await Assert.That(rightFacts.SequenceEqual(leftFacts)).IsTrue();
        await Assert.That(rightDropped.SequenceEqual(leftDropped)).IsTrue();
        await Assert.That(right.UsedTokens).IsEqualTo(left.UsedTokens);
    }

    [Test]
    public async Task Recency_DefaultStillAffectsOrdering()
    {
        using var db = new TempDb();
        // Two otherwise-identical candidates (equal confidence, no refs, no needs, both short so
        // they never dedupe) that differ only in created_at. Text order would put the older one
        // first, so the default weight is what promotes the newer one.
        var ids = Post(db, "Widget", Fixtures.Fact("alpha older"), Fixtures.Fact("zulu newer"));
        SetCreated(db, ids[0], 0);
        SetCreated(db, ids[1], 100);

        var defaultOrder = db.Store.Compile(Full()).Facts.Select(f => f.Id).ToList();
        await Assert.That(defaultOrder[0]).IsEqualTo(ids[1]);

        var flat = Full();
        flat.Rank = new RankOptions { Recency = 0 };
        var flatOrder = db.Store.Compile(flat).Facts.Select(f => f.Id).ToList();
        await Assert.That(flatOrder[0]).IsEqualTo(ids[0]);
    }

    [Test]
    public async Task Budget_IsBoundedAsCorpusGrows()
    {
        var emittedCounts = new List<int>();
        foreach (var n in new[] { 50, 200, 1000 })
        {
            using var db = new TempDb();
            var facts = Enumerable.Range(0, n)
                .Select(i => Fixtures.Fact($"entry {i:D4} alpha{i:D4} beta{i:D4} gamma{i:D4} delta{i:D4}"))
                .ToArray();
            db.Store.PostFacts(Fixtures.Post("Corpus", facts));

            var dossier = db.Store.Compile(new CompileRequest { BudgetMode = "strict", Subject = "Corpus", Depth = "full", Budget = 1200, Format = "markdown" });

            await Assert.That(dossier.UsedTokens).IsLessThanOrEqualTo(1200);
            await Assert.That(dossier.Facts.Count).IsLessThanOrEqualTo(n);
            emittedCounts.Add(dossier.Facts.Count);
        }

        await Assert.That(emittedCounts[1]).IsGreaterThanOrEqualTo(emittedCounts[0]);
        await Assert.That(emittedCounts[2]).IsGreaterThanOrEqualTo(emittedCounts[1]);
    }

    private static FactInput[] Corpus200() => Enumerable.Range(0, 200)
        .Select(i => Fixtures.Fact($"entry {i:D4} alpha{i:D4} beta{i:D4} gamma{i:D4} delta{i:D4}"))
        .ToArray();

    [Test]
    public async Task Compile_CompleteModeEmitsEveryFact()
    {
        using var db = new TempDb();
        Post(db, "Widget", Corpus200());

        var dossier = db.Store.Compile(new CompileRequest { Subject = "Widget", Depth = "full", Budget = 300, Format = "markdown" });

        await Assert.That(dossier.BudgetMode).IsEqualTo("complete");
        await Assert.That(dossier.Facts.Count).IsEqualTo(200);
        await Assert.That(dossier.Dropped.Count).IsEqualTo(0);
        await Assert.That(dossier.UsedTokens).IsGreaterThan(300);
    }

    [Test]
    public async Task Compile_StrictModeStillDrops()
    {
        using var db = new TempDb();
        Post(db, "Widget", Corpus200());

        var dossier = db.Store.Compile(new CompileRequest { Subject = "Widget", Depth = "full", Budget = 300, Format = "markdown", BudgetMode = "strict" });

        await Assert.That(dossier.BudgetMode).IsEqualTo("strict");
        await Assert.That(dossier.Facts.Count).IsLessThan(200);
        await Assert.That(dossier.Dropped.Count).IsGreaterThan(0);
        await Assert.That(dossier.Facts.Count + dossier.Dropped.Count).IsEqualTo(200);
    }

    [Test]
    public async Task Compile_CompleteMarkdownHasHighlightsThenAllFacts()
    {
        using var db = new TempDb();
        var ids = Post(db, "Widget", Corpus200());

        var dossier = db.Store.Compile(new CompileRequest { Subject = "Widget", Depth = "full", Budget = 300, Format = "markdown" });
        var markdown = DossierStore.RenderMarkdown(dossier);

        var highlights = markdown.IndexOf("## Highlights", StringComparison.Ordinal);
        var all = markdown.IndexOf("## All facts", StringComparison.Ordinal);
        await Assert.That(highlights).IsGreaterThan(-1);
        await Assert.That(all).IsGreaterThan(highlights);
        foreach (var id in ids)
        {
            var count = markdown.Split("[" + id + "]").Length - 1;
            await Assert.That(count).IsEqualTo(1);
        }
    }

    [Test]
    public async Task Compile_CompleteMarkdownWithinBudgetIsOneFactsList()
    {
        using var db = new TempDb();
        Post(db, "Widget", Fixtures.Fact("only one fact here"));

        var markdown = DossierStore.RenderMarkdown(db.Store.Compile(new CompileRequest { Subject = "Widget", Depth = "full", Format = "markdown" }));

        await Assert.That(markdown).DoesNotContain("## Highlights");
        await Assert.That(markdown).DoesNotContain("## All facts");
        await Assert.That(markdown).Contains("only one fact here");
    }

    [Test]
    public async Task Compile_CompleteModeIsStillDeterministic()
    {
        using var db = new TempDb();
        Post(db, "Widget", Corpus200());
        var request = new CompileRequest { Subject = "Widget", Depth = "full", Budget = 300, Format = "markdown" };

        var first = DossierStore.RenderMarkdown(db.Store.Compile(request)) + JsonSerializer.Serialize(db.Store.Compile(request), JsonCodec.Options);
        var second = DossierStore.RenderMarkdown(db.Store.Compile(request)) + JsonSerializer.Serialize(db.Store.Compile(request), JsonCodec.Options);

        await Assert.That(second).IsEqualTo(first);
    }

    [Test]
    public async Task Compile_InvalidBudgetModeRejected()
    {
        using var db = new TempDb();
        Post(db, "Widget", Fixtures.Fact("a fact"));

        var ex = Assert.Throws<DossierRequestException>(() => db.Store.Compile(new CompileRequest { Subject = "Widget", BudgetMode = "bogus" }));

        await Assert.That(ex.Message).Contains("complete");
        await Assert.That(ex.Message).Contains("strict");
    }
}
