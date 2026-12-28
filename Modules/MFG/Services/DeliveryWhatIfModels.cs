namespace SmartFactory.MES.Modules.MFG.Services
{
    // 交期試算（B3，delivery-whatif-b3.md）第 2 步：槓桿、基準與關鍵路徑、搜尋、代價——全部是純函式的輸入與輸出。
    // 讀取（組出 DeliveryWhatIfInput）、畫面與試算紀錄是第 3 步。

    /// <summary>
    /// 某資源某日還能加多少班：<c>CurrentMinutes</c>＝工作日曆已排的加班（<c>WorkCalendar.TM_WKO</c>），
    /// <c>CapMinutes</c>＝加班的實體上限（24 小時減正班 <c>TM_WKS</c>）。實際可再加多少另受試算者輸入的
    /// <see cref="DeliveryWhatIfOptions.MaxOvertimeMinutesPerDay"/> 與「不跨午夜」限制。
    /// 不用班制的 <c>DailyOvertimeHours</c>：批次展開時它就是預設加班，日曆多半已加滿（2026-12-24 裁決，B3 §10）。
    /// <b>當日沒有班別就不列</b>（假日沒有正班可接，加班沒有起點，與 <see cref="WorkCalendarSegmentBuilder"/> 同規則）。
    /// </summary>
    public readonly record struct OvertimeDay(int CurrentMinutes, int CapMinutes);

    /// <summary>試算的輸入：排程輸入快照，加上排程本身用不到、試算要用的兩張表。</summary>
    public sealed record DeliveryWhatIfInput(
        ScheduleSnapshot Snapshot,
        // 生產批 → 計畫完工（ProductionBatch.PlannedEndDate）：判定別批是否因方案從準時變延誤。
        IReadOnlyDictionary<string, DateTime> BatchPlannedEnd,
        // (資源, 日期) → 加班空間。資源＝機台代碼，或未登錄線別之生產線的工作中心代碼（與排程引擎的資源鍵相同）。
        IReadOnlyDictionary<(string Resource, DateOnly Date), OvertimeDay> OvertimeRoom);

    /// <summary>在某資源某日「再加」幾分鐘班（加在既有加班之上）。</summary>
    public sealed record OvertimeGrant(string Resource, DateOnly Date, int Minutes);

    /// <summary>
    /// 方案加班在當天的時窗（工廠當地牆鐘時刻）：接在試算當時那天最後一段之後。
    /// 套用後比對（D6）以「目前日曆那天最後一段結束 ≥ <paramref name="End"/>」判斷加班已排上。
    /// </summary>
    public sealed record OvertimeWindow(string Resource, DateOnly Date, DateTime Start, DateTime End);

    /// <summary>把目標批的某道工序視為委外、需 <c>Days</c> 個工作日（試算者輸入，可行性未經確認）。</summary>
    public sealed record OutsourceTrial(string WorkOrderId, int OperationSeq, int Days);

    /// <summary>一組槓桿：都只動目標批（優先序、鎖定、委外）或指定資源與日期（加班）。</summary>
    public sealed record WhatIfLevers(
        int? Priority = null,
        bool Unlock = false,
        IReadOnlyList<OvertimeGrant>? Overtime = null,
        IReadOnlyList<OutsourceTrial>? Outsource = null)
    {
        public static readonly WhatIfLevers None = new();
        public int OvertimeTotalMinutes => Overtime?.Sum(g => g.Minutes) ?? 0;
    }

    /// <summary>試算者勾選的槓桿與上限，以及計算預算（D2、D3）。</summary>
    public sealed record DeliveryWhatIfOptions(
        bool AllowUnlock = true,
        bool AllowOvertime = true,
        // 每台每天在工作日曆原有加班之上最多再加幾分鐘（試算者輸入；再受實體上限與不跨午夜限制）
        int MaxOvertimeMinutesPerDay = int.MaxValue,
        bool AllowPriority = true,
        // 不越過優先序 ≤ 此值的批（0＝不保護）
        int ProtectPriorityUpTo = 0,
        IReadOnlyList<OutsourceTrial>? OutsourceTrials = null,
        int MaxEvaluations = 50,
        TimeSpan? MaxDuration = null);

    /// <summary>
    /// 試算要求：目標批、交期（完工時刻不得晚於它，與「預計延遲」同口徑）、排序規則與凍結時界。
    /// 畫面一律帶本廠自動重排的規則與時界（<see cref="AutoScheduleSettings"/>）：基準＝下一次自動重排會排出的結果。
    /// </summary>
    public sealed record DeliveryWhatIfRequest(
        string BatchId, DateTime DueBy, ScheduleRule Rule, DeliveryWhatIfOptions Options, TimeSpan? FreezeWindow = null);

    /// <summary>
    /// 關鍵路徑上的一步：目標批某道工序裡最晚完工的那張派工。
    /// <c>Ready</c>＝前一道工序完工（含移轉／等候）；<c>Start − Ready</c> 是在機台前排隊的時間。
    /// 委外工序 <c>Resource</c> 為 null。
    /// </summary>
    public sealed record CriticalStep(
        string DispatchId, string WorkOrderId, int OperationSeq, string? Resource,
        DateTime Ready, DateTime Start, DateTime End)
    {
        public TimeSpan Wait => Start > Ready ? Start - Ready : TimeSpan.Zero;
        public TimeSpan Work => End - Start;
    }

    /// <summary>一次規劃後目標批的狀況。<c>Completion</c> 為 null＝目標批有派工在排程視窗內排不進。</summary>
    public sealed record BatchOutcome(
        DateTime? Completion,
        IReadOnlyList<CriticalStep> CriticalPath,
        // 瓶頸候選，依「排隊時間、工時」由大到小；第一個就是 D3 的瓶頸
        IReadOnlyList<CriticalStep> Bottlenecks);

    /// <summary>與基準相比完工延後（或變成排不進）的別批（D4）。</summary>
    public sealed record AffectedBatch(
        string BatchId, DateTime? BaselineEnd, DateTime? PlanEnd, DateTime? PlannedEnd, bool BecameLate)
    {
        /// <summary>延後多久；方案中排不進時為 null。</summary>
        public TimeSpan? Delay => PlanEnd is { } p && BaselineEnd is { } b ? p - b : null;
    }

    /// <summary>
    /// 方案種類（D3 4）。解除鎖定代價最低、是其他方案的起點；單靠它就達標時只回這一個方案（UnlockOnly）。
    /// </summary>
    public enum WhatIfPlanKind { UnlockOnly, OvertimeOnly, PriorityOnly, Combined }

    /// <summary>為何不提供優先序槓桿。</summary>
    public enum PriorityLeverState { Available, NotAllowed, RuleNotPriority, AlreadyAtFloor }

    /// <summary>一個方案與它的代價（D4）。</summary>
    public sealed record WhatIfPlanResult(
        WhatIfPlanKind Kind,
        WhatIfLevers Levers,
        BatchOutcome Outcome,
        bool MeetsDue,
        int? PriorityFrom,
        // 解除鎖定的派工（目標批自己的）
        IReadOnlyList<string> UnlockedDispatchIds,
        IReadOnlyList<AffectedBatch> Affected,
        // 解除鎖定的派工在方案中排到的機台（null＝排不進）。系統沒有「解除鎖定」的畫面，
        // 套用方式是在排程畫面把派工改派到這台（改派會鎖在新機台；同一份輸入下結果與解鎖相同）。
        IReadOnlyDictionary<string, string?>? UnlockedTo = null,
        // 加班時窗（第 4 步起記錄；較舊的紀錄為 null＝比對時無法判斷加班是否已排上）
        IReadOnlyList<OvertimeWindow>? OvertimeWindows = null)
    {
        public int OvertimeTotalMinutes => Levers.OvertimeTotalMinutes;
        /// <summary>方案含試算委外：天數是試算者輸入的，可行性未經確認。</summary>
        public bool HasUnverifiedOutsource => Levers.Outsource is { Count: > 0 };
        /// <summary>有別批因此從準時變延誤——畫面要特別標示。</summary>
        public bool MakesOthersLate => Affected.Any(a => a.BecameLate);
    }

    /// <summary>試算結果：基準、最多三個方案、計算量與是否窮舉。</summary>
    public sealed record DeliveryWhatIfResult(
        string BatchId,
        DateTime DueBy,
        DateTime DataAsOf,
        long CalendarFingerprint,
        BatchOutcome Baseline,
        bool BaselineMeetsDue,
        IReadOnlyList<WhatIfPlanResult> Plans,
        PriorityLeverState PriorityLever,
        int Evaluations,
        // false＝預算用完、還有沒試的組合（畫面標「未窮舉」）
        bool Exhaustive,
        // 規劃用的「現在」（快照的 Today，工廠當地牆鐘時刻）。甘特預覽以它重載快照重播方案；舊紀錄沒有＝不能預覽
        DateTime? Today = null)
    {
        /// <summary>完工最早的結果（基準或方案）；全部排不進時為 null。用來回答「最接近的日期、還差多少」。</summary>
        public DateTime? BestCompletion
        {
            get
            {
                var best = Baseline.Completion;
                foreach (var p in Plans)
                    if (p.Outcome.Completion is { } c && (best == null || c < best)) best = c;
                return best;
            }
        }
    }

    /// <summary>試算輸入不合法（畫面依 <see cref="Code"/> 顯示在地化訊息）。</summary>
    public sealed class DeliveryWhatIfInputException : ArgumentException
    {
        public string Code { get; }
        public DeliveryWhatIfInputException(string code, string detail) : base($"{code}: {detail}") => Code = code;

        public const string BatchNotFound        = "BatchNotFound";
        public const string PriorityBelowOne     = "PriorityBelowOne";
        public const string OutsourceDays        = "OutsourceDays";
        public const string OutsourceNotInBatch  = "OutsourceNotInBatch";
        public const string OutsourceNotPending  = "OutsourceNotPending";
        public const string OvertimeNoShift      = "OvertimeNoShift";
        public const string OvertimeOverCap      = "OvertimeOverCap";
        public const string OvertimeUnknownResource = "OvertimeUnknownResource";
    }
}
