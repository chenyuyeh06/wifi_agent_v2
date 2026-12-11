using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Wifi.Core;
using WifiMonitor = Wifi.Core.Monitor;

internal static class PortalIntegration
{
    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        using var rootKey = RSA.Create(2048);
        using var serverKey = RSA.Create(2048);
        using var root = CreateRoot(rootKey);
        using var signed = CreateServerCertificate(root, serverKey);
        using var issued = signed.CopyWithPrivateKey(serverKey);
        using var server = LoadServerCertificate(issued);
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.UseHttps(server)));
        await using var app = builder.Build();
        var lab = new LabPortal();
        lab.MapEndpoints(app);
        await app.StartAsync(ct);
        var origin = new Uri(app.Urls.Single());

        using var fixture = new Fixture();
        var profile = fixture.Configure() with
        {
            LoginUrl = new Uri(origin, "/login").AbsoluteUri,
            SubmitUrl = new Uri(origin, "/session").AbsoluteUri,
            CaptiveApiUrl = new Uri(origin, "/capport").AbsoluteUri
        };
        var credentials = new PortalSecret("lab-device", "synthetic-local-credential");
        fixture.Store.SaveProfile(profile, credentials);
        var adapter = new HttpPortalAdapter(PortalKind.Form);

        using (var untrusted = CreateClient(null, cookies: true))
        {
            try
            {
                await adapter.AuthenticateAsync(untrusted, profile, credentials, ct);
                throw new InvalidOperationException("The OS trust store accepted the ephemeral root.");
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError == HttpRequestError.SecureConnectionError) { }
        }
        Assert(lab.LoginRequests == 0 && lab.Submissions == 0, "Untrusted TLS reached the portal handlers.");
        using (var trusted = CreateClient(root, cookies: false))
        using (var response = await trusted.GetAsync(new Uri(origin, "/tls"), ct))
            Assert(response.StatusCode == HttpStatusCode.NoContent, "The test TLS chain was not accepted.");

        var wifi = new FakeWifi
        {
            State = new(LinkState.Connected, Fixture.Workshop),
            ClientFactory = cookies => CreateClient(root, cookies)
        };
        var connectivity = new ConnectivityProbe(new Uri(origin, "/internet"), new Uri(origin, "/sentinel"), "test");
        await using var monitor = new WifiMonitor(wifi, fixture.Store, connectivity, fixture.Providers,
            [adapter], debounce: TimeSpan.FromMilliseconds(15));

        try { await lab.Submitted.Task.WaitAsync(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Portal timed out at {monitor.Current.Stage}/{monitor.Current.Result}. " +
                $"CAPPORT {lab.CapportRequests}, login GET {lab.LoginRequests}, POST {lab.Submissions}.");
        }
        Assert(monitor.Current.Stage == Stage.Authenticating && fixture.Store.ReadHistory().Length == 0,
            "A stalled portal response ended the task prematurely.");
        for (var burst = 0; burst < 200; burst++) wifi.Ping();
        lab.ReleaseResponse.TrySetResult();
        while (fixture.Store.ReadHistory().Length == 0) await Task.Delay(15, ct);
        var entry = fixture.Store.ReadHistory().Single();
        Assert(entry.Result == ResultCode.Verified, "The worker did not confirm the released connection.");
        Assert(lab.LoginRequests == 1 && lab.Submissions == 1 && lab.CapportRequests >= 2 && lab.InternetChecks >= 1,
            "The job must check CAPPORT before and after a single credential submission.");
        Assert(lab.SentinelChecks == 0 && lab.UnexpectedCookieRequests == 0,
            "Connectivity probes must use the fixture's anonymous session.");
    }

    private static X509Certificate2 CreateRoot(RSA key)
    {
        var request = new CertificateRequest("CN=WiFi Loopback Test Root", key, HashAlgorithmName.SHA256,
            RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign |
            X509KeyUsageFlags.CrlSign, true));
        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddHours(-1), DateTimeOffset.UtcNow.AddDays(2));
    }

    private static X509Certificate2 CreateServerCertificate(X509Certificate2 issuer, RSA key)
    {
        var request = new CertificateRequest("CN=127.0.0.1", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var addresses = new SubjectAlternativeNameBuilder();
        addresses.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(addresses.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection
        {
            new Oid("1.3.6.1.5.5.7.3.1")
        }, true));
        return request.Create(issuer, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1),
            RandomNumberGenerator.GetBytes(16));
    }

    private static HttpClient CreateClient(X509Certificate2? root, bool cookies)
    {
        var transport = new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = cookies };
        if (root is not null)
        {
            // Trust this in-memory lab CA for these sockets only. TLS still verifies the server's name and chain.
            var trust = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck
            };
            trust.CustomTrustStore.Add(root);
            transport.SslOptions.CertificateChainPolicy = trust;
        }
        return new HttpClient(transport) { Timeout = TimeSpan.FromSeconds(10) };
    }

    private static X509Certificate2 LoadServerCertificate(X509Certificate2 issued)
    {
        // Schannel needs a key container for the server. The imported key is deleted when this certificate is disposed.
        var password = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
        var pfx = issued.Export(X509ContentType.Pkcs12, password);
        try
        {
            return X509CertificateLoader.LoadPkcs12(pfx, password,
                OperatingSystem.IsWindows() ? X509KeyStorageFlags.UserKeySet : X509KeyStorageFlags.EphemeralKeySet);
        }
        finally { CryptographicOperations.ZeroMemory(pfx); }
    }

    private static void Assert(bool ok, string explanation)
    {
        if (!ok) throw new InvalidOperationException(explanation);
    }

    private sealed class LabPortal
    {
        private int opened;
        public int LoginRequests, Submissions, CapportRequests, InternetChecks, SentinelChecks, UnexpectedCookieRequests;
        public TaskCompletionSource Submitted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseResponse { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void MapEndpoints(WebApplication app)
        {
            app.MapGet("/tls", Results.NoContent);
            app.MapGet("/capport", (HttpContext context) =>
            {
                Interlocked.Increment(ref CapportRequests);
                if (context.Request.Cookies.ContainsKey("lab_session")) Interlocked.Increment(ref UnexpectedCookieRequests);
                return Results.Json(new { captive = Volatile.Read(ref opened) == 0 }, contentType: "application/captive+json");
            });
            app.MapGet("/internet", (HttpContext context) =>
            {
                Interlocked.Increment(ref InternetChecks);
                if (context.Request.Cookies.ContainsKey("lab_session")) Interlocked.Increment(ref UnexpectedCookieRequests);
                return Results.NoContent();
            });
            app.MapGet("/sentinel", () =>
            {
                Interlocked.Increment(ref SentinelChecks);
                return Results.Redirect("/login");
            });
            app.MapGet("/login", (HttpContext context) =>
            {
                Interlocked.Increment(ref LoginRequests);
                context.Response.Cookies.Append("lab_session", "fixture", new CookieOptions { Secure = true });
                return Results.Ok();
            });
            app.MapPost("/session", async (HttpContext context) =>
            {
                Interlocked.Increment(ref Submissions);
                var form = await context.Request.ReadFormAsync(context.RequestAborted);
                if (context.Request.Cookies["lab_session"] != "fixture" ||
                    form["user"] != "lab-device" || form["pass"] != "synthetic-local-credential")
                    return Results.Unauthorized();
                Submitted.TrySetResult();
                await ReleaseResponse.Task.WaitAsync(context.RequestAborted);
                Volatile.Write(ref opened, 1);
                return Results.Ok();
            });
        }
    }
}
