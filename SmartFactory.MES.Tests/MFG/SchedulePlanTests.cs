using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;
using Xunit.Abstractions;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 排程規劃段是純函式（delivery-whatif-b3.md D1、§6「規劃是純函式」）。
///
/// <para>交期試算會在<b>同一份</b>輸入快照上改輸入、重複規劃幾十次。規劃段只要偷偷改了快照
/// （例如把派工實體的時段寫回去），第二次試算的起點就已經是第一次的結果，
/// 算出來的方案彼此不可比、也和正式排程不一致——而且不會有任何錯誤。</para>
/// </summary>
public class SchedulePlanTests(ITestOutputHelper output)
{
    private static async Task<ScheduleSnapshot> LoadAsync(int seed, int? batches = null)
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"plan-{seed}-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        await using var db = new ApplicationDbContext(options);
        db.CurrentPlantId = SchedulingEngineGoldenTests.PlantId;
        SchedulingEngineGoldenTests.ScenarioBuilder.Build(db, seed, batches);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var param = new Mock<IPlantParamService>();
        param.Setup(s => s.GetAsync(ProjectZSystemParamKeys.MfgStandbySchedulable, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync("false");
        return await new SchedulingEngine(db, param.Object)
            .LoadSnapshotAsync(SchedulingEngineGoldenTests.PlantId, SchedulingEngineGoldenTests.Today);
        // ↑ 離開這裡 DbContext 就釋放了：下面的規劃若還想查資料庫會直接丟 ObjectDisposedException
    }

    private static string Fingerprint(ScheduleSnapshot s) => string.Join("\n",
        s.WorkOrders.SelectMany(w => w.Operations).SelectMany(o => o.Dispatches)
            .OrderBy(d => d.DispatchId, StringComparer.Ordinal)
            .Select(d => $"{d.DispatchId}|{d.Status}|{d.MachineCode}|{d.ScheduledStart:O}|{d.ScheduledEnd:O}|{d.IsMachineLocked}"));

    private static string Describe(SchedulePlan p) => string.Join("\n",
        p.Scheduled.Select(x => $"s|{x.DispatchId}|{x.MachineCode}|{x.Start:O}|{x.End:O}")
         .Concat(p.Skipped.Select(x => $"k|{x}"))
         .Concat(p.FrozenNewSlots.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"f|{x.Key}|{x.Value.Start:O}|{x.Value.End:O}"))
         .Concat(p.Fenced.Order(StringComparer.Ordinal).Select(x => $"z|{x}"))
         .Concat(p.Dispatches.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"d|{x.Key}|{x.Value}")));

    [Theory]
    [InlineData(ScheduleRule.Priority, ScheduleRunMode.Full, 24.0)]
    [InlineData(ScheduleRule.SPT, ScheduleRunMode.Full, null)]
    [InlineData(ScheduleRule.Priority, ScheduleRunMode.PreserveAssignment, null)]
    public async Task 同一份快照規劃兩次結果相同_且快照沒有被改動_不需要資料庫(ScheduleRule rule, ScheduleRunMode mode, double? fenceHours)
    {
        var snapshot = await LoadAsync(SchedulingEngineGoldenTests.Seeds[1]);
        var before = Fingerprint(snapshot);
        var fence = fenceHours is { } h ? TimeSpan.FromHours(h) : (TimeSpan?)null;

        var first  = SchedulingEngine.Plan(snapshot, rule, mode, fence);
        var second = SchedulingEngine.Plan(snapshot, rule, mode, fence);

        Assert.Equal(Describe(first), Describe(second));
        Assert.Equal(before, Fingerprint(snapshot));
        Assert.NotEmpty(first.Scheduled);   // 情境沒排入任何派工就測不到東西
    }

    [Fact]
    public async Task 工作表涵蓋快照每張派工_排入與退回待排的狀態跟寫回段一致()
    {
        var snapshot = await LoadAsync(SchedulingEngineGoldenTests.Seeds[0]);
        var plan = SchedulingEngine.Plan(snapshot, ScheduleRule.Priority);

        var all = snapshot.WorkOrders.SelectMany(w => w.Operations).SelectMany(o => o.Dispatches).ToList();
        Assert.Equal(all.Select(d => d.DispatchId).Order(StringComparer.Ordinal),
                     plan.Dispatches.Keys.Order(StringComparer.Ordinal));
        foreach (var s in plan.Scheduled)
            Assert.Equal(new PlannedDispatch(DispatchStatus.Scheduled, s.MachineCode, s.Start, s.End), plan.Dispatches[s.DispatchId]);
        foreach (var id in plan.Skipped)
        {
            var original = all.Single(d => d.DispatchId == id);
            var p = plan.Dispatches[id];
            if (original.Status == DispatchStatus.Scheduled)
                Assert.Equal(new PlannedDispatch(DispatchStatus.Pending, null, null, null), p);
            else
                Assert.Equal(original.Status, p.Status);
        }
    }

    /// <summary>
    /// 單次規劃時間（B3 §7 第 1 步要量；D3 的計算預算依它訂）。本機開發庫只有十幾張派工、量了沒有意義，
    /// 這裡用放大的合成資料。平常略過：設 <c>SCHEDULE_PLAN_PERF=1</c> 才跑。
    /// </summary>
    [Fact]
    public async Task 量測_單次規劃時間()
    {
        if (Environment.GetEnvironmentVariable("SCHEDULE_PLAN_PERF") != "1") return;
        // 合成情境的日曆只有排程視窗那麼長；批數放到負荷超出視窗時，超出的批記為排不進
        // （2026-12-23 起；之前整次規劃拋 ScheduleCalendarException，量不到那一級），量測照樣跑、另印排不進筆數。
        foreach (var batches in new[] { 25, 50, 100, 200, 400 })
        {
            var snapshot = await LoadAsync(SchedulingEngineGoldenTests.Seeds[2], batches);
            var dispatches = snapshot.WorkOrders.Sum(w => w.Operations.Sum(o => o.Dispatches.Count));
            SchedulingEngine.Plan(snapshot, ScheduleRule.Priority);   // 暖機
            var times = new List<double>();
            for (int i = 0; i < 10; i++)
            {
                var sw = Stopwatch.StartNew();
                SchedulingEngine.Plan(snapshot, ScheduleRule.Priority);
                times.Add(sw.Elapsed.TotalMilliseconds);
            }
            times.Sort();
            var plan = SchedulingEngine.Plan(snapshot, ScheduleRule.Priority);
            output.WriteLine($"批 {batches}、工單 {snapshot.WorkOrders.Count}、派工 {dispatches}：中位 {times[4]:F1} ms、最慢 {times[^1]:F1} ms、排不進 {plan.Skipped.Count}");
            var lastEnd = plan.Dispatches.Values.Where(p => p.ScheduledEnd.HasValue)
                .GroupBy(p => p.MachineCode ?? "(委外)")
                .Select(g => $"{g.Key}:{g.Max(p => p.ScheduledEnd)!.Value:MM-dd}")
                .Order();
            output.WriteLine($"  各資源最晚完工 {string.Join(" ", lastEnd)}");

            // 一次完整交期試算（B3 第 2 步）：目標取基準完工最晚、仍排得進的那一批，交期壓在它基準完工前 3 天；
            // 每台平日都給 3 小時加班空間。預算用預設的 50 次。
            var ends = plan.Dispatches.GroupBy(kv => kv.Key.Split("-W")[0])
                .Where(g => g.All(kv => kv.Value.Status != DispatchStatus.Pending))
                .Select(g => (Batch: g.Key, End: g.Max(kv => kv.Value.ScheduledEnd)))
                .Where(x => x.End.HasValue).OrderByDescending(x => x.End).ThenBy(x => x.Batch, StringComparer.Ordinal).ToList();
            if (ends.Count == 0) continue;
            var room = new Dictionary<(string, DateOnly), OvertimeDay>();
            for (var d = snapshot.WindowFrom; d <= snapshot.WindowTo; d = d.AddDays(1))
                if (d.DayOfWeek is not (DayOfWeek.Saturday or DayOfWeek.Sunday))
                    foreach (var m in snapshot.Machines) room[(m.MachineCode, d)] = new OvertimeDay(0, 180);
            var input = new DeliveryWhatIfInput(snapshot, new Dictionary<string, DateTime>(), room);
            var req = new DeliveryWhatIfRequest(ends[0].Batch, ends[0].End!.Value.AddDays(-3), ScheduleRule.Priority, new DeliveryWhatIfOptions());
            var swa = Stopwatch.StartNew();
            var r = DeliveryWhatIfPlanner.Analyze(input, req);
            output.WriteLine($"  試算 {req.BatchId}（基準 {ends[0].End:MM-dd HH:mm}、交期前移 3 天）：{swa.Elapsed.TotalMilliseconds:F0} ms、規劃 {r.Evaluations} 次、"
                           + $"方案 {string.Join("/", r.Plans.Select(p => $"{p.Kind}:{(p.MeetsDue ? "達標" : "未達")}"))}、窮舉 {r.Exhaustive}");
        }
    }
}
