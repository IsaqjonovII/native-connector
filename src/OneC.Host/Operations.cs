using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using OneC.Interop;
using OneC.Ipc;
using OneC.Sessions;

namespace OneC.Host;

/// <summary>
/// Executes one IPC request against this host's services and turns every outcome — result,
/// 1C error, validation failure, timeout, cancellation — into an <see cref="IpcResponse"/>.
/// Nothing escapes as an exception: the caller's id always resolves (IPC_CONTRACT.md §5).
/// </summary>
public sealed class Operations
{
    private readonly SessionManager _m;
    private readonly ReadService _reads;
    private readonly CatalogReadService _catalogs;
    private readonly DocumentReadService _documents;
    private readonly RegisterReadService _registers;
    private readonly SlicePlanner _slices;
    private readonly VersionReadService _versions;
    private readonly ChartReadService _charts;
    private readonly QueryService _queries;
    private readonly RecorderMetadata _recorders;
    private readonly ReferrerSearch _referrers;
    private readonly TableCatalog _tables;
    private readonly WriteService _writes;
    private readonly DocumentWriter _documentWriter;
    private readonly CatalogWriter _catalogWriter;
    private readonly ExtensionService _extension;
    private readonly DateTime _startedUtc = DateTime.UtcNow;

    public Operations(SessionManager m, string writePrefix = "AIBA_")
    {
        _m = m;
        _reads = new ReadService(m);
        _catalogs = new CatalogReadService(m);
        _documents = new DocumentReadService(m);
        _registers = new RegisterReadService(m);
        _slices = new SlicePlanner(m);
        _versions = new VersionReadService(m);
        _charts = new ChartReadService(m);
        _queries = new QueryService(m);
        _recorders = new RecorderMetadata(m);
        _referrers = new ReferrerSearch(m);
        _tables = new TableCatalog(m);
        _writes = new WriteService(m, writePrefix);
        _documentWriter = new DocumentWriter(_writes);
        _catalogWriter = new CatalogWriter(_writes);
        _extension = new ExtensionService(m);
        _extConn = new ExternalConnectionScan(m);
    }

    private readonly ExternalConnectionScan _extConn;

    public IpcResponse Execute(IpcRequest req, CancellationToken cancel)
    {
        var sw = Stopwatch.StartNew();
        using var deadline = new CancellationTokenSource(req.EffectiveDeadlineMs);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, cancel);
        var ct = linked.Token;
        try
        {
            var result = Dispatch(req, ct);
            return IpcResponse.Success(req.Id, result, sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !cancel.IsCancellationRequested)
        {
            return IpcResponse.Failure(req.Id, IpcError.Of(Layers.Timeout,
                $"deadline of {req.EffectiveDeadlineMs} ms passed"), sw.ElapsedMilliseconds);
        }
        catch (OperationCanceledException)
        {
            return IpcResponse.Failure(req.Id, IpcError.Of(Layers.Cancelled, "cancelled by the caller"), sw.ElapsedMilliseconds);
        }
        catch (OneCException oe)
        {
            return IpcResponse.Failure(req.Id, FromOneC(oe), sw.ElapsedMilliseconds);
        }
        catch (WriteRejected wr) when (wr.InFlight)
        {
            return IpcResponse.Failure(req.Id, IpcError.Of(Layers.Busy, wr.Message, retryable: true), sw.ElapsedMilliseconds);
        }
        catch (WriteRejected wr)
        {
            return IpcResponse.Failure(req.Id, IpcError.Of(wr.Unprocessable ? Layers.Host : Layers.Validation, wr.Message,
                                                           kind: wr.Unprocessable ? ErrorKinds.Unprocessable : null)
                                               with { Data = WriteErrorData(null, null, wr.Diagnostics) }, sw.ElapsedMilliseconds);
        }
        catch (DocumentWriteFailed wf)
        {
            return IpcResponse.Failure(req.Id, FromOneC(wf.OneC) with
            {
                Message = wf.Message,
                Data = WriteErrorData(wf.Document, wf.WriteMode, wf.Diagnostics)
            }, sw.ElapsedMilliseconds);
        }
        // InvalidOperationException only when System.Text.Json raised it (a wrongly typed
        // argument); anywhere else it is a host bug and must not be reported as bad input.
        catch (Exception ex) when (ex is ArgumentException or FormatException or JsonException ||
                                   (ex is InvalidOperationException && ex.Source == "System.Text.Json"))
        {
            return IpcResponse.Failure(req.Id, IpcError.Of(Layers.Validation, ex.Message), sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            return IpcResponse.Failure(req.Id, IpcError.Of(Layers.Host, $"{ex.GetType().Name}: {ex.Message}"), sw.ElapsedMilliseconds);
        }
    }

    private JsonNode? Dispatch(IpcRequest r, CancellationToken ct)
    {
        var a = r.Args ?? new JsonObject();
        // A live command's start deadline bounds every write this request runs (WriteWait.Budget / Cap).
        using var startBy = WriteWait.StartBy(a["startBy"] is JsonNode sb
            ? DateTimeOffset.Parse(sb.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture).UtcDateTime
            : null);
        return r.Op switch
        {
            Ops.Health => IpcJson.ToNode(new
            {
                pid = Environment.ProcessId,
                comcntr = _m.ComcntrPath,
                comcntrVersion = PlatformCatalog.FileVersionOf(_m.ComcntrPath),
                uptimeMs = (long)(DateTime.UtcNow - _startedUtc).TotalMilliseconds
            }),
            Ops.Stats => Stats(),
            Ops.Sweep => IpcJson.ToNode(new { retired = _m.SweepIdle() }),
            Ops.Fault => FaultOp(r, a),
            Ops.Budget => BudgetOp(a),
            Ops.Version => IpcJson.ToNode(new
            {
                platformVersion = _m.Use(Base(r), c => c.Error.PlatformVersion, ct)
            }),
            Ops.Read => ReadOp(r, a, ct),
            Ops.Catalog => CatalogOp(r, a, ct),
            Ops.Document => DocumentOp(r, a, ct),
            Ops.Register => RegisterOp(r, a, ct),
            Ops.Slices => SlicesOp(r, a, ct),
            Ops.ExtConnScan => IpcJson.ToNode(_extConn.Scan(Base(r), ct)),
            Ops.Latest => LatestOp(r, a, ct),
            Ops.Versions => VersionsOp(r, a, ct),
            Ops.Chart => ChartOp(r, a, ct),
            Ops.Recorders => IpcJson.ToNode(new { types = _recorders.RecorderTypes(Base(r), Kind(Str(a, "kind")), Str(a, "register"), ct) }),
            Ops.RecorderOf => IpcJson.ToNode(new
            {
                type = _recorders.RecorderOf(Base(r), (a["registers"] as JsonArray ?? throw new ArgumentException("'registers' missing"))
                    .Select(n => (Kind(n!["kind"]!.GetValue<string>()), n["register"]!.GetValue<string>())).ToList(), Str(a, "id"), ct)
            }),
            Ops.Referrers => ReferrersOp(r, a, ct),
            Ops.Tables => IpcJson.ToNode(new
            {
                tables = a["details"] is JsonArray d
                    ? _tables.Details(Base(r), d.Select(n => n!.GetValue<string>()).ToList(), ct)
                    : _tables.List(Base(r), ct)
            }),
            Ops.Test => TestOp(r, ct),
            Ops.Create => CreateOp(r, a, ct),
            Ops.Validate => ValidateOp(r, a, ct),
            Ops.Update => UpdateOp(r, a, ct),
            Ops.Post => PostOp(r, a, ct),
            Ops.Unpost => IpcJson.ToNode(new
            {
                id = _writes.Unpost(Base(r), Str(a, "docType"), Str(a, "ref"), ct).Ref, unposted = true
            }),
            Ops.MarkDeleted => Write(_writes.MarkForDeletion(Base(r), Str(a, "docType"), Str(a, "ref"),
                                                             a["mark"]?.GetValue<bool>() ?? true, ct)),
            // The old DELETE (main.os:17593): a deletion mark unless hard=true.
            Ops.Delete => a["hard"]?.GetValue<bool>() == false
                ? IpcJson.ToNode(new { id = _writes.MarkForDeletion(Base(r), Str(a, "docType"), Str(a, "ref"), true, ct).Ref, marked = true })
                : IpcJson.ToNode(new { id = _writes.Delete(Base(r), Str(a, "docType"), Str(a, "ref"), ct).Ref, deleted = true }),
            Ops.FindOwned => IpcJson.ToNode(new { refs = _writes.FindOwned(Base(r), Str(a, "docType"), Str(a, "prefix"), ct) }),
            // With the document's date, the marker is looked for around it first (W1); without, the whole table.
            Ops.FindMarker => FindMarkerOp(r, a, ct),
            Ops.Query => IpcJson.ToNode(new
            {
                rows = _queries.Run(Base(r), Str(a, "query"), a["strict"]?.GetValue<bool>() ?? false,
                                    a["refs"]?.GetValue<string>() == "guid", ct).Rows
            }),
            Ops.VatRegulated => new JsonObject
            {
                ["data"] = _m.Use(Base(r), ctx => VatRegulated.Read(ctx, Str(a, "org_inn"), Int(a, "year"), Int(a, "month")), ct)
            },
            Ops.WriteMetadata => IpcJson.ToNode(_m.Use(Base(r), ctx => WriteMetadata.Read(ctx, Names(a, "docTypes"), Names(a, "enums"), Names(a, "catalogs")), ct)),
            Ops.AdapterSchema => IpcJson.ToNode(new { data = _m.Use(Base(r), ctx => AdapterSchema.Read(ctx, Str(a, "kind"), Str(a, "name")), ct) }),
            Ops.CatalogCreate => Catalog(_catalogWriter.Create(Base(r), Str(a, "catalog"),
                a["body"] as JsonObject ?? throw new ArgumentException("'body' must be the item as a JSON object"), ct)),
            Ops.CatalogUpdate => Catalog(_catalogWriter.CompareAndSet(Base(r), Str(a, "catalog"), Str(a, "ref"),
                a["expected"] as JsonObject ?? new JsonObject(),
                a["set"] as JsonObject ?? throw new ArgumentException("'set' must be an object of the fields to change"), ct)),
            Ops.Extension => IpcJson.ToNode(a["remove"]?.GetValue<bool>() == true
                ? _extension.Remove(Base(r), ct) : _extension.Ensure(Base(r), Str(a, "file"), Str(a, "version"), ct)),
            Ops.Logs => IpcJson.ToNode(new
            {
                text = _extension.Logs(Base(r), Str(a, "function"), (a["args"] as JsonArray ?? new JsonArray())
                    .Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? (object?)s : n!.GetValue<double>()).ToArray(), ct)
            }),
            Ops.CatalogDelete => IpcJson.ToNode(new { id = _catalogWriter.DeleteOwned(Base(r), Str(a, "catalog"), Str(a, "ref"), ct), deleted = true }),
            _ => throw new ArgumentException($"unknown op '{r.Op}'")
        };
    }

    /// <summary>
    /// The marker search. A not-found answer carries <c>quiet</c> — the evidence resolve_not_landed needs that the
    /// write's own call cannot still land in this process — only when it was established BEFORE the search, under
    /// the base's write fence (GPT review 2026-12-03, P0): the fence is closed (no new write enters, waiting ones
    /// included), the writes already in flight are drained, then the hung calls of the base are counted, then the
    /// search runs while the fence stays closed, and the hung calls are counted again (a hung call that returned in
    /// between could have committed: the larger count is reported). <c>fenced: true</c> marks this attestation;
    /// an answer without it (or with any count above 0) proves nothing.
    /// </summary>
    private JsonNode? FindMarkerOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        string b = Base(r), docType = Str(a, "docType"), marker = Str(a, "marker");
        var date = OptDate(a, "date");
        var refsAt = CreatedRefSpots.Parse(a["refsAt"]);
        if (a["attest"]?.GetValue<bool>() != true)
            return MarkerAnswer(_documentWriter.FindMarker(b, docType, marker, ct, date, refsAt), null);
        using var fence = _writes.Quiesce(b, _writes.ReconcileDrain, ct);
        int hungBefore = _m.HungCalls(b);
        var found = _documentWriter.FindMarker(b, docType, marker, ct, date, refsAt);
        int hung = Math.Max(hungBefore, _m.HungCalls(b));
        return MarkerAnswer(found, new { hung, writing = fence.Writing, atUtc = fence.AtUtc, fenced = true });
    }

    internal static JsonNode? MarkerAnswer(DocumentCreated? f, object? quiet) => f is not null
        ? IpcJson.ToNode(new
        {
            found = true, id = f.Id, number = f.Number, posted = f.Posted, document = f.Document,
            date = f.Date.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            fillDiagnostics = f.Diagnostics.Count == 0 ? null : f.Diagnostics,
            createdRefs = CreatedRefsOf(f),
            createdRefsIncomplete = f.CreatedRefsIncomplete ? true : (bool?)null,
            resolvedRefs = ResolvedRefsOf(f)
        })
        : quiet is null ? IpcJson.ToNode(new { found = false }) : IpcJson.ToNode(new { found = false, quiet });

    private JsonNode? ReadOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        var q = new ReadQuery
        {
            Entity = Str(a, "entity"),
            Fields = a["fields"]?.AsArray().Select(n => n!.GetValue<string>()).ToArray()
                     ?? throw new ArgumentException("'fields' missing"),
            Limit = a["limit"]?.GetValue<int>() ?? 100,
            OrderBy = a["orderBy"]?.GetValue<string>(),
            Descending = a["desc"]?.GetValue<bool>() ?? false,
            From = OptDate(a, "from"),
            To = OptDate(a, "to"),
            Refs = a["refs"]?.GetValue<string>() switch
            {
                null or "text" => RefMode.Text,
                "guid" => RefMode.Guid,
                "both" => RefMode.Both,
                var other => throw new ArgumentException($"refs must be text|guid|both, got '{other}'")
            }
        };
        var res = _reads.Read(Base(r), q, ct);
        return IpcJson.ToNode(new { rows = res.Rows, sessionId = res.SessionId });
    }

    /// <summary>
    /// Catalog rows in the old adapter's shape (D33). With <c>id</c>: one element; otherwise a
    /// page — keyset when <c>after</c> is given, offset otherwise.
    /// </summary>
    private JsonNode? CatalogOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        string catalog = Str(a, "catalog");
        bool withVersion = a["withVersion"]?.GetValue<bool>() ?? false;
        if (a["id"]?.GetValue<string>() is { Length: > 0 } id)
            return IpcJson.ToNode(new { row = _catalogs.ById(Base(r), catalog, id, ct, withVersion, a["tabular"]?.GetValue<bool>() ?? true) });

        var page = _catalogs.List(Base(r), new CatalogQuery
        {
            Tabular = a["tabular"]?.GetValue<bool>() ?? true,
            Catalog = catalog,
            Limit = a["limit"]?.GetValue<int>() ?? 100,
            Offset = a["offset"]?.GetValue<int>() ?? 0,
            Fields = a["fields"] is JsonArray f ? f.Select(n => n!.GetValue<string>()).ToArray() : null,
            Filters = a["filters"] is JsonObject fo ? Scalars(fo, "filter") : null,
            After = a["after"]?.GetValue<string>(),
            SkipTotal = a["skipTotal"]?.GetValue<bool>() ?? false,
            WithVersion = withVersion
        }, ct);
        return IpcJson.ToNode(new
        {
            rows = page.Rows, totalCount = page.TotalCount, next = page.Next,
            ignoredFields = page.IgnoredFields, sessionId = page.SessionId
        });
    }

    /// <summary>
    /// Document rows in the old adapter's shapes (D33): <c>id</c> → one document, <c>ids</c> →
    /// a batch (both with every tabular section), otherwise a list page.
    /// </summary>
    private JsonNode? DocumentOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        string document = Str(a, "document");
        bool withVersion = a["withVersion"]?.GetValue<bool>() ?? false;
        if (a["id"]?.GetValue<string>() is { Length: > 0 } id)
            return IpcJson.ToNode(new { row = _documents.ById(Base(r), document, id, ct, withVersion) });
        if (a["ids"] is JsonArray ids)
            return IpcJson.ToNode(new { rows = _documents.ByIds(Base(r), document, ids.Select(n => n!.GetValue<string>()).ToList(), ct, withVersion) });

        var page = _documents.List(Base(r), new DocumentQuery
        {
            Document = document,
            Limit = a["limit"]?.GetValue<int>() ?? 100,
            Offset = a["offset"]?.GetValue<int>() ?? 0,
            Fields = a["fields"] is JsonArray f ? f.Select(n => n!.GetValue<string>()).ToArray() : null,
            Filters = a["filters"] is JsonObject fo ? Scalars(fo, "filter") : null,
            CursorDate = OptDate(a, "cursorDate"),
            Order = a["order"]?.GetValue<string>() ?? "desc",
            After = a["after"]?.GetValue<string>(),
            Tabular = a["tabular"]?.GetValue<bool>() ?? true,
            From = OptDate(a, "from"),
            To = OptDate(a, "to"),
            SkipTotal = a["skipTotal"]?.GetValue<bool>() ?? false,
            WithVersion = withVersion,
            MaxCells = a["maxCells"]?.GetValue<long>() ?? 0,
            RefObjects = a["refs"]?.GetValue<string>() == "objects"
        }, ct);
        return IpcJson.ToNode(new
        {
            rows = page.Rows, totalCount = page.TotalCount, nextCursorDate = page.NextCursorDate,
            nextCursorSkip = page.NextCursorSkip, next = page.Next, ignoredFields = page.IgnoredFields,
            document = page.Document, sessionId = page.SessionId, hasMore = page.HasMore
        });
    }

    /// <summary>
    /// Balanced period slices for a cold read (D35): kind = information | accumulation |
    /// accounting | document, name, parts, from?, to?. Walk each slice with the matching read
    /// (register: cursorDate = from, to = to; document: from/to window) on its own request.
    /// </summary>
    private JsonNode? SlicesOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        var (table, field) = DatedTable(a);
        var slices = _slices.Plan(Base(r), table, field, a["parts"]?.GetValue<int>() ?? 4, OptDate(a, "from"), OptDate(a, "to"), ct);
        return IpcJson.ToNode(new { slices = slices.Select(s => new { from = s.From, to = s.To, rows = s.Rows }) });
    }

    /// <summary>Sync: kind (as for slices), name, before → <c>{latest}</c>, the newest date before <c>before</c> (null: no rows).</summary>
    private JsonNode? LatestOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        var (table, field) = DatedTable(a);
        var before = OptDate(a, "before") ?? throw new ArgumentException("'before' missing");
        return IpcJson.ToNode(new { latest = _slices.Latest(Base(r), table, field, before, ct) });
    }

    /// <summary>A document type or periodic register from <c>kind</c> + <c>name</c>, and its date field.</summary>
    private static (string Table, string Field) DatedTable(JsonObject a)
    {
        string name = Str(a, "name");
        return Str(a, "kind") switch
        {
            "information" or "info" => ($"РегистрСведений.{name}", "Период"),
            "accumulation" => ($"РегистрНакопления.{name}", "Период"),
            "accounting" => ($"РегистрБухгалтерии.{name}", "Период"),
            "document" => ($"Документ.{name}", "Дата"),
            var other => throw new ArgumentException($"kind must be information|accumulation|accounting|document, got '{other}'")
        };
    }

    /// <summary>Sync: <c>ids</c> → the versions of those that exist; otherwise a keyset page after <c>after</c>.</summary>
    private JsonNode? VersionsOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        string table = Str(a, "table");
        if (a["ids"] is JsonArray ids)
            return IpcJson.ToNode(new { rows = _versions.ByIds(Base(r), table, ids.Select(n => n!.GetValue<string>()).ToList(), ct) });
        var page = _versions.Page(Base(r), table, a["after"]?.GetValue<string>(), a["limit"]?.GetValue<int>() ?? 5000, ct, OptDate(a, "from"));
        return IpcJson.ToNode(new { rows = page.Rows, next = page.Next, sessionId = page.SessionId });
    }

    private JsonNode? ChartOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        var page = _charts.List(Base(r), Str(a, "chart"), a["limit"]?.GetValue<int>() ?? 1000, a["offset"]?.GetValue<int>() ?? 0, ct);
        return IpcJson.ToNode(new { rows = page.Rows, totalCount = page.TotalCount, hasMore = page.HasMore, sessionId = page.SessionId });
    }

    /// <summary><c>catalog, id, targets[{kind, name, from}], limit</c> → <c>hits[{kind, name, id}], truncated</c>.</summary>
    private JsonNode? ReferrersOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        var targets = (a["targets"] as JsonArray ?? throw new ArgumentException("'targets' missing"))
            .OfType<JsonObject>().Select(t => new ReferrerSearch.Target(Str(t, "kind"), Str(t, "name"), OptDate(t, "from"))).ToList();
        var (hits, truncated) = _referrers.Find(Base(r), Str(a, "catalog"), Str(a, "id"), targets, a["limit"]?.GetValue<int>() ?? 50_000, ct);
        return IpcJson.ToNode(new { hits = hits.Select(h => new { kind = h.Kind, name = h.Name, id = h.Id }), truncated });
    }

    /// <summary>Register rows in the old adapter's shape (D34); kind = information | accumulation | accounting.</summary>
    private static RegisterKind Kind(string kind) => kind switch
    {
        "information" or "info" => RegisterKind.Information,
        "accumulation" => RegisterKind.Accumulation,
        "accounting" => RegisterKind.Accounting,
        var other => throw new ArgumentException($"kind must be information|accumulation|accounting, got '{other}'")
    };

    private JsonNode? RegisterOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        var kind = Kind(Str(a, "kind"));
        var page = _registers.List(Base(r), new RegisterQuery
        {
            Kind = kind,
            Register = Str(a, "register"),
            Limit = a["limit"]?.GetValue<int>() ?? 100,
            Offset = a["offset"]?.GetValue<int>() ?? 0,
            CursorDate = OptDate(a, "cursorDate"),
            Order = a["order"]?.GetValue<string>() ?? "desc",
            To = OptDate(a, "to"),
            SkipTotal = a["skipTotal"]?.GetValue<bool>() ?? false,
            Recorder = a["recorderId"]?.GetValue<string>() is { Length: > 0 } rid ? (Str(a, "recorderDocument"), rid) : null,
            SyncKeys = a["syncKeys"]?.GetValue<bool>() ?? false,
            AfterLine = a["afterLine"]?.GetValue<int>(),
            AfterKey = a["afterKey"]?.GetValue<string>()
        }, ct);
        return IpcJson.ToNode(new
        {
            rows = page.Rows, totalCount = page.TotalCount, nextCursorDate = page.NextCursorDate,
            nextCursorSkip = page.NextCursorSkip, hasMore = page.HasMore, sessionId = page.SessionId,
            nextLine = page.NextLine, nextKey = page.NextKey
        });
    }

    /// <summary>
    /// Connection test with a metadata probe — the old adapter's check that the session is
    /// alive, not just that Connect returned (main.os:2048 ТестСоединение.Метаданные.Имя).
    /// </summary>
    private JsonNode? TestOp(IpcRequest r, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var info = _m.Use(Base(r), ctx =>
        {
            // Fully qualified: this class's own Dispatch(...) method hides the Dispatch class.
            using var scope = new ComScope();
            var md = scope.Track(OneC.Interop.Dispatch.Get(ctx.Connection, "Метаданные", ctx.Error), "Метаданные");
            return new
            {
                configuration = OneC.Interop.Dispatch.GetString(md, "Имя", ctx.Error),
                synonym = OneC.Interop.Dispatch.GetString(md, "Синоним", ctx.Error),
                configurationVersion = OneC.Interop.Dispatch.GetString(md, "Версия", ctx.Error),
                platformVersion = ctx.Error.PlatformVersion
            };
        }, ct);
        return IpcJson.ToNode(new
        {
            info.configuration, info.synonym, info.configurationVersion, info.platformVersion,
            ms = sw.ElapsedMilliseconds
        });
    }

    /// <summary>
    /// A document from the old adapter's create body (D38): <c>docType, body, post?=true,
    /// exchange?</c>. <c>exchange=true</c> is refused — exchange mode posts without movements
    /// and is never used by this host (workspace rule, quirk Q1).
    /// </summary>
    private static JsonNode? Catalog(CatalogWritten c) => IpcJson.ToNode(new
    {
        id = c.Id, code = c.Code, name = c.Name, created = c.Created, idempotent = c.Idempotent,
        fillDiagnostics = c.Diagnostics.Count == 0 ? null : c.Diagnostics, sessionId = c.SessionId
    });

    private JsonNode? CreateOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        if (a["exchange"]?.GetValue<bool>() == true)
            throw new ArgumentException("exchange=true is not supported: exchange mode marks a document posted without its movements (D38)");
        var body = a["body"] as JsonObject ?? throw new ArgumentException("'body' must be the document as a JSON object");
        var c = _documentWriter.Create(Base(r), Str(a, "docType"), body, a["post"]?.GetValue<bool>() ?? true, ct,
                                       firstAttempt: a["firstAttempt"]?.GetValue<bool>() == true);
        return CreateAnswer(c);
    }

    /// <summary>The answer's <c>createdRefs</c>: <c>[{type, clientKey, ref, name}]</c>, only cards this write made; null
    /// (omitted) when none.</summary>
    private static object? CreatedRefsOf(DocumentCreated c) =>
        c.CreatedRefs.Count == 0 ? null : c.CreatedRefs.Select(x => new { type = x.Type, clientKey = x.ClientKey, @ref = x.Ref, name = x.Name });

    /// <summary>The answer's <c>resolvedRefs</c> (D59): <c>[{clientKey, type, ref, resolution, name}]</c>, existing cards a
    /// find-or-create spec resolved to (<c>reused</c> / <c>recovered</c>); null (omitted) when none.</summary>
    private static object? ResolvedRefsOf(DocumentCreated c) =>
        c.ResolvedRefs.Count == 0 ? null
        : c.ResolvedRefs.Select(x => new { clientKey = x.ClientKey, type = x.Type, @ref = x.Ref, resolution = x.Resolution, name = x.Name });

    /// <summary>The <c>document.create</c> answer. Pure (tested).</summary>
    internal static JsonNode? CreateAnswer(DocumentCreated c) =>
        IpcJson.ToNode(new
        {
            id = c.Id,
            number = c.Number,
            date = c.Date.ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture),
            posted = c.Posted,
            created = c.Created,
            idempotent = c.Idempotent,
            document = c.Document,
            requestedDocumentName = c.RequestedDocument,
            fillDiagnostics = c.Diagnostics.Count == 0 ? null : c.Diagnostics,
            sessionId = c.SessionId,
            createdRefs = CreatedRefsOf(c),
            createdRefsIncomplete = c.CreatedRefsIncomplete ? true : (bool?)null,
            resolvedRefs = ResolvedRefsOf(c)
        });

    /// <summary>Write v2 preflight: <c>docType, body</c> → <c>{valid, postingChecked:false, document, existing?, diagnostics}</c>. Nothing is written.</summary>
    private JsonNode? ValidateOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        var body = a["body"] as JsonObject ?? throw new ArgumentException("'body' must be the document as a JSON object");
        var v = _documentWriter.Validate(Base(r), Str(a, "docType"), body, ct);
        return IpcJson.ToNode(new
        {
            valid = v.Valid,
            postingChecked = v.PostingChecked,
            document = v.Document,
            existing = v.ExistingId is null ? null : new { id = v.ExistingId, number = v.ExistingNumber },
            diagnostics = v.Diagnostics
        });
    }

    /// <summary>The old PUT (D38): <c>docType, ref, fields{}, post?, autoUnpost?=false</c>.</summary>
    private JsonNode? UpdateOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        if (a["exchange"]?.GetValue<bool>() == true)
            throw new ArgumentException("exchange=true is not supported (D38)");
        var fields = a["fields"] as JsonObject ?? throw new ArgumentException("'fields' must be an object of the attributes to change");
        var u = _documentWriter.Update(Base(r), Str(a, "docType"), Str(a, "ref"), fields,
                                       a["post"]?.GetValue<bool>(), a["autoUnpost"]?.GetValue<bool>() ?? false, ct,
                                       a["expected"] as JsonObject, a["expectedVersion"]?.GetValue<string>());
        return IpcJson.ToNode(new
        {
            id = u.Id, updated = true, posted = u.Posted,
            autoUnposted = u.WasPosted && !u.Posted, reposted = u.WasPosted && u.Posted,
            fillDiagnostics = u.Diagnostics.Count == 0 ? null : u.Diagnostics, sessionId = u.SessionId
        });
    }

    private JsonNode? PostOp(IpcRequest r, JsonObject a, CancellationToken ct)
    {
        if (a["exchange"]?.GetValue<bool>() == true)
            throw new ArgumentException("exchange=true is not supported: exchange mode marks a document posted without its movements (D38)");
        var w = _writes.Post(Base(r), Str(a, "docType"), Str(a, "ref"), ct);
        return IpcJson.ToNode(new { id = w.Ref, posted = true, number = w.Number, sessionId = w.SessionId });
    }

    private static JsonNode WriteErrorData(string? document, string? writeMode, IReadOnlyList<WriteDiagnostic> diagnostics) =>
        IpcJson.ToNode(new { documentName = document, writeMode, fillDiagnostics = diagnostics })!;

    private static JsonNode? Write(WriteResult w) =>
        IpcJson.ToNode(new { @ref = w.Ref, number = w.Number, kind = w.Kind.ToString(), sessionId = w.SessionId });

    private JsonNode? Stats()
    {
        var s = ResourceSampler.Take("stats", _m.BudgetUsed, collect: false);
        var pools = _m.Stats();
        var (maxSessions, maxMb) = _m.Budget;
        return IpcJson.ToNode(new
        {
            workingSetMb = s.WorkingSetMb, privateMb = s.PrivateBytesMb, managedMb = s.ManagedHeapMb,
            threads = s.Threads, handles = s.Handles, cpuSeconds = s.CpuSeconds,
            comRefsLive = s.LiveComRefs, sessions = _m.BudgetUsed, inUse = pools.Sum(p => p.InUse),
            budgetSessions = maxSessions, budgetWorkingSetMb = maxMb, pools
        });
    }

    private JsonNode? BudgetOp(JsonObject a)
    {
        _m.SetBudget(a["maxSessions"]?.GetValue<int>() ?? throw new ArgumentException("'maxSessions' missing"),
                     a["maxWorkingSetMb"]?.GetValue<int>() ?? throw new ArgumentException("'maxWorkingSetMb' missing"));
        var (maxSessions, maxMb) = _m.Budget;
        return IpcJson.ToNode(new { maxSessions, maxWorkingSetMb = maxMb });
    }

    private static JsonNode? FaultOp(IpcRequest r, JsonObject a)
    {
        if (!HostFaults.Enabled) throw new ArgumentException("host faults are off (start with AIBA_HOST_FAULTS=1)");
        int ms = a["hangMs"]?.GetValue<int>() ?? 0, count = a["count"]?.GetValue<int>() ?? 1;
        string at = a["at"]?.GetValue<string>() ?? "call";
        bool fail = a["fail"]?.GetValue<bool>() == true;
        if (at == "write") HostFaults.ArmWriteHang(Base(r), ms, count, fail);
        else if (at == "call") HostFaults.ArmHang(Base(r), ms, count);
        else throw new ArgumentException("'at' is call or write");
        return IpcJson.ToNode(new { armed = ms > 0 && count > 0, hangMs = ms, count, at, fail });
    }

    // ---------------- argument helpers ----------------

    private static string Base(IpcRequest r) =>
        string.IsNullOrWhiteSpace(r.Base) ? throw new ArgumentException("'base' missing") : r.Base;

    private static string Str(JsonObject a, string k) =>
        a[k]?.GetValue<string>() is { Length: > 0 } s ? s : throw new ArgumentException($"'{k}' missing");

    /// <summary>A required whole number, sent as a JSON number or a numeric string (the old adapter took both).</summary>
    private static int Int(JsonObject a, string k) => a[k] switch
    {
        JsonValue v when v.TryGetValue(out int i) => i,
        JsonValue v when v.TryGetValue(out string? s) && int.TryParse(s, System.Globalization.NumberStyles.None,
                                                                         System.Globalization.CultureInfo.InvariantCulture, out int p) => p,
        _ => throw new ArgumentException($"'{k}' must be a whole number")
    };

    private static DateTime? OptDate(JsonObject a, string k) =>
        a[k] is JsonNode n ? DateTime.Parse(n.GetValue<string>(), null, System.Globalization.DateTimeStyles.RoundtripKind) : null;

    /// <summary>An optional array of metadata names.</summary>
    private static IReadOnlyList<string>? Names(JsonObject a, string k) =>
        a[k] is JsonArray arr ? arr.Select(n => n?.GetValue<string>() ?? throw new ArgumentException($"'{k}' holds a null")).ToList() : null;

    /// <summary>JSON scalars → CLR scalars. Strings that are ISO dates stay strings.</summary>
    private static Dictionary<string, object?> Scalars(JsonObject o, string what)
    {
        var d = new Dictionary<string, object?>();
        foreach (var (k, v) in o)
        {
            d[k] = v switch
            {
                null => null,
                JsonValue jv when jv.TryGetValue(out bool b) => b,
                JsonValue jv when jv.TryGetValue(out long l) => l,
                JsonValue jv when jv.TryGetValue(out decimal m) => m,
                JsonValue jv when jv.TryGetValue(out string? s) => s,
                _ => throw new ArgumentException($"{what} '{k}': only scalar values are allowed")
            };
        }
        return d;
    }

    // ---------------- error mapping ----------------

    public static IpcError FromOneC(OneCException oe)
    {
        // Not found only where the thrower said so (OneCException.NotFound): matching "not found" in the text made
        // a briefly missing 1Cv8.1CD, or an uninstalled comcntr.dll, read as "this table does not exist".
        string? kind =
            oe.Layer == OneCLayer.Host && oe.Message.Contains("not created by AIBA", StringComparison.Ordinal) ? ErrorKinds.Forbidden
            : oe.NotFound is not null ? ErrorKinds.NotFound
            : null;
        return new IpcError
        {
            Layer = oe.Layer.ToString(),
            Message = oe.Message,
            Hr = $"0x{oe.Hr:X8}",
            OneCCode = oe.OneCCode,
            Scode = $"0x{oe.SCode:X8}",
            Source = oe.OneCSource,
            Op = oe.Operation,
            Member = oe.Member,
            Base = oe.BaseName,
            PlatformVersion = oe.PlatformVersion,
            Retryable = oe.IsRetryable,
            SessionFatal = oe.IsSessionFatal,
            HostFatal = oe.IsHostFatal,
            Category = oe.Category,
            Kind = kind,
            NotFoundScope = oe.NotFound
        };
    }
}
