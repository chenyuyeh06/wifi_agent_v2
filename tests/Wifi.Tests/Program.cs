using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wifi.Core;
using WifiMonitor = Wifi.Core.Monitor;

var tests = new (string Name, Func<Task> Run)[]
{
    ("Profiles and persistent protected state", ProfileStorage),
    ("Signed catalog and authorized store matching", CatalogMatching),
    ("Probe distinguishes captive from an unverified outage", Connectivity),
    ("CAPPORT reports captivity even when the connectivity endpoint is allowed", CaptiveApiPriority),
    ("Loopback TLS portal authenticates and independently verifies the open network", PortalIntegration.RunAsync),
    ("Portal form and JSON submit once over the configured origin", PortalAdapters),
    ("Portal retries only the initial HTTPS GET", RetryHandshake),
    ("Existing internet prevents login and provider join", HealthyNetwork),
    ("One successful worker attempt after a notification burst", SuccessfulLogin),
    ("A successful portal response still requires external connectivity", VerifyAfterLogin),
    ("Wrong credentials stop without an automatic replay", RejectedLogin),
    ("Unreachable Wi-Fi does not submit a credential", OfflineNetwork),
    ("Changing the network cancels a pending portal job", CancelOnChange),
    ("Shutdown cancels a portal job and preserves the retry guard", CancelOnShutdown),
    ("Permission failure is reported without probing", PermissionDenied),
    ("Provider joins one authorized target and learns after verification", () => ProviderJoin(false)),
    ("Nearest store joins without a picker", () => ProviderJoin(true))
};

var failures = 0;
foreach (var test in tests)
{
    var timer = System.Diagnostics.Stopwatch.StartNew();
    try
    {
        await test.Run();
        Console.WriteLine($"PASS {test.Name} ({timer.ElapsedMilliseconds} ms)");
    }
    catch (Exception ex)
    {
        failures++;
        Console.Error.WriteLine($"FAIL {test.Name}: {ex}");
    }
}
Console.WriteLine($"{tests.Length - failures}/{tests.Length} passed");
return failures == 0 ? 0 : 1;

static PortalProfile Profile(PortalKind kind = PortalKind.Form) => new(Guid.NewGuid(), WifiIdentity.EncodeSsid("Workshop"),
    "020000000001", true, kind, "https://portal.example/login", "https://portal.example/session", "user", "pass");

static Task ProfileStorage()
{
    using var fixture = new Fixture();
    var profile = Profile();
    var secret = new PortalSecret("student-local-only", "never-in-state-files");
    fixture.Store.SaveProfile(profile, secret);
    var stateFile = Path.Combine(fixture.Directory, "state.json");
    var text = File.ReadAllText(stateFile);
    Check(!text.Contains(secret.Account) && !text.Contains(secret.Password));
    var legacy = JsonNode.Parse(text)!;
    legacy["Profiles"]![0]!.AsObject().Remove(nameof(PortalProfile.CaptiveApiUrl));
    File.WriteAllText(stateFile, legacy.ToJsonString());
    var restored = fixture.Reopen();
    Check(restored.ReadProfileSecret(profile) == secret);
    Check(restored.ReadProfiles().Single().CaptiveApiUrl is null);
    var withApi = profile with { CaptiveApiUrl = "https://status.example/captive" };
    restored.SaveProfile(withApi, null);
    Check(fixture.Reopen().ReadProfiles().Single().CaptiveApiUrl == withApi.CaptiveApiUrl);
    Throws<ArgumentException>(() => restored.SaveProfile(profile with { CaptiveApiUrl = "http://status.example/captive" }, null));
    var manual = profile with { Id = Guid.NewGuid(), Automatic = false, Bssid = null, Kind = PortalKind.Manual };
    restored.SaveProfile(manual, null);
    Check(restored.Snapshot().Profiles.Length == 2);
    Throws<ArgumentException>(() => restored.SaveProfile(profile with { Id = Guid.NewGuid() }, null));
    Throws<ArgumentException>(() => restored.SaveProfile(profile with { SubmitUrl = "https://elsewhere.example/" }, secret));
    Throws<ArgumentException>(() => restored.SaveProfile(profile with { Bssid = null }, secret));
    var changed = profile with { LoginUrl = "https://portal.example/new" };
    restored.SaveProfile(changed, null);
    Check(restored.ReadProfileSecret(changed) is null);
    restored.SaveProfile(changed, secret);
    restored.DeleteProfile(changed.Id);
    Check(fixture.Reopen().ReadProfileSecret(changed) is null);
    var now = DateTimeOffset.UtcNow;
    Check(restored.Reserve("attempt", now, TimeSpan.FromMinutes(2)));
    Check(!fixture.Reopen().Reserve("attempt", now, TimeSpan.FromMinutes(2)));
    Check(fixture.Reopen().Reserve("attempt", now.AddMinutes(3), TimeSpan.FromMinutes(2)));
    return Task.CompletedTask;
}

static Task CatalogMatching()
{
    var registry = new ProviderRegistry([new LouisaProvider()]);
    var now = DateTimeOffset.UtcNow;
    var target = Fixture.Cafe;
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var unsigned = new StoreCatalog("louisa", 1, now.AddDays(1),
        [new("lab", "Lab AP", target.SsidHex, [target.Bssid!]), new("manual", "Manual AP", target.SsidHex, [])]);
    var payload = JsonSerializer.SerializeToUtf8Bytes(unsigned);
    var signature = Sign(key, payload);
    var catalog = registry.VerifyCatalog(payload, signature, key.ExportSubjectPublicKeyInfoPem(), now);
    Throws<CryptographicException>(() => registry.VerifyCatalog(payload, signature, other.ExportSubjectPublicKeyInfoPem(), now));
    Throws<ArgumentException>(() => registry.VerifyCatalog(payload, signature, key.ExportSubjectPublicKeyInfoPem(), now.AddDays(2)));
    using var fixture = new Fixture();
    fixture.Store.InstallCatalog(catalog);
    Throws<ArgumentException>(() => fixture.Store.InstallCatalog(catalog));
    var foreign = catalog with { Catalog = catalog.Catalog with { Version = 2 }, KeyFingerprint = "other" };
    Throws<ArgumentException>(() => fixture.Store.InstallCatalog(foreign));
    Check(registry.Match([new(target)], [unsigned], [], now, null)?.StoreId == "lab");
    Check(registry.Match([new(target)], [unsigned], [], now, ("louisa", "manual")) is null);
    var unknown = target with { Bssid = "020000000099" };
    Check(registry.Match([new(unknown)], [unsigned], [], now, null) is null);
    Check(registry.Match([new(unknown)], [unsigned], [], now, ("louisa", "manual"))?.StoreId == "manual");
    var learned = new LearnedAccessPoint("louisa", "manual", unknown.SsidHex, unknown.Bssid!, now);
    Check(registry.Match([new(unknown)], [unsigned], [learned], now, null)?.StoreId == "manual");
    Check(registry.Match([new(target, -75), new(unknown, -40)], [unsigned], [learned], now, null)?.Target == unknown);
    var fix = new PositionFix(25, 121, 20, now);
    var local = unsigned with { Stores = [unsigned.Stores[1] with { Lat = 25, Lng = 121 }] };
    JoinSelection? Pick(PositionFix position) => registry.Nearest([new(unknown)], [local], [], now, position);
    Check(Pick(fix)?.StoreId == "manual");
    Check(Pick(fix with { Timestamp = now.AddMinutes(-2) }) is null);
    Check(Pick(fix with { AccuracyMeters = 101 }) is null);
    Check(Pick(fix with { Lat = 25.01 }) is null);
    local = local with { Stores = [local.Stores[0], local.Stores[0] with { Id = "second", Lat = 25.0001 }] };
    Check(Pick(fix) is null);
    Check(registry.Match([new(target), new(unknown)], [unsigned], [learned], now, null) is null);
    return Task.CompletedTask;
}

static async Task Connectivity()
{
    var probe = ConnectivityProbe.Default();
    using var online = Client(_ => Response(HttpStatusCode.NoContent));
    Check(await probe.CheckAsync(online, default) == InternetState.Online);
    using var captive = Client(req => req.RequestUri!.Scheme == "https" ? Response(HttpStatusCode.Forbidden) :
        new(HttpStatusCode.Found) { Headers = { Location = new Uri("http://untrusted.example/") } });
    Check(await probe.CheckAsync(captive, default) == InternetState.Captive);
    using var offline = Client(_ => throw new HttpRequestException("Offline"));
    Check(await probe.CheckAsync(offline, default) == InternetState.Unverified);
    using var sentinel = Client(req => req.RequestUri!.Scheme == "https" ? Response(HttpStatusCode.Forbidden) :
        new(HttpStatusCode.OK) { Content = new StringContent("Microsoft Connect Test", Encoding.UTF8, "text/html") });
    Check(await probe.CheckAsync(sentinel, default) == InternetState.Unverified);
}

static async Task CaptiveApiPriority()
{
    var target = new Uri("https://capport.example/state");
    var probe = ConnectivityProbe.Default();
    var outbound = new List<Uri>();
    using var client = Client(request =>
    {
        var uri = request.RequestUri!;
        outbound.Add(uri);
        Check(request.Method == HttpMethod.Get && request.Content is null && !request.Headers.Contains("Authorization"));
        if (uri != target) return Response(HttpStatusCode.NoContent);
        Check(request.Headers.Accept.Any(value => value.MediaType == "application/captive+json"));
        return new(HttpStatusCode.OK)
        {
            Content = new StringContent("""{"captive":true,"user-portal-url":"https://untrusted.example/"}""",
                Encoding.UTF8, "application/captive+json")
        };
    });
    Check(await probe.CheckAsync(client, default, target) == InternetState.Captive);
    Check(outbound.SequenceEqual([target]));

    foreach (var invalid in new[] { """{"captive":"true"}""", "{", new string(' ', 8193) })
    {
        using var fallback = Client(req => req.RequestUri == target
            ? new(HttpStatusCode.OK) { Content = new StringContent(invalid, Encoding.UTF8, "application/captive+json") }
            : Response(HttpStatusCode.NoContent));
        Check(await probe.CheckAsync(fallback, default, target) == InternetState.Online);
    }

    using var disconnected = Client(req =>
    {
        Check(req.RequestUri!.Scheme == "https");
        if (req.RequestUri != target) throw new HttpRequestException("No uplink");
        return new(HttpStatusCode.OK) { Content = new StringContent("""{"captive":false}""",
            Encoding.UTF8, "application/captive+json") };
    });
    Check(await probe.CheckAsync(disconnected, default, target) == InternetState.Unverified);
}

static async Task PortalAdapters()
{
    foreach (var kind in new[] { PortalKind.Form, PortalKind.Json })
    {
        var posts = 0;
        using var client = new HttpClient(new Handler(async (req, ct) =>
        {
            Check(req.RequestUri!.Host == "portal.example");
            if (req.Method == HttpMethod.Get) return Response(HttpStatusCode.OK);
            posts++;
            var body = await req.Content!.ReadAsStringAsync(ct);
            if (kind == PortalKind.Json)
            {
                var fields = JsonSerializer.Deserialize<Dictionary<string, string>>(body)!;
                Check(fields["user"] == "example-user" && fields["pass"] == "spaces & plus+");
            }
            else Check(body == "user=example-user&pass=spaces+%26+plus%2B");
            return new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://untrusted.example/") } };
        }));
        Check(await new HttpPortalAdapter(kind).AuthenticateAsync(client, Profile(kind),
            new("example-user", "spaces & plus+"), default) == ResultCode.ManualRequired);
        Check(posts == 1);
    }
}

static async Task RetryHandshake()
{
    var delays = new List<TimeSpan>();
    var hits = 0;
    using var client = Client(req =>
    {
        hits++;
        if (hits <= 2) { Check(req.Method == HttpMethod.Get); return Response(HttpStatusCode.ServiceUnavailable); }
        if (hits == 3) { Check(req.Method == HttpMethod.Get); return Response(HttpStatusCode.OK); }
        Check(req.Method == HttpMethod.Post);
        return Response(HttpStatusCode.Unauthorized);
    });
    var adapter = new HttpPortalAdapter(PortalKind.Form, (duration, _) =>
    {
        delays.Add(duration);
        return Task.CompletedTask;
    });
    Check(await adapter.AuthenticateAsync(client, Profile(), new("user", "password"), default) == ResultCode.PortalRejected);
    Check(hits == 4 && delays.SequenceEqual(new[] { TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(1) }));
}

static async Task HealthyNetwork()
{
    using var fixture = new Fixture();
    var profile = fixture.Configure();
    fixture.Wifi.State = new(LinkState.Connected, Fixture.Workshop);
    fixture.Probe.State = InternetState.Online;
    await using var monitor = fixture.Start();
    await Eventually(() => monitor.Current.Stage == Stage.Online);
    monitor.Retry(profile.Id);
    monitor.Join("louisa", "lab");
    await Eventually(() => fixture.Probe.Calls >= 2 && monitor.Current.Stage == Stage.Online);
    Check(fixture.Adapter.Calls == 0 && fixture.Wifi.Joins == 0 && fixture.Wifi.CachedReads == 0);
    fixture.Wifi.Change(new(LinkState.Disconnected, OtherInternet: true));
    await Eventually(() => monitor.Current is { Stage: Stage.Online, Network: null });
    Check(fixture.Wifi.Joins == 0 && fixture.Wifi.CachedReads == 0);
}

static async Task SuccessfulLogin()
{
    using var fixture = new Fixture();
    fixture.Configure();
    fixture.Wifi.State = new(LinkState.Connected, Fixture.Workshop);
    fixture.Adapter.Execute = _ => { fixture.Probe.State = InternetState.Online; return Task.FromResult(ResultCode.None); };
    await using var monitor = fixture.Start();
    Parallel.For(0, 200, _ => fixture.Wifi.Ping());
    await Eventually(() => fixture.Store.Snapshot().History.Length == 1 && monitor.Current.Stage == Stage.Online);
    Check(fixture.Store.Snapshot().History[0].Result == ResultCode.Verified);
    Check(fixture.Adapter.Calls == 1 && fixture.Wifi.Joins == 0);
}

static async Task RejectedLogin()
{
    using var fixture = new Fixture();
    var profile = fixture.Configure();
    fixture.Wifi.State = new(LinkState.Connected, Fixture.Workshop);
    fixture.Adapter.Execute = _ => Task.FromResult(ResultCode.PortalRejected);
    await using var monitor = fixture.Start();
    await Eventually(() => monitor.Current.Result == ResultCode.PortalRejected);
    fixture.Wifi.Ping();
    await Eventually(() => fixture.Probe.Calls >= 2 && monitor.Current.Stage == Stage.ActionRequired);
    Check(fixture.Adapter.Calls == 1);
    monitor.Retry(profile.Id);
    await Eventually(() => monitor.Current.Result == ResultCode.Cooldown);
    Check(fixture.Adapter.Calls == 1 && fixture.Store.Snapshot().History.Length == 1);
}

static async Task VerifyAfterLogin()
{
    using var fixture = new Fixture();
    fixture.Configure();
    fixture.Wifi.State = new(LinkState.Connected, Fixture.Workshop);
    await using var monitor = fixture.Start();
    await Eventually(() => monitor.Current is { Stage: Stage.ActionRequired, Result: ResultCode.Unverified });
    Check(fixture.Probe.Calls == 4 && fixture.Adapter.Calls == 1);
    Check(fixture.Store.Snapshot().History.Single().Result == ResultCode.Unverified);
}

static async Task OfflineNetwork()
{
    using var fixture = new Fixture();
    fixture.Configure();
    fixture.Wifi.State = new(LinkState.Connected, Fixture.Workshop);
    fixture.Probe.State = InternetState.Unverified;
    await using var monitor = fixture.Start();
    await Eventually(() => monitor.Current.Result == ResultCode.Unverified);
    Check(fixture.Adapter.Calls == 0);
}

static async Task CancelOnChange()
{
    using var fixture = new Fixture();
    fixture.Configure();
    fixture.Wifi.State = new(LinkState.Connected, Fixture.Workshop);
    var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    fixture.Adapter.Execute = async ct =>
    {
        try { await Task.Delay(Timeout.InfiniteTimeSpan, ct); }
        catch (OperationCanceledException) { cancelled.TrySetResult(); throw; }
        return ResultCode.None;
    };
    await using var monitor = fixture.Start();
    await Eventually(() => fixture.Adapter.Calls == 1);
    fixture.Wifi.Change(new(LinkState.Connected, Fixture.Workshop with { Bssid = "020000000014" }));
    await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(3));
    await Eventually(() => monitor.Current.Network?.Bssid == "020000000014");
    Check(fixture.Store.Snapshot().History.Length == 0);
}

static async Task PermissionDenied()
{
    using var fixture = new Fixture();
    fixture.Wifi.State = new(LinkState.Unavailable);
    await using var monitor = fixture.Start();
    await Eventually(() => monitor.Current.Result == ResultCode.PermissionOrService);
    Check(fixture.Probe.Calls == 0 && fixture.Wifi.CachedReads == 0);
}

static async Task CancelOnShutdown()
{
    using var fixture = new Fixture();
    var profile = fixture.Configure();
    fixture.Wifi.State = new(LinkState.Connected, Fixture.Workshop);
    fixture.Adapter.Execute = async ct =>
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        return ResultCode.None;
    };
    var monitor = fixture.Start();
    try { await Eventually(() => fixture.Adapter.Calls == 1); }
    finally { await monitor.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(3)); }
    var reopened = fixture.Reopen();
    Check(reopened.ReadHistory().Length == 0);
    Check(!reopened.Reserve($"portal/{profile.Id:N}", DateTimeOffset.UtcNow, TimeSpan.FromMinutes(2)));
}

static async Task ProviderJoin(bool locate)
{
    using var fixture = new Fixture();
    fixture.Configure();
    var payload = JsonSerializer.SerializeToUtf8Bytes(new StoreCatalog("louisa", 1, DateTimeOffset.UtcNow.AddDays(1),
        [new("lab", "Authorized AP", Fixture.Cafe.SsidHex, locate ? [] : [Fixture.Cafe.Bssid!], 25, 121)]));
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    fixture.Store.InstallCatalog(fixture.Providers.VerifyCatalog(payload, Sign(key, payload),
        key.ExportSubjectPublicKeyInfoPem(), DateTimeOffset.UtcNow));
    fixture.Store.SaveStoreKey("louisa", "lab", "lab-passphrase");
    fixture.Wifi.Visible = [new(Fixture.Cafe)];
    if (locate) fixture.Wifi.Position = new(25, 121, 15, DateTimeOffset.UtcNow);
    fixture.Probe.State = InternetState.Online;
    await using var monitor = fixture.Start();
    await Eventually(() => fixture.Store.Snapshot().Learned.Length == 1 && monitor.Current.Stage == Stage.Online);
    Check(fixture.Wifi.Joins == 1 && fixture.Adapter.Calls == 0);
    var data = fixture.Store.Snapshot();
    Check(data.Learned[0].Bssid == Fixture.Cafe.Bssid && data.History[0].Result == ResultCode.Verified);
}

static byte[] Sign(ECDsa key, byte[] data) =>
    key.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);

static HttpResponseMessage Response(HttpStatusCode code) => new(code);
static HttpClient Client(Func<HttpRequestMessage, HttpResponseMessage> response) =>
    new(new Handler((request, _) => Task.FromResult(response(request))));

static void Check(bool condition)
{
    if (!condition) throw new InvalidOperationException("Assertion failed.");
}

static void Throws<T>(Action action) where T : Exception
{
    try { action(); }
    catch (T) { return; }
    throw new InvalidOperationException($"Expected {typeof(T).Name}.");
}

static async Task Eventually(Func<bool> condition)
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    while (!condition()) await Task.Delay(15, deadline.Token);
}

sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        send(request, cancellationToken);
}

sealed class Fixture : IDisposable
{
    public static readonly WifiIdentity Workshop = new(WifiIdentity.EncodeSsid("Workshop"), "020000000001", "test-adapter");
    public static readonly WifiIdentity Cafe = new(WifiIdentity.EncodeSsid("LouisaCoffee"), "020000000042", "test-adapter");
    public string Directory { get; } = Path.Combine(Path.GetTempPath(), "intelligent-wifi-tests-" + Guid.NewGuid().ToString("N"));
    private readonly TestProtector protector = new();
    public StateStore Store { get; }
    public FakeWifi Wifi { get; } = new();
    public FakeProbe Probe { get; } = new();
    public FakeAdapter Adapter { get; } = new();
    public ProviderRegistry Providers { get; } = new([new LouisaProvider()]);

    public Fixture() => Store = Reopen();
    public StateStore Reopen() => new(Directory, protector);

    public PortalProfile Configure()
    {
        Store.SetSettings(new(Automatic: true, Providers: true));
        var profile = new PortalProfile(Guid.NewGuid(), Workshop.SsidHex, Workshop.Bssid, true, PortalKind.Form,
            "https://portal.example/login", "https://portal.example/session", "user", "pass");
        Store.SaveProfile(profile, new("user", "password"));
        return profile;
    }

    public WifiMonitor Start() => new(Wifi, Store, Probe, Providers, [Adapter], debounce: TimeSpan.FromMilliseconds(20));
    public void Dispose()
    {
        File.Delete(Path.Combine(Directory, "state.json"));
        File.Delete(Path.Combine(Directory, "state.json.tmp"));
        System.IO.Directory.Delete(Directory);
    }
}

sealed class FakeWifi : IWifiPlatform, IPositionSource
{
    public PositionFix? Position;
    public Task<PositionFix?> LocateAsync(CancellationToken ct) => Task.FromResult(Position);
    public volatile WifiSnapshot State = new(LinkState.Disconnected);
    public VisibleAccessPoint[] Visible { get; set; } = [];
    public Func<bool, HttpClient>? ClientFactory { get; init; }
    public int Joins, CachedReads;
    public event Action? Changed;
    public void Ping() => Changed?.Invoke();
    public void Change(WifiSnapshot state) { State = state; Ping(); }
    public ValueTask<WifiSnapshot> ReadAsync(CancellationToken ct) => ValueTask.FromResult(State);
    public ValueTask<IReadOnlyList<VisibleAccessPoint>> CachedAccessPointsAsync(CancellationToken ct)
    {
        Interlocked.Increment(ref CachedReads);
        return ValueTask.FromResult<IReadOnlyList<VisibleAccessPoint>>(Visible);
    }
    public ValueTask<bool> JoinAsync(WifiIdentity target, string passphrase, CancellationToken ct)
    {
        Interlocked.Increment(ref Joins);
        if (passphrase != "lab-passphrase") return ValueTask.FromResult(false);
        Change(new(LinkState.Connected, target));
        return ValueTask.FromResult(true);
    }
    public HttpClient OpenHttp(WifiIdentity network, bool cookies) => ClientFactory?.Invoke(cookies) ?? new();
    public void Dispose() { }
}

sealed class FakeProbe : IConnectivityProbe
{
    public volatile InternetState State = InternetState.Captive;
    public int Calls;
    public Task<InternetState> CheckAsync(HttpClient client, CancellationToken ct, Uri? captiveApi = null)
    {
        Interlocked.Increment(ref Calls);
        return Task.FromResult(State);
    }
}

sealed class FakeAdapter : IPortalAdapter
{
    public PortalKind Kind => PortalKind.Form;
    public int Calls;
    public Func<CancellationToken, Task<ResultCode>> Execute { get; set; } = _ => Task.FromResult(ResultCode.None);
    public Task<ResultCode> AuthenticateAsync(HttpClient client, PortalProfile profile, PortalSecret secret, CancellationToken ct)
    {
        Interlocked.Increment(ref Calls);
        return Execute(ct);
    }
}

sealed class TestProtector : ISecretProtector
{
    private readonly byte[] key = RandomNumberGenerator.GetBytes(32);

    public byte[] Protect(byte[] clear, string purpose)
    {
        using var aes = new AesGcm(key, 16);
        var nonce = RandomNumberGenerator.GetBytes(12);
        var encrypted = new byte[clear.Length];
        var tag = new byte[16];
        aes.Encrypt(nonce, clear, encrypted, tag, Encoding.UTF8.GetBytes(purpose));
        return [.. nonce, .. tag, .. encrypted];
    }

    public byte[] Unprotect(byte[] encrypted, string purpose)
    {
        using var aes = new AesGcm(key, 16);
        var clear = new byte[encrypted.Length - 28];
        aes.Decrypt(encrypted.AsSpan(0, 12), encrypted.AsSpan(28), encrypted.AsSpan(12, 16), clear,
            Encoding.UTF8.GetBytes(purpose));
        return clear;
    }
}
