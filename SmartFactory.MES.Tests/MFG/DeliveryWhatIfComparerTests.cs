using SmartFactory.MES.Modules.MFG.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 套用後比對（delivery-whatif-b3.md D6，第 4 步）的純函式：方案預估對目前排程、套用清單每項目前的狀態。
/// 撈資料的部分在 <see cref="DeliveryWhatIfServiceTests"/>（含照方案改資料、跑正式排程後比對一致）。
/// </summary>
public class DeliveryWhatIfComparerTests
{
    private static readonly DateOnly Mon = new(2026, 6, 15);
    private static DateTime At(int day, int hour) => Mon.ToDateTime(TimeOnly.MinValue).AddDays(day).AddHours(hour);
    private static readonly DateTime Due = At(2, 17);

    private static WhatIfPlanResult Plan(
        WhatIfLevers? levers = null, DateTime? completion = null, IReadOnlyList<AffectedBatch>? affected = null,
        IReadOnlyList<string>? unlocked = null, IReadOnlyDictionary<string, string?>? unlockedTo = null,
        IReadOnlyList<OvertimeWindow>? windows = null) =>
        new(WhatIfPlanKind.Combined, levers ?? WhatIfLevers.None,
            new BatchOutcome(completion ?? At(1, 12), Array.Empty<CriticalStep>(), Array.Empty<CriticalStep>()),
            true, levers?.Priority != null ? 50 : null, unlocked ?? Array.Empty<string>(),
            affected ?? Array.Empty<AffectedBatch>(), unlockedTo, windows);

    private static WhatIfActual Sched(DateTime end) => new(WhatIfActualState.Scheduled, end);

    private static WhatIfComparison Compare(
        WhatIfPlanResult plan, WhatIfScheduleState schedule = WhatIfScheduleState.Fresh,
        Dictionary<string, WhatIfActual>? actual = null, int? priority = null,
        Dictionary<string, string?>? machines = null,
        Dictionary<(string, DateOnly), DateTime?>? dayEnds = null, DateOnly? today = null) =>
        DeliveryWhatIfComparer.Compare(1, plan, "T", Due, schedule, At(0, 7),
            actual ?? new Dictionary<string, WhatIfActual> { ["T"] = Sched(At(1, 12)) },
            priority, machines ?? new(), dayEnds ?? new(), today ?? Mon);

    // ── 完工 ────────────────────────────────────────────────

    [Fact]
    public void 目標批與受影響批都與方案相同_一致()
    {
        var plan = Plan(affected: new[]
        {
            new AffectedBatch("C", At(0, 17), At(1, 17), At(5, 17), false),
            new AffectedBatch("D", At(0, 12), null, At(5, 17), true),       // 方案中排不進
        });
        var c = Compare(plan, actual: new()
        {
            ["T"] = Sched(At(1, 12)),
            ["C"] = Sched(At(1, 17)),
            ["D"] = new(WhatIfActualState.Unschedulable, null),
        });

        Assert.True(c.Consistent);
        Assert.Equal(new[] { "C", "D" }, c.Affected.Select(a => a.BatchId));
        Assert.All(c.Affected, a => Assert.True(a.Matches));
        Assert.Equal(TimeSpan.Zero, c.Target!.Difference);
        Assert.True(c.Target.ActualMeetsDue);
    }

    [Fact]
    public void 目標批晚於方案_不一致_差異為正_趕不上交期()
    {
        var c = Compare(Plan(), actual: new() { ["T"] = Sched(At(2, 19)) });

        Assert.False(c.Consistent);
        Assert.False(c.Target!.Matches);
        Assert.Equal(TimeSpan.FromHours(31), c.Target.Difference);
        Assert.False(c.Target.ActualMeetsDue);
    }

    [Fact]
    public void 受影響批不同也算不一致()
    {
        var plan = Plan(affected: new[] { new AffectedBatch("C", At(0, 17), At(1, 17), At(5, 17), false) });
        var c = Compare(plan, actual: new() { ["T"] = Sched(At(1, 12)), ["C"] = Sched(At(1, 16)) });

        Assert.True(c.Target!.Matches);
        Assert.False(c.Consistent);
        Assert.Equal(TimeSpan.FromHours(-1), c.Affected.Single().Difference);
    }

    [Theory]
    [InlineData(WhatIfScheduleState.NotRerun)]
    [InlineData(WhatIfScheduleState.Stale)]
    public void 排程沒有重跑或之後又有異動_完工相同也不算一致(WhatIfScheduleState schedule)
    {
        var c = Compare(Plan(), schedule);
        Assert.True(c.Target!.Matches);
        Assert.False(c.Consistent);
    }

    [Fact]
    public void 目前沒有派工資料的批_視為已做完_不與方案相同()
    {
        var c = Compare(Plan(), actual: new());
        Assert.Equal(WhatIfActualState.Finished, c.Target!.Actual.State);
        Assert.False(c.Target.Matches);
        Assert.Null(c.Target.Difference);
        Assert.Null(c.Target.ActualMeetsDue);
    }

    [Fact]
    public void 方案排不進_目前排得進_不相同()
    {
        var plan = Plan(affected: new[] { new AffectedBatch("C", At(0, 17), null, At(5, 17), true) });
        var c = Compare(plan, actual: new() { ["T"] = Sched(At(1, 12)), ["C"] = Sched(At(3, 17)) });
        Assert.False(c.Affected.Single().Matches);
        Assert.False(c.Consistent);
    }

    [Fact]
    public void 剛好在交期完工算趕上()
    {
        var c = Compare(Plan(completion: Due), actual: new() { ["T"] = Sched(Due) });
        Assert.True(c.Target!.ActualMeetsDue);
    }

    [Fact]
    public void 方案排得進_目前排不進_不相同也不算趕上()
    {
        var c = Compare(Plan(), actual: new() { ["T"] = new(WhatIfActualState.Unschedulable, null) });
        Assert.False(c.Target!.Matches);
        Assert.False(c.Target.ActualMeetsDue);
    }

    // ── 套用清單 ────────────────────────────────────────────

    [Fact]
    public void 加班_日曆排到時窗結束才算已做_日期已過不查_沒記時窗或讀不到算無法判斷()
    {
        var levers = new WhatIfLevers(Overtime: new[]
        {
            new OvertimeGrant("A1", Mon, 60), new OvertimeGrant("A1", Mon, 60),      // 同一天兩筆合計
            new OvertimeGrant("A1", Mon.AddDays(1), 120),
            new OvertimeGrant("A2", Mon.AddDays(2), 60),
            new OvertimeGrant("B1", Mon.AddDays(-1), 60),
            new OvertimeGrant("B2", Mon.AddDays(3), 60),
        });
        var windows = new[]
        {
            new OvertimeWindow("A1", Mon, At(0, 17), At(0, 19)),
            new OvertimeWindow("A1", Mon.AddDays(1), At(1, 17), At(1, 19)),
            new OvertimeWindow("A2", Mon.AddDays(2), At(2, 17), At(2, 18)),
            new OvertimeWindow("B1", Mon.AddDays(-1), At(-1, 17), At(-1, 18)),
            new OvertimeWindow("B2", Mon.AddDays(3), At(3, 17), At(3, 18)),
        };
        var dayEnds = new Dictionary<(string, DateOnly), DateTime?>
        {
            [("A1", Mon)] = At(0, 19),                  // 剛好排到
            [("A1", Mon.AddDays(1))] = At(1, 18),       // 只加了 1 小時
            [("A2", Mon.AddDays(2))] = null,            // 那天沒有時段
            // B2 讀不到（不在目前排程視窗）
        };

        var items = Compare(Plan(levers, windows: windows), dayEnds: dayEnds).Items;

        Assert.Equal(new[]
        {
            ("A1", Mon, 120, WhatIfItemState.Done),
            ("A1", Mon.AddDays(1), 120, WhatIfItemState.NotDone),
            ("A2", Mon.AddDays(2), 60, WhatIfItemState.NotDone),
            ("B1", Mon.AddDays(-1), 60, WhatIfItemState.Past),
            ("B2", Mon.AddDays(3), 60, WhatIfItemState.Unknown),
        }, items.Select(i => (i.Resource!, i.Date!.Value, i.Minutes!.Value, i.State)));
        Assert.Equal((At(1, 19), At(1, 18)), (items[1].OvertimeUntil!.Value, items[1].CurrentDayEnd!.Value));

        // 較舊的紀錄沒有記下時窗：今天之後的都無法判斷
        var legacy = Compare(Plan(levers), dayEnds: dayEnds).Items;
        Assert.All(legacy.Where(i => i.Date >= Mon), i => Assert.Equal(WhatIfItemState.Unknown, i.State));
    }

    [Theory]
    [InlineData(20, WhatIfItemState.Done)]
    [InlineData(50, WhatIfItemState.NotDone)]
    [InlineData(10, WhatIfItemState.NotDone)]
    [InlineData(null, WhatIfItemState.Unknown)]
    public void 優先序_目前等於方案值才算已做(int? current, WhatIfItemState expected)
    {
        var item = Compare(Plan(new WhatIfLevers(Priority: 20)), priority: current).Items.Single();
        Assert.Equal((WhatIfApplyKind.Priority, expected, 20, current), (item.Kind, item.State, item.PriorityTo!.Value, item.CurrentPriority));
    }

    [Fact]
    public void 改派_目前機台等於方案機台才算已做_派工不見或方案沒排到算無法判斷()
    {
        var plan = Plan(new WhatIfLevers(Unlock: true), unlocked: new[] { "D1", "D2", "D3", "D4" },
            unlockedTo: new Dictionary<string, string?> { ["D1"] = "A2", ["D2"] = "A2", ["D3"] = "A2", ["D4"] = null });
        var machines = new Dictionary<string, string?> { ["D1"] = "A2", ["D2"] = "A1", ["D4"] = "A1" };

        var items = Compare(plan, machines: machines).Items;

        Assert.Equal(new[]
        {
            ("D1", WhatIfItemState.Done, (string?)"A2"),
            ("D2", WhatIfItemState.NotDone, "A1"),
            ("D3", WhatIfItemState.Unknown, null),
            ("D4", WhatIfItemState.Unknown, "A1"),
        }, items.Select(i => (i.DispatchId!, i.State, i.CurrentMachine)));
    }

    [Fact]
    public void 委外由人評估_不擋全部已做_清單順序同套用清單()
    {
        var levers = new WhatIfLevers(Priority: 20, Overtime: new[] { new OvertimeGrant("A1", Mon, 60) },
                                      Outsource: new[] { new OutsourceTrial("W1", 20, 3) }, Unlock: true);
        var plan = Plan(levers, unlocked: new[] { "D1" }, unlockedTo: new Dictionary<string, string?> { ["D1"] = "A2" },
                        windows: new[] { new OvertimeWindow("A1", Mon, At(0, 17), At(0, 18)) });

        var c = Compare(plan, priority: 20, machines: new() { ["D1"] = "A2" },
                        dayEnds: new() { [("A1", Mon)] = At(0, 18) });

        Assert.Equal(new[] { WhatIfApplyKind.Overtime, WhatIfApplyKind.Priority, WhatIfApplyKind.Reassign, WhatIfApplyKind.Outsource },
                     c.Items.Select(i => i.Kind));
        Assert.Equal(WhatIfItemState.Manual, c.Items[^1].State);
        Assert.Equal(("W1", 20, 3), (c.Items[^1].WorkOrderId!, c.Items[^1].OperationSeq!.Value, c.Items[^1].Days!.Value));
        Assert.True(c.AllCheckableDone);

        var notYet = Compare(plan, priority: 50, machines: new() { ["D1"] = "A2" }, dayEnds: new() { [("A1", Mon)] = At(0, 18) });
        Assert.False(notYet.AllCheckableDone);
    }
}
