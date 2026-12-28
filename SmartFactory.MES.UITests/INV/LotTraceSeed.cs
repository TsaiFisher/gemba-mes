namespace SmartFactory.MES.UITests.INV
{
    /// <summary>
    /// 批號追溯（A1）瀏覽器測試共用的最小鏈：供應商收料 → 投入工單 → 工單完工 → 出貨給客戶。
    ///
    /// <para><b>為什麼直接寫異動、不走單據流程</b>：追溯引擎只讀 <c>StockMovements</c>
    /// （<c>EfTraceMovementSource</c>），而 E2E 種子刻意不帶批號（<c>seed-e2e-fixture.sql</c> 的 ⚠️：
    /// 未啟用批號管制時批號必須是空字串）。要讓畫面長出一棵有內容的追溯樹，
    /// 用畫面一張一張建收料、領料、完工、出貨單要十幾分鐘，而這裡要驗的是「查得到、畫得出來」，
    /// 不是那四張單據的過帳——那些各有自己的流程測試。</para>
    ///
    /// <para><b>只留在測試期間</b>：四筆異動不改 <c>Inventories</c>，存在期間庫存結轉稽核會對不起來，
    /// 所以每支測試開頭先清、結尾一定清（<see cref="CleanAsync"/>）。UI 測試同一個 collection 依序執行，
    /// 不會有別的測試在這段期間跑月結。工單號 <see cref="WorkOrderId"/> 故意不在 <c>WorkOrders</c>：
    /// 用種子工單的話，流程測試留在那張工單上的未管控批號異動會混進樹裡，結果跟執行順序有關。</para>
    /// </summary>
    internal static class LotTraceSeed
    {
        public const string Plant       = "P1";
        public const string RmProduct   = "E2E-RM01";
        public const string FgProduct   = "E2E-FG01";
        public const string RmLot       = "UIT-A1-RM";
        public const string FgLot       = "UIT-A1-FG";
        public const string WorkOrderId = "UIT-A1-WO";
        public const string Partner     = "E2E-CO01";   // 種子往來對象同時是客戶與供應商
        public const string ReceiptDoc  = "UIT-A1-GR";
        public const string ShipDoc     = "UIT-A1-GS";

        private const string IdPrefix = "a1a1a1a1-0000-4000-8000-00000000000";

        public static Task CleanAsync() => SeedFixture.ExecAsync(
            $"""DELETE FROM "StockMovements" WHERE "MovementId"::text LIKE '{IdPrefix}%';""");

        public static async Task InsertAsync()
        {
            await CleanAsync();
            // 依時間先後：收 100 → 投入 60 → 完工 50 → 出貨 20。
            // CreatedAt 必須晚於追溯起始時間（D5，以 UTC CreatedAt 比較，起始以前的異動不納入）。
            // ⚠️ 起始時間是 migration 執行當下寫進去的：乾淨庫（CI、本機專屬庫）上它只比 app 啟動早幾秒，
            // 寫「幾天前」會整條被排除、樹只剩起點（2026-12-23 第一次跑就這樣紅）。
            // 所以以起始時間為基準往後排；舊庫起始時間很早，就取一小時前，不必寫未來時刻。
            await SeedFixture.ExecAsync($"""
                CREATE TEMP TABLE uit_a1_base AS
                SELECT greatest(
                         coalesce((SELECT "Value"::timestamptz FROM "SystemParams" WHERE "Key"='trace_start_utc'), '-infinity'::timestamptz)
                           + interval '1 minute',
                         now() - interval '1 hour') AS t;
                INSERT INTO "StockMovements"
                  ("MovementId","TypeCode","TypeCategory","DocNo","DocLineNo","MovementDate","PlantId","ProductCode",
                   "LocationCode","LotNo","UomCode","Qty","StockUomCode","StockQty","Direction","UnitCost","TotalCost",
                   "WorkOrderId","PartnerCode","CreatedBy","CreatedAt","Remark")
                VALUES
                  ('{IdPrefix}1','GR','Purchase',  '{ReceiptDoc}',  1,current_date-4,'{Plant}','{RmProduct}','E2E-LRAW','{RmLot}','E2E-EA',100,'E2E-EA',100, 1,10,1000,NULL,          '{Partner}','admin',(SELECT t FROM uit_a1_base)+interval '0 second','UIT A1'),
                  ('{IdPrefix}2','MI','Production','{WorkOrderId}', 1,current_date-3,'{Plant}','{RmProduct}','E2E-LRAW','{RmLot}','E2E-EA', 60,'E2E-EA', 60,-1,10, 600,'{WorkOrderId}',NULL,      'admin',(SELECT t FROM uit_a1_base)+interval '1 second','UIT A1'),
                  ('{IdPrefix}3','FG','Production','{WorkOrderId}', 2,current_date-2,'{Plant}','{FgProduct}','E2E-LFG', '{FgLot}','E2E-EA', 50,'E2E-EA', 50, 1,12, 600,'{WorkOrderId}',NULL,      'admin',(SELECT t FROM uit_a1_base)+interval '2 second','UIT A1'),
                  ('{IdPrefix}4','GS','Sales',     '{ShipDoc}',     1,current_date-1,'{Plant}','{FgProduct}','E2E-LFG', '{FgLot}','E2E-EA', 20,'E2E-EA', 20,-1,12, 240,NULL,          '{Partner}','admin',(SELECT t FROM uit_a1_base)+interval '3 second', 'UIT A1');
                DROP TABLE uit_a1_base;
                """);
        }
    }
}
