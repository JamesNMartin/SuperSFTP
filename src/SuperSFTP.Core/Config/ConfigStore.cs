using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace SuperSFTP.Core.Config;

/// <summary>Loads and saves settings, sites and trusted keys as JSON files. Secrets are encrypted on the way out.</summary>
public sealed class ConfigStore
{
    private readonly JsonSerializerOptions _json;
    private readonly Lock _gate = new();
    private readonly HashSet<string> _lockedSecrets = [];

    public string Directory { get; }
    public SecretProtector Secrets { get; } = new();
    public AppSettings Settings { get; private set; } = new();
    public List<SessionData> Sites { get; private set; } = [];
    /// <summary>"host:port" (with a kind prefix) to the accepted fingerprints.</summary>
    public Dictionary<string, List<string>> TrustedKeys { get; private set; } = [];
    /// <summary>Keeps everything in memory: nothing is read from or written to disk.</summary>
    public bool InMemory { get; init; }
    /// <summary>From /logsize; for this run only.</summary>
    public (long Size, int Count)? LogLimit { get; set; }

    public event Action? SitesChanged;
    public event Action? SettingsChanged;

    /// <summary>A folder "Settings" beside the program makes it portable.</summary>
    public static string DefaultDirectory { get; } = Path.Combine(AppContext.BaseDirectory, Installation.PortableFolder) is var portable && System.IO.Directory.Exists(portable) ? portable
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SuperSFTP");
    private string SettingsFile => Path.Combine(Directory, "settings.json");
    private string SitesFile => Path.Combine(Directory, "sites.json");
    private string KeysFile => Path.Combine(Directory, "trusted-keys.json");

    public ConfigStore(string? directory = null)
    {
        Directory = directory ?? DefaultDirectory;
        _json = new JsonSerializerOptions
        {
            WriteIndented = true,
            Converters = { new JsonStringEnumConverter() },
            TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { ProtectSecrets, OmitDefaults } },
        };
    }

    public bool NeedsMasterPassword => Settings.MasterPasswordVerifier.Length > 0 && !Secrets.IsUnlocked;

    public ConfigStore Load()
    {
        Settings = Read<AppSettings>(SettingsFile) ?? new();
        Sites = Read<List<SessionData>>(SitesFile) ?? [];
        TrustedKeys = Read<Dictionary<string, List<string>>>(KeysFile) ?? [];
        return this;
    }

    public bool UnlockMasterPassword(string password)
    {
        if (!Secrets.Unlock(password, Settings.MasterPasswordVerifier)) return false;
        // Values were blank while locked; read them again now that they can be decrypted.
        Load();
        SitesChanged?.Invoke();
        return true;
    }

    public void SetMasterPassword(string? password)
    {
        if (NeedsMasterPassword) throw new InvalidOperationException("Unlock the current master password first.");
        if (string.IsNullOrEmpty(password)) { Secrets.ClearMasterPassword(); Settings.MasterPasswordVerifier = ""; }
        else Settings.MasterPasswordVerifier = Secrets.SetMasterPassword(password);
        SaveSettings();
        SaveSites();
    }

    public void SaveSettings() { Write(SettingsFile, Settings); SettingsChanged?.Invoke(); }

    public void SaveSites()
    {
        Sites = [.. Sites.OrderBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)];
        Write(SitesFile, Sites);
        SitesChanged?.Invoke();
    }

    public SessionData? FindSite(string name) => Sites.Find(s => s.Name.Equals(name, StringComparison.OrdinalIgnoreCase));

    public void SaveSite(SessionData site, string? previousName = null)
    {
        Sites.RemoveAll(s => s.Name.Equals(site.Name, StringComparison.OrdinalIgnoreCase)
            || (previousName != null && s.Name.Equals(previousName, StringComparison.OrdinalIgnoreCase)));
        Sites.Add(site.Clone());
        SaveSites();
    }

    public bool IsTrusted(string key, string fingerprint) => TrustedKeys.TryGetValue(key, out var list) && list.Contains(fingerprint);

    public void Trust(string key, string fingerprint, bool replace)
    {
        lock (_gate)
        {
            if (replace || !TrustedKeys.TryGetValue(key, out var list)) TrustedKeys[key] = list = [];
            if (!list.Contains(fingerprint)) list.Add(fingerprint);
        }
        Write(KeysFile, TrustedKeys);
    }

    public void ForgetTrusted() { TrustedKeys.Clear(); Write(KeysFile, TrustedKeys); }

    public T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, _json), _json)!;

    /// <summary>Exports everything except secrets, which only decrypt for this Windows user anyway.</summary>
    public void Export(string file, bool includePasswords)
    {
        var bundle = new Bundle { Settings = Settings, Sites = [.. Sites.Select(s => s.Clone())], TrustedKeys = TrustedKeys };
        if (!includePasswords)
            foreach (var site in bundle.Sites)
                foreach (var p in SessionData.SecretProperties) p.SetValue(site, "");
        Write(file, bundle);
    }

    public void Import(string file)
    {
        var bundle = Read<Bundle>(file) ?? throw new InvalidDataException(L.F($"'{file}' is not a SuperSFTP configuration backup."));
        Settings = bundle.Settings;
        Sites = bundle.Sites;
        TrustedKeys = bundle.TrustedKeys;
        SaveSettings();
        SaveSites();
        Write(KeysFile, TrustedKeys);
    }

    private sealed class Bundle
    {
        public AppSettings Settings { get; set; } = new();
        public List<SessionData> Sites { get; set; } = [];
        public Dictionary<string, List<string>> TrustedKeys { get; set; } = [];
    }

    private T? Read<T>(string file) where T : class
    {
        if (InMemory || !File.Exists(file)) return null;
        try { return JsonSerializer.Deserialize<T>(File.ReadAllText(file), _json); }
        catch (JsonException)
        {
            // Never overwrite a file we could not read: keep it for the user to recover.
            File.Copy(file, file + ".broken", overwrite: true);
            return null;
        }
    }

    private void Write<T>(string file, T value)
    {
        if (InMemory) return;
        lock (_gate)
        {
            // A locked store holds blank secrets; saving it would erase them.
            if (NeedsMasterPassword && value is not Dictionary<string, List<string>> && _lockedSecrets.Count > 0)
                throw new InvalidOperationException("Enter the master password before changing the configuration.");
            System.IO.Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(file))!);
            var temp = file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(value, _json));
            File.Move(temp, file, overwrite: true);
        }
    }

    private void ProtectSecrets(JsonTypeInfo type)
    {
        if (type.Type != typeof(SessionData)) return;
        foreach (var property in type.Properties)
        {
            if (!SessionData.IsSecret(property.Name) || property.Get == null || property.Set == null) continue;
            var (get, set) = (property.Get, property.Set);
            property.Get = o => Secrets.Protect((string)get(o)!);
            property.Set = (o, v) =>
            {
                if (Secrets.TryUnprotect((string?)v ?? "", out var plain)) set(o, plain);
                else _lockedSecrets.Add(property.Name);
            };
        }
    }

    private static void OmitDefaults(JsonTypeInfo type)
    {
        if (type.Type != typeof(SessionData)) return;
        var defaults = new SessionData();
        foreach (var property in type.Properties)
        {
            var clr = typeof(SessionData).GetProperty(property.Name);
            if (clr == null) continue;
            var standard = clr.GetValue(defaults);
            property.ShouldSerialize = (o, _) => !Equals(clr.GetValue(o), standard);
        }
    }
}
