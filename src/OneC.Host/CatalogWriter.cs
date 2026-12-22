using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using OneC.Interop;
using OneC.Sessions;

namespace OneC.Host;

public sealed record CatalogWritten(string Id, string? Code, string Name, bool Created, bool Idempotent, IReadOnlyList<WriteDiagnostic> Diagnostics, int SessionId);

/// <summary>
/// Catalog writes for R9 (PYTHON_TO_RUST_MIGRATION_PLAN): create an item, and compare-and-set update.
/// Ownership is per operation (D53): a CREATE carries the AIBA marker in Комментарий and is idempotent
/// by it (so only catalogs that have a Комментарий); a COMPARE-AND-SET update reaches any existing item
/// — customer-created too, a core use case — by exact ref and only with the old values the caller read;
/// delete stays AIBA-owned and local (test cleanup). Values are converted by the document writer's own
/// rules (exact references, no item auto-created, a value 1C changes is an error).
/// <para>Compare-and-set: every field in <c>expected</c> must still hold that value in 1C, else
/// nothing is written and the answer names each field with what 1C holds now (<c>conflict</c>) —
/// a cloud that read the item earlier never overwrites a change it has not seen.</para>
/// </summary>
public sealed class CatalogWriter(WriteService writes)
{
    public const string CommentField = "Комментарий";

    /// <summary>The write schema of <paramref name="catalog"/> (<c>HasNumber</c> = it has a code), for the write metadata snapshot.</summary>
    internal static WriteSchema SchemaOf(SessionContext ctx, string catalog) => Schema(ctx, catalog);

    /// <summary>A catalog as the write path needs it: its attributes plus Наименование / Код.</summary>
    private static WriteSchema Schema(SessionContext ctx, string catalog) => SchemaCache.Get(ctx, "catalog-write", catalog, (c, name) =>
    {
        using var scope = new ComScope();
        var md = scope.Track(Dispatch.Get(c.Connection, "Метаданные", c.Error), "Метаданные");
        var meta = MetadataShapes.Find(c, scope, md, "Справочники", name, "catalog");
        var attrs = WriteSchemas.Fields(c, scope, meta);
        int nameLen = MetadataShapes.Length(c, meta, "ДлинаНаименования");
        if (nameLen > 0) attrs["Наименование"] = new FieldType(Array.Empty<string>(), true, nameLen, false, false, false, false);
        int codeLen = MetadataShapes.Length(c, meta, "ДлинаКода");
        if (codeLen > 0)
        {
            bool numeric = Dispatch.HasMember(meta, "ТипКода") &&
                           (Dispatch.Get(meta, "ТипКода", c.Error)?.ToString() ?? "").Contains("Число", StringComparison.Ordinal);
            attrs["Код"] = numeric ? new FieldType(Array.Empty<string>(), false, 0, true, false, false, false)
                                   : new FieldType(Array.Empty<string>(), true, codeLen, false, false, false, false);
        }
        // A subordinate catalog (ДоговорыКонтрагентов, БанковскиеСчета) is created under its Владелец — a standard
        // attribute, so not in Реквизиты: without it here every such create was refused as "has no 'Владелец'".
        // Its owner list (СписокОбъектовМетаданных) exposes no Получить over COM (DISP_E_UNKNOWNNAME, live
        // 2026-12-01), so the owner is a wide reference: the value names its own type, and 1C refuses a wrong one.
        var owners = scope.Track(Dispatch.Get(meta, "Владельцы", c.Error), "Владельцы");
        if (Dispatch.CallInt(owners, "Количество", c.Error) > 0) attrs["Владелец"] = OwnerField;
        // A hierarchical catalog's Родитель is a standard attribute too (D75: an item card made in its group was
        // refused as "has no 'Родитель'"); its value is one of this catalog's folders (Values resolves it so).
        if (CatalogSchemas.Get(c, name) is { Hierarchical: true })
            attrs[ParentField] = new FieldType(new[] { "CatalogRef." + name }, false, 0, false, false, false, false);
        return new WriteSchema(name, codeLen > 0, attrs, new Dictionary<string, WriteTabular>());
    });

    /// <summary>A subordinate catalog's Владелец: any reference, named by the value's own type.</summary>
    public static readonly FieldType OwnerField = new(Array.Empty<string>(), false, 0, false, false, false, Wide: true);

    /// <summary>A hierarchical catalog's parent folder.</summary>
    public const string ParentField = "Родитель";

    public CatalogWritten Create(string baseName, string catalog, JsonObject body, CancellationToken ct = default)
    {
        ReadService.ValidateIdentifier(catalog, nameof(catalog));
        string comment = (body[CommentField] as JsonValue)?.TryGetValue(out string? cs) == true ? cs! : "";
        string? marker = (body["_idempotencyMarker"] as JsonValue)?.TryGetValue(out string? ms) == true ? ms : null;
        // Write v2 (contract §1): a module token anywhere in the comment, as a whole word; otherwise the
        // first-generation rule — the comment starts with "<marker>:".
        bool token = Markers.IsToken(marker);
        if (!(comment.StartsWith(writes.CommentPrefix, StringComparison.Ordinal) || token && Markers.ContainsToken(comment, marker!)))
            throw WriteRejected.Bad($"'{CommentField}' must start with the AIBA marker ('{writes.CommentPrefix}…') or contain the marker token");
        if (marker is not null && (token ? !Markers.ContainsToken(comment, marker) : !comment.StartsWith(marker + ":", StringComparison.Ordinal)))
            throw WriteRejected.Bad(token ? $"'{CommentField}' must contain '{marker}' as a whole word (the idempotency marker)"
                                          : $"'{CommentField}' must start with '{marker}:' (the idempotency marker)");
        if (body.Select(kv => kv.Key).FirstOrDefault(k => k.StartsWith('_') && k != "_idempotencyMarker") is { } directive)
            throw WriteRejected.Bad($"directive '{directive}' is not accepted");

        var stripe = marker is null ? null
            : DocumentWriter.MarkerStripes[(uint)StringComparer.Ordinal.GetHashCode(baseName.ToLowerInvariant() + "|" + marker) % (uint)DocumentWriter.MarkerStripes.Length];
        // W3: one wait budget for stripe + gate + session; a deadline before the start is Busy.
        var waitUntil = WriteWait.Budget(writes.GateTimeout);
        if (stripe is not null) WriteWait.EnterStripe(stripe, marker!, waitUntil, ct);
        try
        {
            return writes.RunGated(baseName, WriteKind.Create, ct, waitUntilUtc: waitUntil, work: ctx =>
            {
                using var scope = new ComScope();
                var schema = Schema(ctx, catalog);
                if (schema.Attribute(CommentField) is null)
                    throw new WriteRejected($"Справочник.{catalog} has no {CommentField}: AIBA cannot mark an item there as its own", unprocessable: true,
                                            new[] { new WriteDiagnostic("catalog_not_ownable", WriteDiagnostic.Error, CommentField, "no Комментарий attribute") });
                if (marker is not null && FindByMarker(ctx, scope, catalog, marker) is { } found)
                    return Result(ctx, scope, found, created: false, idempotent: true, Array.Empty<WriteDiagnostic>());

                var diagnostics = new List<WriteDiagnostic>();
                var values = Values(ctx, scope, catalog, schema, body, diagnostics, pinnedIdsFinal: token);
                DocumentWriter.Reject(diagnostics, "could not be used");
                var catalogs = scope.Track(Dispatch.Get(ctx.Connection, "Справочники", ctx.Error), "Справочники");
                var manager = scope.Track(Dispatch.Get(catalogs, catalog, ctx.Error), catalog);
                var obj = scope.Track(Dispatch.Call(manager, "СоздатьЭлемент", ctx.Error), "item");
                foreach (var (field, value) in values) DocumentWriter.Set(ctx, obj, field, value, field, diagnostics);
                DocumentWriter.Reject(diagnostics, "were changed by 1C on the way in");
                DocumentWriter.WriteItem(ctx, obj, catalog, diagnostics);       // W4: a refusal explained like a posting one
                return Result(ctx, scope, obj, created: true, idempotent: false, diagnostics);
            });
        }
        finally { stripe?.Release(); }
    }

    /// <summary>
    /// Compare-and-set update of an existing item — a customer-created one too (D53: a core use case), by
    /// exact ref, and only with the old values the caller read (<paramref name="expected"/>, never empty).
    /// The ownership marker can neither be dropped from an AIBA item nor added to a customer's.
    /// </summary>
    public CatalogWritten CompareAndSet(string baseName, string catalog, string id, JsonObject expected, JsonObject set, CancellationToken ct = default)
    {
        ReadService.ValidateIdentifier(catalog, nameof(catalog));
        if (!Guid.TryParse(id, out _)) throw WriteRejected.Bad($"'{id}' is not a GUID");
        if (set.Count == 0) throw WriteRejected.Bad("'set' names no field to change");
        if (expected.Count == 0) throw WriteRejected.Bad("'expected' must name the old values of the fields the caller read (compare-and-set)");
        if (set.Select(kv => kv.Key).FirstOrDefault(k => k.StartsWith('_')) is { } directive)
            throw WriteRejected.Bad($"directive '{directive}' is not accepted");

        return writes.RunGated(baseName, WriteKind.Update, ct, ctx =>
        {
            using var scope = new ComScope();
            var schema = Schema(ctx, catalog);
            var obj = LoadByRef(ctx, scope, catalog, id);
            CheckMarker(ctx, obj, set, catalog);

            // Compare first: a field that moved since the caller read it stops the whole write.
            var conflicts = ExpectedState.Conflicts(ctx, obj, expected, null, f => schema.Attribute(f) is not null, $"Справочник.{catalog}");
            if (conflicts.Count > 0) throw ExpectedState.Refusal(conflicts);

            var diagnostics = new List<WriteDiagnostic>();
            var values = Values(ctx, scope, catalog, schema, set, diagnostics);
            DocumentWriter.Reject(diagnostics, "could not be used");
            foreach (var (field, value) in values) DocumentWriter.Set(ctx, obj, field, value, field, diagnostics);
            DocumentWriter.Reject(diagnostics, "were changed by 1C on the way in");
            DocumentWriter.WriteItem(ctx, obj, catalog, diagnostics);
            return Result(ctx, scope, obj, created: false, idempotent: false, diagnostics);
        });
    }

    /// <summary>Deletes an item AIBA owns — test cleanup through the local edge only; no cloud command does this.</summary>
    public string DeleteOwned(string baseName, string catalog, string id, CancellationToken ct = default)
    {
        ReadService.ValidateIdentifier(catalog, nameof(catalog));
        if (!Guid.TryParse(id, out _)) throw WriteRejected.Bad($"'{id}' is not a GUID");
        return writes.RunGated(baseName, WriteKind.Delete, ct, ctx =>
        {
            using var scope = new ComScope();
            var obj = LoadOwned(ctx, scope, catalog, id);
            Dispatch.Call(obj, "Удалить", ctx.Error);
            return id;
        });
    }

    /// <param name="pinnedIdsFinal">Write v2 (a module marker token): a pinned id that does not exist is an error (W2).</param>
    private static Dictionary<string, object?> Values(SessionContext ctx, ComScope scope, string catalog, WriteSchema schema, JsonObject fields,
                                                      List<WriteDiagnostic> diagnostics, bool pinnedIdsFinal = false)
    {
        var resolver = new RefResolver(ctx, scope, diagnostics) { PinnedIdsFinal = pinnedIdsFinal };
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (field, value) in fields)
        {
            if (field.StartsWith('_') || value is null) continue;
            if (schema.Attribute(field) is not { } type)
            {
                diagnostics.Add(new WriteDiagnostic("unknown_attribute", WriteDiagnostic.Error, field, $"Справочник.{catalog} has no '{field}'"));
                continue;
            }
            // The parent is looked for among this catalog's FOLDERS (an element named like the group is no parent).
            values[field] = field == ParentField && type.SingleRef is { } xml
                ? resolver.Folder(field, xml, value)
                : DocumentWriter.Convert(field, type, value, null, resolver, diagnostics);
        }
        return values;
    }

    /// <summary>A Комментарий in <paramref name="set"/> keeps ownership as it is: an AIBA item stays marked, a customer's never becomes AIBA's.</summary>
    private void CheckMarker(SessionContext ctx, object obj, JsonObject set, string what)
    {
        if (set[CommentField] is not JsonNode n) return;
        bool owned = Dispatch.HasMember(obj, CommentField) &&
                     Markers.IsOwnedComment(Dispatch.GetString(obj, CommentField, ctx.Error) ?? "", writes.CommentPrefix);
        bool marked = n is JsonValue v && v.TryGetValue(out string? c) && Markers.IsOwnedComment(c, writes.CommentPrefix);
        if (owned && !marked) throw WriteRejected.Bad($"'{CommentField}' must keep its AIBA marker ('{writes.CommentPrefix}…')");
        if (!owned && marked) throw WriteRejected.Bad($"'{CommentField}' of {what} must not take an AIBA marker: the item was not created by AIBA");
    }

    private static object LoadByRef(SessionContext ctx, ComScope scope, string catalog, string id)
    {
        var catalogs = scope.Track(Dispatch.Get(ctx.Connection, "Справочники", ctx.Error), "Справочники");
        var manager = scope.Track(Dispatch.Get(catalogs, catalog, ctx.Error), catalog);
        var uuid = scope.Track(Dispatch.Call(ctx.Connection, "NewObject", ctx.Error, "УникальныйИдентификатор", id), "UUID");
        var r = scope.Track(Dispatch.Call(manager, "ПолучитьСсылку", ctx.Error, uuid), "Ссылка");
        var obj = Dispatch.Call(r, "ПолучитьОбъект", ctx.Error);
        if (obj is null || !Marshal.IsComObject(obj))
            throw OneCException.Host($"Справочник.{catalog} {id} not found", ctx.Error, "CatalogUpdate", catalog, notFound: OneCException.MissingObject);
        scope.Add(obj, "item");
        return obj;
    }

    /// <summary>Owned items only: the local-edge test cleanup.</summary>
    private object LoadOwned(SessionContext ctx, ComScope scope, string catalog, string id)
    {
        var catalogs = scope.Track(Dispatch.Get(ctx.Connection, "Справочники", ctx.Error), "Справочники");
        var manager = scope.Track(Dispatch.Get(catalogs, catalog, ctx.Error), catalog);
        var uuid = scope.Track(Dispatch.Call(ctx.Connection, "NewObject", ctx.Error, "УникальныйИдентификатор", id), "UUID");
        var r = scope.Track(Dispatch.Call(manager, "ПолучитьСсылку", ctx.Error, uuid), "Ссылка");
        var obj = Dispatch.Call(r, "ПолучитьОбъект", ctx.Error);
        if (obj is null || !Marshal.IsComObject(obj))
            throw OneCException.Host($"Справочник.{catalog} {id} not found", ctx.Error, "CatalogUpdate", catalog, notFound: OneCException.MissingObject);
        scope.Add(obj, "item");
        string comment = Dispatch.HasMember(obj, CommentField) ? Dispatch.GetString(obj, CommentField, ctx.Error) ?? "" : "";
        if (!Markers.IsOwnedComment(comment, writes.CommentPrefix))
            throw OneCException.Host($"refused: Справочник.{catalog} {id} was not created by AIBA (comment does not start with '{writes.CommentPrefix}')",
                                     ctx.Error, "CatalogUpdate", catalog);
        return obj;
    }

    private static object? FindByMarker(SessionContext ctx, ComScope scope, string catalog, string marker)
    {
        bool token = Markers.IsToken(marker);
        var q = QueryKit.NewQuery(ctx, scope,
            $"ВЫБРАТЬ ПЕРВЫЕ {(token ? 50 : 5)} Т.Ссылка КАК r, Т.{CommentField} КАК c ИЗ Справочник.{catalog} КАК Т " +
            $"ГДЕ НЕ Т.ПометкаУдаления И Т.{CommentField} ПОДОБНО &m СПЕЦСИМВОЛ \"~\"");
        QueryKit.SetParameter(ctx, q, "m", token ? "%" + WriteService.EscapeLike(marker) + "%" : WriteService.EscapeLike(marker + ":") + "%");
        var cur = QueryKit.Execute(ctx, scope, q);
        while (cur.CallBool("Следующий", ctx.Error))
        {
            // ПОДОБНО ignores case: the comment must carry the marker exactly.
            string c = cur.Get("c", ctx.Error) as string ?? "";
            if (token ? !Markers.ContainsToken(c, marker) : !c.StartsWith(marker + ":", StringComparison.Ordinal)) continue;
            var r = scope.Track(cur.Get("r", ctx.Error), "Ссылка");
            return scope.Track(Dispatch.Call(r, "ПолучитьОбъект", ctx.Error), "item");
        }
        return null;
    }

    private static CatalogWritten Result(SessionContext ctx, ComScope scope, object obj, bool created, bool idempotent, IReadOnlyList<WriteDiagnostic> diagnostics)
    {
        var r = scope.Track(Dispatch.Get(obj, "Ссылка", ctx.Error), "Ссылка");
        string id = OneCValue.RefGuid(r, ctx) ?? throw OneCException.Host("written item has no readable reference", ctx.Error, "Catalog", "");
        string? code = Dispatch.HasMember(obj, "Код") ? Dispatch.Get(obj, "Код", ctx.Error)?.ToString()?.Trim() : null;
        string name = Dispatch.HasMember(obj, "Наименование") ? Dispatch.GetString(obj, "Наименование", ctx.Error) ?? "" : "";
        return new CatalogWritten(id, code, name, created, idempotent, diagnostics, ctx.SessionId);
    }
}
