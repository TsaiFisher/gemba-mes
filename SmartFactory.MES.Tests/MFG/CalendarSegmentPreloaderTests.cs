using SmartFactory.MES.Modules.MFG.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// CalendarSegmentPreloader：同步的 WorkingTimeWalker 搭配非同步日曆來源時，結果必須與「整段日曆都已在手」完全相同，
/// 且每一天只讀一次、走不完時 walker 自己的例外原樣傳出（不可被補讀迴圈吞掉或無限重跑）。
/// </summary>
public class CalendarSegmentPreloaderTests
{
    private static readonly IReadOnlyList<(int Start, int End)> Day = new[] { (480, 720), (780, 1020) };   // 8–12、13–17
    private static readonly IReadOnlyList<(int Start, int End)> Off = Array.Empty<(int, int)>();

    /// <summary>週末休息的日曆；記錄每一天被讀了幾次，並以 Task.Yield 確保是真的非同步完成。</summary>
    private sealed class FakeCalendar
    {
        public Dictionary<DateOnly, int> Reads { get; } = new();
        public Func<DateOnly, IReadOnlyList<(int Start, int End)>> Segments { get; init; } =
            d => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? Off : Day;

        public async Task<IReadOnlyList<(int Start, int End)>> LoadAsync(DateOnly d)
        {
            await Task.Yield();
            Reads[d] = Reads.GetValueOrDefault(d) + 1;
            return Segments(d);
        }
    }

    private static readonly DateTime Start = new(2026, 6, 1, 9, 0, 0, DateTimeKind.Utc);   // 週一

    [Fact]
    public async Task 正推_結果與日曆全部在手時相同_每天只讀一次()
    {
        var cal = new FakeCalendar();
        var cache = new Dictionary<DateOnly, IReadOnlyList<(int Start, int End)>>();
        const decimal minutes = 480m * 25;   // 25 個工作天 ≈ 5 週，必定跨過好幾段補讀

        var got = await CalendarSegmentPreloader.RunAsync(cache, cal.LoadAsync, step: 1,
            segs => WorkingTimeWalker.AddWorkingMinutes(Start, minutes, segs, downtimes: null, maxDays: 90));

        var expected = WorkingTimeWalker.AddWorkingMinutes(Start, minutes, cal.Segments, downtimes: null, maxDays: 90);
        Assert.Equal(expected, got);
        Assert.All(cal.Reads.Values, n => Assert.Equal(1, n));
        Assert.True(cal.Reads.Keys.Max() >= DateOnly.FromDateTime(expected), "需要的最後一天必須讀到");
    }

    [Fact]
    public async Task 倒推_往過去補讀_結果與日曆全部在手時相同()
    {
        var cal = new FakeCalendar();
        var cache = new Dictionary<DateOnly, IReadOnlyList<(int Start, int End)>>();
        var end = new DateTime(2026, 7, 15, 17, 0, 0, DateTimeKind.Utc);
        const decimal minutes = 480m * 20;

        var got = await CalendarSegmentPreloader.RunAsync(cache, cal.LoadAsync, step: -1,
            segs => WorkingTimeWalker.SubtractWorkingMinutes(end, minutes, segs));

        Assert.Equal(WorkingTimeWalker.SubtractWorkingMinutes(end, minutes, cal.Segments), got);
        Assert.All(cal.Reads.Values, n => Assert.Equal(1, n));
        Assert.True(cal.Reads.Keys.Max() <= DateOnly.FromDateTime(end), "倒推不該往未來讀");
    }

    [Fact]
    public async Task 共用快取_第二次計算不再讀已讀過的日子()
    {
        var cal = new FakeCalendar();
        var cache = new Dictionary<DateOnly, IReadOnlyList<(int Start, int End)>>();

        await CalendarSegmentPreloader.RunAsync(cache, cal.LoadAsync, 1,
            segs => WorkingTimeWalker.AddWorkingMinutes(Start, 480m * 5, segs));
        var readsAfterFirst = cal.Reads.Count;
        await CalendarSegmentPreloader.RunAsync(cache, cal.LoadAsync, 1,
            segs => WorkingTimeWalker.AddWorkingMinutes(Start, 480m * 3, segs));

        Assert.Equal(readsAfterFirst, cal.Reads.Count);
    }

    [Fact]
    public async Task 日曆涵蓋不足_walker的例外原樣傳出_呼叫端的catch照樣接得到()
    {
        // MrpEngine 以 catch (InvalidOperationException) 退回日數版：補讀用的內部訊號若被當成它，
        // 或補讀迴圈把 walker 的例外吞掉，結果都會靜默改變
        var cal = new FakeCalendar { Segments = _ => Off };
        var cache = new Dictionary<DateOnly, IReadOnlyList<(int Start, int End)>>();

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            CalendarSegmentPreloader.RunAsync(cache, cal.LoadAsync, -1,
                segs => WorkingTimeWalker.SubtractWorkingMinutes(Start, 60m, segs, maxDays: 30)));

        Assert.True(cal.Reads.Count >= 30 && cal.Reads.Count < 30 + CalendarSegmentPreloader.ChunkDays,
            $"讀了 {cal.Reads.Count} 天：應剛好涵蓋 walker 的 30 天上限（加最後一段補讀的零頭）");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task 方向只能是正負一(int step)
    {
        var cal = new FakeCalendar();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            CalendarSegmentPreloader.RunAsync(new Dictionary<DateOnly, IReadOnlyList<(int Start, int End)>>(),
                cal.LoadAsync, step, segs => 0));
    }
}
