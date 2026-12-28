using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.IntegrationTests.MFG;
using SmartFactory.MES.Modules.ACT.Models;
using SmartFactory.MES.Modules.ACT.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.Postings
{
    /// <summary>
    /// 取消月結＝期間 Closing→Open ＋ 清單步驟 8 退回 Pending，兩者必須同一筆交易。
    ///
    /// <para>原本 <c>AccountingPeriodService.CancelClosingAsync</c> 先自己 SaveChanges，
    /// 步驟 8 再另存一次。2026-12-04 nightly 的 MonthEndBatchUiTests 在兩次提交之間讀到
    /// 「期間已 Open、步驟 8 仍 Completed」——那正是服務註解說「不能各說各話」的狀態；
    /// 第二次存檔若失敗，這個狀態就會永久留下。</para>
    ///
    /// <para>用真 PostgreSQL 觸發器讓步驟 8 的 UPDATE 失敗：InMemory 不支援交易，
    /// 服務層單元測試對這種缺陷全綠。觸發器只認本測試專屬的遠期清單，結束一律拆掉。</para>
    /// </summary>
    [Collection("ScheduleIntegration")]
    public class MonthEndCancelClosingAtomicityTests : PostingResidueTestBase
    {
        private const string PeriodId    = "209703";
        private const string ChecklistId = "209703-P1";

        public MonthEndCancelClosingAtomicityTests(AuthedScheduleFactory factory) : base(factory) { }

        public override void Dispose()
        {
            using (var scope = NewScope(out var db))
            {
                db.Database.ExecuteSqlRaw(DropTriggerSql);
                Cleanup(db);
            }
            base.Dispose();
        }

        private const string DropTriggerSql = """
            DROP TRIGGER IF EXISTS it_fail_step8_209703 ON "ChecklistItems";
            DROP FUNCTION IF EXISTS it_fail_step8_209703();
            """;

        private static void Cleanup(Microsoft.EntityFrameworkCore.DbContext db) =>
            db.Database.ExecuteSqlRaw("""
                DELETE FROM "ChecklistItems"      WHERE "ChecklistId" = '209703-P1';
                DELETE FROM "MonthEndChecklists"  WHERE "ChecklistId" = '209703-P1';
                DELETE FROM "AccountingPeriods"   WHERE "PeriodId"    = '209703';
                """);

        [Fact]
        public async Task 步驟8寫回失敗時_期間狀態一併回滾_仍停在Closing()
        {
            using (var scope = NewScope(out var db))
            {
                db.Database.ExecuteSqlRaw(DropTriggerSql);
                Cleanup(db);
                db.AccountingPeriods.Add(new AccountingPeriod
                {
                    PeriodId  = PeriodId,
                    PlantId   = Plant,
                    Year      = 2097,
                    Month     = 3,
                    StartDate = new DateOnly(2097, 3, 1),
                    EndDate   = new DateOnly(2097, 3, 31),
                    Status    = PeriodStatus.Closing,
                });
                await db.SaveChangesAsync();

                var monthEnd = scope.ServiceProvider.GetRequiredService<IMonthEndService>();
                await monthEnd.InitChecklistAsync(PeriodId, Plant);
                db.Database.ExecuteSqlRaw("""
                    UPDATE "ChecklistItems" SET "Status" = 2 WHERE "ChecklistId" = '209703-P1' AND "StepNo" = 8;
                    CREATE FUNCTION it_fail_step8_209703() RETURNS trigger LANGUAGE plpgsql AS
                      $$ BEGIN RAISE EXCEPTION 'it_fail_step8_209703'; END $$;
                    CREATE TRIGGER it_fail_step8_209703 BEFORE UPDATE ON "ChecklistItems"
                      FOR EACH ROW WHEN (NEW."ChecklistId" = '209703-P1' AND NEW."StepNo" = 8)
                      EXECUTE FUNCTION it_fail_step8_209703();
                    """);
            }

            using (var scope = NewScope(out _))
            {
                var monthEnd = scope.ServiceProvider.GetRequiredService<IMonthEndService>();
                await Assert.ThrowsAnyAsync<Exception>(
                    () => monthEnd.CancelClosingByPeriodAsync(PeriodId, Plant, "it"));
            }

            using (var scope = NewScope(out var db))
            {
                var status = await db.AccountingPeriods.AsNoTracking()
                    .Where(p => p.PeriodId == PeriodId && p.PlantId == Plant)
                    .Select(p => p.Status).SingleAsync();
                Assert.Equal(PeriodStatus.Closing, status);
                var step8 = await db.ChecklistItems.AsNoTracking()
                    .Where(i => i.ChecklistId == ChecklistId && i.StepNo == 8)
                    .Select(i => i.Status).SingleAsync();
                Assert.Equal(ChecklistItemStatus.Completed, step8);
            }
        }
    }
}
