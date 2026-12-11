using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace Wifi.Core;

public sealed class ConnectivityProbe(Uri internetEndpoint, Uri httpSentinel, string sentinelBody) : IConnectivityProbe
{
    public static ConnectivityProbe Default() => new(new("https://www.gstatic.com/generate_204"),
        new("http://www.msftconnecttest.com/connecttest.txt"), "Microsoft Connect Test");

    public async Task<InternetState> CheckAsync(HttpClient client, CancellationToken ct, Uri? captiveApi = null)
    {
        var captive = captiveApi is null ? null : await ReadCaptiveApiAsync(client, captiveApi, ct);
        if (captive is true) return InternetState.Captive;
        try
        {
            using var online = await SendAsync(client, internetEndpoint, ct);
            if (online.StatusCode == HttpStatusCode.NoContent) return InternetState.Online;
        }
        catch (HttpRequestException) { }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }

        if (captive is false) return InternetState.Unverified;

        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(4));
            using var response = await client.GetAsync(httpSentinel, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.NetworkAuthenticationRequired ||
                ((int)response.StatusCode is >= 300 and < 400 && response.Headers.Location is not null))
                return InternetState.Captive;
            if (response.StatusCode != HttpStatusCode.OK ||
                response.Content.Headers.ContentType?.MediaType != "text/html")
                return InternetState.Unverified;
            await using var body = await response.Content.ReadAsStreamAsync(deadline.Token);
            var bytes = new byte[512];
            var read = await body.ReadAtLeastAsync(bytes, bytes.Length, false, deadline.Token);
            return Encoding.UTF8.GetString(bytes, 0, read).Trim() == sentinelBody
                ? InternetState.Unverified : InternetState.Captive;
        }
        catch (HttpRequestException) { return InternetState.Unverified; }
        catch (IOException) { return InternetState.Unverified; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return InternetState.Unverified; }
    }

    private static async Task<bool?> ReadCaptiveApiAsync(HttpClient client, Uri endpoint, CancellationToken ct)
    {
        const string mediaType = "application/captive+json";
        endpoint = NetworkValidation.Https(endpoint.AbsoluteUri);
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(mediaType));
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            using var reply = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (reply.StatusCode != HttpStatusCode.OK ||
                !string.Equals(reply.Content.Headers.ContentType?.MediaType, mediaType, StringComparison.OrdinalIgnoreCase))
                return null;

            const int maxBytes = 8192;
            if (reply.Content.Headers.ContentLength > maxBytes) return null;
            await using var stream = await reply.Content.ReadAsStreamAsync(deadline.Token);
            var buffer = new byte[maxBytes + 1];
            var count = await stream.ReadAtLeastAsync(buffer, buffer.Length, false, deadline.Token);
            if (count > maxBytes) return null;
            using var json = JsonDocument.Parse(buffer.AsMemory(0, count));
            if (json.RootElement.ValueKind != JsonValueKind.Object ||
                !json.RootElement.TryGetProperty("captive", out var value)) return null;
            return value.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or JsonException) { return null; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return null; }
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, Uri target, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(4));
        return await client.GetAsync(target, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
    }
}

/// <summary>Static endpoint contract. The HTTPS session and its cookies live only for this attempt.</summary>
public sealed class HttpPortalAdapter(PortalKind kind, Func<TimeSpan, CancellationToken, Task>? delay = null) : IPortalAdapter
{
    public PortalKind Kind { get; } = kind is PortalKind.Form or PortalKind.Json ? kind :
        throw new ArgumentOutOfRangeException(nameof(kind));
    private readonly Func<TimeSpan, CancellationToken, Task> wait = delay ?? Task.Delay;

    public async Task<ResultCode> AuthenticateAsync(HttpClient client, PortalProfile profile, PortalSecret secret,
        CancellationToken ct)
    {
        NetworkValidation.Validate(profile);
        if (profile.Kind != Kind) throw new ArgumentException("Portal Adapter 不符。");
        var login = NetworkValidation.Https(profile.LoginUrl);
        var submit = NetworkValidation.Https(profile.SubmitUrl);
        var handshake = await StartSessionAsync(client, login, ct);
        if (handshake != ResultCode.None) return handshake;

        var fields = new Dictionary<string, string>
        {
            [profile.AccountField] = secret.Account,
            [profile.PasswordField] = secret.Password
        };
        using HttpContent content = Kind == PortalKind.Form ? new FormUrlEncodedContent(fields) : JsonContent.Create(fields);
        using var request = new HttpRequestMessage(HttpMethod.Post, submit) { Content = content };
        // Never replay a credential submission when the first response is unknown.
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var code = (int)response.StatusCode;
        if (code is 400 or 401 or 403 or 422) return ResultCode.PortalRejected;
        if (code == 429) return ResultCode.Cooldown;
        if (code is >= 300 and < 400 && response.Headers.Location is { } location)
        {
            if (!Uri.TryCreate(submit, location, out var destination) || !NetworkValidation.SameOrigin(submit, destination))
                return ResultCode.ManualRequired;
            return ResultCode.None; // A redirect is only a hint. The worker still verifies internet access.
        }
        return response.IsSuccessStatusCode ? ResultCode.None : ResultCode.ManualRequired;
    }

    private async Task<ResultCode> StartSessionAsync(HttpClient client, Uri login, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await wait(TimeSpan.FromMilliseconds(500 * (1 << (attempt - 1))), ct);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                using var session = await client.GetAsync(login, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (session.IsSuccessStatusCode) return ResultCode.None;
                if ((int)session.StatusCode == 429) return ResultCode.Cooldown;
                if ((int)session.StatusCode < 500) return ResultCode.ManualRequired;
            }
            catch (HttpRequestException ex) when (ex.HttpRequestError != HttpRequestError.SecureConnectionError) { }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
        return ResultCode.PortalUnavailable;
    }
}
