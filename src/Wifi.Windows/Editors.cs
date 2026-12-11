using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Wifi.Core;
using static Wifi.Windows.Dashboard;

namespace Wifi.Windows;

internal sealed class ProfileEditor : Form
{
    private readonly TextBox ssid = Field(), bssid = Field(), login = Field(), submit = Field();
    private readonly TextBox accountField = Field(), passwordField = Field(), account = Field(), password = Field();
    private readonly TextBox captiveApi = Field();
    private readonly ComboBox kind = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
    private readonly CheckBox automatic = new() { Text = "自動登入此 BSSID", AutoSize = true };
    private readonly CheckBox removeSecret = new() { Text = "移除既有帳號密碼", AutoSize = true };
    private readonly PortalProfile? original;
    private readonly WifiIdentity? current;

    public PortalProfile? Profile { get; private set; }
    public PortalSecret? Secret { get; private set; }
    public bool RemoveSecret => removeSecret.Checked || Profile?.Kind == PortalKind.Manual;

    public ProfileEditor(PortalProfile? profile, WifiIdentity? network)
    {
        original = profile;
        current = network;
        Text = profile is null ? "新增網路設定" : "編輯網路設定";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(680, 530);
        MinimumSize = new Size(680, 500);
        kind.DataSource = Enum.GetValues<PortalKind>();
        var editable = profile is null ? network : new WifiIdentity(profile.SsidHex, profile.Bssid, "");
        ssid.Text = editable?.Name ?? "";
        bssid.Text = editable?.Bssid ?? "";
        kind.SelectedItem = profile?.Kind ?? PortalKind.Manual;
        login.Text = profile?.LoginUrl ?? "";
        submit.Text = profile?.SubmitUrl ?? "";
        captiveApi.Text = profile?.CaptiveApiUrl ?? "";
        accountField.Text = profile?.AccountField ?? "username";
        passwordField.Text = profile?.PasswordField ?? "password";
        automatic.Checked = profile?.Automatic ?? false;
        password.UseSystemPasswordChar = true;

        var fields = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
        Add(fields, "SSID", ssid);
        Add(fields, "BSSID", bssid);
        Add(fields, "Portal Adapter", kind);
        Add(fields, "登入頁 HTTPS 網址", login);
        Add(fields, "提交 HTTPS 網址", submit);
        Add(fields, "CAPPORT HTTPS（選填）", captiveApi);
        Add(fields, "帳號欄位名稱", accountField);
        Add(fields, "密碼欄位名稱", passwordField);
        Add(fields, "新帳號", account);
        Add(fields, "新密碼", password);
        var save = Button("儲存", (_, _) => Save());
        var cancel = Button("取消", (_, _) => DialogResult = DialogResult.Cancel);
        AcceptButton = save;
        CancelButton = cancel;
        var useCurrent = Button("帶入目前 Wi-Fi", (_, _) =>
        {
            if (current is not { } selected) return;
            ssid.Text = selected.Name;
            bssid.Text = selected.Bssid ?? "";
        });
        useCurrent.Enabled = network is not null;
        Controls.Add(Stack(fields, automatic, removeSecret,
            new Label { Text = "憑證留白會保留既有資料。更改網路、BSSID 或入口網站時需重新輸入。", AutoSize = true },
            Toolbar(save, cancel, useCurrent)));
        kind.SelectedValueChanged += (_, _) => UpdateFields();
        UpdateFields();
    }

    private void UpdateFields()
    {
        var isAutomaticAdapter = kind.SelectedItem is PortalKind.Form or PortalKind.Json;
        foreach (var control in new Control[] { submit, accountField, passwordField, account, password, automatic })
            control.Enabled = isAutomaticAdapter;
    }

    private void Save()
    {
        try
        {
            var selected = (PortalKind)kind.SelectedItem!;
            var adapterEnabled = selected != PortalKind.Manual;
            var originalSsid = original is null ? null : new WifiIdentity(original.SsidHex, original.Bssid, "");
            var encoded = current?.Name == ssid.Text ? current.SsidHex :
                originalSsid?.Name == ssid.Text ? originalSsid.SsidHex : WifiIdentity.EncodeSsid(ssid.Text);
            var profile = new PortalProfile(original?.Id ?? Guid.NewGuid(), encoded, NetworkValidation.NormalizeBssid(bssid.Text),
                adapterEnabled && automatic.Checked, selected, Optional(login.Text), adapterEnabled ? Optional(submit.Text) : null,
                accountField.Text.Trim(), passwordField.Text.Trim(), Optional(captiveApi.Text));
            NetworkValidation.Validate(profile);
            if (adapterEnabled && (account.Text.Length > 0 || password.Text.Length > 0))
            {
                if (account.Text.Length == 0 || password.Text.Length == 0 || removeSecret.Checked)
                    throw new ArgumentException("請同時輸入帳號與密碼，或單獨勾選移除既有帳號密碼。");
                Secret = new(account.Text, password.Text);
            }
            Profile = profile;
            DialogResult = DialogResult.OK;
        }
        catch (ArgumentException ex)
        {
            MessageBox.Show(this, ex.Message, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
        }
    }

    internal static TextBox Field() => new() { Width = 420, MaxLength = 1024 };
    internal static string? Optional(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    internal static void Add(TableLayoutPanel table, string label, Control field)
    {
        var index = table.RowCount++;
        table.Controls.Add(new Label { Text = label, Anchor = AnchorStyles.Left, AutoSize = true }, 0, index);
        table.Controls.Add(field, 1, index);
    }
}

internal sealed class CatalogEditor : Form
{
    private readonly TextBox payload = ProfileEditor.Field(), signature = ProfileEditor.Field(), key = ProfileEditor.Field();
    private readonly CheckBox remote = new() { Text = "由 HTTPS 下載目錄及簽章", AutoSize = true };
    private readonly Button import;
    private readonly CancellationTokenSource closing = new();
    private readonly ProviderRegistry registry;
    private readonly StateStore store;

    public CatalogEditor(ProviderRegistry registry, StateStore store)
    {
        this.registry = registry;
        this.store = store;
        Text = "更新門市目錄";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(690, 280);
        var fields = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
        ProfileEditor.Add(fields, "門市 JSON", Toolbar(payload, Browse(payload, "JSON|*.json")));
        ProfileEditor.Add(fields, "DER 簽章", Toolbar(signature, Browse(signature, "簽章|*.sig|所有檔案|*.*")));
        ProfileEditor.Add(fields, "簽署者公開金鑰", Toolbar(key, Browse(key, "PEM|*.pem")));
        import = Button("驗證並匯入", Install);
        Controls.Add(Stack(remote, fields, new Label
        {
            Text = "首次匯入時，請從你信任的管道取得簽署者的 P-256 公開金鑰。",
            AutoSize = true
        }, Toolbar(import, Button("取消", (_, _) => Close()))));
    }

    private async void Install(object? sender, EventArgs args)
    {
        import.Enabled = false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(closing.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(25));
        var ct = deadline.Token;
        try
        {
            var pem = System.Text.Encoding.UTF8.GetString(await ReadFile(key.Text, 16 * 1024, ct));
            byte[] json, sig;
            if (remote.Checked)
            {
                var catalogAddress = NetworkValidation.Https(payload.Text);
                var signatureAddress = NetworkValidation.Https(signature.Text);
                if (!NetworkValidation.SameOrigin(catalogAddress, signatureAddress))
                    throw new ArgumentException("目錄與簽章須來自相同 HTTPS 來源。");
                using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
                json = await Download(client, catalogAddress, 1_048_576, ct);
                sig = await Download(client, signatureAddress, 1024, ct);
            }
            else
            {
                json = await ReadFile(payload.Text, 1_048_576, ct);
                sig = await ReadFile(signature.Text, 1024, ct);
            }
            var entry = await Task.Run(() => registry.VerifyCatalog(json, sig, pem, DateTimeOffset.UtcNow), ct);
            ct.ThrowIfCancellationRequested();
            await Task.Run(() => store.InstallCatalog(entry), ct);
            if (IsDisposed) return;
            DialogResult = DialogResult.OK;
        }
        catch (OperationCanceledException)
        {
            if (!IsDisposed) MessageBox.Show(this, "下載或驗證已取消或逾時。", Text);
        }
        catch (ArgumentException ex) { MessageBox.Show(this, ex.Message, Text); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or CryptographicException or
            JsonException or UnauthorizedAccessException or FormatException)
        {
            if (!IsDisposed) MessageBox.Show(this, "無法驗證或讀取門市目錄、簽章與公開金鑰。", Text);
        }
        finally { if (!IsDisposed) import.Enabled = true; }
    }

    private Button Browse(TextBox field, string filter) => Button("選取", (_, _) =>
    {
        using var picker = new OpenFileDialog { Filter = filter };
        if (picker.ShowDialog(this) == DialogResult.OK) field.Text = picker.FileName;
    });

    private static async Task<byte[]> ReadFile(string path, int max, CancellationToken ct)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 4096, useAsync: true);
        return await ReadBounded(stream, max, ct);
    }

    private static async Task<byte[]> Download(HttpClient client, Uri address, int max, CancellationToken ct)
    {
        using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode != HttpStatusCode.OK) throw new HttpRequestException();
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        return await ReadBounded(stream, max, ct);
    }

    private static async Task<byte[]> ReadBounded(Stream stream, int max, CancellationToken ct)
    {
        var bytes = new byte[max + 1];
        var read = await stream.ReadAtLeastAsync(bytes, bytes.Length, false, ct);
        if (read > max) throw new InvalidDataException();
        return bytes[..read];
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        closing.Cancel();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) closing.Dispose();
        base.Dispose(disposing);
    }
}
