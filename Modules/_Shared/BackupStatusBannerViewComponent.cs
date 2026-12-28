using Microsoft.AspNetCore.Mvc;
using SmartFactory.MES.Services.Jobs;

namespace SmartFactory.MES.Modules.Shared
{
    /// <summary>
    /// 資料庫備份警示橫幅（只給 Admin；備份是管理員的事）。資料來源與判定見 <see cref="BackupStatusService"/>。
    /// 放在 _Layout 的授權橫幅旁，與它同一個位置、同一種「管理員才看得到」的規則。
    /// </summary>
    public class BackupStatusBannerViewComponent(IBackupStatusService backup) : ViewComponent
    {
        public async Task<IViewComponentResult> InvokeAsync()
        {
            if (!User.IsInRole("Admin")) return Content(string.Empty);
            var s = await backup.GetAsync(HttpContext.RequestAborted);
            return s.Health == BackupHealth.Ok ? Content(string.Empty) : View(s);
        }
    }
}
