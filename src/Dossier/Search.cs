using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Dossier;

public sealed partial class DossierStore
{
    /// <summary>Test seam: runs inside a filtered search, after the derived set is read and before the page is.</summary>
    internal Action? SearchProbe { get; set; }

    /// <summary>Test seam: the fact ids a status filter is about to derive a status for.</summary>
    internal Action<IReadOnlyList<string>>? StatusDerivationProbe { get; set; }

    private const int DefaultLimit = 20;
    private const int MaxLimit = 100;

    /// <summary>
    /// search. Every filter combines with AND. A subject filter matches a subject id exactly or a
    /// subject name/alias after casefold and whitespace collapse. q runs an FTS5 MATCH with bm25
    /// column weights text=10, tags=3. ref_target direction=in is the reverse-impact query (facts
    /// carrying a ref to that target); direction=out follows the refs of a named fact or slot.
    /// Ordering is deterministic: q ranks by bm25, then created_at and id; otherwise created_at
    /// and id. total is the full count the limit was applied to; complete says nothing was cut.
    /// </summary>
    public SearchResponse Search(SearchRequest request)
    {
        var direction = request.Direction;
        if (direction is not null && direction is not ("in" or "out"))
        {
            throw new DossierRequestException(
                "invalid_direction",
                $"direction must be \"in\" or \"out\", got \"{direction}\"");
        }

        var limit = Math.Clamp(request.Limit ?? DefaultLimit, 1, MaxLimit);
        var conditions = new List<string>();
        var parameters = new Dictionary<string, object?>(StringComparer.Ordinal);

        using var connection = OpenConnection();
        using var snapshot = new ReadSnapshot(connection);

        if (request.Subject is not null)
        {
            var subjectIds = ResolveSubjectIds(connection, request.Subject);
            if (subjectIds.Count == 0)
            {
                return EmptyResponse();
            }

            conditions.Add($"f.subject_id IN ({BindList(parameters, "subject", subjectIds)})");
        }

        if (request.Kind is not null)
        {
            conditions.Add("f.kind = $kind");
            parameters["$kind"] = request.Kind;
        }

        if (request.Key is not null)
        {
            conditions.Add("f.key = $key");
            parameters["$key"] = request.Key;
        }

        if (request.Tag is not null)
        {
            conditions.Add("EXISTS (SELECT 1 FROM json_each(f.tags) je WHERE je.value = $tag)");
            parameters["$tag"] = request.Tag;
        }

        if (request.Actor is not null)
        {
            conditions.Add("json_extract(f.provenance, '$.actor') = $actor");
            parameters["$actor"] = request.Actor;
        }

        var currency = new CurrencyReader(connection, null);
        if (request.Status is StatusLive or StatusStale or StatusContested)
        {
            // These three are derived, so the filter is too: a stored-live fact that is stale or
            // contested is not live. The derived ids go into the query itself, which keeps the count
            // and the keyset paging exact. Only a row the other filters already admit can reach the
            // page, so only those are described: the cost follows the result, not the store.
            var candidates = NonLiveCandidates(connection, conditions, parameters);
            StatusDerivationProbe?.Invoke(candidates);
            var derived = new List<(string Id, string Status)>(candidates.Count);
            foreach (var id in candidates)
            {
                var status = currency.Describe(id).Status;
                if (status is StatusStale or StatusContested)
                {
                    derived.Add((id, status));
                }
            }

            SearchProbe?.Invoke();
            conditions.Add("f.status NOT IN ('superseded', 'retracted')");
            if (request.Status == StatusLive)
            {
                conditions.Add("f.id NOT IN (SELECT value FROM json_each($derived))");
                parameters["$derived"] = JsonCodec.SerializeStrings(derived.Select(entry => entry.Id).ToList());
            }
            else
            {
                conditions.Add("f.id IN (SELECT value FROM json_each($derived))");
                parameters["$derived"] = JsonCodec.SerializeStrings(derived.Where(entry => entry.Status == request.Status).Select(entry => entry.Id).ToList());
            }
        }
        else if (request.Status is not null)
        {
            conditions.Add("f.status = $status");
            parameters["$status"] = request.Status;
        }
        else
        {
            conditions.Add("f.status NOT IN ('superseded', 'retracted')");
        }

        if (request.Since is not null)
        {
            conditions.Add("julianday(f.created_at) >= julianday($since)");
            parameters["$since"] = request.Since;
        }

        if (request.RefTarget is not null)
        {
            if (direction == "out")
            {
                var referenced = ResolveOutgoingFacts(connection, request.RefTarget);
                if (referenced.Count == 0)
                {
                    return EmptyResponse();
                }

                conditions.Add($"f.id IN ({BindList(parameters, "out", referenced)})");
            }
            else
            {
                // Driven from idx_refs_target, so the cost follows the matching refs, not the store: a
                // correlated EXISTS per fact scanned every fact. Matching on rowid keeps the outer
                // lookup on the table's own key, so a target nearly every fact refs is no slower.
                conditions.Add("f.rowid IN (SELECT rf.rowid FROM refs r JOIN facts rf ON rf.id = r.fact_id WHERE r.target = $refTarget)");
                parameters["$refTarget"] = request.RefTarget;
            }
        }

        string? scoreExpression = null;
        var join = string.Empty;
        if (!string.IsNullOrWhiteSpace(request.Q))
        {
            join = "JOIN facts_fts ON facts_fts.rowid = f.rowid";
            conditions.Add("facts_fts MATCH $q");
            parameters["$q"] = LiteralizeQuery(request.Q);
            scoreExpression = "bm25(facts_fts, 10.0, 3.0)";
        }

        var inner = new StringBuilder();
        inner.Append("SELECT f.id, f.subject_id, f.kind, f.text, f.tags, f.confidence, f.status, f.created_at, ");
        inner.Append(scoreExpression ?? "NULL").Append(" AS score FROM facts f ").Append(join);
        if (conditions.Count > 0)
        {
            inner.Append(" WHERE ").Append(string.Join(" AND ", conditions));
        }

        var outer = new List<string>();
        CursorState? cursor = null;
        if (request.Cursor is not null)
        {
            cursor = DecodeCursor(request.Cursor);
            if (scoreExpression is not null)
            {
                if (cursor.S is null)
                {
                    throw new DossierRequestException("invalid_cursor", "cursor is not a search cursor for a q search");
                }

                parameters["$cursorScore"] = cursor.S;
                outer.Add(
                    "(t.score > $cursorScore OR (t.score = $cursorScore AND " +
                    "(t.created_at > $cursorCreated OR (t.created_at = $cursorCreated AND t.id > $cursorId))))");
            }
            else
            {
                outer.Add("(t.created_at > $cursorCreated OR (t.created_at = $cursorCreated AND t.id > $cursorId))");
            }

            parameters["$cursorCreated"] = cursor.C;
            parameters["$cursorId"] = cursor.I;
        }

        var outerWhere = outer.Count > 0 ? " WHERE " + string.Join(" AND ", outer) : string.Empty;

        int total;
        var page = new List<HitRow>();
        try
        {
            using (var countCommand = Command(connection, null, $"SELECT COUNT(*) FROM ({inner}) t{outerWhere}"))
            {
                BindAll(countCommand, parameters);
                total = Convert.ToInt32(countCommand.ExecuteScalar());
            }

            var order = scoreExpression is not null
                ? "t.score ASC, t.created_at ASC, t.id ASC"
                : "t.created_at ASC, t.id ASC";

            using var pageCommand = Command(
                connection,
                null,
                $"SELECT t.id, t.subject_id, t.kind, t.text, t.tags, t.confidence, t.status, t.score, t.created_at " +
                $"FROM ({inner}) t{outerWhere} ORDER BY {order} LIMIT $limit");
            BindAll(pageCommand, parameters);
            Bind(pageCommand, "$limit", limit);

            using var reader = pageCommand.ExecuteReader();
            while (reader.Read())
            {
                page.Add(new HitRow(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                    reader.GetString(4),
                    reader.GetDouble(5),
                    reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetDouble(7),
                    reader.GetString(8)));
            }
        }
        catch (SqliteException exception) when (scoreExpression is not null)
        {
            throw new DossierRequestException("invalid_query", $"q is not a valid FTS5 query: {exception.Message}");
        }

        var hits = page.Select(row => row.ToView()).ToList();
        var involved = currency.Involved(hits.Select(hit => hit.Id).ToList());
        foreach (var hit in hits)
        {
            // A hit reports its derived status. One with no currency ref is its lifecycle, read as live
            // unless it is superseded or retracted, which is what a filter on those asked for.
            hit.Status = hit.Status is StatusSuperseded or StatusRetracted ? hit.Status
                : involved.Contains(hit.Id) ? currency.Describe(hit.Id).Status
                : StatusLive;
        }

        var complete = total <= hits.Count;

        return new SearchResponse
        {
            Hits = hits,
            Total = total,
            Complete = complete,
            Refine = complete ? null : RefineHint(request),
            Next = complete || page.Count == 0
                ? null
                : EncodeCursor(page[^1].CreatedAt, page[^1].Id, page[^1].Score),
        };
    }

    /// <summary>The refs that can change a fact's derived status, matching CurrencyReader's predicate.</summary>
    private const string StatusCurrencyRefs = "r.kind = 'fact' AND r.rel IN ('derived_from', 'refutes', 'contradicts', 'supersedes')";

    /// <summary>
    /// The rows a status filter has to describe: those the other filters admit that carry or receive a
    /// currency ref. A row outside them cannot be on the page, so deriving its status would only cost
    /// time that grows with the store.
    /// </summary>
    private static List<string> NonLiveCandidates(
        SqliteConnection connection,
        IReadOnlyList<string> conditions,
        IReadOnlyDictionary<string, object?> parameters)
    {
        var sql = new StringBuilder();
        sql.Append("SELECT f.id FROM facts f WHERE f.status NOT IN ('superseded', 'retracted') AND f.id IN (");
        sql.Append("SELECT r.fact_id FROM refs r WHERE ").Append(StatusCurrencyRefs);
        sql.Append(" UNION SELECT r.target FROM refs r WHERE ").Append(StatusCurrencyRefs).Append(')');
        if (conditions.Count > 0)
        {
            sql.Append(" AND ").Append(string.Join(" AND ", conditions));
        }

        sql.Append(" ORDER BY f.rowid");

        var candidates = new List<string>();
        using var command = Command(connection, null, sql.ToString());
        BindAll(command, parameters);
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            candidates.Add(reader.GetString(0));
        }

        return candidates;
    }

    /// <summary>
    /// Makes a plain-text q mean what it says. FTS5 reads a bare term containing '-', ':', '.', '/' and
    /// the like as syntax ("Self-taught" becomes column "taught"), so such a term is wrapped in double
    /// quotes, which FTS5 then tokenizes as a phrase. Everything that already is FTS5 syntax is passed
    /// through untouched: quoted strings, parentheses, AND/OR/NOT/NEAR, a trailing '*', a leading '^',
    /// and a "text:" or "tags:" column filter (its value is quoted when it needs it).
    /// </summary>
    internal static string LiteralizeQuery(string q)
    {
        var builder = new StringBuilder(q.Length + 8);
        var index = 0;
        while (index < q.Length)
        {
            var current = q[index];
            if (char.IsWhiteSpace(current) || current is '(' or ')')
            {
                builder.Append(current);
                index++;
                continue;
            }

            if (current == '"')
            {
                // A quoted string is copied as written, including a doubled quote inside it. One that
                // never closes is left for FTS5 to reject.
                var end = index + 1;
                while (end < q.Length && (q[end] != '"' || (end + 1 < q.Length && q[end + 1] == '"')))
                {
                    end += q[end] == '"' ? 2 : 1;
                }

                end = Math.Min(end + 1, q.Length);
                builder.Append(q, index, end - index);
                index = end;
                continue;
            }

            var start = index;
            while (index < q.Length && !char.IsWhiteSpace(q[index]) && q[index] is not ('(' or ')' or '"'))
            {
                index++;
            }

            AppendTerm(builder, q.AsSpan(start, index - start));
        }

        return builder.ToString();
    }

    private static void AppendTerm(StringBuilder builder, ReadOnlySpan<char> term)
    {
        foreach (var column in FtsColumns)
        {
            if (term.Length > column.Length && term[column.Length] == ':' && term.StartsWith(column, StringComparison.OrdinalIgnoreCase))
            {
                builder.Append(term[..(column.Length + 1)]);
                term = term[(column.Length + 1)..];
                break;
            }
        }

        var prefix = term.Length > 1 && term[^1] == '*';
        if (prefix)
        {
            term = term[..^1];
        }

        // Quote a term that mixes word characters with something FTS5 would parse, and one whose
        // operator characters are not where FTS5 requires them: '^' only leads a term, '*' only
        // trails one, and '+' or ',' inside a word are literal text, not syntax.
        var hasWord = false;
        var hasOther = false;
        var misplaced = false;
        for (var index = 0; index < term.Length; index++)
        {
            var value = term[index];
            if (IsWordCharacter(value))
            {
                hasWord = true;
            }
            else if (value is not ('^' or '+' or ',' or '*'))
            {
                hasOther = true;
            }

            misplaced = misplaced
                || (value == '^' && index > 0)
                || (value == '*' && index < term.Length - 1)
                || ((value is '+' or ',') && index > 0 && IsWordCharacter(term[index - 1]));
        }

        if (misplaced || (hasWord && hasOther))
        {
            builder.Append('"').Append(term).Append('"');
        }
        else
        {
            builder.Append(term);
        }

        if (prefix)
        {
            builder.Append('*');
        }
    }

    private static bool IsWordCharacter(char value) =>
        char.IsLetterOrDigit(value) || value == '_' || value >= 0x80;

    /// <summary>The columns of facts_fts, the only names a column filter may use.</summary>
    private static readonly string[] FtsColumns = ["text", "tags"];

    /// <summary>search with brief=true: same query, total/complete/next, one short line per hit.</summary>
    public BriefSearchResponse SearchBrief(SearchRequest request)
    {
        var full = Search(request);
        return new BriefSearchResponse
        {
            Hits = full.Hits.Select(hit => new BriefHit
            {
                Id = hit.Id,
                Kind = hit.Kind,
                Status = hit.Status,
                Text = hit.Text.Length > BriefTextLength ? hit.Text[..BriefTextLength] + "…" : hit.Text,
            }).ToList(),
            Total = full.Total,
            Complete = full.Complete,
            Refine = full.Refine,
            Next = full.Next,
        };
    }

    private const int BriefTextLength = 120;

    /// <summary>
    /// resolve. Subjects matching q after casefold and whitespace collapse, best first:
    /// exact_name, exact_alias, prefix (name or alias starts with q), fuzzy (substring, or
    /// edit distance within a third of the length). No match is an empty list.
    /// </summary>
    public List<SubjectMatch> ResolveSubjects(string? q)
    {
        var wanted = Names.Normalize(q);
        var matches = new List<(int Rank, SubjectMatch Match)>();
        if (wanted.Length == 0)
        {
            return new List<SubjectMatch>();
        }

        foreach (var subject in ListSubjects())
        {
            var name = Names.Normalize(subject.Name);
            var aliases = subject.Aliases.Select(Names.Normalize).Where(a => a.Length > 0).ToList();
            var (rank, label) =
                name == wanted ? (0, "exact_name")
                : aliases.Contains(wanted) ? (1, "exact_alias")
                : name.StartsWith(wanted, StringComparison.Ordinal) || aliases.Any(a => a.StartsWith(wanted, StringComparison.Ordinal)) ? (2, "prefix")
                : IsFuzzy(wanted, name) || aliases.Any(a => IsFuzzy(wanted, a)) ? (3, "fuzzy")
                : (-1, string.Empty);
            if (rank < 0)
            {
                continue;
            }

            matches.Add((rank, new SubjectMatch
            {
                Id = subject.Id,
                Name = subject.Name,
                Kind = subject.Kind,
                Aliases = subject.Aliases,
                Facts = subject.Facts,
                Match = label,
            }));
        }

        return matches
            .OrderBy(m => m.Rank)
            .ThenBy(m => m.Match.Name, StringComparer.Ordinal)
            .ThenBy(m => m.Match.Id, StringComparer.Ordinal)
            .Select(m => m.Match)
            .ToList();
    }

    private static bool IsFuzzy(string wanted, string candidate)
    {
        if (wanted.Length >= 3 && candidate.Contains(wanted, StringComparison.Ordinal))
        {
            return true;
        }

        var allowed = Math.Max(1, Math.Max(wanted.Length, candidate.Length) / 3);
        if (Math.Abs(wanted.Length - candidate.Length) > allowed)
        {
            return false;
        }

        var previous = new int[candidate.Length + 1];
        var current = new int[candidate.Length + 1];
        for (var j = 0; j <= candidate.Length; j++)
        {
            previous[j] = j;
        }

        for (var i = 1; i <= wanted.Length; i++)
        {
            current[0] = i;
            for (var j = 1; j <= candidate.Length; j++)
            {
                var cost = wanted[i - 1] == candidate[j - 1] ? 0 : 1;
                current[j] = Math.Min(Math.Min(current[j - 1] + 1, previous[j] + 1), previous[j - 1] + cost);
            }

            (previous, current) = (current, previous);
        }

        return previous[candidate.Length] <= allowed;
    }

    private static SearchResponse EmptyResponse() => new()
    {
        Hits = new List<FactView>(),
        Total = 0,
        Complete = true,
    };

    private static string RefineHint(SearchRequest request)
    {
        var unused = new List<string>();
        if (request.Subject is null)
        {
            unused.Add("subject");
        }

        if (request.Kind is null)
        {
            unused.Add("kind");
        }

        if (request.Tag is null)
        {
            unused.Add("tag");
        }

        if (request.Status is null)
        {
            unused.Add("status");
        }

        if (string.IsNullOrWhiteSpace(request.Q))
        {
            unused.Add("q");
        }

        if (request.RefTarget is null)
        {
            unused.Add("ref_target");
        }

        return unused.Count == 0
            ? "add a more specific q"
            : "narrow by " + string.Join(", ", unused);
    }

    private static string BindList(Dictionary<string, object?> parameters, string prefix, IReadOnlyList<string> values)
    {
        var names = new List<string>(values.Count);
        for (var i = 0; i < values.Count; i++)
        {
            var name = $"${prefix}{i}";
            parameters[name] = values[i];
            names.Add(name);
        }

        return string.Join(", ", names);
    }

    private static void BindAll(SqliteCommand command, IReadOnlyDictionary<string, object?> parameters)
    {
        foreach (var pair in parameters)
        {
            Bind(command, pair.Key, pair.Value);
        }
    }

    /// <summary>Subject ids whose id equals the value exactly, or whose name/alias matches casefolded.</summary>
    private static List<string> ResolveSubjectIds(SqliteConnection connection, string value, SqliteTransaction? transaction = null)
    {
        var wanted = Names.Normalize(value);
        var ids = new List<string>();

        using var command = Command(connection, transaction, "SELECT id, name, aliases FROM subjects");
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var id = reader.GetString(0);
            var name = reader.GetString(1);
            var aliases = ParseAliases(reader.GetString(2));

            if (string.Equals(id, value, StringComparison.Ordinal)
                || Names.Normalize(name) == wanted
                || aliases.Any(alias => Names.Normalize(alias) == wanted))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>
    /// direction=out: resolve ref_target to the fact ids it references. ref_target is a fact id, a
    /// slot target, or an external-looking value, which is rejected with a named error.
    /// </summary>
    private static List<string> ResolveOutgoingFacts(SqliteConnection connection, string refTarget)
    {
        var seeds = ResolveOutgoingSeeds(connection, refTarget);
        var referenced = new List<string>();

        foreach (var seed in seeds)
        {
            using var command = Command(connection, null, "SELECT kind, target FROM refs WHERE fact_id = $seed ORDER BY seq");
            Bind(command, "$seed", seed);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                var kind = reader.GetString(0);
                var target = reader.GetString(1);

                if (string.Equals(kind, "slot", StringComparison.Ordinal))
                {
                    AddDistinct(referenced, ResolveSlotTarget(connection, target));
                }
                else if (FactExists(connection, target))
                {
                    AddDistinct(referenced, new[] { target });
                }
            }
        }

        return referenced;
    }

    private static List<string> ResolveOutgoingSeeds(SqliteConnection connection, string refTarget)
    {
        if (FactExists(connection, refTarget))
        {
            return new List<string> { refTarget };
        }

        // A symbol target ("<qualified-name>@<revision>") is external evidence, never a node.
        if (IsSymbolTarget(connection, refTarget))
        {
            throw new DossierRequestException(
                "ref_target_not_internal",
                $"ref_target \"{refTarget}\" is not a fact id or slot target");
        }

        var hash = refTarget.IndexOf('#');
        if (hash > 0)
        {
            return ResolveSlotTarget(connection, refTarget);
        }

        if (LooksExternal(refTarget))
        {
            throw new DossierRequestException(
                "ref_target_not_internal",
                $"ref_target \"{refTarget}\" is not a fact id or slot target");
        }

        return new List<string>();
    }

    private static bool IsSymbolTarget(SqliteConnection connection, string target)
    {
        using var command = Command(connection, null, "SELECT 1 FROM refs WHERE kind = 'symbol' AND target = $target LIMIT 1");
        Bind(command, "$target", target);
        return command.ExecuteScalar() is not null;
    }

    /// <summary>Resolve a slot target "&lt;subjectIdOrName&gt;#&lt;key&gt;" to every fact currently in that slot.</summary>
    private static List<string> ResolveSlotTarget(SqliteConnection connection, string target)
    {
        var hash = target.IndexOf('#');
        if (hash <= 0 || hash == target.Length - 1)
        {
            return new List<string>();
        }

        var subjectPart = target[..hash];
        var key = target[(hash + 1)..];
        var factIds = new List<string>();

        foreach (var subjectId in ResolveSubjectIds(connection, subjectPart))
        {
            using var command = Command(connection, null, "SELECT fact_id FROM slots WHERE subject_id = $subject AND key = $key ORDER BY fact_id");
            Bind(command, "$subject", subjectId);
            Bind(command, "$key", key);
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                AddDistinct(factIds, new[] { reader.GetString(0) });
            }
        }

        return factIds;
    }

    private static bool FactExists(SqliteConnection connection, string id)
    {
        using var command = Command(connection, null, "SELECT 1 FROM facts WHERE id = $id LIMIT 1");
        Bind(command, "$id", id);
        return command.ExecuteScalar() is not null;
    }

    private static void AddDistinct(List<string> target, IEnumerable<string> additions)
    {
        foreach (var addition in additions)
        {
            if (!target.Contains(addition, StringComparer.Ordinal))
            {
                target.Add(addition);
            }
        }
    }

    /// <summary>An external-looking target carries a URI scheme, e.g. "https://..." or "github:owner/repo".</summary>
    private static bool LooksExternal(string target)
    {
        if (target.Contains("://", StringComparison.Ordinal))
        {
            return true;
        }

        var colon = target.IndexOf(':');
        if (colon <= 0)
        {
            return false;
        }

        for (var i = 0; i < colon; i++)
        {
            var character = target[i];
            var valid = char.IsAsciiLetter(character)
                || (i > 0 && (char.IsAsciiDigit(character) || character is '+' or '-' or '.'));
            if (!valid)
            {
                return false;
            }
        }

        return true;
    }

    private static string EncodeCursor(string createdAt, string id, double? score)
    {
        var json = JsonSerializer.Serialize(new CursorState { C = createdAt, I = id, S = score }, PlainJsonContext.Default.CursorState);
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json))
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    private static CursorState DecodeCursor(string cursor)
    {
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded = (padded.Length % 4) switch
            {
                2 => padded + "==",
                3 => padded + "=",
                _ => padded,
            };

            var state = JsonSerializer.Deserialize(Encoding.UTF8.GetString(Convert.FromBase64String(padded)), PlainJsonContext.Default.CursorState);
            if (state is null || string.IsNullOrEmpty(state.C) || string.IsNullOrEmpty(state.I))
            {
                throw new DossierRequestException("invalid_cursor", "cursor is not a value returned by search");
            }

            return state;
        }
        catch (FormatException)
        {
            throw new DossierRequestException("invalid_cursor", "cursor is not valid base64");
        }
        catch (JsonException)
        {
            throw new DossierRequestException("invalid_cursor", "cursor is not a value returned by search");
        }
    }

    internal sealed class CursorState
    {
        public string C { get; set; } = string.Empty;
        public string I { get; set; } = string.Empty;
        public double? S { get; set; }
    }

    private sealed record HitRow(
        string Id,
        string SubjectId,
        string Kind,
        string Text,
        string Tags,
        double Confidence,
        string Status,
        double? Score,
        string CreatedAt)
    {
        public FactView ToView() => new()
        {
            Id = Id,
            SubjectId = SubjectId,
            Kind = Kind,
            Text = Text,
            Tags = ParseAliases(Tags),
            Confidence = Confidence,
            Status = Status,
            Score = Score,
        };
    }
}
