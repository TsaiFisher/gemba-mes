using SmartFactory.MES.Modules.RPT.Models;
using SmartFactory.MES.Services.Ai;

namespace SmartFactory.MES.Modules.RPT.Services
{
    /// <summary>
    /// 把一天的推論用量明細彙總成每日列（B6 D5）。純函式：同樣的明細永遠得到同樣的結果，
    /// 所以「停機多日後一次補跑」與「每天跑一次」的數字相同。
    ///
    /// <para><b>結果裡沒有使用者</b>：彙總列的鍵是日期、廠別、功能、階段、模型、主機、結果（§9 #3）。</para>
    /// </summary>
    public static class InferenceUsageAggregator
    {
        public static List<InferenceUsageDaily> Aggregate(
            DateOnly day, IReadOnlyCollection<InferenceUsageRecord> rows, DateTime aggregatedAtUtc)
        {
            // 提問數記在每個關聯鍵「最早那一筆」所屬的列：一題的查詢嵌入與生成落在不同階段的列，
            // 兩列各記一次，跨列加總就會把一題算成兩題。只算互動車道——背景工作的關聯鍵是一次執行，不是一個提問。
            var questionOwners = rows
                .Where(r => r.Lane == InferenceUsageLane.Interactive && !string.IsNullOrEmpty(r.CorrelationKey))
                .GroupBy(r => r.CorrelationKey!, StringComparer.Ordinal)
                .Select(g => g.OrderBy(r => r.StartedAt).ThenBy(r => r.Id).First())
                .ToHashSet(ReferenceEqualityComparer.Instance);

            return rows
                .GroupBy(r => (r.PlantId, r.Feature, r.Stage, r.Model, r.Host, r.Outcome))
                .OrderBy(g => g.Key.Feature, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Stage, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Outcome, StringComparer.Ordinal)
                .ThenBy(g => g.Key.PlantId, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Model, StringComparer.Ordinal)
                .ThenBy(g => g.Key.Host, StringComparer.Ordinal)
                .Select(g => new InferenceUsageDaily
                {
                    Day = day,
                    PlantId = g.Key.PlantId,
                    Feature = g.Key.Feature,
                    Stage = g.Key.Stage,
                    Model = g.Key.Model,
                    Host = g.Key.Host,
                    Outcome = g.Key.Outcome,
                    Calls = g.Count(),
                    Questions = g.Count(r => questionOwners.Contains(r)),
                    IncompleteCalls = g.Count(r => r.Incomplete),
                    WaitMs = g.Sum(r => (long)(r.WaitMs ?? 0)),
                    SlotMs = g.Sum(r => (long)(r.SlotMs ?? 0)),
                    LoadMs = g.Sum(r => (long)(r.LoadMs ?? 0)),
                    InferenceMs = g.Sum(InferenceMsOf),
                    ServerTotalMs = g.Sum(r => (long)(r.ServerTotalMs ?? 0)),
                    PromptTokens = g.Sum(r => (long)(r.PromptTokens ?? 0)),
                    EvalTokens = g.Sum(r => (long)(r.EvalTokens ?? 0)),
                    InputCount = g.Sum(r => (long)(r.InputCount ?? 0)),
                    AggregatedAt = DateTime.SpecifyKind(aggregatedAtUtc, DateTimeKind.Utc),
                })
                .ToList();
        }

        /// <summary>
        /// 推論時間＝讀提示＋生成（D4），**不含模型載入**。嵌入的回應沒有這兩段，以服務端總計−載入推得；
        /// 沒有服務端數字（忙碌、中斷、逾時、中途取消）就是 0，不推估。
        /// </summary>
        public static long InferenceMsOf(InferenceUsageRecord r)
        {
            if (r.PromptEvalMs is not null || r.EvalMs is not null)
                return (long)(r.PromptEvalMs ?? 0) + (r.EvalMs ?? 0);
            if (r.ServerTotalMs is { } total)
                return Math.Max(0L, (long)total - (r.LoadMs ?? 0));
            return 0;
        }
    }
}
