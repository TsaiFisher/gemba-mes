using Microsoft.AspNetCore.Mvc;
using Moq;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.QCR.Controllers;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.QCR;

/// <summary>
/// NCR 明細面板的「追溯此批號」連結（lot-traceability-a1.md F4）：批號追溯有自己的權限項目，
/// 沒有它的讀取權限就不顯示連結（點了也只會 Forbid）。畫面只在 ViewBag.CanTraceLot 為真且有批號時畫。
/// </summary>
public class NcrTraceLotLinkTests : TestBase
{
    private const string PlantId = "P001";
    private readonly Mock<IPermissionService> _perm = new();

    public NcrTraceLotLinkTests()
    {
        _context.CurrentPlantId = PlantId;
        _perm.Setup(p => p.CanRead("Ncr")).ReturnsAsync(true);
        _context.NonConformanceReports.Add(new NonConformanceReport
        {
            NcrId = "NCR-1", PlantId = PlantId, CreatedBy = "user1", SourceType = "Manual",
            ProductCode = "P", Qty = 1m, UomCode = "EA", Disposition = "Scrap", NcrStatus = NcrStatus.Open, LotNo = "LOT-1",
        });
        _context.SaveChanges();
    }

    private NcrController Build()
    {
        var ctrl = new NcrController(
            GetMockLocalizer<ProjectZSharedResource>().Object, new Mock<IDocNumberService>().Object,
            new Mock<IApprovalService>().Object, new Mock<IInventoryPostingService>().Object, new Mock<IDateTimeService>().Object,
            new Mock<Modules.QCR.Services.IQcrReturnService>().Object,
            new Mock<SmartFactory.MES.Modules.MFG.Services.IReworkWorkOrderService>().Object);
        var user = new Mock<IUserContext>();
        user.Setup(u => u.PlantId).Returns(PlantId);
        user.Setup(u => u.UserId).Returns("user1");
        ctrl.ControllerContext = GetControllerContextWithServices(permService: _perm.Object, userContext: user.Object);
        return ctrl;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 明細面板_追溯連結跟著批號追溯的讀取權限(bool canTrace)
    {
        _perm.Setup(p => p.CanRead("LotTrace")).ReturnsAsync(canTrace);

        var view = Assert.IsAssignableFrom<ViewResult>(await Build().Details("NCR-1"));

        Assert.Equal(canTrace, view.ViewData["CanTraceLot"]);
        _perm.Verify(p => p.CanRead("LotTrace"), Times.Once);
    }
}
