using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// 交期試算（B3，delivery-whatif-b3.md D2–D4）：在同一份排程輸入快照上套用槓桿、整廠重新規劃、比較結果。
    ///
    /// <para><b>全部是純函式</b>：不碰資料庫、不修改輸入快照（槓桿一律產生新的快照，只複製目標批的工單）。
    /// 每試一次就是呼叫一次 <see cref="SchedulingEngine.Plan"/>——與正式排程同一份程式碼，
    /// 所以方案的預估完工等於「照方案改完資料、按執行排程」的結果（見 §6 一致性測試）。</para>
    ///
    /// <para>搜尋是確定性的啟發式（D3）：同一份輸入、同一組設定，結果相同；不保證最少代價。</para>
    /// </summary>
    public static class DeliveryWhatIfPlanner
    {
        // ── 槓桿（D2）──────────────────────────────────────────────────────────

        /// <summary>
        /// 把一組槓桿套到快照上，回傳新的快照（原快照不變）。槓桿超出界限時拋 <see cref="DeliveryWhatIfInputException"/>：
        /// 優先序低於 1、加班落在沒有班別的日子或超過班制上限、委外天數不是正整數或工序不屬於目標批／已開工。
        /// </summary>
        public static ScheduleSnapshot ApplyLevers(DeliveryWhatIfInput input, string batchId, WhatIfLevers levers)
        {
            var s = input.Snapshot;
            var targetWos = s.WorkOrders.Where(w => w.ProductionBatchId == batchId).ToList();
            if (targetWos.Count == 0)
                throw new DeliveryWhatIfInputException(DeliveryWhatIfInputException.BatchNotFound, batchId);

            if (levers.Priority is { } p)
            {
                if (p < 1) throw new DeliveryWhatIfInputException(DeliveryWhatIfInputException.PriorityBelowOne, p.ToString());
                var bp = new Dictionary<string, int>(s.BatchPriority, StringComparer.Ordinal) { [batchId] = p };
                s = s with { BatchPriority = bp };
            }

            var outsource = ValidateOutsource(targetWos, levers.Outsource);
            if (levers.Unlock || outsource.Count > 0)
            {
                var replaced = targetWos.ToDictionary(w => w.WorkOrderId, w => CloneWorkOrder(w, levers.Unlock, outsource));
                s = s with
                {
                    WorkOrders = s.WorkOrders.Select(w => replaced.TryGetValue(w.WorkOrderId, out var c) ? c : w).ToList(),
                };
            }

            if (levers.Overtime is { Count: > 0 } overtime)
                s = s with { Calendar = s.Calendar.WithSegments(BuildOvertimeSegments(input, overtime)) };

            return s;
        }

        private static Dictionary<(string WorkOrderId, int OperationSeq), int> ValidateOutsource(
            IReadOnlyList<WorkOrder> targetWos, IReadOnlyList<OutsourceTrial>? trials)
        {
            var map = new Dictionary<(string, int), int>();
            foreach (var t in trials ?? Array.Empty<OutsourceTrial>())
            {
                if (t.Days < 1)
                    throw new DeliveryWhatIfInputException(DeliveryWhatIfInputException.OutsourceDays, t.Days.ToString());
                var op = targetWos.Where(w => w.WorkOrderId == t.WorkOrderId)
                                  .SelectMany(w => w.Operations).FirstOrDefault(o => o.OperationSeq == t.OperationSeq);
                if (op == null)
                    throw new DeliveryWhatIfInputException(DeliveryWhatIfInputException.OutsourceNotInBatch, $"{t.WorkOrderId}/{t.OperationSeq}");
                // 已開工（或已完工）的工序不能改委外：要動的是還沒排定生產的量
                var live = op.Dispatches.Where(d => d.Status != DispatchStatus.Cancelled).ToList();
                if (live.Count == 0 || live.Any(d => !SchedulingEngine.ReschedulableStatuses.Contains(d.Status)))
                    throw new DeliveryWhatIfInputException(DeliveryWhatIfInputException.OutsourceNotPending, $"{t.WorkOrderId}/{t.OperationSeq}");
                map[(t.WorkOrderId, t.OperationSeq)] = t.Days;
            }
            return map;
        }

        private static WorkOrder CloneWorkOrder(
            WorkOrder wo, bool unlock, IReadOnlyDictionary<(string WorkOrderId, int OperationSeq), int> outsource)
        {
            var c = ShallowCopy(wo);
            c.Operations = wo.Operations.Select(op =>
            {
                var oc = ShallowCopy(op);
                oc.WorkOrder = c;
                if (outsource.TryGetValue((wo.WorkOrderId, op.OperationSeq), out var days))
                {
                    // 委外以 BatchQty 當工作天數（mfg-domain.md §7.3）；移轉方式自動退回整批
                    oc.IsOutsource = true;
                    oc.BatchQty = days;
                }
                oc.Dispatches = op.Dispatches.Select(d =>
                {
                    var dc = ShallowCopy(d);
                    if (unlock && SchedulingEngine.ReschedulableStatuses.Contains(d.Status)) dc.IsMachineLocked = false;
                    return dc;
                }).ToList();
                return oc;
            }).ToList();
            return c;
        }

        private static readonly ConcurrentDictionary<Type, PropertyInfo[]> CopyableProps = new();

        /// <summary>淺複製實體的所有可讀寫公開屬性（導覽屬性複製參考；需要換掉的由呼叫端改指）。</summary>
        private static T ShallowCopy<T>(T src) where T : class, new()
        {
            var props = CopyableProps.GetOrAdd(typeof(T), t => t
                .GetProperties(BindingFlags.Public | BindingFlags.Instance)
                .Where(p => p.CanRead && p.SetMethod is { IsPublic: true } && p.GetIndexParameters().Length == 0)
                .ToArray());
            var dst = new T();
            foreach (var p in props) p.SetValue(dst, p.GetValue(src));
            return dst;
        }

        /// <summary>
        /// 資源代碼 → 排程引擎查日曆用的鍵與工作中心。機台：(機台, 所屬工作中心)；未登錄線別的生產線：(null, 工作中心)。
        /// 其他（委外、不在可排機台清單）回 null。
        /// </summary>
        private static (string? Machine, string? WorkCenter)? ResolveResource(ScheduleSnapshot s, string resource)
        {
            var m = s.Machines.FirstOrDefault(x => x.MachineCode == resource);
            if (m != null) return (m.MachineCode, m.WorkCenterCode);
            if (s.ProductionLineWcs.Contains(resource) && !s.LineRegisteredWcs.Contains(resource)) return (null, resource);
            return null;
        }

        private static IReadOnlyList<WorkCalendarSegmentBuilder.Segment> DaySegments(ScheduleSnapshot s, (string? Machine, string? WorkCenter) key, DateOnly date) =>
            s.Calendar.GetSegments(key.Machine, key.WorkCenter, date).OrderBy(x => x.Start).ToList();

        /// <summary>
        /// 加班＝把當日最後一段延長（加班接在當日班別最後一段之後，與 <see cref="WorkCalendarSegmentBuilder.BuildDay"/>
        /// 把 TM_WKO 加大的結果相同）。寫成機台層（或生產線的工作中心層）時段，只影響那一個資源。
        /// 跨午夜的加班本期不試算（延長後超過 24:00 視為超出上限）。
        /// </summary>
        private static Dictionary<(string? Machine, string? WorkCenter, DateOnly Date), IReadOnlyList<WorkCalendarSegmentBuilder.Segment>>
            BuildOvertimeSegments(DeliveryWhatIfInput input, IReadOnlyList<OvertimeGrant> grants)
        {
            var s = input.Snapshot;
            var result = new Dictionary<(string?, string?, DateOnly), IReadOnlyList<WorkCalendarSegmentBuilder.Segment>>();
            foreach (var g in grants.GroupBy(x => (x.Resource, x.Date)))
            {
                var minutes = g.Sum(x => x.Minutes);
                if (minutes == 0) continue;
                if (minutes < 0)
                    throw new DeliveryWhatIfInputException(DeliveryWhatIfInputException.OvertimeOverCap, $"{g.Key.Resource}/{g.Key.Date:yyyy-MM-dd}");
                var key = ResolveResource(s, g.Key.Resource)
                    ?? throw new DeliveryWhatIfInputException(DeliveryWhatIfInputException.OvertimeUnknownResource, g.Key.Resource);
                if (!input.OvertimeRoom.TryGetValue(g.Key, out var room))
                    throw new DeliveryWhatIfInputException(DeliveryWhatIfInputException.OvertimeNoShift, $"{g.Key.Resource}/{g.Key.Date:yyyy-MM-dd}");
                var segs = DaySegments(s, key, g.Key.Date);
                if (segs.Count == 0)
                    throw new DeliveryWhatIfInputException(DeliveryWhatIfInputException.OvertimeNoShift, $"{g.Key.Resource}/{g.Key.Date:yyyy-MM-dd}");
                var last = segs[^1];
                if (room.CurrentMinutes + minutes > room.CapMinutes || last.End + minutes > 1440)
                    throw new DeliveryWhatIfInputException(DeliveryWhatIfInputException.OvertimeOverCap, $"{g.Key.Resource}/{g.Key.Date:yyyy-MM-dd}");
                var extended = segs.Take(segs.Count - 1).Append(new WorkCalendarSegmentBuilder.Segment(last.Start, last.End + minutes)).ToList();
                result[(key.Machine, key.WorkCenter, g.Key.Date)] = extended;
            }
            return result;
        }

        /// <summary>
        /// 方案加班在當天的時窗：接在原本最後一段之後（與 <see cref="BuildOvertimeSegments"/> 同規則），甘特預覽畫加班帶用。
        /// 查不到資源或時段的略過（試算當下已驗過，這裡只是呈現）。
        /// </summary>
        internal static IEnumerable<OvertimeWindow> OvertimeWindows(
            DeliveryWhatIfInput input, IReadOnlyList<OvertimeGrant> grants)
        {
            var s = input.Snapshot;
            foreach (var g in grants.GroupBy(x => (x.Resource, x.Date)).OrderBy(g => g.Key.Resource, StringComparer.Ordinal).ThenBy(g => g.Key.Date))
            {
                var minutes = g.Sum(x => x.Minutes);
                if (minutes <= 0 || ResolveResource(s, g.Key.Resource) is not { } key) continue;
                var segs = DaySegments(s, key, g.Key.Date);
                if (segs.Count == 0) continue;
                var day = g.Key.Date.ToDateTime(TimeOnly.MinValue);
                yield return new OvertimeWindow(g.Key.Resource, g.Key.Date, day.AddMinutes(segs[^1].End), day.AddMinutes(segs[^1].End + minutes));
            }
        }

        /// <summary>
        /// 資源某天最後一段時段的結束時刻（工廠當地牆鐘）；資源不在可排清單或那天沒有時段時為 null。
        /// 套用後比對（D6）用：目前日曆的這個時刻不早於方案加班時窗的結束＝加班已排上。
        /// </summary>
        internal static DateTime? DayEnd(ScheduleSnapshot s, string resource, DateOnly date)
        {
            if (ResolveResource(s, resource) is not { } key) return null;
            var segs = DaySegments(s, key, date);
            return segs.Count == 0 ? null : date.ToDateTime(TimeOnly.MinValue).AddMinutes(segs[^1].End);
        }

        /// <summary>
        /// 重播一個方案：與試算同一套「套用槓桿 → 整廠規劃一次」，回傳規劃結果與每批完工。甘特預覽用（第 3 步之三）；
        /// 同一份快照、同一個 today 結果確定，呼叫端以目標批完工與紀錄比對，對不上就不畫。
        /// </summary>
        internal static (ScheduleSnapshot Snapshot, SchedulePlan Plan, IReadOnlyDictionary<string, DateTime?> BatchEnds) Replay(
            DeliveryWhatIfInput input, string batchId, ScheduleRule rule, TimeSpan? freezeWindow, WhatIfLevers levers)
        {
            var snap = ApplyLevers(input, batchId, levers);
            var plan = SchedulingEngine.Plan(snap, rule, freezeWindow: freezeWindow);
            return (snap, plan, BatchEnds(snap, plan));
        }

        // ── 一次試算（整廠規劃一次）──────────────────────────────────────────────

        internal sealed record Evaluation(
            WhatIfLevers Levers,
            // 生產批 → 預估完工；null＝該批有派工排不進。規劃本身失敗（不可行）時為空表。
            IReadOnlyDictionary<string, DateTime?> BatchEnds,
            BatchOutcome Target,
            bool Feasible,
            // 目標批每張派工規劃後的機台（解除鎖定方案的套用清單要用：改派到這台＝同樣的結果）
            IReadOnlyDictionary<string, string?>? TargetMachines = null);

        /// <summary>套用槓桿、規劃一次、整理出每批完工與目標批的關鍵路徑。</summary>
        internal static Evaluation Evaluate(DeliveryWhatIfInput input, DeliveryWhatIfRequest req, WhatIfLevers levers)
        {
            var snap = ApplyLevers(input, req.BatchId, levers);
            SchedulePlan plan;
            try
            {
                plan = SchedulingEngine.Plan(snap, req.Rule, freezeWindow: req.FreezeWindow);
            }
            catch (ScheduleCalendarException)
            {
                // 生產中派工的剩餘工時在日曆內排不完（機台沒有可用日曆）：這組輸入不可行，不讓整次試算失敗
                return new Evaluation(levers, new Dictionary<string, DateTime?>(),
                    new BatchOutcome(null, Array.Empty<CriticalStep>(), Array.Empty<CriticalStep>()), Feasible: false);
            }
            var ends = BatchEnds(snap, plan);
            var machines = snap.WorkOrders.Where(w => w.ProductionBatchId == req.BatchId)
                .SelectMany(w => w.Operations).SelectMany(o => o.Dispatches)
                .ToDictionary(d => d.DispatchId, d => plan.Dispatches[d.DispatchId].MachineCode, StringComparer.Ordinal);
            return new Evaluation(levers, ends, Outcome(snap, plan, req.BatchId, ends.GetValueOrDefault(req.BatchId)), Feasible: true, machines);
        }

        private static bool Counts(DispatchStatus st) => st != DispatchStatus.Closed && st != DispatchStatus.Cancelled;

        /// <summary>
        /// 每批預估完工＝批內未完工、未取消派工的最晚計畫完工（與「預計延遲」判定同口徑，見 EtaCalibrationService）。
        /// 有派工規劃後仍是待排（排不進）時，該批為 null。
        /// </summary>
        private static Dictionary<string, DateTime?> BatchEnds(ScheduleSnapshot s, SchedulePlan plan)
        {
            var result = new Dictionary<string, DateTime?>(StringComparer.Ordinal);
            foreach (var g in s.WorkOrders.GroupBy(w => w.ProductionBatchId))
            {
                DateTime? end = null;
                var unschedulable = false;
                foreach (var d in g.SelectMany(w => w.Operations).SelectMany(o => o.Dispatches))
                {
                    var st = plan.Dispatches[d.DispatchId];
                    if (!Counts(st.Status)) continue;
                    if (st.Status == DispatchStatus.Pending) { unschedulable = true; break; }
                    if (st.ScheduledEnd is { } e && (end == null || e > end)) end = e;
                }
                result[g.Key] = unschedulable ? null : end;
            }
            return result;
        }

        /// <summary>
        /// 目標批的關鍵路徑（D3 1）：依引擎的批內順序（BOM 深階先、同深度依工序序號），每道工序取最晚完工的那張派工。
        /// 就緒時刻沿用引擎的接力方式：前一道工序所有派工的最晚完工，再走移轉＋等候間隔。
        /// </summary>
        private static BatchOutcome Outcome(ScheduleSnapshot s, SchedulePlan plan, string batchId, DateTime? completion)
        {
            var wos = s.WorkOrders.Where(w => w.ProductionBatchId == batchId).ToList();
            var steps = new List<CriticalStep>();
            var prevEnd = s.Today;
            IReadOnlyList<(int Start, int End)> PlantSegs(DateOnly d) =>
                s.Calendar.GetSegments(null, null, d).Select(x => (x.Start, x.End)).ToList();

            foreach (var (wo, op) in SchedulingEngine.OrderOperationsInBatch(wos))
            {
                var ready = prevEnd;
                var opEnd = ready;
                PlannedDispatch? crit = null;
                string? critId = null;
                foreach (var d in op.Dispatches.OrderBy(d => d.DispatchId, StringComparer.Ordinal))
                {
                    var st = plan.Dispatches[d.DispatchId];
                    if (st.ScheduledEnd is { } e && e > opEnd) opEnd = e;
                    if (!Counts(st.Status) || st.ScheduledEnd is null) continue;
                    if (crit is null || st.ScheduledEnd > crit.Value.ScheduledEnd) { crit = st; critId = d.DispatchId; }
                }
                if (crit is { } c)
                    steps.Add(new CriticalStep(critId!, wo.WorkOrderId, op.OperationSeq, c.MachineCode,
                                               ready, c.ScheduledStart ?? ready, c.ScheduledEnd!.Value));

                prevEnd = opEnd;
                var gap = OperationTimeUnitExtensions.ToMinutes(op.MoveTime + op.QueueTime, op.TimeUnit);
                if (gap > 0)
                {
                    try { prevEnd = WorkingTimeWalker.AddWorkingMinutes(prevEnd, gap, PlantSegs); }
                    catch (ScheduleCalendarException) { break; }   // 鏈已走出日曆：後面的工序本來就排不進
                }
            }

            var bottlenecks = steps.Where(x => x.Resource != null)
                .OrderByDescending(x => x.Wait).ThenByDescending(x => x.Work)
                .ThenBy(x => x.DispatchId, StringComparer.Ordinal)
                .ToList();
            return new BatchOutcome(completion, steps, bottlenecks);
        }

        // ── 搜尋（D3）──────────────────────────────────────────────────────────

        private sealed class Budget(int maxEvaluations, TimeSpan? maxDuration, Func<TimeSpan> elapsed)
        {
            public int Used { get; private set; }
            public bool Hit { get; private set; }

            public Evaluation? Try(Func<Evaluation> evaluate)
            {
                if (Used >= maxEvaluations || (maxDuration is { } d && elapsed() >= d)) { Hit = true; return null; }
                Used++;
                return evaluate();
            }

            /// <summary>基準一定要算（不算就什麼都答不了），計入次數但不受預算限制。</summary>
            public Evaluation Force(Func<Evaluation> evaluate) { Used++; return evaluate(); }
        }

        private static bool Meets(Evaluation e, DateTime due) => e.Target.Completion is { } c && c <= due;

        /// <summary>a 比 b 好＝a 排得進且完工較早（b 排不進時，a 排得進就算好）。</summary>
        private static bool Better(Evaluation a, Evaluation? b) =>
            a.Target.Completion is { } ca && (b?.Target.Completion is not { } cb || ca < cb);

        /// <summary>
        /// 交期試算：基準 → 解除鎖定 → 只用加班／只用優先序／組合（含使用者指定的委外），最多三個方案（D3），
        /// 每個方案附代價與受影響的批（D4）。
        /// </summary>
        /// <param name="elapsed">經過時間（測試注入；預設用 Stopwatch）。時間預算只在異常大的廠別才會先於次數用完。</param>
        public static DeliveryWhatIfResult Analyze(DeliveryWhatIfInput input, DeliveryWhatIfRequest req, Func<TimeSpan>? elapsed = null)
        {
            var opt = req.Options;
            var s = input.Snapshot;
            var trials = opt.OutsourceTrials ?? Array.Empty<OutsourceTrial>();
            // 先驗輸入（批不存在、委外天數不合法等），之後的搜尋只會產生合法槓桿
            ApplyLevers(input, req.BatchId, new WhatIfLevers(Outsource: trials));

            var sw = Stopwatch.StartNew();
            var budget = new Budget(opt.MaxEvaluations, opt.MaxDuration, elapsed ?? (() => sw.Elapsed));
            var due = req.DueBy;

            var baseline = budget.Force(() => Evaluate(input, req, WhatIfLevers.None));
            var currentPriority = s.BatchPriority.TryGetValue(req.BatchId, out var cp) ? cp : 100;
            var priorityLevels = PriorityLevels(s, req.BatchId, currentPriority, opt);
            var priorityState = !opt.AllowPriority ? PriorityLeverState.NotAllowed
                              : req.Rule != ScheduleRule.Priority ? PriorityLeverState.RuleNotPriority
                              : priorityLevels.Count == 0 ? PriorityLeverState.AlreadyAtFloor
                              : PriorityLeverState.Available;

            DeliveryWhatIfResult Result(IReadOnlyList<(WhatIfPlanKind Kind, Evaluation E)> found) => new(
                req.BatchId, due, s.DataAsOf, s.CalendarFingerprint, baseline.Target, Meets(baseline, due),
                found.Select(f => ToPlan(input, req, f.Kind, f.E, baseline, currentPriority)).ToList(),
                priorityState, budget.Used, Exhaustive: !budget.Hit, Today: s.Today);

            if (Meets(baseline, due)) return Result(Array.Empty<(WhatIfPlanKind, Evaluation)>());

            // 1. 解除目標批的機台鎖定：代價最低（不動日曆、不動別批的優先序），有幫助就留著當後面每一步的起點
            var start = baseline;
            if (opt.AllowUnlock && TargetLockedDispatchIds(s, req.BatchId).Count > 0)
            {
                var u = budget.Try(() => Evaluate(input, req, new WhatIfLevers(Unlock: true)));
                if (u != null && Better(u, start)) start = u;
            }

            var found = new List<(WhatIfPlanKind Kind, Evaluation E)>();
            if (start != baseline && Meets(start, due))
            {
                found.Add((WhatIfPlanKind.UnlockOnly, start));
                return Result(found);
            }

            // 2. 只用加班
            Evaluation? overtimeOnly = null;
            if (opt.AllowOvertime)
            {
                var e = OvertimeSearch(input, req, start, budget);
                if (e.Levers.OvertimeTotalMinutes > 0 && Better(e, start)) { overtimeOnly = e; found.Add((WhatIfPlanKind.OvertimeOnly, e)); }
            }

            // 3. 只用優先序（逐級調小，越過一批算一級）
            Evaluation? priorityOnly = null;
            if (priorityState == PriorityLeverState.Available)
            {
                var best = PrioritySearch(input, req, start, priorityLevels, budget);
                if (best != null && Better(best, start)) { priorityOnly = best; found.Add((WhatIfPlanKind.PriorityOnly, best)); }
            }

            // 4. 組合：只用優先序已達標時，它的加班是 0、就是代價最低的，不必再組合。
            //    否則在優先序最佳的狀態上，先試委外（有指定時），再加班；加班少於「只用加班」、或兩者都沒達標而它更接近時才列出。
            if (priorityOnly == null || !Meets(priorityOnly, due))
            {
                var c = priorityOnly ?? start;
                if (trials.Count > 0 && !Meets(c, due))
                {
                    var o = budget.Try(() => Evaluate(input, req, c.Levers with { Outsource = trials }));
                    if (o != null && Better(o, c)) c = o;
                }
                if (opt.AllowOvertime && !Meets(c, due)) c = OvertimeSearch(input, req, c, budget);

                var distinct = !found.Any(f => f.E.Levers == c.Levers || SameLevers(f.E.Levers, c.Levers)) && c != start;
                var worthIt = Meets(c, due)
                    ? overtimeOnly == null || !Meets(overtimeOnly, due) || c.Levers.OvertimeTotalMinutes < overtimeOnly.Levers.OvertimeTotalMinutes
                    : found.All(f => Better(c, f.E));
                if (distinct && Better(c, start) && worthIt) found.Add((WhatIfPlanKind.Combined, c));
            }

            return Result(found);
        }

        private static bool SameLevers(WhatIfLevers a, WhatIfLevers b) =>
            a.Priority == b.Priority && a.Unlock == b.Unlock
            && (a.Overtime ?? Array.Empty<OvertimeGrant>()).SequenceEqual(b.Overtime ?? Array.Empty<OvertimeGrant>())
            && (a.Outsource ?? Array.Empty<OutsourceTrial>()).SequenceEqual(b.Outsource ?? Array.Empty<OutsourceTrial>());

        /// <summary>
        /// 優先序的候選值：每越過一批（優先序 ≤ 目前值的別批）算一級，新值＝該批優先序 − 1（同值時引擎依載入順序，
        /// 減一才確定排到它前面）；不低於 1，也不越過試算者保護的批（≤ <c>ProtectPriorityUpTo</c>）。由小幅到大幅。
        /// </summary>
        private static List<int> PriorityLevels(ScheduleSnapshot s, string batchId, int current, DeliveryWhatIfOptions opt)
        {
            var floor = Math.Max(1, opt.ProtectPriorityUpTo + 1);
            return s.WorkOrders.Select(w => w.ProductionBatchId).Distinct()
                .Where(b => b != batchId)
                .Select(b => s.BatchPriority.TryGetValue(b, out var p) ? p : 100)
                .Where(q => q <= current)
                .Select(q => Math.Max(floor, q - 1))
                .Where(np => np < current)
                .Distinct()
                .OrderByDescending(np => np)
                .ToList();
        }

        /// <summary>
        /// 優先序搜尋：要的是「達標的最小幅度」。候選依幅度由小到大，先以 1、2、4、8…級跳著試，
        /// 試到達標後在上一個沒達標與它之間二分，次數是 log₂(級數)——大廠別上百個優先序值時，逐級試會把預算用光
        /// （2026-12-23 合成資料 400 批實測：逐級 50 次仍找不到）。都沒達標時回傳試過裡完工最早的。
        /// 前提是越級越早完工（大致成立；不成立時結果仍是試過的達標者，只是不一定最小幅度）。
        /// </summary>
        private static Evaluation? PrioritySearch(
            DeliveryWhatIfInput input, DeliveryWhatIfRequest req, Evaluation from, IReadOnlyList<int> levels, Budget budget)
        {
            Evaluation? best = null, ok = null;
            int lastFail = -1, firstOk = -1;
            Evaluation? Eval(int i)
            {
                var e = budget.Try(() => Evaluate(input, req, from.Levers with { Priority = levels[i] }));
                if (e != null && Better(e, best)) best = e;
                return e;
            }

            // 試第 0、1、3、7、15…級，最後一定試到幅度最大的那一級
            for (int i = 0, step = 1; ; step *= 2)
            {
                var e = Eval(i);
                if (e == null) return best;
                if (Meets(e, req.DueBy)) { ok = e; firstOk = i; break; }
                lastFail = i;
                if (i == levels.Count - 1) break;
                i = Math.Min(i + step, levels.Count - 1);
            }
            if (ok == null) return best;

            int lo = lastFail + 1, hi = firstOk;
            while (lo < hi)
            {
                var mid = (lo + hi) / 2;
                var e = Eval(mid);
                if (e == null) break;
                if (Meets(e, req.DueBy)) { ok = e; hi = mid; }
                else lo = mid + 1;
            }
            return ok;
        }

        private static List<string> TargetLockedDispatchIds(ScheduleSnapshot s, string batchId) =>
            s.WorkOrders.Where(w => w.ProductionBatchId == batchId)
                .SelectMany(w => w.Operations).SelectMany(o => o.Dispatches)
                .Where(d => d.IsMachineLocked && SchedulingEngine.ReschedulableStatuses.Contains(d.Status))
                .Select(d => d.DispatchId).OrderBy(x => x, StringComparer.Ordinal).ToList();

        /// <summary>
        /// 加班搜尋（D3 3.2）：在目前狀態的瓶頸資源上，從今天到瓶頸那張派工完工日之間有班別的日子，
        /// 每天加班從 1 小時起逐級加到上限；達標就停，加了不再提早也停。達標後再逐步拿掉最早的那些天（保留越接近瓶頸的），
        /// 讓加班天數少一些。這個資源沒有空間或沒有幫助就換下一個瓶頸候選；整個過程受預算限制。
        /// </summary>
        private static Evaluation OvertimeSearch(DeliveryWhatIfInput input, DeliveryWhatIfRequest req, Evaluation from, Budget budget)
        {
            var due = req.DueBy;
            var s = input.Snapshot;
            var opt = req.Options;
            var best = from;
            var tried = new HashSet<string>(StringComparer.Ordinal);
            var todayDate = DateOnly.FromDateTime(s.Today);

            int Room(string res, DateOnly d, IReadOnlyDictionary<(string, DateOnly), int> granted)
            {
                if (!input.OvertimeRoom.TryGetValue((res, d), out var r)) return 0;
                if (ResolveResource(s, res) is not { } key) return 0;
                var segs = DaySegments(s, key, d);
                if (segs.Count == 0) return 0;
                // 試算者上限是「在工作日曆原有加班之上再加」的分鐘數；CapMinutes 是實體上限（正班＋加班 ≤ 24 小時）。
                // 2026-12-24 裁決（B3 §10）：班制的 DailyOvertimeHours 在批次展開時就是預設加班，日曆多半已加滿，
                // 不能再拿它當試算的上限。
                var room = Math.Min(Math.Min(r.CapMinutes - r.CurrentMinutes, opt.MaxOvertimeMinutesPerDay), 1440 - segs[^1].End);
                return Math.Max(0, room - granted.GetValueOrDefault((res, d)));
            }

            for (var attempts = 0; attempts < 8 && !Meets(best, due); attempts++)
            {
                var granted = (best.Levers.Overtime ?? Array.Empty<OvertimeGrant>())
                    .GroupBy(g => (g.Resource, g.Date)).ToDictionary(g => g.Key, g => g.Sum(x => x.Minutes));

                CriticalStep? step = null;
                List<DateOnly> days = new();
                foreach (var b in best.Target.Bottlenecks)
                {
                    if (tried.Contains(b.Resource!)) continue;
                    // 未重估的凍結派工（例如已報完量）保留原計畫完工，可能早於今天：範圍為空，不是負數
                    var ds = Enumerable.Range(0, Math.Max(0, DateOnly.FromDateTime(b.End).DayNumber - todayDate.DayNumber + 1))
                        .Select(i => todayDate.AddDays(i))
                        .Where(d => d <= s.WindowTo && Room(b.Resource!, d, granted) > 0)
                        .ToList();
                    if (ds.Count > 0) { step = b; days = ds; break; }
                    tried.Add(b.Resource!);
                }
                if (step == null) break;
                var res = step.Resource!;

                var maxRoom = days.Max(d => Room(res, d, granted));
                Evaluation? levelBest = null;
                Evaluation? prev = best;
                for (var h = 60; ; h += 60)
                {
                    var hh = Math.Min(h, maxRoom);
                    var grants = new Dictionary<(string, DateOnly), int>(granted);
                    foreach (var d in days) grants[(res, d)] = granted.GetValueOrDefault((res, d)) + Math.Min(hh, Room(res, d, granted));
                    var e = budget.Try(() => Evaluate(input, req, best.Levers with { Overtime = ToGrants(grants) }));
                    if (e == null) break;
                    var improved = Better(e, prev);
                    if (Better(e, levelBest ?? best)) levelBest = e;
                    if (Meets(e, due) || !improved || hh >= maxRoom) break;   // 達標、飽和或到上限
                    prev = e;
                }

                if (levelBest == null) { tried.Add(res); if (budget.Hit) break; continue; }
                best = levelBest;
            }

            if (best != from)
            {
                // 完工之後的加班一律修剪（仍趕不上的方案也是：套用清單不該列幫不上忙的加班）；拿掉最早幾天只在達標時做
                best = TrimAfterCompletion(input, req, from, best, budget);
                if (Meets(best, due)) best = PruneEarliestDays(input, req, from, best, budget);
            }
            return best;
        }

        /// <summary>
        /// 達標後拿掉目標批完工日之後的加班（這次搜尋新加的）：那些天的加班對目標批沒有作用，只是代價。
        /// 搜尋的日期範圍取自基準的瓶頸完工日，提早之後就會留下這種尾巴。
        /// </summary>
        private static Evaluation TrimAfterCompletion(DeliveryWhatIfInput input, DeliveryWhatIfRequest req, Evaluation from, Evaluation best, Budget budget)
        {
            if (best.Target.Completion is not { } done) return best;
            var lastDay = DateOnly.FromDateTime(done);
            // 加班時窗從當天最後一段結束開始：開始時刻不早於完工的加班幫不上忙（完工當天晚上的加班也算，
            // 原本只看「日期晚於完工日」會留下它，套用清單多一項沒用的加班——甘特預覽時看到的）
            bool AfterDone((string Resource, DateOnly Date) k) =>
                k.Date > lastDay
                || (k.Date == lastDay && ResolveResource(input.Snapshot, k.Resource) is { } key
                    && DaySegments(input.Snapshot, key, k.Date) is { Count: > 0 } segs
                    && k.Date.ToDateTime(TimeOnly.MinValue).AddMinutes(segs[^1].End) >= done);
            var baseGrants = (from.Levers.Overtime ?? Array.Empty<OvertimeGrant>())
                .GroupBy(g => (g.Resource, g.Date)).ToDictionary(g => g.Key, g => g.Sum(x => x.Minutes));
            var all = (best.Levers.Overtime ?? Array.Empty<OvertimeGrant>())
                .GroupBy(g => (g.Resource, g.Date)).ToDictionary(g => g.Key, g => g.Sum(x => x.Minutes));
            if (!all.Any(kv => AfterDone(kv.Key) && kv.Value > baseGrants.GetValueOrDefault(kv.Key))) return best;

            var grants = all.ToDictionary(kv => kv.Key, kv => AfterDone(kv.Key) ? baseGrants.GetValueOrDefault(kv.Key) : kv.Value);
            var e = budget.Try(() => Evaluate(input, req, best.Levers with { Overtime = ToGrants(grants) }));
            if (e == null) return best;
            // 達標的方案：拿掉後仍達標就收；仍趕不上的方案：完工不晚於原本才收
            var keep = Meets(best, req.DueBy) ? Meets(e, req.DueBy) : e.Target.Completion is { } c && c <= done;
            return keep ? e : best;
        }

        /// <summary>
        /// 達標後拿掉最早的若干天加班（這次搜尋新加的那些），仍達標就拿掉：以二分搜尋找可拿掉的最多天數，
        /// 次數是 log₂(天數)。
        /// </summary>
        private static Evaluation PruneEarliestDays(DeliveryWhatIfInput input, DeliveryWhatIfRequest req, Evaluation from, Evaluation best, Budget budget)
        {
            var baseGrants = (from.Levers.Overtime ?? Array.Empty<OvertimeGrant>())
                .GroupBy(g => (g.Resource, g.Date)).ToDictionary(g => g.Key, g => g.Sum(x => x.Minutes));
            var all = (best.Levers.Overtime ?? Array.Empty<OvertimeGrant>())
                .GroupBy(g => (g.Resource, g.Date)).ToDictionary(g => g.Key, g => g.Sum(x => x.Minutes));
            var added = all.Where(kv => kv.Value > baseGrants.GetValueOrDefault(kv.Key))
                .Select(kv => kv.Key).Select(k => k.Item2).Distinct().Order().ToList();

            int lo = 0, hi = added.Count - 1;   // 可以拿掉「早於 added[k]」的天數 k；求最大的 k
            var kept = best;
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                var cutoff = added[mid];
                var grants = all.ToDictionary(kv => kv.Key,
                    kv => kv.Key.Item2 < cutoff ? baseGrants.GetValueOrDefault(kv.Key) : kv.Value);
                var e = budget.Try(() => Evaluate(input, req, best.Levers with { Overtime = ToGrants(grants) }));
                if (e == null) break;
                if (Meets(e, req.DueBy)) { lo = mid; kept = e; }
                else hi = mid - 1;
            }
            return kept;
        }

        private static IReadOnlyList<OvertimeGrant> ToGrants(IReadOnlyDictionary<(string Resource, DateOnly Date), int> grants) =>
            grants.Where(kv => kv.Value > 0)
                .OrderBy(kv => kv.Key.Resource, StringComparer.Ordinal).ThenBy(kv => kv.Key.Date)
                .Select(kv => new OvertimeGrant(kv.Key.Resource, kv.Key.Date, kv.Value))
                .ToList();

        // ── 代價（D4）──────────────────────────────────────────────────────────

        private static WhatIfPlanResult ToPlan(
            DeliveryWhatIfInput input, DeliveryWhatIfRequest req, WhatIfPlanKind kind, Evaluation e, Evaluation baseline, int currentPriority)
        {
            var affected = new List<AffectedBatch>();
            foreach (var (batchId, b0) in baseline.BatchEnds.OrderBy(x => x.Key, StringComparer.Ordinal))
            {
                if (batchId == req.BatchId || b0 is not { } before) continue;
                var b1 = e.BatchEnds.GetValueOrDefault(batchId);
                if (b1 is { } after && after <= before) continue;
                var planned = input.BatchPlannedEnd.TryGetValue(batchId, out var pe) ? pe : (DateTime?)null;
                var becameLate = planned is { } p && before <= p && (b1 is not { } a || a > p);
                affected.Add(new AffectedBatch(batchId, before, b1, planned, becameLate));
            }
            var ordered = affected
                .OrderByDescending(a => a.BecameLate)
                .ThenByDescending(a => a.Delay ?? TimeSpan.MaxValue)
                .ThenBy(a => a.BatchId, StringComparer.Ordinal)
                .ToList();

            IReadOnlyList<string> unlocked = e.Levers.Unlock ? TargetLockedDispatchIds(input.Snapshot, req.BatchId) : Array.Empty<string>();
            return new WhatIfPlanResult(
                kind, e.Levers, e.Target, Meets(e, req.DueBy),
                e.Levers.Priority != null ? currentPriority : null,
                unlocked,
                ordered,
                unlocked.ToDictionary(id => id, id => e.TargetMachines?.GetValueOrDefault(id), StringComparer.Ordinal),
                OvertimeWindows(input, e.Levers.Overtime ?? Array.Empty<OvertimeGrant>()).ToList());
        }
    }
}
