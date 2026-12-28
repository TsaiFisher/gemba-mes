using Microsoft.EntityFrameworkCore;
using Moq;
using SmartFactory.MES.Modules.ACT.Services;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Services;
using SmartFactory.MES.Tests.Shared;
using Xunit;

namespace SmartFactory.MES.Tests.INV;

/// <summary>
/// 客供料不計價，在每一條會動到成本的路徑上都要成立：逐行過帳、簡化模式、作廢、調撥、新儲位承接單價、FIFO 稽核。
///
/// <para>2026-09-22 的客供倉判斷只加在逐行過帳那一條，2026-12-26 檢測發現其他路徑都沒有（F2、F4）：
/// 簡化模式的客供料照單價取得成本、FIFO 品過不了帳、落在一般倉沒有人擋；自有料的新儲位拿到客供倉的 0 元。
/// 所以這裡凡是兩條過帳路徑都走得到的情境，一律兩條都測。</para>
///
/// <para>成本層用真的服務，不用替身：缺陷就在「建了不該建的層」與「扣不到不存在的層」。</para>
/// </summary>
public class CustomerSuppliedCostingTests : TestBase
{
    private const string P = "P001", P2 = "P002";
    private const string Ma = "MAT-A", Fifo = "MAT-F";
    private static readonly DateOnly D = new(2026, 3, 1);

    private readonly InventoryService _inv;
    private readonly InventoryPostingService _svc;
    private readonly Mock<IJournalEntryService> _journal = new();

    public CustomerSuppliedCostingTests()
    {
        _context.CurrentPlantId = P;
        var dt = new Mock<IDateTimeService>();
        dt.Setup(d => d.GetLocalDate(It.IsAny<string?>())).Returns(D);
        _inv = new InventoryService(_context);
        _svc = new InventoryPostingService(_context, _inv, new InventoryCostLayerService(_context),
            new Mock<ISystemParamService>().Object, dt.Object, journalSvc: _journal.Object);

        AddWarehouse(P, "WH01", WarehouseType.Raw, "LOC1", "LOC2");
        AddWarehouse(P, "WHCS", WarehouseType.CustomerSupplied, "CS1", "CS2");
        AddWarehouse(P2, "WH02", WarehouseType.Raw, "P2-LOC");
        AddWarehouse(P2, "WHC2", WarehouseType.CustomerSupplied, "P2-CS");
        foreach (var (cat, method, product) in new[] { ("RAW", CostMethod.MovingAverage, Ma), ("RAWF", CostMethod.Fifo, Fifo) })
        {
            _context.ProductCategories.Add(new ProductCategory { CategoryCode = cat, CategoryName = cat, CostMethod = method, IsActive = true });
            _context.Products.Add(new Product { ProductCode = product, CategoryCode = cat, IsActive = true });
        }
        _context.SaveChanges();
    }

    private void AddWarehouse(string plant, string wh, WarehouseType type, params string[] locations)
    {
        _context.Warehouses.Add(new Warehouse { WhCode = wh, WhName = wh, PlantId = plant, WarehouseType = type });
        foreach (var l in locations)
            _context.StorageLocations.Add(new StorageLocation { WhCode = wh, LocationCode = l, LocationName = l });
    }

    /// <summary>同一筆異動，依 <paramref name="simplified"/> 走簡化模式或逐行過帳。</summary>
    private async Task PostAsync(bool simplified, string doc, string type, string category, string product, string loc, decimal qty, decimal? price = null)
    {
        if (simplified)
            await _svc.PostDocSimplifiedAsync(new PostDocSimplifiedRequest
            {
                PlantId = P, DocNo = doc, MovementDate = D, TypeCode = type, TypeCategory = category, SetDocPosted = () => { },
                Lines = [new() { LineNo = 1, ProductCode = product, LocationCode = loc, WhCode = "", Qty = qty, UomCode = "PC", StockUomCode = "PC", UnitPrice = price, SetQtyPutAway = _ => { } }],
            });
        else
            await _svc.PostLineDetailAsync(new PostLineDetailRequest
            {
                PlantId = P, DocNo = doc, LineNo = 1, ProductCode = product, LocationCode = loc, Qty = qty, TypeCode = type, TypeCategory = category,
                MovementDate = D, UomCode = "PC", StockUomCode = "PC", UnitPrice = price,
                UpdateQtyPutAwayAsync = _ => Task.CompletedTask, CheckAllLinesCompleteAsync = () => Task.FromResult(false), SetDocPosted = () => { },
            });
        await _context.SaveChangesAsync();
    }

    private Task ReceiveCustomerStockAsync(string product, decimal qty = 100m, string doc = "CI-1", string loc = "CS1", bool simplified = true)
        => PostAsync(simplified, doc, "CI", "Sample", product, loc, qty);

    private async Task VoidAsync(string doc)
    {
        await _svc.VoidDocAsync(new VoidDocRequest { PlantId = P, DocNo = doc, SetDocVoid = () => { } });
        await _context.SaveChangesAsync();
    }

    private async Task TransferAsync(string doc, string product, string from, string to, decimal qty)
    {
        await _svc.PostSamePlantTransferAsync(new PostSamePlantTransferRequest
        {
            PlantId = P, DocNo = doc, MovementDate = D, SetDocPosted = () => { },
            Lines = [new() { LineNo = 1, ProductCode = product, FromLocationCode = from, ToLocationCode = to, StockQty = qty, UomCode = "PC", StockUomCode = "PC", SetQtyPutAway = _ => { } }],
        });
        await _context.SaveChangesAsync();
    }

    private async Task VoidTransferAsync(string doc)
    {
        await _svc.VoidByMovementsAsync(await Movements(doc).ToListAsync(), new VoidByMovementsRequest { VoidDate = D });
        await _context.SaveChangesAsync();
    }

    private async Task CrossPlantAsync(string doc, string product, string from, string to, decimal qty)
    {
        await _svc.PostCrossPlantShipAsync(new PostCrossPlantShipRequest
        {
            PlantId = P, DocNo = doc, MovementDate = D, SetDocInTransit = () => { },
            Lines = [new() { LineNo = 1, ProductCode = product, FromLocationCode = from, StockQty = qty, UomCode = "PC", StockUomCode = "PC", SetQtyShipped = _ => { } }],
        });
        await _context.SaveChangesAsync();
        await _svc.PostCrossPlantReceiveAsync(new PostCrossPlantReceiveRequest
        {
            ToPlantId = P2, DocNo = doc, MovementDate = D, SetDocPosted = () => { },
            Lines = [new() { LineNo = 1, ProductCode = product, ToLocationCode = to, StockQty = qty, UomCode = "PC", StockUomCode = "PC", SetQtyReceived = _ => { } }],
        });
        await _context.SaveChangesAsync();
    }

    private IQueryable<StockMovement> Movements(string doc) => _context.StockMovements.IgnoreQueryFilters().Where(m => m.DocNo == doc);
    private Inventory Stock(string loc, string product) => _context.Inventories.IgnoreQueryFilters().Single(i => i.LocationCode == loc && i.ProductCode == product);
    private decimal LayerQty(string loc) => _context.InventoryCostLayers.IgnoreQueryFilters().Where(l => l.LocationCode == loc).Sum(l => l.QtyRemaining);

    private void AssertNoJournal() => _journal.Verify(j => j.CreateAutoEntryAsync(
        It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateOnly>(), It.IsAny<string>(),
        It.IsAny<IList<JournalLineRequest>>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()), Times.Never);

    public static TheoryData<bool, string> 兩條過帳路徑乘兩種計價 => new()
    {
        { true, Ma }, { true, Fifo }, { false, Ma }, { false, Fifo },
    };

    // ── 過帳 ─────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(兩條過帳路徑乘兩種計價))]
    public async Task 客供進貨填了單價也不取得成本(bool simplified, string product)
    {
        await PostAsync(simplified, "CI-1", "CI", "Sample", product, "CS1", 100, price: 15);

        var m = await Movements("CI-1").SingleAsync();
        Assert.Equal(0m, m.UnitCost);
        Assert.Equal(0m, m.TotalCost);
        Assert.Equal(100m, Stock("CS1", product).QtyOnHand);
        Assert.Equal(0m, Stock("CS1", product).UnitCost);
        Assert.Empty(_context.InventoryCostLayers.IgnoreQueryFilters());
        AssertNoJournal();
    }

    /// <summary>客供料通常沒有單價；FIFO 品沒帶單價的入庫會被擋，這條守門不可以擋到客供料。</summary>
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task FIFO品的客供進貨不填單價也過得了帳(bool simplified)
    {
        await PostAsync(simplified, "CI-1", "CI", "Sample", Fifo, "CS1", 100);

        Assert.Equal(100m, Stock("CS1", Fifo).QtyOnHand);
        Assert.Equal(0m, LayerQty("CS1"));
    }

    /// <summary>
    /// 收料走一條、領料走另一條是正常情況：手機上架走逐行，工單發料單一律走簡化路徑。
    /// </summary>
    [Theory]
    [InlineData(true, true)] [InlineData(true, false)] [InlineData(false, true)] [InlineData(false, false)]
    public async Task FIFO品的客供料領得出來而且不帶成本(bool receiveSimplified, bool issueSimplified)
    {
        await PostAsync(receiveSimplified, "CI-1", "CI", "Sample", Fifo, "CS1", 100);
        await PostAsync(issueSimplified, "IO-1", "IO", "Production", Fifo, "CS1", 30);

        Assert.Equal(70m, Stock("CS1", Fifo).QtyOnHand);
        Assert.Equal(0m, (await Movements("IO-1").SingleAsync()).UnitCost);
    }

    [Theory]
    [InlineData(true, "CI")] [InlineData(true, "CR")] [InlineData(false, "CI")] [InlineData(false, "CR")]
    public async Task 客供異動落在一般倉會被擋_自有料的均價不變(bool simplified, string type)
    {
        await PostAsync(simplified, "PI-1", "PI", "Purchase", Ma, "LOC1", 100, price: 10);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => PostAsync(simplified, "CS-1", type, "Sample", Ma, "LOC1", 50, price: 0));

        PzAssert.Message("Inv_CustomerSuppliedWrongWarehouseFmt", ex.Message);
        Assert.Empty(Movements("CS-1"));
        Assert.Equal(100m, Stock("LOC1", Ma).QtyOnHand);
        Assert.Equal(10m, Stock("LOC1", Ma).UnitCost);
    }

    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task 客供料不影響自有料的移動平均(bool simplified)
    {
        await PostAsync(simplified, "PI-1", "PI", "Purchase", Ma, "LOC1", 100, price: 10);
        await PostAsync(simplified, "CI-1", "CI", "Sample", Ma, "CS1", 100, price: 7);
        await PostAsync(simplified, "PI-2", "PI", "Purchase", Ma, "LOC1", 100, price: 20);

        Assert.Equal(15m, Stock("LOC1", Ma).UnitCost);   // 客供的 100 個進了分母會變 13.33
        Assert.Equal(0m, Stock("CS1", Ma).UnitCost);
    }

    /// <summary>
    /// 修正前，新開的客供儲位會承接自有料的單價（F4 的另一半）。那個單價留在明細帳上就是別人的料有了價值，
    /// 下一次過帳要歸零。
    /// </summary>
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public async Task 修正前帶著單價的客供儲位_下一次過帳歸零(bool simplified)
    {
        _context.Inventories.Add(new Inventory { PlantId = P, ProductCode = Ma, LocationCode = "CS1", LotNo = "", QtyOnHand = 100, UnitCost = 10 });
        await _context.SaveChangesAsync();

        await PostAsync(simplified, "CR-1", "CR", "Sample", Ma, "CS1", 40);

        Assert.Equal((60m, 0m), (Stock("CS1", Ma).QtyOnHand, Stock("CS1", Ma).UnitCost));
        Assert.Equal(0m, (await Movements("CR-1").SingleAsync()).UnitCost);
    }

    /// <summary>抽成共用方法之後，自有料的行為不可以跟著變：單價、匯率換算、成本層都照舊。</summary>
    [Theory]
    [MemberData(nameof(兩條過帳路徑乘兩種計價))]
    public async Task 自有料照常計價(bool simplified, string product)
    {
        await PostAsync(simplified, "PI-1", "PI", "Purchase", product, "LOC1", 100, price: 10);
        await PostAsync(simplified, "IJ-1", "IJ", "Scrap", product, "LOC1", 40);

        Assert.Equal(10m, (await Movements("PI-1").SingleAsync()).UnitCost);
        Assert.Equal(10m, (await Movements("IJ-1").SingleAsync()).UnitCost);
        Assert.Equal(product == Fifo ? 60m : 0m, LayerQty("LOC1"));
    }

    // ── 新儲位承接單價（F4）─────────────────────────────────────────────

    /// <summary>客供料比自有料多時，原本「在手量高者優先」會取到客供倉的 0 元。</summary>
    [Fact]
    public async Task 自有料的新儲位承接自有均價_不是客供倉的零元()
    {
        await PostAsync(false, "PI-1", "PI", "Purchase", Ma, "LOC1", 100, price: 10);
        await ReceiveCustomerStockAsync(Ma, 500);

        Assert.Equal(10m, (await _inv.GetOrCreateInventoryAsync(P, Ma, "LOC2", "")).UnitCost);
    }

    /// <summary>同一次過帳前幾行剛建、還沒存檔的列也要排除客供倉。</summary>
    [Fact]
    public async Task 自有料的新儲位承接自有均價_前幾行還沒存檔時也一樣()
    {
        _context.Inventories.Add(new Inventory { PlantId = P, ProductCode = Ma, LocationCode = "CS1", LotNo = "", QtyOnHand = 500, UnitCost = 0 });
        _context.Inventories.Add(new Inventory { PlantId = P, ProductCode = Ma, LocationCode = "LOC1", LotNo = "", QtyOnHand = 100, UnitCost = 10 });

        Assert.Equal(10m, (await _inv.GetOrCreateInventoryAsync(P, Ma, "LOC2", "")).UnitCost);
    }

    [Fact]
    public async Task 新開的客供儲位不承接自有料的單價()
    {
        await PostAsync(false, "PI-1", "PI", "Purchase", Ma, "LOC1", 100, price: 10);

        Assert.Equal(0m, (await _inv.GetOrCreateInventoryAsync(P, Ma, "CS1", "")).UnitCost);
    }

    // ── 作廢 ─────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(兩條過帳路徑乘兩種計價))]
    public async Task 客供進貨可以作廢(bool simplified, string product)
    {
        await PostAsync(false, "PI-1", "PI", "Purchase", product, "LOC1", 100, price: 10);
        await ReceiveCustomerStockAsync(product, simplified: simplified);

        await VoidAsync("CI-1");

        Assert.Equal(0m, Stock("CS1", product).QtyOnHand);
        Assert.Equal(0m, LayerQty("CS1"));
        Assert.Equal(product == Ma ? 10m : 0m, Stock("LOC1", product).UnitCost);   // 自有料不受影響
    }

    [Theory]
    [InlineData(Ma)] [InlineData(Fifo)]
    public async Task 作廢客供退回不會替客戶的料建成本層(string product)
    {
        await ReceiveCustomerStockAsync(product);
        await PostAsync(true, "CR-1", "CR", "Sample", product, "CS1", 40);

        await VoidAsync("CR-1");

        Assert.Equal(100m, Stock("CS1", product).QtyOnHand);
        Assert.Equal(0m, LayerQty("CS1"));
    }

    /// <summary>
    /// 修正前簡化模式建的層還在資料庫裡時，作廢那張客供單要一起清掉——使用者沒有別的途徑能清它，
    /// 而它的價值會讓總帳存貨對不上明細帳、擋住關帳。
    /// </summary>
    [Fact]
    public async Task 作廢修正前留下成本層的客供進貨_連成本層一起清掉()
    {
        await ReceiveCustomerStockAsync(Fifo);
        _context.InventoryCostLayers.AddRange(
            new InventoryCostLayer { PlantId = P, ProductCode = Fifo, LocationCode = "CS1", LotNo = "", ReceiptDate = D, SourceDocNo = "CI-1", QtyRemaining = 100, UnitCost = 15 },
            new InventoryCostLayer { PlantId = P, ProductCode = Fifo, LocationCode = "CS1", LotNo = "", ReceiptDate = D, SourceDocNo = "CI-0", QtyRemaining = 30, UnitCost = 15 });
        await _context.SaveChangesAsync();

        await VoidAsync("CI-1");

        Assert.Equal(0m, Stock("CS1", Fifo).QtyOnHand);
        Assert.Equal(30m, LayerQty("CS1"));   // 只清自己那張單的
    }

    // ── 調撥 ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(Ma)] [InlineData(Fifo)]
    public async Task 客供料可以在客供儲位之間調撥並撤回(string product)
    {
        await PostAsync(false, "PI-1", "PI", "Purchase", product, "LOC1", 100, price: 10);
        await ReceiveCustomerStockAsync(product);

        await TransferAsync("ST-1", product, "CS1", "CS2", 40);

        Assert.Equal((60m, 40m), (Stock("CS1", product).QtyOnHand, Stock("CS2", product).QtyOnHand));
        Assert.Equal(0m, Stock("CS2", product).UnitCost);
        Assert.All(await Movements("ST-1").ToListAsync(), m => Assert.Equal(0m, m.UnitCost));
        Assert.Equal(0m, LayerQty("CS2"));

        await VoidTransferAsync("ST-1");

        Assert.Equal((100m, 0m), (Stock("CS1", product).QtyOnHand, Stock("CS2", product).QtyOnHand));
        Assert.Equal(0m, LayerQty("CS1") + LayerQty("CS2"));
        Assert.Equal(product == Ma ? 10m : 0m, Stock("LOC1", product).UnitCost);
    }

    /// <summary>
    /// 過帳服務不擋客供料離開客供倉：調撥單自 2026-12-28 起不能這樣調（<see cref="CustomerSuppliedTransferRule"/>），
    /// 但備料單會。FIFO 品要以 0 元的成本層帶過去，沒有這一層，貨到了那邊就再也領不出來。
    /// </summary>
    [Fact]
    public async Task FIFO品的客供料調撥到一般倉_帶零元成本層過去才領得出來()
    {
        await ReceiveCustomerStockAsync(Fifo);
        await TransferAsync("ST-1", Fifo, "CS1", "LOC1", 40);

        var layer = Assert.Single(_context.InventoryCostLayers.IgnoreQueryFilters());
        Assert.Equal(("LOC1", 40m, 0m), (layer.LocationCode, layer.QtyRemaining, layer.UnitCost));

        await PostAsync(true, "IO-1", "IO", "Production", Fifo, "LOC1", 40);
        Assert.Equal(0m, LayerQty("LOC1"));
    }

    /// <summary>客供倉沒有成本層：自有料撥進來時，來源的層照扣、這邊不建；撤回時來源還原到原層。</summary>
    [Fact]
    public async Task 調撥進客供倉不建成本層_撤回後來源的成本層還原()
    {
        await PostAsync(false, "PI-1", "PI", "Purchase", Fifo, "LOC1", 100, price: 10);
        await TransferAsync("ST-1", Fifo, "LOC1", "CS1", 40);
        Assert.Equal((60m, 0m), (LayerQty("LOC1"), LayerQty("CS1")));

        await VoidTransferAsync("ST-1");

        Assert.Equal((100m, 0m), (LayerQty("LOC1"), LayerQty("CS1")));
        Assert.Equal(1000m, _context.InventoryCostLayers.IgnoreQueryFilters().Sum(l => l.QtyRemaining * l.UnitCost));
    }

    [Theory]
    [InlineData(Ma)] [InlineData(Fifo)]
    public async Task 客供料跨廠調撥到對方的客供倉_兩廠都沒有成本也沒有分錄(string product)
    {
        await ReceiveCustomerStockAsync(product);
        await CrossPlantAsync("XT-1", product, "CS1", "P2-CS", 40);

        Assert.Equal((60m, 40m), (Stock("CS1", product).QtyOnHand, Stock("P2-CS", product).QtyOnHand));
        Assert.All(await Movements("XT-1").ToListAsync(), m => Assert.Equal(0m, m.UnitCost));
        Assert.Empty(_context.InventoryCostLayers.IgnoreQueryFilters());
        AssertNoJournal();
    }

    /// <summary>成本層同時記著數量：單價是 0 的料（贈品、客供料）撥到對方的一般倉也要建層，否則在手有量卻出不了庫。</summary>
    [Fact]
    public async Task FIFO品零元料跨廠調撥_目的廠有零元成本層()
    {
        await PostAsync(false, "PI-1", "PI", "Purchase", Fifo, "LOC1", 100, price: 0);
        await CrossPlantAsync("XT-1", Fifo, "LOC1", "P2-LOC", 40);

        Assert.Equal((60m, 40m), (LayerQty("LOC1"), LayerQty("P2-LOC")));
    }

    [Fact]
    public async Task 自有料跨廠調撥進對方的客供倉_不建成本層()
    {
        await PostAsync(false, "PI-1", "PI", "Purchase", Fifo, "LOC1", 100, price: 10);
        await CrossPlantAsync("XT-1", Fifo, "LOC1", "P2-CS", 40);

        Assert.Equal((60m, 0m), (LayerQty("LOC1"), LayerQty("P2-CS")));
    }

    // ── FIFO 成本層稽核 ──────────────────────────────────────────────────

    /// <summary>這項稽核會擋關帳：客供倉有量、沒有成本層是正確的狀態，報出來使用者也沒有單據可以修。</summary>
    [Fact]
    public async Task FIFO成本層稽核不報客供倉_一般倉照樣報()
    {
        var audit = new DataAuditService(_context, TodayClock());
        await ReceiveCustomerStockAsync(Fifo);
        _context.InventoryCostLayers.Add(new InventoryCostLayer   // 修正前簡化模式留下的
        {
            PlantId = P, ProductCode = Fifo, LocationCode = "CS1", LotNo = "", ReceiptDate = D, SourceDocNo = "CI-0", QtyRemaining = 30, UnitCost = 15,
        });
        await _context.SaveChangesAsync();
        Assert.Empty(await audit.AuditFifoLayerBalanceAsync(P));

        _context.Inventories.Add(new Inventory { PlantId = P, ProductCode = Fifo, LocationCode = "LOC1", LotNo = "", QtyOnHand = 5 });
        await _context.SaveChangesAsync();

        var f = Assert.Single(await audit.AuditFifoLayerBalanceAsync(P));
        Assert.Equal("FIFO_LAYER_QTY_MISMATCH", f.AuditType);
        Assert.Contains("LOC1", f.DocId);
    }

    // ── 備料單不受調撥禁令限制 ────────────────────────────────────────────

    /// <summary>
    /// 客供倉與其他倉庫之間不可用調撥單互調，備料單照舊（2026-12-28 使用者裁決）：客供料要備得到產線去。
    /// 這個品號全廠只有客供料時，備料與領用全程沒有成本，也沒有分錄。
    /// </summary>
    [Theory]
    [InlineData(Ma)] [InlineData(Fifo)]
    public async Task 客供料可以用備料單備到備料區_領用時沒有成本(string product)
    {
        AddWarehouse(P, "WHST", WarehouseType.Staging, "STG1");
        await ReceiveCustomerStockAsync(product);
        var order = new MaterialStagingOrder
        {
            StagingId = "IM-1", PlantId = P, SourceType = "Manual", Status = "Confirmed", StagingWhCode = "WHST", StagingLocationCode = "STG1",
            Lines = { new MaterialStagingLine { StagingId = "IM-1", LineNo = 1, ProductCode = product, UomCode = "PC", RequiredQty = 40, FromWarehouseCode = "WHCS", FromLocationCode = "CS1" } },
        };
        _context.MaterialStagingOrders.Add(order);
        await _context.SaveChangesAsync();
        var dt = new Mock<IDateTimeService>();
        dt.Setup(d => d.GetLocalDate(It.IsAny<string?>())).Returns(D);

        await new MaterialStagingService(_context, new InventoryReservationService(_context), _svc, dt.Object).StageAsync(order, "u1");
        await PostAsync(true, "IO-1", "IO", "Production", product, "STG1", 40);

        Assert.Equal((60m, 0m), (Stock("CS1", product).QtyOnHand, Stock("STG1", product).QtyOnHand));
        Assert.All(await _context.StockMovements.IgnoreQueryFilters().Where(m => m.DocNo == "IM-1" || m.DocNo == "IO-1").ToListAsync(),
            m => Assert.Equal(0m, m.UnitCost));
        Assert.Equal(0m, LayerQty("STG1"));
        AssertNoJournal();
    }
}
