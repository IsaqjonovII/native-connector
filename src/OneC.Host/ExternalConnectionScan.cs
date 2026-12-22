using OneC.Interop;
using OneC.Sessions;

namespace OneC.Host;

/// <summary>A common module that an event subscription's handler lives in, with the two flags that matter over COM.</summary>
public sealed record ExtConnModule(string Name, bool ServerCall, bool ExternalConnection, IReadOnlyList<string> Subscriptions)
{
    /// <summary>«Вызов сервера» without «Внешнее соединение»: a COM write/post through a subscription in it fails.</summary>
    public bool Blocks => ServerCall && !ExternalConnection;
}

/// <summary>
/// The scan's answer. <c>status</c>: <c>ok</c> or <c>needs_fix</c>; <c>modules</c>: only the blocking ones
/// (<see cref="ExtConnModule.Blocks"/>); <c>handlerModules</c>: how many distinct handler modules were checked.
/// </summary>
public sealed record ExtConnScanResult(
    string Status, IReadOnlyList<ExtConnModule> Modules, int SubscriptionCount, int HandlerModules,
    IReadOnlyList<string> UnknownHandlers, string? Fix, long ElapsedMs);

/// <summary>
/// D6: the «Внешнее соединение» diagnosis, read-only (the old adapter's <c>ПолучитьHealScan</c>, main.os:22985).
/// An event subscription whose handler is in a common module marked «Вызов сервера» but not «Внешнее соединение»
/// breaks COM writes and posting: the subscription dispatch becomes a client→server call and the document object
/// cannot be passed ("mutable value" / textless СоздатьДокумент crash — KAN, Grossbook Digital 3.0, PV Consult).
/// Reading /schema succeeds on such a base and proves nothing; this scan reads the live metadata in milliseconds.
/// It never changes anything: the fix (tick «Внешнее соединение») is a Designer change with the owner's consent.
/// </summary>
public sealed class ExternalConnectionScan(SessionManager sessions)
{
    public const string FixText =
        "in Designer, open each listed common module and tick «Внешнее соединение» (keep «Сервер»); then update the database " +
        "configuration. Exchange mode is NOT a fix: it posts without movements.";

    public ExtConnScanResult Scan(string baseName, CancellationToken ct = default) => sessions.Use(baseName, ScanIn, ct);

    internal static ExtConnScanResult ScanIn(SessionContext ctx)
    {
        long t0 = Environment.TickCount64;
        using var scope = new ComScope();
        var md = scope.Track(Dispatch.Get(ctx.Connection, "Метаданные", ctx.Error), "Метаданные");

        var modules = new Dictionary<string, (bool ServerCall, bool ExternalConnection)>(StringComparer.OrdinalIgnoreCase);
        var common = scope.Track(Dispatch.Get(md, "ОбщиеМодули", ctx.Error), "ОбщиеМодули");
        int n = Dispatch.CallInt(common, "Количество", ctx.Error);
        for (int i = 0; i < n; i++)
        {
            using var s = new ComScope();
            var m = s.Track(Dispatch.Call(common, "Получить", ctx.Error, i), "ОбщийМодуль");
            string name = Dispatch.GetString(m, "Имя", ctx.Error) ?? "";
            modules[name] = (Dispatch.GetBool(m, "ВызовСервера", ctx.Error), Dispatch.GetBool(m, "ВнешнееСоединение", ctx.Error));
        }

        var subscriptions = new List<(string Subscription, string Handler)>();
        var subs = scope.Track(Dispatch.Get(md, "ПодпискиНаСобытия", ctx.Error), "ПодпискиНаСобытия");
        int k = Dispatch.CallInt(subs, "Количество", ctx.Error);
        for (int i = 0; i < k; i++)
        {
            using var s = new ComScope();
            var sub = s.Track(Dispatch.Call(subs, "Получить", ctx.Error, i), "ПодпискаНаСобытие");
            string subName = Dispatch.GetString(sub, "Имя", ctx.Error) ?? "";
            subscriptions.Add((subName, Text(ctx, s, Dispatch.Get(sub, "Обработчик", ctx.Error))));
        }
        return Evaluate(modules, subscriptions, Environment.TickCount64 - t0);
    }

    /// <summary>"ОбщийМодуль.Имя.Метод" (or "CommonModule.Имя.Метод") → "Имя": the token before the method.</summary>
    internal static string? HandlerModule(string handler)
    {
        var parts = handler.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return parts.Length >= 2 ? parts[^2] : null;
    }

    /// <summary>Pure: which handler modules block COM writes.</summary>
    internal static ExtConnScanResult Evaluate(IReadOnlyDictionary<string, (bool ServerCall, bool ExternalConnection)> modules,
                                               IReadOnlyList<(string Subscription, string Handler)> subscriptions, long elapsedMs)
    {
        var byModule = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var unknown = new List<string>();
        foreach (var (sub, handler) in subscriptions)
        {
            if (HandlerModule(handler) is not { } module || !modules.ContainsKey(module))
            {
                if (handler.Length > 0) unknown.Add($"{sub}: {handler}");
                continue;
            }
            if (!byModule.TryGetValue(module, out var list)) byModule[module] = list = new List<string>();
            list.Add(sub);
        }
        var blocking = byModule
            .Select(kv => new ExtConnModule(kv.Key, modules[kv.Key].ServerCall, modules[kv.Key].ExternalConnection, kv.Value))
            .Where(m => m.Blocks)
            .OrderBy(m => m.Name, StringComparer.Ordinal)
            .ToList();
        return new ExtConnScanResult(blocking.Count > 0 ? "needs_fix" : "ok", blocking, subscriptions.Count, byModule.Count,
                                     unknown, blocking.Count > 0 ? FixText : null, elapsedMs);
    }

    /// <summary>A metadata property as text: a string as is, anything else through 1C's own Строка().</summary>
    private static string Text(SessionContext ctx, ComScope scope, object? v)
    {
        if (v is null) return "";
        if (v is string s) return s.Trim();
        if (!OneCValue.IsCom(v)) return v.ToString()?.Trim() ?? "";
        scope.Add(v, "value");
        try { return (Dispatch.Call(ctx.Connection, "Строка", ctx.Error, v) as string)?.Trim() ?? ""; }
        catch (OneCException) { return ""; }
    }
}
