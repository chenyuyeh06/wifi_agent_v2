using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading.Channels;

namespace Wifi.Core;

public sealed class Monitor : IAsyncDisposable
{
    private readonly IWifiPlatform platform;
    private readonly StateStore store;
    private readonly IConnectivityProbe probe;
    private readonly ProviderRegistry providers;
    private readonly Dictionary<PortalKind, IPortalAdapter> adapters;
    private readonly TimeProvider clock;
    private readonly TimeSpan debounce;
    private readonly Timer? fallback;
    private readonly Timer? warmup;
    private int warmupChecks;
    private readonly object gate = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly Channel<bool> signals = Channel.CreateBounded<bool>(1);
    private readonly Task worker;
    private CancellationTokenSource? active;
    private Request? pending;
    private WifiIdentity? observed;
    private LinkState? observedState;
    private Guid? triedPortal;
    private bool triedProvider;
    private string? promptedBssid;
    private Status status;
    private sealed record Request(Guid? Profile = null, (string Provider, string Store)? Store = null);

    public event Action<Status>? Updated;
    public event Action<StorePrompt>? StoreSelectionRequired;
    public Status Current => Volatile.Read(ref status);

    public Monitor(IWifiPlatform platform, StateStore store, IConnectivityProbe probe, ProviderRegistry providers,
        IEnumerable<IPortalAdapter> portalAdapters, TimeProvider? clock = null, TimeSpan? debounce = null,
        TimeSpan? fallbackInterval = null, bool startImmediately = true)
    {
        this.platform = platform;
        this.store = store;
        this.probe = probe;
        this.providers = providers;
        this.clock = clock ?? TimeProvider.System;
        this.debounce = debounce ?? TimeSpan.FromMilliseconds(650);
        adapters = portalAdapters.ToDictionary(a => a.Kind);
        status = new(null, InternetState.Unknown, Stage.Waiting, ResultCode.None, this.clock.GetUtcNow());
        worker = Task.Run(RunAsync);
        if (fallbackInterval is { } period)
        {
            fallback = new Timer(_ => { if (store.ReadSettings().Automatic) Signal(); }, null, period, period);
            warmup = new Timer(CheckStartup, null, Timeout.Infinite, Timeout.Infinite);
        }
        if (startImmediately) Start();
    }

    public void Start()
    {
        platform.Changed -= Signal;
        platform.Changed += Signal;
        warmup?.Change(2000, 2000);
        Signal();
    }

    private void CheckStartup(object? state)
    {
        // WLAN AutoConfig and the BSS cache may become available without a notification.
        if (Interlocked.Increment(ref warmupChecks) >= 5)
            warmup?.Change(Timeout.Infinite, Timeout.Infinite);
        if (store.ReadSettings().Automatic && Current.Result is ResultCode.PermissionOrService or ResultCode.UnknownNetwork)
            Signal();
    }

    public void Signal() => signals.Writer.TryWrite(true);
    public void Retry(Guid profile) => Queue(new(Profile: profile));
    public void Join(string provider, string storeId) => Queue(new(Store: (provider, storeId)));
    public void Reconfigure() => Queue(new());

    private void Queue(Request request)
    {
        lock (gate)
        {
            pending = request;
            active?.Cancel();
        }
        Signal();
    }

    private async Task RunAsync()
    {
        try
        {
            var first = true;
            while (await signals.Reader.WaitToReadAsync(shutdown.Token))
            {
                signals.Reader.TryRead(out _);
                if (!first) await Task.Delay(debounce, clock, shutdown.Token);
                first = false;
                using var operation = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                Request? request;
                lock (gate)
                {
                    request = pending;
                    pending = null;
                    active = operation;
                }
                try { await EvaluateAsync(request, operation.Token); }
                catch (OperationCanceledException) when (operation.IsCancellationRequested) { }
                catch (OperationCanceledException) { Publish(observed, InternetState.Unknown, Stage.Failed, ResultCode.TimedOut); }
                catch (UnauthorizedAccessException)
                { Publish(null, InternetState.Unknown, Stage.ActionRequired, ResultCode.PermissionOrService); }
                catch (Exception ex) when (ex is IOException or HttpRequestException or CryptographicException or
                    InvalidOperationException or System.ComponentModel.Win32Exception)
                { Publish(observed, InternetState.Unknown, Stage.Failed, ResultCode.PlatformError); }
                finally { lock (gate) active = null; }
            }
        }
        catch (OperationCanceledException) when (shutdown.IsCancellationRequested) { }
    }

    private async Task EvaluateAsync(Request? request, CancellationToken ct)
    {
        var snapshot = await platform.ReadAsync(ct);
        var network = snapshot.Identity;
        if (snapshot.State != observedState || network != observed || request is { Profile: null, Store: null })
        {
            observed = network;
            observedState = snapshot.State;
            triedPortal = null;
            triedProvider = false;
            promptedBssid = null;
        }

        var settings = store.ReadSettings();
        if (snapshot.State is LinkState.Unavailable or LinkState.Ambiguous)
        {
            Publish(null, InternetState.Unknown, Stage.ActionRequired, ResultCode.PermissionOrService);
            return;
        }
        if (snapshot.State == LinkState.Disconnected || network is null)
        {
            if (snapshot.OtherInternet)
                Publish(null, InternetState.Online, Stage.Online);
            else if (settings.Providers && ((settings.Automatic && !triedProvider) || request?.Store is not null))
            {
                var preferences = store.Snapshot();
                await TryJoinAsync(preferences.Catalogs, preferences.Learned, request?.Store, ct);
            }
            else
                Publish(null, InternetState.Unknown, settings.Automatic ? Stage.Waiting : Stage.Paused);
            return;
        }

        var matchingProfiles = store.ReadProfiles().Where(p => p.SsidHex == network.SsidHex &&
            (p.Bssid is null || p.Bssid == network.Bssid));
        var profile = request?.Profile is { } selected
            ? matchingProfiles.SingleOrDefault(p => p.Id == selected)
            : matchingProfiles.OrderByDescending(p => p.Bssid is not null).FirstOrDefault();
        var captiveApi = profile?.CaptiveApiUrl is { } endpoint ? NetworkValidation.Https(endpoint) : null;
        Publish(network, InternetState.Unknown, Stage.Checking);
        using var client = platform.OpenHttp(network, cookies: false);
        var internet = await probe.CheckAsync(client, ct, captiveApi);
        if ((await platform.ReadAsync(ct)).Identity != network) { Signal(); return; }
        if (internet == InternetState.Online)
        {
            triedPortal = null;
            Publish(network, internet, Stage.Online);
            return;
        }
        if (internet != InternetState.Captive || profile is null || profile.Kind == PortalKind.Manual)
        {
            Publish(network, internet, Stage.ActionRequired, internet == InternetState.Captive ?
                ResultCode.ManualRequired : ResultCode.Unverified);
            return;
        }
        if (request?.Profile is null && (!settings.Automatic || !profile.Automatic || triedPortal == profile.Id))
        {
            var previous = triedPortal == profile.Id ? LastResult(network) : ResultCode.ManualRequired;
            Publish(network, internet, Stage.ActionRequired, previous);
            return;
        }
        triedPortal = profile.Id;
        await AuthenticateAsync(network, profile, captiveApi, ct);
    }

    private ResultCode LastResult(WifiIdentity network) =>
        store.ReadHistory().FirstOrDefault(item => item.Ssid == network.Name && item.Method.StartsWith("Portal/"))?.Result
        ?? ResultCode.ManualRequired;

    private async Task AuthenticateAsync(WifiIdentity network, PortalProfile profile, Uri? captiveApi, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        var secret = store.ReadProfileSecret(profile);
        if (secret is null)
        {
            Finish(network, "Portal/" + profile.Kind, ResultCode.MissingSecret, watch);
            return;
        }
        if (!adapters.TryGetValue(profile.Kind, out var adapter))
        {
            Finish(network, "Portal/" + profile.Kind, ResultCode.ManualRequired, watch);
            return;
        }
        if (!store.Reserve($"portal/{profile.Id:N}", clock.GetUtcNow(), TimeSpan.FromMinutes(2)))
        {
            Publish(network, InternetState.Captive, Stage.ActionRequired, ResultCode.Cooldown);
            return;
        }
        using var job = CancellationTokenSource.CreateLinkedTokenSource(ct);
        job.CancelAfter(TimeSpan.FromSeconds(35));
        var changes = Channel.CreateBounded<bool>(1);
        void OnLinkChanged() => changes.Writer.TryWrite(true);
        platform.Changed += OnLinkChanged;
        var watcher = WatchLinkAsync(network, changes.Reader, job);
        ResultCode result;
        try
        {
            if ((await platform.ReadAsync(job.Token)).Identity != network) { Signal(); return; }
            Publish(network, InternetState.Captive, Stage.Authenticating);
            using var client = platform.OpenHttp(network, cookies: true);
            result = await adapter.AuthenticateAsync(client, profile, secret, job.Token);
            if (result == ResultCode.None) result = await VerifyAsync(network, job.Token, captiveApi);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            if ((await platform.ReadAsync(ct)).Identity != network) { Signal(); return; }
            result = ResultCode.TimedOut;
        }
        catch (HttpRequestException) { result = ResultCode.PortalUnavailable; }
        finally
        {
            platform.Changed -= OnLinkChanged;
            await job.CancelAsync();
            await watcher;
        }
        ct.ThrowIfCancellationRequested();
        if ((await platform.ReadAsync(ct)).Identity != network) { Signal(); return; }
        Finish(network, "Portal/" + profile.Kind, result, watch);
    }

    private async Task WatchLinkAsync(WifiIdentity expected, ChannelReader<bool> updates, CancellationTokenSource job)
    {
        try
        {
            await foreach (var _ in updates.ReadAllAsync(job.Token))
            {
                if ((await platform.ReadAsync(job.Token)).Identity == expected) continue;
                await job.CancelAsync();
                return;
            }
        }
        catch (OperationCanceledException) when (job.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or
            System.ComponentModel.Win32Exception) { await job.CancelAsync(); }
    }

    private async Task TryJoinAsync(StoreCatalog[] catalogs, LearnedAccessPoint[] learned,
        (string Provider, string Store)? requested, CancellationToken ct)
    {
        if (catalogs.Length == 0 && requested is null)
        {
            Publish(null, InternetState.Unknown, Stage.Waiting, ResultCode.UnknownNetwork);
            return;
        }
        var visible = await platform.CachedAccessPointsAsync(ct);
        var match = providers.Match(visible, catalogs, learned, clock.GetUtcNow(), requested);
        if (match is null && requested is null && platform is IPositionSource source &&
            catalogs.Any(c => c.Expires > clock.GetUtcNow() && c.Stores.Any(s =>
                s.Lat.HasValue && s.Lng.HasValue && s.Bssids.Length == 0 &&
                visible.Any(v => v.Identity.SsidHex == s.SsidHex))) &&
            await source.LocateAsync(ct) is { } fix)
            match = providers.Nearest(visible, catalogs, learned, clock.GetUtcNow(), fix);
        if (match is null)
        {
            if (requested is null)
            {
                var prompt = providers.FindPromptCandidates(visible, catalogs, clock.GetUtcNow());
                if (prompt is not null && prompt.Target.Bssid != promptedBssid)
                {
                    promptedBssid = prompt.Target.Bssid;
                    StoreSelectionRequired?.Invoke(prompt);
                }
            }
            Publish(null, InternetState.Unknown, Stage.Waiting, ResultCode.UnknownNetwork);
            return;
        }
        triedProvider = true;
        var timer = Stopwatch.StartNew();
        var passphrase = store.ReadStoreKey(match.Provider, match.StoreId);
        if (passphrase is null)
        {
            Publish(null, InternetState.Unknown, Stage.ActionRequired, ResultCode.MissingSecret);
            return;
        }
        if (!store.Reserve("provider/join", clock.GetUtcNow(), TimeSpan.FromMinutes(2)))
        {
            Publish(null, InternetState.Unknown, Stage.ActionRequired, ResultCode.Cooldown);
            return;
        }
        using var job = CancellationTokenSource.CreateLinkedTokenSource(ct);
        job.CancelAfter(TimeSpan.FromSeconds(45));
        ResultCode result;
        try
        {
            Publish(null, InternetState.Unknown, Stage.Joining);
            result = await platform.JoinAsync(match.Target, passphrase, job.Token)
                ? await VerifyAsync(match.Target, job.Token) : ResultCode.JoinFailed;
            if (result == ResultCode.Unverified && (await platform.ReadAsync(job.Token)).Identity == match.Target)
                result = ResultCode.LinkedOnly;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { result = ResultCode.TimedOut; }
        ct.ThrowIfCancellationRequested();
        var learnedItem = result == ResultCode.Verified && match.Target.Bssid is { } bssid
            ? new LearnedAccessPoint(match.Provider, match.StoreId, match.Target.SsidHex, bssid, clock.GetUtcNow()) : null;
        if (result is ResultCode.Verified or ResultCode.LinkedOnly)
        {
            observed = match.Target;
            observedState = LinkState.Connected;
        }
        Finish(match.Target, "Provider/" + match.Provider, result, timer, learnedItem);
    }

    private async Task<ResultCode> VerifyAsync(WifiIdentity expected, CancellationToken ct, Uri? captiveApi = null)
    {
        Publish(expected, InternetState.Unknown, Stage.Verifying);
        using var verification = platform.OpenHttp(expected, cookies: false);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(1 << (attempt - 1)), clock, ct);
            if ((await platform.ReadAsync(ct)).Identity != expected) { Signal(); break; }
            if (await probe.CheckAsync(verification, ct, captiveApi) == InternetState.Online &&
                (await platform.ReadAsync(ct)).Identity == expected) return ResultCode.Verified;
        }
        return ResultCode.Unverified;
    }

    private void Finish(WifiIdentity network, string method, ResultCode result, Stopwatch stopwatch,
        LearnedAccessPoint? learned = null)
    {
        store.Record(new(clock.GetUtcNow(), network.Name, method, result, (int)stopwatch.ElapsedMilliseconds), learned);
        Publish(network, result == ResultCode.Verified ? InternetState.Online : InternetState.Unverified,
            result == ResultCode.Verified ? Stage.Online : Stage.ActionRequired, result);
    }

    private void Publish(WifiIdentity? network, InternetState internet, Stage stage, ResultCode result = ResultCode.None)
    {
        var update = new Status(network, internet, stage, result, clock.GetUtcNow());
        Volatile.Write(ref status, update);
        Updated?.Invoke(update);
    }

    public async ValueTask DisposeAsync()
    {
        platform.Changed -= Signal;
        if (warmup is not null) await warmup.DisposeAsync();
        if (fallback is not null) await fallback.DisposeAsync();
        await shutdown.CancelAsync();
        await worker;
        shutdown.Dispose();
        platform.Dispose();
    }
}
