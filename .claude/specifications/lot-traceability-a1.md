# 批號追溯地基（A1）：正向／反向多階追溯與召回範圍

> **2026-12-18 建立**。性質：**實作規格**。
> **進度**：§7 第 1–9 步全部完成（第 1–3 步 2026-12-18，第 4–9 步 2026-12-21），實作與測試紀錄見 §10。下一期 A2 的設計見 [`energy-activity-a2.md`](energy-activity-a2.md)。
> 上層規劃：[`future-outlook-2027.md`](future-outlook-2027.md) §5 A 線第 A1 期。
> 依據的裁決（同日，`future-outlook-2027.md` §9）：#1 目前尚無客戶，A1 照做；**#3 不回填歷史**。
> 同一件事的前身：2026-12-01 Gemini 第三輪評估 ⑦「多階批號追溯」，當時的結論是「`StockMovement` 只有 `SourceDocNo` 字串，要先盤點各耗用單據能不能接回工單」。本規格就是那份盤點加上設計。
>
> §2 的每一條都是 2026-12-18 查程式碼得到的事實，附有檔案位置。實作前若程式已變動，先重查 §2.2 那張表。

---

## 1. 目的與範圍

### 1.1 要回答的三個問題

1. **反向追溯**：這一批成品用了哪些原料批？那些原料是哪家供應商、哪張收貨單送來的？（客訴、品質異常調查）
2. **正向追溯**：這一批原料最後做成了哪些成品批？出貨給了哪些客戶？（供應商通知原料有問題時的召回）
3. **召回範圍**：受影響的量現在在哪裡：已出貨（給誰、多少）、還在庫（哪個廠、哪個儲位、哪一箱）、還在製（哪張工單）、已經報廢或退回供應商。

### 1.2 這一期也是之後幾期的地基

- **A4 碳足跡**：一批成品的碳足跡＝它用到的原料批的足跡＋製程能源。「用到哪些原料批」就是本期的反向追溯。
- **A6 產品護照**：護照要能從一個批號或箱號查到來源，也是本期的反向追溯。

所以本期的連結鍵與走訪演算法，要設計成之後能直接拿來做數值累加，而不只是顯示一棵樹。

### 1.3 不在本期範圍

- 歷史資料回填（裁決 #3：不需要）。
- 工單內「哪一批原料進了哪一批成品」的比例分配（§3 D9）。
- 序號（單件）層級的追溯。容器 L3 個體追蹤仍依 `container-tracking.md` §8.3，有客戶需求才啟動。
- 對外公開查詢頁（A6）。

---

## 2. 現況（2026-12-18 查程式碼）

### 2.1 寫入集中在一個地方

- 全系統只有 `Modules/INV/Services/InventoryPostingService.cs` 會 `new StockMovement`，共 8 處，分屬 7 個公開方法：
  `PostLineDetailAsync`（完整模式逐筆上架）、`PostDocSimplifiedAsync`（簡化模式整張）、`VoidDocAsync`、
  `PostSamePlantTransferAsync`、`PostCrossPlantShipAsync`、`PostCrossPlantReceiveAsync`、`VoidByMovementsAsync`。
- 呼叫端約 24 支（INV 11、PUR 4、ORD 3、MFG 2、QCR 2、ACT 1、行動 API 1），全部透過上面的請求物件傳資料。
  **這是好消息**：新增欄位只要在請求物件加欄位、在服務寫入，不必改 8 個 `new` 以外的地方建立異動。

### 2.2 `SourceDocNo` 的語意各流程不一致

`StockMovement.SourceDocNo` 由請求的 `SourceDocId` 寫入，但各呼叫端填的東西不同：

| 流程 | 異動類別 | `DocNo` | `SourceDocNo` 實際填的是 | 能不能直接接回工單 |
|---|---|---|---|---|
| 工單發料／退料（`MaterialSlipService.cs:454-470`） | IO／IR／OO／OR／RI／RR | 發退料單號 | **發退料單號自己** | 不能。要再 join `MaterialSlip`（表頭 `SourceDocType="WorkOrder"`、`SourceDocId`＝工單） |
| 後沖料（`ProductionCompletionService.cs:188-220`） | IO | `工單號-BF` | 工單號 | 可以，但靠字串 |
| 完工入庫（`ProductionCompletionService.cs:282-305`） | IT | 工單號 | 工單號 | 可以，但靠字串 |
| 採購收貨（`GoodsReceiptController.cs`） | PUR-IN | 收貨單號 | 採購單號 | 不涉及工單；供應商要 join 收貨單表頭 |
| 委外收貨（`OutsourceReceiptService.cs:223-239`） | OI | 委外收貨單號 | **委外收貨單號自己** | 不能。要 join 委外收貨→委外採購單→明細 `SourceWorkOrderId` |
| 委外發料（INV `OutsourceMaterialController.cs`） | OO | 委外發料單號 | 明細的來源單號 | 間接（表頭有 `OutsourcePurchaseOrderId`） |
| 銷貨出貨（`GoodsShipmentController.cs:667-674`） | GS | 出貨單號 | 訂單號 | 不涉及工單；客戶要 join 出貨單表頭 |
| 銷貨退回（`SalesReturnController.cs:668-675`） | GR | 銷退單號 | 出貨單號 | 同上 |
| NCR 報廢（`NcrController.cs:386-435`） | IJ | 報廢單號 | 明細來源 | 視 NCR 來源而定 |
| 作廢沖回（`InventoryPostingService.cs:425-430`） | 原類別 | 原單號 | **原異動的 `DocNo`** | 不能 |

結論：**不能拿 `SourceDocNo` 當追溯鍵**。也不能統一改它的語意——`VoidDocAsync` 的
`UpdateSourceClearedQtyAsync(sm.TypeCode, sm.SourceDocNo, sm.SourceDocLineNo, …)`（`InventoryPostingService.cs:466-468`）
靠它回沖來源單據的已沖銷量，改語意會讓作廢回沖默默失效。

### 2.3 其他相關事實

- **批號管控**：`Product.IsLotControlled` 或品類 `EnableLotTracking` 為真時，過帳強制要有批號（`InventoryPostingService.cs:61-63`、`257-259`）。其餘品號批號是空字串。
- **異動表索引**只有 (`DocNo`,`DocLineNo`)、(`PlantId`,`MovementDate`)、(`PlantId`,`ProductCode`)（`Data/ApplicationDbContextExtensions.cs:1165-1175`），**沒有含批號的索引**。
- **換批號**：同廠調撥的 `ToLotNo`（裝箱、換箱，`container-tracking.md` §9.4）與 `ContainerPackService` 都走 `PostSamePlantTransferAsync`。撥出（WP）與撥入（WI）**共用同一組 `DocNo`＋`DocLineNo`**，撥入的批號是新批號。
- **跨廠調撥**：撥入（XI）以 `DocNo`＋`DocLineNo`＋`TypeCode="XP"` 找回撥出那筆（`InventoryPostingService.cs` 跨廠收貨段），批號原樣帶過去。
- **委外一律接得回工單**：`OutsourcePurchaseOrderLine.SourceWorkOrderId`（`Modules/MFG/Models/OutsourcePurchaseOrderLine.cs:23`）。
- **INV 的重工發退料單**（`ReworkMaterialController`）不屬於任何工單，料發出去轉重工損失、不會回來，追溯上是終點（同報廢）。工單型的重工走 `MaterialSlip`（RI／RR），屬於工單。
- **箱號與批號**：完工分箱時 `_units.Bind(箱, 品號, 批號, 數量, 工單)`（`ProductionCompletionService.cs:370`），箱與批號的對應已經存在。
- **供應商自己的批號**：收貨明細沒有這個欄位（搜尋 `SupplierLotNo|VendorLot` 零命中）。供應商發召回通知時會講「他們的批號」，目前對不上（§9 #1）。
- `StockMovement` 實作 `IPlantEntity`，有廠別全域過濾。

---

## 3. 設計決策

### D1 連結鍵：在 `StockMovement` 加兩個欄位

| 欄位 | 型別 | 意義 |
|---|---|---|
| `WorkOrderId` | `string?`（50） | 這筆異動是**為哪張工單投入或由哪張工單產出**。工單的發料、退料、後沖、完工入庫、委外發料與收回都要填 |
| `PartnerCode` | `string?`（50） | 這筆異動的**外部往來對象**：採購收貨／退貨、委外發料／收回填供應商代碼；出貨／銷退填客戶代碼 |

**為什麼不加更多欄位**：追溯圖只需要兩種邊——「轉換」（工單把投入變成產出）和「交接」（從供應商來、往客戶去）。
其他關係（調撥配對、跨廠配對）已經能從 `DocNo`＋`DocLineNo` 推出來（§2.3）。欄位越多，填錯或漏填的地方越多。

**為什麼不建獨立的「追溯邊」表**：邊表要和異動同時寫，就成了「同一件事寫在兩個地方」，這是本專案反覆踩過的漂移來源（R29 的由來）。
本期先從異動表**直接推導**；若 §6 的效能量測不過，才在 A1 之後加物化表，而且物化表必須能從異動表完整重建。

**為什麼用工單而不是更抽象的「轉換單號」**：查證過委外採購單明細一律有 `SourceWorkOrderId`（§2.3），
所以目前所有「投入變產出」的流程都歸屬某張工單。若日後出現不屬於工單的轉換（例如拆解、混合），再擴充欄位。

### D2 寫入點：請求物件帶值，過帳服務寫入

- `PostLineDetailRequest`、`PostDocSimplifiedRequest` 加 `WorkOrderId`、`PartnerCode`（表頭層級，整張單同一值）。
  `SimplifiedPostLine` 也加這兩個欄位，作為**行層級覆寫**（整批後沖或一張單涵蓋多張工單時使用；行層級有值就用行層級）。
- `VoidDocAsync`、`VoidByMovementsAsync` 產生沖回異動時，**從原異動複製**這兩個欄位。沖回不複製的話，追溯的淨量會算錯，而且不會報錯。
- 同廠／跨廠調撥不填這兩個欄位（調撥不是轉換也不是交接）。

### D3 填值對照表

| 流程（呼叫端） | 異動類別 | `WorkOrderId` 從哪來 | `PartnerCode` 從哪來 |
|---|---|---|---|
| 工單發料／退料（`MaterialSlipService`） | IO／IR／OO／OR／RI／RR | 發退料單表頭 `SourceDocId`（當 `SourceDocType="WorkOrder"`）；來源是委外採購單時經明細接回（只對應一張工單才填） | 委外類（OO／OR）填 `TargetSupplierCode`，其餘空 |
| 後沖料（`ProductionCompletionService`） | IO | 工單號 | 空 |
| 完工入庫（`ProductionCompletionService`） | IT | 工單號 | 空 |
| 委外發料（INV `OutsourceMaterialController`） | OO | 表頭 `OutsourcePurchaseOrderId` → 明細的 `SourceWorkOrderId`（多張工單時用行層級覆寫） | 表頭 `SupplierCode` |
| 委外收回（`OutsourceReceiptService`、行動 API 委外收貨） | OI | 委外採購單明細的 `SourceWorkOrderId` | 表頭 `SupplierCode` |
| 採購收貨／退貨（`GoodsReceiptController`、`GoodsReturnController`、行動 API 收貨）。IQC 判定後的移轉走同廠調撥，不填 | PUR-IN／PUR-RTN | 空；例外：收貨單的來源是委外採購單（`SourceDocType="OutsourcePurchaseOrder"`）時經明細接回工單（第 3 步實作時補，見 §10.3） | 收貨單表頭的供應商 |
| 銷貨出貨（`GoodsShipmentController`、行動 API 揀貨出貨） | GS | 空 | 出貨單表頭的客戶 |
| 銷貨退回（`SalesReturnController`） | GR | 空 | 銷退單表頭的客戶 |
| NCR 報廢（`NcrController`） | IJ | 來源是製程檢驗（IPQC）時，經派工單取得工單；其餘空 | 空 |
| INV 重工發退料單、一般報廢、調整、盤點、借出、樣品 | 各類 | 空（追溯終點或與追溯無關） | 借出、樣品若有對象可填，非必要 |

表中「行動 API」指 `WarehouseApiController.Fulfillment.cs` 裡與桌機同一流程的過帳點，**必須和桌機一起改**，否則手機作業的異動會缺鍵。
實作時逐支對照本表；本表若漏列了某個呼叫端，以 §6.3 的守門檢查為準。

### D4 換批號與跨廠的連結

- **同廠換批號**：同一組 `DocNo`＋`DocLineNo` 的 WP（出、舊批）與 WI（入、新批）視為「舊批 → 新批」的一條邊，數量取 WI 的量。
- **跨廠**：XP 與 XI 以 `DocNo`＋`DocLineNo` 配對，批號相同，視為「甲廠的批 → 乙廠的同一批」。
- 這兩條規則寫成追溯服務裡的**具名常數與單元測試**，不散在查詢裡。若日後調撥改成撥出、撥入行號不同，這裡的測試要紅。

### D5 不回填，以「追溯起始時間」標示

- 新增系統參數 `trace_start_utc`（全公司一個值，UTC 的 ISO 8601 時間，例如 `2026-12-18T07:30:00Z`）。
  migration 寫入當下時間，之後不可改，只能在畫面上看。
- **用時間點而不是日期**（2026-12-18 實作時修正原設計的 `trace_start_date`）：多廠各自有時區，
  業務日期在換日前後會把同一天的異動判到不同側；改和 `StockMovement.CreatedAt`（UTC）比較才精確。
- 寫入用 `ON CONFLICT DO NOTHING`：鍵已存在就不動。若改成覆蓋，重跑或重建環境時起始時間會往後移，
  已經帶有追溯鍵的異動會被誤判成「起始以前」。
- 系統參數維護畫面只處理明列的幾個鍵（`SystemParamController.Save`），這個鍵不會出現在可編輯欄位裡。
- 追溯結果的表頭固定顯示「追溯起始時間（依使用者時區顯示）以前的異動不納入，結果可能不完整」。
- 走訪時遇到「這個批號在起始日以前就有庫存」（例如期初庫存或起始日前收貨），該節點標為「起始日前來源，無法再往前追」，不當成錯誤。

### D6 非批號管控品

批號是空字串的品號，不同次收貨、不同張工單的料在庫存裡已經混在一起。走訪遇到這類節點時：

- 顯示品號、數量與單據，標示「未管控批號」。
- **不再往下展開**。若繼續展開，會把起始日以後所有同品號的異動都連進來，結果沒有意義。
- 召回範圍報表裡這類節點另列一區，提醒使用者「這個料沒有批號，無法精確界定範圍」。

### D7 跨廠與權限

- 追溯本質上會跨廠（跨廠調撥）。追溯服務內部用 `.IgnorePlantFilter()`（具名過濾，R43 允許；**不得**用不帶引數的 `.IgnoreQueryFilters()`），
  然後**只展開使用者有權限的廠**（依 `RolePlantAssignment`）。
- 走到無權限的廠時，顯示一個邊界節點：「其他廠（無權限）：品號、數量」，不顯示單號、客戶、供應商。
- 組織層級的資料權限過濾（`DataAuth`）維持生效，不解除。

### D8 走訪演算法

- 廣度優先，每一層用**一次批次查詢**取下一層所有節點（以 `WorkOrderId IN (…)` 或 (`ProductCode`,`LotNo`) 清單查詢），不得逐節點查詢。
- **必須處理循環**：重工會讓同一品號的不良批經重工工單變成同品號的新批，正向追溯可能繞回來。以「(廠, 品號, 批號)」與「工單號」兩種節點做已訪問集合。
- 深度上限做成參數，預設 ~~20~~ **30** 層（批與工單各算一層；2026-12-21 依 §10.7 量測調高）。到達上限時在結果中標示「已截斷」，不靜默停止。
- 演算法本體寫成**純函式**：輸入是已載入的異動清單，輸出是追溯圖。資料庫查詢與走訪分開，才能用單元測試把各種邊界情況釘住（同排程引擎的做法）。

### D9 數量歸屬：工單層級全連

一張工單的所有投入都連到它所有的產出，**不做「哪一批原料進了哪一批成品」的比例分配**。理由：

- 現場沒有記錄這個對應；用比例去推是假精度。
- 召回的實務做法本來就是「同一張工單的產出全部列入範圍」，寧寬勿漏。

畫面上要說明這一點。邊上的數量顯示該工單實際投入或產出的**淨量**（發料減退料、含作廢沖回）。

---

## 4. 功能

### F1 反向追溯

輸入品號＋批號（或箱號，經箱與批號的對應換成批號）。輸出一棵往上的樹：

```
成品 P100 批 L2701-01（乙廠）
└─ 完工入庫 IT ← 工單 WO-2701-0005
   ├─ 半成品 S200 批 L2612-07 淨投入 120
   │  └─ 完工入庫 IT ← 工單 WO-2612-0031
   │     └─ 原料 R300 批 V-889 淨投入 360
   │        └─ 採購收貨 PUR-IN ← 供應商 SUP01、收貨單 GR-2612-0012
   └─ 原料 R310（未管控批號）淨投入 40   ← 不再展開
```

### F2 正向追溯

輸入品號＋批號，往下展開到終點：出貨給客戶、退回供應商、報廢、仍在庫、仍在製。

### F3 召回範圍報表

以 F2 的終點彙總成四區，可匯出 Excel（`ExportService`）、可列印：

| 區 | 內容 |
|---|---|
| 已出貨 | 客戶、出貨單、訂單、出貨日、品號、批號、數量（扣除銷退） |
| 仍在庫 | 廠、倉庫、儲位、品號、批號、箱號、現存量（讀 `Inventory`，不是由異動加總推算） |
| 仍在製 | 未完工工單、已投入的淨量 |
| 已離開 | 報廢、退回供應商、重工損失 |
| 另列 | 未管控批號的節點、起始日前的來源、無權限的其他廠 |

報表表頭列出查詢條件、追溯起始日、查詢人與查詢時間，作為召回演練的紀錄。

### F4 畫面與入口

- 桌機新畫面「批號追溯」放在 INV 選單，QCR 的 NCR 與客訴相關畫面提供「追溯此批號」連結。
  實作依 `.claude/commands/new-screen.md`＋`new-screen-projectz.md`，包含選單登錄、兩份 resx、權限、中英手冊頁與重建搜尋索引。
  這是唯讀查詢畫面，沒有存檔，但仍要有自己的權限項目（追溯結果會顯示客戶與供應商）。
- 手機掃箱號或批號的追溯摘要（只顯示反向一層與召回範圍的數字）列為 A1 的第二步，第一步完成後再評估；若做，要符合手機頁守門（R31 手冊頁等）。

### F5 供應商批號（§9 #1 已裁決納入）

在採購收貨明細加 `SupplierLotNo`（選填）。追溯結果與召回報表顯示它，正向追溯也可以用「供應商＋供應商批號」當起點。

---

## 5. 資料模型變更

| 變更 | 內容 |
|---|---|
| `StockMovement` | 加 `WorkOrderId string?(50)`、`PartnerCode string?(50)`，皆可為空，不回填 |
| 索引 | (`PlantId`,`ProductCode`,`LotNo`)：以批號找異動；(`WorkOrderId`) 部分索引（`WHERE "WorkOrderId" IS NOT NULL`）：以工單找投入與產出 |
| 系統參數 | `trace_start_utc`：migration 寫入當下 UTC 時間（D5） |
| 收貨明細 | `GoodsReceiptLine.SupplierLotNo string?(50)`（§9 #1 已裁決納入） |

注意事項：

- 這是 ProjectZ 模組的模型變更，走 `Data/ApplicationDbContextExtensions.cs`（partial），不動 Core 主體。
- 產生 migration 時要指定 csproj 與 `--context`，產生後檢查 snapshot 沒有夾帶無關的增刪（記憶：EF snapshot 漂移陷阱）。
- 新欄位會出現在 `AuditEntityTypeLabelsTests` 與 R5b 掃描的範圍內；欄位說明鍵放 `ProjectZValidationResource`。

---

## 6. 守門與測試

### 6.1 走訪演算法單元測試（純函式）

至少涵蓋：多階（原料→半成品→成品）、發料後退料的淨量、作廢沖回後淨量歸零、同廠換批號、跨廠、
重工造成的循環、非批號管控品停止展開、深度截斷、起始日前來源、無權限廠的邊界節點、
同一工單多批產出（分箱）全部連到所有投入。

### 6.2 流程整合測試（乾淨庫）

用既有的 Flows 測試地基建一條完整鏈：採購收貨 → 半成品工單發料與完工 → 成品工單發料（半成品＋原料）與完工（分箱兩批）→ 出貨 → 部分銷退。斷言：

- 從出貨的成品批反向追溯，能追到原料的供應商與收貨單。
- 從原料批正向追溯，能追到客戶與出貨量（扣除銷退）。
- 召回報表「仍在庫」的量與 `Inventory` 一致。
- 每一筆屬於工單的異動都有 `WorkOrderId`，每一筆收貨與出貨都有 `PartnerCode`。

另外各補一條委外（發料 → 委外收回）、手機收貨與手機出貨，確認行動 API 路徑也有填鍵。

### 6.3 漏填守門

- **DataAuditService 新檢查 `TRACE_KEY_MISSING`**：追溯起始日以後、類別屬於 D3 表「必填」的異動，`WorkOrderId` 或 `PartnerCode` 為空就列為異常（同既有 `INV_GL_*` 的做法，顯示在稽核儀表板）。
  這條守的是**正式資料**；6.2 守的是**程式路徑**。兩者都要：新增呼叫端時忘了帶值，6.2 不一定有那條流程的測試，但 6.3 會在第一筆正式資料出現時抓到。
- **突變驗證**：實作完成後，逐一拿掉 D3 表中幾個呼叫端的填值，確認 6.2 或 6.3 會紅。沒有紅的那條，補測試。

### 6.4 效能

用 50 萬筆異動的測試庫量測 10 層追溯的回應時間，目標 2 秒內。不過關才考慮物化表（D1）。

---

## 7. 實作順序

1. 模型、索引、系統參數與 migration（§5）。
2. 過帳服務：請求物件加欄位、寫入、作廢沖回複製（D2）＋單元測試。
3. 依 D3 表逐一修改呼叫端（含行動 API）＋ §6.2 流程測試。
4. 追溯服務：資料載入＋純函式走訪（D4、D6–D9）＋ §6.1 單元測試。
5. DataAuditService `TRACE_KEY_MISSING`（§6.3）＋突變驗證。
6. 桌機畫面與召回報表（F1–F4）、選單、權限、中英手冊、重建搜尋索引。
7. 效能量測（§6.4）。
8. 供應商批號的畫面與流程（欄位已在第 1 步建立）：桌機與手機收貨輸入、追溯結果與召回報表顯示、以「供應商＋供應商批號」為起點的正向追溯。
9. （第二步）手機追溯摘要。

每一步都在最終 tree 上重跑全量測試後再 commit；動到過帳服務屬於產品程式，不能只跑守門子集合。

---

## 8. 與其他規格的關係

- `container-tracking.md`：箱號查詢沿用其箱與批號對應；不改它的 L3 啟動條件。
- `inventory.md` §四-C 跨廠調撥：D4 依賴其「XI 以單號＋行號找回 XP」的現行行為。
- `mfg-domain.md` §16.4b 重工、§19.5 委外成本：D3 的重工與委外行依此判斷是否屬於工單。
- `business_data_flow_reconciliation.md` 的 DataAuditService：§6.3 新增一條檢查。

---

## 9. 待決

<!-- open-items ref="lot-traceability-a1.md §9" -->

1. ~~**供應商批號（F5）要不要放進 A1**~~〔2026-12-18 裁決：**納入**〕
   欄位隨第 1 步的 migration 一起建立（`GoodsReceiptLine.SupplierLotNo`，選填）；畫面與流程在 §7 第 8 步。

<!-- /open-items -->

---

## 10. 實作紀錄

### 10.1 第 1 步：資料欄位、索引、追溯起始時間（2026-12-18 完成）

**變更**

| 檔案 | 內容 |
|---|---|
| `Modules/INV/Models/StockMovement.cs` | 加 `WorkOrderId`、`PartnerCode`（`string?`、長度 50），註解說明為何不能用 `SourceDocNo` |
| `Modules/PUR/Models/GoodsReceiptLine.cs` | 加 `SupplierLotNo`（`string?`、長度 50，與 `LotNo` 同長） |
| `Data/ApplicationDbContextExtensions.cs` | 索引 (`PlantId`,`ProductCode`,`LotNo`)；`WorkOrderId` 部分索引（`WHERE "WorkOrderId" IS NOT NULL`） |
| `Models/ProjectZSystemParam.cs` | 鍵 `TraceStartUtc = "trace_start_utc"`；`LotTraceabilitySeedSql`：寫入與移除的 SQL，migration 與整合測試共用同一份字串 |
| `Migrations/20261218070311_INV_LotTraceabilityKeys.cs` | 三個欄位、兩個索引、寫入起始時間；Down 對稱移除。**沒有任何回填語句** |

`scripts/check-snapshot-drift.sh`：snapshot 與模型一致（兩個上下文）。產生的 snapshot 差異只有上述欄位與索引，外加 EF 工具版本註記 10.0.14 → 10.0.16。

**測試**

| 測試 | 數量 | 守什麼 |
|---|---|---|
| `SmartFactory.MES.Tests/INV/LotTraceabilityModelTests.cs`（不需資料庫） | 12 | 欄位可為空、長度；新建物件的追溯鍵預設是 `null` 不是空字串；兩個索引與部分索引條件；寫入 SQL 是 `DO NOTHING`、UTC、ISO 8601；migration 的欄位與索引清單；**migration 唯一的 SQL 是寫入起始時間（釘住「不回填」裁決）**；Down 對稱 |
| `SmartFactory.MES.IntegrationTests/INV/LotTraceabilitySchemaTests.cs`（真 PostgreSQL） | 8 | `information_schema` 欄位型別與可為空；`pg_indexes` 的索引定義含 `WHERE ("WorkOrderId" IS NOT NULL)`；起始時間已寫入、格式正確、不在未來；重跑寫入影響 0 列且值不變；追溯鍵可寫入讀回、未填時是 `NULL` |

**突變驗證**（確認測試抓得到錯，驗完已還原）

| 突變 | 結果 |
|---|---|
| 拿掉 migration 裡寫入起始時間的那句 | 單元測試 `Migration_不回填舊資料_唯一的SQL是寫入起始時間` 紅 |
| 寫入改成 `ON CONFLICT … DO UPDATE`（覆蓋） | 整合測試 `重跑起始時間寫入_不會覆蓋既有值` 紅、單元測試 `起始時間寫入_鍵已存在就不動` 紅 |

**全量回歸**（最終 tree，2026-12-18）：單元測試 5,901 通過／0 失敗；整合測試（私有庫）936 通過／0 失敗／16 略過（既有的略過項，與本次無關）；一致性守門（含 R0、R29）137 通過。

**使用手冊**：本步只建立資料結構，沒有畫面或操作上的變動，手冊不需更新。第 6 步（追溯畫面）與第 8 步（收貨輸入供應商批號）會一併補中英手冊並重建搜尋索引。
手冊目前也沒有逐一列出系統參數鍵的頁面，`trace_start_utc` 不需要補手冊說明。

**在新 worktree 跑整合測試的前置**：`license.json` 不進版控，新 worktree 沒有它時，受測應用程式在啟動閘門就結束，
所有整合測試都會以「The entry point exited without ever building an IHost」失敗（與本次改動無關）。
從主工作樹複製一份即可（`.gitignore` 第 54 行已忽略，不會被提交）。另外請以 `ConnectionStrings__DefaultConnection` 指向私有測試庫，
避免與其他工作樹共用的 `SmartFactoryMES_Test` 互相覆蓋。

### 10.2 第 2 步：過帳帶鍵與作廢沖回複製（2026-12-18 完成）

**變更**（只動過帳服務；各呼叫端何時帶什麼值是第 3 步）

| 檔案 | 內容 |
|---|---|
| `Modules/INV/Services/IInventoryPostingService.cs` | `PostLineDetailRequest`、`PostDocSimplifiedRequest` 加 `WorkOrderId`／`PartnerCode`；`SimplifiedPostLine` 加同名欄位作行層級覆寫 |
| `Modules/INV/Services/InventoryPostingService.cs` | 完整模式與簡化模式寫入追溯鍵（簡化模式：行上有值以行為準，否則沿用表頭）；`TraceKey()` 正規化（空白一律寫 `null`、去頭尾空白）；`VoidDocAsync` 沖回複製原異動的鍵；`VoidByMovementsAsync` 把追溯鍵加進淨額分組並複製到沖回；調撥方法加註「刻意不寫鍵」 |

**實作時確認的兩個細節**

- **正規化成 `null`**：部分呼叫端會傳空字串（例如沒有來源的發料單）。照存的話「沒填」和「填了空字串」分不出來，而部分索引與第 5 步的漏填守門都以 `IS NULL` 判斷。
- **淨額沖回要把鍵放進分組**：`VoidByMovementsAsync` 是先依（廠、品號、儲位、批號、單別、行…）分組取淨額再沖回。同一行若混有「起始前沒有鍵的舊異動」和「之後帶鍵的重新過帳」，不分開的話兩筆會被併成一組，沖回只能帶到其中一邊的鍵。分組加入鍵之後，兩邊各自沖回、各自帶回自己的鍵；原有「重複作廢是 no-op」的保證不變（有測試釘住）。

**測試**

| 測試 | 數量 | 守什麼 |
|---|---|---|
| `SmartFactory.MES.Tests/INV/InventoryPostingTraceKeyTests.cs`（InMemory） | 20 | 完整模式帶鍵／未帶／空白／去空白；簡化模式表頭套到每行、行層級覆寫、行上空白沿用表頭、都沒帶是 `null`；`VoidDocAsync` 每筆沖回帶回原鍵且依工單分組淨量歸零、舊異動沒有鍵沖回也沒有；`VoidByMovementsAsync` 帶回原鍵、混有新舊異動時各自沖回、重複作廢仍是 no-op；同廠調撥撥出撥入都不帶鍵；`TraceKey()` 五種輸入 |
| `SmartFactory.MES.IntegrationTests/INV/PostingTraceKeyIntegrationTests.cs`（真 PostgreSQL） | 1 | 收貨過帳的往來對象存進真庫（含去空白）、作廢沖回帶回、淨量歸零；結束時 FlowTestBase 自動跑帳務不變量（孤兒過帳、借貸平衡等）也通過 |

**突變驗證**（驗完已還原）

| 突變 | 結果 |
|---|---|
| `VoidDocAsync` 沖回不複製 `PartnerCode` | `作廢沖回_每一筆都帶回原異動自己的鍵` 紅 |
| `VoidByMovementsAsync` 分組不含追溯鍵、沖回不帶鍵 | `淨額沖回_帶回原異動的鍵`、`淨額沖回_同一行混有舊異動與帶鍵異動_各自沖回各自的鍵` 紅 |
| 簡化模式改成表頭蓋過行 | `簡化模式_行上有值以行為準_沒值沿用表頭` 紅 |

**全量回歸**（最終 tree，2026-12-18）：單元測試 5,921 通過／0 失敗；整合測試（私有庫）937 通過／0 失敗／16 略過（既有）。

**使用手冊**：本步沒有畫面或操作上的變動，手冊不需更新。

### 10.3 第 3 步：呼叫端帶鍵（含行動 API）與流程測試（2026-12-18 完成）

**變更**（依 D3 表逐一修改；表中每一列都改到了，沒有新增或省略的呼叫端）

| 流程 | 檔案 | `WorkOrderId` | `PartnerCode` |
|---|---|---|---|
| 工單發退料（IO／IR／OO／OR／RI／RR） | `Modules/MFG/Services/MaterialSlipService.cs` | 來源是工單就是它；來源是委外採購單時經明細接回（只對應一張工單才填） | 只有委外類（類別 `Outsource`）填 `TargetSupplierCode`；廠內單據即使表頭留著廠商代號也不填 |
| 後沖 IO、完工入庫 IT | `Modules/MFG/Services/ProductionCompletionService.cs` | 工單號（後沖單號是「工單號-BF」，不能拿單號當工單號） | 空 |
| 庫存委外發退料單 OO／OR（桌機） | `Modules/INV/Controllers/OutsourceMaterialController.cs` | 見下方「查詢規則」 | 表頭 `SupplierCode` |
| 委外收回 OI（桌機簡化模式） | `Modules/PUR/Services/OutsourceReceiptService.cs` | **逐行**經 `OpoLineNo` 接回委外採購單明細的來源工單（一張委外採購單可涵蓋多張工單） | 表頭 `SupplierCode` |
| 採購收貨 PI（桌機三條確認路徑） | `Modules/PUR/Controllers/GoodsReceiptController.cs` | 來源是委外採購單時接回工單，其餘空 | 供應商 |
| 採購退貨 PF（桌機三條確認路徑） | `Modules/PUR/Controllers/GoodsReturnController.cs` | 空 | 供應商 |
| 出貨 GS／銷退 GR（桌機） | `Modules/ORD/Controllers/GoodsShipmentController.cs`、`SalesReturnController.cs` | 空 | 客戶（`CompanyCode`） |
| NCR 報廢 IJ | `Modules/QCR/Controllers/NcrController.cs` | 來源是檢驗單且不是進料檢驗（IQC）時，經派工單取工單 | 空 |
| 行動 API（完整倉儲模式的上架／揀貨） | `Modules/INV/Controllers/WarehouseApiController.Fulfillment.cs` | 收貨（同桌機）、委外收回（逐行）、庫存委外發退料單（同桌機） | 收貨／退貨＝供應商、委外＝加工廠、出貨／銷退＝客戶 |

行動 API 的作法：共用核心 `FulfillmentDoc`／`FulfillmentLine` 各加 `WorkOrderId`／`PartnerCode`（行有值以行為準），
`BuildDoc` 加兩個選填參數，`PutAwayCoreAsync`／`PickCoreAsync` 一路傳到 `PostDetail`。各單別只在呼叫 `BuildDoc` 時多給這兩個值。

**新增 `Modules/INV/Services/TraceKeyLookup.cs`**：單據上沒有直接寫工單號、要經別的單據接回去的查詢，集中一處。
規則是**查不到或有歧義就回 `null`，不猜**：鍵寫錯會把兩張不相干的工單接成同一條追溯鏈、召回範圍跟著錯而且沒有訊號；
鍵沒寫至少會被第 5 步的 `TRACE_KEY_MISSING` 稽核列出來。

- 委外採購單：有行號就取那一行的來源工單；沒有行號時，整張只對應一張工單才填，對應多張就留空。
- 庫存委外發退料單：派工單（一張派工單一張工單，最準）→ 表頭手填的工單號 → 委外採購單。
  **表頭的工單號是自由文字欄位**（畫面沒有驗證，見 `_Form.cshtml` 的 `WorkOrderCode`），必須真的查得到那張工單才採用，否則往下找。

**實作時查到、留給後續步驟的事**

1. **NCR 報廢帶了工單鍵，第 4 步走訪時要把它當終點**：D9「同一工單投入與產出全部相連」若只看「出庫且有工單號＝投入」，
   會把「工單的不良品報廢」誤判成「投入工單的料」。走訪必須以異動類別判斷投入／產出（生產、委外、重工類），報廢一律是終點。
2. **桌機出貨單、銷退單的表單沒有批號欄位**：簡化模式過帳時批號取明細上的 `LotNo`，而表單送不出這個值。
   批號管控的成品在簡化模式下出貨，追溯只能從手機揀貨（會指定批號）那條路取得批號。流程測試在簡化模式是直接把批號寫進明細再確認。
   這是現有缺口，不在 A1 範圍內修；列入第 6 步畫面設計時一併評估（追溯結果要能顯示「這張出貨單沒有批號」）。
3. **收貨與採購退貨在桌機各有三條確認路徑**（存檔即核准、簽核核准、手動確認），寫法相同、三處都改了；
   流程測試只走得到「存檔即核准」那一條（測試環境沒有簽核設定）。另外兩條靠第 5 步的漏填稽核在正式資料上補守。
4. **工序委外收回（`PostOperationOutsourceAsync`）不產生庫存異動**，所以沒有要帶鍵的地方；它只累計工單委外成本。

**測試**

| 測試 | 數量 | 守什麼 |
|---|---|---|
| `SmartFactory.MES.IntegrationTests/Flows/LotTraceabilityKeyFlowTests.cs`（真 PostgreSQL） | 2（同一條鏈 × 簡化模式／完整倉儲模式） | 採購收貨 → 採購退貨 → 半成品工單（發料、退料、完工）→ 成品工單（發半成品、後沖原料、分箱完工兩批）→ 委外（庫存委外發料單、工單委外發料單、委外收回）→ 出貨 → 部分銷退。**每一步都走真的 Controller／Service 入口**；完整模式的收貨、退貨、委外發料、委外收回、出貨、銷退改走倉儲 API（手機作業那條路）。逐筆斷言 13 張單據的每筆異動 `WorkOrderId`／`PartnerCode` 正確；本廠每一筆異動都必須在斷言清單裡（新增了入口卻沒列會紅）；半成品批同時出現在工單 A 的產出與工單 B 的投入。結束時 FlowTestBase 的帳務不變量也通過 |
| `SmartFactory.MES.Tests/INV/TraceKeyLookupTests.cs`（InMemory） | 25 | 委外採購單有／無行號、單一／多張工單、去空白；派工單；依來源類型取工單（類型不明時不把單號當工單號）；庫存委外發退料單的優先順序與「手填工單號查不到就不採用」 |
| `SmartFactory.MES.Tests/QCR/NcrScrapTraceKeyTests.cs`（InMemory） | 4 | 製程檢驗的報廢帶工單；進料檢驗、派工單查不到、手開的不帶；報廢沒有往來對象 |

**突變驗證**（逐一拿掉呼叫端的填值，驗完已還原並以 md5 比對確認）

| 突變 | 紅的測試 |
|---|---|
| M1 手機收貨不帶供應商 | 流程測試（完整模式） |
| M2 桌機出貨不帶客戶 | 流程測試（簡化模式） |
| M3 發退料單不帶工單 | 流程測試（兩種模式） |
| M4 後沖不帶工單 | 流程測試（兩種模式） |
| M5 委外收回逐行不帶工單 | 流程測試（簡化模式） |
| M6 手機揀貨核心不傳鍵 | 流程測試（完整模式） |
| M7 桌機庫存委外發料單不帶工單 | 流程測試（簡化模式） |
| M8 手機銷退不帶客戶 | 流程測試（完整模式） |
| M9 桌機採購退貨三處都不帶供應商 | 流程測試（簡化模式） |
| M10 完工入庫不帶工單 | 流程測試（兩種模式） |
| M11 手機上架核心不傳鍵 | 流程測試（完整模式） |
| M12 桌機收貨三處都不帶供應商 | 流程測試（簡化模式） |
| U1 NCR 不分檢驗類型（進料檢驗也去找派工單） | `NcrScrapTraceKeyTests` |
| U2 NCR 不帶工單 | `NcrScrapTraceKeyTests` |
| U3 手填工單號不驗證就採用 | `TraceKeyLookupTests` |
| U4 委外採購單對應多張工單時取第一張 | `TraceKeyLookupTests` |

**全量回歸**（最終 tree，2026-12-18）：單元測試 5,950 通過／0 失敗（第 2 步 5,921＋本步 29）；整合測試（私有庫）939 通過／0 失敗／16 略過（既有；第 2 步 937＋本步 2）。

**使用手冊**：本步沒有畫面或操作上的變動（追溯鍵在背景寫入），手冊不需更新。

### 10.4 第 4 步：追溯服務——資料載入＋純函式走訪（2026-12-18 完成）

**檔案**（全部在 `Modules/INV/Services/LotTrace/`，本步沒有畫面、沒有 migration）

| 檔案 | 內容 |
|---|---|
| `LotTraceModel.cs` | 追溯圖的資料型別：節點（批、工單、供應商、客戶、報廢、在途、其他廠）、邊（工單投入／產出、往來對象進／出、換批號、跨廠、報廢、在途）、節點旗標（未管控批號、起始前來源、已截斷、工單尚無產出）、節點 Id 規則 |
| `LotTraceWalker.cs` | `LotTraceRules`（異動分類規則，全部是具名常數與小函式）＋ `LotTraceWalker.WalkAsync`（純函式走訪，只依賴 `ITraceMovementSource` 介面） |
| `TraceMovementSources.cs` | `EfTraceMovementSource`：三種批次查詢（依批、依工單、依調撥單號），一律 `.IgnorePlantFilter()`（R43） |
| `LotTraceService.cs` | `ILotTraceService.TraceAsync`：取使用者可切換的廠（D7）、讀 `trace_start_utc`（D5）、接上資料來源呼叫走訪。`INVModule` 註冊為 Scoped |

所有資料型別都是 `readonly record struct`，走訪時的暫存結構是巢狀 private 類別——R5b 不掃 struct 與巢狀 private 型別，
所以這一步不需要新增資源鍵（追溯結果要顯示的文字留到第 6 步畫面再加）。

**異動分類規則**（`LotTraceRules`；分類依欄位不依單別代碼，因為除了調撥的 WP／WI／XP／XI 寫死在過帳服務，其餘單別都是可設定的主檔）

| 規則 | 判斷 | 理由 |
|---|---|---|
| 屬於工單 | 有 `WorkOrderId`，而且**不是報廢類別、不是調撥** | 第 3 步紀錄 1：NCR 報廢帶工單號，若不排除會被當成「投入工單的料」 |
| 投入或產出 | **依該批在這張工單的淨量**：負＝投入、正＝產出（D9） | 不用單別判斷，所以重工、委外、後沖、退料都不必列舉；發 100 退 10＝投入 90，全數退料＝淨零不連 |
| 往來對象 | 有 `PartnerCode`，不屬於工單、不是報廢、不是調撥；**依對象淨量**（收貨減退貨、出貨減銷退） | 類別是 `Sales` 的連到客戶，其餘連到供應商 |
| 委外加工廠 | 屬於工單的異動若帶往來對象，記在工單節點的「加工廠」清單 | 委外發料的料不是賣給加工廠，加工廠不能當成正向的終點或反向的來源 |
| 報廢 | 類別 `Scrap` 一律是終點（正向連到報廢節點） | 同第一列 |
| 調撥配對 | 同一組 `DocNo`＋`DocLineNo`、對向單別；同廠要同廠、跨廠要不同廠；數量取撥入那一邊（D4） | 同廠同一批＝只是換儲位，不產生邊；跨廠撥出還沒撥入＝在途節點 |
| 未管控批號 | 批號空字串：標示、不展開（D6） | 起點本身是空批號時不查任何資料 |
| 起始前 | `CreatedAt`（UTC）早於 `trace_start_utc`：只在節點上註記「起始前來源」與淨量（D5） | 不當成錯誤，也不算進「接不上的進出」 |
| 接不上的進出 | 以上都不是（例如盤盈虧、雜項入出、找不到另一邊的調撥）：依單別在節點上註記淨量與單號 | 不靜默丟掉——追溯結果可能不完整時，畫面要看得到原因 |

**權限（D7）**：可展開的廠＝`IPlantSwitchService.GetSwitchablePlantsAsync` 回的廠（與右上角切換廠別同一個來源）。
查無使用者或沒有角色＝空集合＝什麼都不展開（default-deny）。走到無權限的廠只產生「其他廠」邊界節點：
**Id 是流水號，不含廠別代碼**；節點只帶品號，不帶廠、批號、單號、往來對象；而且不會去查那個廠的異動。
起點本身在無權限的廠：只回一個邊界節點，零查詢。

**走訪（D8）**：廣度優先；每一層至多三次批次查詢（依批、依工單、依調撥單號），不逐節點查。
已訪問集合分「(廠, 品號, 批號)」與「(廠, 工單)」兩種，重工繞回同一批時會停。
深度上限預設 20、可指定 1–100（超出範圍丟 `ArgumentOutOfRangeException`），到達上限時把未展開的節點與整張圖都標「已截斷」。

**實作時查到、留給後續步驟的事**

1. **D7 原文寫「依 `RolePlantAssignment`」**，實作改用 `IPlantSwitchService`：它就是依 `RolePlantAssignment` 算的，
   而且「角色不限制廠別＝全部廠」的規則已經在裡面。自己再寫一次會和切換廠別的結果分岔。
2. **組織層級資料權限（`DataAuth`）**：`StockMovement` 沒有掛組織層級過濾，所以「維持生效、不解除」目前沒有作用對象。
   第 6 步畫面若要顯示單據明細（收貨單、出貨單），連過去的單據本身仍受各自的資料權限限制。
3. **本機 WSL 時鐘會回撥（約 8.6 秒）**：全新建立的測試庫若在 migration 寫入 `trace_start_utc` 後幾秒內就過帳，
   異動時間可能早於起始時間而被判成「起始前」。CI 不受影響；本機遇到流程測試紅、而且失敗訊息是缺了某條邊，先看節點是不是標了起始前。

**測試**

| 測試 | 數量 | 守什麼 |
|---|---|---|
| `SmartFactory.MES.Tests/INV/LotTrace/LotTraceWalkerTests.cs`（純函式，記憶體資料來源） | 30 | §6.1 全部項目：多階正反向、退料淨量、作廢沖回歸零、同廠換批號（兩個方向）與同批換儲位、換批號作廢、跨廠有／無權限、在途、行號配對、重工循環、只經過批的循環與兩條路徑到同一批（不重查）、未管控批號（含起點空批號零查詢）、深度截斷與範圍、起始前來源、接不上的進出、分箱多批全連、報廢帶工單號不是投入、委外加工廠、起點無權限零查詢、每層批次查詢次數、起始時間解析 |
| `SmartFactory.MES.IntegrationTests/Flows/LotTraceabilityKeyFlowTests.cs` 新增 `收貨到銷退整條鏈_追溯服務正反向都走得通`（真 PostgreSQL） | 2（簡化／完整倉儲模式） | §6.2 前兩點：同一條真實的鏈，從出貨的成品批反向追到原料批、供應商與收貨單；從原料批正向追到兩張工單、成品兩箱、客戶（出 25 退 5＝20，單號含出貨單與銷退單）；委外收回的半成品反向追到委外工單、投入的原料標「未管控批號」、加工廠記在工單上而不是當供應商；用真的 `PlantSwitchService` 時查無此使用者＝只回邊界節點；`ILotTraceService` 有註冊；migration 寫入的起始時間讀得到 |

為了讓整合測試的鏈有批號可追，第 3 步的鏈改成：生產用原料一張收貨單帶批號 `FLOW-TRK-RM-L1`（500），
委外用另一張收貨單、空批號（45，退回 20）；委外移到生產之前做，把空批號的料用完，後沖才只扣得到有批號的那批（否則後沖依儲位分配可能先扣到空批號，追溯結果不固定）。
第 3 步原本的斷言（每筆異動的鍵）不變，只多列一張收貨單。

**突變驗證**（驗完已還原並以 md5 比對確認）

| 突變 | 紅的測試 |
|---|---|
| W1 報廢帶工單號當成工單投入 | `LotTraceWalkerTests` |
| W2 調撥配對不看行號 | `LotTraceWalkerTests` |
| W3 反向不分投入與產出（淨量正負都當來源） | `LotTraceWalkerTests` |
| W4 無權限的廠照樣展開 | `LotTraceWalkerTests` |
| W5 同廠同批（換儲位）也產生邊 | `LotTraceWalkerTests` |
| W6 深度上限差一 | `LotTraceWalkerTests` |
| W7 起點在無權限的廠仍去查 | `LotTraceWalkerTests` |
| W8 起始時間比較方向相反 | `LotTraceWalkerTests`（18 支） |
| W9 拿掉批的已走訪集合 | **第一輪沒有紅**：既有循環測試經過工單，被工單的已走訪集合擋住。補了 `換批號來回_只經過批的循環也會停_同一批不重查`（只經過批的循環＋兩條路徑到同一批只查一次）後重跑，紅 |
| W10 往來對象不扣退回（不看方向） | `LotTraceWalkerTests`（3 支） |
| S1 資料來源投影的時間錯（全部變成起始前） | 流程整合測試（兩種模式） |
| S2 資料來源投影的方向錯 | 流程整合測試（兩種模式） |
| V1 服務不讀 `trace_start_utc` | 流程整合測試（兩種模式） |
| V2 服務不檢查廠別權限 | 流程整合測試（兩種模式） |

**全量回歸**（最終 tree，2026-12-21）：單元測試 5,980 通過／0 失敗（第 3 步 5,950＋本步 30）；整合測試（私有庫）941 通過／0 失敗／16 略過（既有；第 3 步 939＋本步 2）；一致性守門（`Conventions` 命名空間）125 通過。

**使用手冊**：本步沒有畫面或操作上的變動（服務只供第 6 步的畫面呼叫），手冊不需更新。

### 10.5 第 5 步：漏填稽核 `TRACE_KEY_MISSING`（2026-12-21 完成）

**變更**

| 檔案 | 內容 |
|---|---|
| `Modules/INV/Services/LotTrace/TraceKeyRequirement.cs`（新） | 「哪些異動必須帶鍵」的純函式：`RequiresPartner(類別)`、`RequiresWorkOrder(類別, 來源單據事實)`，以及資料庫預篩用的 `PartnerCategories`、`WorkOrderDefaultCategories` |
| `Modules/ACT/Services/DataAuditService.cs` | `AuditTraceKeyMissingAsync`：讀 `trace_start_utc`、撈候選異動、載入來源單據事實、套規則、一張單一種缺鍵彙總一筆；掛進 `RunAllAsync` |
| `Modules/ACT/Services/IDataAuditService.cs` | 介面；`AuditSeverityRules.AdvisoryAuditTypes` 加 `TRACE_KEY_MISSING`（提示） |
| `AuditMessages.cs`、`ProjectZAuditResource`（中性／zh-TW／en-US） | 訊息鍵 `TraceKeyMissingWorkOrder`、`TraceKeyMissingPartner` |
| `Resources/Modules/RPT/Views/DataAudit/Index.*.resx` | 稽核類型名稱「批號追溯鍵漏填」／Lot trace key missing |
| `FlowTestBase.AssertLedgerInvariantsAsync` | 每支流程測試收尾時也跑這條（排除 `FLOW-*`／`-OPEN` 假單號，同孤兒過帳） |
| `business_data_flow_reconciliation.md` | §3.16 規則、§6.1 矩陣一列 |
| 手冊 `rpt/data-audit.html`（中英）＋搜尋索引 | 新增〈批號追溯鍵漏填〉一節 |

**規則：預設要求、列舉豁免**（與 D3 表對照）

- 往來對象：採購、銷售、委外三類一律要。這三類的每個寫入端單據上都有供應商／客戶／加工廠。
- 工單：生產、重工、委外三類**預設要**；只豁免「來源單據本來就沒有工單」——工單發退料單的來源不是工單也不是委外採購單、
  庫存委外發退料單沒有派工單／工單號／委外採購單任何一個線索、INV 重工發退料單（D3 終點）。
  採購類預設不要，只有委外收回、以及來源是委外採購單的收貨要。報廢不要求（NCR 製程檢驗才帶，條件式，由 `NcrScrapTraceKeyTests` 守）。
- 為什麼不是「列舉要求」：要求清單只涵蓋寫規則當下已知的入口；日後新增的入口忘了帶鍵，正好不在清單裡。
  反過來，認不出來源的異動照類別要求——後沖、完工入庫（單號是工單號，不是任何單據表的列）也落在這裡。
- 有工單線索卻沒寫進鍵（`TraceKeyLookup` 查不到或有歧義而留空）**照報**：§10.3 說的「鍵沒寫至少會被列出來」就是這裡。

**不報的三種**：起始時間以前的異動（不回填）；`trace_start_utc` 不存在（沒有起點，報出來全是雜訊）；
起始前過帳、起始後才作廢的沖回——沖回照抄原異動的鍵（D2），原異動沒有，沖回也沒有。
以「同廠同單同行同品號同批號、起始前有一筆**反方向**的」認出，同方向的新異動（例如分批出貨的第二批）照報。

**嚴重度：提示，不擋關帳。** 依 `AuditSeverityRules` 的分界（錯的是帳，還是帳以外的狀態）：數量、成本、傳票都對，缺的是追溯品質；
沒有畫面改得了已過帳的鍵，寫入端又刻意「查不到就留空」——擋關帳會變成使用者解不開的死結。

**實作時查到的事**

1. **掛進 `FlowTestBase` 第一輪紅了 27 支，全部是測試自己的問題，不是產品漏帶鍵**：P2P、IQC、發票作廢、銷退、銷售報表等測試
   建了真的收貨／出貨／銷退單，卻自己呼叫過帳服務來「模擬」倉儲上架或 Controller 確認那一步，沒跟上第 3 步在真實入口加的往來對象。
   真實入口（桌機三條路徑、手機上架核心）在第 3 步已有流程測試與突變驗證。修法是讓 11 個檔、15 處模擬過帳帶上單據上的供應商／客戶（含全量時才抓到的 `INV/MovingAverageConcurrencyTests`），
   與真實入口一致；修完 209 支流程測試全綠。
2. **`business_data_flow_reconciliation.md` §3 只寫到 3.11**：§3.12–§3.15 與 `INV_GL_*`、孤兒過帳、客供料儲位只記在介面註解。
   本步新增的檢核編為 §3.16 並在 §3 末註明這個既有落差，沒有順手回寫其他項。
3. **效能：預篩要看類別，不能只看「缺任一個鍵」**。初版的候選條件是「起始以後、缺任一個鍵」——但出貨本來就沒有工單、
   發料本來就沒有往來對象，等於起始以後幾乎每一筆都被撈出來，每天排程的量隨時間無限長大（審視時發現，未上線）。
   改成在資料庫依類別預篩：缺往來對象且屬 `PartnerCategories`，或缺工單且屬 `WorkOrderDefaultCategories`、
   或採購類且單號是委外收回／來源為委外採購單的收貨（`EXISTS` 子查詢）。預篩是規則的超集合，最終判定仍是純函式；
   `TraceKeyRequirementTests.資料庫預篩是規則的超集合` 守這個關係。正常資料下候選只剩真的缺鍵、以及來源豁免的少數單據
   （沒有來源的發退料單、INV 重工單、沒有工單線索的委外單）。`StockMovement` 沒有 `CreatedAt` 索引，實際耗時併入第 7 步量測（§6.4）。

**測試**

| 測試 | 數量 | 守什麼 |
|---|---|---|
| `SmartFactory.MES.Tests/INV/LotTrace/TraceKeyRequirementTests.cs`（純函式） | 29 | 各類別是否要求往來對象／工單；認不出來源時預設要求；發退料單、委外發退料單看工單線索；INV 重工單一律不要；採購類只有委外收回與委外採購單來源的收貨要；資料庫預篩是規則的超集合 |
| `SmartFactory.MES.Tests/ACT/TraceKeyMissingAuditTests.cs`（InMemory） | 24 | 起始前後、帶鍵、無起始參數、空字串；起始前單起始後作廢的沖回不報、同方向新異動與別行照報；完工入庫與後沖；發退料單有／無工單來源；INV 重工單；委外發退料單三種線索；兩鍵都缺各一筆；委外收回；一般收貨與委外採購單來源的收貨；不要求鍵的類別；同單多行合一筆；廠別範圍；掛在 `RunAllAsync` 但不擋關帳 |
| `AuditSeverityGateTests` | +1 | `TRACE_KEY_MISSING` 是提示 |
| 流程整合測試（`FlowTestBase` 收尾） | 209 支全部 | 走真實入口過帳的異動都帶了應有的鍵 |
| `GoodsReceiptFlowControllerTests`（3 支加斷言）、`GoodsReturnFlowControllerTests`（1 支新增、1 支加斷言） | 5 | 收貨、退貨的簽核核准與手動確認路徑，過帳的每筆異動都帶供應商 |

**突變驗證**（驗完已還原並以 md5 比對確認）

**稽核規則**（對 `TraceKeyRequirementTests`＋`TraceKeyMissingAuditTests`）：14 項全紅（P1–P3 是改成依類別預篩之後補做的）。

| 突變 | 結果 |
|---|---|
| A1 委外類不要求往來對象 | 紅（2 支） |
| A2 INV 重工發退料單不豁免 | 紅（2 支） |
| A3 發退料單不看工單線索（一律要求） | 紅（4 支） |
| A4 採購類一律不要求工單（委外收回也不要） | 紅（2 支） |
| A5 不看追溯起始時間 | 紅（2 支） |
| A6 拿掉「起始前單、起始後沖回」豁免 | 紅（1 支） |
| A7 沖回豁免不看方向 | 紅（2 支） |
| A8 空字串不算缺鍵 | 紅（1 支） |
| A9 沒有起始參數照報 | 紅（1 支） |
| A10 委外發退料單的工單線索只看派工單 | 紅（2 支） |
| A11 不掛進 `RunAllAsync` | 紅（1 支） |
| P1 預篩不撈來源是委外採購單的收貨 | 紅（1 支） |
| P2 預篩不撈委外收回 | 紅（1 支） |
| P3 預篩不撈缺往來對象的列 | 紅（7 支） |

**寫入端**：收貨與退貨各有三條完成路徑，逐條拿掉往來對象。

| 突變 | 掛上 `FlowTestBase` 後的流程測試（209 支） | 補測試後 |
|---|---|---|
| C1 收貨「存檔即核准」不帶供應商 | 紅（6 支） | 另加 `GoodsReceiptFlowControllerTests.Save_NoWorkflow_SimplifiedMode_…` 紅 |
| C2 收貨「簽核核准」不帶供應商 | **沒紅** | `GoodsReceiptFlowControllerTests.Edit_ApprovalApprovedSync_SimplifiedMode_…` 紅 |
| C3 收貨「手動確認」不帶供應商 | **沒紅** | `GoodsReceiptFlowControllerTests.Confirm_Draft_SimplifiedMode_…` 紅 |
| C4 退貨「存檔即核准」不帶供應商 | 紅（6 支） | （單元測試沒有退貨存檔的案例，由流程測試守） |
| C5 退貨「簽核核准」不帶供應商 | **沒紅** | 新增 `GoodsReturnFlowControllerTests.Edit_ApprovalApprovedSync_SimplifiedMode_PostsWithSupplierTraceKey` 紅 |
| C6 退貨「手動確認」不帶供應商 | **沒紅** | `GoodsReturnFlowControllerTests.Confirm_SimplifiedMode_…` 紅 |

C2／C3／C5／C6 證實了 §10.3 第 3 點的推測：沒有任何流程測試走簽核核准或手動確認。漏填稽核在正式資料上會抓到，
但在測試階段不會，所以照 §6.3「沒有紅的那條，補測試」：收貨三支既有的簡化模式測試加上「每筆異動都帶供應商」的斷言，
退貨新增一支簽核核准同步的測試、手動確認的既有測試加同一個斷言。

**全量回歸**（最終 tree，2026-12-21）：單元測試 6,035 通過／0 失敗（第 4 步 5,980＋本步 55：規則 29、稽核 24、嚴重度 1、退貨簽核同步 1）；
整合測試（私有庫）941 通過／0 失敗／16 略過（既有；數量不變——本步沒有新增整合測試，而是讓既有的流程測試收尾多驗一項）；
一致性守門（`Conventions`）125 通過；手冊檢索基準 `ManualRetrievalBenchmarkTests.題庫的檢索品質不得倒退` 通過。

第一輪全量另外抓到三件，已修：① R43——稽核裡用了不帶引數的 `.IgnoreQueryFilters()`，改成具名解除廠別與資料權限兩個過濾；
② `ManualIndexIntegrationTests` 寫死的手冊切塊數 1024 → 1032（本步手冊新增一節，實測值）；
③ `INV/MovingAverageConcurrencyTests` 也繼承 `FlowTestBase`、同樣自己模擬收貨上架，補上供應商（只跑 Flows 篩選時沒涵蓋到它）。

**使用手冊**：資料稽核診斷頁（`rpt/data-audit.html`）新增〈批號追溯鍵漏填〉一節（中英），說明只提示不擋關帳、常見原因（一張委外採購單對應多張工單）與處理方式；搜尋索引已重建。

### 10.6 第 6 步：「批號追溯」畫面、召回範圍報表、NCR 連結（2026-12-21 完成）

**變更**

| 檔案 | 內容 |
|---|---|
| `Modules/INV/Services/LotTrace/LotTraceReport.cs`（新） | 畫面與報表的資料形狀：`TraceTreeRow`（樹狀一列，含樹狀線 `Guide`）、召回五區的列型別與 `RecallScope`；純函式 `TraceTreeFlattener.Flatten`（追溯圖 → 樹狀列） |
| `Modules/INV/Services/LotTrace/LotTraceReportService.cs`（新） | `ILotTraceReportService`：`ResolveContainerAsync`（箱號 → 批號）、`BuildRecallAsync`（正向追溯圖 → 召回範圍五區）；`INVModule` 註冊 |
| `Modules/INV/Controllers/LotTraceController.cs`（新） | `Index`（查詢）、`Export`（xlsx／csv）、`Print`；`LotTraceExportRows.Build` 把畫面內容攤成一張表 |
| `Modules/INV/ViewModels/LotTraceVm.cs`（新） | 畫面模型（起點、方向、追溯圖、樹狀列、召回範圍、表頭資訊、品名與往來對象名稱） |
| `Modules/INV/Views/LotTrace/{Index,Print}.cshtml`（新）＋ 4 份 resx | 查詢列（廠別、品號 select2、批號、箱號、方向）、表頭、追溯樹、召回五區；列印用 `_PrintLayoutZ` |
| `Services/ProjectZMenuContributor.cs`、`ProjectZSharedResource`（中英） | INV「庫存管理」群組、庫存帳之後加「批號追溯」；權限只宣告 `Read`、`Print` |
| `Services/RolePermissionSeeder.cs` | `OperatorHidden`：OP 角色看不到批號追溯（見下） |
| `Services/HelpDocResolver.cs` | `LotTrace` → `inv/lot-trace.html` |
| `Modules/QCR/Controllers/NcrController.cs`、`Views/Ncr/_Form.cshtml`＋ resx | NCR 檢視模式、有批號、且有批號追溯讀取權時，顯示「追溯來源」「追溯去向（召回範圍）」兩個連結 |
| 手冊 `inv/lot-trace.html`（新，中英）＋截圖 4 張 | 查詢方式、追溯樹怎麼讀、召回範圍五區、欄位說明、權限；INV 其餘 22 頁側欄與 `inv/index.html` 卡片、`qcr/ncr.html`〈追溯此批號〉、`rpt/data-audit.html` 連結；搜尋索引重建 |

**規則與設計取捨**

- **樹狀展開**（`TraceTreeFlattener`）：反向的子節點是來源（連入的邊）、正向是去向（連出的邊）；同層依節點種類再依 Id 排序，輸出穩定。
  同一節點只展開一次，第二次出現標「見上方」不再展開——共用料（一批原料投入兩張工單後又在下游匯合）與重工繞回同一批都靠這條收斂。
  用明確的堆疊而不是遞迴，深度再深也不會碰到呼叫堆疊。
- **召回範圍五區**（F3）：

  | 區 | 來源 | 說明 |
  |---|---|---|
  | 已出貨 | 重讀出貨與銷退的異動，套用與走訪相同的判定（往來對象流向、起始時間） | 逐張單據一列；銷退為負數，訂單號經銷退單的原出貨單取得。列加總＝追溯圖上該批到該客戶的淨量（有測試守） |
  | 仍在庫 | `Inventory`（`QtyOnHand ≠ 0`），不是由異動推算 | 只查有管控批號的批；儲位 → 倉庫用 `.Join(Warehouses)`（R30）；有箱子綁著這批就帶出箱號 |
  | 仍在製 | 圖上的工單節點 | 狀態是計劃／已投產／生產中／**已完工**（尚未結案）、或查不到工單時列入；顯示淨投入、已產出、委外加工廠 |
  | 已離開 | 報廢的邊、流向供應商的邊、已結案（或作廢）且沒有產出的工單 | 重工工單結案無產出＝重工損失；一般工單結案無產出另列一種，不混為重工損失 |
  | 另列 | 節點旗標與邊 | 未管控批號、起始前的來源、其他廠（只有數量，不帶廠與批號——D7）、在途調撥、未連結的流入流出、深度截斷 |

  已結案且**有**產出的工單不列：那些量已經由產出批的去向（出貨／在庫／再投入）表達，再列一次會重複計數。
- **只有正向能產生召回範圍**：反向追溯圖丟進 `BuildRecallAsync` 直接丟例外；畫面與匯出在反向時不算、不顯示這一段。
- **箱號查詢**（F1 的「或掃箱號」）：箱號去空白、轉大寫；箱子目前綁著批號就用它，已清空則取最後一次帶批號的歷程（召回時手上常只剩箱子的標籤）。
  箱子所在的廠、以及那筆歷程所在的廠，**兩個都要**在使用者可切換的廠內，否則視同查不到——否則清空後在別廠回收再用的箱子會變成查別廠批號的後門（突變 M5 原本沒紅，補測試後紅）。
- **權限**（F4「要有自己的權限項目」）：新的選單鍵 `LotTrace`，只宣告 `Read`、`Print`。
  - 查詢要 `CanRead`；匯出與列印要 `CanPrint`。
  - 依 `RolePermissionSeeder` 的既有機制，新鍵照 INV 模組矩陣自動補給各角色：可列印的只有在 INV 是「完整」的角色（總部主管、倉管），其他角色（業務、採購、財務、主管）唯讀。
  - **OP（現場作業員）預設看不到**：INV 列給 OP 唯讀是為了讓現場查庫存，不應延伸到客戶與供應商名單。以 `OperatorHidden` 明確排除，管理員仍可在角色權限畫面手動開放。
- **NCR 連結**（F4）：只在檢視模式、NCR 有批號、且使用者有批號追溯的讀取權時顯示；連結帶 NCR 的廠別、品號、批號，直接以 `searched=true` 查詢。
  **系統目前沒有客訴畫面**（QCR 只有 NCR、CAPA 與檢驗類畫面），F4 寫的「客訴相關畫面」無處可加，待客訴功能出現時再補。
- **匯出**：Core 的 `ExportService` 只輸出單一工作表，所以把表頭、追溯樹、召回五區攤成同一張表，第一欄是「區段」，共 15 欄；
  追溯樹的樹狀線在匯出時把不換行空白換成一般空白，Excel 中仍看得出層次。
- **在製判定把「已完工」算在製**：已完工但未結案的工單，成本與數量都還可能變動（補發料、補報工），召回時仍要把它當成在廠內的範圍。

**實作時查到的事**

1. **手冊檢索基準剛好卡在門檻上**：新增手冊頁後，`ManualRetrievalBenchmarkTests.題庫的檢索品質不得倒退` 的 Recall@5 由 45／52 掉到 44／52（門檻 45）。
   唯一變動的題目是「有哪些訂單已經過了交期還沒出貨」（期望 `ord/order-overdue.html`）由第 5 名退到第 6 名；
   暫時移走新頁後回到 45／52 並通過，確認原因是語料稀釋、不是排序程式退步。該題原本就壓在門檻邊緣，
   而 `order-overdue.html` 已寫明「列出已逾交期仍未出貨…的訂單行」，改它或改新頁的措辭只是在遷就題庫。處理方式見下方〈檢索基準〉。
2. **`ManualIndexIntegrationTests` 手冊頁數與切塊數**：184 → 185 頁、1032 → 1040 塊（實測值，附註記）。
3. **截圖環境**：手冊截圖用一個一次性的資料庫與本機實例；首次登入強制改密碼、強制設定雙因素兩個閘門只在該一次性環境關掉，未動任何程式或設定檔；截完已停止實例並刪除資料庫。

**測試**

| 測試 | 數量 | 守什麼 |
|---|---|---|
| `SmartFactory.MES.Tests/INV/LotTrace/TraceTreeFlattenerTests.cs`（純函式） | 8 | 反向／正向的子節點方向、層級、共用節點「見上方」不再展開、循環不無窮展開、同層排序、樹狀線（最後一個子節點與祖先是否還有兄弟）、起點不在圖中 |
| `SmartFactory.MES.Tests/INV/LotTrace/LotTraceReportServiceTests.cs`（InMemory；同一情境以真的 `LotTraceWalker`＋`EfTraceMovementSource` 走出追溯圖） | 24 | 已出貨逐單、銷退負數與訂單號、列加總＝圖上的邊、起始前不列；仍在庫讀 `Inventory`、倉庫與箱號、零庫存與圖外的批不列、未管控不查；在製判定（6 種狀態）、查不到工單、結案有產出不列；已離開四種、一般工單結案無產出不算重工損失；另列六種、截斷；反向圖丟例外；箱號五種（含跨廠歷程） |
| `SmartFactory.MES.Tests/INV/LotTrace/LotTraceControllerTests.cs` | 16 | 讀取／列印權限、未查詢不追溯、條件不足、預設目前廠、箱號換批號並回填查詢列、箱號查不到、反向不算召回、正向表頭、不合法方向；匯出的區段順序、反向無召回、條件不足 BadRequest、欄頭數＝每列欄數 |
| `SmartFactory.MES.Tests/QCR/NcrTraceLotLinkTests.cs` | 2 | NCR 的連結跟著批號追溯讀取權顯示／隱藏 |
| `RolePermissionSeederTests.LotTrace_hidden_from_operator_inv_row_for_others` | 1 | OP 看不到；其餘角色唯讀以上；HQ、WH 可列印；不給新增 |
| `LotTraceabilityKeyFlowTests.收貨到銷退整條鏈_追溯服務正反向都走得通`（整合，兩種模式） | 既有 2 支加斷言 | §6.2 第三點：召回報表「仍在庫」逐批與 `Inventory` 一致；已出貨淨額＝出 25 退 5 |

另外既有的守門（`HelpDocResolverTests`、手冊雙語與截圖英文版、`ManualReachability`、`HardcodedCjkLiteralGuardTests`、Conventions 的 R1／R5／R23／R25／R27／R30／R43）都對新畫面生效並通過。

**突變驗證**（驗完已還原並以 md5 比對確認）：15 項全紅（M5 補測試後）。

| 突變 | 結果 |
|---|---|
| M1 已完工不算在製 | 紅（1 支） |
| M2 出貨數量正負號反 | 紅（3 支） |
| M3 退回供應商不列已離開 | 紅（1 支） |
| M4 箱號不檢查箱子所在的廠 | 紅（1 支） |
| M5 箱號歷程不檢查廠別 | **沒紅** → 補 `箱號_已清空_最後裝的是無權限廠的批_回null` 後紅 |
| M6 仍在庫不排除零庫存 | 紅（1 支） |
| M7 重工工單結案無產出不標重工損失 | 紅（1 支） |
| M8 反向圖也能產生召回範圍 | 紅（1 支） |
| M9 查詢不檢查讀取權 | 紅（1 支） |
| M10 匯出只要讀取權 | 紅（1 支） |
| M11 列印只要讀取權 | 紅（1 支） |
| M12 重複節點再展開 | 紅（2 支） |
| M13 OP 不隱藏 | 紅（1 支） |
| M14 NCR 連結不看權限 | 紅（2 支） |
| M15 樹狀線不分最後一個子節點 | 紅（1 支） |

**檢索基準**（2026-12-21 使用者裁決）：`ManualRetrievalBenchmarkTests` 的 Recall@5 門檻 45 → **44**，貼著實測值、零餘裕——
下次新增手冊頁若再擠掉一題就會紅，屆時逐案檢視，不一次預留數格讓語料稀釋靜默累積。@3（39）、@1（27）不動。測試註解記了實測值與原因。

**全量回歸**（最終 tree，2026-12-21）：單元測試 6,089 通過／0 失敗（第 5 步 6,035＋本步 54：樹狀 8、召回與箱號 24、畫面 16、NCR 連結 2、權限 1，其餘 3 支是既有的逐頁／逐鍵守門多了新頁與新鍵；一致性守門包含在內）；
整合測試（私有庫）941 通過／0 失敗／16 略過（既有）——第一輪唯一的失敗是上述檢索基準（44／52），門檻裁決後該支與 `ManualIndexIntegrationTests` 重跑通過。

**使用手冊**：新增 `inv/lot-trace.html`（中英，含查詢與召回範圍兩張截圖、各兩種語言）；INV 各頁側欄、INV 索引頁、NCR 頁、資料稽核頁補連結；搜尋索引已重建。

### 10.7 第 7 步：效能量測（2026-12-21 完成）

**結論：過關，不需要物化表（D1 維持「從異動表直接推導」）。** 50 萬筆異動下，最壞情況（共用原料批的正向召回、2,700 個節點）
服務層 p95 155 ms、畫面 HTTP 回應 p95 275 ms；目標是 2 秒。

**量測工具**：`SmartFactory.MES.IntegrationTests/INV/LotTracePerformanceRunner.cs`，沿用 `ReferenceDataAuditRunner` 的形式——
沒設 `LOTTRACE_PERF_CONNECTION` 時直接通過；設了之後，**只對庫名含 `perf` 的資料庫**灌合成資料（會改寫該庫的追溯起始時間），
第一次執行灌資料、之後重跑只量測。用法寫在檔頭。合成資料用固定亂數種子，可重現：

| 項目 | 數量 |
|---|---|
| 異動 | 498,589（另有範本庫殘留 42 筆） |
| BOM 階數／每階工單 | 10 階 × 7,000 張（共 70,000 張，狀態 80% 已結案） |
| 每張工單 | 投入上一階 1～2 批＋原料 2～3 批（10% 有退料）；產出 1～2 批；5% 委外 |
| 原料 | 6,000 批，每批平均被約 30 張工單用到（共用原料批＝最壞情況） |
| 其他 | 2% 報廢、10% 同廠調撥、成品出貨 1～3 次、5% 銷退、3% 進貨退出；起始時間以前、沒有鍵的歷史 60,000 筆 |
| 庫存餘額 | 91,921 列 |

資料表 147 MB（含索引），資料庫在記憶體內——量到的是熱快取的數字；PostgreSQL 冷啟動後第一次查詢會比較慢，沒有量。

**服務層**（`LotTraceService`＋`LotTraceReportService`，每次一個新的 DbContext，熱身後計時）：

| 情境 | 次數 | p50 ms | p95 ms | 最大 ms | 查詢數 p50 | 節點 p50／最大 | 截斷 |
|---|---:|---:|---:|---:|---:|---:|---:|
| 反向：成品批（第 10 階），預設深度 20 | 30 | 36 | 97 | 102 | 23 | 279／729 | 30/30 |
| 反向：成品批（第 10 階），深度 30 | 30 | 47 | 82 | 93 | 24 | 304／759 | 0/30 |
| 反向：半成品批（第 5 階） | 30 | 8 | 13 | 22 | 12 | 58／147 | 0 |
| 正向：第 9 階半成品批 | 30 | 2 | 3 | 4 | 3 | 6／17 | 0 |
| 正向：第 5 階半成品批（已被投入） | 30 | 6 | 9 | 10 | 12 | 28／169 | 0 |
| 正向：第 1 階半成品批（已被投入） | 20 | 9 | 17 | 18 | 21 | 58／369 | 0 |
| 正向：共用原料批，預設深度 20 | 10 | 79 | 149 | 149 | 29 | 1,600／2,742 | 10/10 |
| 正向：共用原料批，深度 40（不截斷） | 10 | 90 | 155 | 155 | 31 | 1,674／2,768 | 0 |

召回範圍報表另計：最壞情況（共用原料批、深度 40）p50 68 ms、p95 164 ms、固定 7 次查詢、報表 1,262／2,251 列；其餘情境都在 22 ms 以內。
查詢數隨層數線性成長（每層 1～3 次批次查詢，D8 在大資料量下守住），沒有逐節點查詢。

**畫面端到端**（本機 app 連同一個效能庫、以 admin 登入、curl 量 HTTP 回應，第二輪的數字）：

| 情境 | 動作 | 次數 | p50 ms | p95 ms | 最大 ms | 頁面 KB p50／最大 | 表格列數 p50／最大 |
|---|---|---:|---:|---:|---:|---:|---:|
| 反向：成品批（第 10 階） | 查詢 | 30 | 35 | 50 | 65 | 454／975 | 297／821 |
| 反向：半成品批（第 5 階） | 查詢 | 30 | 18 | 23 | 27 | 210／296 | 59／159 |
| 正向：第 5 階半成品批 | 查詢 | 30 | 21 | 33 | 33 | 196／360 | 55／300 |
| 正向：第 1 階半成品批 | 查詢 | 20 | 32 | 44 | 45 | 234／634 | 102／649 |
| 正向：共用原料批（最壞） | 查詢 | 10 | 136 | 275 | 275 | 2,134／3,866 | 2,812／5,162 |
| 正向：共用原料批（最壞） | 匯出 xlsx | 10 | 247 | 454 | 454 | 164／296 | — |
| 正向：共用原料批（最壞） | 列印 | 10 | 133 | 264 | 264 | 1,000／1,905 | — |

第一輪的匯出最大值是 1,401 ms，第二輪同一批起點最大 454 ms——那一筆是程序啟動後第一次產生 Excel 的冷啟動，不是資料量造成的。
最壞情況的頁面約 4 MB、5,000 列；伺服器端不是瓶頸，瀏覽器渲染這麼長的表格會比伺服器慢，但那是召回情境本身的資料量。

**漏填稽核 `TRACE_KEY_MISSING`**（第 5 步留下的疑問：`StockMovement` 沒有 `CreatedAt` 索引）：全廠一次 70～94 ms、2 次查詢。
執行計畫是全表掃描（50 萬列 73 ms），隨資料量線性成長——500 萬列約 0.7 秒，每日一次的排程可以接受，**現階段不加索引**；
資料量到千萬級、或稽核改成互動查詢時再評估。

**查到的事：預設深度 20 走不完 10 階 BOM**。深度是「批與工單各算一層」（D8），10 階 BOM 的成品反向追到原料批是 20 層、
到供應商要 21 層；共用原料批正向到客戶也要 21 層以上（每經過一次調撥再多一層）。所以上表「預設深度 20」的兩個情境**全部截斷**
（畫面會標示「已截斷」，不是靜默漏掉），改成深度 30／40 就走完，而且耗時只多 10 ms 左右。
一般工廠的 BOM 在 5～6 階以內（10～12 層加上調撥），預設 20 通常足夠；要不要調高交由使用者裁決。

**裁決（2026-12-21）：預設深度 20 → 30**（`LotTraceRules.DefaultMaxDepth`）。30 層＝10 階 BOM（21 層到供應商／客戶）再加幾次換批號調撥的餘裕；
量測上 20 → 30 只多約 10 ms，最壞情況的節點數幾乎不變（截斷的只是最後一兩層）。上限 `MaxAllowedDepth` 100 不變。
新增 `LotTraceWalkerTests.預設深度_走得完十階BOM加一次換批號調撥`：10 階 BOM＋一次換批號調撥，預設深度下兩個方向都走到供應商與客戶、不截斷；
同一份資料在深度 20 時兩個方向都截斷——釘住「為什麼是 30」。畫面的截斷提示以參數帶入層數，手冊沒有寫死數字，都不用改。
突變：把預設值改回 20，這支測試紅。
全量回歸（最終 tree，2026-12-21）：單元測試 6,090 通過／0 失敗（＋1 支，即上述測試）；整合測試（私有庫）942 通過／0 失敗／16 略過（既有；＋1 支是量測程式，沒設環境變數時直接通過）。

**使用手冊**：本步沒有畫面或操作上的變動，手冊不需更新。

**驗證**：量測工具本身是一支整合測試；沒設環境變數時直接通過，已在最終 tree 上確認。本步沒有動產品程式。

### 10.8 第 8 步：供應商批號——收貨輸入、顯示、以供應商批號為起點的正向追溯（2026-12-21 完成）

**資料**（migration `20261221034333_INV_SupplierLotTrace`，沒有回填）：

| 變更 | 內容 |
|---|---|
| `GoodsReceiptLocationDetail.SupplierLotNo`（新，選填，50） | 一筆收貨明細可能實際是供應商的兩個批，完整倉儲模式分次上架時各自記在上架明細 |
| 部分索引 ×2 | `GoodsReceiptLines.SupplierLotNo`、`GoodsReceiptLocationDetails.SupplierLotNo`，都只收 `IS NOT NULL` 的列（多數收貨不填） |

`GoodsReceiptLine.SupplierLotNo` 已在第 1 步建立。`scripts/check-snapshot-drift.sh` 綠（兩個上下文）。

**有效值規則**（`SupplierLotLookup.Effective`，純函式）：一筆收貨明細＋一個我方批號的供應商批號＝每筆上架明細的「自己填的 ?? 收貨明細的」；
沒有上架明細（簡化模式，過帳不建上架明細）就是收貨明細的。每筆上架明細都填了自己的值時，收貨明細那個值就不算——那一批實際上沒有那個供應商批的貨。
寫入一律去頭尾空白、空白存 null（桌機新增與修改都走 `PurchaseService.NormalizeSupplierLot`，手機上架在 API 端處理）；比對區分大小寫。

**輸入**

- 桌機進貨單明細：新增「批號」「供應商批號」兩欄。原本「批號」是隱藏欄位（新增的明細永遠空白），批號管控品存檔時卻要求批號，改成可見可填；列印也印出兩者。
- 手機入庫上架（`putaway.html`）：只有採購收貨（`PI`／`OI` 且不帶 `docType`；委外收貨同樣是 `OI` 但帶 `docType`）顯示「供應商批號（選填）」，預先帶入收貨明細的值、可改；
  `PutAwayRequest.SupplierLotNo` 記到這一次的上架明細。待上架清單 API 多回傳 `lotNo`／`supplierLotNo`。SW 快取版號 v55 → v56。
- **順帶修正**：手機上架畫面不送批號，批號管控品不裝箱就上架不了（過帳要求批號）。現在「沒有指定批號、也沒有裝箱」時用收貨明細的批號（裝箱會自己產生新批號，不受影響）。

**以供應商批號為起點**（`SupplierLotLookup.ResolveAsync` → `LotTraceWalker.WalkFromSupplierAsync`）

- 只認**已經過帳進庫**的收貨（有那一筆收貨異動）；草稿與作廢的收貨單不算（作廢以反向異動沖銷，原本那筆正向異動還在，所以要看表頭狀態）。只限查詢的那一廠、那一個供應商。
- 起點數量：該批在那筆明細下有上架明細時，取有效值相符的上架明細數量（同一個我方批可能混了兩個供應商批）；沒有上架明細時取收貨異動的數量。同批跨多張收貨單加總，單號全列。
- 走訪：根是供應商節點（第 0 層），每個起點批是第 1 層，根到起點批是「淨收進」的邊；之後與一般正向走訪共用同一段廣度優先展開（`ExpandAsync`，自 `WalkAsync` 抽出，起始層數由參數給）。
  多個起點批共用的工單只出現一次。起點批若在無權限的廠，換成「其他廠」邊界節點、不展開（D7）。
- 服務層 `ILotTraceService.TraceSupplierLotAsync`：起點廠不在使用者可切換的廠 → 回 `null`（不是回邊界節點：根節點連出的邊會帶出那一廠的收貨單號與數量）；一個我方批都對不到也回 `null`。
- 畫面：起點三選一，優先序 **箱號 → 供應商＋供應商批號 → 廠＋品號＋批號**；供應商批號查詢固定正向（一定附召回範圍），只填供應商或只填批號提示條件不足，查不到另有提示。
  查詢條件列顯示「對到 N 個我方批」；匯出、列印、QR 連結都帶供應商條件。

**顯示**（`ILotTraceReportService.SupplierLotsAsync` → `SupplierLotLookup.OfLotsAsync`）：不論用哪種起點，樹上來自收貨、有登記供應商批號的批號節點加一個「供應商批號 …」徽章，
召回範圍「仍在庫」多一欄供應商批號；匯出與列印同步。只回傳被要求的批（同一筆明細底下的其他批不夾帶）。

**實作時查到的事**

1. **Razor 吃掉空白**：查詢條件列原本是一般標記；包進 `@if { }` 區塊後，運算式之間的空白不會輸出，畫面變成「RM-STEEL冷軋鋼板」「供應商S-STEEL大成鋼鐵」。
   截圖時發現，改成 `<text>` 包住整段。列印頁的同一段在 `<div>` 標記內，不受影響。
2. **突變驗證的判定腳本本身有錯**：以「輸出含 Failed」判定被殺，但 `Passed! - Failed: 0` 也含這個字，第一輪把 4 支存活的報成被殺。改成以 `Failed!` 開頭判定後重新檢視，見下表。

**突變驗證**（每項跑 LotTrace／SupplierLot／PurchaseService／WarehouseApiController 單元測試 241 支，跑完還原並比對 md5）：

| # | 突變 | 結果 |
|---|---|---|
| M1 | 有效值優先序對調（收貨明細的蓋過上架明細的） | 紅 3 |
| M2 | 沒有上架明細時不退回收貨明細的值 | 紅 4 |
| M3 | 作廢的收貨單也算 | 紅 1 |
| M4 | 起點數量一律取收貨異動（不看上架明細） | 紅 1 |
| M5 | 收貨異動不限正向 | **等價**：收貨單號下的負向異動只有作廢沖回，作廢單已整張排除；待驗放行用自己的調撥單號過帳 |
| M6 | 顯示查詢不限被要求的批 | 初版存活 → 補資料（同一筆明細多一個沒被要求的批）後紅 1 |
| M7 | 起點批從第 0 層算 | 紅 1 |
| M8 | 無權限廠的起點批也展開 | 紅 1 |
| M9 | 箱號不優先 | 紅 1 |
| M10 | 供應商批號查詢不強制正向 | 紅 2 |
| M11 | 收貨不正規化（不去空白、空白不轉 null） | 紅 3 |
| M12 | 修改收貨不存供應商批號 | 紅 1 |
| M13 | 上架不存供應商批號 | 紅 1 |
| M14 | 上架不帶收貨明細的批號 | 紅 1 |
| M15 | 服務層不檢查起點廠權限 | 初版存活 → 補服務層測試後紅 1 |
| M16 | 「對到幾個我方批」不過濾邊的種類 | **等價**：根節點（供應商）不會被展開，從根出發的邊只有起點邊 |

**測試**

| 測試 | 數量 | 守什麼 |
|---|---|---|
| `SmartFactory.MES.Tests/INV/LotTrace/SupplierLotLookupTests.cs`（新；純函式＋InMemory） | 11 方法（12 案例） | 有效值兩條規則；簡化模式用收貨明細；分兩次上架各自只對到自己那份；同批混兩個供應商批只算相符的量；同一供應商批號收好幾次合併、跨單據加總；只限廠與供應商、草稿作廢不算；條件空白；大小寫；顯示只列有的、不夾帶沒被要求的批；服務層無權限廠回 null（M15） |
| `LotTraceControllerTests` | ＋7 | 固定正向、合併一棵樹、算召回、回填查詢列；缺供應商或批號；查不到；箱號優先；匯出表頭與批列帶供應商批號；批號查詢的庫存列帶供應商批號；服務回 null 不炸 |
| `LotTraceWalkerTests` | ＋4 | 兩個起點批共用的工單只出現一次；起點批在無權限廠只留邊界節點；深度從根算起；深度超出範圍丟例外 |
| `WarehouseApiControllerTests.PutAway_SupplierLotNo_RecordedOnDetail_AndLotDefaultsFromLine` | ＋1 | 上架明細記供應商批號；沒指定批號時用收貨明細的 |
| `PurchaseServiceTests.CreateGoodsReceipt_SupplierLotNo_IsTrimmed_BlankStoredAsNull`／`PurchaseServiceUpdateTests` | ＋1（Theory）／既有加斷言 | 新增與修改都去空白、空白存 null |
| `LotTraceabilityKeyFlowTests.收貨到銷退整條鏈_追溯服務正反向都走得通`（整合，兩種模式） | 既有 2 支加斷言 | 簡化模式供應商批號填在收貨明細、完整模式上架時另填（上架明細優先，收貨明細那個查不到）；從供應商批號出發的圖除了根節點那一層，與從批號正向追的**每條邊完全相同**；召回範圍數量一致；顯示帶出供應商批號 |

全量回歸（最終 tree，2026-12-21）：單元測試 6,120 通過／0 失敗（＋30）；整合測試（私有庫）942 通過／0 失敗／16 略過（既有）。第一輪整合 1 紅是 `ManualIndexIntegrationTests` 的手冊切塊數釘值（1040 → 實測 1048，三頁手冊補字，頁數不變），更新註記後重跑該類別與檢索基準 35 通過／2 略過。`ManualRetrievalBenchmarkTests.題庫的檢索品質不得倒退` Recall@5 = 45／52（門檻 44；第 6 步因新頁稀釋掉到 44，這次回到 45——新增內容沒有再擠掉任何題目）。`scripts/check-snapshot-drift.sh` 綠。

**使用手冊**：`pur/goods-receipt.html` 明細欄位補「批號」「供應商批號」；`mobile/putaway.html` 步驟二新增一步（供應商批號、批號預設）；
`inv/lot-trace.html` 新增〈從供應商批號查（供應商召回）〉一節與截圖、查詢條件與節點欄位說明；`lot-trace.png`、`lot-trace-recall.png` 中英重拍（查詢列多了供應商兩欄、仍在庫多一欄）。
搜尋索引已重建。截圖用一次性庫 `PZ_LotTraceA1_Shot`（自私有測試庫複製）與 :5111 實例，示意資料另加兩張同一供應商批號的進貨單；截完已停止實例並刪除資料庫。

### 10.9 第 9 步：手機追溯摘要（2026-12-21 完成）

F4 的「第二步」：現場拿著一箱料或一張標籤，掃一下回答兩件事——這一批**直接**從哪裡來、出問題要召回**多大範圍**。完整的樹、逐張單據與列印留在桌機。

**「反向一層」的解讀**：BFS 的深度把批號與工單算成不同層，所以「一層」若照字面取深度 1，成品批的來源只會是一個工單節點，看不到用了哪一批料——現場最常問的正是這個。
因此反向取**深度 2**（`LotTraceMobileSummaryBuilder.BackwardDepth`）：直接來源（`EdgesTo(起點)`）＋**工單來源底下的投入批**（`WorkOrderInput` 邊）。
供應商、客戶（銷退）、換批與跨廠調撥的來源本身就是終點或單一批，不再往前。正向沿用預設深度（30），召回範圍與桌機完全同一套 `BuildRecallAsync`。

**端點** `GET /api/mobile/inv/lot-trace?code=&productCode=`（`Api/Mobile/MobileLotTraceController`）

- **雙重權限**：手機動作 `Inv／LotTrace`（`ACT-IV-TRACE`，Program.cs 種子，照一般規則自動補給已有倉儲模組的角色）**且**桌機選單 `LotTrace` 的讀取權。
  只看手機權限的話，作業人員（桌機預設沒有批號追溯，因為結果列出客戶與供應商）會因自動補權而繞過桌機的限制；動作名稱直接寫明「另需桌機批號追溯的讀取權」。
- 起點：先當箱號（`ResolveContainerAsync`，與桌機同一個；箱子已清空取最後一次裝的批），不是箱號再當**目前廠**的批號。
  手機只掃得到批號標籤、不知道品號，所以以 `(PlantId, LotNo)` 找品號：一個 → 直接追；多個 → 回 `candidates`（最多 20，另回 `more`）讓使用者選，再帶 `productCode` 重查；零個 → 404。
  查詢明確 `IgnorePlantFilter()`＋自帶廠別條件（R43），不靠全域過濾。
- 只有 GET，歸在 `StalePlantContextFilter.MobileOtherControllers`（不檢查廠別快照；過濾器本來就放行 GET）。`Api.Mobile` 命名空間的控制器必須逐支歸類，
  第一次全量回歸就是這支守門紅（篩選子集合沒抓到：測試名稱不含 Mobile，命名空間只在 InlineData 參數裡）；另加一支測試釘住「只有 GET」這個前提。
- 新部分索引 `IX_StockMovements_PlantId_LotNo`（`WHERE "LotNo" <> ''`，migration `20261221060041_INV_LotTraceMobileIndex`）：原有索引都以品號開頭，只有批號時用不上；EXPLAIN（關 seqscan）確認走新索引。
- 回傳：起點（含箱號、供應商批號）、來源列（種類、關係、數量、單號、工單投入批）、未連結入庫量與起始前量、召回五區的**筆數**（客戶數只算扣銷退後仍有量的；出貨單張數不含銷退單；仍在庫附儲位數與批數）、正向是否截斷，以及兩個帶好條件的桌機連結（`/LotTrace?...&direction=Backward|Forward&searched=true`）。
- D7：來源或投入是無權限的其他廠時，不帶廠別、批號、單號、往來對象，只有數量。

**畫面** `wwwroot/mobile/inv/lot-trace.html`＋`lot-trace.page.js`：倉儲作業清單加入口卡；掃描／輸入 → 候選品號或結果；支援 `?code=` 深連結。唯讀、一律要連線（斷線保護只管送出）。
工單來源的單號清單排除工單號本身（完工入庫的單號就是工單號，截圖時發現重複顯示）。i18n `lottrace.*` 中英；SW 快取版號 v56 → v57 並預快取兩個新檔。

**突變驗證**（每項跑 `LotTraceMobile`／`MobileLotTrace` 單元測試，跑完還原並比對 md5）：

| # | 突變 | 結果 |
|---|---|---|
| M1 | 不查桌機批號追溯讀取權 | 紅 1 |
| M2 | 不查手機動作權限 | 紅 1 |
| M3 | 反向用預設深度（不是 2） | 紅 1 |
| M4 | 箱號不優先 | 紅 1 |
| M5 | 候選門檻放寬為 2 個品號以上 | 紅 1 |
| M6 | 候選超過上限也不標「還有更多」 | 初版存活 → 補 20／21 個品號的邊界測試後紅 1 |
| M7 | 批號查詢不限目前廠 | 紅 1 |
| M8 | 帶了品號也不過濾 | 紅 1 |
| M9 | 工單來源不列投入批 | 紅 1 |
| M10 | 投入不限 `WorkOrderInput` 邊 | **等價**：反向圖裡指向工單節點的邊只有 `WorkOrderInput`（`LotTraceWalker` 只在這裡建往工單的邊），過濾是防禦性的 |
| M11–M14、M20 | 其他廠來源不剝廠別／批號／單號／往來對象，投入不剝批號 | 各紅 1 |
| M15 | 全數銷退的客戶也算 | 紅 1 |
| M16 | 出貨單張數含銷退單 | 紅 1 |
| M17 | 在庫批數不去重 | 紅 1 |
| M18 | 截斷提示取反向圖的 | 初版存活（測試的正反向都給截斷）→ 補「反向截斷、正向沒截斷不提示」後紅 1 |
| M19 | 起始前量不帶 | 紅 1 |
| M21 | 箱號不轉大寫 | 紅 1 |

**測試**

| 測試 | 數量 | 守什麼 |
|---|---|---|
| `SmartFactory.MES.Tests/INV/LotTrace/LotTraceMobileSummaryTests.cs`（新；純函式） | 5 | 來源與工單投入批（排序、未管控批號、他廠剝除）；未連結入庫量與起始前量；召回筆數（全退客戶不算、銷退單不算張數、在庫批去重）；截斷提示只看正向（M18）；圖的方向給反了丟例外 |
| `SmartFactory.MES.Tests/Mobile/MobileLotTraceControllerTests.cs`（新；InMemory） | 14 方法（16 案例） | 403 ×3（無手機權限／無桌機讀取權／無角色）；空白 400；唯一批號直接追、反向深度 2 正向預設；供應商來源與供應商批號；同批號多品號回候選、帶品號就追那一個；候選 20／21 個的上限邊界（M6）；只有 GET 才能留在不檢查廠別快照的名單；他廠或查無 404；箱號優先；無廠別 404；桌機連結跳脫 |
| `LotTraceabilityKeyFlowTests`（整合，PostgreSQL） | 既有 2 支加斷言 | 同一條收貨到銷退的鏈上：成品批的來源是工單（數量、兩個投入批）、客戶 1；原料批的來源是供應商（數量、收貨單號、供應商批號），在庫儲位數與召回報表一致；查無批號 404 |

全量回歸（最終 tree，2026-12-21）：單元測試 6,144 通過／0 失敗（＋24）；整合測試（私有庫）942 通過／0 失敗／16 略過（既有）。第一輪單元 2 紅：上述廠別快照歸類，以及重建搜尋索引後又改了手冊一句（重建一次）。
`ManualIndexIntegrationTests` 頁數 185 → 186、切塊 1048 → 1055（實測）；`ManualRetrievalBenchmarkTests` Recall@5 = 45／52（門檻 44，沒有變）。`scripts/check-snapshot-drift.sh` 綠（兩個上下文）。

**使用手冊**：新增 `mobile/lot-trace.html`（中英，截圖 `lot-trace.png` 為掃成品箱的結果）；手機各頁側欄、`mobile/index.html` 倉儲卡片、`sys/mobile-permission.html` 動作清單、`inv/lot-trace.html` 權限與相關畫面各補一處。
`inv-list.png` 不重拍：新卡片在第一屏以下，舊圖可見範圍不變。搜尋索引已重建。截圖用一次性庫 `PZ_LotTraceA1_Shot` 與 :5111 實例（該庫 Admin 沒有任何手機權限，截圖前另授倉儲模組全部動作）；截完已停止實例並刪除資料庫。

### 10.10 瀏覽器層測試補齊（2026-12-23）

2026-12-23 盤點「已完成項目各層測試」時發現：桌面追溯頁與手機追溯摘要只有單元、整合與流程測試，
沒有任何 Playwright 走過「送出查詢 → 畫出結果」。`MenuWalkSmokeTests` 只開頁不送查詢，手機頁又不在選單上。
品號是 select2 下拉，值沒寫回、或手機頁讀錯 API 欄位大小寫，畫面都只會靜默停在原地，所以補上：

- `UITests/INV/LotTraceUiTests.cs`：反向（成品批 → 工單 → 原料批與供應商）、正向（原料批 → 成品批，召回範圍列出出貨單與客戶）、
  沒選品號時顯示條件不足警告、不畫樹。
- `UITests/Mobile/MobileLotTraceE2ETests.cs`：輸入成品批號後，起點、反向一層來源、已出貨客戶數都填上，「在桌機看」連到同一起點；查不到的批號出錯誤提示、不顯示結果。
- 資料（`LotTraceSeed`）：測試前直接寫四筆批號異動，結束一定刪掉。追溯引擎只讀 `StockMovements`，而 E2E 種子刻意不帶批號。
  工單號用不存在的 `UIT-A1-WO`，免得流程測試留在種子工單上的異動混進樹裡、結果跟執行順序有關。
- **踩到**：第一次跑樹裡只有起點。`trace_start_utc` 是 migration 執行當下寫入的，乾淨庫上只比 app 啟動早幾秒，
  寫「幾天前」的異動全部被 D5 排除。改成以起始時間為基準往後排（舊庫就取一小時前）。
  CI 與本機專屬庫都是乾淨庫，用固定的過去時刻寫測試資料，在這裡一律會被排除。
- 突變驗證：把桌面品號下拉改名（值送不到伺服器）、手機頁 `s.lotNo` 改成 `s.lotno`，對應的測試都紅了，還原後綠。
  本機專屬庫 `PZ_E2EUI_a1`、:5111，新測試加 `MenuWalkSmokeTests` 共 8 支全綠。
