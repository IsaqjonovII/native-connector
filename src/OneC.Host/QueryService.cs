using System.Text.RegularExpressions;
using OneC.Interop;
using OneC.Sessions;

namespace OneC.Host;

public sealed record QueryAnswer(List<Dictionary<string, object?>> Rows, int SessionId);

/// <summary>
/// The old adapter's read-only <c>POST /api/db/{db}/query</c> (main.os ВыполнитьЗапрос /
/// ВыполнитьЗапросСтрого), for the cloud's <c>adapter_read</c> QUERY on a native base: a 1C query
/// text that starts with ВЫБРАТЬ / SELECT, every column of every row by INDEX (a column named like a
/// selection method — Количество — must not hit the method), each value rendered by the old rules
/// (<see cref="LegacyValue.Slow"/> = ПреобразоватьЗначение).
/// <para>Differences from the old route, on purpose: a query that fails is an error (the old tolerant
/// route answered an empty success, which callers could not tell from "no rows"); the row count is
/// bounded (<see cref="MaxRows"/>) and going past it is an error, never a silent cut. A cell that cannot
/// be read is left out of its row unless <c>strict</c> — exactly the old tolerant behaviour.</para>
/// </summary>
public sealed class QueryService
{
    public const int MaxRows = 50_000;
    public const int MaxChars = 20_000;

    private static readonly Regex Head = new(@"^(ВЫБРАТЬ|SELECT)(?![\p{L}\p{Nd}_])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly SessionManager _sessions;

    public QueryService(SessionManager sessions) => _sessions = sessions;

    /// <summary>The text after leading whitespace and <c>//</c> comment lines starts with ВЫБРАТЬ / SELECT. Pure.</summary>
    public static bool IsSelect(string text)
    {
        var rest = text.TrimStart();
        while (rest.StartsWith("//", StringComparison.Ordinal))
        {
            int nl = rest.IndexOf('\n');
            rest = nl < 0 ? "" : rest[(nl + 1)..].TrimStart();
        }
        return Head.IsMatch(rest);
    }

    /// <param name="guids">A reference cell as its GUID (<see cref="LegacyValue.Guid"/>) instead of its name — native
    /// only (<c>refs: "guid"</c>); the old adapter has no such option and answers names.</param>
    public QueryAnswer Run(string baseName, string text, bool strict, bool guids = false, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(text)) throw new ArgumentException("'query' is required");
        if (text.Length > MaxChars) throw new ArgumentException($"'query' is longer than {MaxChars} characters");
        if (!IsSelect(text)) throw new ArgumentException("'query' must start with ВЫБРАТЬ or SELECT");
        return _sessions.Use(baseName, ctx => Execute(ctx, text, strict, guids, ct), ct);
    }

    private static QueryAnswer Execute(SessionContext ctx, string text, bool strict, bool guids, CancellationToken ct)
    {
        using var scope = new ComScope();
        var query = QueryKit.NewQuery(ctx, scope, text);
        var result = scope.Track(Dispatch.Call(query, "Выполнить", ctx.Error), "РезультатЗапроса");
        var columns = scope.Track(Dispatch.Get(result, "Колонки", ctx.Error), "Колонки");
        int count = Convert.ToInt32(Dispatch.Call(columns, "Количество", ctx.Error));
        var names = new string[count];
        for (int i = 0; i < count; i++)
        {
            using var cs = new ComScope();
            var col = cs.Track(Dispatch.Call(columns, "Получить", ctx.Error, i), "Колонка");
            names[i] = Convert.ToString(Dispatch.Get(col, "Имя", ctx.Error)) ?? "";
        }
        var cursor = new DispatchMemo(scope.Track(Dispatch.Call(result, "Выбрать", ctx.Error), "Выборка"));
        var rows = new List<Dictionary<string, object?>>();
        while (cursor.CallBool("Следующий", ctx.Error))
        {
            ct.ThrowIfCancellationRequested();
            if (rows.Count >= MaxRows)
                throw new ArgumentException($"the query returned more than {MaxRows} rows; narrow it (ПЕРВЫЕ / ГДЕ)");
            using var rowScope = new ComScope();
            var row = new Dictionary<string, object?>(count, StringComparer.Ordinal);
            for (int i = 0; i < count; i++)
            {
                try
                {
                    var v = cursor.Call("Получить", ctx.Error, i);
                    if (OneCValue.IsCom(v)) rowScope.Add(v, names[i]);
                    row[names[i]] = LegacyValue.OscriptNumber(guids ? LegacyValue.Guid(v, ctx) : LegacyValue.Slow(v, ctx));
                }
                catch (OneCException) when (!strict)
                {
                    // ВыполнитьЗапрос: Попытка … Исключение КонецПопытки around each cell.
                }
            }
            rows.Add(row);
        }
        return new QueryAnswer(rows, ctx.SessionId);
    }
}
