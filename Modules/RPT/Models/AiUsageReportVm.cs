using SmartFactory.MES.Modules.RPT.Services.AiUsage;
using SmartFactory.MES.Services.Ai;

namespace SmartFactory.MES.Modules.RPT.Models
{
    /// <summary>
    /// 依功能與階段的一列（B6 D6）。值型別：唯讀渲染與 Excel 匯出用，沒有表單繫結。
    /// <b>沒有使用者欄位</b>（D7：彙總與匯出都不含使用者識別）。
    /// </summary>
    public readonly record struct AiUsageFeatureRow(
        string Feature, string Stage,
        int Questions, int Calls, int IncompleteCalls,
        long InferenceMs, long LoadMs, long PromptTokens, long EvalTokens,
        int Completed, int Discarded, int Busy, int Failed, int Cancelled);

    /// <summary>
    /// 「AI 用量」畫面（B6 D6）。唯讀投影：明細與彙總都以 SQL 寫入，這裡只讀。
    ///
    /// <para><b>兩種資料來源</b>：期間超過明細保留期時，總覽與「依功能與階段」的較早日子讀每日彙總，
    /// 其餘讀明細；只有明細才算得出的區塊（百分位數、熱圖、速度、集中度）只涵蓋 <see cref="DetailFromUtc"/> 之後，
    /// 畫面以 <see cref="DetailPartial"/> 標示。</para>
    /// </summary>
    public class AiUsageReportVm
    {
        public string Period { get; set; } = AiUsagePeriods.Default;
        public string? Host { get; set; }
        public IReadOnlyList<string> Hosts { get; set; } = Array.Empty<string>();

        public DateTime WindowStartUtc { get; set; }
        public DateTime WindowEndUtc { get; set; }
        /// <summary>只有明細才算得出的區塊從這個時間點開始。</summary>
        public DateTime DetailFromUtc { get; set; }
        /// <summary>期間的前段只剩每日彙總（明細已過保留期）。</summary>
        public bool DetailPartial { get; set; }
        public int DetailRetentionDays { get; set; }

        /// <summary>AI 功能（手冊問答）有沒有開。沒開時畫面顯示「未啟用」說明，仍照常顯示歷史資料。</summary>
        public bool AiEnabled { get; set; }

        /// <summary>各模型目前跑在 GPU 或 CPU。null＝沒有推論服務可問（關燈部署）。</summary>
        public IReadOnlyList<ModelResidency>? Residency { get; set; }
        /// <summary>問了但問不到（連不上、逾時）。</summary>
        public bool ResidencyUnavailable { get; set; }

        public CapacityThresholds Thresholds { get; set; } = CapacityThresholds.Default;
        /// <summary>前一日的容量評估（全部推論主機，與每日彙總排程同一份判定）。</summary>
        public CapacityAssessment? Capacity { get; set; }

        // ── 總覽 ──
        public int Questions { get; set; }
        public int Calls { get; set; }
        public long InferenceMs { get; set; }
        public long LoadMs { get; set; }
        public int Busy { get; set; }
        public int Discarded { get; set; }
        public int Failed { get; set; }
        public int Cancelled { get; set; }
        public int IncompleteCalls { get; set; }
        public int? WaitP50Ms { get; set; }
        public int? WaitP90Ms { get; set; }
        public int? UserWaitP50Ms { get; set; }
        public int? UserWaitP90Ms { get; set; }

        public IReadOnlyList<AiUsageFeatureRow> Features { get; set; } = Array.Empty<AiUsageFeatureRow>();

        // ── 時段 ──
        /// <summary>[星期一＝0…, 小時] 的佔用率（0–1）；null＝期間沒涵蓋。</summary>
        public double?[,] Occupancy { get; set; } = new double?[7, 24];
        public int[,] BusyByHour { get; set; } = new int[7, 24];

        // ── 模型 ──
        public IReadOnlyList<ModelSpeedWeek> Speeds { get; set; } = Array.Empty<ModelSpeedWeek>();
        public IReadOnlyList<ModelLoadRow> Loads { get; set; } = Array.Empty<ModelLoadRow>();

        // ── 集中度（只有比例，不含是誰）──
        public ConcentrationResult Concentration { get; set; }

        public decimal? Pct(int part) => Calls > 0 ? part * 100m / Calls : null;
    }

    /// <summary>畫面可選的期間。超過明細保留期的部分讀每日彙總。</summary>
    /// <summary>
    /// 指定使用者查詢的一筆（B6 第 6 步）：時間、功能、結果、等待時間。<b>不含提問或答案內容</b>（紀錄表本來就不存）。
    /// <see cref="UserWaitMs"/> 與畫面「使用者等待」同一口徑（排隊＋占用名額，只算互動通道），見 <c>AiUsageMetrics.UserWaitMs</c>。
    /// </summary>
    public readonly record struct AiUsageUserRow(
        DateTime StartedAtLocal, string Feature, string Stage, string Outcome, string? ErrorCategory,
        bool Interactive, int? WaitMs, int? SlotMs)
    {
        public int? UserWaitMs => Interactive && WaitMs is { } w
            ? (int)Math.Min(int.MaxValue, (long)w + (SlotMs ?? 0))
            : null;
    }

    /// <summary>指定使用者查詢的對象（下拉選項）。</summary>
    public readonly record struct AiUsageUserOption(string Id, string UserName);

    /// <summary>指定使用者查詢的結果（B6 第 6 步、D7：只限系統管理員、一定要指定一位、每次查詢寫稽核事件）。</summary>
    public class AiUsageUserRecordsVm
    {
        /// <summary>一次最多列出幾筆（新的在前）。90 天明細的上限，畫面只是個案查詢，不是匯出。</summary>
        public const int MaxRows = 500;

        public string UserId { get; set; } = "";
        /// <summary>帳號已刪除時為 null（明細仍保留到保留期滿），畫面改顯示使用者代碼。</summary>
        public string? UserName { get; set; }
        public string Period { get; set; } = AiUsagePeriods.Default;
        public DateTime WindowStartUtc { get; set; }
        public DateTime WindowEndUtc { get; set; }
        public int DetailRetentionDays { get; set; }
        /// <summary>期間內的總筆數（可能大於 <see cref="Rows"/>）。</summary>
        public int Total { get; set; }
        public IReadOnlyList<AiUsageUserRow> Rows { get; set; } = Array.Empty<AiUsageUserRow>();
        public bool Truncated => Total > Rows.Count;
    }

    public static class AiUsagePeriods
    {
        public const string Hours24 = "24h";
        public const string Days7 = "7d";
        public const string Days30 = "30d";
        public const string Days90 = "90d";
        public const string Default = Days7;

        public static readonly IReadOnlyList<string> All = new[] { Hours24, Days7, Days30, Days90 };

        /// <summary>天數期間回天數（含今天）；24 小時回 null。不認得的值收斂成預設。</summary>
        public static int? DaysOf(string period) => Normalize(period) switch
        {
            Days7 => 7,
            Days30 => 30,
            Days90 => 90,
            _ => null,
        };

        public static string Normalize(string? period) =>
            period is not null && All.Contains(period) ? period : Default;
    }
}
