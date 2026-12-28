using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.Internal;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models.Jobs;
using SmartFactory.MES.Services.Jobs;
using Xunit;

namespace SmartFactory.MES.Tests.Services
{
    /// <summary>
    /// 備份監控的判定（Gemini 12/1 建議⑥）。紀錄由 scripts/backup-db.sh 寫入（已實跑驗過成功／加密失敗／
    /// 連不上三條路徑），這裡釘的是 app 端怎麼解讀那些紀錄。
    /// </summary>
    public class BackupStatusServiceTests
    {
        private static readonly DateTime Now = new(2026, 12, 1, 3, 0, 0, DateTimeKind.Utc);

        private static (BackupStatusService svc, ApplicationDbContext db) Create(
            string environment = "Production", params (string k, string v)[] settings)
        {
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(settings.Select(s => new KeyValuePair<string, string?>(s.k, s.v)))
                .Build();
            var env = new HostingEnvironment { EnvironmentName = environment };
            return (new BackupStatusService(db, new MemoryCache(new MemoryCacheOptions()), config, env), db);
        }

        private static void Run(ApplicationDbContext db, double hoursAgo, bool ok, string trigger = "sh+gpg", string? error = null)
        {
            var at = Now.AddHours(-hoursAgo);
            db.ScheduledJobRuns.Add(new ScheduledJobRun
            {
                JobName = BackupStatusService.JobName, JobDate = DateOnly.FromDateTime(at), Trigger = trigger,
                StartedAtUtc = at.AddMinutes(-1), CompletedAtUtc = at, Succeeded = ok, Error = error,
            });
            db.SaveChanges();
        }

        [Fact]
        public async Task 正式環境從沒備份過_回報NeverSucceeded()
        {
            var (svc, _) = Create();
            Assert.Equal(BackupHealth.NeverSucceeded, (await svc.ComputeAsync(Now, default)).Health);
        }

        [Fact]
        public async Task 開發環境沒有任何紀錄_不監控()
        {
            var (svc, _) = Create("Development");
            Assert.Equal(BackupHealth.Ok, (await svc.ComputeAsync(Now, default)).Health);
        }

        [Fact]
        public async Task 開發環境一旦有紀錄就開始監控()
        {
            var (svc, db) = Create("Development");
            Run(db, hoursAgo: 40, ok: true, trigger: "sh");
            Assert.Equal(BackupHealth.Stale, (await svc.ComputeAsync(Now, default)).Health);
        }

        [Fact]
        public async Task 最近成功超過門檻_Stale_門檻可設定()
        {
            var (svc, db) = Create();
            Run(db, hoursAgo: 37, ok: true);
            var s = await svc.ComputeAsync(Now, default);
            Assert.Equal(BackupHealth.Stale, s.Health);
            Assert.Equal(36, s.StaleAfterHours);
            Assert.Equal(Now.AddHours(-37), s.LastSuccessUtc);

            var (svc48, db48) = Create(settings: ("Backup:StaleAfterHours", "48"));
            Run(db48, hoursAgo: 37, ok: true);
            Assert.Equal(BackupHealth.Ok, (await svc48.ComputeAsync(Now, default)).Health);
        }

        [Fact]
        public async Task 門檻內但之後又失敗了_LastRunFailed_帶出錯誤摘要()
        {
            var (svc, db) = Create();
            Run(db, hoursAgo: 20, ok: true);
            Run(db, hoursAgo: 2, ok: false, error: "stage=encrypt exit=2");
            var s = await svc.ComputeAsync(Now, default);
            Assert.Equal(BackupHealth.LastRunFailed, s.Health);
            Assert.Equal("stage=encrypt exit=2", s.LastError);
        }

        [Fact]
        public async Task 失敗之後又成功_回到正常()
        {
            var (svc, db) = Create();
            Run(db, hoursAgo: 5, ok: false, error: "stage=pg_dump exit=1");
            Run(db, hoursAgo: 1, ok: true);
            Assert.Equal(BackupHealth.Ok, (await svc.ComputeAsync(Now, default)).Health);
        }

        [Theory]
        [InlineData("sh", "Production", BackupHealth.Unprotected)]
        [InlineData("sh+gpg", "Production", BackupHealth.Ok)]
        [InlineData("sh+offsite", "Production", BackupHealth.Ok)]
        [InlineData("sh", "Development", BackupHealth.Ok)]   // 開發機本來就不加密，不提醒
        public async Task 明文落單機只在正式環境提醒(string trigger, string environment, BackupHealth expected)
        {
            var (svc, db) = Create(environment);
            Run(db, hoursAgo: 3, ok: true, trigger: trigger);
            Assert.Equal(expected, (await svc.ComputeAsync(Now, default)).Health);
        }

        [Fact]
        public async Task Monitor設off_一律不提醒_設on_開發環境也提醒()
        {
            var (off, _) = Create(settings: ("Backup:Monitor", "off"));
            Assert.Equal(BackupHealth.Ok, (await off.ComputeAsync(Now, default)).Health);

            var (on, _) = Create("Development", ("Backup:Monitor", "on"));
            Assert.Equal(BackupHealth.NeverSucceeded, (await on.ComputeAsync(Now, default)).Health);
        }

        [Fact]
        public async Task 只看DbBackup這支_其他排程的紀錄不算()
        {
            var (svc, db) = Create();
            db.ScheduledJobRuns.Add(new ScheduledJobRun
            {
                JobName = "ETA 全量校準", JobDate = DateOnly.FromDateTime(Now), Trigger = "每日排程",
                StartedAtUtc = Now, CompletedAtUtc = Now, Succeeded = true,
            });
            db.SaveChanges();
            Assert.Equal(BackupHealth.NeverSucceeded, (await svc.ComputeAsync(Now, default)).Health);
        }
    }
}
