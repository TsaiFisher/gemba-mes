using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 排程引擎的黃金比對（delivery-whatif-b3.md D1、§6「D1 重構等價」）。
///
/// <para><b>為什麼要有</b>：B3 要把 <c>RunCoreAsync</c> 拆成讀取／規劃／寫回三段，
/// 條件是<b>對外行為完全不變</b>。既有排程測試各自驗一條規則，答得了「規則還在」，
/// 答不了「每一張派工的機台與起訖跟以前一模一樣」。這裡用固定種子產生的整廠資料
/// （凍結派工五種狀態、凍結時界、未登錄與已登錄線別的生產線、委外工序、計劃停機、
/// 機台別加班時段、三種移轉方式、拆分派工、機台鎖定、送審中與已結案工單）跑遍
/// 五種排序規則與兩種模式，把<b>重構前</b>的結果存成 <c>Golden/scheduling-engine-golden.json</c>，
/// 之後每次都逐張比對。</para>
///
/// <para>⚠️ 黃金檔只在「刻意改變排程規則」時重產（設 <c>SCHEDULE_GOLDEN_WRITE=1</c> 跑一次），
/// 而且要在 commit 訊息寫明改了什麼規則。重構類的改動<b>不准</b>重產——它紅了就代表行為變了。</para>
/// </summary>
public class SchedulingEngineGoldenTests
{
    internal const string PlantId = "P001";
    internal static readonly DateTime Today = new(2026, 6, 15, 8, 0, 0, DateTimeKind.Utc); // 一 08:00

    public static readonly int[] Seeds = { 11, 23, 37, 41, 59, 73 };

    public static readonly (string Name, ScheduleRule Rule, ScheduleRunMode Mode, double? FreezeHours)[] Configs =
    {
        ("priority-full",      ScheduleRule.Priority, ScheduleRunMode.Full, null),
        ("edd-full",           ScheduleRule.EDD,      ScheduleRunMode.Full, null),
        ("spt-full",           ScheduleRule.SPT,      ScheduleRunMode.Full, null),
        ("fifo-fence24",       ScheduleRule.FIFO,     ScheduleRunMode.Full, 24),
        ("lifo-full",          ScheduleRule.LIFO,     ScheduleRunMode.Full, null),
        ("priority-fence72",   ScheduleRule.Priority, ScheduleRunMode.Full, 72),
        ("priority-preserve",  ScheduleRule.Priority, ScheduleRunMode.PreserveAssignment, null),
    };

    public static IEnumerable<object[]> Cases() =>
        from s in Seeds from c in Configs select new object[] { s, c.Name };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task 每張派工的機台與起訖_與黃金檔完全相同(int seed, string configName)
    {
        var config = Configs.Single(c => c.Name == configName);
        var actual = await RunCaseAsync(seed, config.Rule, config.Mode, config.FreezeHours);
        var key = $"{seed}/{configName}";

        if (Environment.GetEnvironmentVariable("SCHEDULE_GOLDEN_WRITE") == "1")
        {
            GoldenStore.Put(key, actual);
            return;
        }

        var golden = GoldenStore.Get(key);
        Assert.True(golden != null, $"黃金檔沒有 {key}；新增情境時以 SCHEDULE_GOLDEN_WRITE=1 產生並說明原因");
        if (!golden!.SequenceEqual(actual))
        {
            var diff = golden.Zip(actual).Where(p => p.First != p.Second).Take(5)
                .Select(p => $"  期望 {p.First}\n  實際 {p.Second}");
            Assert.Fail($"{key} 與黃金檔不同（期望 {golden.Count} 行、實際 {actual.Count} 行）：\n{string.Join("\n", diff)}");
        }
    }

    /// <summary>產生器本身要穩定：同一種子兩次產生的資料、跑出的結果必須一樣，否則黃金檔沒有意義。</summary>
    [Fact]
    public async Task 同一種子跑兩次結果相同()
    {
        var a = await RunCaseAsync(Seeds[0], ScheduleRule.Priority, ScheduleRunMode.Full, 24);
        var b = await RunCaseAsync(Seeds[0], ScheduleRule.Priority, ScheduleRunMode.Full, 24);
        Assert.Equal(a, b);
        // 情境要真的有覆蓋到：排入與排不進都要出現
        Assert.Contains(a, l => l.StartsWith("result|") && !l.Contains("scheduled=0|") && !l.Contains("skipped=0|"));
    }

    // ── 執行一個情境 ────────────────────────────────────────────────────────

    internal static async Task<List<string>> RunCaseAsync(int seed, ScheduleRule rule, ScheduleRunMode mode, double? freezeHours)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"golden-{seed}-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        await using var db = new ApplicationDbContext(options);
        db.CurrentPlantId = PlantId;
        ScenarioBuilder.Build(db, seed);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var param = new Mock<IPlantParamService>();
        param.Setup(s => s.GetAsync(ProjectZSystemParamKeys.MfgStandbySchedulable, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync("false");
        var engine = new SchedulingEngine(db, param.Object);

        var result = await engine.RunAsync(PlantId, rule, Today, runBy: "golden", mode: mode,
            freezeWindow: freezeHours is { } h ? TimeSpan.FromHours(h) : null);
        db.ChangeTracker.Clear();

        static string T(DateTime? t) => t?.ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture) ?? "-";

        var lines = new List<string>
        {
            $"result|scheduled={result.Scheduled}|skipped={result.Skipped}|fenced={result.Fenced}|busy={result.Busy}",
            "skippedIds|" + string.Join(",", result.SkippedDispatchIds.OrderBy(x => x, StringComparer.Ordinal)),
        };
        foreach (var d in await db.Dispatches.IgnoreQueryFilters().AsNoTracking().OrderBy(d => d.DispatchId).ToListAsync())
            lines.Add($"d|{d.DispatchId}|{d.Status}|{d.MachineCode ?? "-"}|{T(d.ScheduledStart)}|{T(d.ScheduledEnd)}|lock={d.IsMachineLocked}");

        var log = await db.ScheduleRunLogs.IgnoreQueryFilters().AsNoTracking().Include(l => l.Changes).SingleOrDefaultAsync();
        if (log != null)
        {
            lines.Add($"log|{log.Rule}|{log.Trigger}|freeze={log.FreezeHours?.ToString(CultureInfo.InvariantCulture) ?? "-"}|sched={log.ScheduledCount}|skip={log.SkippedCount}|fenced={log.FencedCount}"
                    + $"|new={log.NewlyScheduledCount}|moved={log.MovedCount}|mc={log.MachineChangedCount}|unsched={log.UnscheduledCount}|tomorrow={log.TomorrowChangedCount}|trunc={log.ChangesTruncated}");
            foreach (var c in log.Changes.OrderBy(c => c.DispatchId, StringComparer.Ordinal).ThenBy(c => c.Kind))
                lines.Add($"c|{c.DispatchId}|{c.WorkOrderId}|{c.OperationSeq}|{c.Kind}|{c.OldMachineCode ?? "-"}|{T(c.OldStart)}|{c.NewMachineCode ?? "-"}|{T(c.NewStart)}");
        }
        var state = await db.ScheduleRunStates.IgnoreQueryFilters().AsNoTracking().SingleOrDefaultAsync();
        if (state != null)
            lines.Add($"state|{state.LastScheduled}|{state.LastSkipped}|{state.LastTrigger}|{state.FingerprintFrom:yyyy-MM-dd}|{state.FingerprintTo:yyyy-MM-dd}|{state.CalendarFingerprint}");
        return lines;
    }

    // ── 情境產生器（固定種子）──────────────────────────────────────────────

    internal static class ScenarioBuilder
    {
        public static void Build(ApplicationDbContext db, int seed, int? batches = null)
        {
            var rnd = new Random(seed);
            var today = DateOnly.FromDateTime(Today);

            // 工作中心與機台
            void Wc(string code, bool line = false) =>
                db.WorkCenters.Add(new WorkCenter { WorkCenterCode = code, WorkCenterName = code, PlantId = PlantId, IsProductionLine = line });
            void M(string wc, string code, MachineStatus st = MachineStatus.Available) =>
                db.WorkCenterMachines.Add(new WorkCenterMachine { WorkCenterCode = wc, MachineCode = code, MachineStatus = st });
            Wc("WA"); M("WA", "A1"); M("WA", "A2"); M("WA", "A3", MachineStatus.Standby);
            Wc("WB"); M("WB", "B1"); M("WB", "B2", MachineStatus.BreakDown);
            Wc("LN", line: true);                                   // 未登錄線別：整條線一個資源
            Wc("LR", line: true); M("LR", "L1"); M("LR", "L2"); M("LR", "L3", MachineStatus.Retired);
            Wc("WO");                                               // 委外工序用
            Wc("WX"); M("WX", "X1", MachineStatus.Maintenance);    // 唯一機台保養中：排不進、已排的退回待排
            var wcs = new[] { "WA", "WA", "WB", "LN", "LR", "WO", "WX" };

            // 日曆：全廠平日 08–12、13–17；A1 每週二、四加班到 19:00（機台層）；LN 兩班 06–22（工作中心層）
            for (int i = -1; i <= ScheduleFreshness.WindowDays + 5; i++)
            {
                var date = today.AddDays(i);
                if (date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday) continue;
                Seg(db, date, null, null, 1, 480, 720);
                Seg(db, date, null, null, 2, 780, 1020);
                if (date.DayOfWeek is DayOfWeek.Tuesday or DayOfWeek.Thursday)
                {
                    Seg(db, date, "A1", null, 1, 480, 720);
                    Seg(db, date, "A1", null, 2, 780, 1140);
                }
                Seg(db, date, null, "LN", 1, 360, 1320);
            }

            // 計劃停機：A2 第 2 天 10–15 點；LN 第 4 天整天
            db.Add(new PlannedDowntime { PlantId = PlantId, MachineCode = "A2", StartTime = Today.Date.AddDays(2).AddHours(10), EndTime = Today.Date.AddDays(2).AddHours(15), IsActive = true });
            db.Add(new PlannedDowntime { PlantId = PlantId, WorkCenterId = "LN", StartTime = Today.Date.AddDays(4), EndTime = Today.Date.AddDays(5), IsActive = true });
            db.Add(new PlannedDowntime { PlantId = PlantId, MachineCode = "B1", StartTime = Today.Date.AddDays(1).AddHours(9), EndTime = Today.Date.AddDays(1).AddHours(11), IsActive = false });

            // 固定情境：派工鎖在不可用機台（B2 故障）→ 改排同工作中心別台、鎖定解除；
            // 鎖在可用機台（A1）→ 留在那台、鎖定保留。隨機資料不一定產生得出來，所以每個情境都放一份。
            db.ProductionBatches.Add(new ProductionBatch { BatchId = "PBZ", MrpRunId = "MRP", ProductCode = "P", Quantity = 1, Priority = 50, PlannedEndDate = Today.AddDays(9), PlantId = PlantId });
            db.WorkOrders.Add(new WorkOrder { WorkOrderId = "PBZ-W0", ProductionBatchId = "PBZ", ProductCode = "PZ", RoutingId = "R", Quantity = 20, Status = WorkOrderStatus.Released, PlantId = PlantId, PlannedStartDate = Today, PlannedEndDate = Today.AddDays(9), CreatedAt = Today.AddDays(-3) });
            db.WorkOrderOperations.Add(new WorkOrderOperation { WorkOrderId = "PBZ-W0", OperationSeq = 10, OperationName = "OP10", WorkCenterId = "WB", TimeUnit = OperationTimeUnit.Minute, UnitTime = 3, BatchMode = OperationMode.WholeOrder, BatchQty = 1 });
            db.WorkOrderOperations.Add(new WorkOrderOperation { WorkOrderId = "PBZ-W0", OperationSeq = 20, OperationName = "OP20", WorkCenterId = "WA", TimeUnit = OperationTimeUnit.Minute, UnitTime = 2, BatchMode = OperationMode.WholeOrder, BatchQty = 1 });
            db.Dispatches.Add(new Dispatch { DispatchId = "PBZ-W0-10", WorkOrderId = "PBZ-W0", OperationSeq = 10, Quantity = 20, PlantId = PlantId, Status = DispatchStatus.Scheduled, MachineCode = "B2", IsMachineLocked = true, ScheduledStart = Today.AddHours(2), ScheduledEnd = Today.AddHours(3) });
            db.Dispatches.Add(new Dispatch { DispatchId = "PBZ-W0-20", WorkOrderId = "PBZ-W0", OperationSeq = 20, Quantity = 20, PlantId = PlantId, Status = DispatchStatus.Pending, MachineCode = "A1", IsMachineLocked = true });

            var frozenStatuses = new[] { DispatchStatus.InProgress, DispatchStatus.OnHold, DispatchStatus.ReadyToStart, DispatchStatus.SetupInProgress, DispatchStatus.PendingFPI };
            var modes = new[] { OperationMode.WholeOrder, OperationMode.Batch, OperationMode.Continuous };

            int batchCount = 7 + rnd.Next(4);
            if (batches is { } n) batchCount = n;   // 效能量測放大用；黃金情境不帶
            // 放大時單件工時與移轉／等候時間縮成 1/20，才放得進排程視窗：工時單位是「小時」的工序，
            // 移轉＋等候可達數十小時，一批串幾道就超過 60 天（黃金情境 unitDiv＝1，資料與拆分前完全相同）
            var unitDiv = batches is null ? 1m : 20m;
            for (int b = 0; b < batchCount; b++)
            {
                var batchId = $"PB{b:00}";
                db.ProductionBatches.Add(new ProductionBatch
                {
                    BatchId = batchId, MrpRunId = "MRP", ProductCode = "P", Quantity = 1,
                    Priority = 1 + rnd.Next(200), PlannedEndDate = Today.AddDays(3 + rnd.Next(20)), PlantId = PlantId,
                });

                int woCount = 1 + rnd.Next(3);
                string? parent = null;
                for (int w = 0; w < woCount; w++)
                {
                    var woId = $"{batchId}-W{w}";
                    var qty = 10 + rnd.Next(90);
                    var woStatus = WorkOrderStatus.Released;
                    var approval = DocumentApprovalStatus.Draft;
                    var roll = rnd.Next(20);
                    if (roll == 0) approval = DocumentApprovalStatus.PendingApproval;      // 送審中不排
                    else if (roll == 1) woStatus = WorkOrderStatus.Closed;                 // 已結案：殘留派工不佔機台
                    else if (roll < 6) woStatus = WorkOrderStatus.InProgress;

                    var wo = new WorkOrder
                    {
                        WorkOrderId = woId, ProductionBatchId = batchId, ProductCode = $"P{b}{w}", RoutingId = "R",
                        Quantity = qty, Status = woStatus, ApprovalStatus = approval, PlantId = PlantId,
                        ParentWorkOrderId = parent,
                        PlannedStartDate = Today, PlannedEndDate = Today.AddDays(2 + rnd.Next(25)),
                        CreatedAt = Today.AddDays(-rnd.Next(30)).AddMinutes(rnd.Next(1000)),
                    };
                    db.WorkOrders.Add(wo);
                    parent = woId;   // 下一張是母件（BOM 深度遞減）

                    int opCount = 1 + rnd.Next(4);
                    for (int o = 0; o < opCount; o++)
                    {
                        var seq = (o + 1) * 10;
                        var wc = wcs[rnd.Next(wcs.Length)];
                        var outsource = wc == "WO";
                        var unit = rnd.Next(4) == 0 ? OperationTimeUnit.Hour : OperationTimeUnit.Minute;
                        var op = new WorkOrderOperation
                        {
                            WorkOrderId = woId, OperationSeq = seq, OperationName = $"OP{seq}", WorkCenterId = wc,
                            IsOutsource = outsource,
                            TimeUnit = unit, UnitTime = (unit == OperationTimeUnit.Hour ? 0.05m * (1 + rnd.Next(4)) : 1 + rnd.Next(6)) / unitDiv,
                            SetupTime = rnd.Next(3) == 0 ? 0 : 5 + rnd.Next(40), SetupTimeUnit = OperationTimeUnit.Minute,
                            BatchMode = modes[rnd.Next(modes.Length)],
                            BatchQty = outsource ? 1 + rnd.Next(3) : 1 + rnd.Next(20),
                            MoveTime = (rnd.Next(3) == 0 ? 10 + rnd.Next(50) : 0) / unitDiv,
                            QueueTime = (rnd.Next(4) == 0 ? 5 + rnd.Next(30) : 0) / unitDiv,
                        };
                        db.WorkOrderOperations.Add(op);

                        int split = rnd.Next(5) == 0 ? 2 : 1;
                        for (int k = 0; k < split; k++)
                        {
                            var dq = split == 1 ? qty : (k == 0 ? qty / 2 : qty - qty / 2);
                            var d = new Dispatch
                            {
                                DispatchId = $"{woId}-{seq}" + (split == 1 ? "" : $"-s{k}"),
                                WorkOrderId = woId, OperationSeq = seq, Quantity = dq, PlantId = PlantId,
                                IsOutsource = outsource, Status = DispatchStatus.Pending,
                            };
                            var machinesOfWc = wc switch { "WA" => new[] { "A1", "A2" }, "WB" => new[] { "B1", "B2" }, "LR" => new[] { "L1", "L2" }, "WX" => new[] { "X1" }, _ => Array.Empty<string>() };
                            var sroll = rnd.Next(10);
                            if (sroll < 3 && !outsource)
                            {
                                // 已排（上一輪排程的結果）：時段落在今天到第 6 天
                                d.Status = DispatchStatus.Scheduled;
                                d.MachineCode = wc == "LN" ? "LN" : machinesOfWc.Length > 0 ? machinesOfWc[rnd.Next(machinesOfWc.Length)] : null;
                                var st = Today.AddHours(rnd.Next(0, 6 * 24));
                                d.ScheduledStart = st;
                                d.ScheduledEnd = st.AddMinutes(30 + rnd.Next(600));
                                d.IsMachineLocked = rnd.Next(4) == 0;
                            }
                            else if (sroll < 5 && !outsource && machinesOfWc.Length > 0)
                            {
                                // 凍結家族：已在機台上
                                d.Status = frozenStatuses[rnd.Next(frozenStatuses.Length)];
                                d.MachineCode = machinesOfWc[rnd.Next(machinesOfWc.Length)];
                                d.QtyDone = rnd.Next(3) == 0 ? 0 : rnd.Next((int)dq);
                                var st = Today.AddHours(-rnd.Next(1, 30));
                                d.ScheduledStart = rnd.Next(6) == 0 ? null : st;
                                d.ScheduledEnd = d.ScheduledStart == null ? null : st.AddMinutes(60 + rnd.Next(900));
                            }
                            else if (sroll == 5 && !outsource && machinesOfWc.Length > 0)
                            {
                                // 換機台指定（待排但鎖定機台）
                                d.MachineCode = machinesOfWc[rnd.Next(machinesOfWc.Length)];
                                d.IsMachineLocked = true;
                            }
                            db.Dispatches.Add(d);
                        }
                    }
                }
            }
        }

        private static void Seg(ApplicationDbContext db, DateOnly date, string? machine, string? wc, int seq, int start, int end) =>
            db.Add(new WorkCalendarSegment
            {
                PlantId = PlantId, MachineCode = machine, WorkCenterId = wc,
                Date = date, Seq = seq, StartMinute = start, EndMinute = end,
            });
    }

    // ── 黃金檔讀寫 ──────────────────────────────────────────────────────────

    private static class GoldenStore
    {
        private static readonly object Gate = new();
        private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        private static string PathOf()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SmartFactory.MES.Tests.csproj")))
                dir = dir.Parent;
            if (dir == null) throw new InvalidOperationException("找不到 SmartFactory.MES.Tests 專案目錄");
            return Path.Combine(dir.FullName, "MFG", "Golden", "scheduling-engine-golden.json");
        }

        private static SortedDictionary<string, List<string>> Load()
        {
            var p = PathOf();
            return File.Exists(p)
                ? JsonSerializer.Deserialize<SortedDictionary<string, List<string>>>(File.ReadAllText(p, Encoding.UTF8), Json) ?? new(StringComparer.Ordinal)
                : new(StringComparer.Ordinal);
        }

        public static List<string>? Get(string key)
        {
            lock (Gate) return Load().TryGetValue(key, out var v) ? v : null;
        }

        public static void Put(string key, List<string> lines)
        {
            lock (Gate)
            {
                var all = new SortedDictionary<string, List<string>>(Load(), StringComparer.Ordinal) { [key] = lines };
                var p = PathOf();
                Directory.CreateDirectory(Path.GetDirectoryName(p)!);
                File.WriteAllText(p, JsonSerializer.Serialize(all, Json) + "\n", new UTF8Encoding(false));
            }
        }
    }
}
