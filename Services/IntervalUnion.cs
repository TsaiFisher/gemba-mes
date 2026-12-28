namespace SmartFactory.MES.Services;

/// <summary>
/// 時間區間的聯集（重疊只算一次）。純函式，成本、能源、設備履歷與推論佔用率共用。
///
/// <para><b>為什麼要共用</b>：同一段時間被好幾筆紀錄同時涵蓋時（生產線多人上工、推論名額大於 1 的並行呼叫），
/// 直接把各筆時長加總會重複計算——B5 查出的 OEE 第一處口徑問題就是這一類。
/// 原本只寫在 <c>ActualRateReestimationService</c>（工單製造費用），2026-12-23 由 B6
/// （<c>ai-usage-b6.md</c> D4、<c>future-outlook-2027.md</c> §8.1）抽出來；A2、B5 實作時直接用這裡。</para>
///
/// <para>結束不晚於開始的區間視為空，直接略過。相鄰（前一段的結束＝下一段的開始）視為連續。</para>
/// </summary>
public static class IntervalUnion
{
    /// <summary>合併成互不重疊、依開始時間排序的區間。</summary>
    public static List<(DateTime S, DateTime E)> Merge(IEnumerable<(DateTime S, DateTime E)> intervals)
    {
        var merged = new List<(DateTime S, DateTime E)>();
        foreach (var (s, e) in intervals.Where(x => x.E > x.S).OrderBy(x => x.S))
        {
            if (merged.Count > 0 && s <= merged[^1].E)
            {
                if (e > merged[^1].E) merged[^1] = (merged[^1].S, e);
                continue;
            }
            merged.Add((s, e));
        }
        return merged;
    }

    /// <summary>聯集的總時數。</summary>
    public static decimal Hours(IEnumerable<(DateTime S, DateTime E)> intervals) =>
        Merge(intervals).Sum(x => (decimal)(x.E - x.S).TotalHours);
}
