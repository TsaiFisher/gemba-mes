using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules._Shared;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules.MFG.Controllers
{
    /// <summary>清單的一列。<c>readonly record struct</c>：見 <c>ParsedChunk</c> 對 R5b 的說明。</summary>
    public readonly record struct SessionReviewRow(
        string SessionId, string DispatchId, string WorkOrderId, string? OperatorId, string? OperatorName,
        string? MachineCode, DateTime StartAt, DateTime? EndAt, DateTime? AutoClosedAt,
        ProductionSessionStatus Status, DateTime? ReviewedAt, string? ReviewerName, string? ReviewRemark,
        decimal? LaborHours);

    /// <summary>
    /// 上工待確認（2026-11-20，mfg-domain.md §16.3b）：系統在收班＋寬限期後自動收斂的「忘記下工」上工，
    /// 由主管確認實際下工時間。確認時的成本補差額在 <see cref="ISessionReviewService"/>。
    ///
    /// <para>開啟頁面預設就列出待確認的（推播連結直接帶到這裡，主管一進來就該看到要處理的東西），
    /// 不必先按查詢。</para>
    /// </summary>
    [Authorize]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class SessionReviewController : ModuleControllerBase
    {
        public const string MenuKey = "SessionReview";
        public const string StatusPending = "Pending";
        public const string StatusConfirmed = "Confirmed";
        public const string StatusAll = "All";

        private readonly ISessionReviewService _review;
        private readonly IDateTimeService _dt;

        public SessionReviewController(ISessionReviewService review, IDateTimeService dt)
        {
            _review = review;
            _dt = dt;
        }

        public async Task<IActionResult> Index(string? status = StatusPending, DateOnly? fromDate = null, DateOnly? toDate = null,
            string? workCenterId = null, int? pageNumber = 1, int pageSize = 20, bool searched = false)
        {
            if (!await Permissions.CanRead(MenuKey)) return Forbid();
            await PrepareIndexPermissionsAsync(MenuKey);

            status = status is StatusConfirmed or StatusAll ? status : StatusPending;
            ViewBag.Status = status;
            ViewBag.FromDate = fromDate?.ToString("yyyy-MM-dd");
            ViewBag.ToDate = toDate?.ToString("yyyy-MM-dd");
            ViewBag.WorkCenterId = workCenterId;
            ViewBag.Searched = true;
            ViewBag.CurrentPageSize = pageSize;
            ViewBag.WorkCenterOptions = await Db.WorkCenters.AsNoTracking()
                .OrderBy(wc => wc.WorkCenterCode)
                .Select(wc => new { wc.WorkCenterCode, wc.WorkCenterName })
                .ToListAsync();

            var q = Db.ProductionSessions.AsNoTracking().AsQueryable();
            q = status switch
            {
                StatusConfirmed => q.Where(s => s.ReviewedAt != null),
                StatusAll       => q.Where(s => s.Status == ProductionSessionStatus.AutoClosed || s.ReviewedAt != null),
                _               => q.Where(s => s.Status == ProductionSessionStatus.AutoClosed),
            };
            if (fromDate.HasValue)
            {
                var from = _dt.ToUtcTime(fromDate.Value.ToDateTime(TimeOnly.MinValue));
                q = q.Where(s => s.StartAt >= from);
            }
            if (toDate.HasValue)
            {
                var to = _dt.ToUtcTime(toDate.Value.AddDays(1).ToDateTime(TimeOnly.MinValue));
                q = q.Where(s => s.StartAt < to);
            }
            if (!string.IsNullOrEmpty(workCenterId))
            {
                var dispatchIds = from d in Db.Dispatches
                                  join o in Db.WorkOrderOperations
                                      on new { d.WorkOrderId, d.OperationSeq } equals new { o.WorkOrderId, o.OperationSeq }
                                  where o.WorkCenterId == workCenterId
                                  select d.DispatchId;
                q = q.Where(s => dispatchIds.Contains(s.DispatchId));
            }

            var rows = from s in q
                       join u in Db.Users on s.OperatorId equals u.Id into ou
                       from u in ou.DefaultIfEmpty()
                       join r in Db.Users on s.ReviewedBy equals r.Id into ru
                       from r in ru.DefaultIfEmpty()
                       orderby s.StartAt descending
                       select new SessionReviewRow(s.SessionId, s.DispatchId, s.WorkOrderId, s.OperatorId,
                           u != null ? u.UserName : null,
                           s.MachineCode, s.StartAt, s.EndAt, s.AutoClosedAt, s.Status,
                           s.ReviewedAt, r != null ? r.UserName : null, s.ReviewRemark, s.LaborHours);

            var list = await PaginatedList<SessionReviewRow>.CreateAsync(rows, pageNumber ?? 1, pageSize);
            return View(list);
        }

        /// <summary>確認面板。</summary>
        public async Task<IActionResult> Review(string id)
        {
            if (!await Permissions.CanUpdate(MenuKey)) return Forbid();
            var s = await Db.ProductionSessions.AsNoTracking().FirstOrDefaultAsync(x => x.SessionId == id);
            if (s == null) return NotFound();

            var operatorName = await Db.Users.AsNoTracking().Where(u => u.Id == s.OperatorId)
                .Select(u => u.UserName).FirstOrDefaultAsync();
            ViewBag.Row = new SessionReviewRow(s.SessionId, s.DispatchId, s.WorkOrderId, s.OperatorId, operatorName,
                s.MachineCode, s.StartAt, s.EndAt, s.AutoClosedAt, s.Status, s.ReviewedAt, null, s.ReviewRemark, s.LaborHours);
            // datetime-local 要的是「廠別當地時間、到分鐘」
            ViewBag.DefaultEndLocal = s.EndAt is { } e ? _dt.ToLocalTime(e).ToString("yyyy-MM-ddTHH:mm") : "";
            return IsAjax ? PartialView("_ReviewForm") : View("_ReviewForm");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Review(string id, DateTime actualEnd, string? remark)
        {
            if (!await Permissions.CanUpdate(MenuKey)) return Forbid();
            if (actualEnd == default) return JsonFail(PzText.Get("Mfg_SessionEndRequired"));

            var error = await _review.ConfirmAsync(id, _dt.ToUtcTime(actualEnd), remark,
                UserContext.UserId ?? string.Empty, DateTime.UtcNow);
            if (error != null) return JsonFail(error);

            await Db.SaveChangesAsync();
            return JsonOk();
        }
    }
}
