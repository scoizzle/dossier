using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Data.Sqlite;

namespace Dossier;

/// <summary>compile_dossier request, per contract/ops.schema.json (follow is accepted but not used until Gate B).</summary>
public sealed class CompileRequest
{
    public string Subject { get; set; } = string.Empty;
    public bool? Descendants { get; set; }
    public List<string>? Needs { get; set; }
    public int? Budget { get; set; }
    public string? Depth { get; set; }
    public string? Order { get; set; }
    public RankOptions? Rank { get; set; }
    public JsonElement? Follow { get; set; }
    public string? Format { get; set; }

    /// <summary>"complete" (default) emits every fact; "strict" cuts to the budget and lists the rest in dropped.</summary>
    public string? BudgetMode { get; set; }

    /// <summary>
    /// For a caller that renders the facts itself and prints no status note (publish): leave <c>why</c>
    /// off the facts, so the token counts and the budget fill are those of the plain lines it writes.
    /// Not part of the contract and never read from a request body.
    /// </summary>
    [JsonIgnore]
    internal bool OmitStatusNotes { get; set; }
}

public sealed class RankOptions
{
    public double? Recency { get; set; }
}

/// <summary>The compiled Dossier object, per contract/dossier.schema.json.</summary>
public sealed class CompiledDossier
{
    public DossierSubject Subject { get; set; } = new();
    public string Depth { get; set; } = "index";
    public List<string> Needs { get; set; } = new();
    public string BudgetMode { get; set; } = "complete";
    public int BudgetTokens { get; set; }
    public int UsedTokens { get; set; }
    public List<FactView> Facts { get; set; } = new();
    public List<FactView> Linked { get; set; } = new();
    public List<DossierConflict> Conflicts { get; set; } = new();
    public List<DossierGap> Gaps { get; set; } = new();
    public List<string> Dropped { get; set; } = new();
    public string? Degraded { get; set; }
    public DossierSelfCheck SelfCheck { get; set; } = new();
}

public sealed class DossierSubject
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string? Parent { get; set; }
    public List<string> Aliases { get; set; } = new();
    public DossierPin? Pin { get; set; }
}

public sealed class DossierPin
{
    public string Repo { get; set; } = string.Empty;
    public string Rev { get; set; } = string.Empty;
}

public sealed class DossierConflict
{
    public string Field { get; set; } = string.Empty;
    public List<ConflictValue> Values { get; set; } = new();

    /// <summary>Always null; emitted explicitly because the contract requires the key.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.Never)]
    public string? Resolution { get; set; }
}

public sealed class ConflictValue
{
    public string Fact { get; set; } = string.Empty;
    public JsonElement Value { get; set; }
}

public sealed class DossierGap
{
    public string Need { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
}

public sealed class DossierSelfCheck
{
    public int UncitedClaims { get; set; }
    public int ConflictsSurfaced { get; set; }
}

public sealed partial class DossierStore
{
    public const int DefaultBudgetTokens = 1200;
    public const string BudgetModeComplete = "complete";
    public const string BudgetModeStrict = "strict";

    /// <summary>Validates a budget mode, defaulting to complete.</summary>
    public static string ResolveBudgetMode(string? value)
    {
        var mode = value ?? BudgetModeComplete;
        if (mode is not (BudgetModeComplete or BudgetModeStrict))
        {
            throw new DossierRequestException("invalid_budget_mode", $"budget mode must be \"complete\" or \"strict\", got \"{mode}\"");
        }

        return mode;
    }
    public const double DefaultRecencyWeight = 0.2;
    private const int IndexTokenCap = 300;
    private const int IndexMaxFacts = 8;
    private const int IndexMinFacts = 3;
    private const int IndexLineLength = 120;
    private const int MaxDescendantDepth = 3;
    private const double DedupeThreshold = 0.85;
    private const int DedupeMinTokens = 4;

    private static readonly HashSet<string> Stopwords = new(StringComparer.Ordinal)
    {
        "a", "an", "and", "are", "as", "at", "be", "by", "for", "from", "has", "in", "is", "it", "of", "on",
        "or", "that", "the", "this", "to", "was", "were", "with",
    };

    /// <summary>Token estimator: ceil(length / 4).</summary>
    public static int EstimateTokens(string value) => (value.Length + 3) / 4;

    /// <summary>
    /// Estimated tokens of one fact as the caller receives it in the requested format:
    /// the serialized FactView for json, or the single rendered markdown line for markdown.
    /// </summary>
    public static int EstimateFactTokens(FactView fact, string format) => format == "markdown"
        ? EstimateTokens("- " + OneLine(fact.Text, int.MaxValue) + " [" + fact.Id + "]" + StatusNote(fact) + "\n")
        : EstimateTokens(Serialize(fact));

    /// <summary>
    /// The mark a stale or contested fact carries on its markdown line, empty for any other fact:
    /// " (stale: X was superseded by Y)" or " (contested: refuted by Z)". The ids are written bare, not in
    /// brackets, so a bracketed id in a dossier is always the citation of an emitted fact.
    /// </summary>
    public static string StatusNote(FactView fact)
    {
        if (fact.Why is not { Count: > 0 } || fact.Status is not (StatusStale or StatusContested))
        {
            return string.Empty;
        }

        var parts = fact.Why.Select(reason => reason.Rel switch
        {
            "derived_from" when reason.State == StatusSuperseded && reason.ReplacedBy is not null => $"{reason.Fact} was superseded by {reason.ReplacedBy}",
            "derived_from" when reason.State == StatusStale => $"{reason.Fact} is stale",
            "derived_from" => $"{reason.Fact} was {reason.State}",
            "refutes" => $"refuted by {reason.Fact}",
            _ => $"contradicts {reason.Fact}",
        });
        return " (" + fact.Status + ": " + string.Join("; ", parts) + ")";
    }

    /// <summary>Estimated tokens of a whole dossier as the caller receives it in the requested format.</summary>
    public static int EstimateRenderedTokens(CompiledDossier dossier, string format) => format == "markdown"
        ? EstimateTokens(RenderMarkdown(dossier))
        : EstimateTokens(Serialize(dossier));

    /// <summary>
    /// What one index-depth fact spends against the index cap: its text payload for json, or the
    /// rendered line (text plus citation id) for markdown. The serialized envelope, per-fact JSON
    /// scaffolding, conflicts, and gaps are never charged to this cap, so a subject whose conflicts
    /// alone fill 300 tokens still gets a facts section.
    /// </summary>
    public static int EstimateIndexFactTokens(FactView fact, string format) => format == "markdown"
        ? EstimateFactTokens(fact, "markdown")
        : EstimateTokens(fact.Text);

    private static int EstimateConflictTokens(DossierConflict conflict, string format) => format == "markdown"
        ? EstimateTokens("- " + conflict.Field + ": " + string.Join("; ", conflict.Values.Select(v => $"{v.Value.GetRawText()} [{v.Fact}]")) + "\n")
        : EstimateTokens(Serialize(conflict));

    private static int EstimateGapTokens(DossierGap gap, string format) => format == "markdown"
        ? EstimateTokens("- " + gap.Need + ": " + gap.Reason + "\n")
        : EstimateTokens(Serialize(gap));

    private sealed class Candidate
    {
        public string Id = string.Empty;
        public string SubjectId = string.Empty;
        public string Kind = string.Empty;
        public string? Key;
        public string ContentHash = string.Empty;
        public string Text = string.Empty;
        public List<string> Tags = new();
        public double Confidence;
        public string Status = string.Empty;
        public string? DataJson;
        public string CreatedAt = string.Empty;
        public DateTimeOffset CreatedTime;
        public int Inbound;

        /// <summary>Derived status; <see cref="Status"/> stays the stored lifecycle that conflicts and near-duplicate checks read.</summary>
        public string Derived = StatusLive;
        public List<StatusReason>? Why;
        public bool Stale;
        public double Relevance;
        public double Explicitness;
        public double Score;
        public HashSet<string> TextTokens = new(StringComparer.Ordinal);
        public List<string> Collapsed = new();
    }

    /// <summary>
    /// Total order over candidates that never consults the random fact id: current facts before stale
    /// ones (staleness is a property of the store's refs, not of ids), then score descending, then
    /// key (when present), kind, text and finally content_hash ascending. content_hash comes last
    /// because it folds in resolved ref targets, which for fact-to-fact refs are random ids; placed
    /// earlier it would reintroduce id dependence. Two stores holding the same logical
    /// facts therefore rank, select and drop identically whatever ids they assigned.
    /// </summary>
    private sealed class RankOrder : IComparer<Candidate>
    {
        public int Compare(Candidate? x, Candidate? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            // A stale fact was built on an input that has changed, so it never outranks a current one,
            // and strict mode never spends budget on it while a current fact is waiting.
            var byCurrency = x!.Stale.CompareTo(y!.Stale);
            if (byCurrency != 0)
            {
                return byCurrency;
            }

            var byScore = y.Score.CompareTo(x.Score);
            if (byScore != 0)
            {
                return byScore;
            }

            var byKey = string.CompareOrdinal(x.Key ?? string.Empty, y.Key ?? string.Empty);
            if (byKey != 0)
            {
                return byKey;
            }

            var byKind = string.CompareOrdinal(x.Kind, y.Kind);
            if (byKind != 0)
            {
                return byKind;
            }

            var byText = string.CompareOrdinal(x.Text, y.Text);
            return byText != 0 ? byText : string.CompareOrdinal(x.ContentHash, y.ContentHash);
        }
    }

    private static readonly IComparer<Candidate> RankComparer = new RankOrder();

    /// <summary>
    /// compile_dossier: rank, dedupe, budget, surface conflicts and gaps, and emit a cited Dossier.
    /// Ranking is arithmetic and SQL only; identical store state and request give identical output.
    /// </summary>
    public CompiledDossier Compile(CompileRequest request)
    {
        var depth = request.Depth ?? "index";
        if (depth is not ("index" or "full"))
        {
            throw new DossierRequestException("invalid_depth", $"depth must be \"index\" or \"full\", got \"{depth}\"");
        }

        var order = request.Order ?? "rank";
        if (order is not ("rank" or "seq"))
        {
            throw new DossierRequestException("invalid_order", $"order must be \"rank\" or \"seq\", got \"{order}\"");
        }

        var budgetMode = ResolveBudgetMode(request.BudgetMode);
        var budget = request.Budget ?? DefaultBudgetTokens;
        if (budget < 0)
        {
            throw new DossierRequestException("invalid_budget", "budget must be zero or greater");
        }

        var recencyWeight = request.Rank?.Recency ?? DefaultRecencyWeight;
        if (recencyWeight is < 0 or > 1)
        {
            throw new DossierRequestException("invalid_recency", "rank.recency must be between 0 and 1");
        }

        var needs = (request.Needs ?? new List<string>()).ToList();
        var format = request.Format ?? "json";

        using var connection = OpenConnection();
        using var snapshot = new ReadSnapshot(connection);
        var subject = ResolveCompileSubject(connection, request.Subject);
        var subjectIds = new List<string> { subject.Id };
        if (request.Descendants == true)
        {
            subjectIds.AddRange(DescendantIds(connection, subject.Id));
        }

        var candidates = LoadCandidates(connection, subjectIds);
        ScoreCandidates(connection, candidates, needs, recencyWeight);

        var ranked = candidates.OrderBy(c => c, RankComparer).ToList();

        // Complete mode never clusters: every candidate is its own entry, so a near-duplicate cannot
        // hide behind a representative's cites. Strict mode keeps the clustering that collapses
        // near-duplicates into one representative.
        var representatives = budgetMode == BudgetModeComplete ? ranked : Dedupe(ranked);
        var conflicts = FindConflicts(candidates, subject.Id);

        var views = representatives.ToDictionary(c => c.Id, ToDossierView, StringComparer.Ordinal);
        if (request.OmitStatusNotes)
        {
            foreach (var view in views.Values)
            {
                view.Why = null;
            }
        }

        var emitted = new List<Candidate>();

        if (depth == "index")
        {
            foreach (var candidate in representatives)
            {
                views[candidate.Id].Text = OneLine(candidate.Text, IndexLineLength);
            }
        }

        if (budgetMode == BudgetModeComplete)
        {
            // Complete mode: every representative, in rank order. The budget is only the highlight threshold.
            emitted.AddRange(representatives);
        }
        else
        {
            var chosen = SelectWithinBudget(
                representatives.Select(c => views[c.Id]).ToList(), depth, budget, f => EstimateFactTokens(f, format), f => EstimateIndexFactTokens(f, format));
            emitted.AddRange(chosen.Select(i => representatives[i]));
        }

        var gaps = FindGaps(needs, emitted);

        if (order == "seq")
        {
            emitted = emitted
                .OrderBy(c => c.CreatedAt, StringComparer.Ordinal)
                .ThenBy(c => c, RankComparer)
                .ToList();
        }

        var dossier = BuildDossier(subject, depth, needs, budgetMode, budget, emitted, views, conflicts, gaps, representatives);
        dossier.UsedTokens =
            dossier.Facts.Sum(f => EstimateFactTokens(f, format))
            + dossier.Conflicts.Sum(c => EstimateConflictTokens(c, format))
            + dossier.Gaps.Sum(g => EstimateGapTokens(g, format));
        return dossier;
    }

    /// <summary>
    /// The budget fill, shared by strict compile and the complete-mode highlights. Returns the indexes of
    /// the items that fit, in input order. full: greedy 75 percent slice, a fact that does not fit is skipped.
    /// index: cap min(budget, 300) on fact content, at most 8 facts, at least 3.
    /// Once a fact that is not stale has been left out for size, no stale fact is taken: budget a current
    /// fact could not use is not spent on one built on a changed input.
    /// </summary>
    private static List<int> SelectWithinBudget(
        IReadOnlyList<FactView> items, string depth, int budget, Func<FactView, int> fullCost, Func<FactView, int> indexCost)
    {
        var chosen = new List<int>();
        if (depth == "full")
        {
            var factSlice = (int)Math.Floor(budget * 0.75);
            var running = 0;
            var currentLeftOut = false;
            for (var i = 0; i < items.Count; i++)
            {
                var stale = items[i].Status == StatusStale;
                if (stale && currentLeftOut)
                {
                    continue;
                }

                var cost = fullCost(items[i]);
                if (running + cost <= factSlice)
                {
                    running += cost;
                    chosen.Add(i);
                }
                else if (!stale)
                {
                    currentLeftOut = true;
                }
            }

            return chosen;
        }

        // The index cap bounds the fact content itself, never the serialized envelope and never
        // conflicts or gaps.
        var cap = Math.Min(budget, IndexTokenCap);
        var floor = Math.Min(IndexMinFacts, items.Count);
        var factTokens = 0;
        var leftOut = false;
        for (var i = 0; i < items.Count; i++)
        {
            if (chosen.Count >= IndexMaxFacts)
            {
                break;
            }

            var stale = items[i].Status == StatusStale;
            if (stale && leftOut)
            {
                continue;
            }

            var cost = indexCost(items[i]);
            if (chosen.Count < floor || factTokens + cost <= cap)
            {
                chosen.Add(i);
                factTokens += cost;
            }
            else if (!stale)
            {
                leftOut = true;
            }
        }

        return chosen;
    }

    private static CompiledDossier BuildDossier(
        DossierSubject subject,
        string depth,
        List<string> needs,
        string budgetMode,
        int budget,
        List<Candidate> emitted,
        Dictionary<string, FactView> views,
        List<DossierConflict> conflicts,
        List<DossierGap> gaps,
        List<Candidate> ranked)
    {
        var facts = emitted.Select(c => views[c.Id]).ToList();
        var emittedSet = emitted.ToHashSet();
        return new CompiledDossier
        {
            Subject = subject,
            Depth = depth,
            Needs = needs,
            BudgetMode = budgetMode,
            BudgetTokens = budget,
            UsedTokens = 0,
            Facts = facts,
            Linked = new List<FactView>(),
            Conflicts = conflicts,
            Gaps = gaps,
            Dropped = depth == "index" || budgetMode == BudgetModeComplete
                ? new List<string>()
                : ranked.Where(c => !emittedSet.Contains(c)).Select(c => c.Id).ToList(),
            SelfCheck = new DossierSelfCheck
            {
                UncitedClaims = facts.Count(f => f.Cites is null || f.Cites.Count == 0),
                ConflictsSurfaced = conflicts.Count,
            },
        };
    }

    private static string Serialize<T>(T value) => JsonCodec.Serialize(value);

    private static DossierSubject ResolveCompileSubject(SqliteConnection connection, string value)
    {
        var ids = ResolveSubjectIds(connection, value).OrderBy(id => id, StringComparer.Ordinal).ToList();
        if (ids.Count == 0)
        {
            throw new DossierRequestException("subject_not_found", $"subject \"{value}\" was not found");
        }

        // An exact id match wins over name/alias matches.
        var id = ids.Contains(value, StringComparer.Ordinal) ? value : ids[0];
        using var command = Command(connection, null, "SELECT id, name, kind, parent_id, aliases, pin FROM subjects WHERE id = $id");
        Bind(command, "$id", id);
        using var reader = command.ExecuteReader();
        reader.Read();
        DossierPin? pin = null;
        if (!reader.IsDBNull(5))
        {
            pin = JsonCodec.Deserialize<DossierPin>(reader.GetString(5));
        }

        return new DossierSubject
        {
            Id = reader.GetString(0),
            Name = reader.GetString(1),
            Kind = reader.GetString(2),
            Parent = reader.IsDBNull(3) ? null : reader.GetString(3),
            Aliases = ParseAliases(reader.GetString(4)),
            Pin = pin,
        };
    }

    private static List<string> DescendantIds(SqliteConnection connection, string rootId)
    {
        var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        using (var command = Command(connection, null, "SELECT id, parent_id FROM subjects WHERE parent_id IS NOT NULL ORDER BY id"))
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var parent = reader.GetString(1);
                if (!children.TryGetValue(parent, out var list))
                {
                    children[parent] = list = new List<string>();
                }

                list.Add(reader.GetString(0));
            }
        }

        var result = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { rootId };
        var frontier = new List<string> { rootId };
        for (var level = 0; level < MaxDescendantDepth; level++)
        {
            var next = new List<string>();
            foreach (var parent in frontier)
            {
                if (!children.TryGetValue(parent, out var kids))
                {
                    continue;
                }

                foreach (var kid in kids)
                {
                    if (seen.Add(kid))
                    {
                        next.Add(kid);
                        result.Add(kid);
                    }
                }
            }

            frontier = next;
        }

        return result;
    }

    private static List<Candidate> LoadCandidates(SqliteConnection connection, List<string> subjectIds)
    {
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);
        var list = BindList(parameters, "cs", subjectIds);
        var candidates = new List<Candidate>();

        using var command = Command(
            connection,
            null,
            $"""
            SELECT f.id, f.subject_id, f.kind, f.text, f.data, f.tags, f.confidence, f.status, f.created_at, f.key, f.content_hash,
                   (SELECT COUNT(*) FROM refs r WHERE r.target = f.id) AS inbound,
                   (SELECT CASE MAX(CASE r.basis WHEN 'observed' THEN 2 WHEN 'derived' THEN 1 ELSE 0 END)
                                WHEN 2 THEN 1.0 WHEN 1 THEN 0.5 ELSE 0.25 END
                      FROM refs r WHERE r.fact_id = f.id) AS explicitness
            FROM facts f
            WHERE f.subject_id IN ({list})
              AND f.status NOT IN ('superseded', 'retracted')
              AND f.kind <> 'dossier'
            ORDER BY f.key, f.kind, f.text, f.content_hash, f.id
            """);
        BindAll(command, parameters);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var createdAt = reader.GetString(8);
            candidates.Add(new Candidate
            {
                Id = reader.GetString(0),
                SubjectId = reader.GetString(1),
                Kind = reader.GetString(2),
                Text = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                DataJson = reader.IsDBNull(4) ? null : reader.GetString(4),
                Tags = ParseAliases(reader.GetString(5)),
                Confidence = reader.GetDouble(6),
                Status = reader.GetString(7),
                CreatedAt = createdAt,
                Key = reader.IsDBNull(9) ? null : reader.GetString(9),
                ContentHash = reader.GetString(10),
                CreatedTime = DateTimeOffset.TryParse(createdAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                    ? parsed
                    : DateTimeOffset.MinValue,
                Inbound = reader.GetInt32(11),
                Explicitness = reader.IsDBNull(12) ? 0.25 : reader.GetDouble(12),
            });
        }

        foreach (var candidate in candidates)
        {
            candidate.TextTokens = Tokenize(candidate.Text).ToHashSet(StringComparer.Ordinal);
        }

        // Derived status, from the same reader verify uses. Only a fact that carries or receives a
        // currency ref can be stale or contested, so the others cost nothing beyond one lookup.
        var currency = new CurrencyReader(connection, null);
        var involved = currency.Involved(candidates.Select(c => c.Id).ToList());
        foreach (var candidate in candidates.Where(c => involved.Contains(c.Id)))
        {
            var described = currency.Describe(candidate.Id);
            candidate.Derived = described.Status;
            candidate.Why = described.Why;
            candidate.Stale = described.Status == StatusStale;
        }

        return candidates;
    }

    private static void ScoreCandidates(SqliteConnection connection, List<Candidate> candidates, List<string> needs, double recencyWeight)
    {
        if (candidates.Count == 0)
        {
            return;
        }

        // relevance: bm25 (text weight 10, tags 3), negated so higher is better, clamped at 0, / max.
        var terms = needs.SelectMany(NeedTokens).Distinct(StringComparer.Ordinal).OrderBy(t => t, StringComparer.Ordinal).ToList();
        if (terms.Count > 0)
        {
            var match = string.Join(" OR ", terms.Select(t => "\"" + t + "\""));
            var byId = candidates.ToDictionary(c => c.Id, StringComparer.Ordinal);
            using var command = Command(
                connection,
                null,
                "SELECT f.id, bm25(facts_fts, 10.0, 3.0) FROM facts f JOIN facts_fts ON facts_fts.rowid = f.rowid WHERE facts_fts MATCH $q");
            Bind(command, "$q", match);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                if (byId.TryGetValue(reader.GetString(0), out var candidate))
                {
                    candidate.Relevance = Math.Max(0, -reader.GetDouble(1));
                }
            }

            var maxRelevance = candidates.Max(c => c.Relevance);
            foreach (var candidate in candidates)
            {
                candidate.Relevance = maxRelevance > 0 ? candidate.Relevance / maxRelevance : 0;
            }
        }

        var maxInbound = candidates.Max(c => c.Inbound);
        var newest = candidates.Max(c => c.CreatedTime);
        var oldest = candidates.Min(c => c.CreatedTime);
        var span = (newest - oldest).TotalMilliseconds;

        foreach (var candidate in candidates)
        {
            var centrality = maxInbound > 0 ? (double)candidate.Inbound / maxInbound : 0;
            var recency = span > 0 ? (candidate.CreatedTime - oldest).TotalMilliseconds / span : 1.0;
            candidate.Score = 2.0 * candidate.Relevance
                + 1.0 * centrality
                + 1.0 * candidate.Confidence
                + recencyWeight * recency
                + 0.5 * candidate.Explicitness;
        }
    }

    /// <summary>
    /// Greedy clustering in rank order, used by strict mode only: a not-yet-collapsed fact becomes a
    /// representative and absorbs later facts whose token-set Jaccard similarity to it is at least
    /// 0.85. Short facts never cluster. Complete mode skips this entirely, so every candidate is emitted.
    /// </summary>
    /// <remarks>
    /// Exact, not approximate: the result equals comparing every head with every later fact, but
    /// only facts that share a rare token are compared (prefix filtering). Tokens are ordered by
    /// how few facts carry them; two sets with Jaccard at least t share at least ceil(t * |x|)
    /// tokens, so each must share a token with the other within its first |x| - ceil(t * |x|) + 1
    /// tokens in that order. The prefix here uses floor, which is never shorter, so float rounding
    /// can only add comparisons, never drop one. Every candidate is still checked with
    /// <see cref="Jaccard"/>, and a head absorbs its matches in rank order as before.
    /// </remarks>
    private static List<Candidate> Dedupe(List<Candidate> ranked)
    {
        var frequency = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var candidate in ranked)
        {
            if (candidate.TextTokens.Count < DedupeMinTokens)
            {
                continue;
            }

            foreach (var token in candidate.TextTokens)
            {
                frequency[token] = frequency.GetValueOrDefault(token) + 1;
            }
        }

        // postings[token] lists, in ascending rank index, the facts whose prefix holds the token.
        var prefixes = new string[ranked.Count][];
        var postings = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < ranked.Count; i++)
        {
            var tokens = ranked[i].TextTokens;
            if (tokens.Count < DedupeMinTokens)
            {
                prefixes[i] = Array.Empty<string>();
                continue;
            }

            var prefixLength = Math.Min(tokens.Count, tokens.Count - (int)Math.Floor(DedupeThreshold * tokens.Count) + 1);
            prefixes[i] = tokens
                .OrderBy(token => frequency[token])
                .ThenBy(token => token, StringComparer.Ordinal)
                .Take(prefixLength)
                .ToArray();
            foreach (var token in prefixes[i])
            {
                if (!postings.TryGetValue(token, out var list))
                {
                    list = new List<int>();
                    postings[token] = list;
                }

                list.Add(i);
            }
        }

        var representatives = new List<Candidate>();
        var collapsed = new bool[ranked.Count];
        var checkedBy = new int[ranked.Count];
        Array.Fill(checkedBy, -1);
        var matches = new List<int>();

        for (var i = 0; i < ranked.Count; i++)
        {
            var head = ranked[i];
            if (collapsed[i])
            {
                continue;
            }

            representatives.Add(head);
            if (head.TextTokens.Count < DedupeMinTokens)
            {
                continue;
            }

            matches.Clear();
            foreach (var token in prefixes[i])
            {
                var list = postings[token];
                var start = list.BinarySearch(i + 1);
                for (var k = start < 0 ? ~start : start; k < list.Count; k++)
                {
                    var j = list[k];
                    if (checkedBy[j] == i || collapsed[j])
                    {
                        continue;
                    }

                    checkedBy[j] = i;
                    var other = ranked[j];

                    // Only facts with the same derived status may cluster: a live line never absorbs a
                    // stale or contested one, or the reverse, because its cites would then name a fact of
                    // another status as if it said the same thing and hide that status from the reader.
                    if (head.Derived == other.Derived && Jaccard(head.TextTokens, other.TextTokens) >= DedupeThreshold)
                    {
                        matches.Add(j);
                    }
                }
            }

            matches.Sort();
            foreach (var j in matches)
            {
                collapsed[j] = true;
                head.Collapsed.Add(ranked[j].Id);
            }
        }

        return representatives;
    }

    private static double Jaccard(HashSet<string> left, HashSet<string> right)
    {
        var intersection = left.Count(right.Contains);
        var union = left.Count + right.Count - intersection;
        return union == 0 ? 0 : (double)intersection / union;
    }

    private static FactView ToDossierView(Candidate candidate)
    {
        var section = candidate.Tags
            .Where(t => t.StartsWith("section:", StringComparison.Ordinal) && t.Length > "section:".Length)
            .Select(t => t["section:".Length..])
            .FirstOrDefault() ?? candidate.Kind;

        var cites = new List<string> { candidate.Id };
        cites.AddRange(candidate.Collapsed);
        return new FactView
        {
            Id = candidate.Id,
            SubjectId = candidate.SubjectId,
            Kind = candidate.Kind,
            Text = candidate.Text,
            Tags = candidate.Tags,
            Confidence = candidate.Confidence,
            Status = candidate.Derived,
            Section = section,
            Cites = cites,
            Why = candidate.Why,
        };
    }

    /// <summary>Conflicts over live facts on the subject itself whose data is a JSON object.</summary>
    private static List<DossierConflict> FindConflicts(List<Candidate> candidates, string subjectId)
    {
        var byPath = new SortedDictionary<string, List<(string Fact, JsonElement Value, Candidate Source)>>(StringComparer.Ordinal);
        foreach (var candidate in candidates
                     .Where(c => c.SubjectId == subjectId && c.Status == "live" && c.DataJson is not null)
                     .OrderBy(c => c, RankComparer))
        {
            using var document = JsonDocument.Parse(candidate.DataJson!);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            foreach (var (path, value) in Flatten(document.RootElement, string.Empty))
            {
                if (!byPath.TryGetValue(path, out var list))
                {
                    byPath[path] = list = new List<(string, JsonElement, Candidate)>();
                }

                list.Add((candidate.Id, value.Clone(), candidate));
            }
        }

        var conflicts = new List<DossierConflict>();
        foreach (var (path, entries) in byPath)
        {
            var distinctFacts = entries.Select(e => e.Fact).Distinct(StringComparer.Ordinal).Count();
            var distinctValues = entries.Select(e => e.Value.GetRawText()).Distinct(StringComparer.Ordinal).Count();
            if (distinctFacts < 2 || distinctValues < 2)
            {
                continue;
            }

            conflicts.Add(new DossierConflict
            {
                Field = path,
                Values = entries
                    .OrderBy(e => e.Source, RankComparer)
                    .Select(e => new ConflictValue { Fact = e.Fact, Value = e.Value })
                    .ToList(),
            });
        }

        return conflicts;
    }

    private static IEnumerable<(string Path, JsonElement Value)> Flatten(JsonElement element, string prefix)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    var path = prefix.Length == 0 ? property.Name : prefix + "." + property.Name;
                    foreach (var leaf in Flatten(property.Value, path))
                    {
                        yield return leaf;
                    }
                }

                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    var path = prefix + "." + index++.ToString(CultureInfo.InvariantCulture);
                    foreach (var leaf in Flatten(item, path))
                    {
                        yield return leaf;
                    }
                }

                break;
            default:
                if (prefix.Length > 0)
                {
                    yield return (prefix, element);
                }

                break;
        }
    }

    private static List<DossierGap> FindGaps(List<string> needs, List<Candidate> selected)
    {
        var factTokens = selected
            .Select(c => Tokenize(c.Text).Concat(c.Tags.SelectMany(Tokenize)).Concat(Tokenize(c.Kind)).ToHashSet(StringComparer.Ordinal))
            .ToList();

        var gaps = new List<DossierGap>();
        foreach (var need in needs)
        {
            var tokens = NeedTokens(need).ToList();
            if (!factTokens.Any(set => tokens.All(set.Contains)))
            {
                gaps.Add(new DossierGap { Need = need, Reason = "no fact" });
            }
        }

        return gaps;
    }

    private static IEnumerable<string> NeedTokens(string need) =>
        Tokenize(need).Where(t => t.Length >= 3 && !Stopwords.Contains(t));

    /// <summary>Lower-case and split on non-alphanumerics.</summary>
    private static IEnumerable<string> Tokenize(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            yield break;
        }

        var builder = new StringBuilder();
        foreach (var character in value.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(character))
            {
                builder.Append(character);
            }
            else if (builder.Length > 0)
            {
                yield return builder.ToString();
                builder.Clear();
            }
        }

        if (builder.Length > 0)
        {
            yield return builder.ToString();
        }
    }

    private static string OneLine(string text, int max)
    {
        var line = string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= max ? line : line[..(max - 3)] + "...";
    }

    /// <summary>
    /// In complete mode, when the facts exceed the budget: the indexes (into Facts) of the highlights, the
    /// top facts that fit the budget. Null when everything fits or the mode is strict, meaning one flat list.
    /// </summary>
    public static HashSet<int>? HighlightIndexes(CompiledDossier dossier)
    {
        if (dossier.BudgetMode != BudgetModeComplete || dossier.Facts.Count == 0)
        {
            return null;
        }

        // Display order can be chronology (order=seq), so a stale fact may come before a current one.
        // The budget only holds back stale facts when they are offered after every current fact, so
        // pick in rank order (stale last, display order otherwise), then map back to display indexes.
        var rankOrder = Enumerable.Range(0, dossier.Facts.Count)
            .OrderBy(index => dossier.Facts[index].Status == StatusStale)
            .ThenBy(index => index)
            .ToList();
        var chosen = SelectWithinBudget(
            rankOrder.Select(index => dossier.Facts[index]).ToList(), dossier.Depth, dossier.BudgetTokens,
            f => EstimateFactTokens(f, "markdown"), f => EstimateIndexFactTokens(f, "markdown"));
        return chosen.Count == dossier.Facts.Count
            ? null
            : chosen.Select(index => rankOrder[index]).ToHashSet();
    }

    /// <summary>Markdown rendering of a compiled dossier; every emitted fact id appears in brackets.</summary>
    public static string RenderMarkdown(CompiledDossier dossier)
    {
        var builder = new StringBuilder();
        builder.Append("# ").Append(dossier.Subject.Name).Append('\n');
        builder.Append('\n');
        var highlights = HighlightIndexes(dossier);
        if (highlights is null)
        {
            foreach (var fact in dossier.Facts)
            {
                builder.Append("- ").Append(OneLine(fact.Text, int.MaxValue)).Append(" [").Append(fact.Id).Append(']').Append(StatusNote(fact)).Append('\n');
            }
        }
        else
        {
            builder.Append("## Highlights\n\n");
            if (highlights.Count == 0)
            {
                builder.Append("None fit the budget.\n");
            }

            foreach (var index in highlights.Order())
            {
                var fact = dossier.Facts[index];
                builder.Append("- ").Append(OneLine(fact.Text, int.MaxValue)).Append(" [").Append(fact.Id).Append(']').Append(StatusNote(fact)).Append('\n');
            }

            builder.Append("\n## All facts\n\n");
            for (var i = 0; i < dossier.Facts.Count; i++)
            {
                if (!highlights.Contains(i))
                {
                    var fact = dossier.Facts[i];
                    builder.Append("- [").Append(fact.Id).Append("] ").Append(OneLine(fact.Text, int.MaxValue)).Append(StatusNote(fact)).Append('\n');
                }
            }
        }

        if (dossier.Conflicts.Count > 0)
        {
            builder.Append("\n## Conflicts\n\n");
            foreach (var conflict in dossier.Conflicts)
            {
                var values = string.Join("; ", conflict.Values.Select(v => $"{v.Value.GetRawText()} [{v.Fact}]"));
                builder.Append("- ").Append(conflict.Field).Append(": ").Append(values).Append('\n');
            }
        }

        if (dossier.Gaps.Count > 0)
        {
            builder.Append("\n## Gaps\n\n");
            foreach (var gap in dossier.Gaps)
            {
                builder.Append("- ").Append(gap.Need).Append(": ").Append(gap.Reason).Append('\n');
            }
        }

        return builder.ToString();
    }
}
