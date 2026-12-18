using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Nodes;
using OneC.Interop;
using OneC.Sessions;

namespace OneC.Host;

/// <summary>The old create response (main.os:16994) plus the session that did it.</summary>
public sealed record DocumentCreated(
    string Document,
    string? RequestedDocument,
    string Id,
    string? Number,
    DateTime Date,
    bool Posted,
    bool Created,
    bool Idempotent,
    IReadOnlyList<WriteDiagnostic> Diagnostics,
    int SessionId)
{
    /// <summary>Catalog items this write created together with the document (GPT order 6).</summary>
    public IReadOnlyList<CreatedRef> CreatedRefs { get; init; } = Array.Empty<CreatedRef>();

    /// <summary>The <see cref="CreatedRefs"/> were read back from the document (a lost answer) and some spot gave no
    /// verified card: the list is not everything the write created.</summary>
    public bool CreatedRefsIncomplete { get; init; }

    /// <summary>Existing cards the body's find-or-create specs resolved to: reused by this write, or recovered from the
    /// document when created and reused cannot be told (D59). Never in <see cref="CreatedRefs"/>.</summary>
    public IReadOnlyList<ResolvedRef> ResolvedRefs { get; init; } = Array.Empty<ResolvedRef>();
}

/// <summary>
/// A <c>document.validate</c> answer (write v2 preflight, WRITE_V2_CONTRACT §12.9). <see cref="Valid"/> = the same body
/// sent to <c>document.create</c> now would pass every check the host makes before 1C's own <c>Записать</c>; it is NOT
/// a promise that 1C writes or posts it (<see cref="PostingChecked"/> is always false). <see cref="ExistingId"/> = this
/// body's marker is already on a document: a create would return it, nothing new.
/// </summary>
public sealed record DocumentValidated(
    bool Valid,
    string Document,
    string? ExistingId,
    string? ExistingNumber,
    IReadOnlyList<WriteDiagnostic> Diagnostics)
{
    public bool PostingChecked => false;
}

/// <summary>The old PUT response (main.os:17392): posted is read from what was written, not intended.</summary>
public sealed record DocumentUpdated(string Id, bool Posted, bool WasPosted, IReadOnlyList<WriteDiagnostic> Diagnostics, int SessionId);

/// <summary>1C refused the write itself (Записать raised). Nothing was written: a posting write is one transaction.</summary>
public sealed class DocumentWriteFailed : Exception
{
    public OneCException OneC { get; }
    public string Document { get; }
    public string WriteMode { get; }
    public IReadOnlyList<WriteDiagnostic> Diagnostics { get; }

    public DocumentWriteFailed(OneCException oneC, string document, string writeMode, string userMessages,
                               IReadOnlyList<WriteDiagnostic> diagnostics)
        : base(userMessages.Length == 0 ? oneC.Message : $"{oneC.Message} | [1С] {userMessages}", oneC)
    {
        OneC = oneC;
        Document = document;
        WriteMode = writeMode;
        Diagnostics = diagnostics;
    }
}

/// <summary>
/// Creates a document from the old adapter's body (D38): same keys, same markers, same
/// response — without the old write quirks. In order:
/// <list type="number">
/// <item>parse and check the body before any COM call (<see cref="DocumentWriteBody"/>);</item>
/// <item>idempotency: an active document whose Комментарий carries <c>&lt;marker&gt;:</c> is returned as is — deletion-marked ones never count (Q5);</item>
/// <item>convert every value by the field's type: exact references (<see cref="RefResolver"/>), strict dates and numbers, strings never guessed to be dates (Q12), too-long strings refused instead of cut;</item>
/// <item>fill only what the payload left empty: ВидОперации of a sales/purchase document from its rows, the organisation's / counterparty's bank account when there is a single answer — never a value the caller sent (Q4);</item>
/// <item>refuse the document when any value could not be converted, before creating it;</item>
/// <item>one <c>Записать</c>: posting or not, no exchange mode (Q1), no draft left behind by a failed post (Q7), no second post attempt against a document found by number (Q8);</item>
/// <item>answer from the written object itself, not a lookup by number (Q9).</item>
/// </list>
/// </summary>
public sealed class DocumentWriter
{
    /// <summary>
    /// Two creates with the same marker must not both miss the lookup and both write. Striped
    /// by (base, marker): bounded, and a marker always maps to the same stripe in this host.
    /// </summary>
    internal static readonly SemaphoreSlim[] MarkerStripes = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    internal static readonly object Invalid = new();

    private readonly WriteService _writes;

    public DocumentWriter(WriteService writes) => _writes = writes;

    /// <param name="firstAttempt">The cloud proved no earlier attempt of this write could have created anything (the
    /// module's <c>firstAttempt</c>): a miss in the date window is then final. Otherwise the whole table is read on a miss.</param>
    /// <remarks>A live command's start deadline is the request's <c>startBy</c> (<see cref="WriteWait.StartBy"/>): waiting
    /// for the stripe, gate or session past it is Busy (never started).</remarks>
    public DocumentCreated Create(string baseName, string docType, JsonObject body, bool post, CancellationToken ct = default,
                                  bool firstAttempt = false)
    {
        ReadService.ValidateIdentifier(docType, nameof(docType));
        var parsed = DocumentWriteBody.Parse(body, _writes.CommentPrefix);
        var stripe = parsed.IdempotencyMarker is { } m
            ? MarkerStripes[(uint)StringComparer.Ordinal.GetHashCode(baseName.ToLowerInvariant() + "|" + m) % (uint)MarkerStripes.Length]
            : null;

        // W3: stripe + gate + session share one wait budget, and a deadline before the start is Busy.
        var waitUntil = WriteWait.Budget(_writes.GateTimeout);
        if (stripe is not null) WriteWait.EnterStripe(stripe, parsed.IdempotencyMarker!, waitUntil, ct);
        try
        {
            return _writes.RunGated(baseName, post ? WriteKind.Post : WriteKind.Create, ct,
                                    ctx => Atomic(ctx, parsed, () => CreateIn(ctx, docType, parsed, post, firstAttempt)), waitUntil);
        }
        finally { stripe?.Release(); }
    }

    /// <summary>
    /// GPT order 6: a body that asks for catalog items to be created (a new product card, a bank account) is written in
    /// one 1C transaction — the cards and the document land together or not at all. Before, a document refused after
    /// its card was made left the card behind, and the retry (same frozen body, <c>СоздатьНовый</c>) made a second one.
    /// A body that creates nothing is written as before. A rollback that fails leaves the session's state unknown: it
    /// is then session-fatal (the pool closes it), never reused with a transaction possibly open.
    /// </summary>
    private static T Atomic<T>(SessionContext ctx, DocumentWriteBody body, Func<T> work)
    {
        if (!body.Header.Any(h => RefResolver.AsksToCreate(h.Value)) && !body.Tabular.Any(s => s.Value.Any(RefResolver.AsksToCreate)))
            return work();
        QueryKit.Release(Dispatch.Call(ctx.Connection, "НачатьТранзакцию", ctx.Error));
        T result;
        try { result = work(); }
        catch (Exception e)
        {
            try
            {
                if (Dispatch.Call(ctx.Connection, "ТранзакцияАктивна", ctx.Error) is true)
                    QueryKit.Release(Dispatch.Call(ctx.Connection, "ОтменитьТранзакцию", ctx.Error));
            }
            catch (Exception rb)
            {
                throw new OneCException($"rollback failed after '{e.Message}': {rb.Message}")
                {
                    Layer = OneCLayer.Host, Operation = "Create", BaseName = ctx.Base.Name, IsSessionFatal = true, OriginalException = e
                };
            }
            throw;
        }
        try { QueryKit.Release(Dispatch.Call(ctx.Connection, "ЗафиксироватьТранзакцию", ctx.Error)); }
        catch (Exception commit)
        {
            throw CommitFailed(commit, ctx.Base.Name,
                               () => Dispatch.Call(ctx.Connection, "ТранзакцияАктивна", ctx.Error) is true,
                               () => QueryKit.Release(Dispatch.Call(ctx.Connection, "ОтменитьТранзакцию", ctx.Error)));
        }
        return result;
    }

    /// <summary>
    /// GPT P1 (fence archive review): a commit that throws may or may not have landed. Only a transaction still active
    /// and rolled back here proves nothing was written (a plain failure). Anything else — not active any more, or the
    /// check or the rollback failing too — is left to the marker search: retryable with the write started, which the
    /// module holds as <c>uncertain</c>. The session is retired either way, never reused.
    /// </summary>
    internal static OneCException CommitFailed(Exception commit, string baseName, Func<bool> transactionActive, Action rollback)
    {
        bool rolledBack = false;
        try
        {
            if (transactionActive())
            {
                rollback();
                rolledBack = true;
            }
        }
        catch { /* unknown: the session is retired and the marker search decides */ }
        return new OneCException(rolledBack
            ? $"commit failed and was rolled back, nothing was written: {commit.Message}"
            : $"commit failed, the outcome is unknown (the marker search decides): {commit.Message}")
        {
            Layer = OneCLayer.Host, Operation = "Create", BaseName = baseName, IsSessionFatal = true,
            IsRetryable = !rolledBack, OriginalException = commit
        };
    }

    /// <summary>
    /// Write v2 preflight (<c>document.validate</c>, WRITE_V2_CONTRACT §12.9): the body goes through every step of
    /// <see cref="Create"/> — schema, types, references, owners, the marker, the business duplicate guard, the basis fill
    /// and its verify, 1C's own <c>ПроверитьЗаполнение</c> — on an object that is never written. Nothing is created: a
    /// catalog item the write would create is reported (INFO <c>would_create</c>), not made. Gated like a create, so it
    /// sees the base as the next write would, and never runs inside one.
    /// </summary>
    public DocumentValidated Validate(string baseName, string docType, JsonObject body, CancellationToken ct = default)
    {
        ReadService.ValidateIdentifier(docType, nameof(docType));
        try
        {
            var parsed = DocumentWriteBody.Parse(body, _writes.CommentPrefix);
            var r = _writes.RunGated(baseName, WriteKind.Create, ct,
                                     ctx => CreateIn(ctx, docType, parsed, post: false, firstAttempt: false, dryRun: true),
                                     WriteWait.Budget(_writes.GateTimeout));
            return new DocumentValidated(true, r.Document, r.Idempotent ? r.Id : null, r.Idempotent ? r.Number : null, r.Diagnostics);
        }
        catch (WriteRejected e) when (!e.InFlight)
        {
            var diagnostics = e.Diagnostics.Count > 0
                ? e.Diagnostics
                : new[] { new WriteDiagnostic("write_refused", WriteDiagnostic.Error, null, e.Message) };
            return new DocumentValidated(false, docType, null, null, diagnostics);
        }
    }

    private DocumentCreated CreateIn(SessionContext ctx, string requested, DocumentWriteBody body, bool post, bool firstAttempt,
                                     bool dryRun = false)
    {
        string name = DocumentSchemas.ResolveBankAlias(ctx, requested);
        string? requestedName = name == requested ? null : requested;
        var schema = WriteSchemas.Get(ctx, name);
        if (!schema.Attributes.ContainsKey(DocumentWriteBody.CommentField))
            throw WriteRejected.Bad($"{name} has no '{DocumentWriteBody.CommentField}' attribute to carry the AIBA marker");

        var diagnostics = new List<WriteDiagnostic>(body.Diagnostics);
        using var scope = new ComScope();

        // W1: the pre-create check reads the body date ±1 day first (a retry carries the same date). A miss there is
        // final only on a proven first attempt: a document an earlier attempt wrote may since have been re-dated in 1C.
        if (body.IdempotencyMarker is { } marker)
        {
            var existing = FindByMarker(ctx, scope, name, marker, diagnostics, body.Date, out int deleted);
            if (existing is null && !firstAttempt) existing = FindByMarker(ctx, scope, name, marker, diagnostics, around: null, out deleted);
            // A retry whose first answer was lost: the cards it created landed with the document, which still holds them.
            if (existing is not null)
            {
                var recovered = CreatedRefSpots.Read(ctx, scope, name, existing.Id, CreatedRefSpots.Of(body));
                return existing with
                {
                    RequestedDocument = requestedName,
                    CreatedRefs = recovered.Refs,
                    CreatedRefsIncomplete = !recovered.Complete,
                    ResolvedRefs = recovered.Resolved
                };
            }
            // Q5: this write's own document, marked for deletion in 1C — an accountant may have done that on purpose, so
            // it is never re-created by a retry. Rebuilding it is a new send from AIBA (a new key, so a new marker).
            if (deleted > 0)
            {
                diagnostics.Add(new WriteDiagnostic("marker_document_deleted", WriteDiagnostic.Error, DocumentWriteBody.CommentField,
                                                    $"{deleted} deletion-marked document(s) carry '{marker}'; not re-created — send it again from AIBA to rebuild it"));
                Reject(diagnostics, "stop the write");
            }
        }

        // The business duplicate check comes before any value is resolved for real: resolving may create catalog items
        // (a counterparty, a contract), and a refused duplicate must leave nothing behind (GPT round 2, P1).
        if (body.DuplicateGuard is { } guard) CheckBusinessDuplicate(ctx, scope, name, schema, guard, body, IsV2(body), diagnostics);

        var resolver = new RefResolver(ctx, scope, diagnostics)
        {
            PinnedIdsFinal = IsV2(body), DocumentTable = "Документ." + name, DocumentDate = body.Date, DryRun = dryRun
        };
        var header = new Dictionary<string, object?>(StringComparer.Ordinal);
        // _strict (write v2): what the document does not have is an error — the module built the body
        // from this base's metadata, so a missing field means the metadata it used is wrong.
        string unknown = body.Strict ? WriteDiagnostic.Error : WriteDiagnostic.Warn;
        string ignored = body.Strict ? "refused (_strict)" : "ignored";
        foreach (var (field, value) in body.Header.OrderBy(h => Order(h.Key)))
        {
            if (schema.Attribute(field) is not { } type)
            {
                // The other generation's half of a pair the cloud sends for both: expected, so no warning.
                if (!body.Strict && DocumentSchemas.IsCrossVersionField(field)) continue;
                diagnostics.Add(new WriteDiagnostic("unknown_attribute", unknown, field, $"{name} has no attribute '{field}'; {ignored}"));
                continue;
            }
            header[field] = Convert(field, type, value, OwnerHint(field, null, header), resolver, diagnostics,
                                    fit: body.FitText.Contains(field));
            // Converted first (Order): the history a later reference may consult is this organization's only.
            if (field == "Организация" && resolver.IsFilledRef(header[field])) resolver.DocumentOrganization = header[field];
        }

        var sections = new List<(string Name, List<Dictionary<string, object?>> Rows)>();
        foreach (var (section, rows) in body.Tabular)
        {
            if (!schema.Tabular.TryGetValue(section, out var ts))
            {
                diagnostics.Add(new WriteDiagnostic("unknown_tabular_section", unknown, section, $"{name} has no tabular section '{section}'; {ignored}"));
                continue;
            }
            var converted = new List<Dictionary<string, object?>>(rows.Count);
            for (int i = 0; i < rows.Count; i++)
            {
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                foreach (var (column, value) in rows[i].OrderBy(c => Order(c.Key)))
                {
                    if (value is null || column.Equals("LineNumber", StringComparison.OrdinalIgnoreCase)) continue;
                    string where = $"{section}[{i}].{column}";
                    // A 1.3 base names the 3.0 column differently (СчетУчета → СчетУчетаБУ): same column, same value.
                    var src = rows[i];
                    string? target = DocumentSchemas.ColumnFor(column, ts.Columns.ContainsKey, c => row.ContainsKey(c) || src.ContainsKey(c));
                    if (target is null)
                    {
                        diagnostics.Add(new WriteDiagnostic("unknown_tabular_column", unknown, where, $"no column '{column}'; {ignored}"));
                        continue;
                    }
                    var type = ts.Columns[target];
                    if (target != column)
                        diagnostics.Add(new WriteDiagnostic("column_alias", WriteDiagnostic.Info, where, $"'{column}' written to '{target}'"));
                    row[target] = Convert(where, type, value, OwnerHint(target, row, header), resolver, diagnostics);
                }
                converted.Add(row);
            }
            sections.Add((section, converted));
        }

        // _autofill:false (write v2): the module decided every field; the host guesses none. After
        // Заполнить(Основание) the configuration filled the rest, so no host guess may overwrite it either.
        if (body.Autofill && body.FillFromBasis is null) FillEmpty(name, schema, header, sections, resolver, diagnostics);
        else diagnostics.Add(new WriteDiagnostic("autofill_off", WriteDiagnostic.Info, null,
                                                 body.FillFromBasis is null ? "_autofill:false — no field filled by the host" : "filled from the basis — no host guess"));

        Reject(diagnostics, "could not be used");

        var obj = scope.Track(Dispatch.Call(QueryKit.Manager(ctx, scope, "Документы", name), "СоздатьДокумент", ctx.Error), "new " + name);
        if (body.FillFromBasis is { } basis)
        {
            // The date first: fill handlers read it (VAT rate, accounting policy of the period).
            Dispatch.Set(obj, "Дата", body.Date, ctx.Error);
            FillFrom(ctx, scope, obj, name, basis, diagnostics);
            // An order written without a currency passes the gap on to its realization.
            if (body.Autofill)
                FillCurrency(schema, header, resolver, diagnostics,
                             f => Dispatch.Get(obj, f, ctx.Error) is var v && OneCValue.IsCom(v) ? scope.Track(v, f) : v);
        }
        Dispatch.Set(obj, "Дата", body.Date, ctx.Error);
        if (body.Number is { } number) Dispatch.Set(obj, "Номер", number, ctx.Error);
        Dispatch.Set(obj, DocumentWriteBody.CommentField, body.Comment, ctx.Error);
        foreach (var (field, value) in header) Set(ctx, obj, field, value, field, diagnostics);
        foreach (var (section, rows) in sections)
        {
            var table = scope.Track(Dispatch.Get(obj, section, ctx.Error), section);
            // A verified section keeps what 1C filled (accounts, units, write-off method, …): the payload's rows only
            // prove it is the same shipment. Any difference refuses the write — nothing is half-taken.
            if (body.FillFromBasis?.Verify.TryGetValue(section, out var columns) == true)
            {
                VerifyBasisRows(ctx, table, section, rows, columns, body.FillFromBasis, diagnostics);
                Reject(diagnostics, "do not match what 1C filled from the basis");
                continue;
            }
            // After Заполнить(Основание) a section the payload gives replaces what 1C filled — never both.
            if (body.FillFromBasis is not null) Dispatch.Call(table, "Очистить", ctx.Error);
            for (int i = 0; i < rows.Count; i++)
            {
                using var rs = new ComScope();
                var line = rs.Track(Dispatch.Call(table, "Добавить", ctx.Error), section + " row");
                foreach (var (column, value) in rows[i]) Set(ctx, line, column, value, $"{section}[{i}].{column}", diagnostics);
            }
        }
        // A section the module asked to verify but sent no rows of: nothing to prove the fill against.
        foreach (var section in body.FillFromBasis?.Verify.Keys ?? Enumerable.Empty<string>())
            if (!sections.Any(s => s.Name == section))
                diagnostics.Add(new WriteDiagnostic("basis_verify_rows_missing", WriteDiagnostic.Error, "_fillFromBasis.verify." + section,
                                                    $"'{section}' is to be verified but the payload has no rows of it"));
        Reject(diagnostics, "were changed by 1C on the way in or could not be verified");

        if (dryRun)
        {
            CheckFilling(ctx, obj, name, diagnostics);
            return new DocumentCreated(name, requestedName, "", body.Number, body.Date, Posted: false, Created: false,
                                       Idempotent: false, diagnostics, ctx.SessionId);
        }

        // Dev only (AIBA_HOST_FAULTS=1): a write that hangs after it started, then lands late or is refused.
        if (HostFaults.TakeWriteHang(ctx.Base.Name) is { Ms: > 0 } fault)
        {
            Thread.Sleep(fault.Ms);
            if (fault.Fail)
            {
                // With the diagnostics so far: a card made in this write shows its GUID (explicit_create), to prove it was rolled back.
                diagnostics.Add(new WriteDiagnostic("dev_fault", WriteDiagnostic.Error, null, $"the write hung {fault.Ms} ms inside 1C and was refused"));
                Reject(diagnostics, "dev fault");
            }
        }
        WriteObject(ctx, obj, name, post ? "Проведение" : "Запись", diagnostics);

        var r = scope.Track(Dispatch.Get(obj, "Ссылка", ctx.Error), "Ссылка");
        string id = OneCValue.RefGuid(r, ctx)
            ?? throw OneCException.Host("written document has no readable reference", ctx.Error, "Create", name);
        string? written = Dispatch.GetString(obj, "Номер", ctx.Error)?.Trim();
        if (body.Number is { } asked && !string.Equals(asked.Trim(), written, StringComparison.Ordinal))
            diagnostics.Add(new WriteDiagnostic("number_changed_by_1c", WriteDiagnostic.Warn, "Номер", $"asked '{asked}', 1C wrote '{written}'"));
        return new DocumentCreated(name, requestedName, id, written, System.Convert.ToDateTime(Dispatch.Get(obj, "Дата", ctx.Error)),
                                   Dispatch.GetBool(obj, "Проведен", ctx.Error), Created: true, Idempotent: false,
                                   diagnostics, ctx.SessionId) { CreatedRefs = resolver.Created.ToArray(), ResolvedRefs = resolver.Resolved.ToArray() };
    }

    /// <summary>
    /// A write v2 body (the onec module built it from the mirror): <c>_strict</c>, <c>_autofill:false</c> or a
    /// module marker token. Its pinned ids are final (W2, <see cref="RefResolver.PinnedIdsFinal"/>).
    /// </summary>
    internal static bool IsV2(DocumentWriteBody body) => body.Strict || !body.Autofill || Markers.IsToken(body.IdempotencyMarker);

    /// <summary>
    /// <c>_fillFromBasis</c> (write v2): the configuration's own <c>Заполнить(Основание)</c> on the new
    /// object before the payload's fields — how a счёт-фактура takes its rows, sums and VAT from the sale
    /// or receipt it belongs to (the old adapter did this for every СФ). The basis must exist; a basis
    /// the configuration cannot fill from is a refusal with 1C's own message, nothing written.
    /// </summary>
    private void FillFrom(SessionContext ctx, ComScope scope, object obj, string name, FillBasis basis, List<WriteDiagnostic> diagnostics)
    {
        var basisObj = _writes.LoadByRef(ctx, scope, basis.DocType, basis.Ref, "FillFromBasis");
        var basisRef = scope.Track(Dispatch.Get(basisObj, "Ссылка", ctx.Error), "basis Ссылка");
        try { Dispatch.Call(obj, "Заполнить", ctx.Error, basisRef); }
        catch (OneCException e) when (e.Layer == OneCLayer.Runtime)
        {
            throw new WriteRejected($"{name} could not be filled from {basis.DocType} {basis.Ref}: {e.Message}", unprocessable: true,
                                    new[] { new WriteDiagnostic("fill_from_basis_failed", WriteDiagnostic.Error, "_fillFromBasis", e.Message) });
        }
        diagnostics.Add(new WriteDiagnostic("filled_from_basis", WriteDiagnostic.Info, "_fillFromBasis", $"{basis.DocType} {basis.Ref}"));
    }

    /// <summary>
    /// <c>_fillFromBasis.verify</c>: the rows 1C filled into <paramref name="section"/> must hold what the payload's rows
    /// hold on <paramref name="columns"/>. The payload's non-number columns are the key, its number columns are summed
    /// per key — a fill that joins two rows of one item (or keeps them apart) still matches, a changed item, quantity or
    /// sum does not. 1C's rows stay (their accounts, units, write-off method are the configuration's); any difference
    /// is an ERROR, so a basis edited since the payload was built refuses the write instead of booking what nobody sent.
    /// </summary>
    private static void VerifyBasisRows(SessionContext ctx, object table, string section, List<Dictionary<string, object?>> rows,
                                        IReadOnlyList<string> columns, FillBasis basis, List<WriteDiagnostic> diagnostics)
    {
        string where = "_fillFromBasis.verify." + section;
        for (int i = 0; i < rows.Count; i++)
        {
            var missing = columns.Where(c => !rows[i].ContainsKey(c)).ToList();
            if (missing.Count > 0)
            {
                diagnostics.Add(new WriteDiagnostic("basis_verify_column_missing", WriteDiagnostic.Error, $"{section}[{i}]",
                                                    $"the row names no {string.Join(", ", missing)} to verify against {basis.DocType}"));
                return;
            }
        }
        var numbers = columns.Where(c => rows.Any(r => r[c] is decimal)).ToHashSet(StringComparer.Ordinal);
        var sent = BasisTotals(ctx, columns, numbers, rows.Select(r => (Func<string, object?>)(c => r[c])));
        int n = Dispatch.CallInt(table, "Количество", ctx.Error);
        var lines = new List<Func<string, object?>>(n);
        using var rs = new ComScope();
        for (int i = 0; i < n; i++)
        {
            var line = rs.Track(Dispatch.Call(table, "Получить", ctx.Error, i), section + " row");
            lines.Add(c => Dispatch.Get(line, c, ctx.Error) is var v && OneCValue.IsCom(v) ? rs.Track(v, c) : v);
        }
        var filled = BasisTotals(ctx, columns, numbers, lines);
        var diff = BasisDiff(sent, filled);
        if (diff.Count == 0)
        {
            diagnostics.Add(new WriteDiagnostic("basis_rows_verified", WriteDiagnostic.Info, where,
                                                $"{n} row(s) filled from {basis.DocType} match the payload's {rows.Count} on {string.Join(", ", columns)}"));
            return;
        }
        diagnostics.Add(new WriteDiagnostic("basis_rows_differ", WriteDiagnostic.Error, where,
            $"{basis.DocType} {basis.Ref} filled {n} row(s), the payload has {rows.Count}; {string.Join("; ", diff.Take(3))}"));
    }

    /// <summary>Rows on <paramref name="columns"/>: key = the non-number cells, value = each number column's sum. PURE
    /// but for the GUID read of a reference.</summary>
    internal static SortedDictionary<string, SortedDictionary<string, decimal>> BasisTotals(
        SessionContext? ctx, IReadOnlyList<string> columns, IReadOnlySet<string> numbers, IEnumerable<Func<string, object?>> rows)
    {
        var totals = new SortedDictionary<string, SortedDictionary<string, decimal>>(StringComparer.Ordinal);
        foreach (var get in rows)
        {
            string key = string.Join(" | ", columns.Where(c => !numbers.Contains(c)).Select(c => c + "=" + BasisCell(ctx, get(c))));
            if (!totals.TryGetValue(key, out var sums)) totals[key] = sums = new SortedDictionary<string, decimal>(StringComparer.Ordinal);
            foreach (var c in columns.Where(numbers.Contains))
                sums[c] = sums.GetValueOrDefault(c) + (get(c) is { } v and not DBNull ? System.Convert.ToDecimal(v, CultureInfo.InvariantCulture) : 0m);
        }
        return totals;
    }

    /// <summary>What differs between the payload's totals and 1C's, one line per key. PURE.</summary>
    internal static List<string> BasisDiff(SortedDictionary<string, SortedDictionary<string, decimal>> sent,
                                           SortedDictionary<string, SortedDictionary<string, decimal>> filled)
    {
        static string Sums(SortedDictionary<string, decimal> s) =>
            string.Join(", ", s.Select(kv => $"{kv.Key}={kv.Value.ToString("0.############", CultureInfo.InvariantCulture)}"));
        var diff = new List<string>();
        foreach (var key in sent.Keys.Union(filled.Keys).OrderBy(k => k, StringComparer.Ordinal))
        {
            bool a = sent.TryGetValue(key, out var s), b = filled.TryGetValue(key, out var f);
            if (a && b && s!.Count == f!.Count && s.All(kv => f.TryGetValue(kv.Key, out var v) && v == kv.Value)) continue;
            diff.Add($"[{key}] payload: {(a ? Sums(s!) : "none")}, 1C: {(b ? Sums(f!) : "none")}");
        }
        return diff;
    }

    internal static string BasisCell(SessionContext? ctx, object? v) => v switch
    {
        null or DBNull => "",
        string s => s.Trim(),
        bool b => b ? "true" : "false",
        DateTime d => d.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        decimal or double or float or int or long or short or byte =>
            System.Convert.ToDecimal(v, CultureInfo.InvariantCulture).ToString("0.############", CultureInfo.InvariantCulture),
        _ when ctx is not null && OneCValue.IsCom(v) => OneCValue.RefGuid(v, ctx)?.ToLowerInvariant() ?? "?",
        _ => v.ToString() ?? ""
    };

    // ---------------- update ----------------

    /// <summary>
    /// The old PUT (ОбновитьДокумент, main.os:17093), the typed update contract: header fields by the
    /// same conversion as create, references included. Changed (D38): tabular sections are refused
    /// instead of silently ignored (Q25); a value that fails refuses the update instead of a 200 with
    /// <c>updateErrors</c>; a posted document is changed and posted again in ONE write, so a failed
    /// post leaves it exactly as it was (the old unpost-then-post could leave it unposted); no fill
    /// steps run. Ownership (D53): an AIBA-created document may be updated as before; a customer-created
    /// one only by compare-and-set — <paramref name="expected"/> field values and/or
    /// <paramref name="expectedVersion"/> (ВерсияДанных) the caller read — and its Комментарий can never
    /// take the AIBA marker.
    /// </summary>
    /// <param name="post">Post after the change; null keeps the document's posted state.</param>
    /// <param name="autoUnpost">A posted document may be changed only when true (the old guard).</param>
    public DocumentUpdated Update(string baseName, string docType, string id, JsonObject fields, bool? post, bool autoUnpost,
                                  CancellationToken ct = default, JsonObject? expected = null, string? expectedVersion = null)
    {
        ReadService.ValidateIdentifier(docType, nameof(docType));
        if (!Guid.TryParse(id, out _)) throw WriteRejected.Bad($"'{id}' is not a GUID");
        var given = new List<KeyValuePair<string, JsonNode>>();
        string? newComment = null;
        foreach (var (k, v) in fields)
        {
            if (k.StartsWith('_') || v is null) continue;
            if (k == "tabularSections" || v is JsonArray)
                throw WriteRejected.Bad($"'{k}': tabular sections cannot be changed by an update; create a new document (D38)");
            if (k == DocumentWriteBody.CommentField)
                newComment = v is JsonValue cv && cv.TryGetValue(out string? c) ? c : throw WriteRejected.Bad($"'{k}' must be text");
            given.Add(new(k is "Date" or "date" ? "Дата"
                          : k.Equals("Номер", StringComparison.OrdinalIgnoreCase) || k.Equals("number", StringComparison.OrdinalIgnoreCase) ? "Номер"
                          : k, v));
        }

        return _writes.RunGated(baseName, WriteKind.Update, ct, ctx =>
        {
            using var scope = new ComScope();
            var obj = _writes.LoadByRef(ctx, scope, docType, id, "Update");
            bool owned = _writes.IsOwned(ctx, obj);
            bool marked = Markers.IsOwnedComment(newComment, _writes.CommentPrefix);
            if (owned && newComment is not null && !marked)
                throw WriteRejected.Bad($"'{DocumentWriteBody.CommentField}' must keep its AIBA marker ('{_writes.CommentPrefix}…')");
            if (!owned && marked)
                throw WriteRejected.Bad($"'{DocumentWriteBody.CommentField}' must not take an AIBA marker: {docType} {id} was not created by AIBA");
            if (!owned && (expected is null || expected.Count == 0) && expectedVersion is null)
                throw new WriteRejected($"{docType} {id} was not created by AIBA: an update needs 'expected' values or 'expectedVersion' (compare-and-set)",
                                        unprocessable: true,
                                        new[] { new WriteDiagnostic("expected_state_required", WriteDiagnostic.Error, null, "customer-created document") });
            string name = DocumentSchemas.ResolveBankAlias(ctx, docType);
            var schema = WriteSchemas.Get(ctx, name);
            var conflicts = ExpectedState.Conflicts(ctx, obj, expected, expectedVersion,
                                                    f => schema.Attribute(f) is not null || f is "Дата" or "Номер" or "Проведен" or "ПометкаУдаления",
                                                    $"Документ.{name}");
            if (conflicts.Count > 0) throw ExpectedState.Refusal(conflicts);
            bool wasPosted = Dispatch.GetBool(obj, "Проведен", ctx.Error);
            if (wasPosted && !autoUnpost)
                throw new WriteRejected($"{docType} {id} is posted; send autoUnpost=true to change it", unprocessable: true,
                                        new[] { new WriteDiagnostic("requires_unpost", WriteDiagnostic.Error, null, "the document is posted") });

            var diagnostics = new List<WriteDiagnostic>();
            var resolver = new RefResolver(ctx, scope, diagnostics);
            var values = new Dictionary<string, object?>(StringComparer.Ordinal);
            foreach (var (field, value) in given.OrderBy(g => Order(g.Key)))
            {
                FieldType? type = field switch
                {
                    "Дата" => new FieldType(Array.Empty<string>(), false, 0, false, true, false, false),
                    "Номер" => new FieldType(Array.Empty<string>(), true, 0, false, false, false, false),
                    _ => schema.Attribute(field)
                };
                if (type is null)
                {
                    diagnostics.Add(new WriteDiagnostic("unknown_attribute", WriteDiagnostic.Warn, field, $"{docType} has no attribute '{field}'; ignored"));
                    continue;
                }
                values[field] = Convert(field, type, value, OwnerHint(field, null, values), resolver, diagnostics);
            }
            Reject(diagnostics, "could not be used");
            foreach (var (field, value) in values) Set(ctx, obj, field, value, field, diagnostics);
            Reject(diagnostics, "were changed by 1C on the way in");

            bool postAfter = post ?? wasPosted;
            WriteObject(ctx, obj, docType, postAfter ? "Проведение" : wasPosted ? "ОтменаПроведения" : "Запись", diagnostics);
            return new DocumentUpdated(id, postAfter, wasPosted, diagnostics, ctx.SessionId);
        });
    }

    internal static void Reject(List<WriteDiagnostic> diagnostics, string what)
    {
        var errors = diagnostics.Where(d => d.Level == WriteDiagnostic.Error).ToList();
        if (errors.Count > 0)
            throw new WriteRejected($"{errors.Count} value(s) {what}: " +
                                    string.Join("; ", errors.Take(5).Select(e => $"{e.Field}: {e.Message}")),
                                    unprocessable: true, diagnostics);
    }

    // ---------------- idempotency ----------------

    /// <summary>
    /// Write v2 read (<c>document.findByMarker</c>): the active document carrying <paramref name="marker"/>,
    /// or null. Inside the write gate, so it never races a create of the same marker on this host.
    /// With <paramref name="date"/> (the body's date) the date window ±1 day is read first and the full
    /// scan only on a miss there (W1); without it, the full scan.
    /// </summary>
    public DocumentCreated? FindMarker(string baseName, string docType, string marker, CancellationToken ct = default,
                                       DateTime? date = null, IReadOnlyList<RefSpot>? refsAt = null)
    {
        ReadService.ValidateIdentifier(docType, nameof(docType));
        if (!marker.StartsWith("AIBA_", StringComparison.Ordinal) || marker.Any(c => char.IsWhiteSpace(c) || c == ':'))
            throw WriteRejected.Bad($"'{marker}' is not an AIBA marker");
        return _writes.RunGated(baseName, WriteKind.Create, ct, ctx =>
        {
            using var scope = new ComScope();
            string name = DocumentSchemas.ResolveBankAlias(ctx, docType);
            var diagnostics = new List<WriteDiagnostic>();
            var found = (date is null ? null : FindByMarker(ctx, scope, name, marker, diagnostics, date, out _))
                        ?? FindByMarker(ctx, scope, name, marker, diagnostics, around: null, out _);
            // The settlement of a write whose answer was lost: the cards it created are where the body asked for them.
            if (found is null || refsAt is not { Count: > 0 }) return found;
            var recovered = CreatedRefSpots.Read(ctx, scope, name, found.Id, refsAt);
            return found with { CreatedRefs = recovered.Refs, CreatedRefsIncomplete = !recovered.Complete, ResolvedRefs = recovered.Resolved };
        });
    }

    /// <summary>
    /// The newest ACTIVE document whose Комментарий carries <c>&lt;marker&gt;:</c> (the old
    /// НайтиДокументПоМаркеру, main.os:12374, minus its blind spot for deletion-marked ones).
    /// Returned as found: a draft stays a draft — posting it is the caller's call, as before.
    /// </summary>
    /// <summary>
    /// W1: the marker query. <c>ПОДОБНО '%…%'</c> on Комментарий has no index, so without a date bound it reads
    /// the whole document table — on every create, inside the write gate. With <paramref name="around"/> (the
    /// body's date) it reads only <c>[day−1 00:00, day+2 00:00)</c> through the Дата index: a retry of the same
    /// body has the same date, so idempotency is kept. Null = the full scan (explicit findByMarker without a date).
    /// </summary>
    internal static (string Text, DateTime? From, DateTime? To) MarkerQuery(string name, bool token, DateTime? around)
    {
        DateTime? from = around?.Date.AddDays(-1), to = around?.Date.AddDays(2);
        // A token's LIKE also matches its own step tokens (…S1 … S9) of the same type: room for all of them,
        // so the document itself is never pushed out of the window (QA 2026-10-14).
        string text =
            $"ВЫБРАТЬ ПЕРВЫЕ {(token ? 50 : 5)} Т.Ссылка КАК r, Т.Номер КАК n, Т.Дата КАК d, Т.Проведен КАК p, Т.Комментарий КАК c, " +
            $"Т.ПометкаУдаления КАК x ИЗ Документ.{name} КАК Т ГДЕ " + (around is null ? "" : "Т.Дата >= &from И Т.Дата < &to И ") +
            "Т.Комментарий ПОДОБНО &m СПЕЦСИМВОЛ \"~\" " +
            // Active ones first, so deletion-marked ones never push them out of ПЕРВЫЕ.
            "УПОРЯДОЧИТЬ ПО Т.ПометкаУдаления, Т.Дата УБЫВ";
        return (text, from, to);
    }

    /// <param name="deleted">Deletion-marked documents carrying the marker: they never count (Q5), but are reported.</param>
    /// <summary>
    /// <c>_duplicateGuard</c> (WRITE_V2_CONTRACT §12.8): an active document of this type that already matches the module's
    /// rule on this write's own values refuses the write (<c>business_duplicate</c>, nothing written). Runs in the write
    /// gate, after the marker check (AIBA's own earlier attempt was answered there) and BEFORE any value of the write is
    /// resolved for real (GPT round 2, P1): the guard reads its values through a resolver that never creates, so a refused
    /// duplicate leaves no new catalog item behind. A queued write still sees what an accountant booked while it waited.
    /// A term that cannot be asked makes the check unavailable — the write is refused (<c>duplicate_check_unavailable</c>),
    /// never let through unchecked (GPT round 2, P0). A reference 1C does not hold yet cannot be on an existing document,
    /// so its clause cannot match (said, not refused).
    /// </summary>
    private static void CheckBusinessDuplicate(SessionContext ctx, ComScope scope, string name, WriteSchema schema, DuplicateGuard guard,
                                               DocumentWriteBody body, bool pinnedIdsFinal, List<WriteDiagnostic> diagnostics)
    {
        // Its own diagnostics: what the real conversion says about these values, it says again, once.
        var scratch = new List<WriteDiagnostic>();
        var ro = new RefResolver(ctx, scope, scratch)
        {
            PinnedIdsFinal = pinnedIdsFinal, DocumentTable = "Документ." + name, DocumentDate = body.Date, DryRun = true
        };
        var headerValues = new Dictionary<string, GuardValue>(StringComparer.Ordinal);
        GuardValue Read(string field, string attribute, FieldType type, JsonNode? raw, object? ownerHint, out object? value)
        {
            value = null;
            if (raw is null) return GuardValue.None;
            // A contract or an account of a counterparty 1C does not hold yet is new too — never looked up without its
            // owner, which could find a namesake of another counterparty and match on it.
            if (OwnerField(attribute) is { } owner && headerValues.GetValueOrDefault(owner) is GuardValue.NotIn1C) return GuardValue.New;
            int before = scratch.Count;
            value = Convert(field, type, raw, ownerHint, ro, scratch);
            var said = scratch.Skip(before).ToList();
            if (ReferenceEquals(value, Invalid))
                return said.Any(d => d.Code == "would_create") ? GuardValue.New
                     : new GuardValue.Failed(said.FirstOrDefault(d => d.Level == WriteDiagnostic.Error)?.Message ?? "its value could not be read");
            return value switch
            {
                string s when s.Trim().Length == 0 => GuardValue.None,
                _ when OneCValue.IsCom(value) && !ro.IsFilledRef(value) => GuardValue.None,
                _ => new GuardValue.One(value!)
            };
        }

        // Owners first, as the write converts: a contract or an account is looked up within its owner.
        var header = new Dictionary<string, object?>(StringComparer.Ordinal);
        var raw = body.Header.ToDictionary(h => h.Key, h => (JsonNode?)h.Value, StringComparer.Ordinal);
        var wanted = guard.Any.SelectMany(c => c).Concat(guard.Rows.SelectMany(r => r.Header))
                          .Where(t => t.Column is null && t.Field != "Дата").Select(t => t.Field)
                          .Concat(new[] { "Организация", "Контрагент" }).Distinct(StringComparer.Ordinal).OrderBy(Order).ToList();
        foreach (var f in wanted)
        {
            if (schema.Attribute(f) is not { } type) continue;
            headerValues[f] = Read(f, f, type, raw.GetValueOrDefault(f), OwnerHint(f, null, header), out var v);
            header[f] = v;
            if (f == "Организация" && ro.IsFilledRef(v)) ro.DocumentOrganization = v;
        }

        GuardValue Ours(GuardTerm t)
        {
            if (t.Column is null)
                return t.Field == "Дата" ? new GuardValue.One(body.Date) : headerValues.GetValueOrDefault(t.Field) ?? GuardValue.None;
            var rows = body.Tabular.FirstOrDefault(s => s.Key == t.Field).Value;
            if (rows is not { Count: > 0 } || TypeOf(t.Field, t.Column) is not { } type) return GuardValue.None;
            var values = new List<object>();
            bool unknownToOneC = false;
            for (int i = 0; i < rows.Count; i++)
            {
                switch (Read($"{t.Field}[{i}].{t.Column}", t.Column, type, rows[i][t.Column], OwnerHint(t.Column, null, header), out _))
                {
                    case GuardValue.One one:
                        if (!values.Any(x => OneCValue.IsCom(x) && OneCValue.IsCom(one.Value) ? ro.SameRef(x, one.Value) : Equals(x, one.Value)))
                            values.Add(one.Value);
                        break;
                    case GuardValue.NotIn1C: unknownToOneC = true; break;
                    case var other: return other;                       // a row with no value (or an unreadable one): not askable
                }
            }
            // A split payment (rows that disagree): an existing document with any of them matches the term.
            return values.Count switch
            {
                0 => unknownToOneC ? GuardValue.New : GuardValue.None,
                1 => new GuardValue.One(values[0]),
                _ => new GuardValue.AnyOf(values)
            };
        }
        FieldType? TypeOf(string field, string? column) =>
            column is null ? (field == "Дата" ? DateType : schema.Attribute(field))
                           : schema.Tabular.TryGetValue(field, out var ts) ? ts.Columns.GetValueOrDefault(column) : null;

        // D66, rows clauses: per row of each listed section this write fills, per position, read like any other guard value.
        IReadOnlyList<IReadOnlyList<GuardValue>>? RowsOf(GuardRows clause, string section)
        {
            var rows = body.Tabular.FirstOrDefault(s => s.Key == section).Value;
            if (rows is not { Count: > 0 }) return null;
            var columns = clause.Sections.First(s => s.Key == section).Value;
            var types = schema.Tabular.TryGetValue(section, out var ts) ? ts.Columns : null;
            var result = new List<IReadOnlyList<GuardValue>>(rows.Count);
            for (int i = 0; i < rows.Count; i++)
            {
                var cells = new GuardValue[columns.Count];
                for (int k = 0; k < columns.Count; k++)
                {
                    string column = columns[k].Name;
                    // A column this configuration lacks holds nothing to compare; GuardQuery says what that means.
                    cells[k] = types?.GetValueOrDefault(column) is { } type
                        ? Read($"{section}[{i}].{column}", column, type, rows[i][column], OwnerHint(column, null, header), out _)
                        : GuardValue.None;
                }
                result.Add(cells);
            }
            return result;
        }
        var rowsSource = new GuardRowsSource(
            section => schema.Tabular.TryGetValue(section, out var ts) ? ts.Columns : null,
            RowsOf,
            (a, b) => OneCValue.IsCom(a) && OneCValue.IsCom(b) ? ro.SameRef(a, b) : Equals(a, b));

        var plan = GuardQuery(name, guard, Ours, TypeOf, rowsSource);
        var hits = new List<string>();
        var allowed = new List<string>();
        if (plan.Text is { } text)
        {
            var q = QueryKit.NewQuery(ctx, scope, text);
            foreach (var (p, v) in plan.Parameters) QueryKit.SetParameter(ctx, q, p, v);
            var cur = QueryKit.Execute(ctx, scope, q);
            while (cur.CallBool("Следующий", ctx.Error))
            {
                string what = $"№{(cur.Get("n", ctx.Error) as string)?.Trim()} of {System.Convert.ToDateTime(cur.Get("d", ctx.Error)):dd.MM.yyyy}"
                              + (System.Convert.ToBoolean(cur.Get("p", ctx.Error)) ? " (posted)" : " (not posted)");
                using var rs = new ComScope();
                string? id = OneCValue.RefGuid(rs.Track(cur.Get("r", ctx.Error), "Ссылка"), ctx);
                // Only a document the accountant confirmed is let through; any other match still refuses.
                if (id is not null && guard.Allow.Contains(id, StringComparer.OrdinalIgnoreCase)) allowed.Add($"{what} [{id}]");
                else
                {
                    hits.Add(what);
                    // Machine-readable: the exact documents an accountant may confirm as separate (a scoped override).
                    if (id is not null)
                        diagnostics.Add(new WriteDiagnostic("duplicate_match", WriteDiagnostic.Info, null, what) { Ref = id.ToLowerInvariant() });
                }
            }
        }
        if (allowed.Count > 0)
            diagnostics.Add(new WriteDiagnostic("duplicate_guard_allowed", WriteDiagnostic.Info, null,
                $"matches {string.Join(", ", allowed)}, which the sender confirmed as a separate document"));
        if (hits.Count > 0)
        {
            string message = $"{name} {string.Join(", ", hits)} already matches this document on {plan.Asked}; not written — "
                             + "check 1C, and send it again with the accountant's confirmation if it is a separate one";
            diagnostics.Add(new WriteDiagnostic("business_duplicate", WriteDiagnostic.Error, null, message));
            throw new WriteRejected(message, unprocessable: true, diagnostics);
        }
        // A guard value the write itself gets wrong (a reference not found, a malformed date): the write's own error, said
        // exactly as the conversion would have said it — not "the check cannot run".
        if (scratch.Any(d => d.Level == WriteDiagnostic.Error))
        {
            diagnostics.AddRange(scratch.Where(d => d.Level == WriteDiagnostic.Error));
            Reject(diagnostics, "could not be used");
        }
        if (plan.Unavailable.Count > 0)
        {
            string message = $"the duplicate check of this {name} cannot run ({string.Join("; ", plan.Unavailable)}); not written — "
                             + "an unchecked write could book the same payment twice";
            diagnostics.Add(new WriteDiagnostic("duplicate_check_unavailable", WriteDiagnostic.Error, null, message));
            throw new WriteRejected(message, unprocessable: true, diagnostics);
        }
        diagnostics.Add(new WriteDiagnostic("duplicate_guard_clear", WriteDiagnostic.Info, null,
            plan.Text is null
                ? $"no clause can match: this write refers to items 1C does not hold yet ({plan.Unmatchable} clause(s))"
                : $"no active {name} matches {plan.Asked}" + (plan.Unmatchable > 0 ? $" ({plan.Unmatchable} clause(s) refer to items 1C does not hold yet)" : "")));
    }

    /// <summary>What this write holds for one guard term, read without creating anything.</summary>
    internal abstract record GuardValue
    {
        /// <summary>One value (rows that agree are one value).</summary>
        public sealed record One(object Value) : GuardValue;
        /// <summary>Rows that disagree (a split payment): an existing document with any of them matches.</summary>
        public sealed record AnyOf(IReadOnlyList<object> Values) : GuardValue;
        /// <summary>The write has no value for the term: it cannot be asked.</summary>
        public sealed record Absent : GuardValue;
        /// <summary>A reference 1C does not hold yet (the write would create it): no existing document carries it.</summary>
        public sealed record NotIn1C : GuardValue;
        /// <summary>The value could not be read.</summary>
        public sealed record Failed(string Reason) : GuardValue;

        public static readonly GuardValue None = new Absent(), New = new NotIn1C();
    }

    /// <summary>A guard's query (<c>Text</c> null = no clause to ask), what it asks, and why any clause cannot be asked.</summary>
    internal sealed record GuardPlan(string? Text, IReadOnlyList<(string Name, object Value)> Parameters, string Asked,
                                     IReadOnlyList<string> Unavailable, int Unmatchable);

    private static readonly FieldType DateType = new(Array.Empty<string>(), false, 0, false, true, false, false);

    /// <summary>
    /// The query of a <see cref="DuplicateGuard"/>: the active documents matching ALL terms of any clause, at most 3.
    /// No term is ever dropped (that would widen its clause, or with every term gone skip the check): a term the document
    /// lacks (<paramref name="typeOf"/>; except an explicitly optional <c>?Field</c>), that this write has no value for
    /// (<paramref name="ours"/>), or whose mode does not fit the type makes its clause UNAVAILABLE (reason listed). A
    /// clause holding a reference 1C does not have yet cannot match anything (<c>Unmatchable</c>). <c>Text</c> = the askable
    /// clauses only, null when none. Identifiers were validated at parse; values go only as parameters. Pure (tested).
    /// <c>rows</c> clauses (D66, <see cref="AskRows"/>) follow the <c>any</c> ones, read through <paramref name="rowsSource"/>;
    /// without it a rows clause is unavailable, never skipped.
    /// </summary>
    internal static GuardPlan GuardQuery(string document, DuplicateGuard guard, Func<GuardTerm, GuardValue> ours,
                                         Func<string, string?, FieldType?> typeOf, GuardRowsSource? rowsSource = null)
    {
        var clauses = new List<string>();
        var asked = new List<string>();
        var ps = new List<(string, object)>();
        var unavailable = new List<string>();
        int unmatchable = 0;
        for (int i = 0; i < guard.Any.Count; i++)
        {
            var c = new GuardClause();
            // Every term is looked at even after one is unaskable: a term 1C cannot hold yet still makes the clause unmatchable.
            for (int j = 0; j < guard.Any[i].Count; j++) AskTerm(document, guard.Any[i][j], $"g{i}_{j}", ours, typeOf, c);
            if (c.CannotMatch) { unmatchable++; continue; }             // nothing existing can carry that term: no need to ask the rest
            if (c.Why is not null) { unavailable.Add(c.Why); continue; }
            if (c.Sql.Count == 0) { unavailable.Add($"clause {i + 1}: no term exists in this configuration"); continue; }
            ps.AddRange(c.Ps);                                      // only an asked clause's parameters reach the query
            clauses.Add("(" + string.Join(" И ", c.Sql) + ")");
            asked.Add(string.Join(" + ", c.Kept));
        }
        // D66: row-tuple clauses, numbered after the any clauses (their parameters never collide).
        for (int r = 0; r < guard.Rows.Count; r++)
        {
            int i = guard.Any.Count + r;
            var rc = guard.Rows[r];
            var c = new GuardClause();
            for (int j = 0; j < rc.Header.Count; j++) AskTerm(document, rc.Header[j], $"g{i}_{j}", ours, typeOf, c);
            var rows = AskRows(document, rc, $"g{i}", rowsSource, c);
            if (c.CannotMatch || rows.CannotMatch) { unmatchable++; continue; }
            if ((c.Why ?? rows.Why) is { } why) { unavailable.Add(why); continue; }
            ps.AddRange(c.Ps);
            clauses.Add("(" + string.Join(" И ", c.Sql.Append(rows.Sql!)) + ")");
            asked.Add(string.Join(" + ", c.Kept.Append(rc.RowsText()))
                      + $" [{rows.Tuples} row tuple(s) of this write"
                      + (rows.Skipped > 0 ? $"; {rows.Skipped} more refer to items 1C does not hold yet" : "") + "]");
        }
        if (clauses.Count == 0) return new GuardPlan(null, Array.Empty<(string, object)>(), "", unavailable, unmatchable);
        // Allowed documents do not use up the 3 named in a refusal.
        string text = $"ВЫБРАТЬ ПЕРВЫЕ {3 + guard.Allow.Count} Д.Ссылка КАК r, Д.Номер КАК n, Д.Дата КАК d, Д.Проведен КАК p ИЗ Документ.{document} КАК Д "
                      + $"ГДЕ НЕ Д.ПометкаУдаления И ({string.Join(" ИЛИ ", clauses)})";
        return new GuardPlan(text, ps, string.Join(" OR ", asked), unavailable, unmatchable);
    }

    /// <summary>One clause being built: its conditions, what it asks, its parameters, why it cannot be asked.</summary>
    private sealed class GuardClause
    {
        public readonly List<string> Sql = new(), Kept = new();
        public readonly List<(string, object)> Ps = new();
        public string? Why;
        public bool CannotMatch;
    }

    /// <summary>One <c>any</c> (or rows-header) term: its condition is added to <paramref name="c"/>, or why it cannot be asked.</summary>
    private static void AskTerm(string document, GuardTerm t, string p, Func<GuardTerm, GuardValue> ours,
                                Func<string, string?, FieldType?> typeOf, GuardClause c)
    {
        if (typeOf(t.Field, t.Column) is not { } type)
        {
            if (t.Optional) return;                                 // explicitly optional, and this configuration has no such field
            c.Why ??= $"{t}: {document} has no such field";
            return;
        }
        if (t.Mode == GuardMode.Empty)
        {
            if (!type.String) { c.Why ??= $"{t}: ':empty' needs a string field"; return; }
            c.Sql.Add($"Д.{t.Field} = \"\"");
            c.Kept.Add(t.ToString());
            return;
        }
        IReadOnlyList<object> values;
        switch (ours(t))
        {
            case GuardValue.One one: values = new[] { one.Value }; break;
            case GuardValue.AnyOf any: values = any.Values; break;
            case GuardValue.NotIn1C: c.CannotMatch = true; return;
            case GuardValue.Failed f: c.Why ??= $"{t}: {f.Reason}"; return;
            default: c.Why ??= $"{t}: this write has no value for it"; return;
        }
        string target = t.Column is null ? $"Д.{t.Field}" : $"Т.{t.Column}";
        string Name(int k) => values.Count == 1 ? p : $"{p}_{k}";
        var conds = new List<string>();
        var cps = new List<(string, object)>();
        string? misfit = null;
        for (int k = 0; k < values.Count && misfit is null; k++)
        {
            var v = values[k];
            switch (t.Mode)
            {
                case GuardMode.Day when v is DateTime day && t.Column is null:
                    cps.Add((Name(k) + "a", day.Date));
                    cps.Add((Name(k) + "b", day.Date.AddDays(1)));
                    conds.Add("(" + string.Join(" ИЛИ ", new[] { t.Field }.Concat(t.Alternatives.Where(a => typeOf(a, null) is { Date: true }))
                                                          .Select(f => $"Д.{f} >= &{Name(k)}a И Д.{f} < &{Name(k)}b")) + ")");
                    break;
                case GuardMode.Near when DecimalOf(v) is { } d:
                    // The bank rule's twin (bank_posting_onec_dup::near_cents): 1 unit or 0.1 % in whole tiyin, the larger.
                    decimal slack = Math.Max(1m, Math.Floor(Math.Abs(d) / 10m) / 100m);
                    cps.Add((Name(k) + "a", d - slack));
                    cps.Add((Name(k) + "b", d + slack));
                    conds.Add($"{target} МЕЖДУ &{Name(k)}a И &{Name(k)}b");
                    break;
                case GuardMode.Equal:
                    cps.Add((Name(k), v));
                    conds.Add($"{target} = &{Name(k)}");
                    break;
                default:
                    misfit = $"{t}: ':{t.Mode.ToString().ToLowerInvariant()}' does not fit this write's value";
                    break;
            }
        }
        if (misfit is not null) { c.Why ??= misfit; return; }
        c.Ps.AddRange(cps);
        string cond = conds.Count == 1 ? conds[0] : "(" + string.Join(" ИЛИ ", conds) + ")";
        c.Sql.Add(t.Column is null ? cond
            : $"Д.Ссылка В (ВЫБРАТЬ Т.Ссылка ИЗ Документ.{document}.{t.Field} КАК Т ГДЕ {cond})");
        c.Kept.Add(t.ToString());
    }

    /// <summary>
    /// What a rows clause needs beyond the header (D66). <see cref="SectionOf"/>: an EXISTING document's section columns in
    /// this configuration, null = no such section. <see cref="RowsOf"/>: what THIS write holds, per row of a listed section
    /// it fills, per position of the clause's column list for that section; null or empty = the write does not fill it.
    /// <see cref="Same"/>: whether two values are one (references by reference); null = <see cref="object.Equals(object, object)"/>.
    /// </summary>
    internal sealed record GuardRowsSource(
        Func<string, IReadOnlyDictionary<string, FieldType>?> SectionOf,
        Func<GuardRows, string, IReadOnlyList<IReadOnlyList<GuardValue>>?> RowsOf,
        Func<object, object, bool>? Same = null);

    /// <summary>A rows clause's row part: <c>Sql</c> when it can be asked, else why not, or that no tuple can match.</summary>
    private sealed record RowsAsk(string? Sql, string? Why, bool CannotMatch, int Tuples, int Skipped);

    /// <summary>
    /// The row part of a rows clause (D66). This write's tuples come from every row of every listed section it fills: a
    /// required column with no value (or one that cannot be read) makes the clause unavailable, an optional one with no
    /// value — or with a value 1C does not have yet — is left out of that row's tuple only (a wider match, never a narrower
    /// one), a row holding a REQUIRED value 1C does not have yet cannot match and is skipped. Every listed section and every
    /// required column must exist in this configuration (an optional column it lacks is left out for that section); that is
    /// checked first, so it is unavailable even when every tuple would be skipped. An existing document matches when one row
    /// of one listed section equals one tuple on every position at once: <c>Д.Ссылка В (ВЫБРАТЬ Т.Ссылка ИЗ
    /// Документ.X.S КАК Т ГДЕ (tuple 1) ИЛИ (tuple 2) …)</c>, OR-ed over the sections. A date column compares by
    /// calendar day, any other by equality. Values go only as parameters (added to <paramref name="c"/>).
    /// </summary>
    private static RowsAsk AskRows(string document, GuardRows clause, string p, GuardRowsSource? source, GuardClause c)
    {
        if (source is null) return new RowsAsk(null, $"{clause.RowsText()}: this write's rows cannot be read", false, 0, 0);
        int width = clause.Width;

        // The existing side.
        string? why = null;
        var targets = new List<(string Section, (string Column, FieldType Type)?[] Columns)>();
        foreach (var (section, columns) in clause.Sections)
        {
            if (source.SectionOf(section) is not { } schema) { why ??= $"{section}: {document} has no such tabular section"; continue; }
            var cols = new (string, FieldType)?[width];
            for (int k = 0; k < width; k++)
            {
                if (schema.GetValueOrDefault(columns[k].Name) is { } type) cols[k] = (columns[k].Name, type);
                else if (!columns[k].Optional) why ??= $"{section}.{columns[k].Name}: {document} has no such column";
            }
            targets.Add((section, cols));
        }
        // Checked before this write's rows: a schema the clause cannot be asked on is unavailable, also when every tuple
        // would be skipped — a required protection is never weaker than "unavailable".
        if (why is not null) return new RowsAsk(null, why, false, 0, 0);

        // This write's side: distinct tuples, null = the position is left out of that tuple.
        var same = source.Same ?? Equals;
        var tuples = new List<object?[]>();
        int skipped = 0;
        bool filled = false;
        string? rowWhy = null;
        foreach (var (section, columns) in clause.Sections)
        {
            if (source.RowsOf(clause, section) is not { Count: > 0 } rows) continue;
            filled = true;
            for (int n = 0; n < rows.Count; n++)
            {
                var tuple = new object?[width];
                bool unknownToOneC = false;
                string? bad = null;
                for (int k = 0; k < width; k++)
                {
                    switch (k < rows[n].Count ? rows[n][k] : GuardValue.None)
                    {
                        case GuardValue.One one: tuple[k] = one.Value; break;
                        // A required value 1C does not hold yet: no existing row can carry this tuple. An optional one is
                        // left out of it, like an optional column with no value (a wider match, never a narrower one).
                        case GuardValue.NotIn1C: if (!columns[k].Optional) unknownToOneC = true; break;
                        case GuardValue.Failed f: bad ??= $"{section}[{n}].{columns[k].Name}: {f.Reason}"; break;
                        default:
                            if (!columns[k].Optional) bad ??= $"{section}[{n}].{columns[k].Name}: this write has no value for it";
                            break;
                    }
                }
                if (unknownToOneC) { skipped++; continue; }         // no existing row can carry it
                if (bad is not null) { rowWhy ??= bad; continue; }
                if (!tuples.Any(t => SameTuple(t, tuple, same))) tuples.Add(tuple);
            }
        }
        if (rowWhy is null && filled && tuples.Count == 0) return new RowsAsk(null, null, true, 0, skipped);
        why = rowWhy;
        if (!filled) why ??= $"{clause.RowsText()}: this write fills none of these sections";
        if (tuples.Count > DuplicateGuard.MaxTuples)
            why ??= $"{clause.RowsText()}: this write has {tuples.Count} distinct row tuples, more than the {DuplicateGuard.MaxTuples} one check asks";
        if (why is not null) return new RowsAsk(null, why, false, tuples.Count, skipped);

        var subs = new List<string>();
        var named = new HashSet<string>(StringComparer.Ordinal);
        void Param(string name, object value) { if (named.Add(name)) c.Ps.Add((name, value)); }
        foreach (var (section, cols) in targets)
        {
            var ors = new List<string>();
            for (int t = 0; t < tuples.Count; t++)
            {
                var conds = new List<string>();
                for (int k = 0; k < width; k++)
                {
                    if (tuples[t][k] is not { } v || cols[k] is not { } target) continue;
                    var (column, type) = target;
                    string name = $"{p}_t{t}_{k}";
                    if (type.Date && v is DateTime day)
                    {
                        Param(name + "a", day.Date);
                        Param(name + "b", day.Date.AddDays(1));
                        conds.Add($"Т.{column} >= &{name}a И Т.{column} < &{name}b");
                    }
                    else
                    {
                        Param(name, v);
                        conds.Add($"Т.{column} = &{name}");
                    }
                }
                // Nothing of this tuple exists in this section: asking it would match every row — never widened that far.
                if (conds.Count == 0)
                    return new RowsAsk(null, $"{section}: no column of row tuple {t + 1} exists in this configuration", false, tuples.Count, skipped);
                ors.Add("(" + string.Join(" И ", conds) + ")");
            }
            subs.Add($"Д.Ссылка В (ВЫБРАТЬ Т.Ссылка ИЗ Документ.{document}.{section} КАК Т ГДЕ {string.Join(" ИЛИ ", ors)})");
        }
        string sql = subs.Count == 1 ? subs[0] : "(" + string.Join(" ИЛИ ", subs) + ")";
        return new RowsAsk(sql, null, false, tuples.Count, skipped);
    }

    /// <summary>Two tuples are one when every position is left out in both or holds one value (dates: one calendar day).</summary>
    private static bool SameTuple(object?[] a, object?[] b, Func<object, object, bool> same)
    {
        for (int k = 0; k < a.Length; k++)
        {
            bool one = (a[k], b[k]) switch
            {
                (null, null) => true,
                (DateTime x, DateTime y) => x.Date == y.Date,
                ({ } x, { } y) => same(x, y),
                _ => false
            };
            if (!one) return false;
        }
        return true;
    }

    private static decimal? DecimalOf(object v) => v switch
    {
        decimal d => d, double d => (decimal)d, float f => (decimal)f, int i => i, long l => l, short s => s, _ => null
    };

    private static DocumentCreated? FindByMarker(SessionContext ctx, ComScope scope, string name, string marker,
                                                 List<WriteDiagnostic> diagnostics, DateTime? around, out int deleted)
    {
        deleted = 0;
        // A v2 token is a whole word anywhere in the comment; the first-generation marker is followed by ':'.
        bool token = Markers.IsToken(marker);
        var (text, from, to) = MarkerQuery(name, token, around);
        var q = QueryKit.NewQuery(ctx, scope, text);
        if (from is { } f && to is { } t)
        {
            QueryKit.SetParameter(ctx, q, "from", f);
            QueryKit.SetParameter(ctx, q, "to", t);
        }
        QueryKit.SetParameter(ctx, q, "m", "%" + WriteService.EscapeLike(token ? marker : marker + ":") + "%");
        var cur = QueryKit.Execute(ctx, scope, q);
        DocumentCreated? found = null;
        int matches = 0;
        while (cur.CallBool("Следующий", ctx.Error))
        {
            // ПОДОБНО is case-insensitive; the marker must also start the token (not "XAIBA_…").
            string comment = cur.Get("c", ctx.Error) as string ?? "";
            if (token)
            {
                if (!Markers.ContainsToken(comment, marker)) continue;
            }
            else
            {
                int at = comment.IndexOf(marker + ":", StringComparison.Ordinal);
                if (at < 0 || (at > 0 && (char.IsLetterOrDigit(comment[at - 1]) || comment[at - 1] == '_'))) continue;
            }
            if (System.Convert.ToBoolean(cur.Get("x", ctx.Error))) { deleted++; continue; }
            if (++matches > 1) continue;
            using var rs = new ComScope();
            var r = rs.Track(cur.Get("r", ctx.Error), "Ссылка");
            found = new DocumentCreated(name, null, OneCValue.RefGuid(r, ctx)!, (cur.Get("n", ctx.Error) as string)?.Trim(),
                                        System.Convert.ToDateTime(cur.Get("d", ctx.Error)), System.Convert.ToBoolean(cur.Get("p", ctx.Error)),
                                        Created: false, Idempotent: true, diagnostics, ctx.SessionId);
        }
        if (matches > 1)
            diagnostics.Add(new WriteDiagnostic("duplicate_marker", WriteDiagnostic.Warn, DocumentWriteBody.CommentField,
                                                $"{matches} active documents carry '{marker}:'; returned the newest"));
        return found;
    }

    // ---------------- values ----------------

    /// <summary>Owners first: a bank account or a contract is looked up within its owner.</summary>
    private static int Order(string field) => field switch
    {
        "Организация" => 0,
        "Контрагент" => 1,
        _ => 2
    };

    private static string? OwnerField(string field) => field switch
    {
        "СчетОрганизации" => "Организация",
        "СчетКонтрагента" or "ДоговорКонтрагента" => "Контрагент",
        _ => null
    };

    private static object? OwnerHint(string field, Dictionary<string, object?>? row, Dictionary<string, object?> header)
    {
        if (OwnerField(field) is not { } owner) return null;
        object? v = row?.GetValueOrDefault(owner) ?? header.GetValueOrDefault(owner);
        return OneCValue.IsCom(v) ? v : null;
    }

    /// <summary>
    /// A payload value as the field's type takes it, or <see cref="Invalid"/> with an ERROR
    /// diagnostic. A string goes to a string-typed field as text — even when it looks like a
    /// date — then to a date, number or boolean field by strict parsing, then to references.
    /// </summary>
    internal static object? Convert(string field, FieldType type, JsonNode value, object? ownerHint,
                                   RefResolver resolver, List<WriteDiagnostic> diagnostics, bool fit = false)
    {
        object? Fail(string code, string message)
        {
            diagnostics.Add(new WriteDiagnostic(code, WriteDiagnostic.Error, field, message));
            return Invalid;
        }

        switch (value)
        {
            case JsonObject:
                return type.HasRefs
                    ? resolver.Resolve(field, type, value, ownerHint) ?? Invalid
                    : Fail("value_type_mismatch", "this field takes no reference");
            case JsonArray:
                return Fail("value_type_mismatch", "an array is only allowed as a tabular section");
            case JsonValue v when v.TryGetValue(out string? s):
                if (type.String)
                {
                    if (type.StringLength <= 0 || s.Length <= type.StringLength) return s;
                    if (!fit) return Fail("value_too_long", $"{s.Length} characters; the field holds {type.StringLength}");
                    // `_fitText` named this field: cut as 1C's own form does, and say so.
                    string cut = s[..type.StringLength];
                    diagnostics.Add(new WriteDiagnostic("value_fitted", WriteDiagnostic.Info, field,
                                                        $"'{s}' cut to '{cut}': the field holds {type.StringLength} characters (_fitText)"));
                    return cut;
                }
                if (type.Date)
                    return DocumentWriteBody.ParseDate(s) is { } d ? d : Fail("invalid_date", $"'{s}' is not yyyy-MM-dd[THH:mm:ss]");
                if (type.Number)
                    return decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)
                        ? n : Fail("invalid_number", $"'{s}' is not a number like 1234.56");
                if (type.Boolean)
                    return s.Trim().ToLowerInvariant() switch
                    {
                        "true" or "1" or "да" or "истина" => true,
                        "false" or "0" or "нет" or "ложь" => false,
                        _ => Fail("invalid_boolean", $"'{s}' is not true/false")
                    };
                return type.HasRefs ? resolver.Resolve(field, type, value, ownerHint) ?? Invalid
                                    : Fail("value_type_mismatch", "this field takes no text");
            case JsonValue v when v.TryGetValue(out bool b):
                return type.Boolean ? b : Fail("value_type_mismatch", "this field takes no true/false");
            case JsonValue v when v.TryGetValue(out decimal d):
                if (type.Number) return d;
                if (type.String) return d.ToString(CultureInfo.InvariantCulture);
                return Fail("value_type_mismatch", "this field takes no number");
            default:
                return Fail("value_type_mismatch", $"unsupported value {value.ToJsonString()}");
        }
    }

    /// <summary>
    /// Sets one value; a number is read back, and a value 1C changed (rounded to the field's
    /// precision) is an ERROR — the old code set values and moved on (quirk Q13).
    /// </summary>
    internal static void Set(SessionContext ctx, object target, string member, object? value, string where,
                            List<WriteDiagnostic> diagnostics)
    {
        if (ReferenceEquals(value, Invalid)) return;
        try { Dispatch.Set(target, member, value, ctx.Error); }
        catch (OneCException e) when (e.Layer == OneCLayer.Runtime)
        {
            diagnostics.Add(new WriteDiagnostic("attribute_set_failed", WriteDiagnostic.Error, where, e.Message));
            return;
        }
        if (value is decimal d && Dispatch.Get(target, member, ctx.Error) is { } back &&
            System.Convert.ToDecimal(back, CultureInfo.InvariantCulture) != d)
            diagnostics.Add(new WriteDiagnostic("value_changed_by_1c", WriteDiagnostic.Error, where,
                                                $"sent {d.ToString(CultureInfo.InvariantCulture)}, the field holds {System.Convert.ToDecimal(back, CultureInfo.InvariantCulture).ToString(CultureInfo.InvariantCulture)}"));
    }

    // ---------------- fill-empty ----------------

    private static readonly HashSet<string> TradeDocuments = new(StringComparer.Ordinal) { "ПоступлениеТоваровУслуг", "РеализацияТоваровУслуг" };

    private static readonly HashSet<string> BankDocuments = new(StringComparer.Ordinal)
    {
        "ПоступлениеНаРасчетныйСчет", "СписаниеСРасчетногоСчета", "ПлатежноеПоручениеВходящее", "ПлатежноеПоручениеИсходящее"
    };

    /// <summary>
    /// The ВидОперации a trade document's rows call for, in order; the first one this configuration's enum has wins.
    /// BP 3.0 has «Товары» (goods only) and «Услуги» (services only); a 1.3 base (KAN) has neither — every purchase
    /// is «ПокупкаКомиссия», every sale «ПродажаКомиссия», which is also the 3.0 kind for goods AND services on one
    /// document (no configuration has a «ТоварыУслуги», which this used to ask for, so a mixed document got none).
    /// A fallback only: the module chooses the purchase receipt's ВидОперации itself from the base's enum snapshot
    /// (<c>purchase_receipt.rs::operation_for</c>, GPT fence-pack review); this runs for a body that still omits it.
    /// </summary>
    internal static IReadOnlyList<string> OperationCandidates(string docType, int goods, int services)
    {
        string mixed = docType == "РеализацияТоваровУслуг" ? "ПродажаКомиссия" : "ПокупкаКомиссия";
        if (goods > 0 && services == 0) return new[] { "Товары", mixed };
        if (services > 0 && goods == 0) return new[] { "Услуги", mixed };
        return goods > 0 ? new[] { mixed } : Array.Empty<string>();
    }

    /// <summary>
    /// Fills only fields the payload left out, only with a single deterministic answer
    /// (D38). Not ported (the payload must carry them): the old ВидОперации guesses for bank
    /// documents, the VAT rate from company history, accounts and subconto from registers and
    /// name similarity, default Склад / Подразделение, Заполнить(Основание).
    /// </summary>
    private static void FillEmpty(string name, WriteSchema schema, Dictionary<string, object?> header,
                                  List<(string Name, List<Dictionary<string, object?>> Rows)> sections,
                                  RefResolver resolver, List<WriteDiagnostic> diagnostics)
    {
        if (TradeDocuments.Contains(name) && schema.Attribute("ВидОперации") is { } opType && !header.ContainsKey("ВидОперации"))
        {
            int goods = sections.Where(s => s.Name == "Товары").Sum(s => s.Rows.Count);
            int services = sections.Where(s => s.Name == "Услуги").Sum(s => s.Rows.Count);
            foreach (var op in OperationCandidates(name, goods, services))
            {
                if (resolver.TryEnum(opType, op) is not { } opRef) continue;
                header["ВидОперации"] = opRef;
                diagnostics.Add(new WriteDiagnostic("operation_autofilled", WriteDiagnostic.Info, "ВидОперации",
                                                    $"{op} ({goods} goods rows, {services} service rows)"));
                break;
            }
        }

        FillCurrency(schema, header, resolver, diagnostics);

        // Row units, as the old adapter did (main.os:15982): a row with an item and no unit takes the item's
        // own base unit — a copy of the item's setting, not a search. 1C refuses to post a trade row without one
        // (KAN ЗаказПокупателя: «Не заполнено значение реквизита "Единица измерения"»).
        foreach (var (section, rows) in sections)
        {
            if (!schema.Tabular.TryGetValue(section, out var ts) || !ts.Columns.TryGetValue("ЕдиницаИзмерения", out var unitType)
                || !ts.Columns.TryGetValue("Номенклатура", out var itemType) || itemType.SingleRef is not { } itemXml) continue;
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].ContainsKey("ЕдиницаИзмерения") || !OneCValue.IsCom(rows[i].GetValueOrDefault("Номенклатура"))) continue;
                if (resolver.BaseUnit(itemXml, rows[i]["Номенклатура"]!, unitType) is not { } unit) continue;
                rows[i]["ЕдиницаИзмерения"] = unit;
                diagnostics.Add(new WriteDiagnostic("unit_row_autofilled", WriteDiagnostic.Info, $"{section}[{i}].ЕдиницаИзмерения", "the item's base unit"));
                // The base unit's coefficient is 1 by definition.
                if (ts.Columns.ContainsKey("Коэффициент") && !rows[i].ContainsKey("Коэффициент")) rows[i]["Коэффициент"] = 1m;
            }
        }

        // Bank documents only, as before (main.os:3930): elsewhere an empty account is the
        // document's own business (the write sweep caught it filling an АвансовыйОтчет).
        if (!BankDocuments.Contains(name)) return;
        foreach (var (field, ownerField, ownerTable) in new[]
                 {
                     ("СчетОрганизации", "Организация", "CatalogRef.Организации"),
                     ("СчетКонтрагента", "Контрагент", "CatalogRef.Контрагенты")
                 })
        {
            if (header.ContainsKey(field) || schema.Attribute(field)?.SingleRef is not { } accountXml) continue;
            if (!OneCValue.IsCom(header.GetValueOrDefault(ownerField))) continue;
            var (account, active) = resolver.DefaultAccount(accountXml, ownerTable, header[ownerField]!);
            if (account is not null)
            {
                header[field] = account;
                diagnostics.Add(new WriteDiagnostic("bank_account_autofilled", WriteDiagnostic.Info, field, $"the {ownerField}'s only / main account"));
            }
            else
                // The code the connector's bank_account_missing flow looks for.
                diagnostics.Add(new WriteDiagnostic("unresolved_reference", WriteDiagnostic.Warn, field,
                                                    $"no account given and the {ownerField} has {active} active accounts to choose from"));
        }
    }

    /// <summary>
    /// ВалютаДокумента when neither the payload nor the basis set one: the contract's settlement currency, else the
    /// base's regulated currency (the old adapter's fill, main.os:16283; the 1C form does the same) — 1C refuses to
    /// post without it. КурсВзаиморасчетов / КратностьВзаиморасчетов become 1 / 1 only when that currency is the
    /// regulated one, where 1 is the only possible rate. A foreign currency's rate is never made up: when neither the
    /// payload nor the basis gives a positive one, WARN <c>currency_rate_missing</c>. <paramref name="onObject"/> reads
    /// what a basis fill set.
    /// </summary>
    private static void FillCurrency(WriteSchema schema, Dictionary<string, object?> header, RefResolver resolver,
                                     List<WriteDiagnostic> diagnostics, Func<string, object?>? onObject = null)
    {
        if (schema.Attribute("ВалютаДокумента") is not { } currencyType || !currencyType.Refs.Contains("CatalogRef.Валюты")) return;
        object? currency = header.GetValueOrDefault("ВалютаДокумента") ?? onObject?.Invoke("ВалютаДокумента");
        if (!resolver.IsFilledRef(currency))
        {
            object? contract = header.GetValueOrDefault("ДоговорКонтрагента") ?? onObject?.Invoke("ДоговорКонтрагента");
            (currency, string source) = resolver.DocumentCurrency(contract, schema.Attribute("ДоговорКонтрагента")?.SingleRef);
            if (currency is null)
            {
                diagnostics.Add(new WriteDiagnostic("currency_not_resolved", WriteDiagnostic.Warn, "ВалютаДокумента",
                                                    "neither the contract's ВалютаВзаиморасчетов nor Константы.ВалютаРегламентированногоУчета is set"));
                return;
            }
            header["ВалютаДокумента"] = currency;
            diagnostics.Add(new WriteDiagnostic("currency_autofilled", WriteDiagnostic.Info, "ВалютаДокумента", source));
        }
        if (resolver.RegulatedCurrency() is not { } regulated) return;     // nothing to judge a rate by
        bool isRegulated = resolver.SameRef(currency!, regulated);
        foreach (var rate in new[] { "КурсВзаиморасчетов", "КратностьВзаиморасчетов" })
        {
            if (schema.Attribute(rate) is null) continue;
            bool byPayload = header.TryGetValue(rate, out var given);
            if (!byPayload) given = onObject?.Invoke(rate);
            switch (RateVerdict(isRegulated, byPayload, PositiveRate(given)))
            {
                case RateAction.FillOne:
                    header[rate] = 1m;
                    diagnostics.Add(new WriteDiagnostic("rate_autofilled", WriteDiagnostic.Info, rate, "1 — the regulated currency"));
                    break;
                case RateAction.Missing:
                    diagnostics.Add(new WriteDiagnostic("currency_rate_missing", WriteDiagnostic.Warn, rate,
                        "a foreign ВалютаДокумента and no positive rate from the payload or the basis; not set (never 1) — give the rate"));
                    break;
            }
        }
    }

    internal enum RateAction { Keep, FillOne, Missing }

    /// <summary>
    /// What happens to one rate field (КурсВзаиморасчетов / КратностьВзаиморасчетов). Pure (tested).
    /// A rate the payload gave is the payload's, whatever it is. The regulated currency gets 1 when nothing positive is
    /// set; a foreign one keeps a positive rate from the basis and is reported missing otherwise — 1 is never invented.
    /// </summary>
    internal static RateAction RateVerdict(bool regulatedCurrency, bool givenByPayload, bool positive) =>
        positive || (givenByPayload && regulatedCurrency) ? RateAction.Keep
        : regulatedCurrency ? RateAction.FillOne
        : RateAction.Missing;

    /// <summary>A numeric rate &gt; 0.</summary>
    internal static bool PositiveRate(object? v) => v switch
    {
        decimal d => d > 0, double d => d > 0, float f => f > 0, int i => i > 0, long l => l > 0, short s => s > 0,
        _ => false
    };

    /// <summary>
    /// One <c>Записать</c> in <paramref name="mode"/> (Запись / Проведение / ОтменаПроведения);
    /// posting is Неоперативный, which every document accepts whatever its date. A refusal
    /// carries 1C's own messages (the old error text did too, main.os:2485) and has written
    /// nothing: the write is one transaction.
    /// </summary>
    /// <summary>
    /// Preflight only: the configuration's own <c>ПроверитьЗаполнение()</c> on the unwritten object. 1C runs it when a
    /// document is POSTED, so a failure is a WARN <c>fill_check_failed</c> with 1C's messages (posting would be refused,
    /// a plain save may still pass); a platform or configuration that cannot run it is INFO <c>fill_check_unavailable</c>.
    /// </summary>
    private static void CheckFilling(SessionContext ctx, object obj, string document, List<WriteDiagnostic> diagnostics)
    {
        UserMessages(ctx);                                          // drop anything left from before
        try
        {
            if (Dispatch.CallBool(obj, "ПроверитьЗаполнение", ctx.Error))
                diagnostics.Add(new WriteDiagnostic("fill_check_passed", WriteDiagnostic.Info, null, $"{document}: ПроверитьЗаполнение passed"));
            else
            {
                string messages = UserMessages(ctx);
                diagnostics.Add(new WriteDiagnostic("fill_check_failed", WriteDiagnostic.Warn, null,
                                                    $"{document}: 1C's fill check failed — posting would be refused" +
                                                    (messages.Length > 0 ? ": " + messages : "")));
            }
        }
        catch (OneCException e) when (e.Layer == OneCLayer.Runtime)
        {
            diagnostics.Add(new WriteDiagnostic("fill_check_unavailable", WriteDiagnostic.Info, null, e.Message));
        }
    }

    internal static void WriteObject(SessionContext ctx, object obj, string document, string mode, List<WriteDiagnostic> diagnostics)
    {
        UserMessages(ctx);                                          // drop anything left from before
        try
        {
            using var ms = new ComScope();
            var writeModes = ms.Track(Dispatch.Get(ctx.Connection, "РежимЗаписиДокумента", ctx.Error), "РежимЗаписиДокумента");
            var writeMode = ms.Track(Dispatch.Get(writeModes, mode, ctx.Error), mode);
            if (mode == "Проведение")
            {
                var postModes = ms.Track(Dispatch.Get(ctx.Connection, "РежимПроведенияДокумента", ctx.Error), "РежимПроведенияДокумента");
                var nonOperative = ms.Track(Dispatch.Get(postModes, "Неоперативный", ctx.Error), "Неоперативный");
                Dispatch.Call(obj, "Записать", ctx.Error, writeMode, nonOperative);
            }
            else Dispatch.Call(obj, "Записать", ctx.Error, writeMode);
        }
        catch (OneCException e) when (e.Layer == OneCLayer.Runtime)
        {
            string messages = UserMessages(ctx);
            diagnostics.Add(new WriteDiagnostic("document_write_failed", WriteDiagnostic.Error, null, e.Message));
            if (KnownBlocker(e.Message + " " + messages) is { } blocker) diagnostics.Add(blocker);
            throw new DocumentWriteFailed(e, document, mode, messages, diagnostics);
        }
    }

    /// <summary>
    /// Refusals that come from the configuration, not the data, told apart so the caller can
    /// say what to fix (plan 5.8). The KAN one (solved 2026-07-16): an event subscription on
    /// ОбработкаПроведения whose handler module is «Вызов сервера», so a COM connection cannot
    /// pass it the document object — every post over COM fails, the thick client works.
    /// </summary>
    internal static WriteDiagnostic? KnownBlocker(string text, bool catalog = false)
    {
        if (!(text.Contains("mutable value", StringComparison.OrdinalIgnoreCase) ||
              text.Contains("изменяемого значения", StringComparison.OrdinalIgnoreCase) ||
              text.Contains("изменяемое значение", StringComparison.OrdinalIgnoreCase)))
            return null;
        // W4: a catalog item's Записать dies the same way on a write subscription (Номенклатура on a РИБ base,
        // old adapter 664c60f) — explained the same way instead of a raw 1C error.
        return catalog
            ? new WriteDiagnostic("catalog_write_blocked_by_configuration", WriteDiagnostic.Error, null,
                "a write event subscription (ПередЗаписью / ПриЗаписи) of this catalog has its handler in a «Вызов сервера» module, " +
                "which a COM connection cannot pass the item to; tick «Внешнее соединение» on that module (the extconn scan " +
                "names it). Exchange mode (ОбменДанными.Загрузка) is NOT a fix: it skips the configuration's own checks.")
            : new WriteDiagnostic("posting_blocked_by_configuration", WriteDiagnostic.Error, null,
                "a posting event subscription's handler is a «Вызов сервера» module, which a COM connection cannot pass " +
                "the document to; set that module to server + «Внешнее соединение» without «Вызов сервера» (KAN: " +
                "ПривилегированныйМодульВызовСервера.ПроведениеРеализацииПакетДокументов). Exchange mode is NOT a fix: it posts without movements.");
    }

    /// <summary>
    /// W4: a catalog item's one <c>Записать</c>, refused like a document write: 1C's own messages, the
    /// configuration blocker explained, nothing written (<see cref="DocumentWriteFailed"/>).
    /// </summary>
    internal static void WriteItem(SessionContext ctx, object obj, string catalog, List<WriteDiagnostic> diagnostics)
    {
        UserMessages(ctx);                                          // drop anything left from before
        try { Dispatch.Call(obj, "Записать", ctx.Error); }
        catch (OneCException e) when (e.Layer == OneCLayer.Runtime)
        {
            throw ItemRefusal(e, catalog, UserMessages(ctx), diagnostics);
        }
    }

    internal static DocumentWriteFailed ItemRefusal(OneCException e, string catalog, string messages, List<WriteDiagnostic> diagnostics)
    {
        diagnostics.Add(new WriteDiagnostic("catalog_write_failed", WriteDiagnostic.Error, null, e.Message));
        if (KnownBlocker(e.Message + " " + messages, catalog: true) is { } blocker) diagnostics.Add(blocker);
        return new DocumentWriteFailed(e, "Справочник." + catalog, "Запись", messages, diagnostics);
    }

    /// <summary>ПолучитьСообщенияПользователю(Истина): 1C's own explanation of a refused post, cleared as read.</summary>
    private static string UserMessages(SessionContext ctx)
    {
        try
        {
            using var s = new ComScope();
            var list = Dispatch.Call(ctx.Connection, "ПолучитьСообщенияПользователю", ctx.Error, true);
            if (!OneCValue.IsCom(list)) return "";
            s.Add(list, "СообщенияПользователю");
            int n = Dispatch.CallInt(list!, "Количество", ctx.Error);
            var texts = new List<string>(n);
            for (int i = 0; i < n; i++)
            {
                using var ms = new ComScope();
                var m = ms.Track(Dispatch.Call(list!, "Получить", ctx.Error, i), "СообщениеПользователю");
                if (Dispatch.GetString(m, "Текст", ctx.Error) is { Length: > 0 } t) texts.Add(t.Trim());
            }
            return string.Join(" | ", texts);
        }
        catch (OneCException) { return ""; }
    }
}
