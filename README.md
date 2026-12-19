# 智慧 Wi-Fi 管理員

Windows MVP 在登入後常駐通知區。它接收 Wi-Fi 與 IP 狀態事件，在背景檢查目前 Wi-Fi 的網際網路連通性，並對已授權、已設定的 HTTPS 入口網站執行登入。Android 和 iOS 專案提供原生介面庫，供各自的應用程式整合。

## 開機快速連線

1. 已儲存的 Wi-Fi 由 Windows WLAN AutoConfig 處理。在 Windows 勾選該網路的「自動連線」。如需將服務設為開機自動啟動，可在系統管理員 PowerShell 執行下列指令，把範例改為現有的設定檔與介面名稱。腳本只調整指定設定檔與服務啟動類型，不讀取密碼。登入前能否連線取決於該設定檔是否可供系統使用、驅動及驗證方式。

```powershell
netsh wlan show profiles
.\Enable-EarlyWifi.ps1 -Profile "Home" -Interface "Wi-Fi"
```

2. 在固定目錄開啟新版，勾選「自動連線與背景認證」和「登入 Windows 時立即啟動」。舊版已勾選者請先取消再勾選一次。排程以目前使用者執行，沒有額外延遲，電池供電時也能執行。建立失敗時會提示並改用一般登入啟動。首次檢查立即執行，前 10 秒遇到 WLAN 尚未就緒或快取沒有目標時，每 2 秒再檢查一次。Windows 不保證與藍牙同步或早於 OneDrive。
3. 在「合作門市」匯入含門市座標的清單，確認已儲存該店授權密碼，啟用合作門市並允許 Windows 定位。CSV 欄位可用 `Id,門市名稱,電話,緯度,經度`，請使用穩定的 Id。若匯入後的密碼與店家提供的不同，請先用「設定門市密碼」更正。發行包未附真實門市清單或密碼。
4. 背景程式優先比對已知 BSSID。對未列 BSSID 的門市，偵測到對應 Wi-Fi 時最多等 3 秒取得定位，僅在定位不超過 60 秒、精度誤差不超過 100 公尺、最近店在 150 公尺內且與次近店的距離差超過兩倍誤差時自動選店。座標只在本機比對。定位與訊號無法證明基地台身分，建議優先使用含 BSSID 的目錄。無法判斷時保留人工選店。門市連線與入口網站認證需要登入後的使用者憑證。

## Windows 安裝與啟動

建議使用仍受支援且已更新的 Windows 11，並安裝最新版 **.NET 10 Desktop Runtime**。若使用原始碼建置，請安裝 **.NET 10 SDK**。 [Microsoft .NET 10 下載](https://dotnet.microsoft.com/download/dotnet/10.0)

工作區的 `artifacts/IntelligentWifi-fast.zip` 是 Windows x64 發行檔。將它解壓縮至固定目錄後執行 `Wifi.Windows.exe`。從原始碼執行的指令如下。

```powershell
dotnet build Wifi.slnx -c Release
dotnet run --project src/Wifi.Windows -c Release
```

自行產生框架相依部署目錄。

```powershell
dotnet publish src/Wifi.Windows -c Release -r win-x64 --self-contained false -o artifacts/windows
```

1. 先透過 Windows 連上你獲授權使用的 Wi-Fi。總覽若顯示權限問題，可從「偏好設定 → Windows 定位權限」允許精確位置存取，並確認 WLAN AutoConfig 正在執行。回到總覽按「檢查網路」。 [Microsoft Wi-Fi 位置權限說明](https://learn.microsoft.com/en-us/windows/win32/nativewifi/wi-fi-access-location-changes)
2. 到「網路設定 → 新增」，帶入 SSID 與 BSSID。對管理員已提供協定的入口網站，選 `Form` 或 `Json`，設定登入與提交的 HTTPS 網址、帳號欄位、密碼欄位與憑證。若管理員提供 RFC 8908 狀態 API，可填「CAPPORT HTTPS（選填）」。僅需人工登入的網路可選 `Manual`。
3. 勾選設定檔內的「自動登入此 BSSID」，並在偏好設定啟用「自動連線與背景認證」。關閉主視窗後可從通知區開回總覽。選「結束」會停止監控。
4. 「登入 Windows 時啟動」會在下一次登入啟動通知區工作器。移動或刪除發行目錄前，先取消該選項。
5. 遇到 OTP、CAPTCHA、同意條款或跨站登入時，由總覽「開啟登入頁」或 Windows 通知進入。完成後可按「檢查網路」更新狀態。

Windows 使用者資料位於 `%LOCALAPPDATA%\IntelligentWifi`。網路設定可個別移除憑證，偏好設定可清除連線紀錄與學習到的路由器配對。自動認證只會向設定的 HTTPS 入口網站提交憑證。連通性探測會連到 Google 的 HTTPS 探測端點，必要時也會使用 Microsoft Connect Test 的 HTTP 端點，內容不含帳號密碼、SSID 或 BSSID。 [Microsoft NCSI 連通性探測](https://learn.microsoft.com/en-us/windows-server/networking/ncsi/ncsi-overview)

## 門市 Provider

`Louisa Coffee` 模組已註冊。從門市營運方或你授權的管理員取得簽章目錄、公開金鑰，以及欲使用的門市 WPA2 密碼。「匯入／更新目錄」支援本機檔案與 HTTPS，並驗證簽章、版本與有效期限。選擇門市後儲存該門市提供的單組密碼。啟用 Provider 後，Windows 可在未連上 Wi-Fi、系統未偵測到其他網際網路時，辨識系統快取中的已知路由器並嘗試連線。未知路由器可手動指定門市，或從 Windows Wi-Fi 設定連線。

本專案附帶 Provider 介面、簽章驗證與測試資料產生方式。門市資料格式與測試簽章指令見 [測試指南](docs/testing.md)。

## 專案結構

```text
Wifi.slnx              Windows、核心與測試的建置入口
src/
  Wifi.Core/           狀態機、探測與 Portal Adapter、Provider、原子儲存
  Wifi.Windows/        WinForms、通知區、Native Wi-Fi、DPAPI、Windows 電源事件
  Wifi.Android/        ConnectivityManager、Wi-Fi Suggestions、Android Keystore
  Wifi.iOS/            Network.framework、Hotspot Configuration、Keychain
tests/
  Wifi.Tests/          可獨立執行的回歸測試
docs/
  feasibility.md       官方 API 可行性、技術選型、參考專案研究
  architecture.md      架構、資料模型、背景工作與開發路線
  testing.md           驗證矩陣、實機測試與效能門檻
```

## 手機模組建置

- **Android** 使用 .NET 10 SDK、`dotnet workload install android`、Microsoft 工作負載要求版本的 JDK，以及 Android SDK。安裝 Android SDK 並確認授權後，執行 `dotnet build src/Wifi.Android -p:AndroidSdkDirectory="你的 SDK 絕對路徑"`。Host 需要在可見畫面請求定位及適用的 Nearby Wi-Fi 權限，依生命週期建立與釋放 callback，並由使用者操作提交或撤除建議。 [Microsoft Android SDK 安裝指引](https://learn.microsoft.com/en-us/dotnet/android/getting-started/installation/dependencies)
- **iOS** 在有相容 Xcode 的 Mac 執行 `dotnet workload install ios`、`dotnet build src/Wifi.iOS`。Host 需簽署 Wi-Fi Information 與 Hotspot Configuration capability，並將 `src/Wifi.iOS/Wifi.entitlements` 的對應權限合併至 App。若產品選擇以位置權限取得 SSID，另需用途說明與適用的精確位置授權。 [Apple iOS Wi-Fi API 概覽](https://developer.apple.com/documentation/technotes/tn3111-ios-wifi-api-overview)

Android／iOS adapter 已對官方參考組件完成 C# 編譯檢查，APK、IPA、簽署權限與實機生命週期整合仍在後續里程碑。

## 驗證

```powershell
dotnet run --project tests/Wifi.Tests -c Release
dotnet src/Wifi.Windows/bin/Release/net10.0-windows10.0.19041.0/Wifi.Windows.dll --native-check
```

更多情境、現場驗收與效能測量方式見 [測試指南](docs/testing.md)。平台能力與設計細節見 [可行性分析](docs/feasibility.md) 與 [系統架構](docs/architecture.md)。
