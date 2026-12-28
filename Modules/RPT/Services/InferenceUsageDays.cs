using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules.RPT.Services
{
    /// <summary>
    /// 推論用量的日界（B6 D5）：每日彙總排程與「AI 用量」畫面<b>共用這一個時區</b>。
    ///
    /// <para>排程沒有登入者，<see cref="IDateTimeService"/> 在那裡一律退回 <see cref="DateTimeService.FallbackTimeZoneId"/>；
    /// 畫面卻有登入者，同一個服務會換成廠別或個人時區。兩邊若各用各的，畫面把明細依使用者時區切日、
    /// 再接上依系統時區切的每日彙總，交界那一天就會少算或重算。所以日界寫死在這裡，不經登入者。
    /// 只影響「哪幾筆算同一天」；畫面上的時刻與熱圖仍依檢視者的時區顯示。</para>
    /// </summary>
    public static class InferenceUsageDays
    {
        public static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById(DateTimeService.FallbackTimeZoneId);

        public static DateOnly DayOf(DateTime utc) =>
            DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone));

        public static DateTime DayStartUtc(DateOnly day) =>
            TimeZoneInfo.ConvertTimeToUtc(day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified), Zone);
    }
}
