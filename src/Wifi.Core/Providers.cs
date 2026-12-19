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
        var candidates = new List<(JoinSelection Join, int? Signal)>();
        foreach (var catalog in catalogs)
        {
            if (catalog.Expires <= now || !modules.TryGetValue(catalog.Provider, out var module) ||
                (selected is { } choice && choice.Provider != catalog.Provider))
                continue;
            foreach (var store in catalog.Stores)
            {
                if (selected is { } requested && store.Id != requested.Store) continue;
                foreach (var item in visible)
                {
                    var ap = item.Identity;
                    if (ap.SsidHex != store.SsidHex || !module.SupportsSsid(ap.SsidHex) || ap.Bssid is not { } bssid)
                        continue;
                    var learnedHere = store.Bssids.Length == 0 && learned.Any(a => a.Provider == catalog.Provider &&
                        a.StoreId == store.Id && a.SsidHex == ap.SsidHex && a.Bssid == bssid);
                    var explicitlySelected = selected.HasValue && store.Bssids.Length == 0 &&
                        !catalog.Stores.Any(other => other.Bssids.Contains(bssid)) &&
                        !learned.Any(a => a.Provider == catalog.Provider && a.Bssid == bssid && a.StoreId != store.Id);
                    if (store.Bssids.Contains(bssid) || learnedHere || explicitlySelected)
                        candidates.Add((new(catalog.Provider, store.Id, ap), item.Rssi));
                }
            }
        }
        var best = candidates.Distinct().OrderByDescending(x => x.Signal).Take(2).ToArray();
        if (best.Length == 0 || (!selected.HasValue && best.Length == 2 &&
            best[0].Signal == best[1].Signal && best[0].Join != best[1].Join)) return null;
        return best[0].Join;
    }

    public static double DistanceMeters(double lat1, double lng1, double lat2, double lng2)
    {
        const double R = 6371000.0;
        var dLat = (lat2 - lat1) * Math.PI / 180.0;
        var dLng = (lng2 - lng1) * Math.PI / 180.0;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return R * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    public JoinSelection? Nearest(IReadOnlyList<VisibleAccessPoint> visible, StoreCatalog[] catalogs,
        LearnedAccessPoint[] learned, DateTimeOffset now, PositionFix fix)
    {
        if (!ValidCoordinates(fix.Lat, fix.Lng) || !(fix.AccuracyMeters is > 0 and <= 100) ||
            fix.Timestamp > now || now - fix.Timestamp > TimeSpan.FromSeconds(60)) return null;

        var nearby = (from catalog in catalogs
                      where catalog.Expires > now && modules.ContainsKey(catalog.Provider)
                      from store in catalog.Stores
                      where ValidCoordinates(store.Lat, store.Lng) &&
                          visible.Any(v => v.Identity.SsidHex == store.SsidHex)
                      let distance = DistanceMeters(fix.Lat, fix.Lng, store.Lat!.Value, store.Lng!.Value)
                      orderby distance
                      select (catalog.Provider, Store: store, Distance: distance)).Take(2).ToArray();
        if (nearby.Length == 0 || nearby[0].Distance > 150 ||
            (nearby.Length > 1 && nearby[1].Distance - nearby[0].Distance <= 2 * fix.AccuracyMeters))
            return null;
        var first = nearby[0];
        return Match(visible, catalogs, learned, now, (first.Provider, first.Store.Id));

        static bool ValidCoordinates(double? lat, double? lng) =>
            lat is >= -90 and <= 90 && lng is >= -180 and <= 180 && (lat != 0 || lng != 0);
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
