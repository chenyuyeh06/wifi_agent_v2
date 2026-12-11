using System.Security.Cryptography;
using System.Text.Json;

namespace Wifi.Core;

public sealed record AuthReservation(string Key, DateTimeOffset Expires);
public sealed record CatalogEntry(StoreCatalog Catalog, string KeyFingerprint);
public sealed record StateData(int Schema, Settings Settings, PortalProfile[] Profiles,
    Dictionary<string, byte[]> Secrets, HistoryEntry[] History, LearnedAccessPoint[] Learned,
    CatalogEntry[] Catalogs, AuthReservation[] Reservations)
{
    public static StateData Empty() => new(1, new(), [], [], [], [], [], []);
}

/// <summary>One writer process. Each mutation atomically commits metadata and protected credentials together.</summary>
public sealed class StateStore
{
    private readonly string file;
    private readonly ISecretProtector protector;
    private readonly object gate = new();
    private StateData data;

    public StateStore(string directory, ISecretProtector protector)
    {
        this.protector = protector;
        Directory.CreateDirectory(directory);
        file = Path.Combine(directory, "state.json");
        using var stream = File.Exists(file) ? File.OpenRead(file) : null;
        data = stream is null ? StateData.Empty() :
            JsonSerializer.Deserialize<StateData>(stream) ?? throw new InvalidDataException("state.json");
        if (data is not { Schema: 1, Settings: not null, Profiles: not null, Secrets: not null, History: not null,
                Learned: not null, Catalogs: not null, Reservations: not null })
            throw new InvalidDataException("state.json");
        foreach (var profile in data.Profiles) NetworkValidation.Validate(profile);
    }

    public (Settings Settings, PortalProfile[] Profiles, HistoryEntry[] History, LearnedAccessPoint[] Learned,
        StoreCatalog[] Catalogs) Snapshot()
    {
        var saved = Volatile.Read(ref data);
        return (saved.Settings, [.. saved.Profiles], [.. saved.History], [.. saved.Learned],
            saved.Catalogs.Select(e => e.Catalog with
            {
                Stores = e.Catalog.Stores.Select(s => s with { Bssids = [.. s.Bssids] }).ToArray()
            }).ToArray());
    }

    public Settings ReadSettings() => Volatile.Read(ref data).Settings;
    public PortalProfile[] ReadProfiles() => [.. Volatile.Read(ref data).Profiles];
    public HistoryEntry[] ReadHistory() => [.. Volatile.Read(ref data).History];

    public void SetSettings(Settings settings) => Change(s => s with { Settings = settings });

    public void SaveProfile(PortalProfile profile, PortalSecret? secret, bool removeSecret = false)
    {
        NetworkValidation.Validate(profile);
        if (secret is not null && (profile.Kind == PortalKind.Manual || secret.Account.Length is < 1 or > 1024 ||
            secret.Password.Length is < 1 or > 1024))
            throw new ArgumentException("請輸入有效的帳號與密碼。");
        var key = ProfileKey(profile.Id);
        Change(s =>
        {
            if (s.Profiles.Any(p => p.Id != profile.Id && p.SsidHex == profile.SsidHex && p.Bssid == profile.Bssid))
                throw new ArgumentException("此 SSID 與 BSSID 已有設定。");
            var previous = s.Profiles.SingleOrDefault(p => p.Id == profile.Id);
            var secrets = new Dictionary<string, byte[]>(s.Secrets);
            if (removeSecret || (previous is not null && (previous.SsidHex != profile.SsidHex ||
                previous.Bssid != profile.Bssid || previous.Kind != profile.Kind ||
                previous.LoginUrl != profile.LoginUrl || previous.SubmitUrl != profile.SubmitUrl)))
                secrets.Remove(key);
            if (secret is not null) secrets[key] = Seal(secret, key);
            return s with
            {
                Profiles = [.. s.Profiles.Where(p => p.Id != profile.Id), profile],
                Secrets = secrets
            };
        });
    }

    public void DeleteProfile(Guid id) => Change(s =>
    {
        var secrets = new Dictionary<string, byte[]>(s.Secrets);
        secrets.Remove(ProfileKey(id));
        return s with { Profiles = s.Profiles.Where(p => p.Id != id).ToArray(), Secrets = secrets };
    });

    public PortalSecret? ReadProfileSecret(PortalProfile profile)
    {
        lock (gate)
            return data.Profiles.Contains(profile) ? ReadSecret<PortalSecret>(ProfileKey(profile.Id)) : null;
    }

    public void SaveStoreKey(string provider, string store, string? key) => Change(s =>
    {
        if (key is not null && !NetworkValidation.IsWpa2Passphrase(key))
            throw new ArgumentException("WPA2 密碼須為 8 至 63 個可列印 ASCII 字元。");
        if (!s.Catalogs.Any(e => e.Catalog.Provider == provider && e.Catalog.Stores.Any(z => z.Id == store)))
            throw new ArgumentException("此門市未出現在已匯入的目錄。");
        var purpose = StoreKey(provider, store);
        var secrets = new Dictionary<string, byte[]>(s.Secrets);
        if (key is null) secrets.Remove(purpose);
        else secrets[purpose] = Seal(key, purpose);
        return s with { Secrets = secrets };
    });

    public string? ReadStoreKey(string provider, string store) => ReadSecret<string>(StoreKey(provider, store));

    public void InstallCatalog(CatalogEntry entry) => Change(s =>
    {
        var catalog = entry.Catalog;
        var previous = s.Catalogs.SingleOrDefault(e => e.Catalog.Provider == catalog.Provider);
        if (previous is not null && (previous.KeyFingerprint != entry.KeyFingerprint ||
            previous.Catalog.Version >= catalog.Version))
            throw new ArgumentException("目錄簽署者不同或版本並未更新。");
        var activeStores = catalog.Stores.Select(store => store.Id).ToHashSet(StringComparer.Ordinal);
        var secrets = new Dictionary<string, byte[]>(s.Secrets);
        if (previous is not null)
            foreach (var old in previous.Catalog.Stores)
                if (!activeStores.Contains(old.Id) ||
                    catalog.Stores.Any(z => z.Id == old.Id && z.SsidHex != old.SsidHex))
                    secrets.Remove(StoreKey(catalog.Provider, old.Id));
        return s with
        {
            Catalogs = [.. s.Catalogs.Where(e => e.Catalog.Provider != catalog.Provider), entry],
            Learned = s.Learned.Where(a => a.Provider != catalog.Provider || catalog.Stores.Any(store =>
                store.Id == a.StoreId && store.SsidHex == a.SsidHex &&
                (store.Bssids.Length == 0 || store.Bssids.Contains(a.Bssid)))).ToArray(),
            Secrets = secrets
        };
    });

    public bool Reserve(string key, DateTimeOffset now, TimeSpan cooldown)
    {
        lock (gate)
        {
            if (data.Reservations.Any(r => r.Key == key && r.Expires > now)) return false;
            Commit(data with
            {
                Reservations = [.. data.Reservations.Where(r => r.Expires > now), new(key, now + cooldown)]
            });
            return true;
        }
    }

    public void Record(HistoryEntry item, LearnedAccessPoint? learned = null) => Change(s => s with
    {
        History = [item, .. s.History.Take(499)],
        Learned = learned is null ? s.Learned :
            [learned, .. s.Learned.Where(x => x.Provider != learned.Provider || x.Bssid != learned.Bssid).Take(999)]
    });

    public void ClearHistory() => Change(s => s with { History = [], Learned = [] });

    private static string ProfileKey(Guid id) => $"portal/{id:N}";
    private static string StoreKey(string provider, string store) => $"provider/{provider}/{store}";

    private byte[] Seal<T>(T value, string purpose)
    {
        var clear = JsonSerializer.SerializeToUtf8Bytes(value);
        try { return protector.Protect(clear, purpose); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    private T? ReadSecret<T>(string purpose) where T : class
    {
        lock (gate)
        {
            if (!data.Secrets.TryGetValue(purpose, out var encrypted)) return null;
            var clear = protector.Unprotect(encrypted, purpose);
            try { return JsonSerializer.Deserialize<T>(clear); }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
    }

    private void Change(Func<StateData, StateData> change)
    {
        lock (gate) Commit(change(data));
    }

    private void Commit(StateData next)
    {
        var temporary = file + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, next);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, file, overwrite: true);
            Volatile.Write(ref data, next);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
