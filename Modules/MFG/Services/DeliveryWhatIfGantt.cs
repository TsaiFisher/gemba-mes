using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>甘特預覽能不能畫（delivery-whatif-b3.md §4「方案甘特預覽」）。</summary>
    public enum WhatIfGanttStatus
    {
        Ok,
        /// <summary>試算之後資料有變動：重播出來的已不是當時的方案。</summary>
        Stale,
        /// <summary>重播的目標批完工與紀錄不同（理論上不該發生；發生就不畫，避免畫出與說明不符的圖）。</summary>
        Mismatch,
        /// <summary>紀錄沒有規劃用的 today（第 3 步之三以前的紀錄）。</summary>
        Legacy,
        /// <summary>沒有這個方案編號。</summary>
        NoPlan,
    }

    /// <summary>甘特橫條的著色分類（timelines-chart 只有 val 一個顏色通道）。</summary>
    public static class WhatIfGanttCategory
    {
        public const string Target = "target";
        public const string Affected = "affected";
        public const string Other = "other";
        public const string Overtime = "overtime";
    }

    /// <summary>
    /// 一條甘特橫條。<paramref name="Resource"/>＝機台，或未登錄線別之生產線的工作中心代碼；null＝委外（沒有機台）。
    /// 起訖沿用排程框架：工廠當地牆鐘時刻。
    /// </summary>
    public sealed record WhatIfGanttBar(
        string? Resource, string? WorkCenter, string Category, DateTime Start, DateTime End,
        string? BatchId = null, string? WorkOrderId = null, int? OperationSeq = null, string? DispatchId = null);

    public sealed record WhatIfGanttPreview(WhatIfGanttStatus Status, IReadOnlyList<WhatIfGanttBar> Bars)
    {
        public static WhatIfGanttPreview Of(WhatIfGanttStatus status) => new(status, Array.Empty<WhatIfGanttBar>());
    }

    /// <summary>
    /// 方案甘特預覽的資料（純函式）。範圍只取「目標批用到的資源、受影響批用到的資源、方案加班的資源」——
    /// 整廠全畫看不到重點；這些資源上的其他批照畫（灰），才看得出目標批是排在誰後面。
    /// </summary>
    public static class DeliveryWhatIfGantt
    {
        public static IReadOnlyList<WhatIfGanttBar> Build(
            DeliveryWhatIfInput input, ScheduleSnapshot snapshot, SchedulePlan plan,
            string targetBatch, IReadOnlySet<string> affected, IReadOnlyList<OvertimeGrant> overtime)
        {
            var info = new Dictionary<string, (string Batch, string WorkOrder, int Seq, string? WorkCenter)>(StringComparer.Ordinal);
            foreach (var w in snapshot.WorkOrders)
                foreach (var o in w.Operations)
                    foreach (var d in o.Dispatches)
                        info[d.DispatchId] = (w.ProductionBatchId, w.WorkOrderId, o.OperationSeq, o.WorkCenterId);

            string Category(string batch) =>
                batch == targetBatch ? WhatIfGanttCategory.Target
                : affected.Contains(batch) ? WhatIfGanttCategory.Affected
                : WhatIfGanttCategory.Other;

            var slots = plan.Dispatches
                .Where(kv => kv.Value.ScheduledStart is not null && kv.Value.ScheduledEnd is not null
                          && kv.Value.Status is not (DispatchStatus.Closed or DispatchStatus.Cancelled or DispatchStatus.Pending)
                          && info.ContainsKey(kv.Key))
                .Select(kv => (Id: kv.Key, P: kv.Value, I: info[kv.Key]))
                .ToList();

            var resources = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in slots)
                if (s.P.MachineCode is { } m && Category(s.I.Batch) != WhatIfGanttCategory.Other) resources.Add(m);
            foreach (var g in overtime) resources.Add(g.Resource);

            var resourceWc = snapshot.Machines
                .GroupBy(m => m.MachineCode, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => (string?)g.First().WorkCenterCode, StringComparer.Ordinal);
            foreach (var wc in snapshot.ProductionLineWcs) resourceWc.TryAdd(wc, wc);

            var bars = new List<WhatIfGanttBar>();
            foreach (var s in slots)
            {
                var cat = Category(s.I.Batch);
                var onResource = s.P.MachineCode is { } m && resources.Contains(m);
                var outsourceOfInterest = s.P.MachineCode is null && cat != WhatIfGanttCategory.Other;
                if (!onResource && !outsourceOfInterest) continue;
                bars.Add(new WhatIfGanttBar(s.P.MachineCode, s.I.WorkCenter, cat, s.P.ScheduledStart!.Value, s.P.ScheduledEnd!.Value,
                                            s.I.Batch, s.I.WorkOrder, s.I.Seq, s.Id));
            }
            foreach (var w in DeliveryWhatIfPlanner.OvertimeWindows(input, overtime))
                bars.Add(new WhatIfGanttBar(w.Resource, resourceWc.GetValueOrDefault(w.Resource), WhatIfGanttCategory.Overtime, w.Start, w.End));

            return bars
                .OrderBy(b => b.WorkCenter ?? "\uffff", StringComparer.Ordinal)
                .ThenBy(b => b.Resource ?? "\uffff", StringComparer.Ordinal)
                .ThenBy(b => b.Start)
                .ToList();
        }
    }
}
