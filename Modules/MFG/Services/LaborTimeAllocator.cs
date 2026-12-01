namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>某段時間區間。<c>End == null</c>＝還開著（涵蓋到無限遠）。<c>readonly record struct</c>：見 <c>ParsedChunk</c> 對 R5b 的說明。</summary>
    public readonly record struct WorkInterval(DateTime Start, DateTime? End);

    /// <summary>
    /// 一人多機的人工時數切分（2026-11-20，mfg-domain.md §16.3a）。
    ///
    /// <para><b>規則</b>：同一個作業員同一時刻開著 n 段上工，那一分鐘的人工就平均分給這 n 段（各 1/n）。
    /// 一人顧 4 台 4 小時，四張派工各記 1 小時，合計 4 小時——等於這個人實際在場的時間。
    /// 原本是每段各記滿 4 小時，人工成本被灌成 16 小時份。</para>
    ///
    /// <para><b>下工當下就算得出最終值</b>：要分的只是「本段 [Start, End]」裡的每一刻，
    /// 而那時還開著的其他上工必然涵蓋到現在（≥ 本段 End），已關閉的有確定的起訖——沒有未知數。
    /// 每一刻的 1/n 由各段各拿一份，所以不論誰先下工，加總都等於在場時間。</para>
    ///
    /// <para><b>製造費用不切</b>：4 台機台確實都在運轉，各自的機台時間照算（見 ProductionCostAccrualService）。</para>
    ///
    /// <para>純函式：平時入帳與月底實際費率重估共用這一份，兩邊對同一段上工的人工時數不會有兩種答案。</para>
    /// </summary>
    public static class LaborTimeAllocator
    {
        /// <summary>
        /// 本段分到的人工小時數。<paramref name="others"/>＝同一作業員的**其他**上工（可含不重疊的，會被忽略）。
        /// </summary>
        public static decimal AllocatedHours(DateTime start, DateTime end, IEnumerable<WorkInterval> others)
        {
            if (end <= start) return 0m;

            // 只留與本段重疊的部分，裁到本段範圍內
            var overlaps = others
                .Select(o => (S: o.Start < start ? start : o.Start,
                              E: o.End is { } e && e < end ? e : end))
                .Where(o => o.S < o.E)
                .ToList();
            if (overlaps.Count == 0) return Hours(end - start);

            // 切點：本段起訖＋各重疊段的起訖；每一小段內同時開著的段數是固定的
            var cuts = new SortedSet<DateTime> { start, end };
            foreach (var (s, e) in overlaps) { cuts.Add(s); cuts.Add(e); }

            var total = 0m;
            DateTime? prev = null;
            foreach (var t in cuts)
            {
                if (prev is { } p)
                {
                    var n = 1 + overlaps.Count(o => o.S <= p && o.E >= t);   // 1＝本段自己
                    total += Hours(t - p) / n;
                }
                prev = t;
            }
            return total;
        }

        private static decimal Hours(TimeSpan span) => (decimal)span.TotalHours;
    }
}
