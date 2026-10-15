using OneC.Interop;
using OneC.Sessions;

namespace OneC.Host;

/// <summary>
/// The write metadata the onec module builds 1C documents from (write v2, WRITE_V2_CONTRACT.md §9): the
/// write schema of each named document (attributes and tabular sections with their XML type names) and
/// the members of each enum — the asked ones plus every enum those documents' attributes are typed with.
/// Shapes as the module's readers take them (operation_kinds.rs: <c>dataType</c> is the XML type names
/// joined by <c> | </c>). Read-only: metadata only, no data.
/// </summary>
public static class WriteMetadata
{
    public sealed record Attribute(string Name, string DataType);
    public sealed record Section(string Name, IReadOnlyList<Attribute> Columns);
    public sealed record Document(string Name, string Synonym, IReadOnlyList<Attribute> Attributes, IReadOnlyList<Section> TabularSections);
    public sealed record EnumMember(string EnumName, string Name, string Synonym, int Order);
    public sealed record Snapshot(string ConfigurationVersion, string Configuration, IReadOnlyList<Document> Documents,
                                  IReadOnlyList<EnumMember> Enums, IReadOnlyList<string> Missing);

    /// <summary>The documents asked for when the caller names none: the ones AIBA writes today.</summary>
    public static readonly string[] DefaultDocuments =
    {
        "ПоступлениеТоваровУслуг", "РеализацияТоваровУслуг", "СчетФактураПолученный", "СчетФактураВыданный",
        "ПлатежноеПоручениеИсходящее", "ПлатежноеПоручениеВходящее", "СписаниеСРасчетногоСчета", "ПоступлениеНаРасчетныйСчет",
        "АвансовыйОтчет", "ЗаказПокупателя", "ОперацияБух"
    };

    public static string DataType(FieldType t)
    {
        var parts = new List<string>(t.Refs);
        if (t.String) parts.Add("String");
        if (t.Number) parts.Add("Number");
        if (t.Date) parts.Add("Date");
        if (t.Boolean) parts.Add("Boolean");
        if (t.Wide) parts.Add("AnyRef");
        return string.Join(" | ", parts);
    }

    public static Snapshot Read(SessionContext ctx, IReadOnlyList<string>? documents, IReadOnlyList<string>? enums)
    {
        using var scope = new ComScope();
        var md = scope.Track(Dispatch.Get(ctx.Connection, "Метаданные", ctx.Error), "Метаданные");
        string version = Dispatch.GetString(md, "Версия", ctx.Error) ?? "";
        string config = Dispatch.GetString(md, "Имя", ctx.Error) ?? "";
        var docs = new List<Document>();
        var missing = new List<string>();
        var enumNames = new SortedSet<string>(enums ?? Array.Empty<string>(), StringComparer.Ordinal);
        var docMetas = scope.Track(Dispatch.Get(md, "Документы", ctx.Error), "Документы");
        foreach (var name in (documents is { Count: > 0 } ? documents : DefaultDocuments).Distinct(StringComparer.Ordinal))
        {
            ReadService.ValidateIdentifier(name, "docTypes");
            using var s = new ComScope();
            var meta = Dispatch.Call(docMetas, "Найти", ctx.Error, name);
            if (!OneCValue.IsCom(meta)) { missing.Add("document:" + name); continue; }
            s.Add(meta!, name);
            var schema = WriteSchemas.Get(ctx, name);
            string synonym = Dispatch.GetString(meta!, "Синоним", ctx.Error) ?? name;
            var attrs = schema.Attributes.Select(kv => new Attribute(kv.Key, DataType(kv.Value))).ToList();
            var sections = schema.Tabular.Values.Select(t => new Section(t.Name, t.Columns.Select(kv => new Attribute(kv.Key, DataType(kv.Value))).ToList())).ToList();
            foreach (var a in schema.Attributes.Values.Concat(schema.Tabular.Values.SelectMany(t => t.Columns.Values)))
                foreach (var r in a.Refs.Where(r => r.StartsWith("EnumRef.", StringComparison.Ordinal)))
                    enumNames.Add(r["EnumRef.".Length..]);
            docs.Add(new Document(name, synonym, attrs, sections));
        }

        var members = new List<EnumMember>();
        var enumMetas = scope.Track(Dispatch.Get(md, "Перечисления", ctx.Error), "Перечисления");
        foreach (var e in enumNames)
        {
            ReadService.ValidateIdentifier(e, "enums");
            using var s = new ComScope();
            var meta = Dispatch.Call(enumMetas, "Найти", ctx.Error, e);
            if (!OneCValue.IsCom(meta)) { missing.Add("enum:" + e); continue; }
            s.Add(meta!, e);
            var values = s.Track(Dispatch.Get(meta!, "ЗначенияПеречисления", ctx.Error), "ЗначенияПеречисления");
            int n = Dispatch.CallInt(values, "Количество", ctx.Error);
            for (int i = 0; i < n; i++)
            {
                using var v = new ComScope();
                var value = v.Track(Dispatch.Call(values, "Получить", ctx.Error, i), "ЗначениеПеречисления");
                string name = Dispatch.GetString(value, "Имя", ctx.Error) ?? "";
                if (name.Length == 0) continue;
                members.Add(new EnumMember(e, name, Dispatch.GetString(value, "Синоним", ctx.Error) ?? name, i));
            }
        }
        return new Snapshot(version, config, docs, members, missing);
    }
}
