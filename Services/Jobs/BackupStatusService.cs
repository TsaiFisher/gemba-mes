using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models.Jobs;

namespace SmartFactory.MES.Services.Jobs
{
    /// <summary>管理員橫幅要顯示的備份狀況。</summary>
    public enum BackupHealth
    {
        /// <summary>不監控（開發環境且從沒有備份紀錄）或一切正常。</summary>
        Ok,
        /// <summary>從來沒有成功的備份紀錄。</summary>
        NeverSucceeded,
        /// <summary>最近一次成功距今超過門檻。</summary>
        Stale,
        /// <summary>還在門檻內，但最近一次執行失敗了。</summary>
        LastRunFailed,
        /// <summary>正常備份中，但最近一次成功的備份既未加密也未異地（正式環境才提醒）。</summary>
        Unprotected,
    }

    public sealed record BackupStatus(
        BackupHealth Health,
        DateTime? LastSuccessUtc,
        DateTime? LastFailureUtc,
        string? LastError,
        int StaleAfterHours);

    public interface IBackupStatusService
    {
        Task<BackupStatus> GetAsync(CancellationToken ct = default);
    }

    /// <summary>
    /// 資料庫備份有沒有在跑（Gemini 12/1 建議⑥）。
    ///
    /// <para><b>資料來源</b>：<c>scripts/backup-db.sh</c> 每次結束時寫一列
    /// <see cref="ScheduledJobRun"/>（<c>JobName = DbBackup</c>）——腳本在 app 之外執行（cron／systemd timer），
    /// 寫進它備份的那個資料庫，就是 app 看得到的唯一管道。<c>Trigger</c> 欄記保護方式：
    /// <c>sh</c>／<c>sh+gpg</c>／<c>sh+offsite</c>／<c>sh+gpg+offsite</c>。</para>
    ///
    /// <para><b>起因</b>：2026-10-21 演練時發現穩定版機器根本沒排程——腳本寫好了、文件也寫了，
    /// 但沒有任何東西會在它沒跑的時候出聲。</para>
    ///
    /// <para><b>何時監控</b>：正式環境一律；開發環境要等出現過備份紀錄才開始（沒在備份的開發機
    /// 不必每頁被提醒）。<c>Backup:Monitor</c> 可強制 <c>on</c>／<c>off</c>。</para>
    /// </summary>
    public sealed class BackupStatusService(
        ApplicationDbContext db,
        IMemoryCache cache,
        IConfiguration config,
        IHostEnvironment env) : IBackupStatusService
    {
        public const string JobName = "DbBackup";
        /// <summary>快取鍵（整合測試寫入紀錄後要清掉它才看得到新狀態）。</summary>
        public const string CacheKey = "BackupStatusService.Status";

        public async Task<BackupStatus> GetAsync(CancellationToken ct = default)
        {
            // 每一頁（管理員）都會問一次，結果 5 分鐘內不會有意義的變化
            if (cache.TryGetValue(CacheKey, out BackupStatus? cached) && cached is not null) return cached;
            var status = await ComputeAsync(DateTime.UtcNow, ct);
            cache.Set(CacheKey, status, TimeSpan.FromMinutes(5));
            return status;
        }

        internal async Task<BackupStatus> ComputeAsync(DateTime nowUtc, CancellationToken ct)
        {
            var hours = Math.Max(1, config.GetValue("Backup:StaleAfterHours", 36));
            var mode = (config["Backup:Monitor"] ?? "auto").Trim().ToLowerInvariant();

            // ScheduledJobRun 是全域表（不實作 IPlantEntity），不受廠別過濾
            var runs = db.ScheduledJobRuns.AsNoTracking().Where(r => r.JobName == JobName);
            var lastOk = await runs.Where(r => r.Succeeded)
                .OrderByDescending(r => r.CompletedAtUtc)
                .Select(r => new { r.CompletedAtUtc, r.Trigger })
                .FirstOrDefaultAsync(ct);
            var lastFail = await runs.Where(r => !r.Succeeded)
                .OrderByDescending(r => r.CompletedAtUtc)
                .Select(r => new { r.CompletedAtUtc, r.Error })
                .FirstOrDefaultAsync(ct);

            BackupStatus Result(BackupHealth h) =>
                new(h, lastOk?.CompletedAtUtc, lastFail?.CompletedAtUtc, lastFail?.Error, hours);

            var monitored = mode switch
            {
                "off" => false,
                "on"  => true,
                _     => !env.IsDevelopment() || lastOk is not null || lastFail is not null,
            };
            if (!monitored) return Result(BackupHealth.Ok);

            if (lastOk is null) return Result(BackupHealth.NeverSucceeded);
            if (nowUtc - lastOk.CompletedAtUtc > TimeSpan.FromHours(hours)) return Result(BackupHealth.Stale);
            if (lastFail is not null && lastFail.CompletedAtUtc > lastOk.CompletedAtUtc) return Result(BackupHealth.LastRunFailed);

            // 明文落單機：正式環境才提醒（開發機本來就不加密）
            var protectedSomehow = lastOk.Trigger.Contains("gpg", StringComparison.Ordinal)
                                   || lastOk.Trigger.Contains("offsite", StringComparison.Ordinal);
            if (!protectedSomehow && !env.IsDevelopment()) return Result(BackupHealth.Unprotected);

            return Result(BackupHealth.Ok);
        }
    }
}
