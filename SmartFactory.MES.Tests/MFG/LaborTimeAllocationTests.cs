using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 一人多機的人工時數切分（2026-11-20，mfg-domain.md §16.3a）。
/// 原本同一個人同時開 4 張派工 4 小時，人工成本記成 16 小時份；改成每一刻平均分給同時開著的各段。
/// </summary>
public class LaborTimeAllocationTests : TestBase
{
    private const string PlantId = "P001";
    private static readonly DateTime T0 = new(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc);
    private static DateTime H(double h) => T0.AddHours(h);

    // ── 純函式 ──────────────────────────────────────────────────────────────

    [Fact]
    public void 沒有重疊_就是原始時數()
    {
        Assert.Equal(2m, LaborTimeAllocator.AllocatedHours(H(0), H(2), [new WorkInterval(H(3), H(5))]));
    }

    [Fact]
    public void 一人顧四台同時段_每段分到四分之一()
    {
        var others = Enumerable.Range(0, 3).Select(_ => new WorkInterval(H(0), H(4))).ToList();

        Assert.Equal(1m, LaborTimeAllocator.AllocatedHours(H(0), H(4), others));
    }

    [Fact]
    public void 部分重疊_只有重疊那段對分()
    {
        // 本段 0–4；另一段 2–6 → 0–2 獨占 2h，2–4 對分 1h，共 3h
        Assert.Equal(3m, LaborTimeAllocator.AllocatedHours(H(0), H(4), [new WorkInterval(H(2), H(6))]));
    }

    [Fact]
    public void 還開著的其他上工_視為涵蓋到本段結束()
    {
        Assert.Equal(1m, LaborTimeAllocator.AllocatedHours(H(0), H(2), [new WorkInterval(H(0), null)]));
    }

    [Fact]
    public void 交錯開關_各段加總等於實際在場時間()
    {
        // A 0–4、B 1–3、C 2–6：在場 0–6 共 6 小時
        var a = new WorkInterval(H(0), H(4));
        var b = new WorkInterval(H(1), H(3));
        var c = new WorkInterval(H(2), H(6));
        var sum = LaborTimeAllocator.AllocatedHours(H(0), H(4), [b, c])
                + LaborTimeAllocator.AllocatedHours(H(1), H(3), [a, c])
                + LaborTimeAllocator.AllocatedHours(H(2), H(6), [a, b]);

        Assert.Equal(6m, Math.Round(sum, 10));
    }

    // ── 接在成本入帳上 ──────────────────────────────────────────────────────

    private async Task SeedAsync(int dispatches, decimal laborRate = 100m, decimal machineRate = 50m)
    {
        _context.CurrentPlantId = PlantId;
        _context.Set<WorkCenter>().Add(new WorkCenter
        {
            WorkCenterCode = "WC1", WorkCenterName = "WC1", PlantId = PlantId,
            StandardLaborCost = laborRate, MachineHourlyRate = machineRate,
        });
        for (var i = 1; i <= dispatches; i++)
        {
            _context.WorkOrders.Add(new WorkOrder { WorkOrderId = $"WO{i}", PlantId = PlantId, Status = WorkOrderStatus.InProgress });
            _context.WorkOrderOperations.Add(new WorkOrderOperation { WorkOrderId = $"WO{i}", OperationSeq = 1, WorkCenterId = "WC1" });
            _context.Dispatches.Add(new Dispatch { DispatchId = $"D{i}", WorkOrderId = $"WO{i}", OperationSeq = 1, PlantId = PlantId, Status = DispatchStatus.InProgress });
        }
        await _context.SaveChangesAsync();
    }

    private ProductionSession Session(int i, string op, DateTime start, DateTime? end) => new()
    {
        SessionId = $"S{i}", DispatchId = $"D{i}", WorkOrderId = $"WO{i}", PlantId = PlantId,
        OperatorId = op, StartAt = start, EndAt = end,
        Status = end == null ? ProductionSessionStatus.Open : ProductionSessionStatus.Closed,
    };

    [Fact]
    public async Task 一人同時顧兩台_人工各記一半_製費各記滿()
    {
        await SeedAsync(2);
        var s1 = Session(1, "alice", H(0), null);
        var s2 = Session(2, "alice", H(0), null);
        _context.ProductionSessions.AddRange(s1, s2);
        await _context.SaveChangesAsync();
        var svc = new ProductionCostAccrualService(_context);

        // 先後在 4 小時下工（同一批次、尚未存檔也要算對）
        s1.EndAt = H(4); s1.Status = ProductionSessionStatus.Closed;
        await svc.AccrueOnSessionStopAsync(s1);
        s2.EndAt = H(4); s2.Status = ProductionSessionStatus.Closed;
        await svc.AccrueOnSessionStopAsync(s2);
        await _context.SaveChangesAsync();

        var wo1 = await _context.WorkOrders.SingleAsync(w => w.WorkOrderId == "WO1");
        var wo2 = await _context.WorkOrders.SingleAsync(w => w.WorkOrderId == "WO2");
        Assert.Equal(200m, wo1.ActualLaborCost);     // 2h × 100，不是 4h
        Assert.Equal(200m, wo2.ActualLaborCost);
        Assert.Equal(200m, wo1.ActualOverheadCost);  // 機台 4h × 50：兩台確實都在運轉
        Assert.Equal(2m, s1.LaborHours);
        Assert.Equal(2m, s2.LaborHours);
    }

    [Fact]
    public async Task 不同作業員各顧各的_不互相分攤()
    {
        await SeedAsync(2);
        var s1 = Session(1, "alice", H(0), null);
        var s2 = Session(2, "bob", H(0), null);
        _context.ProductionSessions.AddRange(s1, s2);
        await _context.SaveChangesAsync();
        var svc = new ProductionCostAccrualService(_context);

        s1.EndAt = H(4); s1.Status = ProductionSessionStatus.Closed;
        await svc.AccrueOnSessionStopAsync(s1);

        Assert.Equal(4m, s1.LaborHours);
    }

    [Fact]
    public async Task 下工時間事後修正_重疊的上工重新分攤並補差額()
    {
        // alice 在 D1 忘記下工（被當成到 8 點），D2 0–4 因此只分到一半；
        // 審核改成 D1 實際 2 點下工後，D2 的 0–2 對分、2–4 獨占 → 3h
        await SeedAsync(2);
        var s1 = Session(1, "alice", H(0), H(8));
        var s2 = Session(2, "alice", H(0), H(4));
        _context.ProductionSessions.AddRange(s1, s2);
        await _context.SaveChangesAsync();
        var svc = new ProductionCostAccrualService(_context);
        await svc.AccrueOnSessionStopAsync(s2);   // D2 分到 2h → 200
        await svc.AccrueOnSessionStopAsync(s1);   // D1 0–4 對分 2h＋4–8 獨占 4h → 6h → 600
        await _context.SaveChangesAsync();
        Assert.Equal(2m, s2.LaborHours);
        Assert.Equal(6m, s1.LaborHours);

        // 審核：D1 實際 2 點就下工了
        var oldEnd = s1.EndAt!.Value;
        s1.EndAt = H(2);
        await svc.ReallocateOperatorLaborAsync("alice", H(0), oldEnd);
        await _context.SaveChangesAsync();

        Assert.Equal(1m, s1.LaborHours);   // 0–2 對分
        Assert.Equal(3m, s2.LaborHours);
        var wo1 = await _context.WorkOrders.SingleAsync(w => w.WorkOrderId == "WO1");
        var wo2 = await _context.WorkOrders.SingleAsync(w => w.WorkOrderId == "WO2");
        Assert.Equal(100m, wo1.ActualLaborCost);   // 600 − 500
        Assert.Equal(300m, wo2.ActualLaborCost);   // 200 + 100
    }

    [Fact]
    public void 生產線製費工時取聯集_重疊只算一次()
    {
        var hours = SmartFactory.MES.Services.IntervalUnion.Hours(
            [(H(0), H(2)), (H(1), H(3)), (H(5), H(6))]);

        Assert.Equal(4m, hours);   // 0–3 ＋ 5–6
    }
}
