using Moq;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.QCR.Controllers;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.QCR;

/// <summary>
/// NCR 報廢的追溯鍵（lot-traceability-a1.md §D3）：製程檢驗開出的報廢，記下是哪張工單的不良；
/// 進料檢驗與手開的不填。報廢過帳只在這裡發生，流程整合測試沒有走到，由本組單元測試守。
/// </summary>
public class NcrScrapTraceKeyTests : TestBase
{
    private const string PlantId = "P001";
    private readonly Mock<IInventoryPostingService> _post = new();
    private PostDocSimplifiedRequest? _captured;

    public NcrScrapTraceKeyTests()
    {
        _context.CurrentPlantId = PlantId;
        _post.Setup(p => p.PostDocSimplifiedAsync(It.IsAny<PostDocSimplifiedRequest>(), It.IsAny<CancellationToken>()))
             .Callback<PostDocSimplifiedRequest, CancellationToken>((r, _) => _captured = r)
             .Returns(Task.CompletedTask);
        _context.Dispatches.Add(new Dispatch { DispatchId = "DSP-1", WorkOrderId = "WO-IPQC", OperationSeq = 10, Quantity = 1m, PlantId = PlantId });
        _context.InspectionOrders.AddRange(
            new InspectionOrder { InspectionOrderId = "IO-IPQC", InspectionType = "IPQC", SourceDocId = "DSP-1", ProductCode = "P", PlantId = PlantId },
            new InspectionOrder { InspectionOrderId = "IO-IQC",  InspectionType = "IQC",  SourceDocId = "DSP-1", ProductCode = "P", PlantId = PlantId },
            new InspectionOrder { InspectionOrderId = "IO-LOST", InspectionType = "IPQC", SourceDocId = "DSP-404", ProductCode = "P", PlantId = PlantId });
        _context.SaveChanges();
    }

    private NcrController Build()
    {
        var docNo = new Mock<IDocNumberService>();
        docNo.Setup(d => d.NextAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<DateOnly?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync("SC-0001");
        var dt = new Mock<IDateTimeService>();
        dt.Setup(d => d.GetLocalDate(It.IsAny<string?>())).Returns(new DateOnly(2026, 12, 18));
        var ctrl = new NcrController(
            GetMockLocalizer<ProjectZSharedResource>().Object, docNo.Object,
            new Mock<IApprovalService>().Object, _post.Object, dt.Object,
            new Mock<Modules.QCR.Services.IQcrReturnService>().Object,
            new Mock<SmartFactory.MES.Modules.MFG.Services.IReworkWorkOrderService>().Object);
        var user = new Mock<IUserContext>();
        user.Setup(u => u.PlantId).Returns(PlantId);
        user.Setup(u => u.UserId).Returns("user1");
        ctrl.ControllerContext = GetControllerContextWithServices(userContext: user.Object);
        return ctrl;
    }

    [Theory]
    [InlineData("InspectionOrder", "IO-IPQC", "WO-IPQC")]   // 製程檢驗：經派工單取工單
    [InlineData("InspectionOrder", "IO-IQC",  null)]        // 進料檢驗：來源是收貨單，不填
    [InlineData("InspectionOrder", "IO-LOST", null)]        // 派工單查不到：不猜
    [InlineData("Manual",          null,      null)]
    public async Task 報廢過帳帶上不良品所屬工單(string sourceType, string? sourceId, string? expectedWo)
    {
        _context.NonConformanceReports.Add(new NonConformanceReport
        {
            NcrId = "NCR-1", PlantId = PlantId, CreatedBy = "user1", SourceType = sourceType, SourceId = sourceId,
            ProductCode = "P", Qty = 2m, UomCode = "EA", Disposition = "Scrap", NcrStatus = NcrStatus.Open,
            WhCode = "WH1", LocationCode = "L1", LotNo = "LOT-1",
        });
        _context.SaveChanges();

        await Build().Execute("NCR-1");

        Assert.NotNull(_captured);
        Assert.Equal("IJ", _captured!.TypeCode);
        Assert.Equal(expectedWo, _captured.WorkOrderId);
        Assert.Null(_captured.PartnerCode);   // 報廢不是交接，沒有往來對象
    }
}
