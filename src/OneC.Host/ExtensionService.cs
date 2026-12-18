using OneC.Interop;
using OneC.Sessions;

namespace OneC.Host;

public sealed record ExtensionState(string? Was, string? Now, bool Changed);

/// <summary>
/// The AIBA connector extension (<c>extension/</c>) in one infobase: installed, updated and removed through
/// 1C's own extension manager over the session we already have — no Designer, no exclusive access. It needs
/// unsafe mode (it reads log files on the server), so only a base the configuration names ever gets it.
/// </summary>
public sealed class ExtensionService(SessionManager sessions)
{
    public const string Name = "AIBAConnector";

    /// <summary>The read functions of <c>AIBA_LogGate</c>; nothing else of the extension can be called through here.</summary>
    private static readonly HashSet<string> LogFunctions = new(StringComparer.Ordinal) { "Журналы", "Размеры", "Сегменты", "Прочитать" };

    /// <summary>Installs the file when the base has no such extension or another version of it.</summary>
    public ExtensionState Ensure(string baseName, string file, string version, CancellationToken ct)
    {
        if (!File.Exists(file)) throw new ArgumentException($"extension file {file} not found");
        var state = sessions.Use(baseName, ctx =>
        {
            using var scope = new ComScope();
            var manager = scope.Track(Dispatch.Get(ctx.Connection, "РасширенияКонфигурации", ctx.Error), "РасширенияКонфигурации");
            var ext = Find(ctx, scope, manager);
            string? was = ext is null ? null : Dispatch.GetString(ext, "Версия", ctx.Error);
            // In safe mode (how Designer or a user adds one) the same version cannot read files: written again.
            if (was == version && Dispatch.Get(ext!, "БезопасныйРежим", ctx.Error) is false) return new ExtensionState(was, was, false);

            ext ??= scope.Track(Dispatch.Call(manager, "Создать", ctx.Error), "Расширение");
            Dispatch.Set(ext, "БезопасныйРежим", false, ctx.Error);
            var protection = scope.Track(Dispatch.Call(ctx.Connection, "NewObject", ctx.Error, "ОписаниеЗащитыОтОпасныхДействий"), "Защита");
            Dispatch.Set(protection, "ПредупреждатьОбОпасныхДействиях", false, ctx.Error);
            Dispatch.Set(ext, "ЗащитаОтОпасныхДействий", protection, ctx.Error);
            var data = scope.Track(Dispatch.Call(ctx.Connection, "NewObject", ctx.Error, "ДвоичныеДанные", file), "ДвоичныеДанные");
            QueryKit.Release(Dispatch.Call(ext, "Записать", ctx.Error, data));

            var written = Find(ctx, scope, manager) ?? throw OneCException.Host("the extension is not there after the write", ctx.Error, "Ensure", Name);
            string? now = Dispatch.GetString(written, "Версия", ctx.Error);
            if (now != version) throw OneCException.Host($"{Path.GetFileName(file)} is version {now}, expected {version}", ctx.Error, "Ensure", Name);
            // 1C stores an extension it will not apply (a conflict with the configuration or another extension)
            // without any error: ask it.
            var problems = scope.Track(Dispatch.Call(written, "ПроверитьВозможностьПрименения", ctx.Error), "Проблемы");
            int n = Dispatch.CallInt(problems, "Количество", ctx.Error);
            if (n > 0)
                throw OneCException.Host("1C will not apply the extension: " + string.Join("; ", Enumerable.Range(0, n).Select(i =>
                    Dispatch.GetString(scope.Track(Dispatch.Call(problems, "Получить", ctx.Error, i), "Проблема"), "Описание", ctx.Error))), ctx.Error, "Ensure", Name);
            return new ExtensionState(was, now, true);
        }, ct);
        // A session sees the extensions it started with: the next call must get a new one.
        if (state.Changed) sessions.DrainBase(baseName);
        return state;
    }

    public ExtensionState Remove(string baseName, CancellationToken ct)
    {
        var state = sessions.Use(baseName, ctx =>
        {
            using var scope = new ComScope();
            var ext = Find(ctx, scope, scope.Track(Dispatch.Get(ctx.Connection, "РасширенияКонфигурации", ctx.Error), "РасширенияКонфигурации"));
            if (ext is null) return new ExtensionState(null, null, false);
            string? was = Dispatch.GetString(ext, "Версия", ctx.Error);
            QueryKit.Release(Dispatch.Call(ext, "Удалить", ctx.Error));
            return new ExtensionState(was, null, true);
        }, ct);
        if (state.Changed) sessions.DrainBase(baseName);
        return state;
    }

    /// <summary>One call of the log reader on the 1C server; every function takes and returns plain text and numbers.</summary>
    public string Logs(string baseName, string function, object?[] args, CancellationToken ct)
    {
        if (!LogFunctions.Contains(function)) throw new ArgumentException($"'{function}' is not a log function");
        return sessions.Use(baseName, ctx =>
        {
            using var scope = new ComScope();
            var gate = scope.Track(Dispatch.Get(ctx.Connection, "AIBA_LogGate", ctx.Error), "AIBA_LogGate");
            return Dispatch.Call(gate, function, ctx.Error, args) as string ?? "";
        }, ct);
    }

    private static object? Find(SessionContext ctx, ComScope scope, object manager)
    {
        var all = scope.Track(Dispatch.Call(manager, "Получить", ctx.Error), "Расширения");
        int n = Dispatch.CallInt(all, "Количество", ctx.Error);
        for (int i = 0; i < n; i++)
        {
            var e = scope.Track(Dispatch.Call(all, "Получить", ctx.Error, i), "Расширение");
            if (Dispatch.GetString(e, "Имя", ctx.Error) == Name) return e;
        }
        return null;
    }
}
