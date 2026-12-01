using Microsoft.AspNetCore.Mvc;
using Moq;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.MFG.Controllers;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 上工待確認畫面（SessionReviewController，2026-11-20）的控制器層：權限閘門、清單篩選、
/// 確認面板預設值、送出時的時區換算與確認人。
///
/// <para>補差額的帳務規則在 <see cref="SessionAutoCloseTests"/>（服務層）。這裡守的是控制器自己的事——
/// 沒有權限也能確認、datetime-local 沒換成 UTC 就交給服務（差 8 小時）、確認人沒記到登入者，
/// 這幾種壞法服務層的測試都照不到。</para>
/// </summary>
public class SessionReviewControllerTests : TestBase
{
    private const string PlantId = "P1";
    private readonly Mock<ISessionReviewService> _review = new();
    private readonly Mock<IDateTimeService> _dt = new();

    public SessionReviewControllerTests()
    {
        _context.CurrentPlantId = PlantId;
        // 廠別當地＝UTC+8
        _dt.Setup(x => x.ToUtcTime(It.IsAny<DateTime>())).Returns<DateTime>(t => DateTime.SpecifyKind(t.AddHours(-8), DateTimeKind.Utc));
        _dt.Setup(x => x.ToLocalTime(It.IsAny<DateTime>())).Returns<DateTime>(t => DateTime.SpecifyKind(t.AddHours(8), DateTimeKind.Unspecified));
    }

    private SessionReviewController NewController(bool canRead = true, bool canUpdate = true, bool ajax = false)
    {
        var perm = new Mock<IPermissionService>();
        perm.Setup(p => p.CanRead(It.IsAny<string>())).ReturnsAsync(canRead);
        perm.Setup(p => p.CanUpdate(It.IsAny<string>())).ReturnsAsync(canUpdate);
        var c = new SessionReviewController(_review.Object, _dt.Object)
        {
            ControllerContext = GetControllerContextWithServices(userId: "boss", permService: perm.Object, dateTimeService: _dt.Object),
        };
        if (ajax) c.ControllerContext.HttpContext.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
        return c;
    }

    private async Task SeedAsync()
    {
        var day = new DateTime(2026, 11, 18, 0, 0, 0, DateTimeKind.Utc);
        _context.ProductionSessions.AddRange(
            new ProductionSession { SessionId = "S-AUTO", DispatchId = "D1", WorkOrderId = "WO1", PlantId = PlantId,
                Status = ProductionSessionStatus.AutoClosed, StartAt = day, EndAt = day.AddHours(9), AutoClosedAt = day.AddHours(11) },
            new ProductionSession { SessionId = "S-OPEN", DispatchId = "D1", WorkOrderId = "WO1", PlantId = PlantId,
                Status = ProductionSessionStatus.Open, StartAt = day },
            new ProductionSession { SessionId = "S-DONE", DispatchId = "D1", WorkOrderId = "WO1", PlantId = PlantId,
                Status = ProductionSessionStatus.Closed, StartAt = day, EndAt = day.AddHours(8),
                ReviewedAt = day.AddDays(1), ReviewedBy = "boss" },
            new ProductionSession { SessionId = "S-PLAIN", DispatchId = "D1", WorkOrderId = "WO1", PlantId = PlantId,
                Status = ProductionSessionStatus.Closed, StartAt = day, EndAt = day.AddHours(8) });
        await _context.SaveChangesAsync();
    }

    private static string[] Ids(IActionResult r)
        => ((PaginatedList<SessionReviewRow>)Assert.IsType<ViewResult>(r).Model!).Select(x => x.SessionId).OrderBy(x => x).ToArray();

    // ── 權限 ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task 沒有讀取權限_清單回Forbid()
        => Assert.IsType<ForbidResult>(await NewController(canRead: false).Index());

    [Fact]
    public async Task 沒有修改權限_確認面板與送出都回Forbid且不呼叫服務()
    {
        await SeedAsync();
        var c = NewController(canUpdate: false);
        Assert.IsType<ForbidResult>(await c.Review("S-AUTO"));
        Assert.IsType<ForbidResult>(await c.Review("S-AUTO", new DateTime(2026, 11, 18, 16, 0, 0), null));
        _review.VerifyNoOtherCalls();
    }

    // ── 清單 ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task 預設只列待確認的自動收斂上工_未下工與一般已下工都不列()
    {
        await SeedAsync();
        Assert.Equal(new[] { "S-AUTO" }, Ids(await NewController().Index()));
    }

    [Fact]
    public async Task 已確認篩選列出確認過的_全部篩選列出兩者_未知值退回待確認()
    {
        await SeedAsync();
        Assert.Equal(new[] { "S-DONE" }, Ids(await NewController().Index(status: SessionReviewController.StatusConfirmed)));
        Assert.Equal(new[] { "S-AUTO", "S-DONE" }, Ids(await NewController().Index(status: SessionReviewController.StatusAll)));
        Assert.Equal(new[] { "S-AUTO" }, Ids(await NewController().Index(status: "x")));
    }

    // ── 確認面板 ─────────────────────────────────────────────────────────

    [Fact]
    public async Task 確認面板_預設下工時間為推定時間的廠別當地時刻()
    {
        await SeedAsync();
        var r = Assert.IsType<PartialViewResult>(await NewController(ajax: true).Review("S-AUTO"));
        Assert.Equal("2026-11-18T17:00", r.ViewData["DefaultEndLocal"]);   // 09:00 UTC＝17:00 當地
    }

    [Fact]
    public async Task 確認面板_查無上工回NotFound()
        => Assert.IsType<NotFoundResult>(await NewController().Review("NOPE"));

    // ── 送出 ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task 送出_當地時間換成UTC交給服務_確認人是登入者()
    {
        await SeedAsync();
        _review.Setup(x => x.ConfirmAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<string?>(),
                It.IsAny<string>(), It.IsAny<DateTime>()))
            .ReturnsAsync((string?)null);

        var r = Assert.IsType<JsonResult>(await NewController().Review("S-AUTO", new DateTime(2026, 11, 18, 16, 0, 0), "實際 16:00"));

        Assert.True((bool)r.Value!.GetType().GetProperty("success")!.GetValue(r.Value)!);
        _review.Verify(x => x.ConfirmAsync("S-AUTO",
            new DateTime(2026, 11, 18, 8, 0, 0, DateTimeKind.Utc), "實際 16:00", "boss", It.IsAny<DateTime>()), Times.Once);
    }

    [Fact]
    public async Task 送出_沒填下工時間_不呼叫服務並回錯誤()
    {
        var r = Assert.IsType<JsonResult>(await NewController().Review("S-AUTO", default, null));
        Assert.False((bool)r.Value!.GetType().GetProperty("success")!.GetValue(r.Value)!);
        _review.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task 送出_服務拒絕時回傳它的訊息()
    {
        _review.Setup(x => x.ConfirmAsync(It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<string?>(),
                It.IsAny<string>(), It.IsAny<DateTime>()))
            .ReturnsAsync("下工時間不合理");

        var r = Assert.IsType<JsonResult>(await NewController().Review("S-AUTO", new DateTime(2026, 11, 18, 16, 0, 0), null));

        Assert.False((bool)r.Value!.GetType().GetProperty("success")!.GetValue(r.Value)!);
        Assert.Equal("下工時間不合理", r.Value.GetType().GetProperty("message")!.GetValue(r.Value));
    }
}
