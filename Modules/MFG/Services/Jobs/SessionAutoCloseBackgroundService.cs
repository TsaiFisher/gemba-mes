using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules._Shared;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules.MFG.Services.Jobs;

/// <summary>
/// 忘記下工的上工自動收斂（每小時，2026-11-20）。規則與入帳在 <see cref="ISessionAutoCloseService"/>；
/// 這裡負責逐廠執行、存檔、通知主管。
///
/// <para><b>間隔型而非每日定時</b>：收班時間各廠各班不同，一小時掃一次就能在「收班＋寬限」後一小時內收斂；
/// 錯過幾輪（機器睡眠、重啟）也沒關係，下一輪會照樣找到——判定只看資料，不看上次何時跑過。</para>
///
/// <para><b>推播不會重複</b>：同一筆上工只會從 Open 轉成 AutoClosed 一次，每輪只通知這一輪新收斂的筆數。
/// 對象沿用 T-1 準備提醒的角色（系統參數 MFG_ALERT_ROLE，預設 MfgSupervisor）。</para>
/// </summary>
public sealed class SessionAutoCloseBackgroundService : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan StartupDelay = TimeSpan.FromMinutes(2);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SessionAutoCloseBackgroundService> _logger;

    public SessionAutoCloseBackgroundService(IServiceScopeFactory scopeFactory,
                                             ILogger<SessionAutoCloseBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 啟動後稍等：別跟 migration、種子、索引重建搶在同一刻
        try { await Task.Delay(StartupDelay, stoppingToken); }
        catch (OperationCanceledException) { return; }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunOnceAsync(DateTime.UtcNow, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "忘記下工自動收斂執行失敗，下一輪重試");
            }

            try { await Task.Delay(Interval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    internal async Task RunOnceAsync(DateTime nowUtc, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<ApplicationDbContext>();
        var plants = await db.Plants.AsNoTracking().ToListAsync(ct);

        foreach (var plant in plants)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                // 每廠一個 scope：一廠失敗（例如並發衝突）不影響其他廠，也不讓 change tracker 越積越大
                using var plantScope = _scopeFactory.CreateScope();
                var psp = plantScope.ServiceProvider;
                var count = await psp.GetRequiredService<ISessionAutoCloseService>().RunForPlantAsync(plant, nowUtc, ct);
                if (count == 0) continue;
                await psp.GetRequiredService<ApplicationDbContext>().SaveChangesAsync(ct);
                _logger.LogInformation("廠別 {PlantId} 自動收斂 {Count} 筆忘記下工的上工，待主管確認", plant.Id, count);

                await NotifyAsync(psp, plant.Id, count);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "廠別 {PlantId} 忘記下工自動收斂失敗", plant.Id);
            }
        }
    }

    private async Task NotifyAsync(IServiceProvider sp, string plantId, int count)
    {
        try
        {
            var role = await sp.GetRequiredService<ISystemParamService>().GetAsync(PreparationAlertBackgroundService.AlertRoleParamKey)
                       ?? PreparationAlertBackgroundService.DefaultAlertRole;
            await sp.GetRequiredService<IPushNotificationService>().SendToRoleAsync(role,
                () => new PushMessage(PzText.Get("Push_SessionAutoClosedTitleFmt", plantId),
                                      PzText.Get("Push_SessionAutoClosedBodyFmt", count)),
                url: "/SessionReview");
        }
        catch (Exception ex)
        {
            // 推播失敗不影響收斂結果：主管仍能在「上工待確認」看到
            _logger.LogWarning(ex, "廠別 {PlantId} 忘記下工通知推播失敗", plantId);
        }
    }
}
