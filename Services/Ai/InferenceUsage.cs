namespace SmartFactory.MES.Services.Ai;

/// <summary>
/// 一次推論呼叫的結果（B6 規格 D1）。存進用量紀錄的 <c>Outcome</c> 欄位，值是穩定的代碼。
///
/// <para><b>七類而不是「成功／失敗」兩類</b>：容量規劃最需要的「忙碌拒絕」代表沒被滿足的需求，
/// 和「服務掛了」「逾時」的處理方式完全不同；混在一起就回到 2026-12-22 以前「只能解析日誌文字」的狀態。</para>
/// </summary>
public static class InferenceOutcome
{
    /// <summary>拿到可用的回應。</summary>
    public const string Completed = "Completed";

    /// <summary>回應到了但不能用：被截斷、空內容、嵌入數量或維度不對。算力花了，答案沒有。</summary>
    public const string Discarded = "Discarded";

    /// <summary>閘門擋下、沒有送出。原因見 <see cref="InferenceBusyCategory"/>。</summary>
    public const string Busy = "Busy";

    /// <summary>斷路器開著、沒有送出。</summary>
    public const string Unavailable = "Unavailable";

    /// <summary>已送出，時限內沒有回應。</summary>
    public const string Timeout = "Timeout";

    /// <summary>連線失敗、HTTP 錯誤、回應無法解析、串流中途被切斷。</summary>
    public const string Failed = "Failed";

    /// <summary>使用者取消或應用程式關閉。</summary>
    public const string Cancelled = "Cancelled";

    public static readonly IReadOnlySet<string> All = new HashSet<string>(StringComparer.Ordinal)
    {
        Completed, Discarded, Busy, Unavailable, Timeout, Failed, Cancelled,
    };
}

/// <summary>
/// 忙碌拒絕的三種原因（存進 <c>ErrorCategory</c>）。
///
/// <para><see cref="UserInFlight"/> 反映的是使用者行為（開了兩個分頁），不是容量不足——
/// 容量提示（D6）不計這一種。</para>
/// </summary>
public static class InferenceBusyCategory
{
    public const string QueueFull = "QueueFull";
    public const string UserInFlight = "UserInFlight";
    public const string NoSlotInTime = "NoSlotInTime";
}

/// <summary>出口的方法（D3「階段」）。</summary>
public static class InferenceStage
{
    public const string ToolSelect = "ToolSelect";
    public const string Chat = "Chat";
    public const string ChatStream = "ChatStream";
    public const string QueryEmbed = "QueryEmbed";
    public const string IndexEmbed = "IndexEmbed";
}

/// <summary>車道（存進 <c>Lane</c>）。與 QA 模組的 <c>InferenceLane</c> 同義，這裡用字串以免共用層依賴 QA。</summary>
public static class InferenceUsageLane
{
    public const string Interactive = "Interactive";
    public const string Background = "Background";
}

/// <summary>
/// 出口量到的一次呼叫。**只有數字與代碼，沒有內容**（D2：提問、答案、提示詞、檢索段落、工具參數一律不記）。
///
/// <para>廠別、使用者、功能、關聯鍵不在這裡：由記錄器從目前的 HTTP 情境或背景範圍補上（D3），
/// 出口不必知道是誰在呼叫，呼叫端也不必傳。</para>
/// </summary>
public sealed class InferenceUsageEntry
{
    /// <summary>呼叫進入出口的時刻（UTC）。</summary>
    public DateTime StartedAtUtc { get; init; }

    public string Stage { get; init; } = "";
    public string Lane { get; init; } = InferenceUsageLane.Interactive;

    /// <summary>推論主機（只到 scheme://host:port，不含帳密與路徑）。</summary>
    public string Host { get; init; } = "";

    /// <summary>回應中的模型名稱；沒拿到回應時是組態的名稱。</summary>
    public string? Model { get; set; }

    public string Outcome { get; set; } = "";

    /// <summary>錯誤類別代碼（忙碌原因、Connect、Http404、Parse…）。訊息全文只留在應用程式日誌。</summary>
    public string? ErrorCategory { get; set; }

    /// <summary>進閘門到取得名額（或被拒）的毫秒數。斷路器開著、根本沒排隊時為 null。</summary>
    public int? WaitMs { get; set; }

    /// <summary>取得名額到收完回應的毫秒數（名額內牆鐘）。沒拿到名額時為 null。</summary>
    public int? SlotMs { get; set; }

    // ── 服務端回報（Ollama 原生 API 的 *_duration，奈秒換毫秒）。沒有回應時為 null ──
    public int? LoadMs { get; set; }
    public int? PromptEvalMs { get; set; }
    public int? EvalMs { get; set; }
    public int? ServerTotalMs { get; set; }

    public int? PromptTokens { get; set; }
    public int? EvalTokens { get; set; }

    /// <summary>嵌入的輸入筆數；生成為 null。</summary>
    public int? InputCount { get; init; }

    /// <summary>串流中途取消或切斷、收不到最後一行：服務端數字缺，只記應用端時間，不推估（D4）。</summary>
    public bool Incomplete { get; set; }
}

/// <summary>
/// 推論用量記錄器（B6 D1）。實作在 RPT 模組（一定會註冊的模組），出口（<c>OllamaClient</c>，
/// 日後 B4 的辨識轉接器）呼叫它。
///
/// <para><b>契約：不擲例外、自己限時。</b>計量只是附帶的，不能拖垮提問——寫不進去只記警告。
/// 也**不收取消權杖**：使用者取消時請求的權杖已經觸發，照用的話「取消」那一筆正好寫不進去（D5）。</para>
/// </summary>
public interface IInferenceUsageRecorder
{
    Task RecordAsync(InferenceUsageEntry entry);
}

/// <summary>不記錄。只給直接 new 出口的既有測試用；正式路徑一律由 DI 注入。</summary>
public sealed class NullInferenceUsageRecorder : IInferenceUsageRecorder
{
    public static readonly NullInferenceUsageRecorder Instance = new();
    public Task RecordAsync(InferenceUsageEntry entry) => Task.CompletedTask;
}

/// <summary>
/// 背景工作的功能歸屬（D3）。背景工作沒有 HTTP 情境，由工作本身在執行期間開一個範圍，
/// 範圍內的推論都歸到這個工作名下；同一次執行共用一個關聯鍵。
///
/// <para>用 <see cref="AsyncLocal{T}"/>：跟著 async 流程走，並行的兩個工作互不干擾，
/// 範圍結束（dispose）就回到外層的值。</para>
/// </summary>
public static class InferenceUsageScope
{
    /// <summary>背景工作功能鍵的前綴。報表靠它分辨「端點」與「背景工作」。</summary>
    public const string JobPrefix = "Job.";

    private static readonly AsyncLocal<Frame?> CurrentFrame = new();

    /// <summary>目前範圍的功能鍵；不在任何範圍內時為 null。</summary>
    public static string? CurrentFeature => CurrentFrame.Value?.Feature;

    /// <summary>目前範圍的關聯鍵；不在任何範圍內時為 null。</summary>
    public static string? CurrentCorrelation => CurrentFrame.Value?.Correlation;

    /// <summary>
    /// 開一個背景工作範圍。功能鍵為 <c>Job.{jobKey}</c>。<paramref name="jobKey"/> 用型別名稱這種
    /// 穩定的代碼，不用顯示名稱——顯示名稱會隨語系與改字而變，歷史資料就對不起來。
    /// </summary>
    public static IDisposable BeginJob(string jobKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobKey);
        var previous = CurrentFrame.Value;
        CurrentFrame.Value = new Frame(JobPrefix + jobKey, Guid.NewGuid().ToString("N"));
        return new Restore(previous);
    }

    private sealed record Frame(string Feature, string Correlation);

    private sealed class Restore : IDisposable
    {
        private readonly Frame? _previous;
        private int _disposed;
        public Restore(Frame? previous) => _previous = previous;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            CurrentFrame.Value = _previous;
        }
    }
}
