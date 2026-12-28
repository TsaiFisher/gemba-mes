using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using SmartFactory.MES.Data;
using System.Text.Json;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules._Shared;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules.MFG.Controllers
{
    [Authorize]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class WorkCalendarController : ModuleControllerBase
    {
        private readonly ApplicationDbContext _context;
        private readonly IUserContext _userContext;
        private readonly IPermissionService _permissionService;
        private readonly IStringLocalizer<ProjectZSharedResource> _localizer;

        public WorkCalendarController(
            ApplicationDbContext context,
            IUserContext userContext,
            IPermissionService permissionService,
            IStringLocalizer<ProjectZSharedResource> localizer)
        {
            _context = context;
            _userContext = userContext;
            _permissionService = permissionService;
            _localizer = localizer;
        }

        public async Task<IActionResult> Index(int? pageNumber = 1, DateOnly? fromDate = null, DateOnly? toDate = null, string? workCenterId = null, bool searched = false, int pageSize = 20)
        {
            if (!await _permissionService.CanRead("WorkCalendar")) return Forbid();

            ViewBag.FromDate = fromDate?.ToString("yyyy-MM-dd");
            ViewBag.ToDate = toDate?.ToString("yyyy-MM-dd");
            ViewBag.WorkCenterId = workCenterId;
            ViewBag.Searched = searched;
            ViewBag.CurrentPageSize = pageSize;
            ViewBag.WorkCenters = await _context.Set<WorkCenter>()
                .AsNoTracking().OrderBy(wc => wc.WorkCenterCode)
                .Select(wc => new { wc.WorkCenterCode, wc.WorkCenterName })
                .ToListAsync();

            await SetPermissionViewBagAsync("WorkCalendar");
            // 只填機台、沒填工作中心的列排程看不到（delivery-whatif-b3.md §9 #4）：不論有沒有查詢都提示
            ViewBag.MachineOnly = await WorkCalendarGenerator.FindMachineOnlyAsync(_context, _userContext.PlantId);
            if (!searched) return View((PaginatedList<WorkCalendar>?)null);

            var query = _context.Set<WorkCalendar>().AsNoTracking();

            if (fromDate.HasValue)
                query = query.Where(wc => wc.Date >= fromDate.Value);

            if (toDate.HasValue)
                query = query.Where(wc => wc.Date <= toDate.Value);

            if (!string.IsNullOrEmpty(workCenterId))
                query = query.Where(wc => wc.WorkCenterId == workCenterId);

            query = query.OrderByDescending(wc => wc.Date).ThenBy(wc => wc.WorkCenterId).ThenBy(wc => wc.MachineCode);

            var list = await PaginatedList<WorkCalendar>.CreateAsync(query, pageNumber ?? 1, pageSize);

            return View(list);
        }

        public async Task<IActionResult> Create()
        {
            if (!await _permissionService.CanCreate("WorkCalendar")) return Forbid();
            await PrepareFormDropdowns();
            return IsAjax ? PartialView("_Form", new WorkCalendar()) : View("_Form", new WorkCalendar());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Create(WorkCalendar workCalendar)
        {
            if (!await _permissionService.CanCreate("WorkCalendar"))
                return IsAjax ? Content($"<script>alert({JsonSerializer.Serialize(_localizer["NoCreatePermission"].Value)});</script>", "text/html") : Forbid();

            if (!ModelState.IsValid)
            {
                await PrepareFormDropdowns();
                return IsAjax ? PartialView("_Form", workCalendar) : View("_Form", workCalendar);
            }

            workCalendar.PlantId ??= _userContext.PlantId;
            // 正規化為 null（空字串會與唯一索引/三層查詢的 IS NULL 語意不符），並由機台主檔補上工作中心
            var scope = await WorkCalendarGenerator.ResolveScopeAsync(
                _context, workCalendar.PlantId, workCalendar.WorkCenterId, workCalendar.MachineCode);
            if (!scope.Ok)
            {
                ModelState.AddModelError(nameof(WorkCalendar.MachineCode), ScopeError(scope));
                await PrepareFormDropdowns();
                return IsAjax ? PartialView("_Form", workCalendar) : View("_Form", workCalendar);
            }
            workCalendar.WorkCenterId = scope.WorkCenterId;
            workCalendar.MachineCode  = scope.MachineCode;

            // 重複檢查鍵對齊唯一索引 (PlantId, WorkCenterId, MachineCode, Date)，不含 ShiftGroupCode
            // （ShiftGroupCode 僅為「以哪個班制展開」的來源註記，非身份鍵；含它會與唯一索引衝突）
            var existing = await _context.Set<WorkCalendar>().FirstOrDefaultAsync(wc =>
                wc.PlantId == workCalendar.PlantId &&
                wc.WorkCenterId == workCalendar.WorkCenterId &&
                wc.MachineCode == workCalendar.MachineCode &&
                wc.Date == workCalendar.Date);

            if (existing != null)
            {
                ModelState.AddModelError("", _localizer["DuplicateRecord"].Value);
                await PrepareFormDropdowns();
                return IsAjax ? PartialView("_Form", workCalendar) : View("_Form", workCalendar);
            }

            _context.Set<WorkCalendar>().Add(workCalendar);
            await _context.SaveChangesAsync();

            // 新增的那天要有可用時段，排程才吃得到（2026-12-23 前新增不重建：
            // 該範疇沒有別的展開時，新增的一天排程完全看不到）。只重建這一天：
            // 整月重建會讓這個範疇整月都有自己的時段，蓋過較粗範疇別天手調過的加班。
            await Generator.GenerateAsync(workCalendar.PlantId, workCalendar.Date.Year, workCalendar.Date.Month,
                workCalendar.ShiftGroupCode, workCalendar.WorkCenterId, workCalendar.MachineCode,
                overwrite: false, onlyDates: new[] { workCalendar.Date });

            if (IsAjax)
                return Content("<script>window.toastSuccess && window.toastSuccess(); refreshList && refreshList();</script>", "text/html");
            TempData["SuccessMessage"] = _localizer["CreateSuccess"].Value;
            return RedirectToAction(nameof(Index), new { searched = true });
        }

        public async Task<IActionResult> Edit(int id)
        {
            if (!await _permissionService.CanUpdate("WorkCalendar")) return Forbid();
            var workCalendar = await _context.Set<WorkCalendar>().FindAsync(id);
            if (workCalendar == null) return NotFound();

            await PrepareFormDropdowns();
            return IsAjax ? PartialView("_Form", workCalendar) : View("_Form", workCalendar);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Edit(int id, WorkCalendar workCalendar)
        {
            if (!await _permissionService.CanUpdate("WorkCalendar"))
                return IsAjax ? Content($"<script>alert({JsonSerializer.Serialize(_localizer["NoUpdatePermission"].Value)});</script>", "text/html") : Forbid();

            if (id != workCalendar.Id) return NotFound();

            if (!ModelState.IsValid)
            {
                await PrepareFormDropdowns();
                return IsAjax ? PartialView("_Form", workCalendar) : View("_Form", workCalendar);
            }

            var existing = await _context.Set<WorkCalendar>().FindAsync(id);
            if (existing == null) return NotFound();

            var scope = await WorkCalendarGenerator.ResolveScopeAsync(
                _context, existing.PlantId, workCalendar.WorkCenterId, workCalendar.MachineCode);
            if (!scope.Ok)
            {
                ModelState.AddModelError(nameof(WorkCalendar.MachineCode), ScopeError(scope));
                await PrepareFormDropdowns();
                return IsAjax ? PartialView("_Form", workCalendar) : View("_Form", workCalendar);
            }

            // 先記下影響「可用時段」的舊值：改完要不要重建時段，看的是這幾個欄位有沒有動。
            var before = (existing.ShiftGroupCode, existing.WorkCenterId, existing.MachineCode,
                          existing.Date, existing.TM_WKO);

            existing.ShiftGroupCode = workCalendar.ShiftGroupCode;
            existing.WorkCenterId   = scope.WorkCenterId;
            existing.MachineCode    = scope.MachineCode;
            existing.Date           = workCalendar.Date;
            existing.WorkStart      = workCalendar.WorkStart;
            existing.WorkEnd        = workCalendar.WorkEnd;
            existing.TM_WKS         = workCalendar.TM_WKS;
            existing.TM_WKO         = workCalendar.TM_WKO;
            existing.Note           = workCalendar.Note;

            _context.Update(existing);
            await _context.SaveChangesAsync();

            // 可用時段自 2026-08-26 起含加班（TM_WKO），所以改了加班時數就必須重建時段，
            // 否則排程吃不到這次修改——而且**不會有任何錯誤訊息**：存檔成功、排程結果照舊。
            // 日期或範疇（班制／工作中心／機台）搬動時，新舊兩邊的時段都要重建。
            var after = (existing.ShiftGroupCode, existing.WorkCenterId, existing.MachineCode,
                         existing.Date, existing.TM_WKO);
            if (before != after)
            {
                await Generator.GenerateAsync(existing.PlantId, after.Date.Year, after.Date.Month, after.ShiftGroupCode,
                                    after.WorkCenterId, after.MachineCode, overwrite: false);

                var movedScope = (before.ShiftGroupCode, before.WorkCenterId, before.MachineCode,
                                  before.Date.Year, before.Date.Month)
                              != (after.ShiftGroupCode, after.WorkCenterId, after.MachineCode,
                                  after.Date.Year, after.Date.Month);
                // 舊範疇只重建時段：補表頭會把剛搬走的那一天在舊範疇又長回來
                if (movedScope)
                    await Generator.GenerateAsync(existing.PlantId, before.Date.Year, before.Date.Month, before.ShiftGroupCode,
                                        before.WorkCenterId, before.MachineCode, overwrite: false, insertHeaders: false);
            }

            if (IsAjax)
                return Content("<script>window.toastSuccess && window.toastSuccess(); refreshList && refreshList();</script>", "text/html");
            TempData["SuccessMessage"] = _localizer["UpdateSuccess"].Value;
            return RedirectToAction(nameof(Index), new { searched = true });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteConfirmed(int id)
        {
            if (!await _permissionService.CanDelete("WorkCalendar"))
                return IsAjax ? Json(new { success = false, message = _localizer["NoDeletePermission"].Value }) : Forbid();

            var workCalendar = await _context.Set<WorkCalendar>().FindAsync(id);
            if (workCalendar == null)
            {
                if (IsAjax) return Json(new { success = false, message = _localizer["RecordNotFound"].Value });
                return NotFound();
            }

            _context.Set<WorkCalendar>().Remove(workCalendar);
            await _context.SaveChangesAsync();

            var message = _localizer["DeleteSuccess"].Value;
            if (IsAjax) return Json(new { success = true, message });
            TempData["SuccessMessage"] = message;
            return RedirectToAction(nameof(Index), new { searched = true });
        }

        /// <summary>批次產生工作日曆</summary>
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> BatchGenerate(
            int year, int? month, string? shiftGroupCode,
            string? workCenterId, string? machineCode, bool overwrite = false)
        {
            if (!await _permissionService.CanCreate("WorkCalendar"))
                return Json(new { success = false, message = _localizer["NoCreatePermission"].Value });

            var scope = await WorkCalendarGenerator.ResolveScopeAsync(_context, _userContext.PlantId, workCenterId, machineCode);
            if (!scope.Ok) return Json(new { success = false, message = ScopeError(scope) });

            var r = await Generator.GenerateAsync(
                _userContext.PlantId, year, month, shiftGroupCode, scope.WorkCenterId, scope.MachineCode, overwrite);
            var message = r.Status switch
            {
                WorkCalendarGenerateStatus.NoShiftGroup    => _localizer["BatchSelectShiftGroup"].Value,
                WorkCalendarGenerateStatus.ShiftGroupEmpty => _localizer["BatchShiftNotFound"].Value,
                _                                          => _localizer["BatchGenerateDone", r.Inserted].Value,
            };
            return Json(new { success = r.Ok, message });
        }

        /// <summary>
        /// 補上工作中心：把本廠只填機台、沒填工作中心的工作日曆就地補上機台所屬的工作中心並重建時段
        /// （排程查機台層時段要求工作中心與機台都相符，這些列排程看不到；delivery-whatif-b3.md §9 #4）。
        /// </summary>
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RepairMachineScope()
        {
            if (!await _permissionService.CanUpdate("WorkCalendar"))
                return Json(new { success = false, message = _localizer["NoUpdatePermission"].Value });
            if (string.IsNullOrEmpty(_userContext.PlantId))
                return Json(new { success = false, message = _localizer["WorkCalendar_RepairNoPlant"].Value });

            var r = await Generator.RepairMachineOnlyAsync(_userContext.PlantId);
            var message = _localizer["WorkCalendar_RepairDoneFmt",
                r.HeadersMoved, r.SegmentsMoved + r.SegmentsDropped, r.HeadersConflict, r.Unresolved].Value;
            return Json(new { success = true, message, r.HeadersMoved, r.HeadersConflict, r.Unresolved });
        }

        private WorkCalendarGenerator Generator => new(_context);

        private string ScopeError(WorkCalendarScope s)
        {
            var owners = string.Join(", ", s.MachineWorkCenters ?? Array.Empty<string>());
            return s.ErrorKey switch
            {
                WorkCalendarScope.MachineUnknown   => _localizer[s.ErrorKey, s.MachineCode!].Value,
                WorkCalendarScope.MachineAmbiguous => _localizer[s.ErrorKey, s.MachineCode!, owners].Value,
                _                                  => _localizer[s.ErrorKey!, s.MachineCode!, s.WorkCenterId!, owners].Value,
            };
        }


        private async Task PrepareFormDropdowns()
        {
            ViewBag.ShiftGroups = await _context.Set<ShiftGroup>()
                .AsNoTracking()
                .Where(sg => sg.IsActive)
                .OrderBy(sg => sg.GroupCode)
                .Select(sg => new { sg.GroupCode, sg.GroupName })
                .ToListAsync();

            ViewBag.WorkCenters = await _context.Set<SmartFactory.MES.Modules.BAS.Models.WorkCenter>()
                .AsNoTracking()
                .Where(wc => wc.IsActive)
                .OrderBy(wc => wc.WorkCenterCode)
                .Select(wc => new { wc.WorkCenterCode, wc.WorkCenterName })
                .ToListAsync();

            await SetPermissionViewBagAsync("WorkCalendar");
        }

        private async Task SetPermissionViewBagAsync(string menuKey)
        {
            ViewBag.CanCreate = await _permissionService.CanCreate(menuKey);
            ViewBag.CanUpdate = await _permissionService.CanUpdate(menuKey);
            ViewBag.CanDelete = await _permissionService.CanDelete(menuKey);
            ViewBag.CanPrint  = await _permissionService.CanPrint(menuKey);
        }
    }
}
