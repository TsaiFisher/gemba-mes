using Microsoft.Extensions.Localization;
using Moq;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 領料額度依超量容許率放寬（2026-11-20）。原本額度以需求量為上限：容許率內多做的那幾 %，
/// 用手動領料的現場會領不到料（後沖依完工量自動多扣，不受此限）。
/// </summary>
public class SlipQuotaToleranceTests : TestBase
{
    private const string PlantId = "P001";

    private async Task SeedAsync(decimal? wcOverride)
    {
        _context.CurrentPlantId = PlantId;
        _context.Set<WorkCenter>().Add(new WorkCenter
            { WorkCenterCode = "WC1", WorkCenterName = "WC1", PlantId = PlantId, OverReportTolerancePct = wcOverride });
        _context.WorkOrders.Add(new WorkOrder { WorkOrderId = "WO1", PlantId = PlantId, Status = WorkOrderStatus.InProgress });
        _context.WorkOrderOperations.Add(new WorkOrderOperation { WorkOrderId = "WO1", OperationSeq = 10, WorkCenterId = "WC1" });
        _context.WorkOrderMaterials.Add(new WorkOrderMaterial
        {
            WorkOrderId = "WO1", OperationSeq = 10, BomSeq = 1, ProductCode = "RM1", UomCode = "PCS",
            RequiredQty = 100, IssuedQty = 100, IssueMethod = MaterialIssueMethod.Pull,
        });
        await _context.SaveChangesAsync();
    }

    private MaterialSlipService Service(IOverQuantityPolicy? policy) => new(
        _context, Mock.Of<IInventoryPostingService>(), Mock.Of<IInventoryReservationService>(),
        Mock.Of<IDocNumberService>(), Mock.Of<IDateTimeService>(), Mock.Of<IUserContext>(),
        Mock.Of<IStringLocalizer<ProjectZSharedResource>>(), overQty: policy);

    private static IOverQuantityPolicy Policy(decimal plantPct)
    {
        var m = new Mock<IOverQuantityPolicy>();
        m.Setup(p => p.ProductionTolerancePctAsync(It.IsAny<string?>(), It.IsAny<decimal?>(), It.IsAny<CancellationToken>()))
         .ReturnsAsync((string? _, decimal? o, CancellationToken _) => o ?? plantPct);
        return m.Object;
    }

    [Fact]
    public async Task 沒有容許率_已全數發出就不能再領()
    {
        await SeedAsync(null);
        var q = (await Service(Policy(0)).GetWorkOrderSlipQuotaAsync("WO1")).Single();
        Assert.Equal(0m, q.RequestableQty);
    }

    [Fact]
    public async Task 廠別容許率2趴_可再領2()
    {
        await SeedAsync(null);
        var q = (await Service(Policy(2)).GetWorkOrderSlipQuotaAsync("WO1")).Single();
        Assert.Equal(2m, q.RequestableQty);
    }

    [Fact]
    public async Task 工作中心覆寫優先()
    {
        await SeedAsync(5m);
        var q = (await Service(Policy(2)).GetWorkOrderSlipQuotaAsync("WO1")).Single();
        Assert.Equal(5m, q.RequestableQty);
    }

    [Fact]
    public async Task 沒注入超量判定的舊呼叫端_行為不變()
    {
        await SeedAsync(5m);
        var q = (await Service(null).GetWorkOrderSlipQuotaAsync("WO1")).Single();
        Assert.Equal(0m, q.RequestableQty);
    }
}
