using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 交期試算結果畫面的呈現（delivery-whatif-b3.md D6 套用清單、D7 模板說明）。
/// 說明句的鍵是程式組出來的，R1（只掃 View 字面鍵）看不到——所以這裡另外守「每個產生的鍵在中英 resx 都有、
/// 引數個數與格式字串的佔位符相符」。
/// </summary>
public class DeliveryWhatIfPresenterTests
{
    private static readonly DateTime Due = new(2026, 6, 17, 23, 59, 59, DateTimeKind.Utc);
    private static readonly IReadOnlyDictionary<string, string> Wc = new Dictionary<string, string> { ["A1"] = "WA", ["A2"] = "WA" };

    private static CriticalStep Step(string res, int startH, int endH, int readyH) =>
        new("D-1", "WO-1", 10, res, Due.Date.AddHours(readyH), Due.Date.AddHours(startH), Due.Date.AddHours(endH));

    private static BatchOutcome Outcome(DateTime? completion, params CriticalStep[] bottlenecks) =>
        new(completion, bottlenecks, bottlenecks);

    private static WhatIfPlanResult Plan(
        WhatIfPlanKind kind, WhatIfLevers levers, DateTime? completion, int? priorityFrom = null,
        IReadOnlyList<string>? unlocked = null, IReadOnlyList<AffectedBatch>? affected = null,
        IReadOnlyDictionary<string, string?>? unlockedTo = null) =>
        new(kind, levers, Outcome(completion), completion is { } c && c <= Due, priorityFrom,
            unlocked ?? Array.Empty<string>(), affected ?? Array.Empty<AffectedBatch>(), unlockedTo);

    private static DeliveryWhatIfResult Result(
        BatchOutcome baseline, IReadOnlyList<WhatIfPlanResult>? plans = null,
        PriorityLeverState lever = PriorityLeverState.Available, bool exhaustive = true, int evaluations = 7) =>
        new("B1", Due, Due.AddDays(-3), 1, baseline, baseline.Completion is { } c && c <= Due,
            plans ?? Array.Empty<WhatIfPlanResult>(), lever, evaluations, exhaustive);

    private static IEnumerable<string> Keys(IEnumerable<WhatIfTextLine> lines) => lines.Select(l => l.Key);

    // ── Summary ──────────────────────────────────────────────

    [Fact]
    public void 照排程趕得上_只說提早幾小時_不提瓶頸也不需方案()
    {
        var r = Result(Outcome(Due.AddHours(-5.25), Step("A1", 8, 12, 0)));
        var s = DeliveryWhatIfPresenter.Summary(r);
        Assert.Equal(new[] { "TxtBaselineOnTime", "TxtNoPlanNeeded" }, Keys(s));
        Assert.Equal(new object[] { "2026-06-17 18:44", "2026-06-17 23:59", 5.3m }, s[0].Args);
    }

    [Fact]
    public void 照排程趕不上_說晚幾小時與瓶頸機台排隊時數_並說沒有方案趕得上時最早是何時()
    {
        var late = Plan(WhatIfPlanKind.OvertimeOnly, new WhatIfLevers(Overtime: new[] { new OvertimeGrant("A1", new DateOnly(2026, 6, 16), 120) }), Due.AddHours(2));
        var r = Result(Outcome(Due.AddHours(10), Step("A1", 9, 13, 3)), new[] { late });
        var s = DeliveryWhatIfPresenter.Summary(r);
        Assert.Equal(new[] { "TxtBaselineLate", "TxtBottleneck", "TxtNoPlanMeets" }, Keys(s));
        Assert.Equal(10.0m, s[0].Args[2]);
        Assert.Equal(new object[] { "A1", "2026-06-17 09:00", "2026-06-17 13:00", 6.0m }, s[1].Args);
        Assert.Equal(new object[] { "2026-06-18 01:59", 2.0m }, s[2].Args);
    }

    [Fact]
    public void 瓶頸是委外工序_改說工單工序()
    {
        var r = Result(Outcome(Due.AddHours(1), Step(null!, 9, 13, 9) with { Resource = null }));
        var s = DeliveryWhatIfPresenter.Summary(r);
        Assert.Contains(s, l => l.Key == "TxtBottleneckOutsource" && (string)l.Args[0] == "WO-1" && (int)l.Args[1] == 10);
    }

    [Fact]
    public void 有方案趕得上_不加結論句()
    {
        var ok = Plan(WhatIfPlanKind.UnlockOnly, new WhatIfLevers(Unlock: true), Due.AddHours(-1), unlocked: new[] { "D-1" });
        var s = DeliveryWhatIfPresenter.Summary(Result(Outcome(Due.AddHours(1)), new[] { ok }));
        Assert.DoesNotContain(s, l => l.Key is "TxtNoPlanMeets" or "TxtNoPlanAtAll" or "TxtNoPlanNeeded");
    }

    [Fact]
    public void 排不進_沒方案_規則不是優先順序_未窮舉_各有一句()
    {
        var s = DeliveryWhatIfPresenter.Summary(Result(Outcome(null), lever: PriorityLeverState.RuleNotPriority, exhaustive: false, evaluations: 50));
        Assert.Equal(new[] { "TxtBaselineUnschedulable", "TxtNoPlanAtAll", "TxtPriorityRuleNotPriority", "TxtNotExhaustive" }, Keys(s));
        Assert.Equal(ScheduleFreshness.WindowDays, s[0].Args[0]);
        Assert.Equal(50, s[3].Args[0]);
    }

    // ── PlanLines ────────────────────────────────────────────

    [Fact]
    public void 方案說明_加班依機台彙總逐日列出_優先序與委外與代價都說到()
    {
        var levers = new WhatIfLevers(
            Priority: 3,
            Overtime: new[]
            {
                new OvertimeGrant("A2", new DateOnly(2026, 6, 16), 60),
                new OvertimeGrant("A1", new DateOnly(2026, 6, 16), 90),
                new OvertimeGrant("A1", new DateOnly(2026, 6, 15), 30),
            },
            Outsource: new[] { new OutsourceTrial("WO-9", 20, 4) });
        var affected = new[]
        {
            new AffectedBatch("B2", Due, Due.AddHours(3), Due.AddDays(1), false),
            new AffectedBatch("B3", Due, Due.AddHours(5), Due.AddHours(1), true),
            new AffectedBatch("B4", Due, null, Due, true),
        };
        var p = Plan(WhatIfPlanKind.Combined, levers, Due.AddHours(-2), priorityFrom: 8, affected: affected);

        var lines = DeliveryWhatIfPresenter.PlanLines(p, Due);

        Assert.Equal(new[]
        {
            "TxtPlanOvertime", "TxtPlanOvertime", "TxtPlanPriority", "TxtPlanOutsource",
            "TxtPlanResultMeets", "TxtAffected", "TxtAffectedLate", "TxtAffectedUnschedulable",
        }, Keys(lines));
        Assert.Equal(new object[] { "A1", "06-15 +0.5h, 06-16 +1.5h", 2.0m }, lines[0].Args);
        Assert.Equal("A2", lines[1].Args[0]);
        Assert.Equal(new object[] { 8, 3 }, lines[2].Args);
        Assert.Equal(new object[] { "WO-9", 20, 4 }, lines[3].Args);
        Assert.Equal(new object[] { "B2", 3.0m }, lines[5].Args);
        Assert.Equal(new object[] { "B3", 5.0m, "2026-06-18 00:59" }, lines[6].Args);
    }

    [Fact]
    public void 方案說明_解除鎖定說張數_不影響他批要明說_仍趕不上說晚多少()
    {
        var p = Plan(WhatIfPlanKind.UnlockOnly, new WhatIfLevers(Unlock: true), Due.AddHours(1.5), unlocked: new[] { "D-1", "D-2" });
        var lines = DeliveryWhatIfPresenter.PlanLines(p, Due);
        Assert.Equal(new[] { "TxtPlanUnlock", "TxtPlanResultLate", "TxtNoAffected" }, Keys(lines));
        Assert.Equal(2, lines[0].Args[0]);
        Assert.Equal(1.5m, lines[1].Args[1]);
    }

    // ── ApplyItems ───────────────────────────────────────────

    [Fact]
    public void 套用清單_加班逐機台逐日並帶工作中心_優先序帶批號_解鎖改派到方案機台_委外只提示()
    {
        var levers = new WhatIfLevers(
            Priority: 2, Unlock: true,
            Overtime: new[]
            {
                new OvertimeGrant("A2", new DateOnly(2026, 6, 15), 60),
                new OvertimeGrant("A1", new DateOnly(2026, 6, 16), 90),
                new OvertimeGrant("A1", new DateOnly(2026, 6, 15), 30),
                new OvertimeGrant("LINE-X", new DateOnly(2026, 6, 15), 30),
            },
            Outsource: new[] { new OutsourceTrial("WO-9", 20, 4) });
        var p = Plan(WhatIfPlanKind.Combined, levers, Due, priorityFrom: 5,
                     unlocked: new[] { "D-1", "D-2" },
                     unlockedTo: new Dictionary<string, string?> { ["D-1"] = "A2", ["D-2"] = null });

        var items = DeliveryWhatIfPresenter.ApplyItems(p, "B1", Wc);

        Assert.Equal(new[]
        {
            WhatIfApplyKind.Overtime, WhatIfApplyKind.Overtime, WhatIfApplyKind.Overtime, WhatIfApplyKind.Overtime,
            WhatIfApplyKind.Priority, WhatIfApplyKind.Reassign, WhatIfApplyKind.Reassign, WhatIfApplyKind.Outsource,
        }, items.Select(i => i.Kind));
        Assert.Equal(new[] { ("A1", "06-15"), ("A1", "06-16"), ("A2", "06-15"), ("LINE-X", "06-15") },
                     items.Take(4).Select(i => (i.Resource!, i.Date!.Value.ToString("MM-dd"))));
        Assert.Equal("WA", items[0].WorkCenter);
        Assert.Equal(30, items[0].Minutes);
        Assert.Null(items[3].WorkCenter); // 資源表沒有的不猜
        Assert.Equal(("B1", 5, 2), (items[4].BatchId!, items[4].PriorityFrom!.Value, items[4].PriorityTo!.Value));
        Assert.Equal(("D-1", "A2"), (items[5].DispatchId!, items[5].Machine!));
        Assert.Null(items[6].Machine);
        Assert.Equal(("WO-9", 20, 4), (items[7].WorkOrderId!, items[7].OperationSeq!.Value, items[7].Days));
    }

    [Fact]
    public void 套用清單_只有解鎖時沒有其他項()
    {
        var p = Plan(WhatIfPlanKind.UnlockOnly, new WhatIfLevers(Unlock: true), Due, unlocked: new[] { "D-1" },
                     unlockedTo: new Dictionary<string, string?> { ["D-1"] = "A2" });
        var item = Assert.Single(DeliveryWhatIfPresenter.ApplyItems(p, "B1", Wc));
        Assert.Equal(WhatIfApplyKind.Reassign, item.Kind);
    }

    // ── Build：從紀錄的 JSON 還原 ─────────────────────────────

    [Fact]
    public void Build_從紀錄還原結果與條件_方案依序編號_帶過時旗標()
    {
        var plans = new[]
        {
            Plan(WhatIfPlanKind.UnlockOnly, new WhatIfLevers(Unlock: true), Due.AddHours(1), unlocked: new[] { "D-1" },
                 unlockedTo: new Dictionary<string, string?> { ["D-1"] = "A2" }),
            Plan(WhatIfPlanKind.OvertimeOnly, new WhatIfLevers(Overtime: new[] { new OvertimeGrant("A1", new DateOnly(2026, 6, 16), 60) }), Due.AddHours(-1)),
        };
        var result = Result(Outcome(Due.AddHours(3), Step("A1", 9, 13, 3)), plans);
        var options = new DeliveryWhatIfOptions(MaxOvertimeMinutesPerDay: 120, ProtectPriorityUpTo: 2);
        var run = new DeliveryWhatIfRun
        {
            RunId = 5, BatchId = "B1",
            ResultJson = JsonSerializer.Serialize(result, DeliveryWhatIfService.Json),
            OptionsJson = JsonSerializer.Serialize(options, DeliveryWhatIfService.Json),
        };

        var vm = DeliveryWhatIfPresenter.Build(run, isStale: true, Wc);

        Assert.True(vm.IsStale);
        Assert.Equal(120, vm.Options.MaxOvertimeMinutesPerDay);
        Assert.Equal(2, vm.Options.ProtectPriorityUpTo);
        Assert.Equal(new[] { 1, 2 }, vm.Plans.Select(p => p.Number));
        Assert.Equal("A2", vm.Plans[0].Plan.UnlockedTo!["D-1"]);
        Assert.Equal("WA", vm.Plans[1].Apply.Single().WorkCenter);
        Assert.Equal(new[] { "TxtBaselineLate", "TxtBottleneck" }, Keys(vm.Summary));
    }

    // ── 甘特預覽分組 ─────────────────────────────────────────

    [Fact]
    public void 甘特分組_工作中心分群機台分列_加班另成一列_委外集中_時刻不帶時區()
    {
        var bars = new[]
        {
            new WhatIfGanttBar("A1", "WA", WhatIfGanttCategory.Target, Due.Date.AddHours(8), Due.Date.AddHours(12), "B1", "WO-1", 10, "D-1"),
            new WhatIfGanttBar("A1", "WA", WhatIfGanttCategory.Overtime, Due.Date.AddHours(17), Due.Date.AddHours(19)),
            new WhatIfGanttBar("A2", "WA", WhatIfGanttCategory.Affected, Due.Date.AddHours(9), Due.Date.AddHours(10), "B2", "WO-2", 10, "D-2"),
            // 委外工序照樣帶著工序的工作中心，仍要集中到「委外」一組，不混進 WA
            new WhatIfGanttBar(null, "WA", WhatIfGanttCategory.Target, Due.Date.AddHours(9), Due.Date.AddDays(2), "B1", "WO-1", 20, "D-3"),
        };

        var groups = DeliveryWhatIfPresenter.GanttGroups(bars, "委外", "（加班）");

        Assert.Equal(new[] { "WA", "委外" }, groups.Select(g => g.Group));
        Assert.Equal(new[] { "A1", "A1（加班）", "A2" }, groups[0].Data.Select(r => r.Label));
        var seg = groups[0].Data[0].Data.Single();
        Assert.Equal(new[] { "2026-06-17T08:00:00", "2026-06-17T12:00:00" }, seg.TimeRange);
        Assert.Equal((WhatIfGanttCategory.Target, "B1", "WO-1", 10), (seg.Val, seg.Batch!, seg.WorkOrder!, seg.Seq!.Value));
        Assert.Equal(WhatIfGanttCategory.Overtime, groups[0].Data[1].Data.Single().Val);
        Assert.Equal("委外", groups[1].Data.Single().Label);
    }

    // ── 說明句鍵與 resx 對得上 ────────────────────────────────

    public static TheoryData<string> Langs => new() { "zh-TW", "en-US" };

    [Theory]
    [MemberData(nameof(Langs))]
    public void 每個說明鍵在結果畫面resx都有_引數個數等於佔位符個數(string lang)
    {
        var path = Path.Combine(RepoRoot, "Resources", "Modules", "MFG", "Views", "DeliveryWhatIf", $"_Result.{lang}.resx");
        var resx = XDocument.Load(path).Root!.Elements("data")
            .ToDictionary(d => (string)d.Attribute("name")!, d => (string)d.Element("value")!);

        var levers = new WhatIfLevers(Priority: 1, Unlock: true,
            Overtime: new[] { new OvertimeGrant("A1", new DateOnly(2026, 6, 16), 60) },
            Outsource: new[] { new OutsourceTrial("WO-9", 20, 4) });
        var affected = new[]
        {
            new AffectedBatch("B2", Due, Due.AddHours(3), Due.AddDays(1), false),
            new AffectedBatch("B3", Due, Due.AddHours(5), Due.AddHours(1), true),
            new AffectedBatch("B4", Due, null, Due, true),
        };
        var lines = new List<WhatIfTextLine>();
        foreach (var completion in new DateTime?[] { Due.AddHours(-1), Due.AddHours(1), null })
        {
            lines.AddRange(DeliveryWhatIfPresenter.PlanLines(
                Plan(WhatIfPlanKind.Combined, levers, completion, 3, new[] { "D-1" }, affected), Due));
            lines.AddRange(DeliveryWhatIfPresenter.PlanLines(Plan(WhatIfPlanKind.UnlockOnly, WhatIfLevers.None, completion), Due));
        }
        var late = Plan(WhatIfPlanKind.OvertimeOnly, WhatIfLevers.None, Due.AddHours(1));
        lines.AddRange(DeliveryWhatIfPresenter.Summary(Result(Outcome(Due.AddHours(-1)))));
        lines.AddRange(DeliveryWhatIfPresenter.Summary(Result(Outcome(Due.AddHours(2), Step("A1", 9, 13, 3)), new[] { late }, PriorityLeverState.RuleNotPriority, exhaustive: false)));
        lines.AddRange(DeliveryWhatIfPresenter.Summary(Result(Outcome(null, Step("A1", 9, 13, 3) with { Resource = null }))));

        var expected = new[]
        {
            "TxtBaselineOnTime", "TxtBaselineLate", "TxtBaselineUnschedulable", "TxtBottleneck", "TxtBottleneckOutsource",
            "TxtNoPlanNeeded", "TxtNoPlanAtAll", "TxtNoPlanMeets", "TxtPriorityRuleNotPriority", "TxtNotExhaustive",
            "TxtPlanUnlock", "TxtPlanOvertime", "TxtPlanPriority", "TxtPlanOutsource",
            "TxtPlanResultMeets", "TxtPlanResultLate", "TxtPlanResultUnschedulable",
            "TxtNoAffected", "TxtAffected", "TxtAffectedLate", "TxtAffectedUnschedulable",
        };
        Assert.Equal(expected.OrderBy(k => k), lines.Select(l => l.Key).Distinct().OrderBy(k => k));

        foreach (var line in lines)
        {
            Assert.True(resx.TryGetValue(line.Key, out var format), $"{lang} 缺 {line.Key}");
            var placeholders = Regex.Matches(format!, @"\{(\d+)\}").Select(m => int.Parse(m.Groups[1].Value)).Distinct().Count();
            Assert.True(placeholders == line.Args.Length, $"{lang} {line.Key}：佔位符 {placeholders} 個、引數 {line.Args.Length} 個");
            _ = string.Format(format!, line.Args); // 佔位符編號越界會丟
        }
    }

    private static readonly string RepoRoot = FindRepoRoot();

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SmartFactory.MES.csproj"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("找不到 SmartFactory.MES.csproj");
    }
}
