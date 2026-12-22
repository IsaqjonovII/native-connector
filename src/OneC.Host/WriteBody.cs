using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OneC.Host;

/// <summary>One line of <c>fillDiagnostics</c> — the old adapter's codes where the meaning is the same.</summary>
public sealed record WriteDiagnostic(string Code, string Level, string? Field = null, string? Message = null)
{
    /// <summary>The 1C document a diagnostic is about, as a GUID (<c>duplicate_match</c>: what an accountant may confirm
    /// as separate, `_duplicateGuard.allow`). Null for most diagnostics, and then not sent.</summary>
    public string? Ref { get; init; }

    public const string Warn = "WARN";
    public const string Error = "ERROR";
    public const string Info = "INFO";
}

/// <summary>
/// A write the host refuses before or instead of writing: bad input (<see cref="Unprocessable"/>
/// false → 400) or a request it understood but cannot carry out as given, such as a reference
/// that resolves to nothing (true → 422). Nothing has been written to the document when this is
/// thrown.
/// </summary>
public sealed class WriteRejected : Exception
{
    public bool Unprocessable { get; }
    public IReadOnlyList<WriteDiagnostic> Diagnostics { get; }

    /// <summary>
    /// Not a refusal of the request: an earlier write with the same idempotency marker is still inside
    /// 1C (its caller timed out, the host did not). Its outcome is unknown, so the answer is "busy, try
    /// again" — a retry later finds the marker and returns that document (R9, 2026-10-08: a create that
    /// outlived its 245 s deadline in a bilim stall made the retry report a final failure).
    /// </summary>
    public bool InFlight { get; private init; }

    public WriteRejected(string message, bool unprocessable, IReadOnlyList<WriteDiagnostic>? diagnostics = null)
        : base(message)
    {
        Unprocessable = unprocessable;
        Diagnostics = diagnostics ?? Array.Empty<WriteDiagnostic>();
    }

    public static WriteRejected Bad(string message) => new(message, unprocessable: false);

    public static WriteRejected MarkerInFlight(string marker) =>
        new($"another write with marker '{marker}' is still running", unprocessable: false) { InFlight = true };

    /// <summary>
    /// The base's write gate stayed full: nothing was started, so this is "busy, try again" (layer Busy,
    /// retryable) — never a final refusal (QA 2026-10-14: a full gate used to end a v2 write as failed).
    /// </summary>
    public static WriteRejected GateFull(string message) => new(message, unprocessable: false) { InFlight = true };
}

/// <summary>
/// Write v2 marker tokens (1c-arch WRITE_V2_CONTRACT.md §1). The onec module owns the token,
/// <c>AIBA_&lt;APP&gt;_&lt;HASH&gt;</c>, and only requires the Комментарий to CONTAIN it as a whole word —
/// the rest of the wording is the cloud's (Sotuv's accountants refused a comment that starts with
/// <c>AIBA_</c>). A document is AIBA's when its comment starts with the host's prefix (the first
/// generation) or contains a token.
/// </summary>
public static class Markers
{
    // Exactly the shape the module generates (10 base32 chars, an optional step suffix S1..S9): a looser
    // shape would make a customer's own comment such as «Сторно AIBA_BANK_123456: …» look like AIBA's
    // (QA 2026-10-14) and open it to update / mark-for-deletion.
    private static readonly Regex Token = new(@"^AIBA_[A-Z]{1,6}_[A-Z2-7]{10}(S[1-9])?$", RegexOptions.CultureInvariant);
    private static readonly Regex AnyToken = new(@"(?<![A-Za-z0-9_])AIBA_[A-Z]{1,6}_[A-Z2-7]{10}(S[1-9])?(?![A-Za-z0-9_])", RegexOptions.CultureInvariant);

    public static bool IsToken(string? s) => s is not null && Token.IsMatch(s);

    /// <summary><paramref name="comment"/> contains <paramref name="token"/> with no letter, digit or underscore on either side.</summary>
    public static bool ContainsToken(string? comment, string token)
    {
        if (string.IsNullOrEmpty(comment) || string.IsNullOrEmpty(token)) return false;
        for (int at = comment.IndexOf(token, StringComparison.Ordinal); at >= 0;
             at = comment.IndexOf(token, at + 1, StringComparison.Ordinal))
        {
            int end = at + token.Length;
            bool before = at > 0 && Word(comment[at - 1]);
            bool after = end < comment.Length && Word(comment[end]);
            if (!before && !after) return true;
        }
        return false;
    }

    /// <summary>The comment marks an AIBA document: it starts with the prefix or carries a token.</summary>
    public static bool IsOwnedComment(string? comment, string prefix) =>
        comment is not null && (comment.StartsWith(prefix, StringComparison.Ordinal) || AnyToken.IsMatch(comment));

    private static bool Word(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_';
}

/// <summary>
/// <c>_fillFromBasis</c>: the document 1C fills the new one from (<c>Заполнить(Основание)</c>). <see cref="Verify"/>
/// names sections 1C's fill keeps: the payload's rows of such a section are not written but compared with what 1C
/// filled, on the listed columns, and any difference refuses the write.
/// </summary>
public sealed record FillBasis(string DocType, string Ref)
{
    private static readonly IReadOnlyDictionary<string, IReadOnlyList<string>> None = new Dictionary<string, IReadOnlyList<string>>();

    /// <summary>Empty unless the body asked for it (one shared instance, so a plain basis equals another).</summary>
    public IReadOnlyDictionary<string, IReadOnlyList<string>> Verify { get; init; } = None;
}

/// <summary>
/// <c>_duplicateGuard</c> (capability <c>body.duplicateGuard</c>, WRITE_V2_CONTRACT §12.8): the module's business
/// duplicate rule, asked of the base right before the create, inside the write gate. The marker only finds AIBA's own
/// earlier attempts; this finds the same payment an accountant booked by hand while the write waited in the queue.
/// A document matches when it is active and ALL terms of ANY one clause match. The module decides the rule; the host
/// only evaluates it against this write's own (already resolved) values.
/// </summary>
public sealed record DuplicateGuard(IReadOnlyList<IReadOnlyList<GuardTerm>> Any)
{
    /// <summary><see cref="MaxClauses"/> counts <c>any</c> and <c>rows</c> clauses together.</summary>
    public const int MaxClauses = 4, MaxTerms = 12, MaxAllowed = 10, MaxSections = 4, MaxTuples = 200;

    /// <summary>
    /// <c>allow</c>: the existing documents (GUIDs, lower-case) an accountant saw and confirmed this write is separate
    /// from (GPT round 2, P1). Only these are let through; any OTHER matching document still refuses the write.
    /// </summary>
    public IReadOnlyList<string> Allow { get; init; } = Array.Empty<string>();

    /// <summary><c>rows</c> (capability <c>body.duplicateGuard.rows</c>): row-tuple clauses, OR-ed with <see cref="Any"/>.</summary>
    public IReadOnlyList<GuardRows> Rows { get; init; } = Array.Empty<GuardRows>();

    public override string ToString() =>
        string.Join(" OR ", Any.Select(c => string.Join(" + ", c)).Concat(Rows.Select(r => r.ToString())));
}

/// <summary>
/// A <c>rows</c> clause (D66): a document matches when ALL <see cref="Header"/> terms match (as in <c>any</c>) AND one row
/// of ANY listed section of it matches ONE of this write's row tuples on every position of that same row. Numbers, dates
/// and suppliers are never collected into separate sets: a monthly report whose number is on one row and whose date is
/// on another is not this write's cheque. The column lists are positional — position i is the same identity field in
/// every listed section — so a cheque written to Товары is also found in Прочее.
/// </summary>
public sealed record GuardRows(IReadOnlyList<GuardTerm> Header, IReadOnlyList<KeyValuePair<string, IReadOnlyList<GuardColumn>>> Sections)
{
    public int Width => Sections[0].Value.Count;

    /// <summary>The row part, readable: <c>same row of Товары(НомерЧека + ДатаЧека + ?Поставщик) or Прочее(…)</c>.</summary>
    public string RowsText() =>
        "same row of " + string.Join(" or ", Sections.Select(s => $"{s.Key}({string.Join(" + ", s.Value)})"));

    public override string ToString() => string.Join(" + ", Header.Select(h => h.ToString()).Append(RowsText()));
}

/// <summary>One position of a <see cref="GuardRows"/> column list: a column, <c>?</c> = may be empty in a row of this write
/// (left out of that row's tuple only) or absent from this configuration's section (left out for that section only).</summary>
public sealed record GuardColumn(string Name, bool Optional)
{
    public static GuardColumn Parse(string text)
    {
        bool optional = text.StartsWith('?');
        string name = optional ? text[1..] : text;
        ReadService.ValidateIdentifier(name, "_duplicateGuard.rows column");
        if (name.Contains('.')) throw new ArgumentException($"_duplicateGuard.rows: a column is a plain name, got '{text}'");
        return new GuardColumn(name, optional);
    }

    public override string ToString() => (Optional ? "?" : "") + Name;
}

public enum GuardMode { Equal, Day, Near, Empty }

/// <summary>
/// One term: <c>Field</c> (a header attribute) or <c>Section.Column</c> (some row of the section has it), with a mode —
/// none = equal to this write's value; <c>:day</c> = the same calendar day (<c>|Alt</c>: or the existing document's
/// <c>Alt</c> date field that day, e.g. a Klient-Bank import's ДатаВходящегоДокумента); <c>:near</c> = within
/// max(1, 0.1 %); <c>:empty</c> = the existing document's string is empty (this write's value is not used).
/// Every term is REQUIRED (GPT round 2, P0): a term that cannot be asked — the document lacks the field, the write has
/// no value for it, the mode does not fit the type — makes the whole check unavailable (<c>duplicate_check_unavailable</c>,
/// nothing written); it is never dropped, which would widen its clause or, with every term gone, skip the check.
/// <c>?Field</c> (<see cref="Optional"/>) is the one explicit, per-configuration exception: left out only when THIS
/// configuration has no such field (a 1.3 ПлатежноеПоручениеВходящее has no header ДоговорКонтрагента); when it has the
/// field, the term is required like any other.
/// </summary>
public sealed record GuardTerm(string Field, string? Column, GuardMode Mode, IReadOnlyList<string> Alternatives)
{
    /// <summary><c>?</c> prefix: may be absent from this configuration's metadata (never from the write).</summary>
    public bool Optional { get; init; }

    public static GuardTerm Parse(string text)
    {
        bool optional = text.StartsWith('?');
        if (optional) text = text[1..];
        var parts = text.Split('|');
        var head = parts[0];
        var mode = GuardMode.Equal;
        int colon = head.IndexOf(':');
        if (colon >= 0)
        {
            mode = head[(colon + 1)..] switch
            {
                "day" => GuardMode.Day, "near" => GuardMode.Near, "empty" => GuardMode.Empty,
                var m => throw new ArgumentException($"_duplicateGuard: unknown mode ':{m}' in '{text}'")
            };
            head = head[..colon];
        }
        string field = head;
        string? column = null;
        int dot = head.IndexOf('.');
        if (dot >= 0) { field = head[..dot]; column = head[(dot + 1)..]; }
        ReadService.ValidateIdentifier(field, "_duplicateGuard field");
        if (column is not null) ReadService.ValidateIdentifier(column, "_duplicateGuard column");
        var alts = parts.Skip(1).ToList();
        foreach (var a in alts) ReadService.ValidateIdentifier(a, "_duplicateGuard alternative");
        if (alts.Count > 0 && (mode != GuardMode.Day || column is not null))
            throw new ArgumentException($"_duplicateGuard: '|' alternatives go only with a header ':day' term, got '{text}'");
        if (column is not null && mode is GuardMode.Day or GuardMode.Empty)
            throw new ArgumentException($"_duplicateGuard: a Section.Column term is compared by value or ':near', got '{text}'");
        return new GuardTerm(field, column, mode, alts) { Optional = optional };
    }

    public override string ToString() =>
        (Optional ? "?" : "") + (Column is null ? Field : Field + "." + Column)
        + (Mode == GuardMode.Equal ? "" : ":" + Mode.ToString().ToLowerInvariant())
        + string.Concat(Alternatives.Select(a => "|" + a));
}

/// <summary>
/// The old adapter's create body (СоздатьДокумент, main.os:15158), parsed and checked before any
/// COM call. Kept: the keys, the <c>tabularSections</c> object and bare section arrays, the
/// <c>_idempotencyMarker</c> directive. Changed (D38): a body that is not a JSON object, a bad
/// date, a missing AIBA marker or an unsupported directive is refused here instead of producing
/// an empty or half-built document.
/// <para>Write v2 directives: <c>_autofill:false</c> (no fill-empty step), <c>_fillFromBasis</c>
/// (1C fills the document from another one first), <c>_strict:true</c> (an attribute or section the
/// document does not have is an error, not a warning). Any other <c>_</c> key is refused: a directive
/// this host does not know is never dropped in silence.</para>
/// </summary>
public sealed record DocumentWriteBody(
    DateTime Date,
    string? Number,
    string Comment,
    string? IdempotencyMarker,
    IReadOnlyList<KeyValuePair<string, JsonNode>> Header,
    IReadOnlyList<KeyValuePair<string, IReadOnlyList<JsonObject>>> Tabular,
    IReadOnlyList<WriteDiagnostic> Diagnostics)
{
    public const string CommentField = "Комментарий";

    /// <summary>False when the body said <c>_autofill:false</c>: the module built every field, the host guesses none.</summary>
    public bool Autofill { get; init; } = true;

    /// <summary><c>_strict:true</c>: an unknown attribute, section or column refuses the write.</summary>
    public bool Strict { get; init; }

    public FillBasis? FillFromBasis { get; init; }

    public DuplicateGuard? DuplicateGuard { get; init; }

    /// <summary>
    /// <c>_fitText: ["Field", …]</c>: header string fields the caller lets the host CUT to the field's length (with an
    /// INFO), as 1C's own form and the old adapter did — every other too-long value is still refused. For a copy whose
    /// whole value lives elsewhere: a 1.3 СчетФактураПолученный keeps 10 characters of the ЭСФ number its receipt
    /// carries in full (KAN: «S00000006161» → «S000000061» on every relay-written one).
    /// </summary>
    public IReadOnlySet<string> FitText { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    /// <summary><c>AIBA_&lt;KIND&gt;_&lt;id&gt;</c>: the marker as it appears before the colon in Комментарий.</summary>
    private static readonly Regex Marker = new(@"^AIBA_[^\s:]+$", RegexOptions.CultureInvariant);

    public static DocumentWriteBody Parse(JsonObject body, string ownedPrefix)
    {
        DateTime? date = null;
        string? number = null, comment = null, marker = null;
        bool autofill = true, strict = false;
        FillBasis? basis = null;
        DuplicateGuard? guard = null;
        HashSet<string>? fit = null;
        var header = new List<KeyValuePair<string, JsonNode>>();
        var tabular = new List<KeyValuePair<string, IReadOnlyList<JsonObject>>>();
        var diagnostics = new List<WriteDiagnostic>();

        foreach (var (key, value) in body)
        {
            if (key is "Date" or "date" or "Дата")
            {
                if (value is not JsonValue v || !v.TryGetValue(out string? text))
                    throw WriteRejected.Bad($"'{key}' must be a string like 2026-09-24 or 2026-09-24T10:30:00");
                date = ParseDate(text) ?? throw WriteRejected.Bad($"'{key}': '{text}' is not a date like 2026-09-24 or 2026-09-24T10:30:00");
                continue;
            }
            if (key.Equals("Номер", StringComparison.OrdinalIgnoreCase) || key.Equals("number", StringComparison.OrdinalIgnoreCase))
            {
                number = value is null ? null : Text(value, key);
                continue;
            }
            if (key == CommentField) { comment = value is null ? null : Text(value, key); continue; }
            if (key == "tabularSections")
            {
                if (value is not JsonObject sections)
                    throw WriteRejected.Bad("'tabularSections' must be an object of { \"<section>\": [rows] }");
                foreach (var (name, rows) in sections) AddSection(tabular, name, rows);
                continue;
            }
            if (key.StartsWith('_'))
            {
                switch (key)
                {
                    case "_idempotencyMarker":
                        marker = value is null ? null : Text(value, key);
                        break;
                    case "_autofill":
                        autofill = Flag(value, key);
                        break;
                    case "_strict":
                        strict = Flag(value, key);
                        break;
                    case "_fillFromBasis":
                        basis = Basis(value);
                        break;
                    case "_duplicateGuard":
                        guard = Guard(value);
                        break;
                    case "_fitText":
                        fit = Fit(value);
                        break;
                    case "_monthlyUpsert":
                        throw WriteRejected.Bad("'_monthlyUpsert' is not supported by this host (D38)");
                    default:
                        // Write v2: a directive this host does not know is refused, never ignored — the cloud
                        // asked for something this build cannot do.
                        throw WriteRejected.Bad($"directive '{key}' is not supported by this Connector build");
                }
                continue;
            }
            if (value is null) continue;                                // "not given", as before
            if (value is JsonArray) { AddSection(tabular, key, value); continue; }
            header.Add(new(key, value));
        }

        if (date is null) throw WriteRejected.Bad("'Date' is required (yyyy-MM-dd or yyyy-MM-ddTHH:mm:ss)");
        bool token = Markers.IsToken(marker);
        if (string.IsNullOrEmpty(comment) ||
            !(comment.StartsWith(ownedPrefix, StringComparison.Ordinal) || token && Markers.ContainsToken(comment, marker!)))
            throw WriteRejected.Bad($"'{CommentField}' must start with an AIBA marker ('{ownedPrefix}…') or contain the body's marker token: the host only writes documents it can recognise as its own (D18)");
        if (!string.IsNullOrEmpty(marker))
        {
            if (token)
            {
                if (!Markers.ContainsToken(comment, marker!))
                    throw WriteRejected.Bad($"'{CommentField}' must contain the marker '{marker}' as a whole word — that is what a retry looks for");
            }
            else
            {
                if (!Marker.IsMatch(marker))
                    throw WriteRejected.Bad($"'_idempotencyMarker' must look like AIBA_<KIND>_<id> (no spaces, no colon), got '{marker}'");
                if (!comment.Contains(marker + ":", StringComparison.Ordinal))
                    throw WriteRejected.Bad($"'{CommentField}' must contain '{marker}:' — that is what a retry looks for");
            }
        }
        // GPT order 6: a cut never touches what identifies the write or its business duplicate — the marker's field, the
        // number, or any header field the duplicate guard compares (a cut value would match, or miss, the wrong document).
        if (fit is not null)
        {
            var guarded = guard?.Any.SelectMany(c => c).Concat(guard.Rows.SelectMany(r => r.Header))
                               .Where(t => t.Column is null).SelectMany(t => t.Alternatives.Prepend(t.Field))
                          ?? Enumerable.Empty<string>();
            var identifying = new HashSet<string>(guarded, StringComparer.Ordinal) { CommentField, "Номер" };
            if (fit.FirstOrDefault(identifying.Contains) is { } bad)
                throw WriteRejected.Bad($"'_fitText' cannot cut '{bad}': it identifies the write or its business duplicate");
        }
        return new DocumentWriteBody(date.Value, string.IsNullOrEmpty(number) ? null : number, comment,
                                     string.IsNullOrEmpty(marker) ? null : marker, header, tabular, diagnostics)
        {
            Autofill = autofill, Strict = strict, FillFromBasis = basis, DuplicateGuard = guard,
            FitText = fit ?? new HashSet<string>(StringComparer.Ordinal)
        };
    }

    private static HashSet<string> Fit(JsonNode? value)
    {
        const string shape = "'_fitText' must be [\"<header field>\", …] (1-10 distinct names)";
        if (value is not JsonArray a || a.Count is < 1 or > 10) throw WriteRejected.Bad(shape);
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in a)
        {
            if (n is not JsonValue v || !v.TryGetValue(out string? name) || !names.Add(name)) throw WriteRejected.Bad(shape);
            try { ReadService.ValidateIdentifier(name, "_fitText"); }
            catch (ArgumentException e) { throw WriteRejected.Bad(e.Message); }
        }
        return names;
    }

    private static DuplicateGuard Guard(JsonNode? value)
    {
        const string shape = "'_duplicateGuard' must be { \"any\"?: [ [\"[?]<Field>[.<Column>][:day|:near|:empty][|<Alt>]\", …], … ], "
                             + "\"rows\"?: [ { \"header\"?: [\"<header term>\", …], \"sections\": { \"<section>\": [\"[?]<Column>\", …], … } }, … ], "
                             + "\"allow\"?: [\"<document GUID>\", …] } (any and rows: 1-4 clauses in all, 1-12 terms or columns each, "
                             + "1-4 sections per rows clause; 1-10 allowed documents)";
        if (value is not JsonObject o || o.Any(p => p.Key is not ("any" or "rows" or "allow"))
            || !(o.ContainsKey("any") || o.ContainsKey("rows")))
            throw WriteRejected.Bad(shape);
        // Either list, when given, holds 1-4 clauses; both together never more than 4.
        var clauses = o["any"] as JsonArray ?? new JsonArray();
        var rowClauses = o["rows"] as JsonArray ?? new JsonArray();
        if ((o.ContainsKey("any") && (o["any"] is not JsonArray || clauses.Count == 0))
            || (o.ContainsKey("rows") && (o["rows"] is not JsonArray || rowClauses.Count == 0))
            || clauses.Count + rowClauses.Count > DuplicateGuard.MaxClauses)
            throw WriteRejected.Bad(shape);
        var allow = new List<string>();
        if (o.ContainsKey("allow"))
        {
            if (o["allow"] is not JsonArray a || a.Count is < 1 or > DuplicateGuard.MaxAllowed) throw WriteRejected.Bad(shape);
            foreach (var x in a)
            {
                if (x is not JsonValue xv || !xv.TryGetValue(out string? s) || !Guid.TryParseExact(s, "D", out var id) || id == Guid.Empty)
                    throw WriteRejected.Bad(shape);
                allow.Add(id.ToString("D"));
            }
        }
        var any = new List<IReadOnlyList<GuardTerm>>(clauses.Count);
        var rows = new List<GuardRows>(rowClauses.Count);
        try
        {
            foreach (var clause in clauses)
            {
                if (clause is not JsonArray terms || terms.Count is < 1 or > DuplicateGuard.MaxTerms) throw WriteRejected.Bad(shape);
                var parsed = new List<GuardTerm>(terms.Count);
                foreach (var t in terms)
                {
                    if (t is not JsonValue tv || !tv.TryGetValue(out string? text)) throw WriteRejected.Bad(shape);
                    parsed.Add(GuardTerm.Parse(text));
                }
                any.Add(parsed);
            }
            foreach (var clause in rowClauses) rows.Add(RowsClause(clause, shape));
        }
        catch (ArgumentException e) { throw WriteRejected.Bad(e.Message); }
        return new DuplicateGuard(any) { Allow = allow.Distinct().ToList(), Rows = rows };
    }

    /// <summary>One <c>rows</c> clause (D66): header terms as in <c>any</c> (header fields only), positional column lists of
    /// one length, each with at least one required column (a tuple of optional columns only could match every row).</summary>
    private static GuardRows RowsClause(JsonNode? node, string shape)
    {
        if (node is not JsonObject c || c.Any(p => p.Key is not ("header" or "sections"))
            || c["sections"] is not JsonObject sections || sections.Count is < 1 or > DuplicateGuard.MaxSections)
            throw WriteRejected.Bad(shape);
        var header = new List<GuardTerm>();
        if (c.ContainsKey("header"))
        {
            if (c["header"] is not JsonArray terms || terms.Count > DuplicateGuard.MaxTerms) throw WriteRejected.Bad(shape);
            foreach (var t in terms)
            {
                if (t is not JsonValue tv || !tv.TryGetValue(out string? text)) throw WriteRejected.Bad(shape);
                var term = GuardTerm.Parse(text);
                if (term.Column is not null)
                    throw new ArgumentException($"_duplicateGuard.rows: a header term names a header field, got '{text}' (columns go in 'sections')");
                header.Add(term);
            }
        }
        var lists = new List<KeyValuePair<string, IReadOnlyList<GuardColumn>>>(sections.Count);
        foreach (var (section, cols) in sections)
        {
            ReadService.ValidateIdentifier(section, "_duplicateGuard.rows section");
            if (section.Contains('.')) throw new ArgumentException($"_duplicateGuard.rows: a section is a plain name, got '{section}'");
            if (cols is not JsonArray a || a.Count is < 1 or > DuplicateGuard.MaxTerms) throw WriteRejected.Bad(shape);
            var columns = new List<GuardColumn>(a.Count);
            foreach (var x in a)
            {
                if (x is not JsonValue xv || !xv.TryGetValue(out string? text)) throw WriteRejected.Bad(shape);
                var column = GuardColumn.Parse(text);
                if (columns.Any(k => k.Name == column.Name))
                    throw new ArgumentException($"_duplicateGuard.rows: '{section}' names '{column.Name}' twice");
                columns.Add(column);
            }
            if (columns.All(k => k.Optional))
                throw new ArgumentException($"_duplicateGuard.rows: '{section}' needs at least one required (non-'?') column");
            if (lists.Count > 0 && lists[0].Value.Count != columns.Count)
                throw new ArgumentException($"_duplicateGuard.rows: the column lists are positional and must have one length — "
                                            + $"'{lists[0].Key}' has {lists[0].Value.Count}, '{section}' has {columns.Count}");
            lists.Add(new(section, columns));
        }
        return new GuardRows(header, lists);
    }

    private static bool Flag(JsonNode? value, string key) =>
        value is JsonValue v && v.TryGetValue(out bool b) ? b : throw WriteRejected.Bad($"'{key}' must be true or false");

    private static FillBasis Basis(JsonNode? value)
    {
        const string shape = "'_fillFromBasis' must be { \"docType\": \"<document>\", \"ref\": \"<GUID>\"[, \"verify\": { \"<section>\": [\"<column>\", …] }] }";
        if (value is not JsonObject o || o.Count is < 2 or > 3 || (o.Count == 3 && !o.ContainsKey("verify")) ||
            o["docType"] is not JsonValue dv || !dv.TryGetValue(out string? docType) ||
            o["ref"] is not JsonValue rv || !rv.TryGetValue(out string? id) || !Guid.TryParse(id, out _))
            throw WriteRejected.Bad(shape);
        var verify = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        try
        {
            ReadService.ValidateIdentifier(docType, "_fillFromBasis.docType");
            if (o.ContainsKey("verify"))
            {
                var vn = o["verify"];
                if (vn is not JsonObject vo || vo.Count == 0) throw WriteRejected.Bad(shape);
                foreach (var (section, cols) in vo)
                {
                    ReadService.ValidateIdentifier(section, "_fillFromBasis.verify");
                    if (cols is not JsonArray arr || arr.Count == 0) throw WriteRejected.Bad(shape);
                    var names = new List<string>(arr.Count);
                    foreach (var c in arr)
                    {
                        if (c is not JsonValue cv || !cv.TryGetValue(out string? col)) throw WriteRejected.Bad(shape);
                        ReadService.ValidateIdentifier(col, "_fillFromBasis.verify column");
                        names.Add(col);
                    }
                    verify[section] = names;
                }
            }
        }
        catch (ArgumentException e) { throw WriteRejected.Bad(e.Message); }
        var basis = new FillBasis(docType, id.ToLowerInvariant());
        return verify.Count == 0 ? basis : basis with { Verify = verify };
    }

    private static void AddSection(List<KeyValuePair<string, IReadOnlyList<JsonObject>>> tabular, string name, JsonNode? rows)
    {
        if (rows is not JsonArray array)
            throw WriteRejected.Bad($"tabular section '{name}' must be an array of row objects");
        if (tabular.Any(t => t.Key == name))
            throw WriteRejected.Bad($"tabular section '{name}' is given twice");
        var list = new List<JsonObject>(array.Count);
        foreach (var row in array)
            list.Add(row as JsonObject ?? throw WriteRejected.Bad($"tabular section '{name}': every row must be an object"));
        tabular.Add(new(name, list));
    }

    private static string Text(JsonNode value, string key) =>
        value is JsonValue v && v.TryGetValue(out string? s) ? s
        : value is JsonValue n && (n.TryGetValue(out long _) || n.TryGetValue(out decimal _)) ? n.ToJsonString()
        : throw WriteRejected.Bad($"'{key}' must be a string");

    /// <summary>
    /// <c>yyyy-MM-dd</c> or <c>yyyy-MM-ddTHH:mm:ss</c>; anything after the seconds (fraction,
    /// zone) is ignored, as the old parser did by position (main.os:15496). Null when neither.
    /// </summary>
    public static DateTime? ParseDate(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        s = s.Trim();
        string head = s.Length >= 19 && (s[10] == 'T' || s[10] == ' ') ? s[..19].Replace(' ', 'T')
                    : s.Length == 10 ? s
                    : "";
        return DateTime.TryParseExact(head, new[] { "yyyy-MM-dd", "yyyy-MM-ddTHH:mm:ss" }, CultureInfo.InvariantCulture,
                                      DateTimeStyles.None, out var d) ? d : null;
    }
}
