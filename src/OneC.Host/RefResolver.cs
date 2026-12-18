using System.Text.Json.Nodes;
using OneC.Interop;
using OneC.Sessions;

namespace OneC.Host;

/// <summary>What the resolver needs to know about a referenced table; cached per base. <see cref="AttributeRefs"/>: an
/// attribute whose type is exactly ONE reference or enum type → that type's XML name (<c>CatalogRef.ЕдиницыИзмерения</c>,
/// <c>EnumRef.СтавкиНДС</c>), plus <c>Родитель</c> → this catalog when it is hierarchical. A created card's value with no
/// <c>type</c> is resolved as that type.</summary>
internal sealed record RefTable(
    string Kind,
    string Name,
    bool HasName,
    bool HasCode,
    bool HasNumber,
    bool HasOwner,
    bool HasFolders,
    IReadOnlySet<string> Attributes,
    IReadOnlyDictionary<string, string>? EnumValues,
    IReadOnlyDictionary<string, string> AttributeRefs)
{
    /// <summary>Is <paramref name="attribute"/> one a created card may set: one of its Реквизиты, or a typed standard
    /// attribute (<c>Родитель</c> of a hierarchical catalog).</summary>
    public bool Settable(string attribute) => Attributes.Contains(attribute) || AttributeRefs.ContainsKey(attribute);

    public string Table => Kind + "." + Name;

    public string Managers => Kind switch
    {
        "Справочник" => "Справочники",
        "Документ" => "Документы",
        "ПланСчетов" => "ПланыСчетов",
        "ПланВидовХарактеристик" => "ПланыВидовХарактеристик",
        "ПланВидовРасчета" => "ПланыВидовРасчета",
        "Перечисление" => "Перечисления",
        _ => throw new InvalidOperationException(Kind)
    };

    private static readonly (string Xml, string Kind)[] Kinds =
    {
        ("CatalogRef.", "Справочник"), ("DocumentRef.", "Документ"), ("ChartOfAccountsRef.", "ПланСчетов"),
        ("ChartOfCharacteristicTypesRef.", "ПланВидовХарактеристик"), ("ChartOfCalculationTypesRef.", "ПланВидовРасчета"),
        ("EnumRef.", "Перечисление")
    };

    /// <summary>(Справочник, Контрагенты) for <c>CatalogRef.Контрагенты</c>; null for a type writes do not resolve.</summary>
    public static (string Kind, string Name)? Parse(string xmlType)
    {
        foreach (var (xml, kind) in Kinds)
            if (xmlType.StartsWith(xml, StringComparison.Ordinal) && xmlType.Length > xml.Length)
                return (kind, xmlType[xml.Length..]);
        return null;
    }
}

/// <summary>A catalog item a write created: its type (<c>CatalogRef.Номенклатура</c>), the caller's <c>clientKey</c> for
/// it (e.g. <c>product-line-1</c>), its GUID and name.</summary>
public sealed record CreatedRef(string Type, string? ClientKey, string Ref, string Name);

/// <summary>A find-or-create spec (<c>allowCreate</c> / <c>СоздатьЕслиНетоПусто</c>) that resolved to a card this write did
/// NOT create (D59, the answer's <c>resolvedRefs</c>): <see cref="Reused"/> — the write found it and checked its identity;
/// <see cref="Recovered"/> — read back by marker, where created and reused cannot be told apart.</summary>
public sealed record ResolvedRef(string Type, string? ClientKey, string Ref, string Resolution, string Name)
{
    public const string Reused = "reused";
    public const string Recovered = "recovered";
}

/// <summary>What a found card holds in one identity attribute (D59): a string, a boolean, or a reference (its GUID, name
/// and code). All null = empty, never a conflict.</summary>
internal sealed record CardValue(string? Text = null, bool? Flag = null, string? RefId = null, string? RefName = null, string? RefCode = null);

/// <summary>
/// Turns a payload value into a 1C reference for one write (D38). The old adapter's
/// НайтиСправочникПоРеквизитам (main.os:9460) searched by name prefix, took the first hit
/// whatever its owner or deletion mark, and created a catalog item on a miss. Here:
/// <list type="bullet">
/// <item>an <c>id</c> is authoritative when the object exists (a dead one is reported, then the other keys are tried — except for a write v2 body, where it is an error: <see cref="PinnedIdsFinal"/>);</item>
/// <item>the strongest key the payload gives — ИНН, account number, code, document number — decides; a miss on it is a miss, never a fall back to the name;</item>
/// <item>matches are exact, active (no deletion mark), not folders (only folders for a created card's <c>Родитель</c>), and scoped to the owner when there is one;</item>
/// <item>two matches are an error, not a pick;</item>
/// <item>nothing is created unless the payload asks for it (<c>СоздатьНовый</c> / <c>forceCreate</c>, or <c>allowCreate</c> for a bank account or a Номенклатура card — created only when nothing matches; a match is reused only when its identity attributes agree, and is reported in <see cref="Resolved"/>, D59).</item>
/// </list>
/// Every failure becomes an ERROR diagnostic; the writer refuses the document when there is one.
/// References returned are owned by the writer's scope. Session thread only.
/// </summary>
internal sealed class RefResolver
{
    /// <summary>Never created, whatever the payload says (the old list, main.os:338).</summary>
    private static readonly string[] NeverCreate = { "Справочник.Организации", "ПланСчетов.", "Документ.", "ПланВидовРасчета." };

    private readonly SessionContext _ctx;
    private readonly ComScope _scope;
    private readonly List<WriteDiagnostic> _diagnostics;
    private readonly Dictionary<string, object> _cache = new(StringComparer.Ordinal);

    public RefResolver(SessionContext ctx, ComScope scope, List<WriteDiagnostic> diagnostics)
    {
        _ctx = ctx;
        _scope = scope;
        _diagnostics = diagnostics;
    }

    /// <summary>
    /// W2 (write v2 bodies): an <c>id</c> the caller pinned is final — when it does not exist in this base the
    /// value is an ERROR, never a fall back to the name / code. v2 ids come from the cloud mirror, which can be
    /// stale; a name match would bind a payment to another object that happens to share the name, and post it.
    /// </summary>
    public bool PinnedIdsFinal { get; init; }

    /// <summary>Preflight (<c>document.validate</c>): an item the payload asks to create is reported (<c>would_create</c>), never made.</summary>
    public bool DryRun { get; init; }

    /// <summary>The catalog items this write created, in order (the answer's <c>createdRefs</c>, GPT order 6).</summary>
    public List<CreatedRef> Created { get; } = new();

    /// <summary>The existing cards this write's find-or-create specs resolved to, in order (the answer's <c>resolvedRefs</c>,
    /// D59): never in <see cref="Created"/>.</summary>
    public List<ResolvedRef> Resolved { get; } = new();

    /// <summary>A payload value asks for an item to be created (<c>СоздатьНовый</c> / <c>forceCreate</c> / <c>allowCreate</c>),
    /// at any depth. Pure.</summary>
    public static bool AsksToCreate(JsonNode? v) => v switch
    {
        JsonObject o => o.Any(kv => (CreateFlags.Contains(kv.Key) && kv.Value is JsonValue jv && jv.TryGetValue(out bool b) && b)
                                    || AsksToCreate(kv.Value)),
        JsonArray a => a.Any(AsksToCreate),
        _ => false
    };

    /// <summary>This spec itself asks to create its item (a flag on it, not on a nested attribute's spec).</summary>
    public static bool CreatesItself(JsonObject spec) =>
        spec.Any(kv => CreateFlags.Contains(kv.Key) && kv.Value is JsonValue jv && jv.TryGetValue(out bool b) && b);

    /// <summary>This spec asks to create its item only when nothing matches (<c>allowCreate</c> / <c>СоздатьЕслиНетоПусто</c>,
    /// no <c>СоздатьНовый</c> / <c>forceCreate</c>): the item found at its place later may be an existing one the write
    /// reused, not one it made.</summary>
    public static bool CreatesOnlyOnMiss(JsonObject spec) =>
        CreatesItself(spec) && !spec.Any(kv => kv.Key is "СоздатьНовый" or "forceCreate" && kv.Value is JsonValue jv && jv.TryGetValue(out bool b) && b);

    private static readonly string[] CreateFlags = { "СоздатьНовый", "forceCreate", "СоздатьЕслиНетоПусто", "allowCreate" };

    /// <summary>Where <c>allowCreate</c> / <c>СоздатьЕслиНетоПусто</c> is honoured: a bank account (by its key), a product
    /// card (by its exact Наименование: two queued receipts for one new item never mint two cards, and a card 1C already
    /// holds under that name is reused), a customs declaration number (by its Код, else its exact Наименование: the
    /// receipt and the ГТДИмпорт of one declaration name ONE element, D-VED-1), a country (by its ОКСМ Код from the
    /// declaration: never minted under a made-up code).</summary>
    internal const string GtdNumbers = "CatalogRef.НомераГТД";

    /// <summary>A coded НомераГТД looked up without its Код (by Наименование): its Код must then be checked (D-VED-1).</summary>
    internal static bool GtdFoundByName(string table, bool hasCode, string? keyField) =>
        table == "Справочник.НомераГТД" && hasCode && keyField != "Код";

    /// <summary>Does the element's Код hold the declaration number it was found under? Exact, ignoring outer blanks; an
    /// empty Код never does.</summary>
    internal static bool GtdCodeHolds(string number, string? code) =>
        number.Trim().Length > 0 && string.Equals(number.Trim(), code?.Trim(), StringComparison.Ordinal);

    private static bool AllowsCreateOnMiss(RefTable t) =>
        t.Table is "Справочник.БанковскиеСчета" or "Справочник.Номенклатура" or "Справочник.НомераГТД"
            || (t.Table == "Справочник.СтраныМира" && t.HasCode);

    /// <summary>The diagnostic for a pinned id that resolves to nothing: ERROR when ids are final, else the old WARN-and-go-on.</summary>
    internal static WriteDiagnostic StaleId(string field, string table, string id, bool final) =>
        final
            ? new WriteDiagnostic("pinned_ref_missing", WriteDiagnostic.Error, field,
                                  $"{table} {id} does not exist in this base; a pinned id never falls back to a name or code match (write v2) — refresh the mirror or send the id that exists")
            : new WriteDiagnostic("stale_ref_id_ignored", WriteDiagnostic.Warn, field, $"{table} {id} does not exist; trying the other keys");

    /// <summary>A reference for <paramref name="field"/>, or null with an ERROR diagnostic.</summary>
    /// <param name="ownerHint">The owner to scope by when the value names none (the document's Организация for СчетОрганизации, …).</param>
    public object? Resolve(string field, FieldType type, JsonNode value, object? ownerHint)
    {
        try
        {
            return value switch
            {
                JsonObject spec => FromSpec(field, type, spec, ownerHint),
                JsonValue v when v.TryGetValue(out string? s) => FromText(field, type, s, ownerHint),
                _ => Fail(field, "reference_value_invalid", $"expected an object {{\"type\": …}} or a string, got {value.ToJsonString()}")
            };
        }
        catch (OneCException e) when (e.Layer == OneCLayer.Runtime)
        {
            return Fail(field, "reference_lookup_failed", e.Message);
        }
    }

    // ---------------- fill-empty helpers (no diagnostics of their own) ----------------

    /// <summary>The enum value named <paramref name="name"/> of the field's only enum type, or null.</summary>
    public object? TryEnum(FieldType type, string name)
    {
        var xml = type.Refs.Where(r => r.StartsWith("EnumRef.", StringComparison.Ordinal)).SingleOrDefaultIfMany();
        if (xml is null || RefTable.Parse(xml) is not { } kn) return null;
        var t = Table(kn.Kind, kn.Name);
        return EnumName(t, name) is { } n && n == name ? EnumRef(t, n) : null;
    }

    /// <summary>
    /// The bank account to use when the payload gave none: the owner's ОсновнойБанковскийСчет
    /// when it is set and active, else the owner's only active account. Null when there is no
    /// such single answer, with the number of active accounts found. The old fill took the
    /// owner's first account whatever its state (main.os:3930, quirk Q19).
    /// </summary>
    public (object? Account, int Active) DefaultAccount(string accountXml, string ownerTable, object owner)
    {
        if (RefTable.Parse(accountXml) is not { } kn) return (null, 0);
        var accounts = Table(kn.Kind, kn.Name);
        if (RefTable.Parse(ownerTable) is { } okn && Table(okn.Kind, okn.Name) is { } ot && ot.Attributes.Contains("ОсновнойБанковскийСчет"))
        {
            using var s = new ComScope();
            var q = QueryKit.NewQuery(_ctx, s,
                $"ВЫБРАТЬ Т.ОсновнойБанковскийСчет КАК a ИЗ {ot.Table} КАК Т " +
                "ГДЕ Т.Ссылка = &o И НЕ Т.ОсновнойБанковскийСчет.ПометкаУдаления");
            QueryKit.SetParameter(_ctx, q, "o", owner);
            var cur = QueryKit.Execute(_ctx, s, q);
            if (cur.CallBool("Следующий", _ctx.Error))
            {
                var a = _scope.Track(cur.Get("a", _ctx.Error), "ОсновнойБанковскийСчет");
                if (OneCValue.RefGuid(a, _ctx) is { } g && g != LegacyValue.EmptyGuid) return (a, 1);
            }
        }
        var hits = Search(accounts, owner, folders: false);
        return hits.Count == 1 ? (hits[0], 1) : (null, hits.Count);
    }

    // ---------------- entry points ----------------

    private object? FromSpec(string field, FieldType type, JsonObject spec, object? ownerHint)
    {
        string? xml = Str(spec, "type");
        if (xml is null)
        {
            xml = type.SingleRef ?? type.Refs.Where(r => !r.StartsWith("EnumRef.", StringComparison.Ordinal)).SingleOrDefaultIfMany();
            if (xml is null)
                return Fail(field, "reference_type_missing",
                            $"the value must name its 'type'; the field accepts {Accepts(type)}");
        }
        else if (!type.Wide && !type.Refs.Contains(xml))
            return Fail(field, "reference_type_not_accepted", $"'{xml}' is not a type of this field; it accepts {Accepts(type)}");

        if (RefTable.Parse(xml) is not { } kn)
            return Fail(field, "reference_type_unsupported", $"'{xml}' cannot be resolved by the write path");
        var table = Table(kn.Kind, kn.Name);
        if (table.Kind == "Перечисление")
            return EnumValue(field, table, Str(spec, "value") ?? Str(spec, "name") ?? Str(spec, "Наименование") ?? Str(spec, "synonym") ?? Str(spec, "Синоним"));

        object? owner = ownerHint;
        if ((spec["Владелец"] ?? spec["owner"]) is { } ownerNode)
        {
            owner = OwnerOf(field, ownerNode);
            if (owner is null) return null;                      // already reported
        }
        return Lookup(field, table, spec, owner);
    }

    /// <summary>
    /// A bare string for a reference field: an enum value name/synonym, or the exact
    /// Наименование / Код of one active object across the field's reference types. The old code
    /// tried each type in turn and created an item named by the string in the first catalog
    /// that allowed it (quirk Q10); here more than one match across the types is an error.
    /// </summary>
    private object? FromText(string field, FieldType type, string text, object? ownerHint)
    {
        if (string.IsNullOrWhiteSpace(text)) return Fail(field, "reference_value_invalid", "empty string");
        if (type.Wide) return Fail(field, "reference_type_missing", "this field accepts many types; send {\"type\": …} with the value");
        // A customs declaration number named by text is found by its Код (its exact Наименование where the catalog has no
        // code) and created on a miss (D-VED-1): the relay did the same, and only the field's own type says whether
        // НомерГТД is this catalog or a plain string.
        if (type.SingleRef == GtdNumbers && RefTable.Parse(GtdNumbers) is { } gk)
        {
            var gt = Table(gk.Kind, gk.Name);
            var spec = new JsonObject { [gt.HasCode ? "Код" : "Наименование"] = text.Trim(), ["allowCreate"] = true };
            if (gt.HasCode && gt.HasName) spec["Наименование"] = text.Trim();
            return FromSpec(field, type, spec, ownerHint);
        }

        var hits = new List<object>();
        foreach (var xml in type.Refs)
        {
            if (RefTable.Parse(xml) is not { } kn) continue;
            var table = Table(kn.Kind, kn.Name);
            if (table.Kind == "Перечисление")
            {
                if (EnumName(table, text) is { } name) hits.Add(EnumRef(table, name));
                continue;
            }
            if (table.Kind == "Документ") continue;              // a document is never named by text
            object? owner = table.HasOwner ? ownerHint : null;
            if (table.HasName) hits.AddRange(Search(table, owner, folders: false, ("Наименование", text)));
            if (hits.Count == 0 && table.HasCode) hits.AddRange(Search(table, owner, folders: false, ("Код", text)));
        }
        return hits.Count switch
        {
            1 => hits[0],
            0 => Fail(field, "unresolved_reference", $"no active {string.Join(" / ", type.Refs)} named or coded '{text}'"),
            _ => Fail(field, "ambiguous_reference", $"'{text}' matches {hits.Count} objects; send an id or a key that tells them apart")
        };
    }

    // ---------------- lookup ----------------

    /// <param name="folders">Search among folders instead of elements (a created card's <c>Родитель</c>); an id stays authoritative.</param>
    private object? Lookup(string field, RefTable t, JsonObject spec, object? owner, bool folders = false)
    {
        bool create = Flag(spec, "СоздатьНовый", "forceCreate");
        bool allowCreate = AllowsCreateOnMiss(t) && Flag(spec, "СоздатьЕслиНетоПусто", "allowCreate");
        string? id = Str(spec, "id") ?? Str(spec, "uuid") ?? Str(spec, "uid");
        if (id is not null)
        {
            if (!Guid.TryParse(id, out _)) return Fail(field, "reference_value_invalid", $"'{id}' is not a GUID");
            // A pinned id is the caller's own pick: reported as reused, never checked against the spec.
            if (ById(field, t, id) is { } byId) return allowCreate && !create ? Reuse(field, t, spec, byId, check: false) : byId;
            var stale = StaleId(field, t.Table, id, PinnedIdsFinal);
            _diagnostics.Add(stale);
            if (stale.Level == WriteDiagnostic.Error) return null;
        }

        string? name = t.HasName ? Str(spec, "Наименование") ?? Str(spec, "name") : null;
        var key = PrimaryKey(t, spec);
        // A product card that may be created is found by its exact name only: the name is what it is created with.
        bool byName = allowCreate && t.Table == "Справочник.Номенклатура";
        if (allowCreate && t.Table == "Справочник.СтраныМира" && key is not { Field: "Код" })
            return Fail(field, "reference_key_missing", $"a {t.Table} with 'allowCreate' is found and created by its ОКСМ Код; none was given");
        // D-VED-1 identity (GPT): a coded НомераГТД holds the declaration number in its Код, which is how every other
        // write of the declaration finds it. Found by its Наименование alone it is reused only when its Код is that
        // number; it is never created without one (the base would number it, and the next write would make another).
        bool gtdByName = GtdFoundByName(t.Table, t.HasCode, key?.Field);
        if (allowCreate && gtdByName)
            return Fail(field, "reference_key_missing", $"a {t.Table} with 'allowCreate' is found and created by its Код (the declaration number); none was given");

        if (create) return Create(field, t, spec, owner, key, name);

        List<object> hits;
        if (byName)
        {
            if (name is null)
                return Fail(field, "reference_key_missing", $"a {t.Table} with 'allowCreate' is found by its exact Наименование; none was given");
            hits = Search(t, owner, folders, ("Наименование", name));
        }
        else if (key is { } k)
        {
            hits = Search(t, owner, folders, k);
            if (hits.Count > 1 && name is not null) hits = Search(t, owner, folders, k, ("Наименование", name));
        }
        else if (name is not null) hits = Search(t, owner, folders, ("Наименование", name));
        else if (id is not null) return Fail(field, "unresolved_reference", $"{t.Table} {id} does not exist and no other key was given");
        else return Fail(field, "reference_key_missing", $"no id, ИНН, code, number or name to find a {t.Table} by");

        if (gtdByName && hits.Count == 1 && name is not null)
        {
            string? code = System.Convert.ToString(Dispatch.Get(hits[0], "Код", _ctx.Error), System.Globalization.CultureInfo.InvariantCulture);
            if (!GtdCodeHolds(name, code))
                return Fail(field, "gtd_number_identity_mismatch",
                            $"the {t.Table} named '{name}' holds Код '{code?.Trim()}', not that declaration number; send its id or fix the element in 1C");
        }
        // With allowCreate: an existing card — checked against the spec's identity, reported as reused, never in Created.
        if (hits.Count == 1) return allowCreate ? Reuse(field, t, spec, hits[0], check: true) : hits[0];
        if (hits.Count > 1 && key is { Field: "НомерСчета" } acc && t.Table == "Справочник.БанковскиеСчета"
            && LastUsedAccount(field, t, hits) is { } used)
        {
            _diagnostics.Add(new WriteDiagnostic("duplicate_bank_account", WriteDiagnostic.Info, field,
                $"several active cards share НомерСчета = '{acc.Value}'; used the only one this organization's posted {DocumentTable} of the last year carry"));
            return allowCreate ? Reuse(field, t, spec, used, check: true) : used;
        }
        if (hits.Count > 1)
            return Fail(field, "ambiguous_reference", $"{hits.Count} active {t.Table} match {Describe(byName ? null : key, name)}; send an id");
        if (allowCreate) return Create(field, t, spec, owner, key, name);
        return Fail(field, "unresolved_reference", $"no active {t.Table} with {Describe(key, name)}{(owner is null ? "" : " for this owner")}");
    }

    /// <summary>The key that identifies the object when given — a miss on it is a miss.</summary>
    private static (string Field, object Value)? PrimaryKey(RefTable t, JsonObject spec)
    {
        if (t.Attributes.Contains("ИНН") && (Str(spec, "ИНН") ?? Str(spec, "tin")) is { } inn) return ("ИНН", inn);
        if (t.Attributes.Contains("НомерСчета") && (Str(spec, "НомерСчета") ?? Str(spec, "Номер") ?? Str(spec, "number")) is { } acc)
            return ("НомерСчета", acc);
        if (t.Kind == "Документ")
            return (Str(spec, "Номер") ?? Str(spec, "number") ?? Str(spec, "code")) is { } no ? ("Номер", no) : null;
        if (t.HasCode && (Str(spec, "Код") ?? Str(spec, "code") ?? (t.Kind == "ПланСчетов" ? Str(spec, "Номер") : null)) is { } code)
            return ("Код", code);
        if (t.Kind == "ПланСчетов" && (Str(spec, "КодБыстрогоВыбора") ?? Str(spec, "quickCode")) is { } quick)
            return ("КодБыстрогоВыбора", quick);
        return null;
    }

    private object? ById(string field, RefTable t, string id)
    {
        string cacheKey = t.Table + "#" + id;
        if (_cache.TryGetValue(cacheKey, out var hit)) return hit;
        var r = QueryKit.RefByGuid(_ctx, _scope, t.Managers, t.Name, id);
        using var s = new ComScope();
        var q = QueryKit.NewQuery(_ctx, s, $"ВЫБРАТЬ Т.ПометкаУдаления КАК d ИЗ {t.Table} КАК Т ГДЕ Т.Ссылка = &r");
        QueryKit.SetParameter(_ctx, q, "r", r);
        var cur = QueryKit.Execute(_ctx, s, q);
        if (!cur.CallBool("Следующий", _ctx.Error)) return null;
        if (Convert.ToBoolean(cur.Get("d", _ctx.Error)))
            _diagnostics.Add(new WriteDiagnostic("deleted_reference", WriteDiagnostic.Warn, field, $"{t.Table} {id} is marked for deletion"));
        return _cache[cacheKey] = r;
    }

    /// <summary>Active objects of <paramref name="t"/> where every condition holds exactly (at most 3): elements, or with
    /// <paramref name="folders"/> only folders (a created card's Родитель) when the table has them.</summary>
    private List<object> Search(RefTable t, object? owner, bool folders, params (string Field, object Value)[] where)
    {
        var sql = new List<string> { "НЕ Т.ПометкаУдаления" };
        if (t.HasFolders) sql.Add(folders ? "Т.ЭтоГруппа" : "НЕ Т.ЭтоГруппа");
        if (owner is not null && t.HasOwner) sql.Add("Т.Владелец = &owner");
        for (int i = 0; i < where.Length; i++) sql.Add($"Т.{where[i].Field} = &p{i}");
        string text = $"ВЫБРАТЬ ПЕРВЫЕ 3 Т.Ссылка КАК r ИЗ {t.Table} КАК Т ГДЕ {string.Join(" И ", sql)}";

        List<object> Run(bool numericCode)
        {
            using var s = new ComScope();
            var q = QueryKit.NewQuery(_ctx, s, text);
            if (owner is not null && t.HasOwner) QueryKit.SetParameter(_ctx, q, "owner", owner);
            for (int i = 0; i < where.Length; i++)
            {
                object v = where[i].Value;
                if (numericCode && where[i].Field == "Код" && decimal.TryParse(v as string, System.Globalization.NumberStyles.Number,
                                                                               System.Globalization.CultureInfo.InvariantCulture, out var d))
                    v = d;
                QueryKit.SetParameter(_ctx, q, "p" + i, v);
            }
            var cur = QueryKit.Execute(_ctx, s, q);
            var list = new List<object>();
            while (cur.CallBool("Следующий", _ctx.Error)) list.Add(_scope.Track(cur.Get("r", _ctx.Error), t.Table));
            return list;
        }

        try { return Run(numericCode: false); }
        // A numeric code compared with a string parameter; ask again with a number.
        catch (OneCException e) when (e.Layer == OneCLayer.Runtime && where.Any(w => w.Field == "Код")) { return Run(numericCode: true); }
    }

    /// <summary>
    /// Several active cards share one НомерСчета (Kanstik: 7 for its own account). The one this document's posted
    /// history settles on, read under every bound the document has: only these candidate cards (already filtered by
    /// owner and number), only this document's organization, only the year up to its date. Exactly one card used there
    /// is the answer; none or several is no answer (the caller refuses as ambiguous) — never a guess. No organization
    /// resolved (yet) = no history read at all: a query widened to every organization's documents is not a bound.
    /// </summary>
    private object? LastUsedAccount(string field, RefTable t, List<object> candidates)
    {
        if (!CanReadHistory(DocumentTable, DocumentDate, field, DocumentOrganization))
        {
            if (DocumentOrganization is null)
                _diagnostics.Add(new WriteDiagnostic("duplicate_bank_account_history", WriteDiagnostic.Info, field,
                    "no Организация resolved before this field; the history is not read without it"));
            return null;
        }
        using var s = new ComScope();
        var q = QueryKit.NewQuery(_ctx, s, LastUsedAccountQuery(DocumentTable!, field));
        var cards = s.Track(Dispatch.Call(_ctx.Connection, "NewObject", _ctx.Error, "Массив"), "Массив");
        foreach (var c in candidates) Dispatch.Call(cards, "Добавить", _ctx.Error, c);
        QueryKit.SetParameter(_ctx, q, "cards", cards);
        QueryKit.SetParameter(_ctx, q, "from", DocumentDate!.Value.Date - HistoryWindow);
        QueryKit.SetParameter(_ctx, q, "to", DocumentDate!.Value.Date.AddDays(1));
        QueryKit.SetParameter(_ctx, q, "org", DocumentOrganization);
        var cur = QueryKit.Execute(_ctx, s, q);
        if (!cur.CallBool("Следующий", _ctx.Error)) return null;
        var used = _scope.Track(cur.Get("r", _ctx.Error), t.Table);
        if (!cur.CallBool("Следующий", _ctx.Error)) return used;
        _diagnostics.Add(new WriteDiagnostic("duplicate_bank_account_history", WriteDiagnostic.Info, field,
            $"posted {DocumentTable} of the last year use more than one of these cards; no single answer"));
        return null;
    }

    /// <summary>Base units read in this operation, by item GUID and the column's types: one query per item, however many
    /// rows carry it. A miss is kept too.</summary>
    private readonly Dictionary<string, object?> _baseUnits = new(StringComparer.Ordinal);

    /// <summary>
    /// An item's base unit (Номенклатура.БазоваяЕдиницаИзмерения on a 1.3 base, .ЕдиницаИзмерения on 3.0) when it is
    /// set and the row column takes its type; else null. Read from the item, never searched; once per item per operation.
    /// </summary>
    public object? BaseUnit(string itemXml, object item, FieldType column)
    {
        string? guid = OneCValue.RefGuid(item, _ctx);
        if (guid is null) return ReadBaseUnit(itemXml, item, column);
        return Memoized(_baseUnits, $"{itemXml}|{guid}|{string.Join(",", column.Refs)}", () => ReadBaseUnit(itemXml, item, column));
    }

    /// <summary><paramref name="read"/> once per key in <paramref name="cache"/>, a null answer included. PURE but for
    /// <paramref name="read"/>.</summary>
    internal static object? Memoized(Dictionary<string, object?> cache, string key, Func<object?> read)
    {
        if (cache.TryGetValue(key, out var hit)) return hit;
        var value = read();
        cache[key] = value;
        return value;
    }

    private object? ReadBaseUnit(string itemXml, object item, FieldType column)
    {
        if (RefTable.Parse(itemXml) is not { } kn) return null;
        var t = Table(kn.Kind, kn.Name);
        string? attr = t.Attributes.Contains("БазоваяЕдиницаИзмерения") ? "БазоваяЕдиницаИзмерения"
                     : t.Attributes.Contains("ЕдиницаИзмерения") ? "ЕдиницаИзмерения" : null;
        if (attr is null) return null;
        foreach (var xml in column.Refs)
        {
            if (RefTable.Parse(xml) is not { Kind: "Справочник" } un) continue;
            string unitTable = un.Kind + "." + un.Name;
            using var s = new ComScope();
            var q = QueryKit.NewQuery(_ctx, s, $"ВЫБРАТЬ Т.{attr} КАК r ИЗ {t.Table} КАК Т ГДЕ Т.Ссылка = &i " +
                                               $"И Т.{attr} ССЫЛКА {unitTable} И Т.{attr} <> ЗНАЧЕНИЕ({unitTable}.ПустаяСсылка)");
            QueryKit.SetParameter(_ctx, q, "i", item);
            var cur = QueryKit.Execute(_ctx, s, q);
            if (cur.CallBool("Следующий", _ctx.Error)) return _scope.Track(cur.Get("r", _ctx.Error), unitTable);
        }
        return null;
    }

    /// <summary>
    /// The currency for a document that has none: the contract's ВалютаВзаиморасчетов, else the base's regulated
    /// currency — references read from the base, never a name search (a miss on «Сум» must not create a currency).
    /// </summary>
    public (object? Currency, string Source) DocumentCurrency(object? contract, string? contractXml)
    {
        if (IsFilledRef(contract) && contractXml is not null && RefTable.Parse(contractXml) is { } kn
            && Table(kn.Kind, kn.Name) is { } t && t.Attributes.Contains("ВалютаВзаиморасчетов"))
        {
            using var s = new ComScope();
            var q = QueryKit.NewQuery(_ctx, s, $"ВЫБРАТЬ Т.ВалютаВзаиморасчетов КАК r ИЗ {t.Table} КАК Т ГДЕ Т.Ссылка = &c " +
                                               "И Т.ВалютаВзаиморасчетов ССЫЛКА Справочник.Валюты И Т.ВалютаВзаиморасчетов <> ЗНАЧЕНИЕ(Справочник.Валюты.ПустаяСсылка)");
            QueryKit.SetParameter(_ctx, q, "c", contract!);
            var cur = QueryKit.Execute(_ctx, s, q);
            if (cur.CallBool("Следующий", _ctx.Error))
                return (_scope.Track(cur.Get("r", _ctx.Error), "Справочник.Валюты"), $"{kn.Name}.ВалютаВзаиморасчетов");
        }
        return RegulatedCurrency() is { } reg ? (reg, "Константы.ВалютаРегламентированногоУчета") : (null, "");
    }

    /// <summary>Константы.ВалютаРегламентированногоУчета; null when the base has no such constant or it is empty.</summary>
    public object? RegulatedCurrency()
    {
        try
        {
            using var s = new ComScope();
            var cur = QueryKit.Execute(_ctx, s, QueryKit.NewQuery(_ctx, s, "ВЫБРАТЬ К.ВалютаРегламентированногоУчета КАК r ИЗ Константы КАК К"));
            if (!cur.CallBool("Следующий", _ctx.Error) || cur.Get("r", _ctx.Error) is not { } r || !OneCValue.IsCom(r)) return null;
            var reg = _scope.Track(r, "ВалютаРегламентированногоУчета");
            return IsFilledRef(reg) ? reg : null;
        }
        catch (OneCException e) when (e.Layer == OneCLayer.Runtime) { return null; }
    }

    /// <summary>A reference that is not empty.</summary>
    /// <summary>
    /// A filled reference or enum value. An enum value's XMLСтрока is its name, not a GUID (the empty one is ""): it was
    /// read as "empty" here, so the duplicate guard silently dropped every <c>ВидОперации</c> term (live, 2026-12-02).
    /// </summary>
    public bool IsFilledRef(object? v) =>
        OneCValue.IsCom(v) && OneCValue.RefGuid(v!, _ctx) is { Length: > 0 } g && (!Guid.TryParse(g, out var id) || id != Guid.Empty);

    public bool SameRef(object a, object b) => OneCValue.RefGuid(a, _ctx) is { } ga && ga == OneCValue.RefGuid(b, _ctx);

    /// <summary>The document being written («Документ.ПлатежноеПоручениеВходящее»), when the resolver serves one.</summary>
    public string? DocumentTable { get; init; }

    /// <summary>The document's date: history (<see cref="LastUsedAccount"/>) is read only up to it.</summary>
    public DateTime? DocumentDate { get; init; }

    /// <summary>The document's Организация once resolved (null when it has none): history is read only for it.</summary>
    public object? DocumentOrganization { get; set; }

    /// <summary>How far back <see cref="LastUsedAccount"/> looks: recent use, not a card retired years ago.</summary>
    internal static readonly TimeSpan HistoryWindow = TimeSpan.FromDays(365);

    /// <summary>Whether <see cref="LastUsedAccount"/> may read history at all: a document table, a date, a bare
    /// header-field identifier (it goes into the query text) and a resolved organization. Pure (tested).</summary>
    internal static bool CanReadHistory(string? documentTable, DateTime? date, string field, object? organization) =>
        documentTable is not null && date is not null && organization is not null && field.Length > 0
        && field.All(c => char.IsLetterOrDigit(c) || c == '_');

    /// <summary>The bounded history query of <see cref="LastUsedAccount"/>. Pure (tested).</summary>
    internal static string LastUsedAccountQuery(string documentTable, string field) =>
        $"ВЫБРАТЬ РАЗЛИЧНЫЕ ПЕРВЫЕ 2 Д.{field} КАК r ИЗ {documentTable} КАК Д ГДЕ Д.Проведен "
        + "И Д.Дата >= &from И Д.Дата < &to "
        + $"И Д.{field} В (&cards) И Д.Организация = &org";

    private object? OwnerOf(string field, JsonNode ownerNode)
    {
        if (ownerNode is not JsonObject o || Str(o, "type") is not { } xml || RefTable.Parse(xml) is not { } kn)
            return Fail(field, "reference_value_invalid", "'Владелец' must be an object with its 'type'");
        return Lookup(field + ".Владелец", Table(kn.Kind, kn.Name), o, owner: null);
    }

    // ---------------- explicit create ----------------

    /// <summary>
    /// Creates the object only because the payload asked. Only what the payload gives is set:
    /// name, key, owner, and attributes of the table given as scalars or as references that
    /// resolve by lookup (never a nested create). The old universal mapper copied every key and
    /// created nested items recursively (main.os:10591).
    /// <para>Attributes are typed from 1C's metadata (D57): a reference with no <c>type</c> takes the attribute's own
    /// single type, <c>Родитель</c> is found among folders, and a value that cannot be placed is an ERROR — never
    /// dropped. Every value is resolved before anything is made, so a preflight reports them too.</para>
    /// </summary>
    private object? Create(string field, RefTable t, JsonObject spec, object? owner, (string Field, object Value)? key, string? name)
    {
        if (t.Kind != "Справочник" || NeverCreate.Any(n => t.Table.StartsWith(n, StringComparison.Ordinal)))
            return Fail(field, "create_not_allowed", $"{t.Table} is never created by a write");
        if (t.HasOwner && owner is null)
            return Fail(field, "create_owner_missing", $"{t.Table} needs an owner ('Владелец') to be created");

        string description = name ?? (key is { } k ? k.Value.ToString()! : "");
        if (description.Length == 0) return Fail(field, "create_name_missing", $"no name to create a {t.Table} with");

        var values = new List<(string Attribute, object? Value)>();
        bool refused = false;
        foreach (var (k2, v) in spec)
        {
            if (v is null || k2 == key?.Field || !t.Settable(k2)) continue;
            string at = $"{field}.{k2}";
            string? single = t.AttributeRefs.GetValueOrDefault(k2);
            var (how, xml) = CreateSetOf(v, single);
            if (how == CreateSet.Skip) continue;
            object? value = how switch
            {
                CreateSet.Scalar => ScalarOf((JsonValue)v),
                // A parent is a folder of this catalog (when it has folders), under the new card's own owner.
                CreateSet.Typed or CreateSet.Inferred => CreateRef(at, xml!, v, k2 == "Родитель" ? owner : null, folders: k2 == "Родитель"),
                CreateSet.TypeMissing => Fail(at, "reference_type_missing",
                    $"the value must name its 'type': {t.Table}.{k2} is not of one reference type"),
                CreateSet.NotAccepted => Fail(at, "reference_type_not_accepted", $"'{xml}' is not the type of {t.Table}.{k2} ({single})"),
                CreateSet.Unsupported => Fail(at, "reference_type_unsupported", $"'{xml}' cannot be resolved by the write path"),
                _ => Fail(at, "reference_value_invalid",
                    $"{t.Table}.{k2} takes {single ?? "a string, number or boolean"}; got {v.ToJsonString()}")
            };
            if (value is null) refused = true;                      // already reported; the others are still checked
            else values.Add((k2, value));
        }
        if (refused) return null;
        if (DryRun)
        {
            // Preflight: the write would create it; nothing is made now, and the field stays unset on the unwritten object.
            _diagnostics.Add(new WriteDiagnostic("would_create", WriteDiagnostic.Info, field, $"{t.Table} '{description}' would be created by the write"));
            return DocumentWriter.Invalid;
        }

        var item = _scope.Track(Dispatch.Call(QueryKit.Manager(_ctx, _scope, t.Managers, t.Name), "СоздатьЭлемент", _ctx.Error), t.Table + " (new)");
        if (t.HasOwner) Dispatch.Set(item, "Владелец", owner, _ctx.Error);
        if (t.HasName) Dispatch.Set(item, "Наименование", description, _ctx.Error);
        if (key is { } kk && kk.Field != "Код") Dispatch.Set(item, kk.Field, kk.Value, _ctx.Error);
        if (key is { Field: "Код" } kc) Dispatch.Set(item, "Код", kc.Value, _ctx.Error);
        else if (t.HasCode) Dispatch.Call(item, "УстановитьНовыйКод", _ctx.Error);
        foreach (var (attribute, value) in values) Dispatch.Set(item, attribute, value, _ctx.Error);
        Dispatch.Call(item, "Записать", _ctx.Error);
        var r = _scope.Track(Dispatch.Get(item, "Ссылка", _ctx.Error), t.Table);
        string? guid = OneCValue.RefGuid(r, _ctx);
        _diagnostics.Add(new WriteDiagnostic("explicit_create", WriteDiagnostic.Info, field,
                                             $"created {t.Table} '{description}' {guid}"));
        if (guid is not null) Created.Add(new CreatedRef("CatalogRef." + t.Name, Str(spec, "clientKey"), guid, description));
        return r;
    }

    // ---------------- reuse (D59) ----------------

    /// <summary>The attributes that say which item a card IS: the national classifier code (ИКПУ / МХИК, under the names
    /// bases use for it), the barcode, the service flag, the base unit. A find-or-create spec's value for one of them must
    /// not contradict the card it would reuse.</summary>
    internal static readonly string[] IdentityAttributes =
    {
        "КодИзКлассификатора", "КодИКПУ", "ИКПУ", "МХИК", "КодМХИК", "Штрихкод", "ШтрихКод", "Услуга",
        "БазоваяЕдиницаИзмерения", "ЕдиницаИзмерения"
    };

    /// <summary>
    /// An existing card a find-or-create spec resolved to (D59). With <paramref name="check"/> every identity attribute
    /// the spec gives and the catalog has is compared with the card's (<see cref="IdentityConflict"/>): a conflict is
    /// <c>catalog_identity_mismatch</c> — the write is refused, so its transaction rolls back and nothing is created. Else
    /// the card is reported in <see cref="Resolved"/> as reused, never in <see cref="Created"/>.
    /// </summary>
    private object? Reuse(string field, RefTable t, JsonObject spec, object card, bool check)
    {
        string name = t.HasName ? (Dispatch.Get(card, "Наименование", _ctx.Error) as string)?.Trim() ?? "" : "";
        if (check)
        {
            bool refused = false;
            foreach (var attribute in IdentityAttributes)
            {
                if (!t.Attributes.Contains(attribute) || spec[attribute] is not { } asked) continue;
                if (IdentityConflict(asked, CardValueOf(card, attribute)) is not { } c) continue;
                string? code = t.HasCode
                    ? System.Convert.ToString(Dispatch.Get(card, "Код", _ctx.Error), System.Globalization.CultureInfo.InvariantCulture)?.Trim()
                    : null;
                _diagnostics.Add(IdentityMismatch($"{field}.{attribute}", t.Table, name, code, attribute, c.Card, c.Line));
                refused = true;
            }
            if (refused) return null;
        }
        if (OneCValue.RefGuid(card, _ctx) is { } guid)
            Resolved.Add(new ResolvedRef("CatalogRef." + t.Name, Str(spec, "clientKey"), guid, ResolvedRef.Reused, name));
        return card;
    }

    /// <summary>The card's value of <paramref name="attribute"/>, read from 1C.</summary>
    private CardValue CardValueOf(object card, string attribute)
    {
        var v = Dispatch.Get(card, attribute, _ctx.Error);
        if (!OneCValue.IsCom(v))
            return v switch
            {
                null => new CardValue(),
                bool b => new CardValue(Flag: b),
                _ => new CardValue(Text: System.Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture)?.Trim())
            };
        var r = _scope.Track(v!, attribute);
        if (!IsFilledRef(r)) return new CardValue();
        string? Part(string member)
        {
            try { return System.Convert.ToString(Dispatch.Get(r, member, _ctx.Error), System.Globalization.CultureInfo.InvariantCulture)?.Trim(); }
            catch (OneCException) { return null; }                 // a catalog without a code / name, an enum
        }
        return new CardValue(RefId: OneCValue.RefGuid(r, _ctx), RefName: Part("Наименование"), RefCode: Part("Код"));
    }

    /// <summary>
    /// Does the line's value <paramref name="asked"/> contradict the card's <paramref name="card"/>? (Line, Card) as shown
    /// in the message, or null. An empty value on either side is no conflict. A flag is compared as a boolean; a reference
    /// by the key a lookup would use — the line's id, else its code, else its name (or a plain string, its name); a string
    /// trimmed, case-insensitive (1C compares names that way). Pure (tested).
    /// </summary>
    internal static (string Line, string Card)? IdentityConflict(JsonNode asked, CardValue card)
    {
        if (card.Flag is { } has)
            return FlagOf(asked) is { } want && want != has ? (Show(want), Show(has)) : null;
        if (card.RefId is not null)
        {
            if (asked is JsonObject o)
            {
                if ((Str(o, "id") ?? Str(o, "uuid") ?? Str(o, "uid")) is { } id)
                    return Guid.TryParse(id, out var g) && Guid.TryParse(card.RefId, out var cg) && g == cg ? null
                        : (id, card.RefName is { Length: > 0 } rn ? $"{rn} ({card.RefId})" : card.RefId);
                if ((Str(o, "Код") ?? Str(o, "code")) is { } code && card.RefCode is { Length: > 0 } cardCode)
                    return SameCode(code, cardCode) ? null : (code.Trim(), card.RefName is { Length: > 0 } cn ? $"{cn} (Код {cardCode})" : cardCode);
                return (Str(o, "Наименование") ?? Str(o, "name")) is { } n && card.RefName is { Length: > 0 } cardName && !SameText(n, cardName)
                    ? (n.Trim(), cardName) : null;
            }
            return asked is JsonValue v && v.TryGetValue(out string? s) && !string.IsNullOrWhiteSpace(s)
                   && card.RefName is { Length: > 0 } name && !SameText(s, name) ? (s.Trim(), name) : null;
        }
        if (card.Text is { Length: > 0 } text && TextOf(asked) is { } line && !string.IsNullOrWhiteSpace(line))
            return SameText(line, text) ? null : (line.Trim(), text);
        return null;
    }

    /// <summary>The refusal of a reuse: names the card (its name and code), the attribute and both values. Pure (tested).</summary>
    internal static WriteDiagnostic IdentityMismatch(string field, string table, string cardName, string? cardCode, string attribute,
                                                     string cardValue, string lineValue) =>
        new("catalog_identity_mismatch", WriteDiagnostic.Error, field,
            $"{table} '{cardName}'{(string.IsNullOrEmpty(cardCode) ? "" : $" (Код {cardCode})")} already has this exact name, but its " +
            $"{attribute} is '{cardValue}' and the line's is '{lineValue}': an exact-name card is reused only when it is the same item — " +
            "pick the card in AIBA (send its id), fix the line, or give the new item another name");

    private static bool? FlagOf(JsonNode asked) => asked switch
    {
        JsonValue v when v.TryGetValue(out bool b) => b,
        JsonValue v when v.TryGetValue(out string? s) => s.Trim().ToLowerInvariant() switch
        {
            "true" or "1" or "yes" or "да" or "истина" => true,
            "false" or "0" or "no" or "нет" or "ложь" => false,
            _ => null
        },
        _ => null
    };

    private static string Show(bool b) => b ? "true" : "false";

    private static bool SameText(string a, string b) => string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Codes are equal as text, or as numbers (<c>006</c> = <c>6</c>, a numeric code read as a number).</summary>
    private static bool SameCode(string a, string b) =>
        SameText(a, b) || (decimal.TryParse(a.Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var x)
                           && decimal.TryParse(b.Trim(), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var y)
                           && x == y);

    /// <summary>How a created card's attribute is set from its payload value (D57).</summary>
    internal enum CreateSet { Skip, Scalar, Typed, Inferred, TypeMissing, NotAccepted, Unsupported, Invalid }

    /// <summary>
    /// The decision for one attribute value of a card being created. <paramref name="single"/> = the attribute's only type
    /// when that is a reference or enum (<see cref="RefTable.AttributeRefs"/>), null when it is primitive or composite.
    /// A value naming its <c>type</c> is resolved as that type (it must be the attribute's own when there is one); an object
    /// without it, or a name string, takes the attribute's single type, and on any other attribute an object is
    /// <see cref="CreateSet.TypeMissing"/> — never dropped. Scalars on a primitive or composite attribute are set as they
    /// are; a blank string on a reference attribute leaves it empty. Pure (tested).
    /// </summary>
    internal static (CreateSet How, string? Type) CreateSetOf(JsonNode value, string? single) => value switch
    {
        JsonObject o when Str(o, "type") is { } xml =>
            RefTable.Parse(xml) is null ? (CreateSet.Unsupported, xml)
            : single is not null && single != xml ? (CreateSet.NotAccepted, xml)
            : (CreateSet.Typed, xml),
        JsonObject => single is null ? (CreateSet.TypeMissing, null) : (CreateSet.Inferred, single),
        JsonValue v when v.TryGetValue(out string? s) =>
            single is null ? (CreateSet.Scalar, null)
            : string.IsNullOrWhiteSpace(s) ? (CreateSet.Skip, null)
            : (CreateSet.Inferred, single),
        JsonValue v when single is null && (v.TryGetValue(out bool _) || v.TryGetValue(out decimal _)) => (CreateSet.Scalar, null),
        _ => (CreateSet.Invalid, null)
    };

    private static object ScalarOf(JsonValue v) =>
        v.TryGetValue(out string? s) ? s : v.TryGetValue(out bool b) ? b : v.GetValue<decimal>();

    /// <summary>A created card's reference attribute of type <paramref name="xml"/>: an enum value by name / synonym, else
    /// a lookup by the usual rules, never a nested create. A string is the name. <paramref name="folders"/>: among the
    /// table's folders (a Родитель).</summary>
    /// <summary>A catalog item's Родитель (a catalog create, D75): one of <paramref name="xml"/>'s folders, by the usual
    /// keys (an id, a Код, a name) — never created, never an element.</summary>
    internal object? Folder(string field, string xml, JsonNode value) => CreateRef(field, xml, value, null, folders: true);

    private object? CreateRef(string field, string xml, JsonNode value, object? owner, bool folders)
    {
        var kn = RefTable.Parse(xml)!.Value;
        var target = Table(kn.Kind, kn.Name);
        if (target.Kind == "Перечисление")
            return EnumValue(field, target, value is JsonObject eo ? Str(eo, "value") ?? Str(eo, "name") ?? Str(eo, "Наименование") : value.GetValue<string>());
        var spec = value is JsonObject o ? StripCreate(o) : new JsonObject { ["Наименование"] = value.GetValue<string>() };
        return Lookup(field, target, spec, owner, folders);
    }

    private static JsonObject StripCreate(JsonObject o)
    {
        var c = (JsonObject)o.DeepClone();
        foreach (var k in CreateFlags) c.Remove(k);
        return c;
    }

    // ---------------- enums ----------------

    private object? EnumValue(string field, RefTable t, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return Fail(field, "reference_value_invalid", $"no value for {t.Table}");
        return EnumName(t, value) is { } name
            ? EnumRef(t, name)
            : Fail(field, "unresolved_reference", $"{t.Table} has no value named '{value}' ({string.Join(", ", t.EnumValues!.Values.Distinct().Take(12))}…)");
    }

    /// <summary>The value's name by name or synonym, case-insensitive (НайтиЗначениеПеречисления, main.os:160).</summary>
    private static string? EnumName(RefTable t, string value) =>
        t.EnumValues!.TryGetValue(Normalize(value), out var name) ? name : null;

    private object EnumRef(RefTable t, string name)
    {
        string key = t.Table + "#" + name;
        if (_cache.TryGetValue(key, out var hit)) return hit;
        return _cache[key] = _scope.Track(Dispatch.Get(QueryKit.Manager(_ctx, _scope, t.Managers, t.Name), name, _ctx.Error), key);
    }

    private static string Normalize(string s) => string.Join(' ', s.Trim().ToLowerInvariant().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    // ---------------- table metadata ----------------

    private RefTable Table(string kind, string name) =>
        SchemaCache.Get(_ctx, "reftable", kind + "." + name, (ctx, full) => LoadTable(ctx, kind, name, full));

    private static RefTable LoadTable(SessionContext ctx, string kind, string name, string full)
    {
        using var scope = new ComScope();
        var md = scope.Track(Dispatch.Get(ctx.Connection, "Метаданные", ctx.Error), "Метаданные");
        var meta = Dispatch.Call(md, "НайтиПоПолномуИмени", ctx.Error, full) is { } m && OneCValue.IsCom(m) ? m
            : throw OneCException.Host($"{full} not found in the configuration", ctx.Error, "Resolve", full, notFound: OneCException.MissingMetadata);
        scope.Add(meta, full);

        var attributes = new HashSet<string>(StringComparer.Ordinal);
        var refs = new Dictionary<string, string>(StringComparer.Ordinal);
        if (Dispatch.HasMember(meta, "Реквизиты"))
        {
            var attrs = scope.Track(Dispatch.Get(meta, "Реквизиты", ctx.Error), "Реквизиты");
            int n = Dispatch.CallInt(attrs, "Количество", ctx.Error);
            for (int i = 0; i < n; i++)
            {
                using var s = new ComScope();
                var a = s.Track(Dispatch.Call(attrs, "Получить", ctx.Error, i), "Реквизит");
                string an = Dispatch.GetString(a, "Имя", ctx.Error)!;
                attributes.Add(an);
                if (SingleRefType(ctx, s, a) is { } xml) refs[an] = xml;
            }
        }

        Dictionary<string, string>? values = null;
        if (kind == "Перечисление")
        {
            values = new Dictionary<string, string>(StringComparer.Ordinal);
            var vs = scope.Track(Dispatch.Get(meta, "ЗначенияПеречисления", ctx.Error), "ЗначенияПеречисления");
            int n = Dispatch.CallInt(vs, "Количество", ctx.Error);
            for (int i = 0; i < n; i++)
            {
                using var s = new ComScope();
                var v = s.Track(Dispatch.Call(vs, "Получить", ctx.Error, i), "ЗначениеПеречисления");
                string vn = Dispatch.GetString(v, "Имя", ctx.Error)!;
                values.TryAdd(Normalize(vn), vn);
                if (Dispatch.GetString(v, "Синоним", ctx.Error) is { Length: > 0 } syn) values.TryAdd(Normalize(syn), vn);
            }
        }

        bool hasOwner = false;
        if (Dispatch.HasMember(meta, "Владельцы"))
        {
            var owners = scope.Track(Dispatch.Get(meta, "Владельцы", ctx.Error), "Владельцы");
            hasOwner = Dispatch.CallInt(owners, "Количество", ctx.Error) > 0;
        }
        var catalog = kind == "Справочник" ? CatalogSchemas.Get(ctx, name) : null;
        if (catalog is { Hierarchical: true }) refs.TryAdd("Родитель", "CatalogRef." + name);
        return new RefTable(
            kind, name,
            HasName: MetadataShapes.Length(ctx, meta, "ДлинаНаименования") > 0,
            HasCode: MetadataShapes.Length(ctx, meta, "ДлинаКода") > 0,
            HasNumber: MetadataShapes.Length(ctx, meta, "ДлинаНомера") > 0,
            HasOwner: hasOwner,
            HasFolders: catalog?.HasFolders == true,
            Attributes: attributes,
            EnumValues: values,
            AttributeRefs: refs);
    }

    /// <summary>XMLТип(Тип).ИмяТипа of the attribute's type when it has exactly ONE type and that is a reference or enum
    /// the resolver handles (<see cref="RefTable.Parse"/>); else null. The Тип is released in its own scope (a shared
    /// 1C identity, D06 note).</summary>
    private static string? SingleRefType(SessionContext ctx, ComScope s, object attribute)
    {
        var typeDesc = s.Track(Dispatch.Get(attribute, "Тип", ctx.Error), "ОписаниеТипов");
        var types = s.Track(Dispatch.Call(typeDesc, "Типы", ctx.Error), "Типы");
        if (Dispatch.CallInt(types, "Количество", ctx.Error) != 1) return null;
        using var t = new ComScope();
        var type = t.Track(Dispatch.Call(types, "Получить", ctx.Error, 0), "Тип");
        var x = Dispatch.Call(ctx.Connection, "XMLТип", ctx.Error, type);
        if (!OneCValue.IsCom(x)) return null;                       // no XML mapping (ХранилищеЗначения …)
        t.Add(x, "ТипДанныхXML");
        return Dispatch.GetString(x!, "ИмяТипа", ctx.Error) is { } xml && RefTable.Parse(xml) is not null ? xml : null;
    }

    // ---------------- helpers ----------------

    private object? Fail(string field, string code, string message)
    {
        _diagnostics.Add(new WriteDiagnostic(code, WriteDiagnostic.Error, field, message));
        return null;
    }

    private static string Accepts(FieldType t) =>
        t.Wide ? "many types" : string.Join(", ", t.Refs.Concat(new[] { t.String ? "string" : null, t.Number ? "number" : null,
                                                                   t.Date ? "date" : null, t.Boolean ? "boolean" : null }).OfType<string>());

    private static string Describe((string Field, object Value)? key, string? name) =>
        key is { } k ? $"{k.Field} = '{k.Value}'" + (name is null ? "" : $" and Наименование = '{name}'") : $"Наименование = '{name}'";

    internal static string? Str(JsonObject o, string key) => TextOf(o[key]);

    /// <summary>A string or number value as text (a number invariant); null for anything else or an empty string.</summary>
    private static string? TextOf(JsonNode? n) =>
        n is JsonValue v ? (v.TryGetValue(out string? s) ? (s.Length > 0 ? s : null)
                            : v.TryGetValue(out long l) ? l.ToString(System.Globalization.CultureInfo.InvariantCulture)
                            : v.TryGetValue(out decimal d) ? d.ToString(System.Globalization.CultureInfo.InvariantCulture) : null)
        : null;

    private static bool Flag(JsonObject o, params string[] keys) =>
        keys.Any(k => o[k] is JsonValue v && (v.TryGetValue(out bool b) ? b : v.TryGetValue(out string? s) &&
                                                s.Trim().ToLowerInvariant() is "true" or "1" or "yes" or "да" or "истина"));
}

internal static class EnumerableExtensions
{
    /// <summary>The single element, or null when there are none or several.</summary>
    public static T? SingleOrDefaultIfMany<T>(this IEnumerable<T> source) where T : class
    {
        T? found = null;
        foreach (var x in source)
        {
            if (found is not null) return null;
            found = x;
        }
        return found;
    }
}
