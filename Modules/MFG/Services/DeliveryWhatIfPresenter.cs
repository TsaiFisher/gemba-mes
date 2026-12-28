using System.Globalization;
using System.Text.Json;
using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>一句模板說明：資源鍵＋引數（引數已是格式化好的字串或數字，畫面直接帶進 resx 格式字串）。</summary>
    public readonly record struct WhatIfTextLine(string Key, object[] Args)
    {
        public WhatIfTextLine(string key) : this(key, Array.Empty<object>()) { }
    }

    public enum WhatIfApplyKind { Overtime, Priority, Reassign, Outsource }

    /// <summary>
    /// 套用清單的一項（D6）：B3 不寫入任何資料，只告訴人該去哪個畫面改什麼。
    /// <list type="bullet">
    /// <item>Overtime：工作日曆的 (機台或生產線, 工作中心, 日期) 在原有加班之上再加 <c>Minutes</c> 分鐘。</item>
    /// <item>Priority：生產批優先序 <c>PriorityFrom</c> → <c>PriorityTo</c>。</item>
    /// <item>Reassign：系統沒有「解除鎖定」的畫面，改派派工到 <c>Machine</c>（同一份輸入下結果與解鎖相同）。</item>
    /// <item>Outsource：只提示由人評估，不連結任何建單動作。</item>
    /// </list>
    /// </summary>
    public readonly record struct WhatIfApplyItem(
        WhatIfApplyKind Kind,
        string? Resource = null, string? WorkCenter = null, DateOnly? Date = null, int Minutes = 0,
        string? DispatchId = null, string? Machine = null,
        int? PriorityFrom = null, int? PriorityTo = null, string? BatchId = null,
        string? WorkOrderId = null, int? OperationSeq = null, int Days = 0);

    /// <summary>甘特預覽送前端的結構（timelines-chart：群組＝工作中心、列＝機台、段＝派工或加班）。時刻不帶時區（前端當當地時間解析）。</summary>
    public sealed record WhatIfGanttSegment(string[] TimeRange, string Val, string? Batch, string? WorkOrder, int? Seq);
    public sealed record WhatIfGanttRow(string Label, IReadOnlyList<WhatIfGanttSegment> Data);
    public sealed record WhatIfGanttGroup(string Group, IReadOnlyList<WhatIfGanttRow> Data);

    /// <summary>試算結果畫面的一個方案。</summary>
    public sealed class DeliveryWhatIfPlanView(
        int number, WhatIfPlanResult plan, IReadOnlyList<WhatIfTextLine> lines, IReadOnlyList<WhatIfApplyItem> apply)
    {
        public int Number { get; } = number;
        public WhatIfPlanResult Plan { get; } = plan;
        public IReadOnlyList<WhatIfTextLine> Lines { get; } = lines;
        public IReadOnlyList<WhatIfApplyItem> Apply { get; } = apply;
    }

    /// <summary>試算結果畫面（唯讀）。屬性都沒有公開 setter：沒有任何表單繫結它。</summary>
    public sealed class DeliveryWhatIfDetailsVm(
        DeliveryWhatIfRun run, DeliveryWhatIfResult result, DeliveryWhatIfOptions options, bool isStale,
        IReadOnlyList<WhatIfTextLine> summary, IReadOnlyList<DeliveryWhatIfPlanView> plans)
    {
        public DeliveryWhatIfRun Run { get; } = run;
        public DeliveryWhatIfResult Result { get; } = result;
        public DeliveryWhatIfOptions Options { get; } = options;
        public bool IsStale { get; } = isStale;
        public IReadOnlyList<WhatIfTextLine> Summary { get; } = summary;
        public IReadOnlyList<DeliveryWhatIfPlanView> Plans { get; } = plans;
    }

    /// <summary>套用後比對畫面（D6，唯讀）。工作中心對照用來帶入工作日曆的篩選（§9 #4）。</summary>
    public sealed class DeliveryWhatIfCompareVm(
        DeliveryWhatIfRun run, WhatIfComparison comparison, IReadOnlyDictionary<string, string> resourceWorkCenter)
    {
        public DeliveryWhatIfRun Run { get; } = run;
        public WhatIfComparison Comparison { get; } = comparison;
        public IReadOnlyDictionary<string, string> ResourceWorkCenter { get; } = resourceWorkCenter;
    }

    /// <summary>
    /// 試算紀錄 → 畫面（D6 套用清單、D7 模板說明）。純函式：模板說明「永遠可用」，第 5 步的 AI 說明也以它為底。
    /// 時刻沿用排程引擎的框架（工廠當地牆鐘時刻），以 yyyy-MM-dd HH:mm 呈現；時間差以小時、一位小數。
    /// </summary>
    public static class DeliveryWhatIfPresenter
    {
        public static string Time(DateTime t) => t.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        public static decimal Hours(TimeSpan span) => Math.Round((decimal)span.TotalHours, 1, MidpointRounding.AwayFromZero);

        /// <param name="resourceWorkCenter">資源 → 工作中心（機台取所屬工作中心；未登錄線別的生產線即自己）。</param>
        public static DeliveryWhatIfDetailsVm Build(
            DeliveryWhatIfRun run, bool isStale, IReadOnlyDictionary<string, string> resourceWorkCenter)
        {
            var result = JsonSerializer.Deserialize<DeliveryWhatIfResult>(run.ResultJson, DeliveryWhatIfService.Json)
                         ?? throw new InvalidOperationException($"DeliveryWhatIfRun {run.RunId}: ResultJson");
            var options = JsonSerializer.Deserialize<DeliveryWhatIfOptions>(run.OptionsJson, DeliveryWhatIfService.Json)
                          ?? new DeliveryWhatIfOptions();
            var plans = result.Plans
                .Select((p, i) => new DeliveryWhatIfPlanView(i + 1, p, PlanLines(p, result.DueBy), ApplyItems(p, run.BatchId, resourceWorkCenter)))
                .ToList();
            return new DeliveryWhatIfDetailsVm(run, result, options, isStale, Summary(result), plans);
        }

        /// <summary>基準與結論（D7 模板）。</summary>
        public static IReadOnlyList<WhatIfTextLine> Summary(DeliveryWhatIfResult r)
        {
            var lines = new List<WhatIfTextLine>();
            var due = r.DueBy;
            if (r.Baseline.Completion is not { } c)
                lines.Add(new("TxtBaselineUnschedulable", new object[] { ScheduleFreshness.WindowDays }));
            else if (c <= due)
                lines.Add(new("TxtBaselineOnTime", new object[] { Time(c), Time(due), Hours(due - c) }));
            else
                lines.Add(new("TxtBaselineLate", new object[] { Time(c), Time(due), Hours(c - due) }));

            if (r.Baseline.Bottlenecks.FirstOrDefault() is { } b && !r.BaselineMeetsDue)
                lines.Add(b.Resource is { } res
                    ? new("TxtBottleneck", new object[] { res, Time(b.Start), Time(b.End), Hours(b.Wait) })
                    : new("TxtBottleneckOutsource", new object[] { b.WorkOrderId, b.OperationSeq, Time(b.Start), Time(b.End) }));

            if (r.BaselineMeetsDue)
            {
                if (r.Plans.Count == 0) lines.Add(new("TxtNoPlanNeeded"));
            }
            else if (r.Plans.Count == 0)
                lines.Add(new("TxtNoPlanAtAll"));
            else if (!r.Plans.Any(p => p.MeetsDue) && r.BestCompletion is { } best)
                lines.Add(new("TxtNoPlanMeets", new object[] { Time(best), Hours(best - due) }));

            if (r.PriorityLever == PriorityLeverState.RuleNotPriority)
                lines.Add(new("TxtPriorityRuleNotPriority"));
            if (!r.Exhaustive)
                lines.Add(new("TxtNotExhaustive", new object[] { r.Evaluations }));
            return lines;
        }

        /// <summary>一個方案的槓桿、結果與代價。</summary>
        public static IReadOnlyList<WhatIfTextLine> PlanLines(WhatIfPlanResult p, DateTime due)
        {
            var lines = new List<WhatIfTextLine>();
            if (p.Levers.Unlock && p.UnlockedDispatchIds.Count > 0)
                lines.Add(new("TxtPlanUnlock", new object[] { p.UnlockedDispatchIds.Count }));
            foreach (var g in (p.Levers.Overtime ?? Array.Empty<OvertimeGrant>()).GroupBy(g => g.Resource).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var days = string.Join(", ", g.OrderBy(x => x.Date).Select(x =>
                    $"{x.Date.ToString("MM-dd", CultureInfo.InvariantCulture)} +{Math.Round(x.Minutes / 60m, 1).ToString(CultureInfo.InvariantCulture)}h"));
                lines.Add(new("TxtPlanOvertime", new object[] { g.Key, days, Math.Round(g.Sum(x => x.Minutes) / 60m, 1) }));
            }
            if (p.Levers.Priority is { } to)
                lines.Add(new("TxtPlanPriority", new object[] { p.PriorityFrom ?? 0, to }));
            foreach (var o in p.Levers.Outsource ?? Array.Empty<OutsourceTrial>())
                lines.Add(new("TxtPlanOutsource", new object[] { o.WorkOrderId, o.OperationSeq, o.Days }));

            if (p.Outcome.Completion is not { } c)
                lines.Add(new("TxtPlanResultUnschedulable"));
            else if (p.MeetsDue)
                lines.Add(new("TxtPlanResultMeets", new object[] { Time(c), Hours(due - c) }));
            else
                lines.Add(new("TxtPlanResultLate", new object[] { Time(c), Hours(c - due) }));

            if (p.Affected.Count == 0)
                lines.Add(new("TxtNoAffected"));
            foreach (var a in p.Affected)
            {
                if (a.PlanEnd is null)
                    lines.Add(new("TxtAffectedUnschedulable", new object[] { a.BatchId }));
                else if (a.BecameLate)
                    lines.Add(new("TxtAffectedLate", new object[] { a.BatchId, Hours(a.Delay ?? TimeSpan.Zero), a.PlannedEnd is { } pe ? Time(pe) : "" }));
                else
                    lines.Add(new("TxtAffected", new object[] { a.BatchId, Hours(a.Delay ?? TimeSpan.Zero) }));
            }
            return lines;
        }

        /// <summary>
        /// 甘特預覽：依工作中心分組、機台分列；加班另成一列（「機台＋後綴」），才不會和派工疊在同一條上看不出來。
        /// 委外（沒有機台）集中在一個群組。時刻格式與排程甘特相同（yyyy-MM-ddTHH:mm:ss、不帶 Z，見 ScheduleController.GanttData）。
        /// </summary>
        public static IReadOnlyList<WhatIfGanttGroup> GanttGroups(
            IReadOnlyList<WhatIfGanttBar> bars, string outsourceLabel, string overtimeRowSuffix)
        {
            static string Iso(DateTime t) => t.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
            return bars
                .GroupBy(b => b.Resource is null ? outsourceLabel : b.WorkCenter ?? b.Resource)
                .Select(g => new WhatIfGanttGroup(g.Key, g
                    .GroupBy(b => b.Resource is null ? outsourceLabel
                                  : b.Category == WhatIfGanttCategory.Overtime ? b.Resource + overtimeRowSuffix
                                  : b.Resource)
                    .Select(r => new WhatIfGanttRow(r.Key, r
                        .Select(b => new WhatIfGanttSegment(new[] { Iso(b.Start), Iso(b.End) }, b.Category, b.BatchId, b.WorkOrderId, b.OperationSeq))
                        .ToList()))
                    .ToList()))
                .ToList();
        }

        /// <summary>套用清單（D6）。工作日曆一律帶入工作中心（§9 #4：只填機台的日曆排程讀不到）。</summary>
        public static IReadOnlyList<WhatIfApplyItem> ApplyItems(
            WhatIfPlanResult p, string batchId, IReadOnlyDictionary<string, string> resourceWorkCenter)
        {
            var items = new List<WhatIfApplyItem>();
            foreach (var g in (p.Levers.Overtime ?? Array.Empty<OvertimeGrant>()).OrderBy(g => g.Resource, StringComparer.Ordinal).ThenBy(g => g.Date))
                items.Add(new(WhatIfApplyKind.Overtime, Resource: g.Resource,
                              WorkCenter: resourceWorkCenter.GetValueOrDefault(g.Resource), Date: g.Date, Minutes: g.Minutes));
            if (p.Levers.Priority is { } to)
                items.Add(new(WhatIfApplyKind.Priority, PriorityFrom: p.PriorityFrom, PriorityTo: to, BatchId: batchId));
            foreach (var id in p.UnlockedDispatchIds)
                items.Add(new(WhatIfApplyKind.Reassign, DispatchId: id, Machine: p.UnlockedTo?.GetValueOrDefault(id)));
            foreach (var o in p.Levers.Outsource ?? Array.Empty<OutsourceTrial>())
                items.Add(new(WhatIfApplyKind.Outsource, WorkOrderId: o.WorkOrderId, OperationSeq: o.OperationSeq, Days: o.Days));
            return items;
        }
    }
}
