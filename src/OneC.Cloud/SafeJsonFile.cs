using System.Text.Json;

namespace OneC.Cloud;

/// <summary>The outcome of <see cref="SafeJsonFile.Load{T}"/>.</summary>
/// <param name="Value">The file's content, the last good copy's, or default when neither could be read.</param>
/// <param name="Error">What went wrong, for the user and app.log; null = read fine (or no file yet).</param>
/// <param name="CanSave">False = saving now could destroy data nobody has a copy of (the file could not be read,
/// or its damaged copy could not be kept): the caller must not write the file.</param>
public sealed record JsonLoad<T>(T? Value, string? Error, bool CanSave);

/// <summary>
/// C6 (old connector 4dd770a, "garbled ≠ empty"): a local JSON list that cannot be parsed must never load as an
/// empty list that the next save writes over the real file.
///   - a damaged file is copied to <c>&lt;file&gt;.corrupt</c> (an existing <c>.corrupt</c> is never overwritten:
///     the next one gets a time stamp), then the last good copy <c>&lt;file&gt;.bak</c> is used when it parses;
///   - a file that cannot be read at all (locked, no access) is reported and must not be saved over;
///   - every save first keeps the file it replaces as <c>.bak</c> when that file still parses, then writes
///     atomically (tmp + move).
/// </summary>
public static class SafeJsonFile
{
    public static JsonLoad<T> Load<T>(string path, Func<string, T?> parse)
    {
        string text;
        try
        {
            if (!File.Exists(path)) return new JsonLoad<T>(default, null, true);
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return new JsonLoad<T>(default, $"{Path.GetFileName(path)} could not be read ({e.Message}). Nothing is saved over it.", false);
        }
        try { return new JsonLoad<T>(parse(text), null, true); }
        catch (JsonException) { }

        string? kept = KeepCorrupt(path);
        string keptNote = kept is null ? "" : $" The damaged file is kept as {Path.GetFileName(kept)}.";
        try
        {
            string bak = path + ".bak";
            if (File.Exists(bak) && parse(File.ReadAllText(bak)) is { } good)
                return new JsonLoad<T>(good, $"{Path.GetFileName(path)} was damaged; the last good copy was restored.{keptNote}", kept is not null);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        return new JsonLoad<T>(default, kept is null
            ? $"{Path.GetFileName(path)} is damaged and could not be copied aside. Nothing is saved over it."
            : $"{Path.GetFileName(path)} was damaged and there is no good copy: the list starts empty.{keptNote}", kept is not null);
    }

    /// <summary>Atomic write; the replaced file is kept as <c>.bak</c> first when <paramref name="isGood"/> says it parses.</summary>
    public static void Save(string path, string text, Func<string, bool> isGood)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        try
        {
            if (File.Exists(path) && isGood(File.ReadAllText(path))) File.Copy(path, path + ".bak", overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
        string tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);          // never a half-written file
    }

    /// <summary>Does <paramref name="text"/> parse with <paramref name="parse"/>? For <see cref="Save"/>.</summary>
    public static bool Parses<T>(string text, Func<string, T?> parse)
    {
        try { return parse(text) is not null; }
        catch (JsonException) { return false; }
    }

    /// <summary>Copies the damaged file aside without ever overwriting an earlier copy; null when that failed.</summary>
    private static string? KeepCorrupt(string path)
    {
        string target = path + ".corrupt";
        try
        {
            // The same damaged file loaded again (every start, every read) is kept once, not once per load.
            byte[] bytes = File.ReadAllBytes(path);
            string dir = Path.GetDirectoryName(Path.GetFullPath(path))!;
            foreach (var earlier in Directory.EnumerateFiles(dir, Path.GetFileName(path) + ".corrupt*"))
                if (File.ReadAllBytes(earlier).AsSpan().SequenceEqual(bytes)) return earlier;
            if (File.Exists(target)) target = $"{path}.corrupt-{DateTime.UtcNow:yyyyMMddHHmmssfff}";
            File.Copy(path, target, overwrite: false);
            return target;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
