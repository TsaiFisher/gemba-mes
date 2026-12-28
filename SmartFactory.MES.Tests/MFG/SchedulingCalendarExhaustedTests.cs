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
/// 工序鏈走到日曆盡頭（2026-12-23 規則調整，delivery-whatif-b3.md §10「第 1 步留下的兩個問題」）。
///
/// <para>排程只載入 60 天視窗的工作日曆。之前一批的工時或移轉／等候間隔超出視窗，
/// <see cref="WorkingTimeWalker.AddWorkingMinutes"/> 拋 <see cref="ScheduleCalendarException"/>，
/// <b>整次排程</b>失敗、什麼都不寫——一批排不完，全廠其他批也跟著不能重排。
/// 委外工序則相反：湊不滿工作天時靜默回傳「起點＋365 天」，把委外與它的後序排到一年後。</para>
///
/// <para>現在兩者一致：那張派工與<b>同批之後</b>所有可排派工記為排不進（後序不能早於前序完工），
/// 其他批照樣排完；機台佔用不被排不進的那張吃掉。</para>
/// </summary>
public class SchedulingCalendarExhaustedTests
{
    private const string PlantId = SchedulingEngineGoldenTests.PlantId;
    private static readonly DateTime Today = SchedulingEngineGoldenTests.Today;   // 2026-06-15（週一）08:00

    // ── 情境 ────────────────────────────────────────────────────────────────

    private sealed class Scenario
    {
        private readonly ApplicationDbContext _db;
        private int _priority = 1;
        public Scenario(ApplicationDbContext db)
        {
            _db = db;
            db.WorkCenters.Add(new WorkCenter { WorkCenterCode = "WA", WorkCenterName = "WA", PlantId = PlantId });
            db.WorkCenterMachines.Add(new WorkCenterMachine { WorkCenterCode = "WA", MachineCode = "A1", MachineStatus = MachineStatus.Available });
            db.WorkCenters.Add(new WorkCenter { WorkCenterCode = "WO", WorkCenterName = "WO", PlantId = PlantId });
            // 全廠平日 08–12、13–17（每天 8 小時）；視窗 60 天約 43 個工作天、344 小時
            var today = DateOnly.FromDateTime(Today);
            for (int i = -1; i <= ScheduleFreshness.WindowDays + 5; i++)
            {
                var date = today.AddDays(i);
                if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
                Seg(date, 1, 480, 720);
                Seg(date, 2, 780, 1020);
            }
        }

        private void Seg(DateOnly date, int seq, int start, int end) =>
            _db.Add(new WorkCalendarSegment { PlantId = PlantId, Date = date, Seq = seq, StartMinute = start, EndMinute = end });

        /// <summary>一批一張工單，依序加入工序；批的優先序依加入先後（先加先排）。</summary>
        public void Batch(string batchId, params WorkOrderOperation[] ops)
        {
            var woId = batchId + "-W0";
            _db.ProductionBatches.Add(new ProductionBatch
            {
                BatchId = batchId, MrpRunId = "MRP", ProductCode = "P", Quantity = 1,
                Priority = _priority++, PlannedEndDate = Today.AddDays(30), PlantId = PlantId,
            });
            _db.WorkOrders.Add(new WorkOrder
            {
                WorkOrderId = woId, ProductionBatchId = batchId, ProductCode = "P" + batchId, RoutingId = "R",
                Quantity = 10, Status = WorkOrderStatus.Released, PlantId = PlantId,
                PlannedStartDate = Today, PlannedEndDate = Today.AddDays(30), CreatedAt = Today.AddDays(-1),
            });
            foreach (var op in ops)
            {
                op.WorkOrderId = woId;
                op.OperationName = "OP" + op.OperationSeq;
                _db.WorkOrderOperations.Add(op);
                _db.Dispatches.Add(new Dispatch
                {
                    DispatchId = $"{woId}-{op.OperationSeq}", WorkOrderId = woId, OperationSeq = op.OperationSeq,
                    Quantity = 10, PlantId = PlantId, Status = DispatchStatus.Pending, IsOutsource = op.IsOutsource,
                });
            }
        }
    }

    /// <summary>10 件、每件 <paramref name="unitHours"/> 小時的機台工序（整批移轉）。</summary>
    private static WorkOrderOperation Op(int seq, decimal unitHours, decimal moveHours = 0) => new()
    {
        OperationSeq = seq, WorkCenterId = "WA", TimeUnit = OperationTimeUnit.Hour, UnitTime = unitHours,
        MoveTime = moveHours, BatchMode = OperationMode.WholeOrder, BatchQty = 1,
    };

    /// <summary>委外工序：BatchQty 當「工作天數」。</summary>
    private static WorkOrderOperation Outsource(int seq, int days) => new()
    {
        OperationSeq = seq, WorkCenterId = "WO", IsOutsource = true, TimeUnit = OperationTimeUnit.Minute,
        BatchMode = OperationMode.WholeOrder, BatchQty = days,
    };

    private static async Task<(ApplicationDbContext Db, SchedulingEngine Engine)> OpenAsync(Action<Scenario> build, Action<ApplicationDbContext>? tweak = null)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"exhausted-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        var db = new ApplicationDbContext(options) { CurrentPlantId = PlantId };
        build(new Scenario(db));
        tweak?.Invoke(db);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var param = new Mock<IPlantParamService>();
        param.Setup(s => s.GetAsync(ProjectZSystemParamKeys.MfgStandbySchedulable, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync("false");
        return (db, new SchedulingEngine(db, param.Object));
    }

    private static async Task<SchedulePlan> PlanAsync(Action<Scenario> build, ScheduleRunMode mode = ScheduleRunMode.Full,
                                                      Action<ApplicationDbContext>? tweak = null)
    {
        var (db, engine) = await OpenAsync(build, tweak);
        await using var _ = db;
        var snapshot = await engine.LoadSnapshotAsync(PlantId, Today);
        return SchedulingEngine.Plan(snapshot, ScheduleRule.Priority, mode);
    }

    // ── 機台工時超出視窗 ───────────────────────────────────────────────────

    [Fact]
    public async Task 工時超出日曆視窗_該批這張與後序記為排不進_其他批照排且機台沒被吃掉()
    {
        // BIG 先排：10 件 × 40 小時＝400 小時 > 視窗 344 小時。拆分前這裡整次排程拋例外、全廠都不寫入。
        var plan = await PlanAsync(s =>
        {
            s.Batch("BIG", Op(10, 40m), Op(20, 0.1m));
            s.Batch("SMALL", Op(10, 0.05m));   // 30 分鐘
        });

        Assert.Equal(new[] { "BIG-W0-10", "BIG-W0-20" }, plan.Skipped);
        var small = Assert.Single(plan.Scheduled);
        Assert.Equal("SMALL-W0-10", small.DispatchId);
        // 排不進的那張沒有佔用機台：SMALL 從今天第一段產能開工，不是排在 400 小時之後
        Assert.Equal(Today, small.Start);
        Assert.Equal(Today.AddMinutes(30), small.End);
        Assert.Equal(DispatchStatus.Pending, plan.Dispatches["BIG-W0-10"].Status);
        Assert.Null(plan.Dispatches["BIG-W0-20"].ScheduledStart);
    }

    [Fact]
    public async Task 前序已排進_後序工時才超出視窗_前序保留只有後序排不進()
    {
        var plan = await PlanAsync(s => s.Batch("TAIL", Op(10, 0.1m), Op(20, 40m), Op(30, 0.1m)));

        var head = Assert.Single(plan.Scheduled);
        Assert.Equal("TAIL-W0-10", head.DispatchId);
        Assert.Equal(new[] { "TAIL-W0-20", "TAIL-W0-30" }, plan.Skipped);
    }

    // ── 移轉／等候間隔超出視窗 ───────────────────────────────────────────────

    [Fact]
    public async Task 移轉間隔走到日曆盡頭_本序照排_下一序起排不進()
    {
        // OP10 本身 1 小時；之後移轉 400 小時（工作時間）——下一序在視窗內沒有成立的開工時刻
        var plan = await PlanAsync(s =>
        {
            s.Batch("GAP", Op(10, 0.1m, moveHours: 400m), Op(20, 0.1m));
            s.Batch("NEXT", Op(10, 0.1m));
        });

        Assert.Equal(new[] { "GAP-W0-10", "NEXT-W0-10" }, plan.Scheduled.Select(x => x.DispatchId).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "GAP-W0-20" }, plan.Skipped);
    }

    // ── 委外工作天超出視窗 ─────────────────────────────────────────────────

    [Fact]
    public async Task 委外天數在視窗內_照工作日累加()
    {
        var plan = await PlanAsync(s => s.Batch("OS", Outsource(10, 3)));

        var slot = Assert.Single(plan.Scheduled);
        Assert.Null(slot.MachineCode);
        // 週一起算三個工作日（一、二、三）→ 週四 00:00
        Assert.Equal(new DateTime(2026, 6, 18, 0, 0, 0, DateTimeKind.Utc), slot.End);
    }

    [Fact]
    public async Task 委外天數超出日曆視窗_記為排不進_不再排到一年後()
    {
        // 視窗只有約 43 個工作天。拆分前回傳「起點＋365 天」：委外與後序都被排到 2027 年
        var plan = await PlanAsync(s =>
        {
            s.Batch("OSX", Outsource(10, 100), Op(20, 0.1m));
            s.Batch("OTHER", Op(10, 0.1m));
        });

        Assert.Equal(new[] { "OSX-W0-10", "OSX-W0-20" }, plan.Skipped);
        var other = Assert.Single(plan.Scheduled);
        Assert.Equal("OTHER-W0-10", other.DispatchId);
        Assert.All(plan.Scheduled, x => Assert.True(x.End < Today.AddDays(ScheduleFreshness.WindowDays)));
    }

    // ── 寫回與校準模式 ───────────────────────────────────────────────────

    [Fact]
    public async Task 原本已排的派工這次排不進_寫回退回待排_整次排程照常完成()
    {
        var (db, engine) = await OpenAsync(
            s =>
            {
                s.Batch("BIG", Op(10, 40m));
                s.Batch("SMALL", Op(10, 0.05m));
            },
            db =>
            {
                var d = db.ChangeTracker.Entries<Dispatch>().Single(e => e.Entity.DispatchId == "BIG-W0-10").Entity;
                d.Status = DispatchStatus.Scheduled;
                d.MachineCode = "A1";
                d.ScheduledStart = Today.AddDays(1);
                d.ScheduledEnd = Today.AddDays(1).AddHours(2);
            });
        await using var _ = db;

        var result = await engine.RunAsync(PlantId, ScheduleRule.Priority, Today, runBy: "test");
        db.ChangeTracker.Clear();

        Assert.False(result.Busy);
        Assert.Equal(1, result.Scheduled);
        Assert.Equal(new[] { "BIG-W0-10" }, result.SkippedDispatchIds);
        var big = await db.Dispatches.IgnoreQueryFilters().AsNoTracking().SingleAsync(d => d.DispatchId == "BIG-W0-10");
        Assert.Equal(DispatchStatus.Pending, big.Status);
        Assert.Null(big.MachineCode);
        Assert.Null(big.ScheduledStart);
        var small = await db.Dispatches.IgnoreQueryFilters().AsNoTracking().SingleAsync(d => d.DispatchId == "SMALL-W0-10");
        Assert.Equal(DispatchStatus.Scheduled, small.Status);
    }

    [Fact]
    public async Task 校準模式排不進_維持原時段_不退回待排()
    {
        var plan = await PlanAsync(
            s => s.Batch("BIG", Op(10, 40m), Op(20, 0.1m)),
            ScheduleRunMode.PreserveAssignment,
            db =>
            {
                foreach (var d in db.ChangeTracker.Entries<Dispatch>().Select(e => e.Entity))
                {
                    d.Status = DispatchStatus.Scheduled;
                    d.MachineCode = "A1";
                    d.ScheduledStart = Today.AddDays(d.OperationSeq / 10);
                    d.ScheduledEnd = Today.AddDays(d.OperationSeq / 10).AddHours(1);
                }
            });

        Assert.Empty(plan.Skipped);
        Assert.Empty(plan.Scheduled);
        Assert.Equal(new PlannedDispatch(DispatchStatus.Scheduled, "A1", Today.AddDays(1), Today.AddDays(1).AddHours(1)),
                     plan.Dispatches["BIG-W0-10"]);
        Assert.Equal(new PlannedDispatch(DispatchStatus.Scheduled, "A1", Today.AddDays(2), Today.AddDays(2).AddHours(1)),
                     plan.Dispatches["BIG-W0-20"]);
    }
}
