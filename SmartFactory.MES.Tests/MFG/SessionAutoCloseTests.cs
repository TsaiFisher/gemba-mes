using Microsoft.EntityFrameworkCore;
using Moq;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 忘記下工的上工自動收斂與主管確認（2026-11-20，mfg-domain.md §16.3b）。
/// 時間一律以台北時間（UTC+8）推演：本地 08:00 ＝ UTC 00:00。
/// </summary>
public class SessionAutoCloseTests : TestBase
{
    private const string PlantId = "P001";
    private static readonly TimeZoneInfo Taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");

    /// <summary>台北 2026-11-18（週三）的本地時刻 → UTC。</summary>
    private static DateTime Tpe(int day, int hour, int minute = 0) =>
        TimeZoneInfo.ConvertTimeToUtc(new DateTime(2026, 11, day, hour, minute, 0, DateTimeKind.Unspecified), Taipei);

    private static Func<DateOnly, ShiftDayWindow?> Every(TimeOnly start, TimeOnly end, decimal overtime = 0) =>
        _ => new ShiftDayWindow(start, end, overtime);

    // ── 推定下工時間 ────────────────────────────────────────────────────────

    [Fact]
    public void 日班_推定下工是收班時間_提早打卡也算這一班()
    {
        var presumed = SessionAutoCloseService.PresumedClockOutUtc(Tpe(18, 7, 30), Taipei, Every(new(8, 0), new(17, 0)), 8);
        Assert.Equal(Tpe(18, 17), presumed);
    }

    [Fact]
    public void 有排加班_算到加班結束()
    {
        var presumed = SessionAutoCloseService.PresumedClockOutUtc(Tpe(18, 8), Taipei, Every(new(8, 0), new(17, 0), overtime: 2), 8);
        Assert.Equal(Tpe(18, 19), presumed);
    }

    [Theory]
    [InlineData(23)]   // 夜班開始後上工
    [InlineData(2)]    // 午夜後才上工：屬於前一天開始的那一班
    public void 跨午夜夜班_推定下工是隔天早上收班(int startHour)
    {
        var start = startHour >= 12 ? Tpe(18, startHour) : Tpe(19, startHour);
        var presumed = SessionAutoCloseService.PresumedClockOutUtc(start, Taipei, Every(new(22, 0), new(6, 0)), 8);
        Assert.Equal(Tpe(19, 6), presumed);
    }

    [Fact]
    public void 沒有班別_推定為上工後固定時數()
    {
        var presumed = SessionAutoCloseService.PresumedClockOutUtc(Tpe(18, 9), Taipei, null, 8);
        Assert.Equal(Tpe(18, 17), presumed);
    }

    [Fact]
    public void 班外上工_例如收班後才臨時趕工_用推定時數()
    {
        var presumed = SessionAutoCloseService.PresumedClockOutUtc(Tpe(18, 20), Taipei, Every(new(8, 0), new(17, 0)), 3);
        Assert.Equal(Tpe(18, 23), presumed);
    }

    // ── 收斂服務 ────────────────────────────────────────────────────────────

    private readonly Dictionary<string, string?> _params = new();

    private async Task<Plant> SeedAsync(bool withShift = true, bool isLine = false)
    {
        _context.CurrentPlantId = PlantId;
        var plant = new Plant { Id = PlantId, Name = "P1", DefaultTimeZone = "Asia/Taipei" };
        _context.Plants.Add(plant);
        if (withShift)
        {
            _context.Set<ShiftGroup>().Add(new ShiftGroup { GroupCode = "DAY", GroupName = "DAY", PlantId = PlantId, IsActive = true });
            for (var d = 1; d <= 7; d++)
                _context.Set<ShiftGroupDay>().Add(new ShiftGroupDay
                    { GroupCode = "DAY", DayOfWeek = d, WorkStart = new TimeOnly(8, 0), WorkEnd = new TimeOnly(17, 0) });
        }
        _context.Set<WorkCenter>().Add(new WorkCenter
        {
            WorkCenterCode = "WC1", WorkCenterName = "WC1", PlantId = PlantId, IsProductionLine = isLine,
            ShiftGroupCode = withShift ? "DAY" : null, StandardLaborCost = 100m, MachineHourlyRate = 50m,
        });
        _context.WorkOrders.Add(new WorkOrder { WorkOrderId = "WO1", PlantId = PlantId, Status = WorkOrderStatus.InProgress });
        _context.WorkOrderOperations.Add(new WorkOrderOperation { WorkOrderId = "WO1", OperationSeq = 1, WorkCenterId = "WC1" });
        _context.Dispatches.Add(new Dispatch { DispatchId = "D1", WorkOrderId = "WO1", OperationSeq = 1, PlantId = PlantId, Status = DispatchStatus.InProgress });
        _context.ProductionSessions.Add(new ProductionSession
        {
            SessionId = "S1", DispatchId = "D1", WorkOrderId = "WO1", PlantId = PlantId, OperatorId = "alice",
            StartAt = Tpe(18, 8), Status = ProductionSessionStatus.Open,
        });
        await _context.SaveChangesAsync();
        return plant;
    }

    private SessionAutoCloseService AutoClose()
    {
        var pp = new Mock<IPlantParamService>();
        pp.Setup(p => p.GetAsync(It.IsAny<string>(), PlantId, It.IsAny<CancellationToken>()))
          .ReturnsAsync((string k, string? _, CancellationToken _) => _params.GetValueOrDefault(k));
        return new SessionAutoCloseService(_context, pp.Object, new ProductionCostAccrualService(_context));
    }

    [Fact]
    public async Task 收班加寬限後仍未下工_以收班時間收斂並入帳()
    {
        var plant = await SeedAsync();

        var n = await AutoClose().RunForPlantAsync(plant, Tpe(18, 19, 1));   // 17:00 + 2h 寬限已過
        await _context.SaveChangesAsync();

        Assert.Equal(1, n);
        var s = await _context.ProductionSessions.SingleAsync();
        Assert.Equal(ProductionSessionStatus.AutoClosed, s.Status);
        Assert.Equal(Tpe(18, 17), s.EndAt);
        Assert.Equal(Tpe(18, 19, 1), s.AutoClosedAt);
        var wo = await _context.WorkOrders.SingleAsync();
        Assert.Equal(900m, wo.ActualLaborCost);       // 9h × 100（依推定時間先入帳）
        Assert.Equal(450m, wo.ActualOverheadCost);    // 9h × 50
    }

    [Fact]
    public async Task 背景排程沒有使用者情境_成本照樣入帳()
    {
        // 2026-11-20 實機驗證抓到：背景排程沒有使用者，廠別全域過濾讓入帳服務查不到派工，
        // 上工被收斂了、工單成本卻是 0。其他測試都設了目前廠別，照不出這個情境。
        var plant = await SeedAsync();
        _context.CurrentPlantId = null;

        await AutoClose().RunForPlantAsync(plant, Tpe(18, 19, 1));
        await _context.SaveChangesAsync();

        var wo = await _context.WorkOrders.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(900m, wo.ActualLaborCost);
        Assert.Equal(450m, wo.ActualOverheadCost);
        Assert.Equal(9m, (await _context.ProductionSessions.IgnoreQueryFilters().SingleAsync()).LaborHours);
    }

    [Fact]
    public async Task 生產線兩人都忘記下工_同一批收斂_製費結算一次()
    {
        // 同一批次關多筆、中間不存檔：製費判斷原本直接查資料庫，兩筆都以為對方還開著，製費永遠不結算（2026-11-23 修正）
        var plant = await SeedAsync(isLine: true);
        _context.ProductionSessions.Add(new ProductionSession
        {
            SessionId = "S2", DispatchId = "D1", WorkOrderId = "WO1", PlantId = PlantId, OperatorId = "bob",
            StartAt = Tpe(18, 9), Status = ProductionSessionStatus.Open,
        });
        await _context.SaveChangesAsync();

        var n = await AutoClose().RunForPlantAsync(plant, Tpe(18, 19, 1));
        await _context.SaveChangesAsync();

        Assert.Equal(2, n);
        var wo = await _context.WorkOrders.SingleAsync();
        Assert.Equal(1700m, wo.ActualLaborCost);     // alice 9h＋bob 8h，各 × 100
        Assert.Equal(450m, wo.ActualOverheadCost);   // 08–17 時間窗 9h × 50，只算一次
    }

    [Fact]
    public async Task 寬限期內不動()
    {
        var plant = await SeedAsync();
        Assert.Equal(0, await AutoClose().RunForPlantAsync(plant, Tpe(18, 18, 59)));
        Assert.Equal(ProductionSessionStatus.Open, (await _context.ProductionSessions.SingleAsync()).Status);
    }

    [Fact]
    public async Task 寬限設0_停用()
    {
        var plant = await SeedAsync();
        _params[ProjectZSystemParamKeys.MfgSessionAutoCloseGraceHours] = "0";
        Assert.Equal(0, await AutoClose().RunForPlantAsync(plant, Tpe(20, 8)));
    }

    [Fact]
    public async Task 沒有班別_依推定時數收斂()
    {
        var plant = await SeedAsync(withShift: false);
        _params[ProjectZSystemParamKeys.MfgSessionAssumedShiftHours] = "10";

        Assert.Equal(0, await AutoClose().RunForPlantAsync(plant, Tpe(18, 19, 59)));   // 18:00 + 2h 前
        Assert.Equal(1, await AutoClose().RunForPlantAsync(plant, Tpe(18, 20, 1)));
        Assert.Equal(Tpe(18, 18), (await _context.ProductionSessions.SingleAsync()).EndAt);
    }

    // ── 主管確認 ────────────────────────────────────────────────────────────

    private async Task<SessionReviewService> AutoClosedAsync(bool isLine = false)
    {
        var plant = await SeedAsync(isLine: isLine);
        await AutoClose().RunForPlantAsync(plant, Tpe(18, 19, 1));
        await _context.SaveChangesAsync();
        return new SessionReviewService(_context, new ProductionCostAccrualService(_context));
    }

    [Fact]
    public async Task 確認提早下工_狀態轉已關閉_人工與機台成本補差額()
    {
        var svc = await AutoClosedAsync();

        var err = await svc.ConfirmAsync("S1", Tpe(18, 15), "交班時忘了按下工", "boss", Tpe(19, 8));
        await _context.SaveChangesAsync();

        Assert.Null(err);
        var s = await _context.ProductionSessions.SingleAsync();
        Assert.Equal(ProductionSessionStatus.Closed, s.Status);
        Assert.Equal(Tpe(18, 15), s.EndAt);
        Assert.Equal("boss", s.ReviewedBy);
        Assert.Equal(7m, s.LaborHours);
        var wo = await _context.WorkOrders.SingleAsync();
        Assert.Equal(700m, wo.ActualLaborCost);      // 900 − 2h × 100
        Assert.Equal(350m, wo.ActualOverheadCost);   // 450 − 2h × 50
    }

    [Fact]
    public async Task 生產線確認_製費依聯集差額()
    {
        var svc = await AutoClosedAsync(isLine: true);

        await svc.ConfirmAsync("S1", Tpe(18, 16), null, "boss", Tpe(19, 8));
        await _context.SaveChangesAsync();

        // 生產線入帳時依時間窗 08–17＝9h×50＝450；確認成 16:00 後聯集 8h → 400
        Assert.Equal(400m, (await _context.WorkOrders.SingleAsync()).ActualOverheadCost);
    }

    [Theory]
    [InlineData(18, 7)]    // 早於上工
    [InlineData(19, 9)]    // 晚於現在（現在＝19 日 08:00）
    public async Task 不合理的下工時間_拒絕且不改資料(int day, int hour)
    {
        var svc = await AutoClosedAsync();

        var err = await svc.ConfirmAsync("S1", Tpe(day, hour), null, "boss", Tpe(19, 8));

        Assert.NotNull(err);
        Assert.Equal(ProductionSessionStatus.AutoClosed, (await _context.ProductionSessions.SingleAsync()).Status);
    }

    [Fact]
    public async Task 已確認過的不能再確認()
    {
        var svc = await AutoClosedAsync();
        await svc.ConfirmAsync("S1", Tpe(18, 17), null, "boss", Tpe(19, 8));
        await _context.SaveChangesAsync();

        Assert.NotNull(await svc.ConfirmAsync("S1", Tpe(18, 16), null, "boss", Tpe(19, 8)));
    }
}
