using System.Globalization;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.RPT.Models;
using SmartFactory.MES.Services;
using SmartFactory.MES.Services.Ai;

namespace SmartFactory.MES.Modules.RPT.Services.AiUsage
{
    /// <summary>
    /// 容量提示的門檻（系統參數；不做廠別覆寫，推論主機是全公司共用的）。0＝不提示該項。
    /// 值型別：系統參數頁的欄位由 <c>SystemParamEnhancementFilter</c> 以字串讀寫，沒有模型繫結它。
    /// </summary>
    public readonly record struct CapacityThresholds(decimal BusyPct, int WaitP90Seconds, decimal LoadPct)
    {
        public const decimal DefaultBusyPct = 5m;
        public const int DefaultWaitP90Seconds = 60;
        public const decimal DefaultLoadPct = 20m;

        public static CapacityThresholds Default => new(DefaultBusyPct, DefaultWaitP90Seconds, DefaultLoadPct);
    }

    /// <summary>一天的容量評估（B6 D6）。值型別：唯讀渲染與日誌用。</summary>
    public readonly record struct CapacityAssessment(
        DateOnly Day,
        int InteractiveCalls, int BusyRejections, decimal? BusyPct,
        int WaitSamples, int? WaitP90Ms,
        int ServerCalls, decimal? LoadPct,
        bool ShortageByBusy, bool ShortageByWait, bool Reloading)
    {
        /// <summary>名額不足：忙碌拒絕比例或使用者等待 P90 任一超過門檻。</summary>
        public bool SlotShortage => ShortageByBusy || ShortageByWait;

        public bool Any => SlotShortage || Reloading;
    }

    /// <summary>
    /// 容量提示（B6 D6，只提示、不擋）。畫面頁首與每日彙總排程共用這一份判定，兩邊說的才會是同一件事。
    ///
    /// <list type="bullet">
    /// <item><b>名額不足</b>：互動請求的忙碌拒絕比例（<b>不含「本人已有一則」</b>——那是同一個人重複送出，
    /// 加硬體也不會少），或使用者等待時間的 P90，超過門檻。</item>
    /// <item><b>模型反覆載入</b>：模型載入時間佔服務端總時間的比例超過門檻。</item>
    /// </list>
    ///
    /// <para>樣本少於 <see cref="MinSample"/> 筆的指標不提示：一天只有三題時，一次忙碌就是 33%，
    /// 那是雜訊不是容量問題。<b>不進 <c>DataAuditService</c></b>（D6：那裡以廠別為單位、部分類型擋關帳，推論容量與兩者都無關）。</para>
    /// </summary>
    public static class InferenceCapacityAdvisor
    {
        public const int MinSample = 20;

        public static CapacityAssessment Evaluate(DateOnly day, IEnumerable<InferenceUsageRecord> rows, CapacityThresholds t)
        {
            var list = rows as IReadOnlyCollection<InferenceUsageRecord> ?? rows.ToList();

            var interactive = list
                .Where(r => r.Lane == InferenceUsageLane.Interactive &&
                            !(r.Outcome == InferenceOutcome.Busy && r.ErrorCategory == InferenceBusyCategory.UserInFlight))
                .ToList();
            var busy = interactive.Count(r => r.Outcome == InferenceOutcome.Busy);
            decimal? busyPct = interactive.Count > 0 ? busy * 100m / interactive.Count : null;

            var waits = AiUsageMetrics.UserWaitMs(interactive).ToList();
            var p90 = AiUsageMetrics.Percentile(waits, 0.9);

            var server = list.Where(r => r.ServerTotalMs is > 0).ToList();
            var serverTotal = server.Sum(r => (long)r.ServerTotalMs!.Value);
            decimal? loadPct = serverTotal > 0 ? server.Sum(r => (long)(r.LoadMs ?? 0)) * 100m / serverTotal : null;

            return new CapacityAssessment(day,
                interactive.Count, busy, busyPct,
                waits.Count, p90,
                server.Count, loadPct,
                ShortageByBusy: t.BusyPct > 0 && interactive.Count >= MinSample && busyPct > t.BusyPct,
                ShortageByWait: t.WaitP90Seconds > 0 && waits.Count >= MinSample && p90 > t.WaitP90Seconds * 1000L,
                Reloading: t.LoadPct > 0 && server.Count >= MinSample && loadPct > t.LoadPct);
        }

        /// <summary>讀系統參數；空白、不是數字或負數一律退回預設，0＝不提示該項。</summary>
        public static async Task<CapacityThresholds> ResolveAsync(ISystemParamService sysParams)
        {
            var busy = ParseNonNegative(await sysParams.GetAsync(ProjectZSystemParamKeys.AiCapacityBusyPct));
            var wait = ParseNonNegative(await sysParams.GetAsync(ProjectZSystemParamKeys.AiCapacityWaitP90Seconds));
            var load = ParseNonNegative(await sysParams.GetAsync(ProjectZSystemParamKeys.AiCapacityLoadPct));
            return new CapacityThresholds(
                busy ?? CapacityThresholds.DefaultBusyPct,
                wait is { } w ? (int)Math.Min(int.MaxValue, Math.Round(w)) : CapacityThresholds.DefaultWaitP90Seconds,
                load ?? CapacityThresholds.DefaultLoadPct);
        }

        /// <summary>非負數字回傳數值，其餘（空白、不合法、負數）回 null＝用預設。系統參數頁存檔時也用這一份正規化。</summary>
        public static decimal? ParseNonNegative(string? raw) =>
            decimal.TryParse(raw?.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v >= 0 ? v : null;
    }
}
