using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Windows.Devices.Geolocation;
using Wifi.Core;
using static Wifi.Windows.Dashboard;

namespace Wifi.Windows;

internal sealed class ProfileEditor : Form
{
    private readonly TextBox ssid = Field(), bssid = Field(), login = Field(), submit = Field();
    private readonly TextBox accountField = Field(), passwordField = Field(), account = Field(), password = Field();
    private readonly TextBox captiveApi = Field();
    private readonly ComboBox kind = new() { DropDownStyle = ComboBoxStyle.DropDownList, Width = 320 };
    private readonly CheckBox automatic = new() { Text = "連上此 Wi-Fi 時自動登入網頁", AutoSize = true };
    private readonly CheckBox showAdvanced = new() { Text = "顯示進階網頁欄位設定（選填）", AutoSize = true };
    private readonly CheckBox removeSecret = new() { Text = "移除已儲存的帳號密碼", AutoSize = true };
    private readonly Label hint = new()
    {
        Text = "帳密留白會保留原本設定；若選「Manual」則只需連上後手動開啟登入頁。",
        ForeColor = Color.DimGray,
        AutoSize = true
    };
    private readonly List<(Control Label, Control Field, bool IsAdapter, bool IsAdvanced)> rows = [];
    private readonly PortalProfile? original;
    private readonly WifiIdentity? current;

    public PortalProfile? Profile { get; private set; }
    public PortalSecret? Secret { get; private set; }
    public bool RemoveSecret => removeSecret.Checked || Profile?.Kind == PortalKind.Manual;

    public ProfileEditor(PortalProfile? profile, WifiIdentity? network)
    {
        original = profile;
        current = network;
        Font = new Font("Microsoft JhengHei UI", 9.5f);
        Text = profile is null ? "新增網路設定" : "編輯網路設定";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(650, 480);
        MinimumSize = new Size(640, 320);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;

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
        AddRow(fields, "Wi-Fi 名稱 (SSID)", ssid, false, false);
        AddRow(fields, "路由器位址 (BSSID)", bssid, false, true);
        AddRow(fields, "登入方式", kind, false, false);
        AddRow(fields, "登入頁網址 (HTTPS)", login, false, false);
        AddRow(fields, "送出帳密網址 (HTTPS)", submit, true, false);
        AddRow(fields, "帳號", account, true, false);
        AddRow(fields, "密碼", password, true, false);
        AddRow(fields, "CAPPORT API（選填）", captiveApi, false, true);
        AddRow(fields, "網頁帳號欄位名", accountField, true, true);
        AddRow(fields, "網頁密碼欄位名", passwordField, true, true);

        var save = PrimaryButton("儲存", (_, _) => Save());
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

        Controls.Add(Stack(fields, automatic, showAdvanced, removeSecret, hint, Toolbar(save, cancel, useCurrent)));
        kind.SelectedValueChanged += (_, _) => UpdateFields();
        showAdvanced.CheckedChanged += (_, _) => UpdateFields();
        UpdateFields();
    }

    private void AddRow(TableLayoutPanel table, string labelText, Control field, bool isAdapter, bool isAdvanced)
    {
        var index = table.RowCount++;
        var label = new Label { Text = labelText, Anchor = AnchorStyles.Left, AutoSize = true, Margin = new Padding(0, 6, 12, 6) };
        field.Margin = new Padding(0, 4, 0, 4);
        table.Controls.Add(label, 0, index);
        table.Controls.Add(field, 1, index);
        rows.Add((label, field, isAdapter, isAdvanced));
    }

    private void UpdateFields()
    {
        var isAuto = kind.SelectedItem is PortalKind.Form or PortalKind.Json;
        var adv = showAdvanced.Checked;
        foreach (var (label, field, isAdapter, isAdvanced) in rows)
        {
            var visible = (!isAdapter || isAuto) && (!isAdvanced || adv);
            label.Visible = visible;
            field.Visible = visible;
        }
        automatic.Visible = isAuto;
        removeSecret.Visible = isAuto && original is not null;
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

    internal static TextBox Field() => new() { Width = 380, MaxLength = 1024 };
    internal static string? Optional(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

internal sealed class CatalogEditor : Form
{
    private readonly TextBox payload = ProfileEditor.Field(), signature = ProfileEditor.Field(), key = ProfileEditor.Field();
    private readonly CheckBox remote = new() { Text = "改由 HTTPS 網址下載目錄與簽章", AutoSize = true };
    private readonly Button import;
    private readonly CancellationTokenSource closing = new();
    private readonly ProviderRegistry registry;
    private readonly StateStore store;

    public CatalogEditor(ProviderRegistry registry, StateStore store)
    {
        this.registry = registry;
        this.store = store;
        Font = new Font("Microsoft JhengHei UI", 9.5f);
        Text = "匯入／更新合作門市清單";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(690, 290);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;

        var fields = new TableLayoutPanel { AutoSize = true, ColumnCount = 2 };
        Add(fields, "門市清單檔 (.json)", Toolbar(payload, Browse(payload, "JSON|*.json")));
        Add(fields, "安全簽章檔 (.sig)", Toolbar(signature, Browse(signature, "簽章|*.sig|所有檔案|*.*")));
        Add(fields, "簽署者公鑰 (.pem)", Toolbar(key, Browse(key, "PEM|*.pem")));
        import = PrimaryButton("驗證並匯入", Install);
        Controls.Add(Stack(remote, fields, new Label
        {
            Text = "請選擇由信任來源提供的門市清單、簽章與 P-256 公開金鑰。",
            ForeColor = Color.DimGray,
            AutoSize = true
        }, Toolbar(import, Button("取消", (_, _) => Close()))));
    }

    private static void Add(TableLayoutPanel table, string label, Control field)
    {
        var index = table.RowCount++;
        table.Controls.Add(new Label { Text = label, Anchor = AnchorStyles.Left, AutoSize = true, Margin = new Padding(0, 6, 12, 6) }, 0, index);
        table.Controls.Add(field, 1, index);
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

internal sealed class StorePicker : Form
{
    private sealed record StoreRow(Store Store, double? DistanceMeters)
    {
        public override string ToString() => DistanceMeters switch
        {
            null => Store.Name,
            < 1000 => $"{Store.Name}（約 {Math.Round(DistanceMeters.Value):0} 公尺）",
            _ => $"{Store.Name}（約 {DistanceMeters.Value / 1000.0:0.0} 公里）"
        };
    }

    private List<StoreRow> rows;
    private readonly Label locationHint = new() { ForeColor = Color.DimGray, AutoSize = true, Text = "正在取得目前位置以排序附近門市..." };
    private readonly TextBox search = new() { Width = 390, PlaceholderText = "輸入門市名稱關鍵字（例如：中和、景安）" };
    private readonly ListBox list = new() { Width = 390, Height = 220 };
    public Store? SelectedStore { get; private set; }

    public StorePicker(StorePrompt prompt)
    {
        rows = prompt.Candidates.OrderBy(s => s.Name).Select(s => new StoreRow(s, null)).ToList();
        Font = new Font("Microsoft JhengHei UI", 9.5f);
        Text = $"選擇 {prompt.DisplayName} 門市";
        StartPosition = FormStartPosition.CenterParent;
        ClientSize = new Size(450, 420);
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;

        var title = new Label
        {
            Text = $"偵測到附近的「{prompt.Target.Name}」熱點！\n請點選你目前所在的門市，連線成功後下次將自動連上：",
            AutoSize = true
        };
        var connect = PrimaryButton("連線至此門市", (_, _) => ConfirmSelection());
        var cancel = Button("暫不連線", (_, _) => DialogResult = DialogResult.Cancel);
        AcceptButton = connect;
        CancelButton = cancel;

        search.TextChanged += (_, _) => FilterStores();
        list.DoubleClick += (_, _) => ConfirmSelection();
        FilterStores();

        Controls.Add(Stack(title, locationHint, search, list, Toolbar(connect, cancel)));
        Shown += async (_, _) => await SortByLocationAsync(prompt.Candidates);
    }

    private async Task SortByLocationAsync(Store[] candidates)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var access = await Geolocator.RequestAccessAsync().AsTask(cts.Token);
            if (access != GeolocationAccessStatus.Allowed)
            {
                if (!IsDisposed) locationHint.Text = "未取得定位權限，目前依門市名稱排序。";
                return;
            }
            var locator = new Geolocator { DesiredAccuracy = PositionAccuracy.Default };
            var pos = await locator.GetGeopositionAsync(TimeSpan.FromMinutes(5), TimeSpan.FromSeconds(3)).AsTask(cts.Token);
            var lat = pos.Coordinate.Point.Position.Latitude;
            var lng = pos.Coordinate.Point.Position.Longitude;

            rows = candidates
                .Select(s => new StoreRow(s, s.Lat is { } sLat && s.Lng is { } sLng ? DistanceMeters(lat, lng, sLat, sLng) : null))
                .OrderBy(r => r.DistanceMeters ?? double.MaxValue)
                .ThenBy(r => r.Store.Name)
                .ToList();

            if (!IsDisposed)
            {
                locationHint.Text = "已依目前所在位置由近到遠排序：";
                FilterStores();
            }
        }
        catch
        {
            if (!IsDisposed) locationHint.Text = "暫時無法取得座標，目前依門市名稱排序。";
        }
    }

    private static double DistanceMeters(double lat1, double lng1, double lat2, double lng2)
    {
        const double R = 6371000.0;
        var dLat = (lat2 - lat1) * Math.PI / 180.0;
        var dLng = (lng2 - lng1) * Math.PI / 180.0;
        var a = Math.Sin(dLat / 2) * Math.Sin(dLat / 2) +
                Math.Cos(lat1 * Math.PI / 180.0) * Math.Cos(lat2 * Math.PI / 180.0) *
                Math.Sin(dLng / 2) * Math.Sin(dLng / 2);
        return R * 2 * Math.Atan2(Math.Sqrt(a), Math.Sqrt(1 - a));
    }

    private void FilterStores()
    {
        var keyword = search.Text.Trim();
        list.Items.Clear();
        foreach (var item in rows)
        {
            if (string.IsNullOrEmpty(keyword) || item.Store.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase))
                list.Items.Add(item);
        }
        if (list.Items.Count > 0) list.SelectedIndex = 0;
    }

    private void ConfirmSelection()
    {
        if (list.SelectedItem is not StoreRow chosen) return;
        SelectedStore = chosen.Store;
        DialogResult = DialogResult.OK;
    }
}
