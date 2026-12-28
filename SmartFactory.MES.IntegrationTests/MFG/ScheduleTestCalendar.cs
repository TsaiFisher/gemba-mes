using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using MfgM = SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.IntegrationTests.MFG
{
    /// <summary>
    /// 排程測試用的全廠層工作日曆：只補缺的日期，不動別的測試鋪好的時段。
    ///
    /// <para><b>為什麼每個會觸發排程的測試都要自己呼叫</b>：排程會先估算「凍結」派工
    /// （生產中／暫停等）的時段，該廠沒有日曆就丟「無法在 90 天內完成排程」。
    /// 同一個測試庫裡，別的 collection 的測試（例如 <c>DispatchConcurrencyTests</c> 在 P1
    /// 留下一張生產中、剩 97 分鐘的派工）會不會先跑，**每次執行不一定**——
    /// 2026-12-03 PR #273 CI 實測：同一份建置連跑兩次，collection 順序一翻，
    /// <c>ScheduleRunLog</c>／<c>ScheduleRunLock</c> 就從綠變紅。
    /// 2026-10-08 <c>DispatchHoldIntegrationTests</c> 踩過同一個坑，當時只修了它自己。</para>
    ///
    /// <para>時段與 <c>ScheduleRunFrozenDispatchIntegrationTests</c> 鋪的相同（每日 08:00–17:00），
    /// 不論哪個測試先跑，日曆長相都一樣，不會因順序改變別的測試的排程結果。</para>
    /// </summary>
    internal static class ScheduleTestCalendar
    {
        public const int StartMinute = 480;    // 08:00
        public const int EndMinute   = 1020;   // 17:00

        /// <summary>補齊 <paramref name="plantId"/> 自昨天起 72 天的全廠層日曆（已有的日期不動）。</summary>
        public static void EnsurePlantCalendar(ApplicationDbContext db, string plantId)
        {
            var today = DateOnly.FromDateTime(DateTime.UtcNow);
            var from  = today.AddDays(-1);
            var to    = today.AddDays(70);

            var have = db.WorkCalendarSegments.IgnoreQueryFilters()
                .Where(s => s.PlantId == plantId && s.WorkCenterId == null && s.MachineCode == null
                         && s.Date >= from && s.Date <= to)
                .Select(s => s.Date).Distinct().ToHashSet();

            for (var d = from; d <= to; d = d.AddDays(1))
                if (!have.Contains(d))
                    db.WorkCalendarSegments.Add(new MfgM.WorkCalendarSegment
                    {
                        PlantId = plantId, WorkCenterId = null, MachineCode = null,
                        Date = d, Seq = 1, StartMinute = StartMinute, EndMinute = EndMinute,
                    });

            db.SaveChanges();
        }
    }
}
