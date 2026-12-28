using SmartFactory.MES.Tests.Shared;
using Microsoft.EntityFrameworkCore;
using Moq;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.INV;

/// <summary>
/// 批號追溯地基第 2 步（lot-traceability-a1.md D2、§7 第 2 步）：過帳服務寫入追溯鍵、作廢沖回複製追溯鍵。
///
/// 這一步只改過帳服務本身；各呼叫端什麼時候帶什麼值是第 3 步（D3 填值對照表）。
/// 所以這裡直接呼叫服務、自己帶鍵，守的是「帶了就寫進去、沒帶就是 null、沖回跟著原異動走」。
///
/// 為什麼沖回的鍵特別要守：追溯算的是淨量（發料減退料、含作廢沖回）。沖回若沒帶鍵，
/// 原異動算在工單上、沖回卻算不進去，該工單的投入量就永遠多一筆已經作廢的量——
/// 數量帳本身完全正確（沖回照樣把庫存加回來），所以沒有任何既有防線會叫。
/// </summary>
public class InventoryPostingTraceKeyTests : TestBase
{
    private readonly InventoryService _invSvc;
    private readonly InventoryPostingService _postingSvc;
    private const string PlantId = "P001";
    private static readonly DateOnly Day = new(2026, 12, 18);

    public InventoryPostingTraceKeyTests()
    {
        _context.CurrentPlantId = PlantId;
        _invSvc = new InventoryService(_context);
        var dt = new Mock<IDateTimeService>();
        dt.Setup(d => d.GetLocalDate(It.IsAny<string?>())).Returns(Day);
        _postingSvc = new InventoryPostingService(_context, _invSvc,
            new Mock<IInventoryCostLayerService>().Object, new Mock<ISystemParamService>().Object, dt.Object);

        _context.Warehouses.Add(new Warehouse { WhCode = "WH01", WhName = "WH01", PlantId = PlantId });
        _context.StorageLocations.Add(new StorageLocation { WhCode = "WH01", LocationCode = "A-01", LocationName = "A-01" });
        _context.StorageLocations.Add(new StorageLocation { WhCode = "WH01", LocationCode = "A-02", LocationName = "A-02" });
        _context.ProductCategories.Add(new ProductCategory { CategoryCode = "RAW", CategoryName = "RAW", CostMethod = CostMethod.MovingAverage, IsActive = true });
        _context.Products.Add(new Product { ProductCode = "MAT001", CategoryCode = "RAW", IsActive = true });
        _context.Products.Add(new Product { ProductCode = "MAT002", CategoryCode = "RAW", IsActive = true });
        _context.SaveChanges();
    }

    private Task<List<StockMovement>> MovementsAsync(string docNo) =>
        _context.StockMovements.IgnoreQueryFilters().Where(m => m.DocNo == docNo)
            .OrderBy(m => m.DocLineNo).ThenBy(m => m.Direction).ToListAsync();

    private PostLineDetailRequest Detail(string docNo, string? wo, string? partner) => new()
    {
        PlantId = PlantId, DocNo = docNo, LineNo = 1, ProductCode = "MAT001", LocationCode = "A-01",
        Qty = 10, TypeCode = "PI", TypeCategory = "Purchase", MovementDate = Day,
        UomCode = "PC", StockUomCode = "PC", UnitPrice = 5,
        WorkOrderId = wo, PartnerCode = partner,
        UpdateQtyPutAwayAsync = _ => Task.CompletedTask,
        CheckAllLinesCompleteAsync = () => Task.FromResult(true),
        SetDocPosted = () => { },
    };

    private static SimplifiedPostLine Line(int no, string product, string? wo = null, string? partner = null) => new()
    {
        LineNo = no, ProductCode = product, LocationCode = "A-01", WhCode = "WH01",
        Qty = 10, UomCode = "PC", StockUomCode = "PC", UnitPrice = 5,
        WorkOrderId = wo, PartnerCode = partner,
        SetQtyPutAway = _ => { },
    };

    private PostDocSimplifiedRequest Simplified(string docNo, string? wo, string? partner, params SimplifiedPostLine[] lines) => new()
    {
        PlantId = PlantId, DocNo = docNo, MovementDate = Day, TypeCode = "PI", TypeCategory = "Purchase",
        WorkOrderId = wo, PartnerCode = partner, Lines = lines.ToList(), SetDocPosted = () => { },
    };

    // ── 完整模式 ────────────────────────────────────────────────────────

    [Fact]
    public async Task 完整模式_帶的鍵寫進異動()
    {
        await _postingSvc.PostLineDetailAsync(Detail("TK-D1", "WO-1", "SUP01"));
        await _context.SaveChangesAsync();

        var m = Assert.Single(await MovementsAsync("TK-D1"));
        Assert.Equal("WO-1", m.WorkOrderId);
        Assert.Equal("SUP01", m.PartnerCode);
    }

    [Fact]
    public async Task 完整模式_沒帶鍵是null()
    {
        await _postingSvc.PostLineDetailAsync(Detail("TK-D2", null, null));
        await _context.SaveChangesAsync();

        var m = Assert.Single(await MovementsAsync("TK-D2"));
        Assert.Null(m.WorkOrderId);
        Assert.Null(m.PartnerCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task 完整模式_空白鍵寫成null_不存空字串(string blank)
    {
        await _postingSvc.PostLineDetailAsync(Detail("TK-D3", blank, blank));
        await _context.SaveChangesAsync();

        var m = Assert.Single(await MovementsAsync("TK-D3"));
        Assert.Null(m.WorkOrderId);
        Assert.Null(m.PartnerCode);
    }

    [Fact]
    public async Task 完整模式_鍵前後空白會去掉()
    {
        await _postingSvc.PostLineDetailAsync(Detail("TK-D4", " WO-1 ", " SUP01 "));
        await _context.SaveChangesAsync();

        var m = Assert.Single(await MovementsAsync("TK-D4"));
        Assert.Equal("WO-1", m.WorkOrderId);
        Assert.Equal("SUP01", m.PartnerCode);
    }

    // ── 簡化模式：表頭與行層級覆寫 ─────────────────────────────────────

    [Fact]
    public async Task 簡化模式_表頭鍵套到每一行()
    {
        await _postingSvc.PostDocSimplifiedAsync(Simplified("TK-S1", "WO-1", "SUP01",
            Line(1, "MAT001"), Line(2, "MAT002")));
        await _context.SaveChangesAsync();

        var ms = await MovementsAsync("TK-S1");
        Assert.Equal(2, ms.Count);
        Assert.All(ms, m => { Assert.Equal("WO-1", m.WorkOrderId); Assert.Equal("SUP01", m.PartnerCode); });
    }

    [Fact]
    public async Task 簡化模式_行上有值以行為準_沒值沿用表頭()
    {
        // 一張委外發料單涵蓋兩張工單的情境：第 1 行屬 WO-A、第 2 行沒指定就用表頭的 WO-H
        await _postingSvc.PostDocSimplifiedAsync(Simplified("TK-S2", "WO-H", "SUP-H",
            Line(1, "MAT001", wo: "WO-A", partner: "SUP-A"),
            Line(2, "MAT002")));
        await _context.SaveChangesAsync();

        var ms = await MovementsAsync("TK-S2");
        Assert.Equal(("WO-A", "SUP-A"), (ms[0].WorkOrderId, ms[0].PartnerCode));
        Assert.Equal(("WO-H", "SUP-H"), (ms[1].WorkOrderId, ms[1].PartnerCode));
    }

    [Fact]
    public async Task 簡化模式_行上是空白_沿用表頭而不是蓋成空()
    {
        await _postingSvc.PostDocSimplifiedAsync(Simplified("TK-S3", "WO-H", "SUP-H",
            Line(1, "MAT001", wo: "", partner: "  ")));
        await _context.SaveChangesAsync();

        var m = Assert.Single(await MovementsAsync("TK-S3"));
        Assert.Equal("WO-H", m.WorkOrderId);
        Assert.Equal("SUP-H", m.PartnerCode);
    }

    [Fact]
    public async Task 簡化模式_表頭與行都沒帶_是null()
    {
        await _postingSvc.PostDocSimplifiedAsync(Simplified("TK-S4", null, null, Line(1, "MAT001")));
        await _context.SaveChangesAsync();

        var m = Assert.Single(await MovementsAsync("TK-S4"));
        Assert.Null(m.WorkOrderId);
        Assert.Null(m.PartnerCode);
    }

    // ── 作廢沖回（VoidDocAsync）───────────────────────────────────────

    [Fact]
    public async Task 作廢沖回_每一筆都帶回原異動自己的鍵()
    {
        await _postingSvc.PostDocSimplifiedAsync(Simplified("TK-V1", "WO-H", "SUP-H",
            Line(1, "MAT001", wo: "WO-A"),
            Line(2, "MAT002", wo: "WO-B", partner: "SUP-B")));
        await _context.SaveChangesAsync();

        await _postingSvc.VoidDocAsync(new VoidDocRequest
        {
            PlantId = PlantId, DocNo = "TK-V1", Reason = "t", SetDocVoid = () => { },
        });
        await _context.SaveChangesAsync();

        var ms = await MovementsAsync("TK-V1");
        Assert.Equal(4, ms.Count);
        foreach (var line in ms.GroupBy(m => m.DocLineNo))
        {
            var orig = Assert.Single(line, m => m.Direction == 1);
            var rev  = Assert.Single(line, m => m.Direction == -1);
            Assert.Equal(orig.WorkOrderId, rev.WorkOrderId);
            Assert.Equal(orig.PartnerCode, rev.PartnerCode);
        }
        // 淨量以工單分組必須歸零——這就是追溯算投入量的方式
        Assert.All(ms.GroupBy(m => m.WorkOrderId),
            g => Assert.Equal(0m, g.Sum(m => m.StockQty * m.Direction)));
    }

    [Fact]
    public async Task 作廢沖回_原異動沒有鍵_沖回也沒有()
    {
        // 追溯起始以前的舊異動：沒有鍵。沖回不得憑空補上鍵（不回填，future-outlook-2027.md §9 #3）
        _context.Inventories.Add(new Inventory
        {
            PlantId = PlantId, ProductCode = "MAT001", LocationCode = "A-01", LotNo = "", QtyOnHand = 10, UnitCost = 5,
        });
        _context.StockMovements.Add(new StockMovement
        {
            PlantId = PlantId, TypeCode = "PI", DocNo = "TK-V2", DocLineNo = 1, MovementDate = Day,
            ProductCode = "MAT001", LocationCode = "A-01", LotNo = "", UomCode = "PC", Qty = 10,
            StockUomCode = "PC", StockQty = 10, Direction = 1, UnitCost = 5, TotalCost = 50,
        });
        await _context.SaveChangesAsync();

        await _postingSvc.VoidDocAsync(new VoidDocRequest
        {
            PlantId = PlantId, DocNo = "TK-V2", SetDocVoid = () => { },
        });
        await _context.SaveChangesAsync();

        var rev = Assert.Single(await MovementsAsync("TK-V2"), m => m.Direction == -1);
        Assert.Null(rev.WorkOrderId);
        Assert.Null(rev.PartnerCode);
    }

    // ── 作廢沖回（VoidByMovementsAsync，淨額沖回）───────────────────────

    [Fact]
    public async Task 淨額沖回_帶回原異動的鍵()
    {
        await _postingSvc.PostDocSimplifiedAsync(Simplified("TK-N1", "WO-1", "CUS01", Line(1, "MAT001")));
        await _context.SaveChangesAsync();

        var originals = await MovementsAsync("TK-N1");
        await _postingSvc.VoidByMovementsAsync(originals, new VoidByMovementsRequest { VoidDate = Day });
        await _context.SaveChangesAsync();

        var rev = Assert.Single(await MovementsAsync("TK-N1"), m => m.Direction == -1);
        Assert.Equal("WO-1", rev.WorkOrderId);
        Assert.Equal("CUS01", rev.PartnerCode);
    }

    [Fact]
    public async Task 淨額沖回_同一行混有舊異動與帶鍵異動_各自沖回各自的鍵()
    {
        // 同一單號同一行：一筆起始前的舊異動（沒有鍵）＋一筆之後帶鍵的過帳。
        // 若追溯鍵沒進分組，兩筆會被併成一組、沖回只會帶到其中一邊的鍵，
        // 另一邊的淨量就留在錯的工單上（或該沖的工單沒被沖到）。
        _context.Inventories.Add(new Inventory
        {
            PlantId = PlantId, ProductCode = "MAT001", LocationCode = "A-01", LotNo = "", QtyOnHand = 20, UnitCost = 5,
        });
        StockMovement Mv(string? wo) => new()
        {
            PlantId = PlantId, TypeCode = "PI", TypeCategory = "Purchase", DocNo = "TK-N2", DocLineNo = 1, MovementDate = Day,
            ProductCode = "MAT001", LocationCode = "A-01", LotNo = "", UomCode = "PC", Qty = 10,
            StockUomCode = "PC", StockQty = 10, Direction = 1, UnitCost = 5, TotalCost = 50, WorkOrderId = wo,
        };
        _context.StockMovements.AddRange(Mv(null), Mv("WO-NEW"));
        await _context.SaveChangesAsync();

        var originals = await MovementsAsync("TK-N2");
        await _postingSvc.VoidByMovementsAsync(originals, new VoidByMovementsRequest { VoidDate = Day });
        await _context.SaveChangesAsync();

        var all = await MovementsAsync("TK-N2");
        var revs = all.Where(m => m.Direction == -1).ToList();
        Assert.Equal(2, revs.Count);
        Assert.Contains(revs, r => r.WorkOrderId == null && r.StockQty == 10m);
        Assert.Contains(revs, r => r.WorkOrderId == "WO-NEW" && r.StockQty == 10m);
        Assert.All(all.GroupBy(m => m.WorkOrderId),
            g => Assert.Equal(0m, g.Sum(m => m.StockQty * m.Direction)));
    }

    [Fact]
    public async Task 淨額沖回_重複作廢仍是no_op()
    {
        // 追溯鍵加進分組後，原本「重複作廢不再多寫」的保證不能被破壞
        await _postingSvc.PostDocSimplifiedAsync(Simplified("TK-N3", "WO-1", null, Line(1, "MAT001")));
        await _context.SaveChangesAsync();

        for (var i = 0; i < 2; i++)
        {
            var current = await MovementsAsync("TK-N3");
            await _postingSvc.VoidByMovementsAsync(current, new VoidByMovementsRequest { VoidDate = Day });
            await _context.SaveChangesAsync();
        }

        Assert.Equal(2, (await MovementsAsync("TK-N3")).Count);
    }

    // ── 調撥不寫鍵 ──────────────────────────────────────────────────────

    [Fact]
    public async Task 同廠調撥_撥出撥入都不帶鍵()
    {
        // D2／D4：調撥不是轉換也不是交接，批號去向由撥出／撥入的單號＋行號配對推得
        await _postingSvc.PostDocSimplifiedAsync(Simplified("TK-T0", "WO-1", "SUP01", Line(1, "MAT001")));
        await _context.SaveChangesAsync();

        await _postingSvc.PostSamePlantTransferAsync(new PostSamePlantTransferRequest
        {
            PlantId = PlantId, DocNo = "TK-T1", MovementDate = Day, SetDocPosted = () => { },
            Lines = new List<TransferLine>
            {
                new() { LineNo = 1, ProductCode = "MAT001", FromLocationCode = "A-01", ToLocationCode = "A-02", StockQty = 4, SetQtyPutAway = _ => { } },
            },
        });
        await _context.SaveChangesAsync();

        var ms = await MovementsAsync("TK-T1");
        Assert.Equal(2, ms.Count);
        Assert.All(ms, m => { Assert.Null(m.WorkOrderId); Assert.Null(m.PartnerCode); });
    }

    // ── 正規化函式 ──────────────────────────────────────────────────────

    [Theory]
    [InlineData(null, null)]
    [InlineData("", null)]
    [InlineData("  \t", null)]
    [InlineData("WO-1", "WO-1")]
    [InlineData(" WO-1\t", "WO-1")]
    public void TraceKey_空白變null_其餘去頭尾空白(string? input, string? expected)
        => Assert.Equal(expected, InventoryPostingService.TraceKey(input));
}
