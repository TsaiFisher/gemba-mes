namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// 正式排程相對於試算的狀態（套用後比對，delivery-whatif-b3.md D6）。
    /// 比對的是資料庫裡目前的派工時段，只有試算之後重跑過排程、且之後沒有新異動，那些時段才反映套用結果。
    /// </summary>
    public enum WhatIfScheduleState
    {
        /// <summary>試算之後重跑過排程，且之後沒有會讓排程過時的異動：完工可以比。</summary>
        Fresh,
        /// <summary>試算之後還沒重跑過排程。</summary>
        NotRerun,
        /// <summary>重跑過，但之後又有異動（例如套用清單做完了還沒重排）。</summary>
        Stale,
    }

    /// <summary>套用清單一項目前的狀態。</summary>
    public enum WhatIfItemState
    {
        Done,
        NotDone,
        /// <summary>加班日期已過（不在目前排程視窗），不再檢查。</summary>
        Past,
        /// <summary>查不到可比的資料（舊紀錄沒存加班時窗、派工已不存在、日曆讀不到）。</summary>
        Unknown,
        /// <summary>委外：由人評估，系統不檢查。</summary>
        Manual,
    }

    /// <summary>某批目前在正式排程上的預估完工。</summary>
    public enum WhatIfActualState
    {
        Scheduled,
        /// <summary>有派工排不進（待排）。</summary>
        Unschedulable,
        /// <summary>已沒有未完工的派工（做完、取消或工單已結）。</summary>
        Finished,
    }

    public readonly record struct WhatIfActual(WhatIfActualState State, DateTime? End);

    /// <summary>一批的「方案預估」對「目前排程」。<paramref name="Predicted"/> 為 null＝方案中排不進。</summary>
    public sealed record WhatIfBatchCompare(string BatchId, DateTime? Predicted, WhatIfActual Actual, DateTime? DueBy)
    {
        /// <summary>目前排程比方案晚多少（負數＝提早）；任一邊沒有時刻時為 null。</summary>
        public TimeSpan? Difference => Actual is { State: WhatIfActualState.Scheduled, End: { } a } && Predicted is { } p ? a - p : null;

        public bool Matches => Predicted is { } p
            ? Actual is { State: WhatIfActualState.Scheduled, End: { } a } && a == p
            : Actual.State == WhatIfActualState.Unschedulable;

        /// <summary>目前排程是否趕得上這批的交期（目標批＝試算的目標交期、別批＝它的計畫完工）。</summary>
        public bool? ActualMeetsDue => DueBy is not { } due ? null
            : Actual.State switch
            {
                WhatIfActualState.Scheduled => Actual.End <= due,
                WhatIfActualState.Unschedulable => false,
                _ => null,
            };
    }

    /// <summary>
    /// 套用清單一項與它的目前狀態。欄位依種類使用：加班（資源、日期、分鐘、時窗結束）、
    /// 優先序（方案值、目前值）、改派（派工、方案機台、目前機台）、委外（工單、工序、天數）。
    /// </summary>
    public sealed record WhatIfItemCompare(
        WhatIfApplyKind Kind, WhatIfItemState State,
        string? Resource = null, DateOnly? Date = null, int? Minutes = null, DateTime? OvertimeUntil = null, DateTime? CurrentDayEnd = null,
        int? PriorityTo = null, int? CurrentPriority = null,
        string? DispatchId = null, string? Machine = null, string? CurrentMachine = null,
        string? WorkOrderId = null, int? OperationSeq = null, int? Days = null);

    public enum WhatIfCompareStatus { Ok, NoPlan }

    public sealed record WhatIfComparison(
        WhatIfCompareStatus Status,
        int PlanNumber,
        WhatIfScheduleState Schedule,
        // 最近一次正式排程的時間（UTC）；從未排過時為 null
        DateTime? LastRunAt,
        WhatIfBatchCompare? Target,
        IReadOnlyList<WhatIfBatchCompare> Affected,
        IReadOnlyList<WhatIfItemCompare> Items)
    {
        public static WhatIfComparison NoPlan(int plan) =>
            new(WhatIfCompareStatus.NoPlan, plan, WhatIfScheduleState.NotRerun, null, null,
                Array.Empty<WhatIfBatchCompare>(), Array.Empty<WhatIfItemCompare>());

        /// <summary>完工可以比、且目標批與每一批受影響的批都與方案相同。</summary>
        public bool Consistent => Schedule == WhatIfScheduleState.Fresh && Target is { Matches: true } && Affected.All(a => a.Matches);

        /// <summary>系統檢查得到的項目都做了（委外、已過、查不到的不算）。</summary>
        public bool AllCheckableDone => Items.All(i => i.State is not WhatIfItemState.NotDone);
    }

    /// <summary>
    /// 從目前資料組出比對結果（純函式，D6）。服務只負責撈「事實」：每批目前完工、目標批目前優先序、
    /// 改派派工目前的機台、加班那天目前日曆最後一段結束。
    /// </summary>
    public static class DeliveryWhatIfComparer
    {
        /// <param name="dayEnds">(資源, 日期) → 目前日曆那天最後一段結束；值為 null＝那天沒有時段；鍵不存在＝讀不到（Unknown）。</param>
        /// <param name="machines">改派派工 → 目前機台；鍵不存在＝派工已不存在（Unknown）。</param>
        public static WhatIfComparison Compare(
            int planNumber, WhatIfPlanResult plan, string batchId, DateTime dueBy,
            WhatIfScheduleState schedule, DateTime? lastRunAt,
            IReadOnlyDictionary<string, WhatIfActual> actualEnds,
            int? currentPriority,
            IReadOnlyDictionary<string, string?> machines,
            IReadOnlyDictionary<(string Resource, DateOnly Date), DateTime?> dayEnds,
            DateOnly today)
        {
            WhatIfActual Actual(string id) => actualEnds.TryGetValue(id, out var a) ? a : new WhatIfActual(WhatIfActualState.Finished, null);

            var target = new WhatIfBatchCompare(batchId, plan.Outcome.Completion, Actual(batchId), dueBy);
            var affected = plan.Affected
                .Select(a => new WhatIfBatchCompare(a.BatchId, a.PlanEnd, Actual(a.BatchId), a.PlannedEnd))
                .ToList();

            var items = new List<WhatIfItemCompare>();
            var windows = plan.OvertimeWindows?.ToDictionary(w => (w.Resource, w.Date));
            foreach (var g in (plan.Levers.Overtime ?? Array.Empty<OvertimeGrant>())
                         .GroupBy(x => (x.Resource, x.Date))
                         .OrderBy(x => x.Key.Resource, StringComparer.Ordinal).ThenBy(x => x.Key.Date))
            {
                var minutes = g.Sum(x => x.Minutes);
                var until = windows?.GetValueOrDefault(g.Key)?.End;
                var hasDay = dayEnds.TryGetValue(g.Key, out var dayEnd);
                var state = g.Key.Date < today ? WhatIfItemState.Past
                    : until is not { } u || !hasDay ? WhatIfItemState.Unknown
                    : dayEnd is { } e && e >= u ? WhatIfItemState.Done
                    : WhatIfItemState.NotDone;
                items.Add(new WhatIfItemCompare(WhatIfApplyKind.Overtime, state,
                    Resource: g.Key.Resource, Date: g.Key.Date, Minutes: minutes, OvertimeUntil: until, CurrentDayEnd: hasDay ? dayEnd : null));
            }

            if (plan.Levers.Priority is { } to)
                items.Add(new WhatIfItemCompare(WhatIfApplyKind.Priority,
                    currentPriority is not { } cur ? WhatIfItemState.Unknown : cur == to ? WhatIfItemState.Done : WhatIfItemState.NotDone,
                    PriorityTo: to, CurrentPriority: currentPriority));

            foreach (var id in plan.UnlockedDispatchIds)
            {
                var expected = plan.UnlockedTo?.GetValueOrDefault(id);
                var found = machines.TryGetValue(id, out var current);
                var state = !found || expected == null ? WhatIfItemState.Unknown
                    : string.Equals(current, expected, StringComparison.Ordinal) ? WhatIfItemState.Done
                    : WhatIfItemState.NotDone;
                items.Add(new WhatIfItemCompare(WhatIfApplyKind.Reassign, state, DispatchId: id, Machine: expected, CurrentMachine: current));
            }

            foreach (var o in plan.Levers.Outsource ?? Array.Empty<OutsourceTrial>())
                items.Add(new WhatIfItemCompare(WhatIfApplyKind.Outsource, WhatIfItemState.Manual,
                    WorkOrderId: o.WorkOrderId, OperationSeq: o.OperationSeq, Days: o.Days));

            return new WhatIfComparison(WhatIfCompareStatus.Ok, planNumber, schedule, lastRunAt, target, affected, items);
        }
    }
}
