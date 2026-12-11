# 測試與效能驗收

## 自動化

```powershell
dotnet build Wifi.slnx -c Release
dotnet run --project tests/Wifi.Tests -c Release
dotnet src/Wifi.Windows/bin/Release/net10.0-windows/Wifi.Windows.dll --native-check
```

核心測試透過模擬 Wi-Fi 介面與 HTTP handler 檢查加密儲存、Profile、簽章、版本、唯一門市比對、Portal 探測、表單與 JSON、退避、冷卻、去重、斷線取消及權限不足。測試套件也會在 `127.0.0.1` 的臨時連接埠啟動 HTTPS 入口網站，完整執行 CAPPORT 判斷、登入 GET、cookie、單次 POST 與登入後探測。TLS 測試先確認系統會拒絕測試憑證，再用只存在於測試 HTTP client 的臨時信任設定驗證 HTTPS。測試不需真實帳號、外部 Portal 或 Windows 憑證庫變更。

`--native-check` 在登入的 Windows 使用者權限下以合成值測試 DPAPI、檢查 WLAN 結構配置並讀取 WLAN snapshot。若需驗證指定介面上的公開連通性，再加 `--verify-network`。原生檢查不會修改 Wi-Fi 組態、關聯網路或提交 Portal 憑證。

## 隔離測試環境

使用實驗室自有 AP 和網關。設定一個無認證網路、一個有 captive portal 的網路、一個故障出口網路，以及一個已授權 WPA2 測試 AP。入口網站使用測試憑證與系統信任的 HTTPS，確保該網路登入前可存取這個 HTTPS 來源，並由入口網站在認證成功後為測試裝置放行外部 HTTPS。用獨立裝置記錄網關狀態，避免依賴測試中的網路傳遞結果。測試結束時清除測試 Profile 與門市密碼。

| 案例 | 操作 | 驗收條件 |
|---|---|---|
| 正確帳密 | 已儲存 Profile，執行 Form 與 JSON HTTPS 端點 | 關閉主視窗仍完成認證，端點只收到一次 POST，通過外部 HTTPS 後記錄成功 |
| 錯誤帳密 | 入口網站回覆 401／403 | 顯示拒絕、只提交一次，冷卻後手動重試可用 |
| CAPTCHA／OTP／同意 | 以測試 Portal 要求人為操作 | 顯示人工操作入口，無自動重放憑證 |
| TLS 或跨網域 | 使用不受信任的伺服器憑證，或讓回應導到另一個 origin | TLS 失敗時不送憑證。跨來源地址不收到 POST |
| Walled garden／斷線 | 區分攔截 HTTP、DNS 失效、外部 HTTPS 未放行 | 真正 Portal 可提示。完全不可達時只顯示無法驗證 |
| CAPPORT 與外部探測 | 在可存取探測端點的網路中，讓 CAPPORT 回傳 `captive: true` | 回報需登入。狀態轉為 `false` 後，再做獨立探測 |
| 連線突變 | 阻塞登入回應後切換至不同 BSSID，再切回 | 舊工作取消，別的網路無憑證傳輸。冷卻防止立即重送 |
| 網路已可用 | 有外部網路的 Ethernet／VPN，或目前 Wi-Fi 已驗證 | 不發出新的 Wi-Fi 關聯請求。確認主下載或通話不被切斷 |
| 權限不足 | Windows 拒絕位置存取、停用 WLAN 服務 | 顯示可恢復提示。恢復權限後可重新檢查 |
| 程序遭終止 | 認證開始後從工作管理員結束程式，再登入或啟動 | 原子資料可讀，冷卻有效，無憑證重放 |
| 休眠與恢復 | 登入中睡眠，恢復時切換 AP | 核對當前 SSID/BSSID，舊工作結果不歸到新網路 |
| 多 Profile | 相同 SSID 使用兩個 BSSID，各用不同測試帳號 | 確認只向對應入口網站提交與記錄，模糊時需手動介入 |
| Provider | 簽署目錄、測試已知／未知 BSSID、錯誤的 WPA2 金鑰 | 僅已授權單組憑證，只有外部連通性通過才寫入路由器配對 |
| 目錄更新 | 重新簽署遞增版號、篡改內容、換簽署金鑰、測試過期 | 接受有效的升版，拒絕篡改、換金鑰及回退，過期停止配對 |
| 行動設備 | 分別測試 Android 鎖屏／Doze／權限變更、iOS 應用程式掛起與 OS 提示 | 依 OS 能力回報等待、權限或需操作，不宣稱已完成認證 |

## 產生隔離實驗室的門市資料

只有在你管理的測試 AP 上使用以下資料。將範例 BSSID 改成測試 AP 的實際 BSSID。資料檔中只放門市識別資料，Wi-Fi 密碼透過 UI 儲存。

```json
{
  "Provider": "louisa",
  "Version": 1,
  "Expires": "2030-01-01T00:00:00Z",
  "Stores": [
    {
      "Id": "lab",
      "Name": "隔離測試 AP",
      "SsidHex": "4C6F75697361436F66666565",
      "Bssids": ["020000000042"]
    }
  ]
}
```

使用 OpenSSL 產生測試用金鑰與簽章，妥善保管私鑰。匯入時選三個檔案中的 JSON、DER 簽章與公開金鑰。

```powershell
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out lab-private.pem
openssl pkey -in lab-private.pem -pubout -out lab-public.pem
openssl dgst -sha256 -sign lab-private.pem -out stores.sig stores.json
```

## 效能門檻與測量

下列門檻用於驗收，數字須來自量測。記錄 OS、硬體、SDK／App 版本及 power mode。

| 指標 | 實驗 | 門檻 |
|---|---|---|
| UI 反應 | Portal 將 GET 或 POST 回應延遲 10 秒，同時重複切 tab、拖動視窗與開啟設定 | UI 事件 P95 ≤ 100 ms，背景工作期間無 > 250 ms UI 卡頓 |
| 接到網路事件的延遲 | 網關放行後記錄 OS 事件、第一次探測與最終狀態 | 無抖動時中位數目標 1.5 秒內開始探測，Portal 延遲另計 |
| 閒置 CPU／RAM | WPR/PerfMon 量測 Windows 關窗常駐 1 小時。再用相同網路運行 24 小時及 100 次受控 Wi-Fi 切換 | CPU 平均低於單核心 1%，程序 private bytes 目標 160 MiB 以下，24 小時成長低於 15 MiB |
| 去重／重試 | 同一關聯注入 200 個通知，拒絕認證並檢查入口網站 HTTP 量 | 只開一個認證工作、只送一次 POST。GET 最多三次 |
| 掃描與行動電力 | Windows WLAN ETW 與 Android Batterystats／iOS Instruments，比對 App 關閉和正常操作開啟各 2 小時 | App 發起 Wi-Fi 掃描為零。手機後續目標為各平台相同條件下耗電增量小於 2 個百分點 |
| 取消及資源釋放 | 入口網站掛住時切換 BSSID，重複 100 次 | 監控回報新網路，無舊工作寫入成功紀錄，socket 和 native handle 無持續成長 |

## 此次驗證範圍

Windows Release 建置零警告，16 項測試通過，包括本機 HTTPS Portal 的 TLS 信任、CAPPORT、cookie、背景等待、事件去重及登入後探測。Windows 原生診斷檢查已登入使用者下的 DPAPI 及 WLAN snapshot。Android 與 iOS 已用官方 .NET 平台參考組件做 C# 編譯檢查。正式發行驗收仍需相符的手機 SDK 和真機，以及授權 Wi-Fi 上的 Portal／Provider 與長時間效能測試。
