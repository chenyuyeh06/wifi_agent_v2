# 跨平台可行性與技術選型

**Fully Supported** 表示一般發行版本可透過公開 API 完成該項能力，可包含一般使用者可授予的權限。**Partially Supported** 表示受裝置狀態、設定、OS 決策或 App 執行期間限制。**Not Supported** 表示一般第三方 App 無公開、可依賴的能力。表格評估平台能力，程式交付範圍見各平台說明。

| 能力 | Windows 桌面 | Android 一般 App | iOS 一般 App |
|---|---|---|---|
| Wi-Fi 狀態事件 | Fully Supported。Native Wi-Fi ACM、IP 與電源事件 | Fully Supported。程序執行期間的 network callback | Partially Supported。活躍程序中的 `NWPathMonitor` |
| 目前 SSID／BSSID | Fully Supported。新版 Windows 需使用者允許精確位置 | Partially Supported。TransportInfo 可能受位置、權限與背景狀態遮蔽 | Partially Supported。需 Wi-Fi Information entitlement 及適用條件 |
| 讀取附近 AP | Fully Supported。Native Wi-Fi 在有權限時可查系統快取 | Partially Supported。權限、位置服務、掃描節流 | Not Supported。一般用途無掃描 API |
| 連線指定已知 WPA2 網路 | Fully Supported。Native Wi-Fi 提交請求，協商結果另驗證 | Partially Supported。Suggestion 由 OS 選擇，使用者可拒絕 | Partially Supported。Hotspot Configuration 需使用者同意，不能鎖定 BSSID |
| 判斷網際網路及 captive 狀態 | Fully Supported。NCSI 加介面限定 HTTPS 探測，入口網站偵測可能有歧義 | Fully Supported。可讀取 Wi-Fi `VALIDATED`／`CAPTIVE_PORTAL`，亦可使用該 Network 建立 socket | Partially Supported。路徑可用性與 SSID 可觀察，入口網站流程多由系統管理 |
| 授權入口網站背景 HTTPS 登入 | Fully Supported。使用者程序常駐，入口網站提供相容協定時可執行 | Partially Supported。程序存活或符合條件的工作期間 | Partially Supported。App 活躍期間或獲系統給予有限執行時間 |
| 隱藏／接管 OS 的 captive portal 視窗 | Not Supported | Not Supported | Not Supported |
| App 關閉後隨時被 Wi-Fi 事件喚醒 | Partially Supported。登入期間常駐可接事件，程序結束要恢復啟動 | Partially Supported。特定 Suggestion 事件與受限制的排程 | Not Supported。一般 App 沒有任意 Wi-Fi 事件背景喚醒能力 |
| 裝置端憑證保護 | Fully Supported。DPAPI Current User | Fully Supported。Android Keystore | Fully Supported。Keychain |

- **Windows** 使用 Native Wi-Fi ACM 與 `WlanQueryInterface`。NCSI 可能開啟瀏覽器，保留 Windows 原生行為。WebView2 的 COM 控制項需要帶訊息迴圈的 STA 執行緒，若日後加上 App 自有 WebView，應放在獨立互動視窗，背景 worker 繼續透過網路 API 執行。 [Native Wi-Fi](https://learn.microsoft.com/en-us/windows/win32/nativewifi/native-wifi-functions) · [位置權限](https://learn.microsoft.com/en-us/windows/win32/nativewifi/wi-fi-access-location-changes) · [NCSI 瀏覽器行為](https://learn.microsoft.com/en-us/troubleshoot/windows-client/networking/internet-explorer-edge-open-connect-corporate-public-network) · [WebView2 執行緒](https://learn.microsoft.com/en-us/microsoft-edge/webview2/concepts/threading-model) · [DPAPI](https://learn.microsoft.com/en-us/windows/win32/api/dpapi/nf-dpapi-cryptprotectdata)
- **Android** 採用 TransportInfo、Network Capabilities 與使用者核准的 Wi-Fi Suggestion。設定 `setIsAppInteractionRequired` 可讓符合條件的 Suggestion 在 OS 成功連線後回報。一般 app 的背景啟動 FGS 有限制，WorkManager 的排程也不等同網路事件即時喚醒。使用原生登入提示或通知，使用者開啟 Activity 後再進行互動式登入。 [網路狀態](https://developer.android.com/develop/connectivity/network-ops/reading-network-state) · [Wi-Fi Suggestion](https://developer.android.com/develop/connectivity/wifi/wifi-suggest) · [掃描節流](https://developer.android.com/develop/connectivity/wifi/wifi-scan) · [背景工作](https://developer.android.com/develop/background-work/background-tasks) · [FGS 限制](https://developer.android.com/develop/background-work/services/fgs/restrictions-bg-start) · [Keystore](https://developer.android.com/privacy-and-security/keystore)
- **iOS** 透過 `NEHotspotNetwork.FetchCurrent` 讀取符合條件的網路，以 `NEHotspotConfigurationManager` 啟動需同意的連線。背景工作由 OS 排程及限制，產品基準是 App 使用期間的重查與 iOS 原生登入提示。Hotspot Helper 需要 Apple 特殊 entitlement，不列入一般安裝能力。 [iOS Wi-Fi 概覽](https://developer.apple.com/documentation/technotes/tn3111-ios-wifi-api-overview) · [FetchCurrent 權限](https://developer.apple.com/documentation/networkextension/nehotspotnetwork/fetchcurrent%28completionhandler%3A%29) · [Hotspot Configuration](https://developer.apple.com/documentation/networkextension/nehotspotconfigurationmanager) · [背景排程](https://developer.apple.com/documentation/uikit/using-background-tasks-to-update-your-app) · [Keychain 資料保護](https://developer.apple.com/documentation/security/restricting-keychain-item-accessibility)

## 技術比較

各框架對 SSID／BSSID、連線決策、入口網站、背景排程與安全儲存的上限均受上述 OS 介面約束。選型考量是原生介面接線成本、工作器可維護性與 UI 成本，效能仍需要目標裝置實測。

| 方案 | Wi-Fi 偵測／連線、Portal、背景工作 | 憑證儲存與原生整合 | 效能與維護 |
|---|---|---|---|
| Flutter | Dart 可共用狀態與 UI，網路細節與背景生命週期需各平台 channel 或 plugin | Channel 呼叫 DPAPI、Keystore、Keychain | AOT UI，常駐核心與事件轉接仍須維護三平台 |
| React Native | JS 可共用 UI，連線與 worker 由 native module 管理 | Native module 接 vault，桌面需另維護 React Native Windows | 需考量 JS 引擎及原生模組相容性 |
| .NET MAUI | 可共享 UI，依平台接原生 Wi-Fi、WebView 和工作排程 | 可用系統綁定與 SecureStorage，仍需定義不備份、不跨裝置同步策略 | 共享 UI 多，Windows 通知區與 mobile lifecycle 仍需額外原生整合 |
| Qt | `QNetworkInformation` 提供整體 reachability，各平台 Wi-Fi 操作與工作仍需橋接 | C++ 與平台 SDK／JNI／Objective-C 互通 | 原生效能，需維護 C++、橋接、分發與授權配置 |
| 全原生 | Win32／Kotlin／Swift 最直接接平台權限與入口網站流程 | 直接調用各 vault | 原生工具鏈與效能控制，狀態機與測試需跨語言同步 |
| **.NET 共享核心＋原生介面** | C# actor、HTTP 與資料層共用，Windows WinForms，Android／iOS 各自呼叫 SDK | P/Invoke、.NET for Android、.NET for iOS 直接使用系統 vault | Windows 常駐不需嵌入 Web runtime。手機需個別維護 workload、權限及簽署流程 |

本案採用最後一項。先讓 Windows 的背景 HTTP、驗證與取消流程以標準 SDK 獨立建置，之後可使用 .NET MAUI 提供手機 UI，保留平台 adapter 對底層權限的控制。 [Flutter Platform Channels](https://docs.flutter.dev/platform-integration/platform-channels) · [React Native 平台](https://reactnative.dev/docs/out-of-tree-platforms) · [MAUI 概覽](https://learn.microsoft.com/en-us/dotnet/maui/what-is-maui) · [MAUI 安全儲存](https://learn.microsoft.com/en-us/dotnet/maui/platform-integration/storage/secure-storage) · [Qt reachability](https://doc.qt.io/qt-6/qnetworkinformation.html) · [.NET 支援週期](https://learn.microsoft.com/en-us/dotnet/core/releases-and-support)

## Louisa 參考專案

| 研究面向 | 參考實作 | 本專案設計 |
|---|---|---|
| 架構 | macOS 選單列程式、Raycast 操作入口、門市資料與發布腳本 | Windows 通知區與可替換的原生 adapter，共享 C# 決策核心 |
| 偵測 | Wi-Fi 狀態改變與每 15 秒檢查，已上網時結束流程 | OS 事件合併，啟用自動功能時每兩分鐘低頻補查，讀取 OS 快取 |
| 密碼邏輯 | 專案以公開門市欄位推導候選值，並指出沒有品牌統一的密碼規則 | Provider 僅使用門市供應或使用者依法取得的單組憑證，按門市解封 |
| 定位 | 用所在地篩出附近門市，可用路由器紀錄或手動選擇 | 受簽章的 SSID／BSSID 配對、成功紀錄、手選門市。Windows 可在本機以近期定位比對門市，不儲存使用者座標 |
| 連線 | macOS 選單列行程處理連線，Raycast 可觸發手動路徑 | Windows Native Wi-Fi 暫存 Profile 與明確目標，驗證 SSID／BSSID 和 HTTPS |
| 背景執行 | 選單列程式可隱藏及設定登入時啟動 | 使用者 session 內執行，在通知區控制啟停 |
| 儲存與更新 | 本機 JSON 學習與使用紀錄，門市資料由發布管線更新 | 受保護的憑證與限制長度的本機歷史；簽章、到期、金鑰指紋及版本驗證 |

此參考支持「現有連線優先、辨識門市、成功後記住、必要時使用者接手」的設計。路易莎模組的現場部署需要營運方授權與相符的門市目錄。 [louisa-wifi 工作流程](https://github.com/madeyexz/louisa-wifi#它是怎麼運作的) · [資料及發布說明](https://github.com/madeyexz/louisa-wifi#門市資料) · [本機資料說明](https://github.com/madeyexz/louisa-wifi#隱私)

原始碼中的 `AppDelegate` 註冊 CoreWLAN link event，`Joiner` 在序列 DispatchQueue 上工作並以 `autoQueued` 去重，`Locator` 保持 CoreLocation 的定位結果。這種「系統事件喚醒，背景單工處理」的結構直接對應本案的事件合併與單一認證工作器。 [main.swift](https://github.com/madeyexz/louisa-wifi/blob/main/app/Sources/main.swift) · [Joiner.swift](https://github.com/madeyexz/louisa-wifi/blob/main/app/Sources/Joiner.swift) · [Locator.swift](https://github.com/madeyexz/louisa-wifi/blob/main/app/Sources/Locator.swift)

參考實作使用 `SMAppService` 設定登入啟動。以 `Tracker` 定時記錄用量，週期性工作流程更新資料並觸發發行。本案將 Windows 登入啟動、認證結果及目錄更新各自保存，憑證 envelope 由系統保護。 [MenuController.swift](https://github.com/madeyexz/louisa-wifi/blob/main/app/Sources/MenuController.swift) · [Tracker.swift](https://github.com/madeyexz/louisa-wifi/blob/main/app/Sources/Tracker.swift) · [門市更新工作流程](https://github.com/madeyexz/louisa-wifi/blob/main/.github/workflows/refresh-stores.yml)
