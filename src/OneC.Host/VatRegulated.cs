using System.Globalization;
using System.Text.Json.Nodes;
using OneC.Interop;
using OneC.Ipc;
using OneC.Sessions;

namespace OneC.Host;

/// <summary>
/// The old adapter's <c>POST /api/db/{db}/report-vat</c> (main.os ПолучитьРегламентированныйОтчетНДС), for the
/// cloud's <c>adapter_read</c> method <c>VAT_REGULATED</c> on a native base: the accountant's SAVED regulated
/// «Расчет НДС» of an organisation for one month — its form version, dates and the appendix 7 (purchases) and 8
/// (sales) registers. Strictly read-only: the report object is taken only to unpack its ХранилищеЗначения, never
/// written. The answer is the old one, key for key:
/// <list type="bullet">
/// <item>no saved report that month → <c>{found:false, error:"regulated_vat_report_not_found"}</c>;</item>
/// <item>a form version whose columns were not checked → <c>found:true</c>, the version, the dates and
/// <c>error:"unsupported_regulated_vat_form_version"</c> with empty registers (silently wrong rows are worse than none);</item>
/// <item>otherwise <c>found, formVersion, dateStart, dateEnd, date, dateSigned, prixodKey, realizatsiyaKey, prixod[],
/// realizatsiya[]</c>, every cell rendered as the old ПреобразоватьЗначение (<see cref="LegacyValue.Slow"/>).</item>
/// </list>
/// </summary>
public static class VatRegulated
{
    /// <summary>Form versions whose column layout was checked on live data (main.os ПоддерживаемыеВерсииФормы).</summary>
    public static readonly IReadOnlyList<string> SupportedFormVersions = ["01/03/2016"];

    /// <summary>Appendix 7 (purchases): answer field ← the section's 2-digit column number.</summary>
    public static readonly IReadOnlyList<(string Name, string No)> PrixodFields =
        [("name", "02"), ("inn", "03"), ("invoiceNo", "15"), ("date", "04"), ("exclVat", "05"), ("vat", "06")];

    /// <summary>Appendix 8 (sales).</summary>
    public static readonly IReadOnlyList<(string Name, string No)> RealizatsiyaFields =
        [("name", "02"), ("inn", "03"), ("invoiceNo", "04"), ("date", "05"), ("exclVat", "06"), ("vat", "07"), ("total", "08")];

    /// <summary>
    /// The organisation's ИНН/ПИНФЛ as it may go into the query text: digits only, 9 or 14 of them (it is a literal
    /// there, so nothing else may pass). Pure.
    /// </summary>
    public static string CheckInn(string inn)
    {
        var s = (inn ?? "").Trim();
        if (!(s.Length is 9 or 14) || !s.All(char.IsAsciiDigit))
            throw new ArgumentException("org_inn must be a 9- or 14-digit number");
        return s;
    }

    /// <summary>The query that finds the month's newest saved report (main.os, the same text). Pure.</summary>
    public static string QueryText(string inn, int year, int month)
    {
        if (year is < 1900 or > 2999 || month is < 1 or > 12) throw new ArgumentException("year and month must be a real month");
        int last = DateTime.DaysInMonth(year, month);
        string y = year.ToString(CultureInfo.InvariantCulture), m = month.ToString(CultureInfo.InvariantCulture),
               d = last.ToString(CultureInfo.InvariantCulture);
        return "ВЫБРАТЬ ПЕРВЫЕ 1 Ссылка КАК Рег, ДатаНачала КАК ДН, ДатаОкончания КАК ДО,\n" +
               "Дата КАК Дт, ДатаПодписи КАК ДП\n" +
               "ИЗ Документ.РегламентированныйОтчет\n" +
               "ГДЕ НаименованиеОтчета = \"Расчет НДС\" И ИсточникОтчета = \"РегламентированныйОтчетНДС\"\n" +
               " И НЕ ПометкаУдаления И Организация.ИНН = \"" + CheckInn(inn) + "\"\n" +
               $" И ДатаОкончания МЕЖДУ ДАТАВРЕМЯ({y},{m},{d},0,0,0) И ДАТАВРЕМЯ({y},{m},{d},23,59,59)\n" +
               "УПОРЯДОЧИТЬ ПО Дата УБЫВ";
    }

    public static JsonObject Read(SessionContext ctx, string inn, int year, int month)
    {
        using var scope = new ComScope();
        var query = QueryKit.NewQuery(ctx, scope, QueryText(inn, year, month));
        var result = scope.Track(Dispatch.Call(query, "Выполнить", ctx.Error), "РезультатЗапроса");
        var sel = scope.Track(Dispatch.Call(result, "Выбрать", ctx.Error), "Выборка");
        if (!Dispatch.CallBool(sel, "Следующий", ctx.Error))
            return new JsonObject { ["found"] = false, ["error"] = "regulated_vat_report_not_found" };

        object? Field(string name)
        {
            var v = Dispatch.Get(sel, name, ctx.Error);
            if (OneCValue.IsCom(v)) scope.Add(v, name);
            return v;
        }
        JsonNode? Cell(object? v) => IpcJson.ToNode(AsOld(LegacyValue.Slow(v, ctx)));
        var head = new JsonObject
        {
            ["dateStart"] = Cell(Field("ДН")), ["dateEnd"] = Cell(Field("ДО")),
            ["date"] = Cell(Field("Дт")), ["dateSigned"] = Cell(Field("ДП")),
        };

        // Read only: the object is taken to unpack ДанныеОтчета, never written.
        var reportRef = Field("Рег") ?? throw OneCException.Host("the report reference is empty", ctx.Error, "Получить", "Рег");
        var report = scope.Track(Dispatch.Call(reportRef, "ПолучитьОбъект", ctx.Error), "РегламентированныйОтчет");
        var storage = scope.Track(Dispatch.Get(report, "ДанныеОтчета", ctx.Error), "ДанныеОтчета");
        var data = Dispatch.Call(storage, "Получить", ctx.Error);
        if (OneCValue.IsCom(data)) scope.Add(data, "Данные");

        object? multi = null;
        JsonNode? version = null;
        if (OneCValue.IsCom(data))
            foreach (var kv in Dispatch.Each(data!, ctx.Error))
            {
                if (kv is null) continue;
                scope.Add(kv, "КлючИЗначение");
                string key = Convert.ToString(Dispatch.Get(kv, "Ключ", ctx.Error), CultureInfo.InvariantCulture) ?? "";
                if (key == "ДанныеМногострочныхРазделов")
                {
                    multi = Dispatch.Get(kv, "Значение", ctx.Error);
                    if (OneCValue.IsCom(multi)) scope.Add(multi, key);
                }
                else if (key == "ВерсияФормы")
                {
                    var v = Dispatch.Get(kv, "Значение", ctx.Error);
                    if (OneCValue.IsCom(v)) scope.Add(v, key);
                    version = Cell(v);
                }
            }

        var answer = new JsonObject { ["found"] = true, ["formVersion"] = version };
        if (!SupportedFormVersions.Contains(version?.ToString() ?? "", StringComparer.Ordinal))
        {
            answer["error"] = "unsupported_regulated_vat_form_version";
            foreach (var (k, v) in head) answer[k] = v?.DeepClone();
            answer["prixod"] = new JsonArray();
            answer["realizatsiya"] = new JsonArray();
            return answer;
        }

        var prixod = new JsonArray();
        var realizatsiya = new JsonArray();
        string prixodKey = "", realizatsiyaKey = "";
        if (OneCValue.IsCom(multi))
            foreach (var kv in Dispatch.Each(multi!, ctx.Error))
            {
                if (kv is null) continue;
                scope.Add(kv, "КлючИЗначение");
                string key = Convert.ToString(Dispatch.Get(kv, "Ключ", ctx.Error), CultureInfo.InvariantCulture) ?? "";
                bool isPrixod = key.StartsWith("П0007", StringComparison.Ordinal);
                if (!isPrixod && !key.StartsWith("П0008", StringComparison.Ordinal)) continue;
                var table = scope.Track(Dispatch.Get(kv, "Значение", ctx.Error), key);
                if (isPrixod)
                {
                    prixodKey = key;
                    prixod = Register(ctx, table, key, PrixodFields);
                }
                else
                {
                    realizatsiyaKey = key;
                    realizatsiya = Register(ctx, table, key, RealizatsiyaFields);
                }
            }

        foreach (var (k, v) in head) answer[k] = v?.DeepClone();
        answer["prixodKey"] = prixodKey;
        answer["realizatsiyaKey"] = realizatsiyaKey;
        answer["prixod"] = prixod;
        answer["realizatsiya"] = realizatsiya;
        return answer;
    }

    /// <summary>A cell as the old adapter wrote it (<see cref="LegacyValue.OscriptNumber"/>).</summary>
    private static object? AsOld(object? v) => LegacyValue.OscriptNumber(v);

    /// <summary>
    /// One appendix's rows (main.os ВатРегИзвлечьРеестр): per field the column <c>&lt;section key&gt;&lt;No&gt;</c> by
    /// index, null when the table has no such column.
    /// </summary>
    private static JsonArray Register(SessionContext ctx, object table, string sectionKey, IReadOnlyList<(string Name, string No)> fields)
    {
        using var scope = new ComScope();
        var columns = scope.Track(Dispatch.Get(table, "Колонки", ctx.Error), "Колонки");
        int count = Dispatch.CallInt(columns, "Количество", ctx.Error);
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int i = 0; i < count; i++)
        {
            using var cs = new ComScope();
            var col = cs.Track(Dispatch.Call(columns, "Получить", ctx.Error, i), "Колонка");
            index[Convert.ToString(Dispatch.Get(col, "Имя", ctx.Error), CultureInfo.InvariantCulture) ?? ""] = i;
        }
        var rows = new JsonArray();
        int n = Dispatch.CallInt(table, "Количество", ctx.Error);
        for (int r = 0; r < n; r++)
        {
            using var rs = new ComScope();
            var row = rs.Track(Dispatch.Call(table, "Получить", ctx.Error, r), "СтрокаТаблицыЗначений");
            var o = new JsonObject();
            foreach (var (name, no) in fields)
            {
                if (!index.TryGetValue(sectionKey + no, out int i))
                {
                    o[name] = null;
                    continue;
                }
                var v = Dispatch.Call(row, "Получить", ctx.Error, i);
                if (OneCValue.IsCom(v)) rs.Add(v, name);
                o[name] = IpcJson.ToNode(AsOld(LegacyValue.Slow(v, ctx)));
            }
            rows.Add(o);
        }
        return rows;
    }
}
