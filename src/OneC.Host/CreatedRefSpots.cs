using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using OneC.Interop;
using OneC.Sessions;

namespace OneC.Host;

/// <summary>
/// A place in a document body where the body asked for a catalog item to be created: a header field, or a column of
/// one row of a tabular section (rows in body order, 0-based). <see cref="Name"/> = the <c>Наименование</c> the
/// create spec gave the card, when it gave one: what identifies the card found there as the one this body made.
/// <see cref="Conditional"/> = the spec asked to create only when nothing matched (<c>allowCreate</c>): the card found
/// there may be an existing one the write reused (an exact-name Номенклатура, D57), so it is never reported as created.
/// </summary>
public sealed record RefSpot(string? Type, string? ClientKey, string Field, string? Section, int? Row, string? Name = null,
                             bool Conditional = false);

/// <summary>The cards read back from a document, and whether every spot gave one that matched what the body asked to
/// create. <see cref="Complete"/> false = some spots were skipped (an empty value, a row that is gone, a card of
/// another type or name, a <see cref="RefSpot.Conditional"/> spot, more than <see cref="CreatedRefSpots.MaxSpots"/> spots): the caller must not treat the list
/// as everything the write created.</summary>
public sealed record RecoveredRefs(IReadOnlyList<CreatedRef> Refs, bool Complete)
{
    /// <summary>The cards found at <see cref="RefSpot.Conditional"/> spots, verified like the others: created or reused
    /// cannot be told, so each is <see cref="ResolvedRef.Recovered"/> (D59) — never in <see cref="Refs"/>.</summary>
    public IReadOnlyList<ResolvedRef> Resolved { get; init; } = Array.Empty<ResolvedRef>();
}

/// <summary>
/// GPT review of the fence pack: a write whose answer was lost settles by its marker (or a retry finds its own
/// document); the cards it created were committed in the same transaction as the document, so the document still
/// points at them where the body asked to create. Reading those places gives back the answer's <c>createdRefs</c>.
/// Each card is checked before it is reported (GPT follow-up review): its ACTUAL catalog (from 1C's metadata, never
/// the caller's word) must be the asked type, and its <c>Наименование</c> the name the body gave it, so a row that
/// moved or a field that was edited never attributes another card. Nothing is guessed; anything unverified makes the
/// answer incomplete. A conditional (<c>allowCreate</c>) spot's card is reported as <c>resolvedRefs</c> «recovered»
/// (D59), never as created.
/// </summary>
public static class CreatedRefSpots
{
    public const int MaxSpots = 200;

    /// <summary>The spots of a parsed body: each header value and tabular cell whose spec itself asks to create (a card
    /// created for another card's attribute is not on the document; an existing card with a created attribute is not
    /// a created card). All of them: <see cref="Read"/> reads at most <see cref="MaxSpots"/> and says it was partial.</summary>
    public static IReadOnlyList<RefSpot> Of(DocumentWriteBody body)
    {
        var spots = new List<RefSpot>();
        foreach (var (field, value) in body.Header)
            if (value is JsonObject spec && RefResolver.CreatesItself(spec))
                spots.Add(new RefSpot(TypeOf(spec), Str(spec, "clientKey"), field, null, null, Str(spec, "Наименование")?.Trim(),
                                      RefResolver.CreatesOnlyOnMiss(spec)));
        foreach (var (section, rows) in body.Tabular)
            for (int i = 0; i < rows.Count; i++)
                foreach (var (column, value) in rows[i])
                    if (value is JsonObject spec && RefResolver.CreatesItself(spec))
                        spots.Add(new RefSpot(TypeOf(spec), Str(spec, "clientKey"), column, section, i, Str(spec, "Наименование")?.Trim(),
                                              RefResolver.CreatesOnlyOnMiss(spec)));
        return spots;
    }

    /// <summary>The <c>refsAt</c> argument of <c>findMarker</c>: <c>[{field, section?, row?, type?, clientKey?, name?,
    /// conditional?}]</c>. Anything malformed refuses the call (never a silent partial answer).</summary>
    public static IReadOnlyList<RefSpot> Parse(JsonNode? node)
    {
        if (node is null) return Array.Empty<RefSpot>();
        if (node is not JsonArray a || a.Count > MaxSpots)
            throw WriteRejected.Bad($"'refsAt' must be an array of at most {MaxSpots} spots");
        var spots = new List<RefSpot>(a.Count);
        foreach (var n in a)
        {
            if (n is not JsonObject o || o.Any(kv => kv.Key is not ("field" or "section" or "row" or "type" or "clientKey" or "name" or "conditional")))
                throw WriteRejected.Bad("'refsAt' spot must be {field, section?, row?, type?, clientKey?, name?, conditional?}");
            string field = Str(o, "field") ?? throw WriteRejected.Bad("'refsAt' spot needs 'field'");
            string? section = Str(o, "section");
            int? row = o["row"] is JsonValue rv && rv.TryGetValue<int>(out int r) ? r : null;
            string? type = Str(o, "type");
            bool conditional = o["conditional"] switch
            {
                null => false,
                JsonValue cv when cv.TryGetValue<bool>(out bool c) => c,
                _ => throw WriteRejected.Bad("'refsAt' spot: 'conditional' is a boolean")
            };
            ReadService.ValidateIdentifier(field, "refsAt.field");
            if (section is not null) ReadService.ValidateIdentifier(section, "refsAt.section");
            if ((section is null) != (row is null) || row is < 0 or > 100_000)
                throw WriteRejected.Bad("'refsAt' spot: 'section' and 'row' (0-based) come together");
            if (type is not null && !type.StartsWith("CatalogRef.", StringComparison.Ordinal))
                throw WriteRejected.Bad("'refsAt' spot: 'type' must be a CatalogRef");
            spots.Add(new RefSpot(type, Str(o, "clientKey"), field, section, row, Str(o, "name")?.Trim(), conditional));
        }
        return spots;
    }

    /// <summary>Is the card found at a spot the one the body asked to create there? Its actual catalog must be the
    /// asked type (when the body named one), and its name the asked name (when the body gave one; 1C keeps what was
    /// written, trimmed). PURE.</summary>
    public static bool Verified(RefSpot spot, string actualType, string actualName) =>
        (spot.Type is null || string.Equals(spot.Type, actualType, StringComparison.Ordinal))
        && (spot.Name is null || string.Equals(spot.Name, actualName.Trim(), StringComparison.Ordinal));

    /// <summary>What the card read at <paramref name="spot"/> is reported as: nothing when it is not the one asked for
    /// (<see cref="Verified"/>); at a <see cref="RefSpot.Conditional"/> spot, where created and reused cannot be told,
    /// <see cref="ResolvedRef.Recovered"/> — never created (D59); else created. PURE.</summary>
    public static (CreatedRef? Created, ResolvedRef? Resolved) Report(RefSpot spot, string type, string guid, string name) =>
        !Verified(spot, type, name) ? (null, null)
        : spot.Conditional ? (null, new ResolvedRef(type, spot.ClientKey, guid, ResolvedRef.Recovered, name))
        : (new CreatedRef(type, spot.ClientKey, guid, name), null);

    /// <summary>The catalog references the document <paramref name="guid"/> holds at <paramref name="spots"/>, each
    /// verified (<see cref="Verified"/>); <see cref="RecoveredRefs.Complete"/> false when any spot gave nothing
    /// verified or there were more than <see cref="MaxSpots"/>.</summary>
    internal static RecoveredRefs Read(SessionContext ctx, ComScope scope, string docName, string guid, IReadOnlyList<RefSpot> spots)
    {
        if (spots.Count == 0) return new RecoveredRefs(Array.Empty<CreatedRef>(), true);
        bool complete = spots.Count <= MaxSpots;
        var docs = scope.Track(Dispatch.Get(ctx.Connection, "Документы", ctx.Error), "Документы");
        var manager = scope.Track(Dispatch.Get(docs, docName, ctx.Error), docName);
        var uuid = scope.Track(Dispatch.Call(ctx.Connection, "NewObject", ctx.Error, "УникальныйИдентификатор", guid), "UUID");
        var doc = scope.Track(Dispatch.Call(manager, "ПолучитьСсылку", ctx.Error, uuid), "Ссылка");
        var sections = new Dictionary<string, object>(StringComparer.Ordinal);
        var created = new List<CreatedRef>();
        var resolved = new List<ResolvedRef>();
        foreach (var s in spots.Take(MaxSpots))
        {
            // Created or reused? The document cannot tell (the card bears the asked name either way): never reported as
            // created — its card goes to resolvedRefs as recovered — and the created list may be partial.
            if (s.Conditional) complete = false;
            object? value;
            if (s.Section is null) value = Dispatch.Get(doc, s.Field, ctx.Error);
            else
            {
                if (!sections.TryGetValue(s.Section, out var ts))
                    sections[s.Section] = ts = scope.Track(Dispatch.Get(doc, s.Section, ctx.Error), s.Section);
                if (s.Row!.Value >= System.Convert.ToInt32(Dispatch.Call(ts, "Количество", ctx.Error))) { complete = false; continue; }
                var row = scope.Track(Dispatch.Call(ts, "Получить", ctx.Error, s.Row.Value), "row");
                value = Dispatch.Get(row, s.Field, ctx.Error);
            }
            if (value is null || !Marshal.IsComObject(value)) { complete = false; continue; }
            scope.Add(value, s.Field);
            if (Dispatch.Call(value, "Пустая", ctx.Error) is true) { complete = false; continue; }
            string? refGuid = OneCValue.RefGuid(value, ctx);
            string? type = CatalogType(ctx, scope, value);
            if (refGuid is null || type is null) { complete = false; continue; }
            string name = "";
            try { name = (Dispatch.Get(value, "Наименование", ctx.Error) as string)?.Trim() ?? ""; }
            catch (OneCException) { /* a catalog without a description */ }
            switch (Report(s, type, refGuid, name))
            {
                case ({ } c, _): created.Add(c); break;
                case (_, { } r): resolved.Add(r); break;
                default: complete = false; break;
            }
        }
        return new RecoveredRefs(created, complete) { Resolved = resolved };
    }

    private static string? CatalogType(SessionContext ctx, ComScope scope, object value)
    {
        var meta = scope.Track(Dispatch.Call(value, "Метаданные", ctx.Error), "Метаданные");
        string full = Dispatch.Call(meta, "ПолноеИмя", ctx.Error) as string ?? "";
        return full.StartsWith("Справочник.", StringComparison.Ordinal) ? "CatalogRef." + full["Справочник.".Length..] : null;
    }

    private static string? TypeOf(JsonObject spec) =>
        Str(spec, "type") is { } t && t.StartsWith("CatalogRef.", StringComparison.Ordinal) ? t : null;

    private static string? Str(JsonObject o, string k) =>
        o[k] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;
}
