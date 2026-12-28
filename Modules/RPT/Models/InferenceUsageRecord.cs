using System.ComponentModel.DataAnnotations;

namespace SmartFactory.MES.Modules.RPT.Models
{
    /// <summary>
    /// 推論用量明細：送到推論服務的每一次呼叫一筆，**沒有送出去的也記**（忙碌拒絕、服務中斷）——B6 規格 D1、D2。
    ///
    /// <para><b>只記數字與代碼，不記內容</b>：提問、答案、提示詞、檢索到的段落、工具參數一律不存。
    /// 文字欄位只有下面這幾個代碼類欄位、各有長度上限；<c>InferenceUsageSchemaTests</c> 以白名單鎖住，
    /// 日後有人加「提問」欄位，測試就會紅。</para>
    ///
    /// <para><b>不實作 <c>IPlantEntity</c></b>：推論主機是全公司共用的資源，容量要跨廠看；背景工作本來就沒有廠別。
    /// 廠別欄位只用於分組，查詢不經全域過濾。</para>
    ///
    /// <para><b>寫入不經 EF 存檔</b>（<c>InferenceUsageRecorder</c> 用參數化 SQL），理由同現場遙測：
    /// 經 SaveChanges 的每一筆都會被稽核攔截器記一筆 AuditLog。</para>
    ///
    /// <para>保留期：預設 90 天（7–365，不提供永久保留），到期前一定先彙總進 <see cref="InferenceUsageDaily"/>。</para>
    /// </summary>
    public class InferenceUsageRecord
    {
        [Key]
        public long Id { get; set; }

        /// <summary>呼叫進入出口的時刻（UTC）。</summary>
        public DateTime StartedAt { get; set; }

        /// <summary>呼叫當下登入者所在的廠；背景工作為 null。只用於分組。</summary>
        [MaxLength(10)]
        public string? PlantId { get; set; }

        /// <summary>Identity 主鍵；顯示時再對照名稱。背景工作為 null。**只用於個案調查，不做排名**（§9 #1）。</summary>
        [MaxLength(450)]
        public string? UserId { get; set; }

        /// <summary>功能鍵：觸發這次推論的端點（<c>QaAssistant.AskStream</c>）或背景工作（<c>Job.DocIndex</c>）；
        /// 兩者都取不到時為 <c>Unattributed</c>。</summary>
        [Required, MaxLength(100)]
        public string Feature { get; set; } = "";

        /// <summary>出口的方法（<c>Services.Ai.InferenceStage</c>）。</summary>
        [Required, MaxLength(20)]
        public string Stage { get; set; } = "";

        /// <summary>同一次請求（或同一次背景執行）內的多次推論共用一個鍵；「提問數」以它去重。</summary>
        [MaxLength(64)]
        public string? CorrelationKey { get; set; }

        /// <summary>車道：Interactive／Background。</summary>
        [Required, MaxLength(12)]
        public string Lane { get; set; } = "";

        /// <summary>推論主機（scheme://host:port）。</summary>
        [Required, MaxLength(200)]
        public string Host { get; set; } = "";

        [MaxLength(100)]
        public string? Model { get; set; }

        /// <summary>結果（<c>Services.Ai.InferenceOutcome</c> 的七類）。</summary>
        [Required, MaxLength(16)]
        public string Outcome { get; set; } = "";

        /// <summary>錯誤類別代碼（忙碌原因、Connect、Http404、Truncated…）。訊息全文只留在應用程式日誌。</summary>
        [MaxLength(24)]
        public string? ErrorCategory { get; set; }

        // ── 應用端時間（毫秒）：使用者等待時間＝兩者相加。**不可用服務端的 total 代替**（D4）──

        /// <summary>進閘門到取得名額（或被拒）。</summary>
        public int? WaitMs { get; set; }

        /// <summary>取得名額到收完回應。沒拿到名額時為 null。</summary>
        public int? SlotMs { get; set; }

        // ── 服務端時間（毫秒）：沒有回應時為 null ──

        /// <summary>模型載入（<c>load_duration</c>）。**不算進提問者的推論時間**（D4）。</summary>
        public int? LoadMs { get; set; }

        public int? PromptEvalMs { get; set; }
        public int? EvalMs { get; set; }
        public int? ServerTotalMs { get; set; }

        public int? PromptTokens { get; set; }
        public int? EvalTokens { get; set; }

        /// <summary>嵌入的輸入筆數；生成為 null。</summary>
        public int? InputCount { get; set; }

        /// <summary>送出後收不到最後一行（中途取消、串流切斷）：只有應用端時間，不推估。</summary>
        public bool Incomplete { get; set; }
    }

    /// <summary>
    /// 推論用量每日彙總（B6 D5）。鍵為日期（系統顯示時區）、廠別、功能、階段、模型、主機、結果——**沒有使用者**：
    /// 個人層級的資料隨明細一起到期，不會因為彙總要留三年就變成三年的個人紀錄（§9 #3）。
    ///
    /// <para>同一天重跑時整天覆寫，不會重複計算。寫入同樣不經 SaveChanges。</para>
    /// </summary>
    public class InferenceUsageDaily
    {
        [Key]
        public long Id { get; set; }

        /// <summary>系統顯示時區的日期。</summary>
        public DateOnly Day { get; set; }

        [MaxLength(10)]
        public string? PlantId { get; set; }

        [Required, MaxLength(100)]
        public string Feature { get; set; } = "";

        [Required, MaxLength(20)]
        public string Stage { get; set; } = "";

        [Required, MaxLength(200)]
        public string Host { get; set; } = "";

        [MaxLength(100)]
        public string? Model { get; set; }

        [Required, MaxLength(16)]
        public string Outcome { get; set; } = "";

        /// <summary>推論呼叫數。</summary>
        public int Calls { get; set; }

        /// <summary>
        /// 提問數：互動車道上相異的關聯鍵，**記在該鍵最早那一筆所屬的列**。
        /// 同一題的嵌入與生成落在不同階段的列，各記一次的話，跨列加總就會把一題算成兩題。
        /// </summary>
        public int Questions { get; set; }

        public int IncompleteCalls { get; set; }

        public long WaitMs { get; set; }
        public long SlotMs { get; set; }
        public long LoadMs { get; set; }

        /// <summary>
        /// 推論時間＝讀提示＋生成（D4）。嵌入的回應沒有這兩段（Ollama 0.32.14 實測），以服務端總計−載入推得。
        /// 不含載入時間。
        /// </summary>
        public long InferenceMs { get; set; }

        public long ServerTotalMs { get; set; }
        public long PromptTokens { get; set; }
        public long EvalTokens { get; set; }
        public long InputCount { get; set; }

        /// <summary>這一列彙總的時刻（UTC）。</summary>
        public DateTime AggregatedAt { get; set; }
    }
}
