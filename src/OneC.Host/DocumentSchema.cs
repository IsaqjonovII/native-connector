using OneC.Interop;
using OneC.Sessions;

namespace OneC.Host;

public sealed record DocumentSchema(
    string Name,
    bool HasNumber,
    string? OrgAttribute,
    IReadOnlyList<AttributeShape> Attributes,
    IReadOnlyList<TabularShape> Tabular)
{
    public AttributeShape? Find(string name) => Attributes.FirstOrDefault(a => a.Name == name);
    public bool Has(string attribute) => Find(attribute) is not null;
}

/// <summary>Document metadata, read once per base and document type (<see cref="SchemaCache"/>).</summary>
public static class DocumentSchemas
{
    public const string Kind = "document";

    public static DocumentSchema Get(SessionContext ctx, string document) => SchemaCache.Get(ctx, Kind, document, Load);

    internal static bool IsCached(string baseName, string document) => SchemaCache.IsCached(baseName, Kind, document);

    internal static DocumentSchema Load(SessionContext ctx, string document)
    {
        using var scope = new ComScope();
        var md = scope.Track(Dispatch.Get(ctx.Connection, "Метаданные", ctx.Error), "Метаданные");
        var meta = MetadataShapes.Find(ctx, scope, md, "Документы", document, "document");
        var (attributes, tabular) = MetadataShapes.Load(ctx, scope, md, meta);
        return new DocumentSchema(
            Name: document,
            HasNumber: MetadataShapes.Length(ctx, meta, "ДлинаНомера") > 0,
            OrgAttribute: MetadataShapes.OrgAttribute(attributes.Select(a => a.Name)),
            Attributes: attributes,
            Tabular: tabular);
    }

    /// <summary>
    /// The old adapter's bank-document alias (РазрешитьИмяБанковскогоДокумента, main.os:583):
    /// callers use either configuration's name for the same bank document (BP 3.0
    /// ПоступлениеНаРасчетныйСчет / СписаниеСРасчетногоСчета, BP 1.3 ПлатежноеПоручениеВходящее /
    /// ПлатежноеПоручениеИсходящее); the name this base does not have maps to the one it has.
    /// </summary>
    public static string ResolveBankAlias(SessionContext ctx, string document)
    {
        string? other = document switch
        {
            "ПоступлениеНаРасчетныйСчет" => "ПлатежноеПоручениеВходящее",
            "ПлатежноеПоручениеВходящее" => "ПоступлениеНаРасчетныйСчет",
            "СписаниеСРасчетногоСчета" => "ПлатежноеПоручениеИсходящее",
            "ПлатежноеПоручениеИсходящее" => "СписаниеСРасчетногоСчета",
            _ => null
        };
        if (other is null || Exists(ctx, document)) return document;
        return Exists(ctx, other) ? other : document;
    }

    private static bool Exists(SessionContext ctx, string document)
    {
        using var scope = new ComScope();
        var md = scope.Track(Dispatch.Get(ctx.Connection, "Метаданные", ctx.Error), "Метаданные");
        var docs = scope.Track(Dispatch.Get(md, "Документы", ctx.Error), "Документы");
        var found = Dispatch.Call(docs, "Найти", ctx.Error, document);
        if (!OneCValue.IsCom(found)) return false;
        scope.Add(found, document);
        return true;
    }

    /// <summary>
    /// The old adapter's cross-version column aliases (КандидатыАлиасаКолонкиТЧ, main.os:832). The cloud
    /// sends BP 3.0 column names; a 1.3 base (KAN, uic) calls the same column СчетУчетаБУ, СчетЗатрат, *БУ.
    /// The requested name first, then the alternatives in the adapter's order. Pure.
    /// </summary>
    public static IReadOnlyList<string> ColumnCandidates(string column) => column.Trim().ToLowerInvariant() switch
    {
        "счетучета" => new[] { column, "СчетУчетаБУ", "СчетЗатрат", "СчетЗатратБУ", "СчетУчетаЗатрат" },
        "счетучетабу" => new[] { column, "СчетУчета", "СчетЗатрат" },
        "счетзатрат" => new[] { column, "СчетЗатратБУ", "СчетУчетаБУ", "СчетУчета" },
        "счетдоходов" => new[] { column, "СчетДоходовБУ", "СчетУчетаДоходов" },
        "счетдоходовбу" => new[] { column, "СчетДоходов" },
        "счетрасходов" => new[] { column, "СчетРасходовБУ", "СчетЗатрат" },
        "счетрасходовбу" => new[] { column, "СчетРасходов" },
        "счетучетандс" or "счетндс" => new[] { column, "СчетУчетаНДС", "СчетУчетаНДСПоРеализации", "СчетНДС" },
        "счетучетандспореализации" => new[] { column, "СчетУчетаНДС" },
        _ => new[] { column },
    };

    /// <summary>
    /// The column of <paramref name="columns"/> that <paramref name="column"/> lands in: itself, else its first
    /// alias the section has and the row does not already set. Null when none fits. Pure.
    /// </summary>
    public static string? ColumnFor(string column, Func<string, bool> sectionHas, Func<string, bool> rowSets)
    {
        var c = ColumnCandidates(column);
        if (sectionHas(c[0])) return c[0];
        for (int i = 1; i < c.Count; i++) if (sectionHas(c[i]) && !rowSets(c[i])) return c[i];
        return null;
    }

    /// <summary>
    /// Bank-document fields the cloud sends for both generations at once (ЭтоИзвестноеКроссВерсионноеПоле,
    /// main.os:2750): the pair this base does not have is expected, not a caller error. Pure.
    /// </summary>
    public static bool IsCrossVersionField(string field) => field.Trim() is
        "ДатаВыписки" or "Оплачено" or "НомерПлатежногоДокумента" or "КодТранша" or "НаименованиеТранша" or
        "ИННПлательщика" or "ИННПолучателя" or "НомерВходящегоДокумента" or "ДатаВходящегоДокумента" or
        "НомерИсходящегоДокумента" or "ДатаИсходящегоДокумента" or "НомерНакладной" or "ДатаНакладной";
}
