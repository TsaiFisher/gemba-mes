# 對外連線清單：系統會連到哪裡、送出什麼

給客戶 IT 設定防火牆、評估資料外流風險用。**這份是完整清單**：產品程式裡每一個建立對外連線的位置都登錄在文末的機器可讀區塊，
新增連線點而沒登錄，建置就會失敗（一致性規則 R45）。授權相關連線的細節另見 [LICENSING.md](../LICENSING.md)。

> 資料庫（PostgreSQL）連線是系統本身的一部分，不列在這裡。
> 使用者的瀏覽器連到本系統，以及瀏覽器載入的字型、樣式、腳本，全部來自本系統自己（頁面沒有引用任何 CDN）。
> 沒有外部遙測、錯誤回報或分析服務；系統沒有寄送電子郵件的功能。

## 1. 連線點一覽

方向一律是**本系統主動連出**（HTTPS 或 HTTP 請求）；外部沒有任何連線需要連進本系統。

| 代碼 | 連到哪裡 | 埠 | 什麼時候連 | 送出什麼 | 預設 | 斷了會怎樣 | 怎麼關 | 怎麼換 |
|---|---|---|---|---|---|---|---|---|
| `inference` | 你設定的推論主機（Ollama），`Features:QaAssistant:OllamaUrl`，預設 `http://localhost:11434` | 你設定的埠（預設 11434） | 使用 AI 功能時（手冊問答、自然語言查詢、索引重建） | 手冊問答：提問原文與手冊片段。自然語言查詢：另含營運資料，**只送本機或信任主機清單內的主機**（`TrustedInferenceHosts`） | 關（`Features:QaAssistant:Enabled=false`） | AI 功能停用並顯示提示，其他功能不受影響 | `Features:QaAssistant:Enabled=false` | 改 `OllamaUrl`。推論主機若不在本機或內網，手冊問答的提問與手冊片段會送到那台主機 |
| `license-sunset` | `raw.githubusercontent.com`（作者公開的終止聲明檔） | 443 | 每天一次 | 不送資料，只讀取公開檔案 | 開 | 視為沒有終止聲明，不影響任何功能 | 無法連外時不必處理；終止聲明也可由管理人員手動放到本機（見 LICENSING.md） | `License:SunsetUrl` |
| `license-lease` | 授權伺服器（`license.gemba-mes.workers.dev`）；伺服器清單由 `raw.githubusercontent.com` 上以根金鑰簽章的檔案提供 | 443 | 只在虛擬機／容器授權、且設為自動確認時，每天一次 | 見 LICENSING.md〈系統會連到哪裡、送出什麼〉 | **系統本身不連**（`License:Transport=relay`：由管理員的瀏覽器代為確認） | 依授權文件 | 維持 `relay` | `License:Transport=direct` 才由系統自動連線 |
| `license-crl` | 你設定的撤銷清單網址 | 443 | 啟用時定期讀取 | 不送資料，只讀取 | 關（`License:Crl:Enabled=false`） | 預設關閉，不影響 | `License:Crl:Enabled=false` | `License:Crl:Url` |
| `web-push` | 瀏覽器廠商的推播服務：`fcm.googleapis.com`（Google）、`updates.push.services.mozilla.com`（Mozilla）、`web.push.apple.com`（Apple）、`*.notify.windows.com`（Microsoft） | 443 | 有通知要送時（簽核、交期預估、備料提醒、自動下工等） | 通知內容（含單據類型與單號），以端對端加密送出（RFC 8291），推播服務看不到內容，但看得到送達時間、次數與裝置端點 | 使用者在手機上開啟通知才會送 | 收不到推播，其他功能正常 | 使用者不開啟通知；或防火牆不放行 | **不可替換**：Web Push 標準規定由瀏覽器廠商的服務送達（見下方〈推播的限制〉）。允許的服務網域可用 `WebPush:AllowedEndpointHosts` 收窄 |
| `security-alert` | 你設定的 webhook，`Security:AlertWebhookUrl` | 你設定的埠 | 高嚴重度資安事件發生時（例如登入暴力破解） | 事件類型、說明、來源 IP、時間 | 關（未設定網址就不連） | 只剩日誌 | 不設定網址 | 改網址 |
| `model-download` | Ollama 模型倉庫（`registry.ollama.ai`） | 443 | **只在安裝或換模型時**，由推論主機上的安裝腳本下載 | 不送業務資料（下載模型檔） | 不適用（系統執行時不連） | 安裝時下載失敗；已安裝的模型照常運作 | 改用離線匯入 | 離線匯入，見 [remote-inference-host.md](remote-inference-host.md)〈離線匯入模型〉；可用哪些模型見 [model-allowlist.md](model-allowlist.md) |

## 2. 推播的限制

- 推播一定經過瀏覽器廠商的推播服務，這是 Web Push 標準的設計，伺服器不能指定別的服務。
- 應用程式主機必須能直接連到上表的推播網域 443 埠；**不支援經代理送出**（防止被利用去連內網，見 [mobile-device-security.md](mobile-device-security.md)）。
- 無法連外，或規定對外一律經代理的廠區，**收不到推播**；待辦事項請看各自的清單（例如「待我簽核」），其他功能都正常。

## 3. 業務不依賴這些連線

上表每一個連線點都是輔助功能。任何一個斷線，生產、庫存、採購、銷售、帳務的作業與過帳都照常完成。
這一點由端到端流程測試守住：推論、推播、資安警示（以及日後新增、經同一套 HTTP 機制的連線）全部連線失敗時，採購到付款、入帳的流程測試仍須通過。

## 4. 日後會新增的連線點

以下功能已完成設計、尚未實作；實作時會加進上表與機器可讀區塊（規則會擋）：

- 產品護照推送到你自選的外部網站空間（只送公開欄位；不能連外時改匯出護照包手動上傳）。
- 稽核日誌的第三方時戳（選用、預設關閉，只送雜湊值）。
- 現場語音的辨識服務（本機或信任主機，與推論共用同一道出境閘門）。

## 5. 機器可讀區塊（一致性規則 R45 比對用）

每一行：連線點代碼 | 檔案 | 寫法 | 次數。「寫法」是程式裡建立連線的那一段（去掉註解後比對）。
程式多出沒登錄的寫法、次數變多或變少、清單裡有而程式已經沒有，建置都會失敗。

<!-- outbound-registry:begin -->
```text
inference      | Modules/QA/QAModule.cs                    | AddHttpClient(OllamaClient.HttpClientName) | 1
inference      | Modules/QA/Services/OllamaClient.cs       | .CreateClient(HttpClientName)              | 1
license-sunset | Program.cs                                | AddHttpClient<LicenseSunsetChecker>        | 1
license-lease  | Program.cs                                | AddHttpClient<LeaseRenewer>                | 1
license-crl    | Services/LicenseCrlService.cs             | new HttpClient                             | 2
web-push       | Services/PushEndpointPolicy.cs            | new SocketsHttpHandler                     | 1
web-push       | Services/PushEndpointPolicy.cs            | new Socket                                 | 1
web-push       | Services/PushNotificationService.cs       | .CreateClient()                            | 1
security-alert | Program.cs                                | AddHttpClient()                            | 1
security-alert | Services/Security/SecurityAlertService.cs | .CreateClient("security-alert")            | 1
```
<!-- outbound-registry:end -->
