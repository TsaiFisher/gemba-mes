using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.Localization;

namespace SmartFactory.MES.Filters
{
    /// <summary>
    /// 手機離線佇列補送的「排入者＝目前登入者」伺服端複核（2026-11-20）。
    ///
    /// <para><b>危害</b>：補送帶的是**當下**的 Cookie。共用手機上 A 斷線時排了報工、交班後 B 登入，
    /// 一連線就會把 A 的報工記在 B 名下，伺服端原本完全分不出來。前端 <c>offline-queue.js</c>
    /// 的 <c>flush()</c> 已經會擋（排入者不符、讀不到登入者、沒有排入者都不送），
    /// 這裡是第二道：前端日後改壞、或手機上留著舊版程式送出的項目，仍然進不了資料庫。</para>
    ///
    /// <para><b>只有帶了 <see cref="HeaderName"/> 的請求才比對</b>。這個標頭只有離線佇列會送
    /// （值是排入當下記下的使用者 Id）；一般即時送出沒有「排入者」可言，由 Cookie 決定身分即可。</para>
    ///
    /// <para><b>它防的是誤送，不是偽造</b>：標頭由前端提供，惡意使用者可以填自己的 Id——
    /// 但那等於「以自己的身分送自己的資料」，本來就允許。身分永遠由 Cookie 決定，這道檢查不會放寬任何權限。</para>
    ///
    /// <para>與 <see cref="StalePlantContextFilter"/> 同一個模式（快照 vs 當下，不一致回 409 不寫入）。
    /// 註冊在 <c>ProjectZSecurityModule</c>，不改 Program.cs。</para>
    /// </summary>
    public class QueuedUserFilter : IActionFilter
    {
        public const string HeaderName = "X-Enqueued-User-Id";
        public const string MismatchCode = "USER_SESSION_MISMATCH";

        private readonly IStringLocalizer<ProjectZSharedResource> _localizer;
        private readonly ILogger<QueuedUserFilter> _logger;

        public QueuedUserFilter(IStringLocalizer<ProjectZSharedResource> localizer, ILogger<QueuedUserFilter> logger)
        {
            _localizer = localizer;
            _logger = logger;
        }

        public void OnActionExecuting(ActionExecutingContext context)
        {
            var request = context.HttpContext.Request;
            if (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)
                || HttpMethods.IsOptions(request.Method))
                return;

            if (!request.Headers.TryGetValue(HeaderName, out var values)) return;
            var enqueuedBy = values.ToString();
            if (enqueuedBy.Length == 0) return;

            // 未登入交給認證處理（401），這裡不搶著回 409——佇列對 401 的處理是「停下等重新登入」，
            // 回 409 會讓它把這筆標成錯誤。
            var principal = context.HttpContext.User;
            if (principal.Identity?.IsAuthenticated != true) return;

            var current = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty;
            if (IsUserId(enqueuedBy) && string.Equals(enqueuedBy, current, StringComparison.Ordinal)) return;

            // 標頭值不合格式時不寫進日誌原文（避免日誌注入），只記長度。
            _logger.LogWarning(
                "擋下離線佇列補送：排入者 {EnqueuedBy} 與目前登入者 {Current} 不同（{Path}）",
                IsUserId(enqueuedBy) ? enqueuedBy : $"<格式不符，長度 {enqueuedBy.Length}>", current, request.Path);

            var message = _localizer["QueuedUserMismatch"].Value;

            // 兩種錯誤格式都給：手機 API 的前端讀 error.code／error.message，
            // 倉庫端點與桌機讀 success／message／code（與 StalePlantContextFilter 一致）。
            // 訊息不帶任何 Id——前端有排入者的名字，由它組出「這筆是誰排的、現在是誰」。
            context.Result = new JsonResult(new
            {
                success = false,
                message,
                code = MismatchCode,
                error = new { code = MismatchCode, message },
            })
            { StatusCode = StatusCodes.Status409Conflict };
        }

        public void OnActionExecuted(ActionExecutedContext context) { }

        /// <summary>Identity 的使用者 Id（GUID 字串）；其他內容一律視為不符。</summary>
        private static bool IsUserId(string value) =>
            value.Length is > 0 and <= 128 && value.All(c => char.IsAsciiLetterOrDigit(c) || c == '-');
    }
}
