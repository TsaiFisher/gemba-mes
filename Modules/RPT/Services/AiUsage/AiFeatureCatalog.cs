using SmartFactory.MES.Modules._Shared;
using SmartFactory.MES.Modules.QA.Services;
using SmartFactory.MES.Modules.RPT.Services;
using SmartFactory.MES.Services.Ai;

namespace SmartFactory.MES.Modules.RPT.Services.AiUsage
{
    /// <summary>功能鍵的來源。</summary>
    public enum AiFeatureKind
    {
        /// <summary>HTTP 端點：鍵＝<c>{Controller}.{Action}</c>（<see cref="InferenceUsageRecorder.FeatureOf"/>）。</summary>
        Endpoint,
        /// <summary>背景工作：鍵＝<c>Job.{名稱}</c>（<see cref="InferenceUsageScope.BeginJob"/>）。</summary>
        Job,
        /// <summary>沒有 HTTP 情境也沒有背景範圍（<see cref="InferenceUsageRecorder.UnattributedFeature"/>）。</summary>
        Special,
    }

    /// <summary>
    /// 一個功能鍵的顯示名稱。<paramref name="Aliases"/>：端點改名後的舊鍵——明細與彙總存的是當時的鍵，
    /// 改名後舊資料要照樣顯示成同一個功能，不能變成「未登錄」。
    /// </summary>
    public sealed record AiFeatureEntry(string Key, string ResourceKey, AiFeatureKind Kind, params string[] Aliases);

    /// <summary>
    /// 功能鍵 → 顯示名稱（B6 D3、§6 一致性規則 R48）。
    ///
    /// <para>功能歸屬是自動判定的（呼叫端不必標記），所以新的 AI 端點上線時，它的用量會<b>自動</b>出現在報表上——
    /// 只是顯示成原始鍵加「未登錄」標記。R48 讓這件事在 build 時就紅：掛了 AI 類限流規則的動作都要在這裡，
    /// 這裡的端點鍵也都要對得到真正存在的動作，不留過期的鍵。</para>
    ///
    /// <para>名稱放在 <c>ProjectZMessageResource</c>（<see cref="PzText"/>）而不是畫面的 resx：
    /// 畫面與 Excel 匯出都要用，同一份名稱只寫一次。</para>
    /// </summary>
    public static class AiFeatureCatalog
    {
        /// <summary>
        /// AI 類的限流規則（R48 據此找出「AI 端點」）。B4 的語音限流上線時加在這裡。
        /// </summary>
        public static readonly IReadOnlyList<string> AiRateLimitPolicies = new[] { QaAskRateLimitPolicy.Name };

        public static readonly IReadOnlyList<AiFeatureEntry> Entries = new AiFeatureEntry[]
        {
            new("QaAssistant.Ask", "AiFeature_QaAsk", AiFeatureKind.Endpoint),
            new("QaAssistant.AskStream", "AiFeature_QaAskStream", AiFeatureKind.Endpoint),
            new("QaAssistant.AskData", "AiFeature_QaAskData", AiFeatureKind.Endpoint),
            new("QaAssistant.ConfirmData", "AiFeature_QaConfirmData", AiFeatureKind.Endpoint),
            // 手動重建索引（§12.7）：不掛限流（CanUpdate 才進得來），但它會補嵌入，一樣佔推論名額。
            new("QaAssistant.Rebuild", "AiFeature_QaRebuild", AiFeatureKind.Endpoint),
            new(InferenceUsageScope.JobPrefix + DocIndexBackgroundService.UsageJobKey, "AiFeature_DocIndex", AiFeatureKind.Job),
            new(InferenceUsageRecorder.UnattributedFeature, "AiFeature_Unattributed", AiFeatureKind.Special),
        };

        private static readonly Dictionary<string, AiFeatureEntry> ByKey = Entries
            .SelectMany(e => e.Aliases.Prepend(e.Key).Select(k => (k, e)))
            .ToDictionary(x => x.k, x => x.e, StringComparer.Ordinal);

        /// <summary>查鍵（含別名）。查不到回 null＝未登錄。</summary>
        public static AiFeatureEntry? Find(string? key) =>
            key is not null && ByKey.TryGetValue(key, out var e) ? e : null;

        /// <summary>顯示名稱；未登錄時回原始鍵（畫面另加「未登錄」標記），不吞掉、不顯示空白。</summary>
        public static string DisplayName(string? key) =>
            Find(key) is { } e ? PzText.Get(e.ResourceKey) : key ?? string.Empty;

        /// <summary>把別名收斂成正式鍵，讓改名前後的資料合併成同一列。未登錄的鍵原樣回傳。</summary>
        public static string Canonical(string key) => Find(key)?.Key ?? key;
    }
}
