namespace OneC.Interop;

/// <summary>
/// Stable, UI-facing error codes — a port of the old adapter's КлассифицироватьОшибку1С
/// (connector main.os:1951), same order, same Russian + English phrases, so screens and the
/// cloud keep the codes they already understand. The platform answers in either language
/// depending on the machine, hence both.
/// </summary>
public static class ErrorCategory
{
    public const string Auth = "auth";
    public const string License = "license";
    public const string Path = "path";
    public const string Version = "version";
    public const string Permission = "permission";
    public const string Network = "network";
    public const string Unknown = "unknown";
    /// <summary>
    /// Not a 1C message: the base stopped answering (calls or a Connect that outlived their callers), so the host
    /// opens no new session for it until they come back (DECISIONS D55). Never matched from 1C's text.
    /// </summary>
    public const string Unresponsive = "unresponsive";

    private static readonly (string Code, string[] Phrases)[] Rules =
    {
        (Auth, new[] { "идентификация пользователя", "имя пользователя или пароль",
                       "user identification failed", "incorrect user name or password" }),
        (License, new[] { "лицензи", "license", "ключ защиты", "protection key" }),
        (Path, new[] { "1cv8.1cd", "файл базы данных", "не обнаружен файл", "не найден файл",
                       "database file", "infobase file" }),
        // Before Network: the server grammar ("Различаются версии клиента и сервера (8.3.15.1565 - 8.3.18.1289)" /
        // "Different client and server versions …") names the server and read as a network fault, retried every
        // 60 s; the file grammar ("platform version 8.3.17 or above is required") read as unknown (old 9b4220c).
        (Version, new[] { "несовместим", "incompatible",
                          "версии клиента и сервера", "версия клиента и сервера", "client and server versions",
                          "или выше", "or above", "or higher" }),
        (Permission, new[] { "доступ запрещ", "недостаточно прав", "access denied", "insufficient rights" }),
        (Network, new[] { "сервер", "кластер", "недоступ", "не найден",
                          "server", "cluster", "unavailable", "not found" })
    };

    public static string Classify(string? message)
    {
        if (string.IsNullOrEmpty(message)) return Unknown;
        string t = message.ToLowerInvariant();
        foreach (var (code, phrases) in Rules)
            foreach (var p in phrases)
                if (t.Contains(p, StringComparison.Ordinal)) return code;
        return Unknown;
    }
}
