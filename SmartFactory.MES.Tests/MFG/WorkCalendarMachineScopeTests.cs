using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using SmartFactory.MES.Modules.ACT.Services;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Controllers;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 工作日曆的機台範疇（delivery-whatif-b3.md §9 #4，2026-12-23）。
///
/// <para>排程查機台層時段是 (機台, 工作中心, 日期) 完整比對；畫面的機台是自由文字、工作中心可空，
/// 只填機台的列（含加班）排程看不到，存檔成功、重排不變、沒有錯誤訊息。修在寫入端：
/// 由機台主檔補上工作中心、對不上就擋；既有資料列出來（畫面橫幅＋資料稽核）並提供一鍵修補。</para>
/// </summary>
public class WorkCalendarMachineScopeTests : TestBase
{
    private const string P1 = "P1", P2 = "P2";
    // 2027-01-04 是週一
    private static readonly DateOnly Mon = new(2027, 1, 4), Tue = new(2027, 1, 5);

    public WorkCalendarMachineScopeTests()
    {
        _context.CurrentPlantId = P1;
        _context.Add(new WorkCenter { WorkCenterCode = "WC1", WorkCenterName = "WC1", PlantId = P1 });
        _context.Add(new WorkCenter { WorkCenterCode = "WC2", WorkCenterName = "WC2", PlantId = P1 });
        _context.Add(new WorkCenter { WorkCenterCode = "WC9", WorkCenterName = "WC9", PlantId = P2 });
        _context.Add(new WorkCenterMachine { WorkCenterCode = "WC1", MachineCode = "M1", MachineName = "M1" });
        _context.Add(new WorkCenterMachine { WorkCenterCode = "WC1", MachineCode = "M2", MachineName = "M2" });
        _context.Add(new WorkCenterMachine { WorkCenterCode = "WC2", MachineCode = "M2", MachineName = "M2" });
        _context.Add(new WorkCenterMachine { WorkCenterCode = "WC9", MachineCode = "M3", MachineName = "M3" });   // 別廠的機台
        _context.Add(new Shift { ShiftCode = "S1", ShiftName = "S1", PlantId = P1,
            StartTime = new TimeOnly(8, 0), EndTime = new TimeOnly(17, 0) });
        _context.Add(new ShiftGroup { GroupCode = "G1", GroupName = "G1", PlantId = P1, IsDefault = true, IsActive = true });
        for (var d = 1; d <= 5; d++)
            _context.Add(new ShiftGroupDay { GroupCode = "G1", DayOfWeek = d, Shift1Code = "S1",
                DailyRegularHours = 9m, DailyOvertimeHours = 2m });
        _context.SaveChanges();
    }

    private Task<WorkCalendarScope> Resolve(string? wc, string? mc, string plant = P1)
        => WorkCalendarGenerator.ResolveScopeAsync(_context, plant, wc, mc);

    private WorkCalendarController Controller()
    {
        var perm = new Mock<IPermissionService>();
        perm.Setup(x => x.CanCreate(It.IsAny<string>())).ReturnsAsync(true);
        perm.Setup(x => x.CanUpdate(It.IsAny<string>())).ReturnsAsync(true);
        perm.Setup(x => x.CanRead(It.IsAny<string>())).ReturnsAsync(true);
        var user = new Mock<IUserContext>();
        user.Setup(u => u.PlantId).Returns(P1);
        var ctrl = new WorkCalendarController(_context, user.Object, perm.Object,
            GetMockLocalizer<SmartFactory.MES.ProjectZSharedResource>().Object)
            { ControllerContext = GetControllerContext() };
        ctrl.ControllerContext.HttpContext.Request.Headers["X-Requested-With"] = "XMLHttpRequest";
        return ctrl;
    }

    private List<WorkCalendarSegment> Segs(string? wc, string? mc) => _context.WorkCalendarSegments.AsNoTracking()
        .Where(s => s.WorkCenterId == wc && s.MachineCode == mc).OrderBy(s => s.Date).ThenBy(s => s.Seq).ToList();

    private List<WorkCalendar> Heads(string? wc, string? mc) => _context.WorkCalendars.AsNoTracking()
        .Where(h => h.WorkCenterId == wc && h.MachineCode == mc).OrderBy(h => h.Date).ToList();

    private static object? Prop(IActionResult r, string name)
    {
        var v = Assert.IsType<JsonResult>(r).Value!;
        return v.GetType().GetProperty(name)!.GetValue(v);
    }

    // ── 範疇解析 ─────────────────────────────────────────────

    [Fact]
    public async Task 機台空白_原樣通過_工作中心層與全廠層不受影響()
    {
        var a = await Resolve("WC1", "  ");
        Assert.True(a.Ok); Assert.Equal("WC1", a.WorkCenterId); Assert.Null(a.MachineCode);
        var b = await Resolve("", null);
        Assert.True(b.Ok); Assert.Null(b.WorkCenterId);
    }

    [Fact]
    public async Task 只填機台_由機台主檔補上工作中心()
    {
        var s = await Resolve(null, " M1 ");
        Assert.True(s.Ok);
        Assert.Equal(("WC1", "M1"), (s.WorkCenterId, s.MachineCode));
    }

    [Fact]
    public async Task 機台屬多個工作中心_沒指定就擋_指定了就過()
    {
        var s = await Resolve(null, "M2");
        Assert.Equal(WorkCalendarScope.MachineAmbiguous, s.ErrorKey);
        Assert.Equal(new[] { "WC1", "WC2" }, s.MachineWorkCenters);
        Assert.True((await Resolve("WC2", "M2")).Ok);
    }

    [Fact]
    public async Task 機台不屬於所選工作中心_擋並列出所屬()
    {
        var s = await Resolve("WC2", "M1");
        Assert.Equal(WorkCalendarScope.MachineNotInWorkCenter, s.ErrorKey);
        Assert.Equal(new[] { "WC1" }, s.MachineWorkCenters);
    }

    [Fact]
    public async Task 查無機台或機台在別廠_擋()
    {
        Assert.Equal(WorkCalendarScope.MachineUnknown, (await Resolve(null, "MX")).ErrorKey);
        Assert.Equal(WorkCalendarScope.MachineUnknown, (await Resolve(null, "M3")).ErrorKey);
        Assert.True((await Resolve(null, "M3", P2)).Ok);
    }

    // ── 控制器：新增／編輯／批次 ─────────────────────────────

    [Fact]
    public async Task 新增只填機台_存成完整範疇_且只重建當天的時段()
    {
        await Controller().Create(new WorkCalendar { Date = Tue, MachineCode = "M1", TM_WKS = 9m, TM_WKO = 3m });

        var h = Assert.Single(Heads("WC1", "M1"));
        Assert.Equal(Tue, h.Date);
        Assert.Empty(Heads(null, "M1"));
        // 只有當天：整月重建會讓機台整月都有自己的時段，蓋過工作中心層別天手調的加班
        var segs = Segs("WC1", "M1");
        Assert.All(segs, s => Assert.Equal(Tue, s.Date));
        Assert.Equal(9 * 60 + 3 * 60, segs.Sum(s => s.EndMinute - s.StartMinute));   // 加班取這一列的 3 小時
    }

    [Fact]
    public async Task 新增_機台有歧義_欄位錯誤且不存檔()
    {
        var ctrl = Controller();
        var r = await ctrl.Create(new WorkCalendar { Date = Tue, MachineCode = "M2" });

        Assert.IsType<PartialViewResult>(r);
        Assert.True(ctrl.ModelState.ContainsKey(nameof(WorkCalendar.MachineCode)));
        Assert.Equal(WorkCalendarScope.MachineAmbiguous, ctrl.ModelState[nameof(WorkCalendar.MachineCode)]!.Errors.Single().ErrorMessage);
        Assert.Empty(_context.WorkCalendars);
        Assert.Empty(_context.WorkCalendarSegments);
    }

    [Fact]
    public async Task 編輯_改成別台的工作中心_擋()
    {
        _context.WorkCalendars.Add(new WorkCalendar { PlantId = P1, WorkCenterId = "WC1", MachineCode = "M1", Date = Tue });
        _context.SaveChanges();
        var row = _context.WorkCalendars.AsNoTracking().Single();
        _context.ChangeTracker.Clear();

        var ctrl = Controller();
        await ctrl.Edit(row.Id, new WorkCalendar { Id = row.Id, Date = Tue, WorkCenterId = "WC2", MachineCode = "M1" });

        Assert.True(ctrl.ModelState.ContainsKey(nameof(WorkCalendar.MachineCode)));
        Assert.Equal("WC1", _context.WorkCalendars.AsNoTracking().Single().WorkCenterId);
    }

    [Fact]
    public async Task 編輯搬到別月_舊範疇只重建時段_不把搬走的那天長回來()
    {
        Assert.True((bool)Prop(await Controller().BatchGenerate(2027, 1, null, "WC1", null), "success")!);
        var monday = Heads("WC1", null).Single(h => h.Date == Mon);
        _context.ChangeTracker.Clear();

        await Controller().Edit(monday.Id, new WorkCalendar
            { Id = monday.Id, Date = new DateOnly(2027, 2, 1), WorkCenterId = "WC1", ShiftGroupCode = monday.ShiftGroupCode });

        // 2026-12-23 前：舊範疇以補表頭模式重建，1/4 又長出一列
        Assert.DoesNotContain(Heads("WC1", null), h => h.Date == Mon);
    }

    [Fact]
    public async Task 批次產生只填機台_表頭與時段都帶工作中心()
    {
        var r = await Controller().BatchGenerate(2027, 1, null, null, "M1");

        Assert.True((bool)Prop(r, "success")!);
        Assert.NotEmpty(Heads("WC1", "M1"));
        Assert.NotEmpty(Segs("WC1", "M1"));
        Assert.Empty(Heads(null, "M1"));
        Assert.Empty(Segs(null, "M1"));
    }

    [Fact]
    public async Task 批次產生_查無機台_回錯誤且不產生()
    {
        var r = await Controller().BatchGenerate(2027, 1, null, null, "MX");

        Assert.False((bool)Prop(r, "success")!);
        Assert.Empty(_context.WorkCalendars);
        Assert.Empty(_context.WorkCalendarSegments);
    }

    // ── 既有資料：列出與修補 ─────────────────────────────────

    private void MachineOnly(string mc, DateOnly date, string plant = P1, decimal ot = 2m)
    {
        _context.WorkCalendars.Add(new WorkCalendar { PlantId = plant, MachineCode = mc, Date = date, ShiftGroupCode = "G1", TM_WKS = 9m, TM_WKO = ot });
        _context.WorkCalendarSegments.Add(new WorkCalendarSegment { PlantId = plant, MachineCode = mc, Date = date, Seq = 1, StartMinute = 480, EndMinute = 1020 });
        _context.SaveChanges();
    }

    [Fact]
    public async Task 列出只填機台的列_每廠每台一筆_指出可補的工作中心()
    {
        MachineOnly("M1", Mon); MachineOnly("M1", Tue);
        MachineOnly("M2", Mon);
        MachineOnly("MX", Mon);
        MachineOnly("M3", Mon, P2);

        var p1 = await WorkCalendarGenerator.FindMachineOnlyAsync(_context, P1);
        Assert.Equal(new[] { "M1", "M2", "MX" }, p1.Select(f => f.MachineCode));
        var m1 = p1[0];
        Assert.Equal((2, 2, Mon, Tue, "WC1"), (m1.Headers, m1.Segments, m1.From, m1.To, m1.WorkCenterId));
        Assert.Null(p1[1].WorkCenterId);
        Assert.Equal(new[] { "WC1", "WC2" }, p1[1].MachineWorkCenters);
        Assert.Empty(p1[2].MachineWorkCenters);

        // 每日排程沒有登入廠別：null＝全部廠別，M3 在 P2 屬 WC9
        var all = await WorkCalendarGenerator.FindMachineOnlyAsync(_context, null);
        Assert.Equal("WC9", Assert.Single(all, f => f.PlantId == P2).WorkCenterId);
    }

    [Fact]
    public async Task 修補_補上工作中心並依原本加班重建_同日衝突與無法判定的不動()
    {
        MachineOnly("M1", Mon, ot: 3m);
        MachineOnly("M1", Tue);
        // 1/5 已有完整範疇的同機台日曆：只填機台那一列不動（留給人刪），重複的時段刪掉
        _context.WorkCalendars.Add(new WorkCalendar { PlantId = P1, WorkCenterId = "WC1", MachineCode = "M1", Date = Tue, ShiftGroupCode = "G1", TM_WKO = 0m });
        _context.WorkCalendarSegments.Add(new WorkCalendarSegment { PlantId = P1, WorkCenterId = "WC1", MachineCode = "M1", Date = Tue, Seq = 1, StartMinute = 480, EndMinute = 1020 });
        MachineOnly("M2", Mon);
        MachineOnly("MX", Mon);
        _context.SaveChanges();
        _context.ChangeTracker.Clear();

        var r = await new WorkCalendarGenerator(_context).RepairMachineOnlyAsync(P1);

        Assert.Equal(new MachineScopeRepairResult(HeadersMoved: 1, SegmentsMoved: 1, SegmentsDropped: 1, HeadersConflict: 1, Unresolved: 2), r);
        Assert.Equal(new[] { Mon, Tue }, Heads("WC1", "M1").Select(h => h.Date));
        Assert.Equal(new[] { Tue }, Heads(null, "M1").Select(h => h.Date));
        Assert.Empty(Segs(null, "M1"));
        Assert.Single(Heads(null, "M2"));
        Assert.Single(Heads(null, "MX"));

        // 重建後 1/4 的時段含這一列自己的 3 小時加班；整月都重建成完整範疇
        var segs = Segs("WC1", "M1");
        Assert.Equal(9 * 60 + 3 * 60, segs.Where(s => s.Date == Mon).Sum(s => s.EndMinute - s.StartMinute));
        Assert.Equal(9 * 60, segs.Where(s => s.Date == Tue).Sum(s => s.EndMinute - s.StartMinute));   // 完整範疇那一列 TM_WKO=0
        Assert.Contains(segs, s => s.Date == new DateOnly(2027, 1, 29));
    }

    [Fact]
    public async Task 修補_不碰別廠()
    {
        MachineOnly("M3", Mon, P2);

        var r = await new WorkCalendarGenerator(_context).RepairMachineOnlyAsync(P1);

        Assert.Equal(0, r.HeadersMoved);
        Assert.Single(await WorkCalendarGenerator.FindMachineOnlyAsync(_context, P2));
    }

    [Fact]
    public async Task 畫面修補端點_回報筆數()
    {
        MachineOnly("M1", Mon);
        _context.ChangeTracker.Clear();

        var r = await Controller().RepairMachineScope();

        Assert.True((bool)Prop(r, "success")!);
        Assert.Equal(1, (int)Prop(r, "HeadersMoved")!);
        Assert.Empty(await WorkCalendarGenerator.FindMachineOnlyAsync(_context, P1));
    }

    // ── 資料稽核 ─────────────────────────────────────────────

    [Fact]
    public async Task 稽核_每台一筆_可補與須人工分開_不擋關帳()
    {
        MachineOnly("M1", Mon); MachineOnly("M1", Tue);
        MachineOnly("M2", Mon);

        var svc = new DataAuditService(_context, TodayClock());
        var found = await svc.AuditWorkCalendarMachineScopeAsync(P1);

        Assert.Equal(new[] { "M1", "M2" }, found.Select(f => f.DocId));
        Assert.Equal(AuditMessages.WorkCalendarMachineNoWcFixable, found[0].MessageKey);
        Assert.Equal(4m, found[0].DifferenceAmount);   // 表頭 2＋時段 2
        Assert.Equal("WC1", found[0].MessageArgs[5]);
        Assert.Equal(AuditMessages.WorkCalendarMachineNoWcManual, found[1].MessageKey);
        Assert.Equal("WC1, WC2", found[1].MessageArgs[5]);

        var all = await svc.RunAllAsync(P1);
        Assert.Contains(all.Failures, f => f.AuditType == "WORK_CALENDAR_MACHINE_NO_WC");
        Assert.DoesNotContain(all.BlockingFailures, f => f.AuditType == "WORK_CALENDAR_MACHINE_NO_WC");
    }

    [Fact]
    public async Task 稽核_完整範疇與工作中心層不列()
    {
        _context.WorkCalendars.Add(new WorkCalendar { PlantId = P1, WorkCenterId = "WC1", MachineCode = "M1", Date = Mon });
        _context.WorkCalendars.Add(new WorkCalendar { PlantId = P1, WorkCenterId = "WC1", Date = Mon });
        _context.WorkCalendars.Add(new WorkCalendar { PlantId = P1, Date = Mon });
        _context.SaveChanges();

        Assert.Empty(await new DataAuditService(_context, TodayClock()).AuditWorkCalendarMachineScopeAsync(P1));
    }
}
