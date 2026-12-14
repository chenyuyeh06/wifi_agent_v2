using System.Security.Cryptography;
using System.Text.Json;

namespace Wifi.Core;

public sealed class LouisaProvider : IStoreProvider
{
    public string Id => "louisa";
    public string DisplayName => "Louisa Coffee";
    public bool SupportsSsid(string ssidHex) => ssidHex == WifiIdentity.EncodeSsid("LouisaCoffee");
}

public sealed class ProviderRegistry(IEnumerable<IStoreProvider> providers)
{
    private readonly IReadOnlyDictionary<string, IStoreProvider> modules = providers.ToDictionary(p => p.Id);
    public IEnumerable<IStoreProvider> Modules => modules.Values;

    public CatalogEntry VerifyCatalog(byte[] payload, byte[] signature, string publicKeyPem, DateTimeOffset now)
    {
        if (payload.Length is 0 or > 1_048_576 || signature.Length is 0 or > 1024)
            throw new ArgumentException("門市目錄大小無效。");
        using var key = ECDsa.Create();
        key.ImportFromPem(publicKeyPem);
        var parameters = key.ExportParameters(false);
        if (parameters.Curve.Oid.Value != "1.2.840.10045.3.1.7" ||
            !key.VerifyData(payload, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            throw new CryptographicException("門市目錄簽章驗證失敗。");
        var catalog = JsonSerializer.Deserialize<StoreCatalog>(payload);
        if (catalog is null || catalog.Provider is null || !modules.TryGetValue(catalog.Provider, out var module) ||
            catalog.Version < 1 || catalog.Expires <= now || catalog.Stores is null || catalog.Stores.Length > 3000)
            throw new ArgumentException("門市目錄無效、已過期或 Provider 未註冊。");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var accessPoints = new HashSet<string>(StringComparer.Ordinal);
        foreach (var store in catalog.Stores)
        {
            if (store is null || store.Id is not { Length: >= 1 and <= 60 } ||
                !store.Id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-') || !ids.Add(store.Id) ||
                store.Name is not { Length: >= 1 and <= 150 } || store.Name.Any(char.IsControl) ||
                !NetworkValidation.IsSsid(store.SsidHex) || !module.SupportsSsid(store.SsidHex) ||
                store.Bssids is null || store.Bssids.Length > 32 ||
                store.Bssids.Any(b => !NetworkValidation.IsBssid(b) || !accessPoints.Add(b)))
                throw new ArgumentException("門市識別資料無效或重複。");
        }
        return new(catalog, Convert.ToHexString(SHA256.HashData(key.ExportSubjectPublicKeyInfo())));
    }

    public JoinSelection? Match(IReadOnlyList<VisibleAccessPoint> visible, IEnumerable<StoreCatalog> catalogs,
        IReadOnlyList<LearnedAccessPoint> learned, DateTimeOffset now, (string Provider, string Store)? selected)
    {
        var candidates = new List<JoinSelection>();
        foreach (var catalog in catalogs)
        {
            if (catalog.Expires <= now || !modules.TryGetValue(catalog.Provider, out var module) ||
                (selected is { } choice && choice.Provider != catalog.Provider))
                continue;
            foreach (var store in catalog.Stores)
            {
                if (selected is { } requested && store.Id != requested.Store) continue;
                foreach (var ap in visible.Select(item => item.Identity))
                {
                    if (ap.SsidHex != store.SsidHex || !module.SupportsSsid(ap.SsidHex) || ap.Bssid is not { } bssid)
                        continue;
                    var learnedHere = store.Bssids.Length == 0 && learned.Any(a => a.Provider == catalog.Provider &&
                        a.StoreId == store.Id && a.SsidHex == ap.SsidHex && a.Bssid == bssid);
                    var explicitlySelected = selected.HasValue && store.Bssids.Length == 0 &&
                        !catalog.Stores.Any(other => other.Bssids.Contains(bssid)) &&
                        !learned.Any(a => a.Provider == catalog.Provider && a.Bssid == bssid && a.StoreId != store.Id);
                    if (store.Bssids.Contains(bssid) || learnedHere || explicitlySelected)
                        candidates.Add(new(catalog.Provider, store.Id, ap));
                }
            }
        }
        var unique = candidates.Distinct().Take(2).ToArray();
        return unique.Length == 1 ? unique[0] : (selected.HasValue && unique.Length > 0 ? unique[0] : null);
    }

    public StorePrompt? FindPromptCandidates(IReadOnlyList<VisibleAccessPoint> visible,
        IEnumerable<StoreCatalog> catalogs, DateTimeOffset now)
    {
        foreach (var catalog in catalogs)
        {
            if (catalog.Expires <= now || catalog.Stores.Length == 0 ||
                !modules.TryGetValue(catalog.Provider, out var module))
                continue;
            foreach (var ap in visible.Select(item => item.Identity))
            {
                if (ap.Bssid is null || !module.SupportsSsid(ap.SsidHex)) continue;
                return new(module.Id, module.DisplayName, ap, catalog.Stores);
            }
        }
        return null;
    }
}
