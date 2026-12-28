using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 交期試算第 2 步（delivery-whatif-b3.md D2–D4、§6）：槓桿界限、代價完整、一致性、預算、委外輸入、範圍。
///
/// <para>情境：2026-06-15（週一）08:00；全廠平日 08–12、13–17（班別 08:00–17:00、午休 12–13，每天 8 小時），
/// 工作日曆原本沒有加班、班制加班上限 3 小時，週末不上班。時段一律由 <see cref="WorkCalendarSegmentBuilder"/> 產生，
/// 與正式的工作日曆展開同一份程式碼——一致性測試要靠它證明「加班槓桿＝把 TM_WKO 加大」。</para>
/// </summary>
public class DeliveryWhatIfPlannerTests
{
    private const string PlantId = SchedulingEngineGoldenTests.PlantId;
    private static readonly DateTime Today = SchedulingEngineGoldenTests.Today;
    private static readonly DateOnly Mon = DateOnly.FromDateTime(Today);
    private static DateTime At(int day, int hour) => Today.Date.AddDays(day).AddHours(hour);   // day 0＝週一

    private static readonly Shift DayShift = new()
    {
        ShiftCode = "D", ShiftName = "D", StartTime = new TimeOnly(8, 0), EndTime = new TimeOnly(17, 0),
        BreakStart = new TimeOnly(12, 0), BreakEnd = new TimeOnly(13, 0),
    };
    private const int OvertimeCap = 180;

    private static List<WorkCalendarSegmentBuilder.Segment> Day(int overtimeMinutes) =>
        WorkCalendarSegmentBuilder.BuildDay(new[] { DayShift }, Array.Empty<WorkCalendarSegmentBuilder.Segment>(), out _, overtimeMinutes);

    // ── 情境 ────────────────────────────────────────────────────────────────

    private sealed record BatchSpec(string Id, int Priority, DateTime PlannedEnd, string Wc, decimal Hours,
                                    string? LockedTo = null, decimal? Op20Hours = null);

    private static void Seed(ApplicationDbContext db, IEnumerable<BatchSpec> batches)
    {
        void Wc(string code) => db.WorkCenters.Add(new WorkCenter { WorkCenterCode = code, WorkCenterName = code, PlantId = PlantId });
        void M(string wc, string code) => db.WorkCenterMachines.Add(new WorkCenterMachine { WorkCenterCode = wc, MachineCode = code, MachineStatus = MachineStatus.Available });
        Wc("WA"); M("WA", "A1"); M("WA", "A2");
        Wc("WB"); M("WB", "B1");
        Wc("WO");

        for (int i = -1; i <= ScheduleFreshness.WindowDays + 5; i++)
        {
            var date = Mon.AddDays(i);
            if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
            int seq = 0;
            foreach (var seg in Day(0))
                db.Add(new WorkCalendarSegment { PlantId = PlantId, Date = date, Seq = ++seq, StartMinute = seg.Start, EndMinute = seg.End });
        }

        foreach (var b in batches)
        {
            var woId = b.Id + "-W0";
            db.ProductionBatches.Add(new ProductionBatch
            {
                BatchId = b.Id, MrpRunId = "MRP", ProductCode = "P", Quantity = 1,
                Priority = b.Priority, PlannedEndDate = b.PlannedEnd, PlantId = PlantId,
            });
            db.WorkOrders.Add(new WorkOrder
            {
                WorkOrderId = woId, ProductionBatchId = b.Id, ProductCode = "P" + b.Id, RoutingId = "R",
                Quantity = 10, Status = WorkOrderStatus.Released, PlantId = PlantId,
                PlannedStartDate = Today, PlannedEndDate = b.PlannedEnd, CreatedAt = Today.AddDays(-1),
            });
            void Op(int seq, string wc, decimal hours)
            {
                db.WorkOrderOperations.Add(new WorkOrderOperation
                {
                    WorkOrderId = woId, OperationSeq = seq, OperationName = "OP" + seq, WorkCenterId = wc,
                    TimeUnit = OperationTimeUnit.Hour, UnitTime = hours / 10, BatchMode = OperationMode.WholeOrder, BatchQty = 1,
                });
                db.Dispatches.Add(new Dispatch
                {
                    DispatchId = $"{woId}-{seq}", WorkOrderId = woId, OperationSeq = seq, Quantity = 10, PlantId = PlantId,
                    Status = DispatchStatus.Pending,
                    MachineCode = seq == 10 ? b.LockedTo : null, IsMachineLocked = seq == 10 && b.LockedTo != null,
                });
            }
            Op(10, b.Wc, b.Hours);
            if (b.Op20Hours is { } h20) Op(20, "WB", h20);
        }
    }

    private static DbContextOptions<ApplicationDbContext> NewDb() =>
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"whatif-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

    private static SchedulingEngine Engine(ApplicationDbContext db)
    {
        var param = new Mock<IPlantParamService>();
        param.Setup(s => s.GetAsync(ProjectZSystemParamKeys.MfgStandbySchedulable, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync("false");
        return new SchedulingEngine(db, param.Object);
    }

    /// <summary>組出試算輸入（第 3 步會由讀取段做；這裡依情境直接給：平日每台機台原本沒有加班、上限 3 小時）。</summary>
    private static async Task<DeliveryWhatIfInput> LoadInputAsync(ApplicationDbContext db)
    {
        var snapshot = await Engine(db).LoadSnapshotAsync(PlantId, Today);
        var plannedEnd = await db.ProductionBatches.IgnoreQueryFilters().AsNoTracking()
            .ToDictionaryAsync(b => b.BatchId, b => b.PlannedEndDate);
        var room = new Dictionary<(string, DateOnly), OvertimeDay>();
        for (var d = snapshot.WindowFrom; d <= snapshot.WindowTo; d = d.AddDays(1))
        {
            if (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;   // 沒有班別＝不列
            foreach (var m in new[] { "A1", "A2", "B1" }) room[(m, d)] = new OvertimeDay(0, OvertimeCap);
        }
        return new DeliveryWhatIfInput(snapshot, plannedEnd, room);
    }

    private static async Task<(ApplicationDbContext Db, DeliveryWhatIfInput Input)> OpenAsync(params BatchSpec[] batches)
    {
        var db = new ApplicationDbContext(NewDb()) { CurrentPlantId = PlantId };
        Seed(db, batches);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        return (db, await LoadInputAsync(db));
    }

    // 插單情境：B1 一台；A（優先 10）、B（優先 20，交期剛好卡在基準完工）、T（優先 100，目標）各 16 小時。
    // 基準：A 週一二、B 週三四（週四 17:00 完工＝交期）、T 週五＋下週一（06-22 17:00）。
    private static readonly BatchSpec[] Queue =
    {
        new("A", 10, At(20, 0), "WB", 16),
        new("B", 20, At(3, 17), "WB", 16),
        new("T", 100, At(10, 0), "WB", 16),
    };

    private static DeliveryWhatIfRequest Req(DateTime due, ScheduleRule rule = ScheduleRule.Priority, DeliveryWhatIfOptions? opt = null) =>
        new("T", due, rule, opt ?? new DeliveryWhatIfOptions());

    // ── 基準與關鍵路徑 ─────────────────────────────────────────────────────

    [Fact]
    public async Task 基準_完工與關鍵路徑_瓶頸是排隊最久的那張()
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;

        var r = DeliveryWhatIfPlanner.Analyze(input, Req(At(4, 17)));

        Assert.Equal(At(7, 17), r.Baseline.Completion);
        var step = Assert.Single(r.Baseline.CriticalPath);
        Assert.Equal(("T-W0-10", "B1"), (step.DispatchId, step.Resource));
        Assert.Equal(Today, step.Ready);
        Assert.Equal(At(4, 8), step.Start);                  // 排在 A、B 後面：等了 4 天
        Assert.Equal(step, r.Baseline.Bottlenecks[0]);
        Assert.False(r.BaselineMeetsDue);
    }

    [Fact]
    public async Task 基準已趕上_回答趕得上_不產生方案()
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;

        var r = DeliveryWhatIfPlanner.Analyze(input, Req(At(7, 17)));

        Assert.True(r.BaselineMeetsDue);
        Assert.Empty(r.Plans);
        Assert.Equal(1, r.Evaluations);
    }

    // ── 方案與代價（D3、D4）───────────────────────────────────────────────

    [Fact]
    public async Task 仍趕不上的加班方案_也不列完工之後的加班()
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;

        var r = DeliveryWhatIfPlanner.Analyze(input, Req(At(2, 17), opt: new DeliveryWhatIfOptions(AllowPriority: false, AllowUnlock: false)));

        var ot = Assert.Single(r.Plans, p => p.Kind == WhatIfPlanKind.OvertimeOnly);
        Assert.False(ot.MeetsDue);
        var done = ot.Outcome.Completion!.Value;
        Assert.NotEmpty(ot.Levers.Overtime!);
        // 加班接在 17:00 之後：開始時刻不早於完工的那幾天幫不上忙，套用清單不該列
        Assert.All(ot.Levers.Overtime!, g => Assert.True(g.Date.ToDateTime(new TimeOnly(17, 0)) < done, $"{g.Date:MM-dd} 的加班在完工 {done:MM-dd HH:mm} 之後"));
    }

    [Fact]
    public async Task 只用加班與只用優先序兩個方案_各自達標_代價列出加班明細與被延後的批()
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;

        var r = DeliveryWhatIfPlanner.Analyze(input, Req(At(4, 17)));

        Assert.Equal(new[] { WhatIfPlanKind.OvertimeOnly, WhatIfPlanKind.PriorityOnly }, r.Plans.Select(p => p.Kind));
        Assert.All(r.Plans, p => Assert.True(p.MeetsDue));
        Assert.True(r.Exhaustive);

        // 加班：B1 每天 2 小時（1 小時不夠：週五做不完）；拿掉任何最早的一天也不夠
        var ot = r.Plans[0];
        // 週五 17:00 完工：週五的加班（17:00 起）在完工之後、幫不上忙，修剪掉（2026-12-24 起；原本只剪完工日之後的）
        Assert.Equal(Enumerable.Range(0, 4).Select(i => new OvertimeGrant("B1", Mon.AddDays(i), 120)), ot.Levers.Overtime!);
        Assert.Equal(480, ot.OvertimeTotalMinutes);
        Assert.Equal(At(4, 17), ot.Outcome.Completion);
        Assert.Empty(ot.Affected);                            // 加班只會讓 A、B 提早

        // 優先序：100 → 19（越過 B 一級就夠，不必越過 A）；B 被擠到下週一、從準時變延誤
        var pr = r.Plans[1];
        Assert.Equal((100, 19), (pr.PriorityFrom!.Value, pr.Levers.Priority!.Value));
        Assert.Equal(At(3, 17), pr.Outcome.Completion);
        var b = Assert.Single(pr.Affected);
        Assert.Equal(("B", At(3, 17), At(7, 17), true), (b.BatchId, b.BaselineEnd!.Value, b.PlanEnd!.Value, b.BecameLate));
        Assert.Equal(TimeSpan.FromDays(4), b.Delay);
        Assert.True(pr.MakesOthersLate);
        Assert.False(ot.MakesOthersLate);
    }

    [Fact]
    public async Task 代價完整_與基準相比延後的每一批都列出_自行比對每批完工()
    {
        // 多兩批在 B1 上排隊，越過時全部被延後；交期寬的不標延誤、交期緊的標
        var batches = Queue.Append(new BatchSpec("C", 30, At(30, 0), "WB", 8))
                           .Append(new BatchSpec("D", 40, At(7, 12), "WB", 4)).ToArray();   // 交期＝基準完工
        var (db, input) = await OpenAsync(batches);
        await using var _ = db;

        var r = DeliveryWhatIfPlanner.Analyze(input, Req(At(2, 17), opt: new DeliveryWhatIfOptions(AllowOvertime: false)));
        var pr = Assert.Single(r.Plans);
        Assert.Equal(WhatIfPlanKind.PriorityOnly, pr.Kind);

        // 不靠規劃器自己的比較：直接各規劃一次，逐批比完工
        static Dictionary<string, DateTime> Ends(ScheduleSnapshot s) =>
            SchedulingEngine.Plan(s, ScheduleRule.Priority).Dispatches
                .GroupBy(kv => kv.Key.Split("-W0-")[0])
                .ToDictionary(g => g.Key, g => g.Max(kv => kv.Value.ScheduledEnd!.Value));
        var before = Ends(input.Snapshot);
        var after  = Ends(DeliveryWhatIfPlanner.ApplyLevers(input, "T", pr.Levers));
        var expected = before.Keys.Where(k => k != "T" && after[k] > before[k]).Order().ToList();

        Assert.Equal(new[] { "A", "B", "C", "D" }, expected);   // 情境確實擠到四批
        Assert.Equal(expected, pr.Affected.Select(a => a.BatchId).Order());
        Assert.Equal(new[] { "B", "D" }, pr.Affected.Where(a => a.BecameLate).Select(a => a.BatchId).Order());
        Assert.All(pr.Affected, a => Assert.Equal(after[a.BatchId] - before[a.BatchId], a.Delay));
    }

    [Fact]
    public async Task 解除鎖定就趕得上_只回這一個方案_且只解除目標批自己的()
    {
        // X 佔 A1 週一二；目標 T2 鎖在 A1 → 週三；A2 閒著。另一批 Y 也鎖在 A1，不得被解除。
        var (db, input) = await OpenAsync(
            new BatchSpec("X", 10, At(20, 0), "WA", 16),
            new BatchSpec("T", 50, At(20, 0), "WA", 8, LockedTo: "A1"),
            new BatchSpec("Y", 60, At(20, 0), "WA", 8, LockedTo: "A1"));
        await using var _ = db;

        var r = DeliveryWhatIfPlanner.Analyze(input, Req(At(1, 17)));

        var p = Assert.Single(r.Plans);
        Assert.Equal(WhatIfPlanKind.UnlockOnly, p.Kind);
        Assert.Equal(new[] { "T-W0-10" }, p.UnlockedDispatchIds);
        Assert.Equal("A2", p.UnlockedTo!["T-W0-10"]);   // 套用清單：改派到 A2
        Assert.Equal(At(0, 17), p.Outcome.Completion);

        var applied = DeliveryWhatIfPlanner.ApplyLevers(input, "T", p.Levers);
        Dispatch D(ScheduleSnapshot s, string id) => s.WorkOrders.SelectMany(w => w.Operations).SelectMany(o => o.Dispatches).Single(d => d.DispatchId == id);
        Assert.False(D(applied, "T-W0-10").IsMachineLocked);
        Assert.True(D(applied, "Y-W0-10").IsMachineLocked);
        Assert.True(D(input.Snapshot, "T-W0-10").IsMachineLocked);   // 原快照不變
    }

    [Fact]
    public async Task 怎樣都趕不上_方案都標未達標_最接近的日期取所有結果中最早者()
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;

        var r = DeliveryWhatIfPlanner.Analyze(input, Req(At(0, 12)));

        Assert.False(r.BaselineMeetsDue);
        Assert.NotEmpty(r.Plans);
        Assert.All(r.Plans, p => Assert.False(p.MeetsDue));
        Assert.Equal(r.Plans.Min(p => p.Outcome.Completion), r.BestCompletion);
        Assert.True(r.BestCompletion < r.Baseline.Completion);
    }

    // ── 槓桿界限（§6）────────────────────────────────────────────────────

    [Fact]
    public async Task 加班槓桿等於把工作日曆加班加大後重建的時段()
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;

        var s = DeliveryWhatIfPlanner.ApplyLevers(input, "T", new WhatIfLevers(Overtime: new[] { new OvertimeGrant("B1", Mon, 150) }));

        Assert.Equal(Day(150), s.Calendar.GetSegments("B1", "WB", Mon));
        Assert.Equal(Day(0), s.Calendar.GetSegments("A1", "WA", Mon));          // 只影響那一台
        Assert.Equal(Day(0), s.Calendar.GetSegments("B1", "WB", Mon.AddDays(1))); // 只影響那一天
        Assert.Equal(Day(0), input.Snapshot.Calendar.GetSegments("B1", "WB", Mon)); // 原快照不變
    }

    [Fact]
    public async Task 假日不加班_超過班制上限被拒_搜尋產生的加班都在界限內()
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;
        var sat = Mon.AddDays(5);

        var holiday = Assert.Throws<DeliveryWhatIfInputException>(() =>
            DeliveryWhatIfPlanner.ApplyLevers(input, "T", new WhatIfLevers(Overtime: new[] { new OvertimeGrant("B1", sat, 60) })));
        Assert.Equal(DeliveryWhatIfInputException.OvertimeNoShift, holiday.Code);
        var over = Assert.Throws<DeliveryWhatIfInputException>(() =>
            DeliveryWhatIfPlanner.ApplyLevers(input, "T", new WhatIfLevers(Overtime: new[] { new OvertimeGrant("B1", Mon, OvertimeCap + 1) })));
        Assert.Equal(DeliveryWhatIfInputException.OvertimeOverCap, over.Code);

        // 交期逼到要加滿；再加使用者上限 2 小時
        foreach (var (due, userCap) in new[] { (At(4, 12), int.MaxValue), (At(4, 17), 120), (At(0, 12), int.MaxValue) })
        {
            var r = DeliveryWhatIfPlanner.Analyze(input, Req(due, opt: new DeliveryWhatIfOptions(AllowPriority: false, MaxOvertimeMinutesPerDay: userCap)));
            var grants = r.Plans.SelectMany(p => p.Levers.Overtime ?? Array.Empty<OvertimeGrant>()).ToList();
            Assert.NotEmpty(grants);
            Assert.All(grants, g =>
            {
                Assert.True(input.OvertimeRoom.ContainsKey((g.Resource, g.Date)), $"{g.Date} 沒有班別");
                Assert.InRange(g.Minutes, 1, Math.Min(OvertimeCap, userCap));
            });
        }
    }

    [Fact]
    public async Task 試算者上限是在原有加班之上再加_實體上限扣掉原有加班()
    {
        // 2026-12-24 裁決：日曆原本已有加班（批次展開預設就填班制加班），試算者上限是「再加」的分鐘數。
        // 原有 60 分、實體上限 180 分 → 實體還能加 120；試算者上限 120 → 每天最多再加 120（舊口徑會只剩 60）。
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;
        input = input with
        {
            OvertimeRoom = input.OvertimeRoom.ToDictionary(kv => kv.Key, _ => new OvertimeDay(60, OvertimeCap)),
        };

        var r = DeliveryWhatIfPlanner.Analyze(input, Req(At(4, 12), opt: new DeliveryWhatIfOptions(AllowPriority: false, MaxOvertimeMinutesPerDay: 120)));
        var grants = r.Plans.SelectMany(p => p.Levers.Overtime ?? Array.Empty<OvertimeGrant>()).ToList();
        Assert.NotEmpty(grants);
        Assert.All(grants, g => Assert.InRange(g.Minutes, 1, 120));
        Assert.Contains(grants, g => g.Minutes > 60);

        // 試算者上限大於實體剩餘空間時，以實體為準：原有 150、實體 180 → 只剩 30
        input = input with
        {
            OvertimeRoom = input.OvertimeRoom.ToDictionary(kv => kv.Key, _ => new OvertimeDay(150, OvertimeCap)),
        };
        r = DeliveryWhatIfPlanner.Analyze(input, Req(At(4, 12), opt: new DeliveryWhatIfOptions(AllowPriority: false, MaxOvertimeMinutesPerDay: 120)));
        Assert.All(r.Plans.SelectMany(p => p.Levers.Overtime ?? Array.Empty<OvertimeGrant>()),
            g => Assert.InRange(g.Minutes, 1, 30));
    }

    [Fact]
    public async Task 優先序不低於1_不越過受保護的批()
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;

        var e = Assert.Throws<DeliveryWhatIfInputException>(() =>
            DeliveryWhatIfPlanner.ApplyLevers(input, "T", new WhatIfLevers(Priority: 0)));
        Assert.Equal(DeliveryWhatIfInputException.PriorityBelowOne, e.Code);

        // 交期逼到要越過 A（優先 10）；保護 ≤10 的批 → 候選只有 19 與 11，兩者都排在 A 後面、結果相同，
        // 取幅度小的 19（不多擠別批），未達標
        var r = DeliveryWhatIfPlanner.Analyze(input, Req(At(1, 17), opt: new DeliveryWhatIfOptions(AllowOvertime: false, ProtectPriorityUpTo: 10)));
        var p = Assert.Single(r.Plans);
        Assert.Equal(19, p.Levers.Priority);
        Assert.Equal(3, r.Evaluations);                         // 基準＋19＋11：11 也試過，沒有越過 A
        Assert.False(p.MeetsDue);
        Assert.Equal(At(3, 17), p.Outcome.Completion);

        var unprotected = DeliveryWhatIfPlanner.Analyze(input, Req(At(1, 17), opt: new DeliveryWhatIfOptions(AllowOvertime: false)));
        Assert.Equal(9, Assert.Single(unprotected.Plans).Levers.Priority);
        Assert.True(unprotected.Plans[0].MeetsDue);
    }

    [Fact]
    public async Task 優先序級數多時_以對數次數找到達標的最小幅度_與逐級暴力結果相同()
    {
        // 20 批各 4 小時排在 B1（優先 10、20…200），目標 4 小時、優先 1000：要越過大約 15 批
        var batches = Enumerable.Range(1, 20).Select(i => new BatchSpec($"P{i:00}", i * 10, At(30, 0), "WB", 4))
            .Append(new BatchSpec("T", 1000, At(30, 0), "WB", 4)).ToArray();
        var (db, input) = await OpenAsync(batches);
        await using var _ = db;
        var due = At(2, 17);

        var r = DeliveryWhatIfPlanner.Analyze(input, Req(due, opt: new DeliveryWhatIfOptions(AllowOvertime: false)));

        // 暴力：每個候選值各規劃一次，取達標者中幅度最小（數值最大）的
        DateTime EndAt(int priority) => SchedulingEngine.Plan(
                DeliveryWhatIfPlanner.ApplyLevers(input, "T", new WhatIfLevers(Priority: priority)), ScheduleRule.Priority)
            .Dispatches["T-W0-10"].ScheduledEnd!.Value;
        var expected = Enumerable.Range(1, 20).Select(i => i * 10 - 1).Where(p => EndAt(p) <= due).Max();

        var p = Assert.Single(r.Plans);
        Assert.Equal(expected, p.Levers.Priority);
        Assert.True(p.MeetsDue);
        Assert.InRange(r.Evaluations, 2, 1 + 2 * (int)Math.Ceiling(Math.Log2(20)));   // 逐級要 15 次以上
    }

    [Theory]
    [InlineData(ScheduleRule.EDD)]
    [InlineData(ScheduleRule.FIFO)]
    public async Task 排序規則不是優先序時_不提供優先序槓桿(ScheduleRule rule)
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;

        var r = DeliveryWhatIfPlanner.Analyze(input, Req(At(0, 12), rule));

        Assert.Equal(PriorityLeverState.RuleNotPriority, r.PriorityLever);
        Assert.All(r.Plans, p => Assert.Null(p.Levers.Priority));
    }

    // ── 委外輸入（§6、§9 #2）──────────────────────────────────────────────

    [Fact]
    public async Task 委外天數與工序不合法被拒()
    {
        var (db, input) = await OpenAsync(Queue.Select(b => b.Id == "B" ? b with { Op20Hours = 4 } : b).ToArray());
        await using var _ = db;
        // 讓 T 的一道工序已開工：不可再改委外
        var started = input with
        {
            // 解除鎖定會複製目標批的工單（T 本來就沒鎖）：改複本的狀態，不動原快照
            Snapshot = DeliveryWhatIfPlanner.ApplyLevers(input, "T", new WhatIfLevers(Unlock: true)),
        };
        started.Snapshot.WorkOrders.Single(w => w.WorkOrderId == "T-W0").Operations.Single().Dispatches.Single().Status = DispatchStatus.InProgress;

        string Code(DeliveryWhatIfInput i, OutsourceTrial t) => Assert.Throws<DeliveryWhatIfInputException>(() =>
            DeliveryWhatIfPlanner.Analyze(i, Req(At(4, 17), opt: new DeliveryWhatIfOptions(OutsourceTrials: new[] { t })))).Code;

        Assert.Equal(DeliveryWhatIfInputException.OutsourceDays, Code(input, new("T-W0", 10, 0)));
        Assert.Equal(DeliveryWhatIfInputException.OutsourceDays, Code(input, new("T-W0", 10, -2)));
        Assert.Equal(DeliveryWhatIfInputException.OutsourceNotInBatch, Code(input, new("B-W0", 20, 3)));   // 別批的工序
        Assert.Equal(DeliveryWhatIfInputException.OutsourceNotInBatch, Code(input, new("T-W0", 99, 3)));
        Assert.Equal(DeliveryWhatIfInputException.OutsourceNotPending, Code(started, new("T-W0", 10, 3)));
    }

    [Fact]
    public async Task 委外方案標示可行性未經確認_沒指定委外時不參與_途程主檔不變()
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;
        var only = new DeliveryWhatIfOptions(AllowOvertime: false, AllowPriority: false,
                                             OutsourceTrials: new[] { new OutsourceTrial("T-W0", 10, 3) });

        var r = DeliveryWhatIfPlanner.Analyze(input, Req(At(4, 17), opt: only));

        var p = Assert.Single(r.Plans);
        Assert.Equal(WhatIfPlanKind.Combined, p.Kind);
        Assert.True(p.HasUnverifiedOutsource);
        Assert.True(p.MeetsDue);
        Assert.Equal(At(3, 0), p.Outcome.Completion);    // 週一二三三個工作日 → 週四 00:00
        Assert.Null(p.Outcome.CriticalPath.Single().Resource);
        Assert.False(input.Snapshot.WorkOrders.Single(w => w.WorkOrderId == "T-W0").Operations.Single().IsOutsource);

        var none = DeliveryWhatIfPlanner.Analyze(input, Req(At(4, 17)));
        Assert.All(none.Plans, x => Assert.False(x.HasUnverifiedOutsource));
    }

    [Fact]
    public async Task 關鍵路徑上有完工時刻已過的凍結派工_試算照常完成_不在過去的日子加班()
    {
        // T 第 10 序已在 B1 報完量（生產中、未結）：重估不重算，保留兩天前的計畫完工。它仍是瓶頸候選之一——
        // 第 20 序（排隊 4 天）的 B1 加滿仍不夠時，搜尋會走到它（修正前在這裡以負的天數拋例外）
        var (db, input) = await OpenAsync(Queue.Select(b => b.Id == "T" ? b with { Hours = 8, Op20Hours = 8 } : b).ToArray());
        await using var _ = db;
        var snap = DeliveryWhatIfPlanner.ApplyLevers(input, "T", new WhatIfLevers(Unlock: true));   // 複本
        var d10 = snap.WorkOrders.Single(w => w.WorkOrderId == "T-W0").Operations.Single(o => o.OperationSeq == 10).Dispatches.Single();
        (d10.Status, d10.MachineCode, d10.QtyDone, d10.ScheduledStart, d10.ScheduledEnd) =
            (DispatchStatus.InProgress, "B1", d10.Quantity, Today.AddDays(-4), Today.AddDays(-2));
        var stale = input with { Snapshot = snap };

        var r = DeliveryWhatIfPlanner.Analyze(stale, Req(At(0, 12)));

        Assert.True(r.Baseline.Bottlenecks.Single(b => b.DispatchId == "T-W0-10").End < Today);
        Assert.NotEmpty(r.Plans);
        Assert.All(r.Plans.SelectMany(p => p.Levers.Overtime ?? Array.Empty<OvertimeGrant>()), g => Assert.True(g.Date >= Mon));
    }

    // ── 範圍、預算、可重現 ───────────────────────────────────────────────

    [Fact]
    public async Task 只接受已存在的生產批()
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;

        var e = Assert.Throws<DeliveryWhatIfInputException>(() =>
            DeliveryWhatIfPlanner.Analyze(input, new DeliveryWhatIfRequest("NOPE", At(4, 17), ScheduleRule.Priority, new())));
        Assert.Equal(DeliveryWhatIfInputException.BatchNotFound, e.Code);
    }

    [Fact]
    public async Task 預算用完_回傳目前最好的結果並標未窮舉()
    {
        var (db, input) = await OpenAsync(Queue);
        await using var _ = db;

        var full = DeliveryWhatIfPlanner.Analyze(input, Req(At(4, 17)));
        Assert.True(full.Exhaustive);
        Assert.True(full.Evaluations > 3);

        var byCount = DeliveryWhatIfPlanner.Analyze(input, Req(At(4, 17), opt: new DeliveryWhatIfOptions(MaxEvaluations: 3)));
        Assert.False(byCount.Exhaustive);
        Assert.Equal(3, byCount.Evaluations);
        Assert.All(byCount.Plans, p => Assert.True(p.Outcome.Completion < byCount.Baseline.Completion));

        // 時間預算：注入的時鐘一開始就超過 → 只有基準
        var byTime = DeliveryWhatIfPlanner.Analyze(input, Req(At(4, 17), opt: new DeliveryWhatIfOptions(MaxDuration: TimeSpan.FromSeconds(30))),
                                                   elapsed: () => TimeSpan.FromMinutes(1));
        Assert.False(byTime.Exhaustive);
        Assert.Equal(1, byTime.Evaluations);
        Assert.Empty(byTime.Plans);
        Assert.Equal(full.Baseline.Completion, byTime.Baseline.Completion);
    }

    [Fact]
    public async Task 同一份輸入兩次結果相同_快照沒有被改動()
    {
        var (db, input) = await OpenAsync(Queue.Append(new BatchSpec("C", 30, At(30, 0), "WA", 12, Op20Hours: 6)).ToArray());
        await using var _ = db;
        static string Fp(ScheduleSnapshot s) => string.Join("\n",
            s.WorkOrders.SelectMany(w => w.Operations.Select(o => $"{w.WorkOrderId}|{o.OperationSeq}|{o.IsOutsource}|{o.BatchQty}"))
             .Concat(s.WorkOrders.SelectMany(w => w.Operations).SelectMany(o => o.Dispatches)
                .Select(d => $"{d.DispatchId}|{d.Status}|{d.MachineCode}|{d.IsMachineLocked}|{d.ScheduledStart:O}"))
             .Concat(s.BatchPriority.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"))
             .Append(string.Join(",", s.Calendar.GetSegments("B1", "WB", Mon))));
        var before = Fp(input.Snapshot);
        var opt = new DeliveryWhatIfOptions(OutsourceTrials: new[] { new OutsourceTrial("T-W0", 10, 2) });

        var a = JsonSerializer.Serialize(DeliveryWhatIfPlanner.Analyze(input, Req(At(0, 12), opt: opt)));
        var b = JsonSerializer.Serialize(DeliveryWhatIfPlanner.Analyze(input, Req(At(0, 12), opt: opt)));

        Assert.Equal(a, b);
        Assert.Equal(before, Fp(input.Snapshot));
    }

    // ── 一致性（§6：不能省）─────────────────────────────────────────────

    /// <summary>
    /// 取方案，把槓桿<b>照人會做的方式</b>寫進資料庫——優先序改生產批、解除鎖定改派工、
    /// 加班寫機台層工作日曆時段（以 <see cref="WorkCalendarSegmentBuilder"/> 依「原加班＋方案加班」重建，
    /// 與工作日曆畫面改 TM_WKO 後重建時段同一份程式碼）——再跑正式排程（讀取、規劃、寫回），
    /// 目標批的完工必須等於方案預估，每一批的完工也要等於方案的規劃。
    /// </summary>
    [Theory]
    [InlineData(WhatIfPlanKind.OvertimeOnly)]
    [InlineData(WhatIfPlanKind.PriorityOnly)]
    [InlineData(WhatIfPlanKind.UnlockOnly)]
    public async Task 一致性_方案槓桿實際寫進資料庫跑正式排程_完工與方案相同(WhatIfPlanKind kind)
    {
        var batches = kind == WhatIfPlanKind.UnlockOnly
            ? new[] { new BatchSpec("X", 10, At(20, 0), "WA", 16), new BatchSpec("T", 50, At(20, 0), "WA", 8, LockedTo: "A1") }
            : Queue.Append(new BatchSpec("C", 30, At(30, 0), "WA", 12, Op20Hours: 6)).ToArray();
        var due = kind == WhatIfPlanKind.UnlockOnly ? At(1, 17) : At(4, 17);
        var (db, input) = await OpenAsync(batches);
        await using var _ = db;

        var plan = DeliveryWhatIfPlanner.Analyze(input, Req(due)).Plans.Single(p => p.Kind == kind);
        var otherEnds = SchedulingEngine.Plan(DeliveryWhatIfPlanner.ApplyLevers(input, "T", plan.Levers), ScheduleRule.Priority)
            .Dispatches.GroupBy(kv => kv.Key.Split("-W0-")[0]).ToDictionary(g => g.Key, g => g.Max(kv => kv.Value.ScheduledEnd));

        // 照方案改資料
        if (plan.Levers.Priority is { } p)
            (await db.ProductionBatches.IgnoreQueryFilters().SingleAsync(b => b.BatchId == "T")).Priority = p;
        // 解除鎖定：系統沒有解鎖的畫面，照套用清單改派到方案用的機台（換機會鎖在新機台）
        foreach (var id in plan.UnlockedDispatchIds)
        {
            var d = await db.Dispatches.IgnoreQueryFilters().SingleAsync(x => x.DispatchId == id);
            d.MachineCode = plan.UnlockedTo![id];
            d.IsMachineLocked = true;
        }
        foreach (var g in plan.Levers.Overtime ?? Array.Empty<OvertimeGrant>())
        {
            var wc = (await db.WorkCenterMachines.IgnoreQueryFilters().SingleAsync(m => m.MachineCode == g.Resource)).WorkCenterCode;
            var current = input.OvertimeRoom[(g.Resource, g.Date)].CurrentMinutes;
            int seq = 0;
            foreach (var seg in Day(current + g.Minutes))
                db.Add(new WorkCalendarSegment { PlantId = PlantId, MachineCode = g.Resource, WorkCenterId = wc,
                                                 Date = g.Date, Seq = ++seq, StartMinute = seg.Start, EndMinute = seg.End });
        }
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var run = await Engine(db).RunAsync(PlantId, ScheduleRule.Priority, Today, runBy: "whatif-consistency");
        db.ChangeTracker.Clear();
        Assert.False(run.Busy);

        var actual = (await db.Dispatches.IgnoreQueryFilters().AsNoTracking().ToListAsync())
            .GroupBy(d => d.DispatchId.Split("-W0-")[0]).ToDictionary(g => g.Key, g => g.Max(d => d.ScheduledEnd));
        Assert.Equal(plan.Outcome.Completion, actual["T"]);
        Assert.Equal(otherEnds.OrderBy(kv => kv.Key), actual.OrderBy(kv => kv.Key));
    }

    // ── 甘特預覽的範圍（DeliveryWhatIfGantt.Build）────────────────────────

    [Fact]
    public async Task 甘特範圍_只取目標批與加班的機台_無關機台不畫_委外工序另畫()
    {
        // T：WA 4 小時＋WB 4 小時（WB 那道試算委外）；Y 鎖在 A2；X 只在 B1。
        // 方案：委外 T 的 WB 工序、A2 週一加班 1 小時——A2 目標批沒用到，只因為有加班才納入。
        var (db, input) = await OpenAsync(
            new BatchSpec("X", 10, At(20, 0), "WB", 8),
            new BatchSpec("Y", 20, At(20, 0), "WA", 8, LockedTo: "A2"),
            new BatchSpec("T", 100, At(10, 0), "WA", 4, Op20Hours: 4));
        await using var _ = db;
        var overtime = new[] { new OvertimeGrant("A2", Mon, 60) };
        var levers = new WhatIfLevers(Overtime: overtime, Outsource: new[] { new OutsourceTrial("T-W0", 20, 2) });

        var replay = DeliveryWhatIfPlanner.Replay(input, "T", ScheduleRule.Priority, null, levers);
        var bars = DeliveryWhatIfGantt.Build(input, replay.Snapshot, replay.Plan, "T", new HashSet<string>(), overtime);

        Assert.DoesNotContain(bars, b => b.BatchId == "X");                     // B1 只有別批：不畫
        Assert.DoesNotContain(bars, b => b.Resource == "B1");
        Assert.Contains(bars, b => b is { BatchId: "Y", Resource: "A2", Category: WhatIfGanttCategory.Other });   // 加班機台上的別批照畫
        Assert.Contains(bars, b => b is { Resource: "A2", Category: WhatIfGanttCategory.Overtime });
        Assert.Contains(bars, b => b is { BatchId: "T", Resource: "A1", OperationSeq: 10, Category: WhatIfGanttCategory.Target });
        var outsourced = Assert.Single(bars, b => b.Resource is null);
        Assert.Equal(("T", 20, WhatIfGanttCategory.Target, "WB"), (outsourced.BatchId!, outsourced.OperationSeq!.Value, outsourced.Category, outsourced.WorkCenter!));
    }
}
