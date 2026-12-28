using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Text.Json;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules._Shared;
using SmartFactory.MES.Modules.RPT.Models;
using SmartFactory.MES.Modules.RPT.Services.AiUsage;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules.RPT.Controllers
{
    /// <summary>
    /// AI 用量（B6 D6）：推論的次數、時間、忙碌拒絕、時段佔用率、模型速度與集中度。唯讀。
    ///
    /// <para><b>不依人排名</b>（§9 #1 裁決、D7）：畫面與匯出都只有彙總，集中度只有比例、不顯示是誰。
    /// 權限預設只給系統管理員（<c>RolePermissionSeeder.AdminOnlyByDefault</c>）；選單權限可以另外授給其他角色
    /// （例如資訊人員看容量），他們看到的也只是彙總。</para>
    ///
    /// <para><b>指定使用者查詢</b>（第 6 步、D7）：只限<b>作用中角色為系統管理員</b>，不隨「AI 用量」選單權限開放——
    /// 選單權限授給其他角色時，那些角色只看得到彙總，打這個端點一律 403。一定要指定一位使用者，空白回 400，
    /// <b>沒有「全部使用者」</b>；每次查詢寫一筆自訂稽核事件（<see cref="UserQueryAuditEntityType"/>），記查詢者、對象、期間。</para>
    /// </summary>
    [Authorize]
    public class AiUsageController : ModuleControllerBase
    {
        public const string MenuKey = "AiUsage";

        /// <summary>
        /// 指定使用者查詢的稽核事件類型（寫進 <c>AuditLog.EntityType</c>）。稽核紀錄的「類型」下拉由資料表裡實際出現的值產生，
        /// 顯示名稱在 ProjectZSharedResource 的 <c>AuditEntity_AiUsage.UserQuery</c>。
        /// </summary>
        public const string UserQueryAuditEntityType = "AiUsage.UserQuery";

        private readonly IAiUsageReportService _report;
        private readonly IPermissionService _permissionService;
        private readonly IExportService _exportService;
        private readonly IDateTimeService _dateTimeService;

        public AiUsageController(IAiUsageReportService report, IPermissionService permissionService,
            IExportService exportService, IDateTimeService dateTimeService)
        {
            _report = report;
            _permissionService = permissionService;
            _exportService = exportService;
            _dateTimeService = dateTimeService;
        }

        public async Task<IActionResult> Index(string? period = null, string? host = null)
        {
            if (!await _permissionService.CanRead(MenuKey)) return Forbid();
            var vm = await _report.BuildAsync(period, host, DateTime.UtcNow, HttpContext.RequestAborted);
            ViewBag.CanPrint = await _permissionService.CanPrint(MenuKey);
            var isAdmin = await AdminAccess.IsActiveAdminAsync(HttpContext);
            ViewBag.CanQueryUser = isAdmin;
            if (isAdmin) ViewBag.UserOptions = await _report.UserOptionsAsync(HttpContext.RequestAborted);
            return View(vm);
        }

        /// <summary>
        /// 指定使用者查詢（D7）。POST＋防偽：每次呼叫都會寫稽核事件，不能讓連結預取或跨站請求替管理員寫紀錄。
        /// 先查、再寫稽核、最後才回傳——稽核寫不進去就整個失敗，<b>不會出現「看到了卻沒有紀錄」</b>。
        /// </summary>
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> UserRecords(string? userId, string? period = null)
        {
            if (!await _permissionService.CanRead(MenuKey)) return Forbid();
            // 只看作用中角色是不是系統管理員：選單權限授給其他角色時，他們只看得到彙總（D7）
            if (!await AdminAccess.IsActiveAdminAsync(HttpContext)) return Forbid();
            // 一定要指定一位：空白絕不退化成「全部使用者」
            if (string.IsNullOrWhiteSpace(userId)) return BadRequest(PzText.Get("AiUsage_UserRequired"));

            var ct = HttpContext.RequestAborted;
            var vm = await _report.UserRecordsAsync(userId.Trim(), period, DateTime.UtcNow, ct);

            var db = Db;
            db.AuditLogs.Add(BuildUserQueryAudit(UserContext.UserId, User.Identity?.Name, vm, UserContext.PlantId,
                HttpContext.Connection.RemoteIpAddress?.ToString(), Request.Headers.UserAgent.ToString()));
            await db.SaveChangesAsync(ct);

            return PartialView("_UserRecords", vm);
        }

        /// <summary>
        /// 指定使用者查詢的稽核事件。比照登入、登出、管理員救援的自訂事件：寫查詢者、對象與期間。
        ///
        /// <para><b>動作沿用 <see cref="AuditAction.Modified"/></b>（與管理員救援相同）：稽核動作的清單在 Core（<see cref="AuditAction"/>），
        /// 本專案不能自己加一種「查詢」，手打字面值又會被 <c>AuditActionGuardTests</c> 擋下（也篩選不到）。
        /// 事件的辨識靠類型 <see cref="UserQueryAuditEntityType"/>，說明寫在異動內容的 Remark。日後 Core 若新增查詢類動作再改用。</para>
        /// </summary>
        internal static AuditLog BuildUserQueryAudit(string? actorId, string? actorName, AiUsageUserRecordsVm vm,
            string? plantId, string? ipAddress, string? userAgent) => new()
        {
            Timestamp = DateTime.UtcNow,
            Action = AuditAction.Modified,
            EntityType = UserQueryAuditEntityType,
            EntityId = vm.UserId,
            UserId = actorId,
            UserName = actorName,
            PlantId = plantId,
            IpAddress = ipAddress,
            UserAgent = userAgent,
            Changes = JsonSerializer.Serialize(new
            {
                Remark = PzText.Get("AiUsageAudit_UserQuery", vm.UserName ?? vm.UserId),
                TargetUserId = vm.UserId,
                TargetUserName = vm.UserName,
                vm.Period,
                FromUtc = vm.WindowStartUtc.ToString("O", CultureInfo.InvariantCulture),
                ToUtc = vm.WindowEndUtc.ToString("O", CultureInfo.InvariantCulture),
                Records = vm.Total,
            }),
        };

        /// <summary>Excel：只匯出「依功能與階段」的彙總，<b>不含使用者</b>（D6、D7）。</summary>
        [HttpGet]
        public async Task<IActionResult> Export(string? period = null, string? host = null)
        {
            if (!await _permissionService.CanPrint(MenuKey)) return Forbid();
            var vm = await _report.BuildAsync(period, host, DateTime.UtcNow, HttpContext.RequestAborted);

            var req = BuildExport(vm);
            var now = _dateTimeService.Now;
            return File(_exportService.ToExcel(req),
                "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
                Uri.EscapeDataString($"AiUsage_{vm.Period}_{now:yyyyMMdd_HHmm}.xlsx"));
        }

        /// <summary>匯出內容。抽出來讓單元測試直接斷言「欄位裡沒有使用者」。</summary>
        internal static ExportRequest BuildExport(AiUsageReportVm vm) => new()
        {
            Title = PzText.Get("AiUsageExport_Title"),
            Headers = new[]
            {
                PzText.Get("AiUsageExport_Feature"), PzText.Get("AiUsageExport_Stage"),
                PzText.Get("AiUsageExport_Questions"), PzText.Get("AiUsageExport_Calls"),
                PzText.Get("AiUsageExport_InferenceSeconds"), PzText.Get("AiUsageExport_LoadSeconds"),
                PzText.Get("AiUsageExport_PromptTokens"), PzText.Get("AiUsageExport_EvalTokens"),
                PzText.Get("AiUsageExport_Completed"), PzText.Get("AiUsageExport_Discarded"),
                PzText.Get("AiUsageExport_Busy"), PzText.Get("AiUsageExport_Failed"),
                PzText.Get("AiUsageExport_Cancelled"), PzText.Get("AiUsageExport_Incomplete"),
            },
            Rows = vm.Features.Select(f => new object?[]
            {
                AiFeatureCatalog.DisplayName(f.Feature), StageName(f.Stage),
                f.Questions, f.Calls,
                Math.Round(f.InferenceMs / 1000m, 1), Math.Round(f.LoadMs / 1000m, 1),
                f.PromptTokens, f.EvalTokens,
                f.Completed, f.Discarded, f.Busy, f.Failed, f.Cancelled, f.IncompleteCalls,
            }).ToList(),
        };

        /// <summary>結果（<c>InferenceOutcome</c>）的顯示名稱；不認得的原樣顯示。</summary>
        public static string OutcomeName(string outcome)
        {
            var key = "AiOutcome_" + outcome;
            var text = PzText.Get(key);
            return text == key ? outcome : text;
        }

        /// <summary>階段的顯示名稱；不認得的（日後新增的階段）原樣顯示。</summary>
        public static string StageName(string stage)
        {
            var key = "AiStage_" + stage;
            var text = PzText.Get(key);
            return text == key ? stage : text;
        }
    }
}
