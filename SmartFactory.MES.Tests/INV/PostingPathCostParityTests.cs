using Microsoft.EntityFrameworkCore;
using Moq;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Services;
using SmartFactory.MES.Tests.Shared;
using Xunit;

namespace SmartFactory.MES.Tests.INV;

/// <summary>
/// 逐行過帳與簡化模式共用同一段計價（<c>InventoryPostingService.ApplyCostingAsync</c>）：同一筆異動走哪一條，單位成本都一樣。
///
/// <para>2026-12-28 之前是兩份各自維護的程式，客供倉的判斷只加進其中一份（2026-12-26 檢測 F2）。
/// 這裡釘住自有料的規則——匯率換算、退回取原成本、FIFO 入庫要有單價——兩條都走一次；客供料見
/// <see cref="CustomerSuppliedCostingTests"/>。</para>
/// </summary>
public class PostingPathCostParityTests : TestBase
{
    private const string P = "P001", Loc = "LOC1", Ma = "MAT-A", Fifo = "MAT-F";
    private static readonly DateOnly D = new(2026, 3, 1);
    private readonly InventoryPostingService _svc;

    public PostingPathCostParityTests()
    {
        _context.CurrentPlantId = P;
        _svc = new InventoryPostingService(_context, new InventoryService(_context), new InventoryCostLayerService(_context),
            new Mock<ISystemParamService>().Object, new Mock<IDateTimeService>().Object);

        _context.Warehouses.Add(new Warehouse { WhCode = "WH01", WhName = "原料倉", PlantId = P, WarehouseType = WarehouseType.Raw });
        _context.StorageLocations.Add(new StorageLocation { WhCode = "WH01", LocationCode = Loc, LocationName = Loc });
        foreach (var (cat, method, product) in new[] { ("RAW", CostMethod.MovingAverage, Ma), ("RAWF", CostMethod.Fifo, Fifo) })
        {
            _context.ProductCategories.Add(new ProductCategory { CategoryCode = cat, CategoryName = cat, CostMethod = method, IsActive = true });
            _context.Products.Add(new Product { ProductCode = product, CategoryCode = cat, IsActive = true });
        }
        _context.SaveChanges();
    }

    private async Task<decimal?> PostAsync(bool simplified, string doc, string type, string category, string product, decimal qty,
        decimal? price = null, decimal rate = 1m, string? source = null, bool workOrderMaterial = false)
    {
        int? sourceLine = source == null ? null : 1;
        if (simplified)
            await _svc.PostDocSimplifiedAsync(new PostDocSimplifiedRequest
            {
                PlantId = P, DocNo = doc, MovementDate = D, TypeCode = type, TypeCategory = category, IsWorkOrderMaterial = workOrderMaterial, SetDocPosted = () => { },
                Lines = [new() { LineNo = 1, ProductCode = product, LocationCode = Loc, WhCode = "", Qty = qty, UnitPrice = price, ExchangeRate = rate, SourceDocId = source, SourceLineNo = sourceLine, SetQtyPutAway = _ => { } }],
            });
        else
            await _svc.PostLineDetailAsync(new PostLineDetailRequest
            {
                PlantId = P, DocNo = doc, LineNo = 1, ProductCode = product, LocationCode = Loc, Qty = qty, TypeCode = type, TypeCategory = category,
                MovementDate = D, UnitPrice = price, ExchangeRate = rate, SourceDocId = source, SourceLineNo = sourceLine,
                UpdateQtyPutAwayAsync = _ => Task.CompletedTask, CheckAllLinesCompleteAsync = () => Task.FromResult(false), SetDocPosted = () => { },
            });
        await _context.SaveChangesAsync();
        return (await _context.StockMovements.SingleAsync(m => m.DocNo == doc)).UnitCost;
    }

    [Theory]
    [InlineData(true, Ma)] [InlineData(true, Fifo)] [InlineData(false, Ma)] [InlineData(false, Fifo)]
    public async Task 外幣單價先換算成本位幣才進庫存成本(bool simplified, string product)
    {
        Assert.Equal(300m, await PostAsync(simplified, "PI-1", "PI", "Purchase", product, 100, price: 10, rate: 30));

        Assert.Equal(300m, product == Fifo ? _context.InventoryCostLayers.Single().UnitCost : _context.Inventories.Single().UnitCost);
    }

    /// <summary>放行的話，這筆入庫會落到「扣成本層」那一段：數量加上去、成本層被扣掉，而每一張傳票都平衡。</summary>
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task FIFO品入庫沒有單價會被擋(bool simplified)
    {
        await PostAsync(simplified, "PI-1", "PI", "Purchase", Fifo, 100, price: 10);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => PostAsync(simplified, "PI-2", "PI", "Purchase", Fifo, 10));

        PzAssert.Message("Inv_InboundPriceMissingFmt", ex.Message);
        Assert.Equal(100m, _context.InventoryCostLayers.Single().QtyRemaining);
    }

    /// <summary>借出去又回來，價值不變：以借出當時的成本入庫，不看單上手填的單價，也不看現在的均價。</summary>
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task 借出退回以借出成本入庫(bool simplified)
    {
        foreach (var (id, type) in new[] { ("IL-1", "IL"), ("LR-1", "LR") })
            _context.LoanDocs.Add(new LoanDoc { LoanDocId = id, TypeCode = type, EntityCode = "C001", LoanDate = D, PlantId = P, CreatedBy = "u" });
        await PostAsync(simplified, "PI-1", "PI", "Purchase", Ma, 100, price: 10);
        await PostAsync(simplified, "IL-1", "IL", "Loan", Ma, 40);
        await PostAsync(simplified, "PI-2", "PI", "Purchase", Ma, 100, price: 40);

        Assert.Equal(10m, await PostAsync(simplified, "LR-1", "LR", "Loan", Ma, 40, price: 99));
    }

    /// <summary>退回來的是當初出去的那一批：樣品退回（SR←SO）、重工退料（RR←RI）取來源單的出庫成本。</summary>
    [Theory]
    [InlineData(true, "SO", "SR", "Sample")] [InlineData(true, "RI", "RR", "Rework")]
    [InlineData(false, "SO", "SR", "Sample")] [InlineData(false, "RI", "RR", "Rework")]
    public async Task 退回以來源單的出庫成本入庫(bool simplified, string issue, string giveBack, string category)
    {
        await IssueFromSourceDocAsync(simplified, issue, category);

        Assert.Equal(10m, await PostAsync(simplified, "BACK-1", giveBack, category, Ma, 40, price: 99, source: "SRC-1"));
    }

    /// <summary>工單的重工退料由製造模組以工單層級成本帶入，不能被來源單的出庫成本蓋掉。</summary>
    [Fact]
    public async Task 工單的重工退料照製造模組帶入的成本()
    {
        await IssueFromSourceDocAsync(true, "RI", "Rework");

        Assert.Equal(7m, await PostAsync(true, "BACK-1", "RR", "Rework", Ma, 40, price: 7, source: "SRC-1", workOrderMaterial: true));
    }

    private async Task IssueFromSourceDocAsync(bool simplified, string issue, string category)
    {
        if (issue == "SO")
            _context.SampleDocs.Add(new SampleDoc { SampleDocId = "SRC-1", TypeCode = "SO", EntityCode = "C001", SampleDate = D, PlantId = P, CreatedBy = "u" });
        else
            _context.ReworkMaterialDocs.Add(new ReworkMaterialDoc { ReworkMaterialDocId = "SRC-1", TypeCode = "RI", WorkCenterCode = "WC", IssueDate = D, PlantId = P, CreatedBy = "u" });
        await PostAsync(simplified, "PI-1", "PI", "Purchase", Ma, 100, price: 10);
        await PostAsync(simplified, "SRC-1", issue, category, Ma, 40);
        await PostAsync(simplified, "PI-2", "PI", "Purchase", Ma, 100, price: 40);
    }
}
