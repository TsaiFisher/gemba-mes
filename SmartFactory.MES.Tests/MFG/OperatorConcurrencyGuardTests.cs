using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>一人多機開關（WorkCenter.AllowMultiMachineTending，2026-11-20）的開工檢查。</summary>
public class OperatorConcurrencyGuardTests : TestBase
{
    private const string PlantId = "P001";

    private async Task<Dispatch> SeedAsync(bool wc1Allows, bool wc2Allows)
    {
        _context.CurrentPlantId = PlantId;
        _context.Set<WorkCenter>().AddRange(
            new WorkCenter { WorkCenterCode = "WC1", WorkCenterName = "WC1", PlantId = PlantId, AllowMultiMachineTending = wc1Allows },
            new WorkCenter { WorkCenterCode = "WC2", WorkCenterName = "WC2", PlantId = PlantId, AllowMultiMachineTending = wc2Allows });
        foreach (var (wo, wc) in new[] { ("WO1", "WC1"), ("WO2", "WC2") })
        {
            _context.WorkOrders.Add(new WorkOrder { WorkOrderId = wo, PlantId = PlantId, Status = WorkOrderStatus.InProgress });
            _context.WorkOrderOperations.Add(new WorkOrderOperation { WorkOrderId = wo, OperationSeq = 1, WorkCenterId = wc });
        }
        _context.Dispatches.AddRange(
            new Dispatch { DispatchId = "D1", WorkOrderId = "WO1", OperationSeq = 1, PlantId = PlantId, Status = DispatchStatus.InProgress },
            new Dispatch { DispatchId = "D2", WorkOrderId = "WO2", OperationSeq = 1, PlantId = PlantId, Status = DispatchStatus.Scheduled });
        await _context.SaveChangesAsync();
        return _context.Dispatches.Single(d => d.DispatchId == "D2");
    }

    private async Task OpenSessionAsync(string dispatchId, string op)
    {
        _context.ProductionSessions.Add(new ProductionSession
        {
            SessionId = Guid.NewGuid().ToString("N"), DispatchId = dispatchId, WorkOrderId = "WO1",
            PlantId = PlantId, OperatorId = op, StartAt = DateTime.UtcNow.AddHours(-1),
            Status = ProductionSessionStatus.Open,
        });
        await _context.SaveChangesAsync();
    }

    [Fact]
    public async Task 沒有其他未下工的上工_放行()
    {
        var target = await SeedAsync(false, false);
        Assert.True((await OperatorConcurrencyGuard.CheckAsync(_context, "alice", target)).Allowed);
    }

    [Fact]
    public async Task 預設不允許_別台還沒下工就擋下並說出是哪張派工()
    {
        // 也就是「A 台忘記下工就去 B 台開工」：當下就攔住，不必等收班後的殭屍上工收斂
        var target = await SeedAsync(false, false);
        await OpenSessionAsync("D1", "alice");

        var r = await OperatorConcurrencyGuard.CheckAsync(_context, "alice", target);

        Assert.False(r.Allowed);
        Assert.Contains("D1", r.Message);
    }

    [Fact]
    public async Task 兩邊都允許一人多機_放行()
    {
        var target = await SeedAsync(true, true);
        await OpenSessionAsync("D1", "alice");
        Assert.True((await OperatorConcurrencyGuard.CheckAsync(_context, "alice", target)).Allowed);
    }

    [Theory]
    [InlineData(true, false)]   // 開著的那台允許、要開的這台不允許
    [InlineData(false, true)]   // 反過來
    public async Task 任一方不允許就擋(bool wc1Allows, bool wc2Allows)
    {
        var target = await SeedAsync(wc1Allows, wc2Allows);
        await OpenSessionAsync("D1", "alice");
        Assert.False((await OperatorConcurrencyGuard.CheckAsync(_context, "alice", target)).Allowed);
    }

    [Fact]
    public async Task 別人的未下工不算()
    {
        var target = await SeedAsync(false, false);
        await OpenSessionAsync("D1", "bob");
        Assert.True((await OperatorConcurrencyGuard.CheckAsync(_context, "alice", target)).Allowed);
    }
}
