using OneC.Interop;
using OneC.Sessions;

namespace OneC.Host;

/// <summary>
/// The old adapter's metadata answers, as its GET routes gave them (the cloud's <c>adapter_read</c> reads them):
/// <c>/schema/documents|catalogs/&lt;name&gt;</c> (ПолучитьСхемуОбъекта, main.os:23034) and <c>/enums/&lt;name&gt;</c>
/// (ПолучитьЗначенияПеречисления, main.os:20330). A name the configuration does not have is answered as the old code did,
/// with <c>error</c> in the data. Read-only: metadata only. Session thread only.
/// </summary>
public static class AdapterSchema
{
    /// <summary><paramref name="kind"/> = document | catalog → the schema object; enum → the value list.</summary>
    public static object Read(SessionContext ctx, string kind, string name)
    {
        ReadService.ValidateIdentifier(name, "name");
        return kind switch
        {
            "document" => Schema(ctx, "Документы", name, "document", "Документ не найден"),
            "catalog" => Schema(ctx, "Справочники", name, "catalog", "Справочник не найден"),
            "enum" => EnumValues(ctx, name),
            _ => throw new ArgumentException($"kind must be document|catalog|enum, got '{kind}'")
        };
    }

    private static Dictionary<string, object?> Schema(SessionContext ctx, string collection, string name, string type, string missing)
    {
        using var scope = new ComScope();
        var meta = Find(ctx, scope, collection, name);
        if (meta is null) return new() { ["error"] = missing };
        var result = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["name"] = Dispatch.GetString(meta, "Имя", ctx.Error),
            ["synonym"] = Dispatch.GetString(meta, "Синоним", ctx.Error) ?? "",
            ["type"] = type,
            ["attributes"] = Attributes(ctx, scope, meta)
        };
        var sections = new List<Dictionary<string, object?>>();
        var ts = scope.Track(Dispatch.Get(meta, "ТабличныеЧасти", ctx.Error), "ТабличныеЧасти");
        int n = Dispatch.CallInt(ts, "Количество", ctx.Error);
        for (int i = 0; i < n; i++)
        {
            using var s = new ComScope();
            var section = s.Track(Dispatch.Call(ts, "Получить", ctx.Error, i), "ТЧ");
            sections.Add(new(StringComparer.Ordinal)
            {
                ["name"] = Dispatch.GetString(section, "Имя", ctx.Error),
                ["synonym"] = Dispatch.GetString(section, "Синоним", ctx.Error) ?? "",
                ["columns"] = Attributes(ctx, s, section)
            });
        }
        result["tabularSections"] = sections;
        return result;
    }

    private static List<Dictionary<string, object?>> Attributes(SessionContext ctx, ComScope scope, object owner)
    {
        var list = new List<Dictionary<string, object?>>();
        var attrs = scope.Track(Dispatch.Get(owner, "Реквизиты", ctx.Error), "Реквизиты");
        int n = Dispatch.CallInt(attrs, "Количество", ctx.Error);
        for (int i = 0; i < n; i++)
        {
            using var s = new ComScope();
            var a = s.Track(Dispatch.Call(attrs, "Получить", ctx.Error, i), "Реквизит");
            list.Add(new(StringComparer.Ordinal)
            {
                ["name"] = Dispatch.GetString(a, "Имя", ctx.Error),
                ["synonym"] = Dispatch.GetString(a, "Синоним", ctx.Error) ?? "",
                ["dataType"] = DataType(ctx, s, a)
            });
        }
        return list;
    }

    /// <summary>
    /// ПолучитьТипРеквизита (main.os:22988): each type's XMLТип(…).ИмяТипа, joined by " | "; a type with no XML name is
    /// "object" (what the old fallback Строка(Тип) of a COM type gave), no types "variant".
    /// </summary>
    private static string DataType(SessionContext ctx, ComScope s, object attribute)
    {
        var typeDesc = s.Track(Dispatch.Get(attribute, "Тип", ctx.Error), "ОписаниеТипов");
        var types = s.Track(Dispatch.Call(typeDesc, "Типы", ctx.Error), "Типы");
        int n = Dispatch.CallInt(types, "Количество", ctx.Error);
        var names = new List<string>(n);
        for (int i = 0; i < n; i++)
        {
            // A Тип is a shared 1C identity: everything taken for it is released before the next one (D06 note).
            using var t = new ComScope();
            var type = t.Track(Dispatch.Call(types, "Получить", ctx.Error, i), "Тип");
            var x = Dispatch.Call(ctx.Connection, "XMLТип", ctx.Error, type);
            if (!OneCValue.IsCom(x)) { names.Add("object"); continue; }
            t.Add(x, "ТипДанныхXML");
            names.Add(Dispatch.GetString(x!, "ИмяТипа", ctx.Error) ?? "object");
        }
        return JoinTypes(names);
    }

    /// <summary>Type names as the old schema wrote them. Pure.</summary>
    internal static string JoinTypes(IReadOnlyList<string> names) => names.Count == 0 ? "variant" : string.Join(" | ", names);

    private static List<Dictionary<string, object?>> EnumValues(SessionContext ctx, string name)
    {
        using var scope = new ComScope();
        var meta = Find(ctx, scope, "Перечисления", name);
        if (meta is null) return new() { new() { ["error"] = "Перечисление не найдено" } };
        var list = new List<Dictionary<string, object?>>();
        var values = scope.Track(Dispatch.Get(meta, "ЗначенияПеречисления", ctx.Error), "ЗначенияПеречисления");
        int n = Dispatch.CallInt(values, "Количество", ctx.Error);
        for (int i = 0; i < n; i++)
        {
            using var v = new ComScope();
            var value = v.Track(Dispatch.Call(values, "Получить", ctx.Error, i), "ЗначениеПеречисления");
            list.Add(new(StringComparer.Ordinal)
            {
                ["name"] = Dispatch.GetString(value, "Имя", ctx.Error),
                ["synonym"] = Dispatch.GetString(value, "Синоним", ctx.Error) ?? ""
            });
        }
        return list;
    }

    /// <summary>Метаданные.&lt;collection&gt;.Найти(name), tracked in <paramref name="scope"/>; null when absent.</summary>
    private static object? Find(SessionContext ctx, ComScope scope, string collection, string name)
    {
        var md = scope.Track(Dispatch.Get(ctx.Connection, "Метаданные", ctx.Error), "Метаданные");
        var coll = scope.Track(Dispatch.Get(md, collection, ctx.Error), collection);
        var found = Dispatch.Call(coll, "Найти", ctx.Error, name);
        return OneCValue.IsCom(found) ? scope.Track(found, name) : null;
    }
}
