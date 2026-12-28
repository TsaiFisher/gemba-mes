# Gemba MES

**中小型製造業的製造執行系統（MES）。** 從接單、採購、庫存、工單排程、
品質檢驗到成本結算與帳務傳票，是一套完整、可實際上線的系統，不是範例專案。

「現場（Gemba／げんば）」是精實生產裡指「創造價值的那個地方」。
這套系統是給現場用的。

> **授權：[Elastic License 2.0](LICENSE)**（source available，非 OSI 開源）。
> 你可以免費取得、修改、部署來跑自己的生意，也可以收費替別人導入；
> 但不能代管成服務賣給第三方，也不能拆掉授權檔的驗證。
> 白話說明與**免責聲明**見 **[LICENSING.md](LICENSING.md)**——上線前請務必讀。

---

## 功能模組

| 模組 | 說明 |
|------|------|
| 採購（PUR） | 請購、採購單、進貨、退貨、委外採購、超耗扣款、供應商評鑑 |
| 庫存（INV） | 異動帳本、移撥、調整、盤點、呆滯分析、採購分攤費用（Landed Cost）、AVCO 均價、批號正反向追溯與召回範圍 |
| 訂單（ORD） | 銷售訂單、出貨、銷退、內部訂單 |
| 製造（MFG） | 工單、派工、排程（料況閘口／雙重預約／ETA）、MRP、委外、WIP 成本結算 |
| 品質（QCR） | IPQC／FQC／RQC 檢驗、MIL-STD-1916 抽樣計畫、NCR、儀器校驗 |
| 財務（FIN／ACT） | 應收應付、JournalEntry 自動過帳、外幣評價、期間鎖與月結 |
| 分析報表（RPT） | 損益表、資產負債表、毛利分析、SPC／OEE、跨模組管理儀表板 |
| 行動端 | 手機 PWA（生產報工、領料、IPQC、條碼掃描） |
| 平台基礎 | 多廠區、組織架構、RBAC 細粒度權限（default-deny）、多步驟簽核、稽核日誌、繁中／English |

---

## 技術架構

- **框架**：ASP.NET Core 10 MVC + Razor Views
- **資料庫**：PostgreSQL 15+（EF Core，樂觀並發使用 `xmin`）
- **UI**：Bootstrap 5 + Select2
- **測試**：xUnit + Moq（單元 4,400+ 項）、WebApplicationFactory（整合）、Playwright（UI）
- **品質把關**：建置期一致性框架（R0–R14 + Cx 規則），違規會擋下建置
- **部署**：Docker Compose

```mermaid
flowchart LR
    subgraph 用戶端
        B["桌機瀏覽器<br/>Razor 頁面"]
        M["手機 PWA<br/>原生 JS＋Service Worker<br/>IndexedDB 斷線佇列"]
    end
    subgraph 伺服器["ASP.NET Core 10（單一主機）"]
        MVC["MVC＋/api/mobile<br/>Cookie 認證（兩端共用）"]
        LIC["授權檔＋Security DLL<br/>（啟動時驗證）"]
    end
    PG[("PostgreSQL<br/>EF Core migration")]
    OL["Ollama（選用）<br/>手冊 Q&A 助理<br/>只綁 127.0.0.1"]
    B --> MVC
    M --> MVC
    MVC --> PG
    MVC -.-> OL
```

為什麼是這樣（例如為什麼不用 JWT、為什麼手機端沒有前端框架、為什麼樂觀鎖用 `xmin`），
見 **[DECISIONS.md](DECISIONS.md)**——重構之前請先看。

---

## 快速開始

完整步驟見 **[INSTALL.md](INSTALL.md)**。摘要：

```bash
# 1. 授權檔（任何環境都需要，包含開發環境）
dotnet run --project SmartFactory.MES.MachineId -- --init   # 產生機器錨定碼
dotnet run --project SmartFactory.MES.MachineId             # 顯示申請碼與登記網址
#    開啟登記網址申請授權（免費、永久、需登記，見 INSTALL.md §3.3）
#    🚨 提供申請碼，不要提供機器錨定碼（長得像 UUID）

#    收到授權檔改名 license.json；從 Releases 下載同版本的 Security DLL 放到 Security/（INSTALL.md §3.5）

# 2. 資料庫（先在 .env 設 DB_PASSWORD）
docker compose up -d db

# 3. 加密連線字串與啟動
dotnet run --project tools/EncryptConnectionString -- \
  --license-id <licenseId> --plaintext "Host=localhost;Database=SmartFactoryMES;Username=dev;Password=..." --this-host
#    虛擬機／容器改用 --no-host-binding（INSTALL.md §5）
cp appsettings.json appsettings.Development.json
#    把輸出的加密值填入 ConnectionStrings:DefaultEncrypted（DefaultConnection 留空）
dotnet run                     # http://localhost:5110，admin / Dev12345（首次登入需改密）
```

首次啟動會自動套用 migration 並建立系統種子資料。

選用的手冊 Q&A 助理需要 [Ollama](https://ollama.com/download)：`scripts/setup-qa-assistant.sh`
會下載模型、驗證並印出組態（INSTALL.md §6.1）。不開也不影響任何功能。

---

## 文件

| 文件 | 說明 |
|------|------|
| **[LICENSING.md](LICENSING.md)** | 授權白話說明、取得授權檔、Security DLL、會連到哪裡、**免責聲明** |
| [SYNCING.md](SYNCING.md) | fork 之後怎麼跟上更新、怎麼改衝突最少 |
| [CONTRIBUTING.md](CONTRIBUTING.md) | 貢獻指南與 CLA |
| [SECURITY.md](SECURITY.md) | 資安問題回報（請勿開公開 Issue） |
| **[INSTALL.md](INSTALL.md)** | 安裝、正式環境設定、升級、**疑難排解對照表** |
| [DEVELOPMENT.md](DEVELOPMENT.md) | 開發規範、測試、UI 慣例、新增模組 checklist、Docker 部署 |
| [DECISIONS.md](DECISIONS.md) | 技術決策索引——重構前先看，每條指向寫下完整理由的原文 |
| [.claude/specifications/](.claude/specifications/) | 業務領域規格——系統「應該」怎麼運作，讀原始碼讀不出來的那部分 |
| [CHANGELOG.md](CHANGELOG.md) | 版本變更紀錄 |

---

## 未來規劃（2027–2030）

> **這一節是規劃，不是現有功能。** 除了標明「已完成」的項目，其餘**都還沒有實作**，
> 也**不承諾時程**；實際順序依使用者需求與法規公告調整。
> 評估依據（法規時程、產業標準、趨勢預測）、程式現況盤點與裁決紀錄見
> [future-outlook-2027.md](.claude/specifications/future-outlook-2027.md)，各項另有設計規格放在同一目錄。

**基本判斷**：AI 讓寫程式越來越便宜，真正值錢的是正確的業務規則、可信的一次數據、守得住的權限。
所以新功能都建立在既有的一致性框架、帳務驗帳與 default-deny 權限上，不另起一套。

### A　碳足跡與追溯

品牌商會沿著供應鏈要產品碳足跡的一次數據（歐盟 CBAM、台灣碳費與規劃中的碳交易、歐盟電池護照），
而 MES 是最接近「每張工單、每一批」實際數據的系統。

| 項目 | 內容 | 狀態 |
|---|---|---|
| A1 批號追溯 | 正向／反向多階追溯、召回範圍報表、供應商批號、手機追溯摘要 | **已完成** |
| A2 能源與廢棄物數據 | 機台功率、電表讀數、用電分攤（預設「額定功率 × 實際運轉時數」，可改用電表或產量分攤） | 設計完成，等第一位有需求的使用者 |
| A3 排放係數主檔 | 電力與燃料、物料、委外加工、廢棄物處理、運輸的係數，有版本與生效日；不內建任何數值 | 同上 |
| A4 碳足跡計算 | 工單與每單位良品的碳足跡、批號層級快照；快照建立後不重算，更正另存新版 | 同上 |
| A5 對外交換 | PACT 格式、客戶問卷 Excel、查證資料包（只做檔案匯出） | 同上 |
| A6 產品護照雛形 | 批號標籤上的 QR 連到一頁公開資訊；MES 本身不對外開放，只單向推送到你自選的外部網站空間 | 同上；各產品類別的法定欄位等歐盟細則 |

### B　AI 輔助：AI 產生草稿與說明，決定由人做

- 分錄、成本、排程維持確定性程式；AI 只負責挑選、說明與產生草稿，**送審、過帳、簽核一律由人**。
- AI 在你自己的機器或指定的內網主機上執行，**產品功能不連外部 AI 服務**；不開 AI 也不影響任何功能。
- **不用 AI 評鑑或排名作業員。**

| 項目 | 內容 | 狀態 |
|---|---|---|
| B1 採購單草稿 | 從已核准的請購產生採購單草稿；數量、單價、交期由程式帶入，AI 只在多個候選供應商之間挑選；先上不含 AI 的規則版 | 設計完成 |
| B2 AI 情境層 | 欄位與代碼的定義只寫一份，同時產生 AI 工具說明、手冊欄位說明與名詞解釋 | 設計完成 |
| B3 交期反推 | 給定交期，以加班、調整優先序、換機台、委外做整廠模擬，列出最多三個方案與受影響的批；只試算、不寫入 | 實作中（「交期試算」畫面、方案甘特預覽、入口與套用後比對已完成） |
| B4 現場語音報工 | 按住說話、在本機辨識、唸回確認後才送出；不存錄音 | 設計完成 |
| B5 設備履歷與預測保養 | 每台設備的時間線、MTBF／MTTR、保養到期提醒、修正後的 OEE | 設計完成 |
| B6 AI 用量統計 | 各 AI 功能用了多少推論時間、尖峰在什麼時段；只記數字，不記提問內容 | **記錄與統計畫面已完成**（只有彙總，不依人排名；系統管理員可查指定一位使用者，每次查詢留稽核紀錄） |
| B7 異常說明 | 每日資料稽核找到的異常，附上「哪張單、可能原因、建議處理」 | 設計完成 |

### C　信任與資安

| 項目 | 內容 | 狀態 |
|---|---|---|
| C1 授權驗章可換演算法 | 為後量子密碼遷移做準備（2030 年前完成） | 設計完成 |
| C2 稽核日誌防竄改 | 稽核紀錄封存成雜湊鏈，提供驗證指令與外部錨定 | 設計完成 |
| C3 AI 代理的身分與權限 | AI 以授權者名義執行、權限不超過授權者、有額度、可隨時停用；稽核日誌標明是 AI 代理 | 設計完成 |
| C4 提示注入防護 | AI 讀到的業務資料與匯入資料一律當資料、不當指令，以測試題庫守住 | 實作中（送進 AI 的資料一律經資料編碼器） |
| C5 修補流程 | 依賴更新與資安掃描定期偵測，修補做成草稿，合併一律由人 | 設計完成 |
| C6 歐盟網路韌性法（CRA） | 漏洞處理與通報流程、SBOM、發布物簽章 | 設計完成；通報流程在第一位歐盟使用者之前備妥 |
| C7 不依賴特定供應商 | 公開「系統會連到哪裡、送出什麼」的完整清單（[deploy/outbound-connections.md](deploy/outbound-connections.md)）；AI 模型允許清單（[deploy/model-allowlist.md](deploy/model-allowlist.md)）；外部服務全斷時業務照常；離線匯入模型；退場說明（[INSTALL.md](INSTALL.md) §10） | **已完成** |

**目前**可能對外連線的地方（多數要啟用或設定才會連）：授權相關三處（見 [LICENSING.md](LICENSING.md)）、選用的手冊 Q&A 助理（只連你設定的推論主機）、
手機推播（經瀏覽器廠商的推播服務）、資安警示 webhook（你設定的網址）。
含送出內容與關閉方式的完整清單見 [deploy/outbound-connections.md](deploy/outbound-connections.md)。

---

## 這套系統不是什麼

寫在前面比讓你自己撞上好：

- **沒有取得任何產業認證**，也未針對特定法規（食品、醫材、航太）的法遵要求驗證。
- **不是 SaaS，也沒有託管版本。** 你得自己有一台機器、一個資料庫，
  以及願意維護它的人。
- **帳務與成本邏輯必須自行驗證。** 它做的是一般製造業的通用作法，
  不等於符合貴公司的會計政策。導入前請找會計人員對過。
- **啟動需要授權檔與 Security DLL。** 兩者都免費：授權檔向維護者登記取得，
  DLL 從 Releases 下載。步驟見 [INSTALL.md](INSTALL.md) §3。
- **由一個人維護**，沒有 SLA。

---

## 與 SmartFactory MES 的關係

Gemba MES 是 **SmartFactory MES 平台的公開發行版**。兩者共用同一套核心，
差別在授權條款與連線字串的保護方式。

`SmartFactory`、`ProjectZ` 為作者保留之標識，不隨本授權授出。

---

## 授權

Copyright (c) 2026 Fisher Tsai ([@TsaiFisher](https://github.com/TsaiFisher))

依 [Elastic License 2.0](LICENSE) 授權。第三方元件見 [NOTICE](NOTICE)。
