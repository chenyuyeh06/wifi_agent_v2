using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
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
    private readonly Label current = new() { AutoSize = true };
    private readonly Label last = new() { AutoSize = true };
    private readonly CheckBox automatic = new() { Text = "啟用自動連線與背景認證", AutoSize = true };
    private readonly CheckBox notifications = new() { Text = "認證結果及人工操作通知", AutoSize = true };
    private readonly CheckBox startup = new() { Text = "登入 Windows 時啟動", AutoSize = true };
    private readonly CheckBox enableProviders = new() { Text = "啟用門市 Provider", AutoSize = true };
    private readonly ListView profiles = List("Wi-Fi|200", "BSSID|140", "登入方式|130", "自動|75");
    private readonly ListView stores = List("Provider|145", "門市|235", "版本|75", "到期日|120");
    private readonly ListView history = List("時間|145", "Wi-Fi|160", "方式|150", "結果|215", "耗時 (ms)|85");
    private WifiMonitor? monitor;
    private bool syncing, exiting;
    private Status? previousNotification;

    public Dashboard(StateStore store, ProviderRegistry providers)
    {
        this.store = store;
        this.providers = providers;
        Text = "智慧 Wi-Fi 管理員";
        StartPosition = FormStartPosition.CenterScreen;
        ClientSize = new Size(880, 500);
        MinimumSize = new Size(775, 420);

        var menu = new ContextMenuStrip();
        menu.Items.Add("開啟管理員", null, (_, _) => ShowDashboard());
        menu.Items.Add("檢查網路", null, (_, _) => monitor?.Signal());
        menu.Items.Add("結束", null, (_, _) => Exit());
        tray = new NotifyIcon { Icon = SystemIcons.Application, Text = "智慧 Wi-Fi", Visible = true, ContextMenuStrip = menu };
        tray.DoubleClick += (_, _) => ShowDashboard();
        tray.BalloonTipClicked += (_, _) => ShowDashboard();
        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(Tab("總覽", Stack(current, last, Toolbar(
            Button("檢查網路", (_, _) => monitor?.Signal()),
            Button("重新登入", (_, _) => RetryCurrent()),
            Button("開啟登入頁", (_, _) => OpenPortal()),
            Button("Wi-Fi 設定", (_, _) => Launch("ms-settings:network-wifi"))))));
        tabs.TabPages.Add(Tab("網路設定", WithToolbar(profiles, Toolbar(
            Button("新增", async (_, _) => await EditProfileAsync(null)),
            Button("編輯", async (_, _) => { if (ProfileSelected is { } p) await EditProfileAsync(p); }),
            Button("刪除", async (_, _) => await DeleteProfileAsync())))));
        tabs.TabPages.Add(Tab("門市 Provider", WithToolbar(stores, Stack(enableProviders,
            Toolbar(Button("匯入／更新目錄", ImportCatalog), Button("設定門市密碼", (_, _) => EditStoreKey()),
                Button("連線至所選門市", (_, _) => JoinStore()))))));
        tabs.TabPages.Add(Tab("連線紀錄", history));
        tabs.TabPages.Add(Tab("偏好設定", Stack(automatic, notifications, startup,
            new Label { Text = "關閉視窗後，背景監控繼續在通知區執行。", AutoSize = true },
            Button("Windows 定位權限", (_, _) => Launch("ms-settings:privacy-location")),
            Button("清除紀錄與路由器配對", async (_, _) => await ClearHistoryAsync()))));
        Controls.Add(tabs);
        automatic.CheckedChanged += async (_, _) => await SavePreferencesAsync();
        notifications.CheckedChanged += async (_, _) => await SavePreferencesAsync();
        enableProviders.CheckedChanged += async (_, _) => await SavePreferencesAsync();
        startup.CheckedChanged += (_, _) => { if (!syncing) Execute(SaveStartup); };
        profiles.DoubleClick += async (_, _) => { if (ProfileSelected is { } p) await EditProfileAsync(p); };
        FormClosing += (_, args) =>
        {
            if (exiting || args.CloseReason == CloseReason.WindowsShutDown) { Application.ExitThread(); return; }
            args.Cancel = true;
            Hide();
        };
        RefreshData();
    }

    public void Attach(WifiMonitor value)
    {
        _ = Handle;
        monitor = value;
        monitor.Updated += OnUpdated;
        RenderStatus(value.Current);
    }

    private void OnUpdated(Status status)
    {
        if (IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(() => RenderStatus(status)); }
        catch (InvalidOperationException) { }
    }

    private void RenderStatus(Status state)
    {
        current.Text = $"Wi-Fi　{state.Network?.Name ?? "—"}\n" +
            $"BSSID　{state.Network?.Bssid ?? "—"}\n" +
            $"網際網路　{InternetText(state.Internet)}\n" +
            $"自動連線　{(store.ReadSettings().Automatic ? "已啟用" : "已停用")}\n" +
            $"狀態　{StageText(state.Stage)}　{ResultText(state.Result)}";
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
            enableProviders.Checked = data.Settings.Providers;
            notifications.Checked = data.Settings.Notifications;
            using var key = Registry.CurrentUser.OpenSubKey(RunKey);
            startup.Checked = key?.GetValue(RunValue) is string;
        }
        finally { syncing = false; }

        var previous = ProfileSelected?.Id;
        profiles.Items.Clear();
        foreach (var p in data.Profiles.OrderBy(p => p.SsidHex).ThenBy(p => p.Bssid))
        {
            var name = new WifiIdentity(p.SsidHex, p.Bssid, "").Name;
            var item = new ListViewItem([name, p.Bssid ?? "—", p.Kind.ToString(), p.Automatic ? "啟用" : "停用"]) { Tag = p };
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
                stores.Items.Add(new ListViewItem([module.DisplayName, "尚無已簽署的門市目錄", "—", "—"]));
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
        last.Text = first is null ? "最近一次登入：尚無紀錄" :
            $"最近一次登入：{first.Time.ToLocalTime():MM-dd HH:mm}　{first.Ssid}　{ResultText(first.Result)}";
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
        if (ProfileSelected is not { } profile || !Confirm("刪除所選網路設定與憑證？")) return;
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
        else Inform("請先建立目前 Wi-Fi 的自動登入設定，或選擇開啟登入頁。");
    }

    private void OpenPortal()
    {
        if (CurrentProfile()?.LoginUrl is { } address) Execute(() => Launch(NetworkValidation.Https(address).AbsoluteUri));
        else Launch("ms-settings:network-wifi");
    }

    private void ImportCatalog(object? sender, EventArgs args)
    {
        using var dialog = new CatalogEditor(providers, store);
        if (dialog.ShowDialog(this) != DialogResult.OK) return;
        monitor?.Reconfigure();
        RefreshData();
    }

    private void EditStoreKey()
    {
        if (StoreSelected is not { } selected) { Inform("請先選擇門市。"); return; }
        using var dialog = new Form { Text = "門市 Wi-Fi 密碼", StartPosition = FormStartPosition.CenterParent,
            Size = new Size(410, 180), FormBorderStyle = FormBorderStyle.FixedDialog, MaximizeBox = false };
        var password = new TextBox { UseSystemPasswordChar = true, Width = 340, MaxLength = 63 };
        var save = Button("儲存", async (sender, _) =>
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
        dialog.Controls.Add(Stack(new Label { Text = "輸入門市提供且允許使用的 WPA2 Wi-Fi 密碼", AutoSize = true },
            password, Toolbar(save, Button("刪除門市憑證", async (_, _) =>
            {
                if (!Confirm("刪除所選門市的 Wi-Fi 密碼？")) return;
                monitor?.Reconfigure();
                if (await ExecuteAsync(() => store.SaveStoreKey(selected.Provider, selected.Store, null)) &&
                    !dialog.IsDisposed) dialog.Close();
            }))));
        dialog.ShowDialog(this);
        monitor?.Reconfigure();
    }

    private void JoinStore()
    {
        if (!enableProviders.Checked) { Inform("請先啟用門市 Provider。"); return; }
        if (StoreSelected is not { } selected) { Inform("請先選擇門市。"); return; }
        monitor?.Join(selected.Provider, selected.Store);
    }

    private async Task SavePreferencesAsync()
    {
        if (syncing) return;
        var next = new Settings(automatic.Checked, notifications.Checked, enableProviders.Checked);
        automatic.Enabled = notifications.Enabled = enableProviders.Enabled = false;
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
        finally { if (!IsDisposed) automatic.Enabled = notifications.Enabled = enableProviders.Enabled = true; }
    }

    private void SaveStartup()
    {
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (startup.Checked) key.SetValue(RunValue, $"\"{Application.ExecutablePath}\" --tray");
        else key.DeleteValue(RunValue, throwOnMissingValue: false);
    }

    private async Task ClearHistoryAsync()
    {
        if (Confirm("清除連線紀錄及已學習的路由器配對？") && await ExecuteAsync(store.ClearHistory) && !IsDisposed)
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
            if (monitor is not null) monitor.Updated -= OnUpdated;
            tray.Visible = false;
            tray.ContextMenuStrip?.Dispose();
            tray.Dispose();
        }
        base.Dispose(disposing);
    }

    internal static Button Button(string text, EventHandler click)
    {
        var button = new Button { Text = text, AutoSize = true };
        button.Click += click;
        return button;
    }
    internal static FlowLayoutPanel Stack(params Control[] children)
    {
        var panel = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
            WrapContents = false, Padding = new Padding(12) };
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
        var tab = new TabPage(title);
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

    private static string InternetText(InternetState state) => state switch
    {
        InternetState.Online => "已驗證可用", InternetState.Captive => "偵測到入口網站",
        InternetState.Unverified => "無法驗證", _ => "尚未確認"
    };
    private static string StageText(Stage stage) => stage switch
    {
        Stage.Waiting => "等待 Wi-Fi", Stage.Checking => "檢測中", Stage.Authenticating => "背景認證中",
        Stage.Joining => "連線中", Stage.Verifying => "驗證網際網路", Stage.Online => "已連線",
        Stage.ActionRequired => "需要操作", Stage.Failed => "失敗", Stage.Paused => "自動連線已暫停", _ => "閒置"
    };
    private static string ResultText(ResultCode result) => result switch
    {
        ResultCode.Verified => "連線成功", ResultCode.LinkedOnly => "已連 Wi-Fi，網際網路尚未驗證",
        ResultCode.ManualRequired => "請使用 Wi-Fi 登入頁或完成驗證", ResultCode.MissingSecret => "請儲存所需憑證",
        ResultCode.PermissionOrService => "請檢查 Wi-Fi、Windows 定位權限與 WLAN 服務",
        ResultCode.PortalRejected => "入口網站拒絕登入", ResultCode.PortalUnavailable => "入口網站目前無法連線",
        ResultCode.Unverified => "無法確認網際網路連線", ResultCode.TimedOut => "操作逾時",
        ResultCode.JoinFailed => "無法連線至所選 Wi-Fi", ResultCode.UnknownNetwork => "沒有唯一可用的門市路由器",
        ResultCode.PlatformError => "系統或本機資料錯誤", ResultCode.Cooldown => "請稍候兩分鐘再重試", _ => ""
    };
}
