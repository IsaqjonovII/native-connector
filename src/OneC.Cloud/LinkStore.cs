using System.Text.Json;

namespace OneC.Cloud;

/// <summary>
/// One local infobase linked to a cloud 1C record. <see cref="CreatedHere"/> = this app made the
/// record (a fresh partition); only those get the status heartbeat, so the app never marks
/// another connector's record active (spec §9 q2–q4).
/// </summary>
public sealed record CloudLink(string Env, string UserId, string BaseName, string OneCId, string CompanyId,
                               string CompanyName, string RecordName, string OdataName, string Provider,
                               bool CreatedHere, DateTime LinkedUtc);

/// <summary>
/// <c>%LOCALAPPDATA%\AIBA\Connector\links.json</c>, keyed (env, user, base). Separate from the
/// infobase list: bases belong to the machine, links to a cloud account in one environment.
/// Holds no token and no password.
/// </summary>
public sealed class LinkStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly string _path;
    private List<CloudLink> _links = new();

    public event EventHandler? Changed;

    public LinkStore(string? dir = null)
    {
        _path = Path.Combine(dir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AIBA", "Connector"),
                             "links.json");
        // C6: a damaged links.json is kept as .corrupt and the last good copy used — never an empty list that the
        // next link writes over the real file; an unreadable one is not saved over at all.
        var r = SafeJsonFile.Load(_path, Parse);
        _links = r.Value ?? new();
        LoadError = r.Error;
        CanSave = r.CanSave;
    }

    private static List<CloudLink>? Parse(string text) => JsonSerializer.Deserialize<List<CloudLink>>(text);

    /// <summary>Why links.json did not load cleanly; null = fine.</summary>
    public string? LoadError { get; }

    /// <summary>False while saving could write over a links.json nobody has a copy of.</summary>
    public bool CanSave { get; }

    public IReadOnlyList<CloudLink> For(string env, string userId) =>
        _links.Where(l => l.Env == env && l.UserId == userId).ToList();

    public CloudLink? Get(string env, string userId, string baseName) =>
        _links.FirstOrDefault(l => l.Env == env && l.UserId == userId && Same(l.BaseName, baseName));

    public void Set(CloudLink link)
    {
        _links.RemoveAll(l => l.Env == link.Env && l.UserId == link.UserId && Same(l.BaseName, link.BaseName));
        _links.Add(link);
        Save();
    }

    public void Remove(string env, string userId, string baseName)
    {
        if (_links.RemoveAll(l => l.Env == env && l.UserId == userId && Same(l.BaseName, baseName)) > 0) Save();
    }

    /// <summary>Forgets the link to a cloud record that was deleted.</summary>
    public void RemoveRecord(string env, string userId, string oneCId)
    {
        if (_links.RemoveAll(l => l.Env == env && l.UserId == userId && l.OneCId == oneCId) > 0) Save();
    }

    private static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    private void Save()
    {
        if (!CanSave) throw new InvalidOperationException(LoadError ?? "links.json could not be read, so it is not saved over.");
        SafeJsonFile.Save(_path, JsonSerializer.Serialize(_links, Json), t => SafeJsonFile.Parses(t, Parse));
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
