namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// 讓需要「同步」日曆回呼的 <see cref="WorkingTimeWalker"/> 搭配「非同步」的日曆服務使用，而不必同步等待 DB。
    ///
    /// <para>作法：walker 的回呼只讀快取；讀到快取沒有的日子就丟出內部訊號中止這一趟，
    /// 這裡 <c>await</c> 載入那天起往前進方向的一段日子，再從頭重跑 walker。
    /// walker 是純記憶體計算，重跑幾趟的成本遠小於一次 DB 往返；DB 讀取次數與原本逐日讀取相同。</para>
    ///
    /// <para>為什麼不用 <c>.GetAwaiter().GetResult()</c> 在回呼裡補讀：請求在執行緒池上跑，
    /// 同步卡住等 DB IO 會佔住執行緒，同時幾個請求就把池子吃光（一致性規則 R44）。</para>
    /// </summary>
    public static class CalendarSegmentPreloader
    {
        /// <summary>每次補讀的天數。walker 通常一次走好幾天，逐日補讀會讓重跑次數等於天數。</summary>
        public const int ChunkDays = 14;

        /// <summary>
        /// 執行 <paramref name="walk"/>；回呼缺日子時先非同步載入再重跑。
        /// </summary>
        /// <param name="cache">日曆快取（同一次計算內多次呼叫共用）。</param>
        /// <param name="load">讀取某一天的工作時段。</param>
        /// <param name="step">walker 前進方向：正推 +1、倒推 -1，決定補讀往哪一邊延伸。</param>
        /// <param name="walk">以「只讀快取」的回呼執行的同步計算；可能被執行多次，不可有副作用。</param>
        public static async Task<T> RunAsync<T>(
            IDictionary<DateOnly, IReadOnlyList<(int Start, int End)>> cache,
            Func<DateOnly, Task<IReadOnlyList<(int Start, int End)>>> load,
            int step,
            Func<Func<DateOnly, IReadOnlyList<(int Start, int End)>>, T> walk)
        {
            if (step is not (1 or -1)) throw new ArgumentOutOfRangeException(nameof(step));

            IReadOnlyList<(int Start, int End)> FromCache(DateOnly d) =>
                cache.TryGetValue(d, out var segs) ? segs : throw new MissingDay(d);

            while (true)
            {
                DateOnly missing;
                try
                {
                    return walk(FromCache);
                }
                catch (MissingDay m)
                {
                    missing = m.Date;
                }

                for (int i = 0; i < ChunkDays; i++)
                {
                    var d = missing.AddDays(i * step);
                    if (!cache.ContainsKey(d)) cache[d] = await load(d);
                }
            }
        }

        /// <summary>
        /// 內部訊號：回呼要的日子不在快取裡。刻意不繼承 <see cref="InvalidOperationException"/>——
        /// walker 用它表示「日曆涵蓋不足」，呼叫端會 catch 它退回日數版，訊號若被接走就會靜默改變結果。
        /// </summary>
        private sealed class MissingDay(DateOnly date) : Exception
        {
            public DateOnly Date { get; } = date;
        }
    }
}
