using System.Text;

namespace Wifi.Core;

public enum LinkState { Disconnected, Connected, Unavailable, Ambiguous }
public enum InternetState { Unknown, Online, Captive, Unverified }
public enum PortalKind { Manual, Form, Json }
public enum Stage { Waiting, Checking, Idle, Authenticating, Joining, Verifying, Online, ActionRequired, Failed, Paused }
public enum ResultCode
{
    None, Verified, LinkedOnly, ManualRequired, MissingSecret, PermissionOrService,
    PortalRejected, PortalUnavailable, Unverified, TimedOut, JoinFailed, UnknownNetwork, PlatformError, Cooldown
}

public sealed record WifiIdentity(string SsidHex, string? Bssid, string InterfaceId)
{
    public string Name => new(Encoding.UTF8.GetString(Convert.FromHexString(SsidHex))
        .Select(c => char.IsControl(c) ? '\uFFFD' : c).ToArray());
    public static string EncodeSsid(string name)
    {
        var bytes = new UTF8Encoding(false, true).GetBytes(name);
        if (bytes.Length is < 1 or > 32 || name.Any(char.IsControl))
            throw new ArgumentException("SSID 必須介於 1 至 32 個 UTF-8 位元組且不可包含控制字元。");
        return Convert.ToHexString(bytes);
    }
}

public sealed record WifiSnapshot(LinkState State, WifiIdentity? Identity = null, bool OtherInternet = false);
public sealed record VisibleAccessPoint(WifiIdentity Identity, int? Rssi = null);
public sealed record PositionFix(double Lat, double Lng, double AccuracyMeters, DateTimeOffset Timestamp);
public interface IPositionSource
{
    Task<PositionFix?> LocateAsync(CancellationToken ct);
}
public sealed record PortalProfile(Guid Id, string SsidHex, string? Bssid, bool Automatic, PortalKind Kind,
    string? LoginUrl, string? SubmitUrl, string AccountField, string PasswordField, string? CaptiveApiUrl = null);
public sealed record Settings(bool Automatic = false, bool Notifications = true, bool Providers = false);
public sealed record Status(WifiIdentity? Network, InternetState Internet, Stage Stage, ResultCode Result,
    DateTimeOffset ChangedAt);
public sealed record HistoryEntry(DateTimeOffset Time, string Ssid, string Method, ResultCode Result, int ElapsedMs);
public sealed record LearnedAccessPoint(string Provider, string StoreId, string SsidHex, string Bssid, DateTimeOffset At);
public sealed record PortalSecret(string Account, string Password);
public sealed record Store(string Id, string Name, string SsidHex, string[] Bssids, double? Lat = null, double? Lng = null);
public sealed record StoreCatalog(string Provider, long Version, DateTimeOffset Expires, Store[] Stores);
public sealed record JoinSelection(string Provider, string StoreId, WifiIdentity Target);
public sealed record StorePrompt(string Provider, string DisplayName, WifiIdentity Target, Store[] Candidates);

public interface IWifiPlatform : IDisposable
{
    event Action? Changed;
    ValueTask<WifiSnapshot> ReadAsync(CancellationToken ct);
    ValueTask<IReadOnlyList<VisibleAccessPoint>> CachedAccessPointsAsync(CancellationToken ct);
    ValueTask<bool> JoinAsync(WifiIdentity target, string passphrase, CancellationToken ct);
    HttpClient OpenHttp(WifiIdentity network, bool cookies);
}

public interface ISecretProtector
{
    byte[] Protect(byte[] clear, string purpose);
    byte[] Unprotect(byte[] encrypted, string purpose);
}

public interface IPortalAdapter
{
    PortalKind Kind { get; }
    Task<ResultCode> AuthenticateAsync(HttpClient client, PortalProfile profile, PortalSecret secret, CancellationToken ct);
}

public interface IConnectivityProbe
{
    Task<InternetState> CheckAsync(HttpClient client, CancellationToken ct, Uri? captiveApi = null);
}

public interface IStoreProvider
{
    string Id { get; }
    string DisplayName { get; }
    bool SupportsSsid(string ssidHex);
}

public static class NetworkValidation
{
    public static bool IsSsid(string? hex) =>
        hex is { Length: >= 2 and <= 64 } && hex.Length % 2 == 0 &&
        hex.All(c => char.IsAsciiHexDigitUpper(c));

    public static bool IsBssid(string? hex) =>
        hex is { Length: 12 } && hex.All(c => char.IsAsciiHexDigitUpper(c)) &&
        hex is not "000000000000" and not "FFFFFFFFFFFF" &&
        (Convert.FromHexString(hex)[0] & 1) == 0;

    public static string? NormalizeBssid(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var bssid = value.Trim().Replace(":", "").Replace("-", "").ToUpperInvariant();
        if (!IsBssid(bssid)) throw new ArgumentException("BSSID 必須是有效的單播 MAC 位址。");
        return bssid;
    }

    public static Uri Https(string? value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0)
            throw new ArgumentException("請提供有效的 HTTPS 網址。");
        return uri;
    }

    public static bool SameOrigin(Uri a, Uri b) =>
        a.Scheme == b.Scheme && a.IdnHost == b.IdnHost && a.Port == b.Port;

    public static bool IsWpa2Passphrase(string value) =>
        value.Length is >= 8 and <= 63 && value.All(c => c is >= ' ' and <= '~');

    public static void Validate(PortalProfile profile)
    {
        if (profile.Id == Guid.Empty || !IsSsid(profile.SsidHex) ||
            (profile.Bssid is not null && !IsBssid(profile.Bssid)) || !Enum.IsDefined(profile.Kind))
            throw new ArgumentException("網路設定無效。");
        if (profile.CaptiveApiUrl is not null) Https(profile.CaptiveApiUrl);
        if (profile.Kind == PortalKind.Manual)
        {
            if (profile.Automatic) throw new ArgumentException("互動式登入需要使用者操作。");
            if (profile.LoginUrl is not null) Https(profile.LoginUrl);
            return;
        }
        if (profile.Automatic && profile.Bssid is null)
            throw new ArgumentException("啟用自動登入前請綁定目前路由器的 BSSID。");
        var login = Https(profile.LoginUrl);
        var submit = Https(profile.SubmitUrl);
        if (!SameOrigin(login, submit)) throw new ArgumentException("登入與提交網址必須使用相同 HTTPS 來源。");
        if (!ValidField(profile.AccountField) || !ValidField(profile.PasswordField) ||
            profile.AccountField == profile.PasswordField)
            throw new ArgumentException("帳號與密碼欄位必須為不同的有效欄位名稱。");
    }

    private static bool ValidField(string name) => name is { Length: >= 1 and <= 80 } &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or '[' or ']');
}
