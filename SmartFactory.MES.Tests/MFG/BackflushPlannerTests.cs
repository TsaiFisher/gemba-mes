using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 後沖第一期（2026-11-19）：扣料量依工序實際投入（含不良品）、在預設倉內依儲位／批號分配。
/// </summary>
public class BackflushPlannerTests : TestBase
{
    private const string PlantId = "P001";
    private const string WoId = "WO-BF";

    public BackflushPlannerTests() => _context.CurrentPlantId = PlantId;

    // ── 扣料量 ────────────────────────────────────────────────────────────────

    private WorkOrder SeedWo(decimal required, decimal planned, decimal qtyDone, decimal ng, int opSeq = 10)
    {
        var wo = new WorkOrder
        {
            WorkOrderId = WoId, ProductionBatchId = "B", ProductCode = "FG", RoutingId = "R",
            Quantity = 100m, PlantId = PlantId, Status = WorkOrderStatus.Completed,
            Operations =
            [
                new WorkOrderOperation
                {
                    WorkOrderId = WoId, OperationSeq = opSeq, WorkCenterId = "WC",
                    Materials =
                    [
                        new WorkOrderMaterial
                        {
                            WorkOrderId = WoId, OperationSeq = opSeq, BomSeq = 1, ProductCode = "RM",
                            UomCode = "PCS", RequiredQty = required, IssueMethod = MaterialIssueMethod.Backflush,
                        },
                    ],
                },
            ],
        };
        _context.WorkOrders.Add(wo);
        _context.Dispatches.Add(new Dispatch
        {
            DispatchId = WoId + "-D", WorkOrderId = WoId, OperationSeq = opSeq, PlantId = PlantId,
            Quantity = planned, QtyDone = qtyDone,
        });
        if (ng > 0m)
            _context.ProductionReports.Add(new ProductionReport
            {
                ReportId = "R1", SessionId = "S1", DispatchId = WoId + "-D", WorkOrderId = WoId,
                QtyOk = qtyDone, QtyNg = ng, PlantId = PlantId,
            });
        _context.SaveChanges();
        return wo;
    }

    [Fact]
    public async Task 照計畫生產_與原算法相同()
    {
        // 需求 210（已含計畫損耗）、計畫投入 105、實際做了 100 好＋5 不良＝105
        var wo = SeedWo(required: 210m, planned: 105m, qtyDone: 100m, ng: 5m);

        var c = await BackflushPlanner.ConsumptionAsync(_context, wo, qtyDone: 100m);

        Assert.Equal(210m, c[(10, 1)]);
    }

    [Fact]
    public async Task 不良品用掉的料一併扣()
    {
        // 計畫投入 100（無計畫損耗），實際 100 好＋20 不良 → 投入 120，扣 1.2 倍
        var wo = SeedWo(required: 200m, planned: 100m, qtyDone: 100m, ng: 20m);

        var c = await BackflushPlanner.ConsumptionAsync(_context, wo, qtyDone: 100m);

        Assert.Equal(240m, c[(10, 1)]);
    }

    [Fact]
    public async Task 工序沒有投入紀錄_退回原算法不少扣()
    {
        // 派工量為 0（資料不全）→ 需求 × 完工量 ÷ 工單量
        var wo = SeedWo(required: 200m, planned: 0m, qtyDone: 50m, ng: 0m);

        var c = await BackflushPlanner.ConsumptionAsync(_context, wo, qtyDone: 50m);

        Assert.Equal(100m, c[(10, 1)]);
    }

    // ── 分配 ─────────────────────────────────────────────────────────────────

    private void SeedWarehouse(params string[] locations)
    {
        _context.Set<Warehouse>().Add(new Warehouse { WhCode = "WH", WhName = "WH", PlantId = PlantId });
        foreach (var l in locations)
            _context.Set<StorageLocation>().Add(new StorageLocation { WhCode = "WH", LocationCode = l, LocationName = l });
        _context.SaveChanges();
    }

    private void Stock(string loc, string lot, decimal qty, DateOnly? expiry = null, decimal reserved = 0m)
    {
        _context.Inventories.Add(new Inventory
        {
            PlantId = PlantId, ProductCode = "RM", LocationCode = loc, LotNo = lot,
            QtyOnHand = qty, QtyReserved = reserved, LotExpiryDate = expiry,
        });
        _context.SaveChanges();
    }

    [Fact]
    public async Task 預設儲位優先_不夠再跨儲位補()
    {
        SeedWarehouse("L1", "L2");
        Stock("L2", "", 50m);
        Stock("L1", "", 30m);

        var a = await BackflushPlanner.AllocateAsync(_context, PlantId, "RM", "WH", "L1", 60m);

        Assert.Equal(0m, a.Shortfall);
        Assert.Equal([new("L1", "", 30m), new("L2", "", 30m)], a.Picks);
    }

    [Fact]
    public async Task 批號先到期先出_扣到實際批號()
    {
        // 原本一律以空白批號扣，有批號管理的料必然失敗
        SeedWarehouse("L1");
        Stock("L1", "LOT-LATE", 40m, new DateOnly(2027, 6, 1));
        Stock("L1", "LOT-SOON", 40m, new DateOnly(2027, 1, 1));

        var a = await BackflushPlanner.AllocateAsync(_context, PlantId, "RM", "WH", "L1", 50m);

        Assert.Equal([new("L1", "LOT-SOON", 40m), new("L1", "LOT-LATE", 10m)], a.Picks);
    }

    [Fact]
    public async Task 不足時回報差額_保留量不算可用()
    {
        SeedWarehouse("L1");
        Stock("L1", "", 30m, reserved: 10m);   // 可用 20

        var a = await BackflushPlanner.AllocateAsync(_context, PlantId, "RM", "WH", "L1", 50m);

        Assert.Equal(20m, a.Available);
        Assert.Equal(30m, a.Shortfall);
    }

    [Fact]
    public async Task 別廠的庫存不算()
    {
        // 倉庫代號全域唯一（主鍵），但庫存列以廠別區分：同儲位代號下別廠的量不得被扣
        SeedWarehouse("L1");
        _context.Inventories.Add(new Inventory { PlantId = "P999", ProductCode = "RM", LocationCode = "L1", LotNo = "", QtyOnHand = 999m });
        _context.SaveChanges();

        var a = await BackflushPlanner.AllocateAsync(_context, PlantId, "RM", "WH", "L1", 10m);

        Assert.Equal(10m, a.Shortfall);
    }
}
