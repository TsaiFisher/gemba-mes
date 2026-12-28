using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// 交期試算（B3，delivery-whatif-b3.md）第 3 步的讀取段：從資料庫組出 <see cref="DeliveryWhatIfInput"/>。
    /// <b>完全唯讀</b>：排程快照走正式排程同一支 <see cref="ISchedulingEngine.LoadSnapshotAsync"/>，不上鎖、
    /// 不影響同廠排程的 Busy；之後的計算全在 <see cref="DeliveryWhatIfPlanner"/>（純函式）。
    /// </summary>
    public interface IDeliveryWhatIfService
    {
        Task<DeliveryWhatIfInput> LoadInputAsync(string plantId, DateTime today, CancellationToken ct = default);

        /// <summary>
        /// 執行一次試算並存一筆 <see cref="DeliveryWhatIfRun"/>。排序規則與凍結時界取本廠自動重排設定。
        /// 生產批不在本廠、或沒有可排的工單時拋 <see cref="DeliveryWhatIfInputException"/>（BatchNotFound）。
        /// </summary>
        Task<DeliveryWhatIfRunOutcome> RunAsync(DeliveryWhatIfCommand command, CancellationToken ct = default);

        /// <summary>紀錄之後排程輸入有沒有變（沿用 <see cref="ScheduleFreshness"/> 的五類異動＋日曆指紋）。</summary>
        Task<bool> IsStaleAsync(DeliveryWhatIfRun run, CancellationToken ct = default);

        /// <summary>同廠多筆紀錄中已過時的 RunId（列表用：最新異動時刻只查一次，日曆指紋每個視窗查一次）。</summary>
        Task<IReadOnlySet<long>> StaleRunIdsAsync(string plantId, IReadOnlyCollection<DeliveryWhatIfRun> runs, CancellationToken ct = default);

        /// <summary>
        /// 甘特預覽（第 3 步之三）：以紀錄的 today 重載快照、重播第 <paramref name="planNumber"/> 個方案（0＝照目前排程）。
        /// 紀錄已過時、或重播的目標批完工與紀錄不同時不畫。唯讀。
        /// </summary>
        Task<WhatIfGanttPreview> PlanGanttAsync(DeliveryWhatIfRun run, int planNumber, CancellationToken ct = default);

        /// <summary>
        /// 套用後比對（D6）：方案預估對目前正式排程，加上套用清單每項目前做了沒有。唯讀。
        /// 紀錄過時不影響比對——套用就是會讓它過時。
        /// </summary>
        Task<WhatIfComparison> CompareAsync(DeliveryWhatIfRun run, int planNumber, CancellationToken ct = default);
    }

    /// <summary>
    /// 試算指令。<paramref name="DueBy"/> 與排程引擎同框架：工廠當地的牆鐘時刻（派工起訖存成標了 UTC 的當地時刻，
    /// mfg-domain.md UTC 地雷規則），不做時區換算。<paramref name="Options"/> 的計算預算由服務覆寫。
    /// </summary>
    public sealed record DeliveryWhatIfCommand(
        string PlantId, string BatchId, DateTime DueBy, DeliveryWhatIfOptions Options, string? RunBy);

    public sealed record DeliveryWhatIfRunOutcome(long RunId, DeliveryWhatIfResult Result);

    /// <summary>工作日曆表頭中試算要用的欄位（某一層、某一天排了多少正班與加班，單位小時）。</summary>
    public readonly record struct WorkCalendarHours(
        string? MachineCode, string? WorkCenterId, DateOnly Date, decimal RegularHours, decimal OvertimeHours);

    public sealed class DeliveryWhatIfService : IDeliveryWhatIfService
    {
        /// <summary>
        /// 計算預算（D3）。規格 §5 原列為廠別系統參數，第 3 步改常數（理由見 §10）：
        /// 50 次在 2,181 張派工的合成資料上 272 ms 就窮舉完，秒數上限只是保護網。
        /// </summary>
        public const int MaxEvaluations = 50;
        public static readonly TimeSpan MaxDuration = TimeSpan.FromSeconds(10);

        /// <summary>紀錄 JSON：列舉存名稱（事後人工查核看得懂），不縮排。</summary>
        public static readonly JsonSerializerOptions Json = new()
        {
            Converters = { new JsonStringEnumConverter() },
        };

        private readonly ApplicationDbContext _db;
        private readonly ISchedulingEngine _engine;
        private readonly IPlantParamService _plantParams;
        private readonly IDateTimeService _dateTime;

        public DeliveryWhatIfService(ApplicationDbContext db, ISchedulingEngine engine,
                                     IPlantParamService plantParams, IDateTimeService dateTime)
        {
            _db = db;
            _engine = engine;
            _plantParams = plantParams;
            _dateTime = dateTime;
        }

        public async Task<DeliveryWhatIfRunOutcome> RunAsync(DeliveryWhatIfCommand command, CancellationToken ct = default)
        {
            var plantId = command.PlantId;
            // 範圍（§9 #1）：只接受本廠已存在、有可排工單的生產批——快照只含本廠已投產／生產中的工單，
            // 不符時規劃器拋 BatchNotFound（在存紀錄之前）。

            var settings = await AutoScheduleSettings.LoadAsync(_plantParams, plantId, ct);
            var options = command.Options with { MaxEvaluations = MaxEvaluations, MaxDuration = MaxDuration };
            var request = new DeliveryWhatIfRequest(command.BatchId, command.DueBy, settings.Rule, options, settings.FreezeWindow);

            var sw = Stopwatch.StartNew();
            var input = await LoadInputAsync(plantId, _dateTime.Now, ct);
            var analyzeFrom = sw.Elapsed;
            var result = DeliveryWhatIfPlanner.Analyze(input, request, () => sw.Elapsed - analyzeFrom);
            sw.Stop();

            static DateTime? Utc(DateTime? t) => t is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
            var run = new DeliveryWhatIfRun
            {
                PlantId = plantId,
                BatchId = command.BatchId,
                DueBy = DateTime.SpecifyKind(command.DueBy, DateTimeKind.Utc),
                Rule = settings.Rule.ToString(),
                FreezeHours = settings.FreezeHours,
                DataAsOf = DateTime.SpecifyKind(input.Snapshot.DataAsOf, DateTimeKind.Utc),
                WindowFrom = input.Snapshot.WindowFrom,
                WindowTo = input.Snapshot.WindowTo,
                CalendarFingerprint = input.Snapshot.CalendarFingerprint,
                BaselineCompletion = Utc(result.Baseline.Completion),
                BaselineMeetsDue = result.BaselineMeetsDue,
                BestCompletion = Utc(result.BestCompletion),
                AnyPlanMeetsDue = result.Plans.Any(p => p.MeetsDue),
                PlanCount = result.Plans.Count,
                Evaluations = result.Evaluations,
                Exhaustive = result.Exhaustive,
                ElapsedMs = (int)Math.Min(int.MaxValue, sw.ElapsedMilliseconds),
                OptionsJson = JsonSerializer.Serialize(options, Json),
                ResultJson = JsonSerializer.Serialize(result, Json),
                RunBy = command.RunBy,
                CreatedAt = DateTime.UtcNow,
            };
            _db.DeliveryWhatIfRuns.Add(run);
            await _db.SaveChangesAsync(ct);
            await PruneAsync(plantId, ct);
            return new DeliveryWhatIfRunOutcome(run.RunId, result);
        }

        public async Task<bool> IsStaleAsync(DeliveryWhatIfRun run, CancellationToken ct = default) =>
            (await StaleRunIdsAsync(run.PlantId ?? "", new[] { run }, ct)).Contains(run.RunId);

        public async Task<WhatIfGanttPreview> PlanGanttAsync(DeliveryWhatIfRun run, int planNumber, CancellationToken ct = default)
        {
            var result = JsonSerializer.Deserialize<DeliveryWhatIfResult>(run.ResultJson, Json);
            if (result?.Today is not { } today) return WhatIfGanttPreview.Of(WhatIfGanttStatus.Legacy);
            if (planNumber < 0 || planNumber > result.Plans.Count) return WhatIfGanttPreview.Of(WhatIfGanttStatus.NoPlan);
            if (!Enum.TryParse<ScheduleRule>(run.Rule, out var rule)) return WhatIfGanttPreview.Of(WhatIfGanttStatus.Mismatch);
            if (await IsStaleAsync(run, ct)) return WhatIfGanttPreview.Of(WhatIfGanttStatus.Stale);

            var plan = planNumber == 0 ? null : result.Plans[planNumber - 1];
            var levers = plan?.Levers ?? WhatIfLevers.None;
            var expected = plan?.Outcome.Completion ?? result.Baseline.Completion;
            var freeze = run.FreezeHours is { } h ? TimeSpan.FromHours((double)h) : (TimeSpan?)null;

            var input = await LoadInputAsync(run.PlantId ?? "", today, ct);
            (ScheduleSnapshot Snapshot, SchedulePlan Plan, IReadOnlyDictionary<string, DateTime?> BatchEnds) replay;
            try
            {
                replay = DeliveryWhatIfPlanner.Replay(input, run.BatchId, rule, freeze, levers);
            }
            catch (Exception ex) when (ex is DeliveryWhatIfInputException or ScheduleCalendarException)
            {
                return WhatIfGanttPreview.Of(WhatIfGanttStatus.Mismatch);
            }
            if (replay.BatchEnds.GetValueOrDefault(run.BatchId) != expected)
                return WhatIfGanttPreview.Of(WhatIfGanttStatus.Mismatch);

            var affected = (plan?.Affected ?? Array.Empty<AffectedBatch>()).Select(a => a.BatchId).ToHashSet(StringComparer.Ordinal);
            var bars = DeliveryWhatIfGantt.Build(input, replay.Snapshot, replay.Plan, run.BatchId, affected,
                                                 levers.Overtime ?? Array.Empty<OvertimeGrant>());
            return new WhatIfGanttPreview(WhatIfGanttStatus.Ok, bars);
        }

        public async Task<WhatIfComparison> CompareAsync(DeliveryWhatIfRun run, int planNumber, CancellationToken ct = default)
        {
            var result = JsonSerializer.Deserialize<DeliveryWhatIfResult>(run.ResultJson, Json);
            if (result == null || planNumber < 1 || planNumber > result.Plans.Count) return WhatIfComparison.NoPlan(planNumber);
            var plan = result.Plans[planNumber - 1];
            var plantId = run.PlantId ?? "";

            // 正式排程的狀態：試算之後重跑過（排程開始讀資料的時刻晚於試算的資料截至）、且之後沒有新異動，時段才反映套用結果
            var state = await _db.ScheduleRunStates.AsNoTracking().FirstOrDefaultAsync(s => s.PlantId == plantId, ct);
            var schedule = state == null || state.DataAsOf <= run.DataAsOf ? WhatIfScheduleState.NotRerun
                : (await ScheduleFreshness.GetAsync(_db, plantId, ct)).IsStale ? WhatIfScheduleState.Stale
                : WhatIfScheduleState.Fresh;

            var batchIds = plan.Affected.Select(a => a.BatchId).Append(run.BatchId).ToHashSet(StringComparer.Ordinal);
            var actual = await ActualEndsAsync(plantId, batchIds, ct);

            int? priority = plan.Levers.Priority == null ? null
                : await _db.ProductionBatches.IgnoreQueryFilters([QueryFilterNames.Plant, QueryFilterNames.DataAuth]).AsNoTracking()
                    .Where(b => b.PlantId == plantId && b.BatchId == run.BatchId).Select(b => (int?)b.Priority).FirstOrDefaultAsync(ct);

            var dispatchIds = plan.UnlockedDispatchIds.ToList();
            var machines = dispatchIds.Count == 0 ? new Dictionary<string, string?>()
                : await _db.Dispatches.IgnoreQueryFilters([QueryFilterNames.Plant, QueryFilterNames.DataAuth]).AsNoTracking()
                    .Where(d => d.PlantId == plantId && dispatchIds.Contains(d.DispatchId))
                    .ToDictionaryAsync(d => d.DispatchId, d => d.MachineCode, StringComparer.Ordinal, ct);

            var now = _dateTime.Now;
            var today = DateOnly.FromDateTime(now);
            var dayEnds = new Dictionary<(string Resource, DateOnly Date), DateTime?>();
            var overtimeDays = (plan.Levers.Overtime ?? Array.Empty<OvertimeGrant>())
                .Select(g => (g.Resource, g.Date)).Where(k => k.Date >= today).Distinct().ToList();
            if (overtimeDays.Count > 0)
            {
                // 目前生效的日曆（機台＞工作中心＞全廠），與排程引擎同一份讀取
                var snapshot = await _engine.LoadSnapshotAsync(plantId, now, ct);
                foreach (var k in overtimeDays.Where(k => k.Date >= snapshot.WindowFrom && k.Date <= snapshot.WindowTo))
                    dayEnds[k] = DeliveryWhatIfPlanner.DayEnd(snapshot, k.Resource, k.Date);
            }

            return DeliveryWhatIfComparer.Compare(planNumber, plan, run.BatchId, DateTime.SpecifyKind(run.DueBy, DateTimeKind.Unspecified),
                schedule, state?.LastRunAt, actual, priority, machines, dayEnds, today);
        }

        /// <remarks>
        /// 比對的事實一律解除廠別與資料權限過濾＋明確 plantId，與試算讀取段同口徑：試算者看不到的派工照樣佔著機台、
        /// 決定完工；套用資料權限會少算完工、讀不到改派派工的機台。
        /// </remarks>
        /// <summary>
        /// 各批目前在正式排程上的預估完工：與試算同口徑（<see cref="DeliveryWhatIfPlanner"/> 的 BatchEnds）——
        /// 已投產／生產中、非送審中與退回的工單，未完工、未取消派工的最晚計畫完工；有待排＝排不進；都沒有＝已做完。
        /// </summary>
        private async Task<Dictionary<string, WhatIfActual>> ActualEndsAsync(string plantId, IReadOnlySet<string> batchIds, CancellationToken ct)
        {
            var ids = batchIds.ToList();
            var rows = await (
                from d in _db.Dispatches.IgnoreQueryFilters([QueryFilterNames.Plant, QueryFilterNames.DataAuth]).AsNoTracking()
                join w in _db.WorkOrders.IgnoreQueryFilters([QueryFilterNames.Plant, QueryFilterNames.DataAuth]).AsNoTracking()
                    on d.WorkOrderId equals w.WorkOrderId
                where d.PlantId == plantId && w.PlantId == plantId && ids.Contains(w.ProductionBatchId)
                      && (w.Status == WorkOrderStatus.Released || w.Status == WorkOrderStatus.InProgress)
                      && w.ApprovalStatus != DocumentApprovalStatus.PendingApproval
                      && w.ApprovalStatus != DocumentApprovalStatus.Rejected
                      && d.Status != DispatchStatus.Closed && d.Status != DispatchStatus.Cancelled
                select new { w.ProductionBatchId, d.Status, d.ScheduledEnd }).ToListAsync(ct);

            var result = new Dictionary<string, WhatIfActual>(StringComparer.Ordinal);
            foreach (var g in rows.GroupBy(r => r.ProductionBatchId))
            {
                result[g.Key] = g.Any(r => r.Status == DispatchStatus.Pending)
                    ? new WhatIfActual(WhatIfActualState.Unschedulable, null)
                    : new WhatIfActual(WhatIfActualState.Scheduled,
                        g.Max(r => r.ScheduledEnd) is { } e ? DateTime.SpecifyKind(e, DateTimeKind.Unspecified) : null);
            }
            return result;
        }

        public async Task<IReadOnlySet<long>> StaleRunIdsAsync(
            string plantId, IReadOnlyCollection<DeliveryWhatIfRun> runs, CancellationToken ct = default)
        {
            var stale = new HashSet<long>();
            if (runs.Count == 0) return stale;
            var latest = await ScheduleFreshness.LatestChangeAtAsync(_db, plantId, ct);
            var fingerprints = new Dictionary<(DateOnly, DateOnly), long>();
            foreach (var run in runs)
            {
                if (latest is { } l && l > run.DataAsOf) { stale.Add(run.RunId); continue; }
                var window = (run.WindowFrom, run.WindowTo);
                if (!fingerprints.TryGetValue(window, out var fp))
                    fingerprints[window] = fp = await ScheduleFreshness.ComputeFingerprintAsync(_db, plantId, run.WindowFrom, run.WindowTo, ct);
                if (fp != run.CalendarFingerprint) stale.Add(run.RunId);
            }
            return stale;
        }

        /// <summary>刪除本廠超過保留期的試算紀錄。</summary>
        private async Task PruneAsync(string plantId, CancellationToken ct)
        {
            var cutoff = DateTime.UtcNow.AddDays(-DeliveryWhatIfRun.RetentionDays);
            var old = _db.DeliveryWhatIfRuns.IgnorePlantFilter().Where(r => r.PlantId == plantId && r.CreatedAt < cutoff);
            if (_db.Database.IsNpgsql())
            {
                await old.ExecuteDeleteAsync(ct);
                return;
            }
            // InMemory（單元測試）不支援 ExecuteDelete
            _db.DeliveryWhatIfRuns.RemoveRange(await old.ToListAsync(ct));
            await _db.SaveChangesAsync(ct);
        }

        /// <remarks>
        /// 所有查詢一律解除廠別過濾（生產批連資料權限一起）＋明確 plantId（與排程讀取段同理：排程是全廠產能配置，
        /// 看不到的派工照樣佔著機台；資料權限不可套用到試算的輸入）。
        /// </remarks>
        public async Task<DeliveryWhatIfInput> LoadInputAsync(string plantId, DateTime today, CancellationToken ct = default)
        {
            var snapshot = await _engine.LoadSnapshotAsync(plantId, today, ct);

            var plannedEnd = await _db.ProductionBatches.IgnoreQueryFilters([QueryFilterNames.Plant, QueryFilterNames.DataAuth]).AsNoTracking()
                .Where(b => b.PlantId == plantId)
                .ToDictionaryAsync(b => b.BatchId, b => b.PlannedEndDate, StringComparer.Ordinal, ct);

            var hours = await _db.Set<WorkCalendar>().IgnorePlantFilter().AsNoTracking()
                .Where(c => c.PlantId == plantId && c.Date >= snapshot.WindowFrom && c.Date <= snapshot.WindowTo)
                .Select(c => new WorkCalendarHours(c.MachineCode, c.WorkCenterId, c.Date, c.TM_WKS, c.TM_WKO))
                .ToListAsync(ct);

            return new DeliveryWhatIfInput(snapshot, plannedEnd, BuildOvertimeRoom(snapshot, hours));
        }

        /// <summary>
        /// 每個資源每天的加班空間（純函式）。資源與排程引擎同鍵：機台代碼，或未登錄線別之生產線的工作中心代碼。
        /// <list type="bullet">
        /// <item>取那一天<b>實際生效的那一層</b>日曆（機台＞工作中心＞全廠，<see cref="CalendarContext.ResolveLevel"/>）
        ///   的表頭：<c>TM_WKO</c>＝原有加班，<c>24 − TM_WKS</c>＝實體上限。</item>
        /// <item>不列：那一層沒有表頭、沒有時段、或正班為 0（假日沒有正班可接，加班沒有起點——
        ///   與 <see cref="WorkCalendarSegmentBuilder.BuildDay"/> 同規則）；原有加班已達實體上限的也不列。</item>
        /// <item><b>不看班制的 <c>DailyOvertimeHours</c></b>：批次展開時它就是預設加班，日曆多半已加滿；
        ///   能再加多少由試算者輸入（<see cref="DeliveryWhatIfOptions.MaxOvertimeMinutesPerDay"/>，2026-12-24 裁決）。</item>
        /// </list>
        /// 只填機台、沒填工作中心的舊表頭排程本來就讀不到（§9 #4），這裡也不會比對到，口徑一致。
        /// </summary>
        public static IReadOnlyDictionary<(string Resource, DateOnly Date), OvertimeDay> BuildOvertimeRoom(
            ScheduleSnapshot snapshot, IEnumerable<WorkCalendarHours> calendarHours)
        {
            var headers = new Dictionary<(string?, string?, DateOnly), WorkCalendarHours>();
            foreach (var h in calendarHours) headers[(h.MachineCode, h.WorkCenterId, h.Date)] = h;

            // 資源 → 查日曆的鍵。同一機台代碼掛在多個工作中心時取第一筆，與試算規劃器解析資源的規則相同。
            var resources = new List<(string Resource, string? Machine, string? WorkCenter)>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var m in snapshot.Machines)
                if (seen.Add(m.MachineCode)) resources.Add((m.MachineCode, m.MachineCode, m.WorkCenterCode));
            foreach (var wc in snapshot.ProductionLineWcs)
                if (!snapshot.LineRegisteredWcs.Contains(wc) && seen.Add(wc)) resources.Add((wc, null, wc));

            var room = new Dictionary<(string, DateOnly), OvertimeDay>();
            for (var d = snapshot.WindowFrom; d <= snapshot.WindowTo; d = d.AddDays(1))
            {
                foreach (var (res, machine, wc) in resources)
                {
                    if (snapshot.Calendar.ResolveLevel(machine, wc, d) is not { } level) continue;
                    if (snapshot.Calendar.GetSegments(machine, wc, d).Count == 0) continue;
                    if (!headers.TryGetValue((level.Machine, level.WorkCenter, d), out var h)) continue;
                    if (h.RegularHours <= 0) continue;
                    var current = ToMinutes(h.OvertimeHours);
                    var cap = ToMinutes(24m - h.RegularHours);
                    if (cap <= current) continue;
                    room[(res, d)] = new OvertimeDay(current, cap);
                }
            }
            return room;
        }

        private static int ToMinutes(decimal hours) =>
            (int)Math.Round(hours * 60m, MidpointRounding.AwayFromZero);
    }
}
