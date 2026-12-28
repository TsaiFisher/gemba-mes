using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.ACT.Services;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.PUR.Models;
using Xunit;

namespace SmartFactory.MES.Tests.ACT;

/// <summary>
/// 批號追溯鍵漏填稽核 <c>TRACE_KEY_MISSING</c>（lot-traceability-a1.md §6.3）。
///
/// <para>流程整合測試守程式路徑，這一條守正式資料：寫入端漏帶鍵、或查不到工單而留空，第一筆資料出現就列出來。
/// 每一個「該報」都配一個「不該報」——只看「該報」的話，一支「缺鍵就報」的稽核也會通過，
/// 而那會把起始前的舊資料、沒有工單的發退料單全部報出來，清單沒人看得完。</para>
/// </summary>
public class TraceKeyMissingAuditTests : TestBase
{
    private const string Plant = "P001";
    private static readonly DateTime TraceStart = new(2026, 12, 18, 7, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime After  = TraceStart.AddDays(1);
    private static readonly DateTime Before = TraceStart.AddDays(-1);
    private readonly DataAuditService _svc;

    public TraceKeyMissingAuditTests()
    {
        _svc = new DataAuditService(_context, TodayClock());
        _context.SystemParams.Add(new SystemParam { Key = ProjectZSystemParamKeys.TraceStartUtc, Value = "2026-12-18T07:00:00Z" });
        _context.SaveChanges();
    }

    private void Move(string docNo, string typeCode, string category, string? wo = null, string? partner = null,
        DateTime? createdAt = null, int direction = -1, int line = 1, string lot = "L1", string plant = Plant)
    {
        _context.StockMovements.Add(new StockMovement
        {
            DocNo = docNo, DocLineNo = line, TypeCode = typeCode, TypeCategory = category,
            PlantId = plant, ProductCode = "MAT-A", LocationCode = "L1", LotNo = lot,
            StockQty = 10m, Qty = 10m, StockUomCode = "PCS", UomCode = "PCS",
            Direction = direction, UnitCost = 1m, TotalCost = 10m,
            MovementDate = new DateOnly(2026, 12, 19),
            WorkOrderId = wo, PartnerCode = partner,
            CreatedAt = createdAt ?? After,
        });
        _context.SaveChanges();
    }

    private Task<List<AuditFailureDetail>> Audit(string? plant = Plant) => _svc.AuditTraceKeyMissingAsync(plant);

    // ── 起始時間 ──────────────────────────────────────────────

    [Fact]
    public async Task 起始時間以後缺往來對象_報()
    {
        Move("GS-1", "GS", "Sales");

        var f = Assert.Single(await Audit());
        Assert.Equal("TRACE_KEY_MISSING", f.AuditType);
        Assert.Equal("GS-1", f.DocId);
        Assert.Equal(Plant, f.PlantId);
        Assert.Equal(1m, f.DifferenceAmount);
        Assert.Equal(AuditMessages.TraceKeyMissingPartner, f.MessageKey);
        Assert.Equal(new[] { "GS-1", "GS", "1" }, f.MessageArgs);
    }

    /// <summary>D5 不回填：起始以前的異動本來就沒有鍵。</summary>
    [Fact]
    public async Task 起始時間以前的異動_不報()
    {
        Move("GS-1", "GS", "Sales", createdAt: Before);
        Assert.Empty(await Audit());
    }

    [Fact]
    public async Task 有帶鍵_不報()
    {
        Move("GS-1", "GS", "Sales", partner: "C001");
        Move("WO-1", "IT", "Production", wo: "WO-1", direction: 1);
        Assert.Empty(await Audit());
    }

    /// <summary>沒有起始時間就沒有「應填」的起點；全部歷史異動都會被報，那是雜訊不是發現。</summary>
    [Fact]
    public async Task 系統參數不存在_不報()
    {
        _context.SystemParams.RemoveRange(_context.SystemParams);
        _context.SaveChanges();
        Move("GS-1", "GS", "Sales");
        Assert.Empty(await Audit());
    }

    /// <summary>寫入端會把空白正規化成 null，但資料若是空字串（例如手動修過），一樣是沒有鍵。</summary>
    [Fact]
    public async Task 空字串視同缺鍵()
    {
        Move("GS-1", "GS", "Sales", partner: "");
        Assert.Single(await Audit());
    }

    // ── 作廢沖回 ──────────────────────────────────────────────

    /// <summary>起始前過帳、起始後作廢：沖回照抄原異動的鍵（D2），原異動沒有，沖回也就沒有——不是漏填。</summary>
    [Fact]
    public async Task 起始前過帳起始後作廢的沖回_不報()
    {
        Move("GS-1", "GS", "Sales", createdAt: Before, direction: -1);
        Move("GS-1", "GS", "Sales", createdAt: After,  direction: 1);
        Assert.Empty(await Audit());
    }

    /// <summary>同一張單起始前有異動，不代表之後的同方向異動也豁免（例如分批出貨的第二批漏帶鍵）。</summary>
    [Fact]
    public async Task 起始前有異動但起始後是同方向的新異動_照報()
    {
        Move("GS-1", "GS", "Sales", createdAt: Before, direction: -1);
        Move("GS-1", "GS", "Sales", createdAt: After,  direction: -1);
        Assert.Single(await Audit());
    }

    /// <summary>沖回豁免要對到同一行同一批：別行的起始前異動不能替這一行作保。</summary>
    [Fact]
    public async Task 起始前反方向異動在別行_照報()
    {
        Move("GS-1", "GS", "Sales", createdAt: Before, direction: -1, line: 1);
        Move("GS-1", "GS", "Sales", createdAt: After,  direction: 1,  line: 2);
        Assert.Single(await Audit());
    }

    // ── 工單：來源單據 ────────────────────────────────────────

    /// <summary>完工入庫、後沖不是任何單據表的列，認不出來源＝照類別預設要求。新增的入口也落在這裡。</summary>
    [Fact]
    public async Task 完工入庫缺工單_報()
    {
        Move("WO-1", "IT", "Production", direction: 1);
        Move("WO-1-BF", "IO", "Production");

        var findings = await Audit();
        Assert.Equal(new[] { "WO-1", "WO-1-BF" }, findings.Select(f => f.DocId).ToArray());
        Assert.All(findings, f => Assert.Equal(AuditMessages.TraceKeyMissingWorkOrder, f.MessageKey));
    }

    private void Slip(string id, string sourceType, string sourceId) =>
        _context.MaterialSlips.Add(new MaterialSlip
        {
            SlipId = id, SlipNo = id, Category = MaterialSlipCategory.InternalIssue,
            Status = MaterialSlipStatus.Posted, SourceDocType = sourceType, SourceDocId = sourceId, PlantId = Plant,
        });

    [Fact]
    public async Task 發退料單_來源是工單卻沒寫工單_報()
    {
        Slip("MI-1", "WorkOrder", "WO-1");
        Slip("MI-2", "OutsourcePurchaseOrder", "OPO-1");   // 委外採購單對應多張工單時寫入端留空：接不上，要讓人知道
        _context.SaveChanges();
        Move("MI-1", "IO", "Production");
        Move("MI-2", "IO", "Production");

        Assert.Equal(new[] { "MI-1", "MI-2" }, (await Audit()).Select(f => f.DocId).ToArray());
    }

    [Fact]
    public async Task 發退料單_沒有工單來源_不報()
    {
        Slip("MI-1", "", "");                 // 手開、沒有來源單據（SourceDocId 必填，沒有來源時是空字串）
        Slip("MI-2", "Manual", "REQ-1");      // 來源不是工單也不是委外採購單
        _context.SaveChanges();
        Move("MI-1", "IO", "Production");
        Move("MI-2", "IR", "Production", direction: 1);

        Assert.Empty(await Audit());
    }

    [Fact]
    public async Task INV重工發退料單_不帶工單是設計_不報()
    {
        _context.ReworkMaterialDocs.Add(new ReworkMaterialDoc
        {
            ReworkMaterialDocId = "RW-1", IssueDate = new DateOnly(2026, 12, 19), TypeCode = "RI",
            WorkOrderCode = "WO-1", CreatedBy = "u", PlantId = Plant,
        });
        _context.SaveChanges();
        Move("RW-1", "RI", "Rework");

        Assert.Empty(await Audit());
    }

    /// <summary>認不出來源的重工異動（例如 MFG 重工工單的發料，單號不在 INV 重工單裡）照預設要求。</summary>
    [Fact]
    public async Task 重工異動認不出來源_報()
    {
        Move("RX-1", "RI", "Rework");
        Assert.Single(await Audit());
    }

    private void OutsourceDoc(string id, string? dispatch = null, string? woCode = null, string? opo = null) =>
        _context.OutsourceMaterialDocs.Add(new OutsourceMaterialDoc
        {
            OutsourceMaterialDocId = id, IssueDate = new DateOnly(2026, 12, 19), TypeCode = "OO",
            SupplierCode = "S001", CreatedBy = "u", PlantId = Plant,
            DispatchId = dispatch, WorkOrderCode = woCode, OutsourcePurchaseOrderId = opo,
        });

    [Fact]
    public async Task 庫存委外發退料單_沒有任何工單線索_只要求加工廠()
    {
        OutsourceDoc("OM-1");
        _context.SaveChanges();
        Move("OM-1", "OO", "Outsource", partner: "S001");
        Assert.Empty(await Audit());
    }

    [Theory]
    [InlineData("D-1", null, null)]
    [InlineData(null, "WO-X", null)]
    [InlineData(null, null, "OPO-1")]
    public async Task 庫存委外發退料單_有工單線索卻沒寫工單_報(string? dispatch, string? woCode, string? opo)
    {
        OutsourceDoc("OM-1", dispatch, woCode, opo);
        _context.SaveChanges();
        Move("OM-1", "OO", "Outsource", partner: "S001");

        var f = Assert.Single(await Audit());
        Assert.Equal(AuditMessages.TraceKeyMissingWorkOrder, f.MessageKey);
    }

    /// <summary>兩個鍵都缺：各列一筆，訊息不同（處理方式也不同）。</summary>
    [Fact]
    public async Task 委外發料兩個鍵都缺_各列一筆()
    {
        Move("OO-X", "OO", "Outsource");

        var keys = (await Audit()).Select(f => f.MessageKey).OrderBy(k => k).ToArray();
        Assert.Equal(new[] { AuditMessages.TraceKeyMissingPartner, AuditMessages.TraceKeyMissingWorkOrder }, keys);
    }

    [Fact]
    public async Task 委外收回缺工單_報()
    {
        _context.OutsourceReceipts.Add(new OutsourceReceipt
            { OutsourceReceiptId = "ORC-1", OutsourcePurchaseOrderId = "OPO-1", PlantId = Plant, SupplierCode = "S001" });
        _context.SaveChanges();
        Move("ORC-1", "OI", "Purchase", partner: "S001", direction: 1);

        var f = Assert.Single(await Audit());
        Assert.Equal(AuditMessages.TraceKeyMissingWorkOrder, f.MessageKey);
    }

    private void Receipt(string id, string? sourceType, string? sourceId) =>
        _context.GoodsReceipts.Add(new GoodsReceipt
        {
            GoodsReceiptId = id, ReceiptDate = new DateOnly(2026, 12, 19), CreatedBy = "u",
            SupplierCode = "S001", PlantId = Plant, SourceDocType = sourceType, SourceDocId = sourceId,
        });

    [Fact]
    public async Task 採購收貨_一般收貨沒有工單_不報_來源是委外採購單才要()
    {
        Receipt("PI-1", null, null);
        Receipt("PI-2", "OutsourcePurchaseOrder", "OPO-1");
        _context.SaveChanges();
        Move("PI-1", "PI", "Purchase", partner: "S001", direction: 1);
        Move("PI-2", "PI", "Purchase", partner: "S001", direction: 1);

        var f = Assert.Single(await Audit());
        Assert.Equal("PI-2", f.DocId);
    }

    // ── 範圍與彙總 ────────────────────────────────────────────

    /// <summary>報廢（NCR 製程檢驗才帶工單，條件式）、調撥（D2 刻意不帶）、調整、借出、樣品：都不要求。</summary>
    [Fact]
    public async Task 不要求鍵的類別_不報()
    {
        Move("IJ-1", "IJ", "Scrap");
        Move("WT-1", "WP", "Transfer");
        Move("IA-1", "IA", "Adjustment", direction: 1);
        Move("LN-1", "IL", "Loan");
        Move("SP-1", "SO", "Sample");
        Assert.Empty(await Audit());
    }

    /// <summary>寫入端漏帶鍵時整張單每一行都缺：一張單一種缺鍵一筆，差額＝筆數，不把清單灌爆。</summary>
    [Fact]
    public async Task 同一張單多行缺同一個鍵_合成一筆()
    {
        Move("GS-1", "GS", "Sales", line: 1);
        Move("GS-1", "GS", "Sales", line: 2);
        Move("GS-1", "GS", "Sales", line: 3);

        var f = Assert.Single(await Audit());
        Assert.Equal(3m, f.DifferenceAmount);
    }

    [Fact]
    public async Task 只稽核指定的廠_不帶廠就全部()
    {
        Move("GS-1", "GS", "Sales", plant: "P001");
        Move("GS-2", "GS", "Sales", plant: "P002");

        Assert.Equal("GS-1", Assert.Single(await Audit("P001")).DocId);
        Assert.Equal(2, (await Audit(null)).Count);
    }

    /// <summary>提示類：列在結果裡給人看，但不擋關帳（沒有畫面改得了鍵，擋了是死結）。</summary>
    [Fact]
    public async Task 掛在全部稽核裡_但不擋關帳()
    {
        Move("GS-1", "GS", "Sales");

        var result = await _svc.RunAllAsync(Plant);
        var f = Assert.Single(result.Failures, x => x.AuditType == "TRACE_KEY_MISSING");
        Assert.False(f.IsBlocking);
        Assert.DoesNotContain(result.BlockingFailures, x => x.AuditType == "TRACE_KEY_MISSING");
    }
}
