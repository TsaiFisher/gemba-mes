# 技術決策索引

這套系統有不少「看起來可以更現代、更簡單」的地方，其實是試過、量過之後才定下來的。
**重構之前先查這一頁**：每一條都指向寫下完整理由的原文（多數附實測數字或踩過的坑）。
這裡只放一句話摘要，理由以原文為準；兩者不一致時改這一頁，不要改原文去配合。

新增決策時，把完整理由寫在它所屬的規格或文件裡，再到這裡加一列。
不另外開一套 ADR 目錄：決策和它約束的規格放在一起，改規格的人才看得到。

## 架構與前端

| 決策 | 一句話理由 | 原文 |
|---|---|---|
| 手機端用**原生 JavaScript**，不用 Vite／Vue 等框架與建置工具 | 與桌機既有架構一致，前端直接放在 `wwwroot/mobile/`、共用同一個 ASP.NET Core 主機 | [mobile-pwa.md〈架構決策〉](.claude/specifications/mobile-pwa.md)、§11.4 |
| 手機與桌機共用 **Cookie 認證**，不引入 JWT | Cookie 隨請求自動帶上、sliding expiration 自動續期；JWT 方案下離線補送遇到權杖過期是致命缺陷，Cookie 方案沒有這個問題。日後若需要長時間（> 1 小時）離線，原文保留了評估 JWT＋RefreshToken 的路 | [mobile-pwa.md〈架構決策〉](.claude/specifications/mobile-pwa.md)、[MOBILE-ARCHITECTURE.md](MOBILE-ARCHITECTURE.md) |
| 手機版是**斷線保護，不是離線作業**：讀取一律要連線，佇列只保護「送出那幾秒剛好斷線」 | 2026-10 實機驗收後確認真正的離線作業是中大型專案；拿舊資料頂替比顯示「需要連線」更容易誤事 | [mobile-pwa.md §5.0](.claude/specifications/mobile-pwa.md) |
| 客製功能一律走 **`IAppModule` 與 `partial ApplicationDbContext`**，不改核心檔 | 讓部署專案跟上核心更新時零衝突 | [CLAUDE.md〈零衝突模組架構〉](CLAUDE.md)、[SYNCING.md](SYNCING.md) |
| **建置期一致性框架**（ConventionTests，R0–R14＋Cx）：違反專案慣例就讓建置變紅 | 漏登錄選單、漏驗證訊息、漏多語這類遺漏在執行時是「看起來好了、其實沒接上」，只有建置期擋得住 | [consistency-framework.md](.claude/specifications/consistency-framework.md) |

## 資料與並發

| 決策 | 一句話理由 | 原文 |
|---|---|---|
| 樂觀鎖一律用 PostgreSQL **`xmin`**，不用 `[Timestamp] byte[] RowVersion` | 後者是 SQL Server 的做法，在 PostgreSQL 上不會自動遞增，樂觀鎖形同失效（專案早期踩過） | [ord-module.md §13](.claude/specifications/ord-module.md)、[inventory.md](.claude/specifications/inventory.md) |
| 拋轉 ERP 時**不改單據金額**，也不「以 ERP 為準」自動覆寫 | 自動覆寫會讓 MES 的總帳與子帳當場對不起來 | [erp-bridge-handover.md §4.2](.claude/specifications/erp-bridge-handover.md) |
| 材料成本語意、傳票工單維度、跨期 WIP 結轉等帳務口徑 | 每一項都列了選項與定案日期 | [reconciliation-decisions.md](.claude/specifications/reconciliation-decisions.md) D1–D4 |

## 手冊 Q&A 助理（選用）

| 決策 | 一句話理由 | 原文 |
|---|---|---|
| 生成模型 `gemma4:latest`、嵌入模型 `snowflake-arctic-embed2` | 多顆候選在同一份 53 題難題題庫上實測後選定；授權已逐顆查證 | [llm-qa-and-report-tools.md](.claude/specifications/llm-qa-and-report-tools.md) 定案 #41、#44、#46 |
| **不採用中國大陸來源的模型**（例如 qwen、bge 系列） | 來源限制，候選一開始就排除 | 同上 §四、§10.7 |
| 檢索預設 **semantic-first**，不是 RRF 融合 | 實測純語意 Recall@1 30/30、等權 RRF 27/30——融合反而比較差 | 同上 定案 #27 |
| 推論服務只綁 `127.0.0.1` | Ollama 預設沒有認證 | `appsettings.json` 的 `_Note_OllamaUrl` |

安裝與模型初始化：`scripts/setup-qa-assistant.sh`（見 [INSTALL.md](INSTALL.md) §6.1）。

## 授權

| 決策 | 一句話理由 | 原文 |
|---|---|---|
| 啟動需要授權檔與 Security DLL | 見原文 | [LICENSING.md〈為什麼需要授權檔〉](LICENSING.md) |

## 品質

| 決策 | 一句話理由 | 原文 |
|---|---|---|
| 抽樣採 **MIL-STD-1916**（Ac=0：任一不良即拒收），不用 ANSI/ASQ Z1.4 這類有允收數的計畫 | 相同驗證效度下樣本數較少；允收數為 0，品質要求的表達更直觀、嚴格。代價是生產者風險較高，拒收後的 NCR／特採處置要順暢 | [qcr-domain.md §2.1.1](.claude/specifications/qcr-domain.md) |
