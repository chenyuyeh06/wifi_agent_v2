using System.ComponentModel;
using System.Net;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using Wifi.Core;
using WifiMonitor = Wifi.Core.Monitor;

namespace Wifi.Windows;

internal sealed class Dashboard : Form
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValue = "IntelligentWifi";
    private readonly StateStore store;
    private readonly ProviderRegistry providers;
    private readonly NotifyIcon tray;

    private readonly Label networkTitle = new() { Font = new Font("Microsoft JhengHei UI", 14f, FontStyle.Bold), AutoSize = true };
    private readonly Label statusBadge = new() { Font = new Font("Microsoft JhengHei UI", 10.5f, FontStyle.Bold), AutoSize = true };
    private readonly Label technicalSub = new() { ForeColor = Color.DimGray, AutoSize = true };
    private readonly Label last = new() { ForeColor = Color.DimGray, AutoSize = true };
    private readonly Button openPortalBtn;
    private readonly Button pickStoreBtn;

    private readonly CheckBox quickAuto = new() { Text = "背景自動認證", AutoSize = true };
    private readonly CheckBox automatic = new() { Text = "啟用自動連線與背景認證", AutoSize = true };
    private readonly CheckBox notifications = new() { Text = "顯示連線結果與登入提醒通知", AutoSize = true };
    private readonly CheckBox startup = new() { Text = "登入 Windows 時立即啟動（工作排程器）", AutoSize = true };
    private readonly CheckBox enableProviders = new() { Text = "啟用合作門市自動連網（含背景定位比對最近門市）", AutoSize = true };

    private readonly ListView profiles = List("Wi-Fi 名稱|210", "路由器位址|140", "登入方式|140", "自動登入|90");
    private readonly ListView stores = List("合作商家|150", "門市名稱|240", "目錄版本|80", "到期日|120");
    private readonly ListView history = List("時間|145", "Wi-Fi|170", "方式|150", "結果|220", "耗時 (ms)|85");

    private WifiMonitor? monitor;
    private StorePrompt? pendingPrompt;
    private bool syncing, exiting;
    private Status? previousNotification;

    public Dashboard(StateStore store, ProviderRegistry providers)
    {
        this.store = store;
        this.providers = providers;
        Font = new Font("Microsoft JhengHei UI", 9.5f);
        Text = "智慧 Wi-Fi 管理員";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(880, 520);
        MinimumSize = new Size(780, 440);

        var menu = new ContextMenuStrip();
        menu.Items.Add("開啟管理員", null, (_, _) => ShowDashboard());
        menu.Items.Add("立即檢查網路", null, (_, _) => monitor?.Signal());
        menu.Items.Add("結束程式", null, (_, _) => Exit());
        tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "智慧 Wi-Fi 管理員", Visible = true, ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => ShowDashboard();
        tray.BalloonTipClicked += (_, _) =>
        {
            ShowDashboard();
            if (pendingPrompt is not null) OpenStorePicker();
        };

        var card = new FlowLayoutPanel
        {
            BackColor = Color.FromArgb(245, 247, 250),
            BorderStyle = BorderStyle.FixedSingle,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(16),
            MinimumSize = new Size(800, 115),
            AutoSize = true,
            AutoSizeMode = AutoSizeMode.GrowAndShrink
        };
        card.Controls.AddRange([networkTitle, statusBadge, technicalSub, last]);

        openPortalBtn = PrimaryButton("開啟登入頁", (_, _) => OpenPortal());
        pickStoreBtn = PrimaryButton("選擇附近門市並連線", (_, _) => OpenStorePicker());
        pickStoreBtn.Visible = false;

        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(Tab("總覽", Stack(card, quickAuto, Toolbar(
            pickStoreBtn,
            openPortalBtn,
            Button("檢查網路", (_, _) => monitor?.Signal()),
            Button("重新自動登入", (_, _) => RetryCurrent()),
            Button("Windows Wi-Fi 設定", (_, _) => Launch("ms-settings:network-wifi"))))));

        tabs.TabPages.Add(Tab("網路設定", WithToolbar(profiles, Stack(
            new Label { Text = "管理需要「網頁登入 (Captive Portal)」的公共 Wi-Fi；一般純密碼 Wi-Fi 直接交給 Windows 記憶即可。", ForeColor = Color.DimGray, AutoSize = true },
            Toolbar(
                PrimaryButton("新增網路", async (_, _) => await EditProfileAsync(null)),
                Button("編輯", async (_, _) => { if (ProfileSelected is { } p) await EditProfileAsync(p); }),
                Button("刪除", async (_, _) => await DeleteProfileAsync()))))));

        tabs.TabPages.Add(Tab("合作門市", WithToolbar(stores, Stack(
            enableProviders,
            new Label { Text = "步驟：1. 匯入合作門市清單（或批次匯入 CSV）→ 2. 到店後由程式自動或點選連線。", ForeColor = Color.DimGray, AutoSize = true },
            Toolbar(
                PrimaryButton("匯入／更新目錄", ImportCatalog),
                Button("批次匯入 CSV", async (_, _) => await ImportCsvAsync()),
                Button("依定位搜尋門市", (_, _) => SearchStoresByLocation()),
                Button("設定門市密碼", (_, _) => EditStoreKey()),
                Button("連線至所選門市", (_, _) => JoinStore()))))));

        tabs.TabPages.Add(Tab("連線紀錄", history));

        tabs.TabPages.Add(Tab("偏好設定", Stack(automatic, notifications, startup,
            new Label { Text = "提示：關閉視窗後，程式會縮小到右下角系統通知區繼續運作（右鍵點「結束程式」才會完全關閉）。", ForeColor = Color.DimGray, AutoSize = true },
            Button("檢查 Windows 定位權限（讀取 Wi-Fi 必要）", (_, _) => Launch("ms-settings:privacy-location")),
            Button("清除連線紀錄與已學習門市", async (_, _) => await ClearHistoryAsync()))));

        Controls.Add(tabs);

        quickAuto.CheckedChanged += async (_, _) =>
        {
            if (syncing) return;
            automatic.Checked = quickAuto.Checked;
            await SavePreferencesAsync();
        };
        automatic.CheckedChanged += async (_, _) =>
        {
            if (syncing) return;
            quickAuto.Checked = automatic.Checked;
            await SavePreferencesAsync();
        };
        notifications.CheckedChanged += async (_, _) => await SavePreferencesAsync();
        enableProviders.CheckedChanged += async (_, _) => await SavePreferencesAsync();
        startup.CheckedChanged += (_, _) => { if (!syncing && !Execute(SaveStartup)) RefreshData(); };
        profiles.DoubleClick += async (_, _) => { if (ProfileSelected is { } p) await EditProfileAsync(p); };
        FormClosing += (_, args) =>
        {
            if (exiting || args.CloseReason == CloseReason.WindowsShutDown) { Application.ExitThread(); return; }
            args.Cancel = true;
            Hide();
        };
        Load += (_, _) => RefreshData();
    }

    public void Attach(WifiMonitor value)
    {
        _ = Handle;
        monitor = value;
        monitor.Updated += OnUpdated;
        monitor.StoreSelectionRequired += OnStoreSelectionRequired;
        RenderStatus(value.Current);
    }

    private void OnUpdated(Status status)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => RenderStatus(status)); }
        catch (InvalidOperationException) { }
    }

    private void OnStoreSelectionRequired(StorePrompt prompt)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try
        {
            BeginInvoke(() =>
            {
                pendingPrompt = prompt;
                pickStoreBtn.Text = $"偵測到 {prompt.Target.Name}，點此選擇門市連線";
                pickStoreBtn.Visible = true;
                if (store.ReadSettings().Notifications)
                    tray.ShowBalloonTip(6000, "智慧 Wi-Fi", $"偵測到附近有 {prompt.Target.Name}，點擊此通知選擇門市並連線。", ToolTipIcon.Info);
                if (Visible && ContainsFocus)
                    OpenStorePicker();
            });
        }
        catch (InvalidOperationException) { }
    }

    private void OpenStorePicker()
    {
        if (pendingPrompt is not { } prompt) return;
        using var picker = new StorePicker(prompt);
        if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedStore is not { } chosen) return;
        pendingPrompt = null;
        pickStoreBtn.Visible = false;
        monitor?.Join(prompt.Provider, chosen.Id);
    }

    private void RenderStatus(Status state)
    {
        if (state.Internet == InternetState.Online || state.Stage == Stage.Online)
        {
            pendingPrompt = null;
            pickStoreBtn.Visible = false;
        }

        networkTitle.Text = state.Network is null ? "目前未連線到 Wi-Fi" : $"目前連線：{state.Network.Name}";
        (statusBadge.Text, statusBadge.ForeColor) = state.Internet switch
        {
            InternetState.Online => ("● 網路正常，可以上網", Color.SeaGreen),
            InternetState.Captive => ("● 需要完成網頁登入才能上網", Color.DarkOrange),
            _ when state.Stage == Stage.ActionRequired => ($"● {ResultText(state.Result)}", Color.Firebrick),
            _ => ($"● {StageText(state.Stage)}", Color.DimGray)
        };
        technicalSub.Text = $"詳細狀態：{StageText(state.Stage)} {ResultText(state.Result)}　|　BSSID：{state.Network?.Bssid ?? "無"}";
        openPortalBtn.Visible = state.Internet == InternetState.Captive || CurrentProfile()?.LoginUrl is not null;

        RefreshHistory();
        if (!store.ReadSettings().Notifications || state.Result is not
            (ResultCode.Verified or ResultCode.ManualRequired or ResultCode.PortalRejected or ResultCode.MissingSecret
             or ResultCode.TimedOut or ResultCode.JoinFailed or ResultCode.PortalUnavailable))
            return;
        if (previousNotification is { } previous && previous.Network == state.Network && previous.Result == state.Result &&
            (state.ChangedAt - previous.ChangedAt) < TimeSpan.FromMinutes(10)) return;
        previousNotification = state;
        tray.ShowBalloonTip(5000, "智慧 Wi-Fi", ResultText(state.Result), ToolTipIcon.Info);
    }

    private void RefreshData()
    {
        var data = store.Snapshot();
        syncing = true;
        try
        {
            automatic.Checked = data.Settings.Automatic;
            quickAuto.Checked = data.Settings.Automatic;
            enableProviders.Checked = data.Settings.Providers;
            notifications.Checked = data.Settings.Notifications;
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            startup.Checked = key?.GetValue(RunValue) is string || LoginTask.Enabled();
        }
        finally { syncing = false; }

        var previous = ProfileSelected?.Id;
        profiles.Items.Clear();
        foreach (var p in data.Profiles.OrderBy(p => p.SsidHex).ThenBy(p => p.Bssid))
        {
            var name = new WifiIdentity(p.SsidHex, p.Bssid, "").Name;
            var item = new ListViewItem([name, p.Bssid ?? "不限", p.Kind.ToString(), p.Automatic ? "啟用" : "停用"]) { Tag = p };
            profiles.Items.Add(item);
            item.Selected = p.Id == previous;
        }
        var previousStore = StoreSelected;
        stores.Items.Clear();
        foreach (var module in providers.Modules)
        {
            var catalog = data.Catalogs.SingleOrDefault(c => c.Provider == module.Id);
            if (catalog is null)
            {
                stores.Items.Add(new ListViewItem([module.DisplayName, "尚未匯入門市目錄（請點上方匯入）", "—", "—"]));
                continue;
            }
            foreach (var item in catalog.Stores.OrderBy(s => s.Name))
            {
                var listItem = new ListViewItem([module.DisplayName, item.Name, catalog.Version.ToString(),
                    catalog.Expires.ToLocalTime().ToString("yyyy-MM-dd")]) { Tag = (module.Id, item.Id) };
                stores.Items.Add(listItem);
                listItem.Selected = previousStore == (module.Id, item.Id);
            }
        }
        RefreshHistory();
    }

    private void RefreshHistory()
    {
        var rows = store.ReadHistory();
        var first = rows.FirstOrDefault();
        last.Text = first is null ? "最近一次紀錄：尚無紀錄" :
            $"最近一次紀錄：{first.Time.ToLocalTime():MM-dd HH:mm}　{first.Ssid}　{ResultText(first.Result)}";
        if (Equals(first, history.Tag) && rows.Length == history.Items.Count) return;
        history.Tag = first;
        history.BeginUpdate();
        try
        {
            history.Items.Clear();
            history.Items.AddRange(rows.Select(item => new ListViewItem([item.Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm"),
                item.Ssid, item.Method, ResultText(item.Result), item.ElapsedMs.ToString()])).ToArray());
        }
        finally { history.EndUpdate(); }
    }

    private PortalProfile? ProfileSelected => profiles.SelectedItems.Count == 1 ? profiles.SelectedItems[0].Tag as PortalProfile : null;
    private (string Provider, string Store)? StoreSelected => stores.SelectedItems.Count == 1 &&
        stores.SelectedItems[0].Tag is ValueTuple<string, string> pair ? pair : null;

    private async Task EditProfileAsync(PortalProfile? profile)
    {
        using var dialog = new ProfileEditor(profile, monitor?.Current.Network);
        if (dialog.ShowDialog(this) != DialogResult.OK || dialog.Profile is not { } next) return;
        monitor?.Reconfigure();
        var secret = dialog.Secret;
        var remove = dialog.RemoveSecret;
        await ExecuteAsync(() => store.SaveProfile(next, secret, remove));
        if (IsDisposed) return;
        RefreshData();
        monitor?.Reconfigure();
    }

    private async Task DeleteProfileAsync()
    {
        if (ProfileSelected is not { } profile || !Confirm("確定要刪除這個網路設定與帳密嗎？")) return;
        monitor?.Reconfigure();
        await ExecuteAsync(() => store.DeleteProfile(profile.Id));
        if (IsDisposed) return;
        RefreshData();
        monitor?.Reconfigure();
    }

    private PortalProfile? CurrentProfile()
    {
        var network = monitor?.Current.Network;
        return network is null ? null : store.ReadProfiles().Where(p => p.SsidHex == network.SsidHex &&
            (p.Bssid is null || p.Bssid == network.Bssid)).OrderByDescending(p => p.Bssid is not null).FirstOrDefault();
    }

    private void RetryCurrent()
    {
        if (CurrentProfile() is { Kind: not PortalKind.Manual } profile) monitor?.Retry(profile.Id);
        else Inform("請先在「網路設定」建立此 Wi-Fi 的自動登入設定，或直接點「開啟登入頁」。");
    }

    private void OpenPortal()
    {
        if (CurrentProfile()?.LoginUrl is { } address) Execute(() => Launch(NetworkValidation.Https(address).AbsoluteUri));
        else Launch("ms-settings:network-wifi");
    }

    private void SearchStoresByLocation()
    {
        var catalog = store.Snapshot().Catalogs.FirstOrDefault(c => c.Provider == "louisa");
        if (catalog is null || catalog.Stores.Length == 0)
        {
            Inform("請先匯入門市清單或批次匯入 CSV。");
            return;
        }
        var prompt = new StorePrompt("louisa", "Louisa Coffee",
            new WifiIdentity(WifiIdentity.EncodeSsid("LouisaCoffee"), null, ""), catalog.Stores);
        using var picker = new StorePicker(prompt);
        if (picker.ShowDialog(this) != DialogResult.OK || picker.SelectedStore is not { } chosen) return;
        foreach (ListViewItem item in stores.Items)
        {
            if (item.Tag is ValueTuple<string, string> pair && pair == ("louisa", chosen.Id))
            {
                item.Selected = true;
                item.EnsureVisible();
                break;
            }
        }
        if (enableProviders.Checked && monitor?.Current.Network is null)
            monitor?.Join("louisa", chosen.Id);
    }

    private void ImportCatalog(object? sender, EventArgs args)
    {
        using var dialog = new CatalogEditor(providers, store);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        monitor?.Reconfigure();
        RefreshData();
    }

    private static double? TryParseCoord(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var text = WebUtility.HtmlDecode(raw.Trim());
        if (double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var val))
            return val;
        var m = Regex.Match(text, @"(\d+)[°\s]+(\d+)['\s]+([\d.]+)[\x22\s]*([NSEW])", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        var deg = double.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        var min = double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
        var sec = double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture);
        var res = deg + min / 60.0 + sec / 3600.0;
        if (m.Groups[4].Value.ToUpperInvariant() is "S" or "W") res = -res;
        return res;
    }

    private static List<string> ParseCsvRow(string line)
    {
        var cols = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == '"')
            {
                if (inQuotes && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                else inQuotes = !inQuotes;
            }
            else if (ch == ',' && !inQuotes) { cols.Add(current.ToString().Trim()); current.Clear(); }
            else current.Append(ch);
        }
        cols.Add(current.ToString().Trim());
        return cols;
    }

    private async Task ImportCsvAsync()
    {
        using var picker = new OpenFileDialog
        {
            Title = "選擇門市清單 CSV（支援路易莎 11 欄清單或 門市名稱,密碼）",
            Filter = "CSV 檔案|*.csv|所有檔案|*.*"
        };
        if (picker.ShowDialog(this) != DialogResult.OK) return;
        Cursor = Cursors.WaitCursor;
        try
        {
            var lines = await File.ReadAllLinesAsync(picker.FileName, Encoding.UTF8);
            var parsed = new List<(string Id, string Name, string Password, double? Lat, double? Lng)>();
            var skipped = 0;
            var index = 0;
            int nameCol = 0, phoneCol = 1, idCol = -1, latCol = -1, lngCol = -1;
            foreach (var raw in lines)
            {
                if (string.IsNullOrWhiteSpace(raw)) continue;
                var cols = ParseCsvRow(raw);
                if (cols.Count < 2) continue;
                if (index == 0 && (cols.Contains("門市名稱") || cols.Contains("電話")))
                {
                    nameCol = Math.Max(0, cols.IndexOf("門市名稱"));
                    phoneCol = cols.IndexOf("電話") is >= 0 and var p ? p : 1;
                    idCol = cols.IndexOf("Id");
                    latCol = cols.IndexOf("緯度");
                    lngCol = cols.IndexOf("經度");
                    index++;
                    continue;
                }
                index++;
                if (nameCol >= cols.Count || phoneCol >= cols.Count) continue;
                var name = cols[nameCol];
                var digits = Regex.Replace(cols[phoneCol], @"\D", "");
                if (digits.Length < 8) { skipped++; continue; }
                var pwd = digits[^8..];
                var id = idCol >= 0 && idCol < cols.Count && !string.IsNullOrWhiteSpace(cols[idCol])
                    ? cols[idCol] : $"louisa_{parsed.Count + 1:D4}";
                if (string.IsNullOrWhiteSpace(name) || !NetworkValidation.IsWpa2Passphrase(pwd)) { skipped++; continue; }
                var lat = latCol >= 0 && latCol < cols.Count ? TryParseCoord(cols[latCol]) : null;
                var lng = lngCol >= 0 && lngCol < cols.Count ? TryParseCoord(cols[lngCol]) : null;
                if (lat is null or 0 || lng is null or 0) { lat = null; lng = null; }
                parsed.Add((id, name, pwd, lat, lng));
            }
            if (parsed.Count == 0)
                throw new ArgumentException("CSV 檔案中沒有可匯入的有效門市資料。");

            var ssidHex = WifiIdentity.EncodeSsid("LouisaCoffee");
            var storesList = parsed.Select(x => new Store(x.Id, x.Name, ssidHex, [], x.Lat, x.Lng)).ToArray();
            var existing = store.Snapshot().Catalogs.SingleOrDefault(c => c.Provider == "louisa");
            var version = (existing?.Version ?? 0) + 1;
            var catalog = new StoreCatalog("louisa", version, DateTimeOffset.UtcNow.AddYears(5), storesList);
            var payload = JsonSerializer.SerializeToUtf8Bytes(catalog);

            var keyDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "IntelligentWifi");
            Directory.CreateDirectory(keyDir);
            var keyPath = Path.Combine(keyDir, "local-catalog.pem");
            using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            if (File.Exists(keyPath))
                ecdsa.ImportFromPem(await File.ReadAllTextAsync(keyPath, Encoding.UTF8));
            else
                await File.WriteAllTextAsync(keyPath, ecdsa.ExportECPrivateKeyPem(), new UTF8Encoding(false));

            var signature = ecdsa.SignData(payload, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            var publicPem = ecdsa.ExportSubjectPublicKeyInfoPem();
            var entry = providers.VerifyCatalog(payload, signature, publicPem, DateTimeOffset.UtcNow);

            monitor?.Reconfigure();
            await ExecuteAsync(() =>
            {
                store.InstallCatalog(entry);
                foreach (var item in parsed)
                    store.SaveStoreKey("louisa", item.Id, item.Password);
            });
            if (IsDisposed) return;
            RefreshData();
            monitor?.Reconfigure();
            Inform($"已成功匯入 {parsed.Count} 間合作門市與密碼！（略過 {skipped} 筆無電話資料）");
        }
        catch (ArgumentException ex) { if (!IsDisposed) Inform(ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        { if (!IsDisposed) Inform("匯入 CSV 失敗，請確認檔案格式與權限。"); }
        finally { if (!IsDisposed) Cursor = Cursors.Default; }
    }

    private void EditStoreKey()
    {
        if (StoreSelected is not { } selected) { Inform("請先從下方清單點選一間門市。"); return; }
        using var dialog = new Form
        {
            Font = Font,
            Text = "設定門市 Wi-Fi 密碼",
            StartPosition = FormStartPosition.CenterParent,
            Size = new Size(420, 190),
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MaximizeBox = false
        };
        var password = new TextBox { UseSystemPasswordChar = true, Width = 350, MaxLength = 63 };
        var save = PrimaryButton("儲存密碼", async (sender, _) =>
        {
            if (sender is Button action) action.Enabled = false;
            var enteredPassword = password.Text;
            monitor?.Reconfigure();
            var saved = await ExecuteAsync(() => store.SaveStoreKey(selected.Provider, selected.Store, enteredPassword));
            if (dialog.IsDisposed) return;
            if (saved) dialog.Close();
            else if (sender is Button retry) retry.Enabled = true;
        });
        dialog.AcceptButton = save;
        dialog.Controls.Add(Stack(new Label { Text = "輸入該門市提供的 Wi-Fi 密碼（8 至 63 字元）：", AutoSize = true },
            password, Toolbar(save, Button("清除密碼", async (_, _) =>
            {
                if (!Confirm("確定要清除所選門市的 Wi-Fi 密碼嗎？")) return;
                monitor?.Reconfigure();
                if (await ExecuteAsync(() => store.SaveStoreKey(selected.Provider, selected.Store, null)) &&
                    !dialog.IsDisposed) dialog.Close();
            }))));
        dialog.ShowDialog(this);
        monitor?.Reconfigure();
    }

    private void JoinStore()
    {
        if (!enableProviders.Checked) { Inform("請先勾選「啟用合作門市自動連網」。"); return; }
        if (StoreSelected is not { } selected) { Inform("請先選擇門市。"); return; }
        monitor?.Join(selected.Provider, selected.Store);
    }

    private async Task SavePreferencesAsync()
    {
        if (syncing) return;
        var next = new Settings(automatic.Checked, notifications.Checked, enableProviders.Checked);
        automatic.Enabled = quickAuto.Enabled = notifications.Enabled = enableProviders.Enabled = false;
        monitor?.Reconfigure();
        try
        {
            await ExecuteAsync(() => store.SetSettings(next));
            if (!IsDisposed)
            {
                RefreshData();
                monitor?.Reconfigure();
            }
        }
        finally { if (!IsDisposed) automatic.Enabled = quickAuto.Enabled = notifications.Enabled = enableProviders.Enabled = true; }
    }

    private void SaveStartup()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        try
        {
            LoginTask.Set(startup.Checked);
            key.DeleteValue(RunValue, throwOnMissingValue: false);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or
            UnauthorizedAccessException or IOException)
        {
            if (!startup.Checked) throw new ArgumentException("無法取消排程，請檢查工作排程器權限。", ex);
            key.SetValue(RunValue, $"\"{Application.ExecutablePath}\" --tray");
            Inform("工作排程器無法建立任務，已改用一般登入啟動，可能較晚執行。");
        }
    }

    private async Task ClearHistoryAsync()
    {
        if (Confirm("確定要清除所有連線紀錄與已學習的門市路由器配對嗎？") && await ExecuteAsync(store.ClearHistory) && !IsDisposed)
            RefreshData();
    }

    private void ShowDashboard()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void Launch(string uri) => Execute(() => Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true }));
    private void Exit() { exiting = true; Close(); Application.ExitThread(); }
    private void Inform(string text) => MessageBox.Show(this, text, Text, MessageBoxButtons.OK, MessageBoxIcon.Information);
    private bool Confirm(string text) => MessageBox.Show(this, text, Text, MessageBoxButtons.YesNo,
        MessageBoxIcon.Question) == DialogResult.Yes;
    private bool Execute(Action action)
    {
        try { action(); return true; }
        catch (ArgumentException ex) { Inform(ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or
            Win32Exception or JsonException) { Inform("無法完成操作。請檢查 Windows 權限、本機資料或憑證。"); }
        return false;
    }
    private async Task<bool> ExecuteAsync(Action action)
    {
        try { await Task.Run(action); return true; }
        catch (ArgumentException ex) { if (!IsDisposed) Inform(ex.Message); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or
            Win32Exception or JsonException)
        { if (!IsDisposed) Inform("無法完成操作。請檢查 Windows 權限、本機資料或憑證。"); }
        return false;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            if (monitor is not null)
            {
                monitor.Updated -= OnUpdated;
                monitor.StoreSelectionRequired -= OnStoreSelectionRequired;
            }
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            tray.Dispose();
        }
        base.Dispose(disposing);
    }

    internal static Button Button(string text, EventHandler click)
    {
        var button = new Button { Text = text, AutoSize = true, Padding = new Padding(8, 4, 8, 4) };
        button.Click += click;
        return button;
    }
    internal static Button PrimaryButton(string text, EventHandler click)
    {
        var button = new Button
        {
            Text = text,
            AutoSize = true,
            BackColor = Color.FromArgb(0, 102, 204),
            ForeColor = Color.White,
            FlatStyle = FlatStyle.Flat,
            Padding = new Padding(10, 4, 10, 4)
        };
        button.FlatAppearance.BorderSize = 0;
        button.Click += click;
        return button;
    }
    internal static FlowLayoutPanel Stack(params Control[] children)
    {
        var panel = new FlowLayoutPanel
        {
            Dock = DockStyle.Fill,
            AutoScroll = true,
            FlowDirection = FlowDirection.TopDown,
            WrapContents = false,
            Padding = new Padding(14)
        };
        panel.Controls.AddRange(children);
        return panel;
    }
    internal static FlowLayoutPanel Toolbar(params Control[] controls)
    {
        var panel = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false };
        panel.Controls.AddRange(controls);
        return panel;
    }
    private static Control WithToolbar(Control main, Control toolbar)
    {
        var panel = new Panel { Dock = DockStyle.Fill };
        main.Dock = DockStyle.Fill;
        toolbar.Dock = DockStyle.Top;
        toolbar.AutoSize = true;
        panel.Controls.Add(main);
        panel.Controls.Add(toolbar);
        return panel;
    }
    private static TabPage Tab(string title, Control body)
    {
        var tab = new TabPage(title) { BackColor = Color.White };
        tab.Controls.Add(body);
        return tab;
    }
    private static ListView List(params string[] columns)
    {
        var list = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, MultiSelect = false };
        foreach (var column in columns)
        {
            var parts = column.Split('|');
            list.Columns.Add(parts[0], int.Parse(parts[1]));
        }
        return list;
    }

    private static string StageText(Stage stage) => stage switch
    {
        Stage.Waiting => "等待 Wi-Fi 連線", Stage.Checking => "正在檢查網路", Stage.Authenticating => "背景自動登入中",
        Stage.Joining => "正在連線至門市 Wi-Fi", Stage.Verifying => "驗證網路連線中", Stage.Online => "已連線",
        Stage.ActionRequired => "需要手動操作", Stage.Failed => "連線失敗", Stage.Paused => "自動連線已暫停", _ => "待命中"
    };
    private static string ResultText(ResultCode result) => result switch
    {
        ResultCode.Verified => "連線成功", ResultCode.LinkedOnly => "已連上 Wi-Fi，但還無法連外",
        ResultCode.ManualRequired => "請點「開啟登入頁」手動完成驗證", ResultCode.MissingSecret => "尚未儲存此網路或門市的密碼",
        ResultCode.PermissionOrService => "請檢查 Wi-Fi、Windows 定位權限與 WLAN 服務",
        ResultCode.PortalRejected => "帳號密碼錯誤或登入被拒絕", ResultCode.PortalUnavailable => "無法開啟登入網頁",
        ResultCode.Unverified => "無法確認網路是否暢通", ResultCode.TimedOut => "操作逾時",
        ResultCode.JoinFailed => "無法連線至所選 Wi-Fi", ResultCode.UnknownNetwork => "尚未認識此門市路由器",
        ResultCode.PlatformError => "系統或本機資料錯誤", ResultCode.Cooldown => "請稍候兩分鐘再重試", _ => ""
    };
}