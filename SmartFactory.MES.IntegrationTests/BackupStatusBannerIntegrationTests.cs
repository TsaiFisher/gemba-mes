using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Data;
using SmartFactory.MES.IntegrationTests.MFG;
using SmartFactory.MES.Models.Jobs;
using SmartFactory.MES.Services.Jobs;
using Xunit;

namespace SmartFactory.MES.IntegrationTests
{
    /// <summary>
    /// 備份警示橫幅的真實渲染（_Layout → BackupStatusBanner ViewComponent → BackupStatusService）。
    /// 判定邏輯由 BackupStatusServiceTests 逐條釘；這裡只確認接線：紀錄寫進去，管理員頁面就看得到。
    /// </summary>
    [Collection("ScheduleIntegration")]
    public class BackupStatusBannerIntegrationTests
    {
        private readonly AuthedScheduleFactory _factory;

        public BackupStatusBannerIntegrationTests(AuthedScheduleFactory factory) => _factory = factory;

        [Fact]
        public async Task 備份逾時_管理員頁面出現橫幅_恢復後消失()
        {
            var client = _factory.CreateClient();
            try
            {
                Reset(staleHoursAgo: 72, succeeded: true);
                var stale = await client.GetStringAsync("/");
                Assert.Contains("bi-database-exclamation", stale);
                Assert.Contains("#backup-monitor", stale);

                Reset(staleHoursAgo: 1, succeeded: true);   // 開發環境＋sh 明文：不提醒
                var ok = await client.GetStringAsync("/");
                Assert.DoesNotContain("bi-database-exclamation", ok);
            }
            finally
            {
                Reset(staleHoursAgo: null, succeeded: true);
            }
        }

        /// <summary>清掉 DbBackup 紀錄（與快取），需要時再寫一筆指定時點的。</summary>
        private void Reset(double? staleHoursAgo, bool succeeded)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ScheduledJobRuns.RemoveRange(db.ScheduledJobRuns.Where(r => r.JobName == BackupStatusService.JobName));
            if (staleHoursAgo is { } h)
            {
                var at = DateTime.UtcNow.AddHours(-h);
                db.ScheduledJobRuns.Add(new ScheduledJobRun
                {
                    JobName = BackupStatusService.JobName, JobDate = DateOnly.FromDateTime(at), Trigger = "sh",
                    StartedAtUtc = at.AddMinutes(-1), CompletedAtUtc = at, Succeeded = succeeded,
                });
            }
            db.SaveChanges();
            scope.ServiceProvider.GetRequiredService<IMemoryCache>().Remove(BackupStatusService.CacheKey);
        }
    }
}
