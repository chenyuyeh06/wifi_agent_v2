# 系統架構

## 模組與部署

```mermaid
flowchart LR
    UI["Windows WinForms 與通知區"] -->|設定或明確使用者操作| Worker["共享 Monitor worker"]
    Worker -->|狀態與結果| UI
    Native["Native Wi-Fi／IP／電源事件"] --> Worker
    Worker --> Network["IWifiPlatform"]
    Worker --> Probe["IConnectivityProbe"]
    Worker --> Portal["IPortalAdapter"]
    Worker --> Providers["ProviderRegistry"]
    Worker --> Storage["StateStore"]
    UI --> Storage
    Storage --> Secret["ISecretProtector"]
    Network --> Windows["Windows Native Wi-Fi 與 Wi-Fi 限定 socket"]
    Network -.-> Android["Android ConnectivityManager 與 Network socket"]
    Secret --> OS["DPAPI／Android Keystore／iOS Keychain"]
    IOS["iOS 路徑觀察與使用者確認的組態介面"] -.-> UIHost["後續 iOS Host"]
```

| 領域 | Core | Windows | Android／iOS 原生模組 |
|---|---|---|---|
| 網路分類與驗證 | 狀態、連通性探測、決策、驗證與退避 | Wi-Fi 連線介面綁定，系統連線保護，電源事件 | Android Network 與 Capability。iOS 路徑及 SSID 觀察 |
| 認證 | 設定配對、HTTPS Adapter、門市資料與簽章 | 隔離每次 HTTP cookie，使用者開啟互動入口 | Android 可在活躍 Host 重用核心，iOS 先採系統流程與前景操作 |
| 背景／通知 | 有界事件訊號、取消、狀態發布 | 使用者 session 通知區、可選登入啟動 | Host 需依平台實作 Activity／Scene、OS 排程和通知 |
| 資料 | 跨平台型別、版本、原子保存 | 使用者本機資料目錄與 DPAPI | 待接入 Host 本機資料目錄，原生 Keystore／Keychain protector 已提供 |

Windows 將 GUI 與工作器放在一個使用者程序中，由 `Task.Run` 與非同步 socket I/O 分隔，UI 用 `BeginInvoke` 更新。通知區常駐與 DPAPI 共用已登入的使用者身分。單一資料目錄的獨佔 lock 使多個 App 執行個體無法成為並行寫入者。手機原生介面庫獨立建置，Windows 方案可由不用 mobile workload 的 Windows SDK 編譯。

## 網路監控

```mermaid
flowchart TD
    Event["啟動、OS 事件、手動檢查、低頻補查"] --> Snapshot["合併訊號，讀取目前 Wi-Fi"]
    Snapshot --> Valid{"Wi-Fi 狀態可判讀？"}
    Valid -->|否| Unknown["權限／服務提示"]
    Valid -->|已關聯| Probe["限定 Wi-Fi 的探測"]
    Probe -->|HTTPS 驗證成功| Healthy["回報上線"]
    Probe -->|入口網站訊號| Profile{"有匹配的 Portal Profile？"}
    Probe -->|其他失敗| Offline["回報網際網路無法驗證"]
    Profile -->|有並允許登入| A["System A"]
    Profile -->|需人工| Portal["顯示入口網站操作"]
    Valid -->|無 Wi-Fi| Other{"Windows 回報其他網際網路？"}
    Other -->|是| Healthy
    Other -->|否| Provider{"Provider 已啟用且資料可用？"}
    Provider -->|是| B["System B"]
    Provider -->|否| Wait["等待網路"]
```

- Windows 優先接收 Native Wi-Fi ACM 與 IP 事件。啟用自動功能期間，每 120 秒補一次事件，處理平台通知遺失、入口網站認證過期或 OS 快取更新。Windows 讀取 Provider 的 BSS cache，不發出主動掃描要求。
- 應用程式在同一個 worker 上序列化評估與登入，首次立即評估，後續以 650 ms 合併事件，事件佇列最多一筆。已有 Wi-Fi 關聯時，不主動切換基地台。Windows OS 回報其他 Internet 連線時，也不發送 Provider 連線請求。
- Windows 將 TCP socket 限定在指定 Wi-Fi 介面，DNS 使用系統 resolver，HTTPS 使用標準 OS 信任鏈。VPN、代理專用網路、阻擋公共 probe 的網路或允許 probe 進入的 walled garden，仍可能影響連通性判斷。Windows NLM 也是作業系統的狀態提示。 [Windows IPv4 socket options](https://learn.microsoft.com/en-us/windows/win32/winsock/ipproto-ip-socket-options) · [Windows IPv6 socket options](https://learn.microsoft.com/en-us/windows/win32/winsock/ipproto-ipv6-socket-options) · [NCSI](https://learn.microsoft.com/en-us/windows-server/networking/ncsi/ncsi-overview)
- 設定檔可選填網路管理員提供的 RFC 8908 CAPPORT HTTPS 網址。App 透過相同 Wi-Fi 發出匿名 GET，在登入前與登入後讀取 `captive`。當 API 回報 `true` 時，即使公開探測端點在允許清單中也會顯示需要登入。`false` 仍需要外部 HTTPS 探測成功。API 不可用時，以 HTTPS 可用性與 HTTP 入口網站訊號判斷。自動發現 CAPPORT URI 的 DHCP／RA 整合列入後續開發。 [RFC 8908 API](https://www.rfc-editor.org/rfc/rfc8908) · [RFC 8910 發現](https://www.rfc-editor.org/rfc/rfc8910)

## 認證與背景工作

```mermaid
sequenceDiagram
    participant OS as OS 或 UI
    participant W as Monitor worker
    participant S as 本機儲存
    participant A as Portal Adapter 或 Wi-Fi API
    participant P as Wi-Fi 連通性探測
    OS->>W: 狀態事件或使用者明確操作
    W->>P: 先檢查連通性與路由
    W->>S: 匹配設定及授權後讀取憑證，寫入冷卻保留
    alt System A
        W->>A: HTTPS GET，建立本次 cookie session
        Note over W,A: GET 短暫錯誤可退避。POST 僅一次
        W->>A: 由同來源 HTTPS 提交表單或 JSON
    else System B
        W->>A: 送出單組已取得授權的 WPA2 憑證
        A-->>W: 回報實際 SSID 和 BSSID
    end
    W->>P: 再確認同一 Wi-Fi 及 HTTPS 連通性
    W->>S: 原子寫入結果與已驗證的配對
    W-->>OS: 狀態、通知或人工操作入口
```

### System A

`Form` 支援以明確欄位名稱提交 URL-encoded 帳號密碼，`Json` 支援以 JSON 字串欄位提交。兩者先 GET 設定的 HTTPS 登入 URL，接受本次 session 的 cookie，POST 送往同 scheme、host 與 port 的已設定 URL。HTTP handler 禁用自動跟隨重新導向。CAPPORT 狀態回應中的 URL 不作為憑證提交地址。重設網路、BSSID、Adapter 或入口網站 URL 會清除舊的對應憑證，除非同次編輯提供新憑證。自動執行必須有使用者選擇、BSSID 匹配，並且偵測到 captive 訊號。SSIDs 和 BSSIDs 是設定配對提示，Portal 身分驗證由 TLS 提供。

登入 GET 最多三次，間隔 500 ms、1 秒。提交憑證只送一次，省略重送可能已生效的 POST。入口網站回覆成功後，在相同網路上最多探測三次，間隔 1 秒、2 秒。工作預算為 35 秒。要處理 CSRF、瀏覽器執行的 JavaScript、SSO、OTP、CAPTCHA 或同意條款，主程式可開啟已設定的登入頁，或使用系統提示。可在 `IPortalAdapter` 定義其他經入口網站營運方支援的登入協定。

### System B

`IStoreProvider` 提供店家模組 ID、顯示名稱、合法 SSID 範圍。要加入新 Provider，實作介面、註冊模組並發布經授權簽署的門市目錄。目錄以 ECDSA P-256／SHA-256 DER 簽章驗證原始 JSON bytes，首次匯入由使用者提供信任金鑰，後續版本固定該金鑰指紋並遞增版號。維護者可從 HTTPS 或本機檔案匯入，新舊門市按穩定 ID 對應。目錄完全獨立於本機憑證。

優先比對目錄 BSSID 或先前驗證的配對，有多個目標時優先採用較強訊號。未指定 BSSID 的門市可依近期定位選定或手動指定，排除已屬其他門市的基地台。模糊或未知配對可交給 Windows Wi-Fi 設定。Windows 顯式提供期望 BSSID，從 OS 讀回實際 SSID/BSSID，再驗證 HTTPS。只有網際網路驗證成功才學習，僅完成 Wi-Fi 關聯則回報「已連 Wi-Fi，網際網路尚未驗證」。整體請求預算 45 秒，其中 Native Wi-Fi 非同步接受請求後有最多約 18 秒的有界等待。 [Windows 連線參數](https://learn.microsoft.com/windows/win32/api/wlanapi/ns-wlanapi-wlan_connection_parameters)

### 取消與復原

| 情況 | 行為 |
|---|---|
| 連線中斷、BSSID 改變 | 活躍 Portal worker 重新讀取實際關聯並取消舊工作，探測前後再確認身分 |
| 設定改變、停止 | 取消目前工作，重新讀取設定後排程；停止時解除事件訂閱與釋放資源 |
| 休眠／恢復 | Suspend 使 Windows adapter 視為暫不可用，Resume 後重新取樣 |
| 程序被終止 | 不恢復已提交的請求，下一次啟動從狀態快照和冷卻紀錄評估 |
| OS 已收到 Wi-Fi 請求 | 可以取消應用程式等待。Wi-Fi 協商由 OS 管理 |
| 重複事件 | 同一 captive episode 只自動嘗試一次，已驗證可上網後允許下一次事件。登入/Profile 及 Provider 連線保留冷卻兩分鐘 |

## 資料模型

Windows 持久層使用版本化 JSON，而非服務端資料庫。單寫入者鎖保護修改，先寫同目錄暫存檔、flush 至磁碟，再原子替換。設定與保護後的憑證同次提交。讀取者取得已提交的快照。

| 實體 | 鍵與欄位 | 保存規則 |
|---|---|---|
| `PortalProfile` | UUID，原始 SSID 的十六進位 bytes，BSSID，Adapter，HTTPS URLs，選填 CAPPORT URL，欄位名，自動狀態 | 可新增、編輯、刪除。相同 SSID／BSSID 組合唯一 |
| `Secrets` | `portal/<id>` 或 `provider/<id>/<store>` | DPAPI Current User／Keystore AES-GCM／Keychain 裝置專用 AES-GCM key，綁定用途。只保存加密 envelope |
| `StoreCatalog` | Provider、版本、到期日、門市 ID、名稱、SSID、BSSID、簽署金鑰指紋 | 來源簽章驗證，過期時停用，升版時汰除不相容配對 |
| `LearnedAccessPoint` | Provider／BSSID、SSID、門市 ID、驗證時間 | 最多 1,000 筆，只存已成功驗證的配對 |
| `HistoryEntry` | 時間、SSID 顯示名、方法、結果碼、毫秒數 | 最多 500 筆，不儲存原始 HTTP、URL 或憑證 |
| `AuthReservation` | 工作鍵、冷卻到期 | 原子寫入，繼續執行前查重，寫入時清除到期項目 |
| `Settings` | 全域自動、通知、Provider 啟用 | 僅存本機，Windows 登入啟動由 HKCU 設定 |

Windows 不寫入持久 WLAN profile，傳給 OS 的暫存連線資料僅在提交時存在。iOS protector 使用不可同步遷移的 Keychain 項目，Android protector 使用 Android Keystore。手機 Host 應將本機資料檔放於不納入備份的位置，依 App 生命週期持有 monitor／權限。 [Windows Temporary Profile](https://learn.microsoft.com/en-us/windows/win32/api/wlanapi/nf-wlanapi-wlansavetemporaryprofile) · [Android Keystore](https://developer.android.com/privacy-and-security/keystore) · [iOS Keychain](https://developer.apple.com/documentation/security/restricting-keychain-item-accessibility)

## 後續開發路線

1. **Windows 發行驗收**。在隔離的入口網站、實際 Wi-Fi 網卡和受支援的 Windows 版本完成測試矩陣。加入簽署安裝包與發行更新流程，驗證長時間常駐及多介面行為。
2. **擴充受託 Portal 與 Provider**。加上 RFC 8910 CAPPORT URI 發現及營運方支援的 CSRF／SSO Adapter。若要用 WebView2，使用獨立 STA、互動模式與 origin allowlist。營運方簽署門市資料、驗證實地路由器變動，再導入規則撤銷與簽署金鑰輪替。
3. **Android Host**。加入授權 UI、Suggestion 與後連線事件、釋放 callback，依 OS 可用期限執行 Worker，支援點通知交接至原生登入。用真機確認 permission redaction、Wi-Fi socket 綁定、Doze 與冷啟動。
4. **iOS Host**。完成 Xcode 簽署、capability、Scene 前景刷新、使用者同意的 Hotspot Configuration 與原生登入流程。視發行需求評估有限的 BGTasks 與可驗證的 Wi-Fi transport。
5. **維護與觀測**。建立每平台 CI 與產品效能基準。評估本機加密匯出、SQLite 移轉與更細緻的狀態診斷，在驗證後逐步發布。
