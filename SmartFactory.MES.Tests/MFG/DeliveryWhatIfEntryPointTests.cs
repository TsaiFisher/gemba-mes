using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.MFG.Controllers;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 交期試算的三個入口（delivery-whatif-b3.md §4）：生產批清單與明細、預計延誤篩選、排程甘特的派工面板。
/// 按鈕只給看得到交期試算的人（讀取權限分開判斷：能看生產批不代表能試算）。
/// </summary>
public class DeliveryWhatIfEntryPointTests : TestBase
{
    private const string Plant = "P1";
    public DeliveryWhatIfEntryPointTests() => _context.CurrentPlantId = Plant;

    private static Mock<IPermissionService> Perm(bool canWhatIf)
    {
        var perm = new Mock<IPermissionService>();
        perm.Setup(p => p.CanRead(It.IsAny<string>())).ReturnsAsync(true);
        perm.Setup(p => p.CanRead("DeliveryWhatIf")).ReturnsAsync(canWhatIf);
        return perm;
    }

    private ProductionBatchController Batches(bool canWhatIf) =>
        new(GetMockLocalizer<ProjectZSharedResource>().Object, new Mock<IWorkOrderReleaseService>().Object, new Mock<IUomService>().Object)
        {
            ControllerContext = GetControllerContextWithServices(permService: Perm(canWhatIf).Object),
        };

    private void Seed(string id, bool late)
    {
        _context.ProductionBatches.Add(new ProductionBatch
        {
            BatchId = id, MrpRunId = "M", MrpRunLineSeq = 1, ProductCode = "P", Quantity = 1, Priority = 5,
            PlannedEndDate = new DateTime(2026, 6, 20, 0, 0, 0, DateTimeKind.Utc), IsPredictedLate = late, PlantId = Plant,
        });
    }

    [Fact]
    public async Task 生產批清單_只看預計延誤時只列延誤批_未勾時全列()
    {
        Seed("B1", late: true);
        Seed("B2", late: false);
        _context.SaveChanges();
        var c = Batches(canWhatIf: true);

        var late = Assert.IsType<ViewResult>(await c.Index(searched: true, onlyLate: true));
        Assert.Equal(new[] { "B1" }, ((IEnumerable<ProductionBatch>)late.Model!).Select(b => b.BatchId));
        Assert.True((bool)c.ViewBag.OnlyLate);

        var all = Assert.IsType<ViewResult>(await c.Index(searched: true));
        Assert.Equal(new[] { "B1", "B2" }, ((IEnumerable<ProductionBatch>)all.Model!).Select(b => b.BatchId).OrderBy(x => x));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 生產批清單與明細_試算按鈕跟著交期試算的讀取權限(bool canWhatIf)
    {
        Seed("B1", late: true);
        _context.SaveChanges();
        var c = Batches(canWhatIf);

        await c.Index(searched: true);
        Assert.Equal(canWhatIf, (bool)c.ViewBag.CanWhatIf);

        var d = Batches(canWhatIf);
        Assert.IsAssignableFrom<ViewResult>(await d.Details("B1"));   // 非 Ajax 回完整頁
        Assert.Equal(canWhatIf, (bool)d.ViewBag.CanWhatIf);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 排程派工面板_試算連結跟著交期試算的讀取權限(bool canWhatIf)
    {
        Seed("B1", late: false);
        _context.WorkOrders.Add(new WorkOrder
            { WorkOrderId = "W1", ProductionBatchId = "B1", ProductCode = "P", RoutingId = "R", Quantity = 1, Status = WorkOrderStatus.Released, PlantId = Plant });
        _context.WorkOrderOperations.Add(new WorkOrderOperation { WorkOrderId = "W1", OperationSeq = 10, OperationName = "OP10", WorkCenterId = "WA" });
        _context.Dispatches.Add(new Dispatch { DispatchId = "D1", WorkOrderId = "W1", OperationSeq = 10, Quantity = 1, PlantId = Plant });
        _context.SaveChanges();
        var user = new Mock<IUserContext>();
        user.Setup(u => u.PlantId).Returns(Plant);
        var c = new ScheduleController(new Mock<ISchedulingEngine>().Object, GetMockLocalizer<ProjectZSharedResource>().Object,
                                       new Mock<IDateTimeService>().Object)
        {
            ControllerContext = GetControllerContextWithServices(permService: Perm(canWhatIf).Object, userContext: user.Object,
                configureServices: s => s.AddSingleton(new Mock<IPlantParamService>().Object)),
        };

        Assert.IsType<PartialViewResult>(await c.DispatchPanel("D1"));
        Assert.Equal(canWhatIf, (bool)c.ViewBag.CanWhatIf);
        Assert.Equal("B1", (string)c.ViewBag.BatchId);
    }
}
