using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules._Shared;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;

namespace SmartFactory.MES.Modules.MFG.Controllers
{
    /// <summary>
    /// 交期試算（B3，delivery-whatif-b3.md §4）：選生產批與目標交期 → 基準＋最多三個方案＋套用清單。
    ///
    /// <para><b>完全唯讀</b>（§9 #3）：每個動作都只要讀取權限（排程可讀者可試算），試算只寫自己的紀錄
    /// （<see cref="DeliveryWhatIfRun"/>），不動派工、日曆、生產批；套用清單只產生連結，由人到既有畫面逐項確認。</para>
    /// </summary>
    [Authorize]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class DeliveryWhatIfController : ModuleControllerBase
    {
        private const string MenuKey = "DeliveryWhatIf";

        private readonly IDeliveryWhatIfService _whatIf;
        private readonly IStringLocalizer<ProjectZSharedResource> _localizer;

        public DeliveryWhatIfController(IDeliveryWhatIfService whatIf, IStringLocalizer<ProjectZSharedResource> localizer)
        {
            _whatIf = whatIf;
            _localizer = localizer;
        }

        // GET: /DeliveryWhatIf — 試算紀錄（本廠，最新在前）；batchId 有值時畫面自動開啟試算面板（從生產批、甘特、延誤清單進入）
        public async Task<IActionResult> Index(string? searchBatch, string sortOrder = "created_desc",
            int? pageNumber = 1, bool searched = false, int pageSize = 20, string? batchId = null)
        {
            if (!await Permissions.CanRead(MenuKey)) return Forbid();
            var plantId = UserContext.PlantId ?? "";

            ViewBag.SearchBatch = searchBatch;
            ViewBag.CurrentSort = sortOrder;
            ViewBag.CurrentPageSize = pageSize;
            ViewBag.Searched = true;   // 紀錄本身就是查詢結果：不必先按查詢
            ViewBag.AutoOpenBatch = batchId;
            ViewBag.BatchOptions = await OpenBatchesAsync(plantId);

            var query = Db.DeliveryWhatIfRuns.AsNoTracking().Where(r => r.PlantId == plantId);
            if (!string.IsNullOrWhiteSpace(searchBatch)) query = query.Where(r => r.BatchId == searchBatch);
            query = sortOrder switch
            {
                "created"   => query.OrderBy(r => r.CreatedAt),
                "batch"     => query.OrderBy(r => r.BatchId).ThenByDescending(r => r.CreatedAt),
                "batch_desc"=> query.OrderByDescending(r => r.BatchId).ThenByDescending(r => r.CreatedAt),
                "due"       => query.OrderBy(r => r.DueBy).ThenByDescending(r => r.CreatedAt),
                "due_desc"  => query.OrderByDescending(r => r.DueBy).ThenByDescending(r => r.CreatedAt),
                _           => query.OrderByDescending(r => r.CreatedAt),
            };
            var list = await PaginatedList<DeliveryWhatIfRun>.CreateAsync(query, pageNumber ?? 1, pageSize);
            ViewBag.StaleRunIds = await _whatIf.StaleRunIdsAsync(plantId, list);
            await PrepareIndexPermissionsAsync(MenuKey);
            return View(list);
        }

        // GET: /DeliveryWhatIf/Create?batchId= — 試算表單（換生產批時重新載入，帶出該批可試算委外的工序）
        public async Task<IActionResult> Create(string? batchId)
        {
            if (!await Permissions.CanRead(MenuKey)) return Forbid();
            var vm = new DeliveryWhatIfFormVm { BatchId = batchId ?? "" };
            if (!string.IsNullOrEmpty(batchId))
            {
                var plannedEnd = await Db.ProductionBatches.AsNoTracking()
                    .Where(b => b.BatchId == batchId).Select(b => (DateTime?)b.PlannedEndDate).FirstOrDefaultAsync();
                if (plannedEnd is { } pe) vm.TargetDueDate = DateOnly.FromDateTime(pe);
                vm.Outsource = await OutsourceRowsAsync(batchId);
            }
            await PrepareFormAsync();
            return PartialView("_Form", vm);
        }

        // POST: /DeliveryWhatIf/Run — 執行試算。只要讀取權限：試算不寫入任何業務資料（§9 #3）
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> Run(DeliveryWhatIfFormVm vm)
        {
            if (!await Permissions.CanRead(MenuKey)) return Forbid();
            var plantId = UserContext.PlantId ?? "";

            if (!ModelState.IsValid)
            {
                await PrepareFormAsync();
                return PartialView("_Form", vm);
            }

            var options = new DeliveryWhatIfOptions(
                AllowUnlock: vm.AllowUnlock,
                AllowOvertime: vm.AllowOvertime,
                MaxOvertimeMinutesPerDay: (int)Math.Round(vm.MaxOvertimeHoursPerDay * 60m, MidpointRounding.AwayFromZero),
                AllowPriority: vm.AllowPriority,
                ProtectPriorityUpTo: vm.ProtectPriorityUpTo,
                OutsourceTrials: vm.Outsource.Where(o => o.Days is > 0)
                    .Select(o => new OutsourceTrial(o.WorkOrderId, o.OperationSeq, o.Days!.Value)).ToList());
            // 交期＝目標日當天結束前（與排程引擎同框架：工廠當地牆鐘時刻）
            var dueBy = vm.TargetDueDate!.Value.ToDateTime(new TimeOnly(23, 59, 59));

            DeliveryWhatIfRunOutcome outcome;
            try
            {
                outcome = await _whatIf.RunAsync(new DeliveryWhatIfCommand(plantId, vm.BatchId, dueBy, options, UserContext.UserId));
            }
            catch (DeliveryWhatIfInputException ex)
            {
                var key = ex.Code is DeliveryWhatIfInputException.OutsourceDays
                                  or DeliveryWhatIfInputException.OutsourceNotInBatch
                                  or DeliveryWhatIfInputException.OutsourceNotPending
                    ? nameof(DeliveryWhatIfFormVm.Outsource)
                    : nameof(DeliveryWhatIfFormVm.BatchId);
                ModelState.AddModelError(key, _localizer["WhatIfErr_" + ex.Code].Value);
                await PrepareFormAsync();
                return PartialView("_Form", vm);
            }

            var run = await Db.DeliveryWhatIfRuns.AsNoTracking().SingleAsync(r => r.RunId == outcome.RunId);
            return PartialView("_Result", DeliveryWhatIfPresenter.Build(run, isStale: false, await ResourceWorkCentersAsync(plantId)));
        }

        // GET: /DeliveryWhatIf/Details/5 — 試算紀錄明細（含過時標示）
        public async Task<IActionResult> Details(long id)
        {
            if (!await Permissions.CanRead(MenuKey)) return Forbid();
            var plantId = UserContext.PlantId ?? "";
            var run = await Db.DeliveryWhatIfRuns.AsNoTracking().FirstOrDefaultAsync(r => r.RunId == id && r.PlantId == plantId);
            if (run == null) return NotFound();
            var stale = await _whatIf.IsStaleAsync(run);
            return PartialView("_Result", DeliveryWhatIfPresenter.Build(run, stale, await ResourceWorkCentersAsync(plantId)));
        }

        // GET: /DeliveryWhatIf/PlanGantt?id=5&plan=1 — 方案甘特預覽資料（plan＝0 照目前排程）。唯讀：重播方案，不寫入
        [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> PlanGantt(long id, int plan)
        {
            if (!await Permissions.CanRead(MenuKey)) return Forbid();
            var plantId = UserContext.PlantId ?? "";
            var run = await Db.DeliveryWhatIfRuns.AsNoTracking().FirstOrDefaultAsync(r => r.RunId == id && r.PlantId == plantId);
            if (run == null) return NotFound();

            var preview = await _whatIf.PlanGanttAsync(run, plan);
            if (preview.Status != WhatIfGanttStatus.Ok)
                return Json(new { ok = false, status = preview.Status.ToString(), message = _localizer["WhatIfGantt_" + preview.Status].Value });

            var groups = DeliveryWhatIfPresenter.GanttGroups(preview.Bars,
                _localizer["WhatIfGanttOutsourceRow"].Value, _localizer["WhatIfGanttOvertimeRowSuffix"].Value);
            return Json(new { ok = true, data = groups }, new System.Text.Json.JsonSerializerOptions
            {
                PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
                DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
            });
        }

        // GET: /DeliveryWhatIf/Compare?id=5&plan=1 — 套用後比對（D6）：方案預估對目前正式排程、套用清單做了沒有。唯讀、不存紀錄
        [ResponseCache(Location = ResponseCacheLocation.None, NoStore = true)]
        public async Task<IActionResult> Compare(long id, int plan)
        {
            if (!await Permissions.CanRead(MenuKey)) return Forbid();
            var plantId = UserContext.PlantId ?? "";
            var run = await Db.DeliveryWhatIfRuns.AsNoTracking().FirstOrDefaultAsync(r => r.RunId == id && r.PlantId == plantId);
            if (run == null) return NotFound();

            var comparison = await _whatIf.CompareAsync(run, plan);
            if (comparison.Status != WhatIfCompareStatus.Ok) return NotFound();
            return PartialView("_Compare", new DeliveryWhatIfCompareVm(run, comparison, await ResourceWorkCentersAsync(plantId)));
        }

        // ── 共用 ────────────────────────────────────────────────────────────────

        private async Task PrepareFormAsync() =>
            ViewBag.BatchOptions = await OpenBatchesAsync(UserContext.PlantId ?? "");

        /// <summary>可試算的生產批：本廠有已投產／生產中工單的批（§9 #1：只做既有生產批）。</summary>
        private async Task<List<WhatIfBatchOption>> OpenBatchesAsync(string plantId) =>
            await Db.ProductionBatches.AsNoTracking()
                .Where(b => b.PlantId == plantId
                         && Db.WorkOrders.Any(w => w.ProductionBatchId == b.BatchId
                                                && (w.Status == WorkOrderStatus.Released || w.Status == WorkOrderStatus.InProgress)))
                .OrderBy(b => b.BatchId)
                .Select(b => new WhatIfBatchOption(b.BatchId, b.ProductCode, b.Priority, b.PlannedEndDate))
                .ToListAsync();

        /// <summary>目標批尚未開工、也不是委外的工序（試算委外的候選；與 ApplyLevers 的檢查同規則）。</summary>
        private async Task<List<DeliveryWhatIfOutsourceInput>> OutsourceRowsAsync(string batchId)
        {
            var ops = await Db.WorkOrderOperations.AsNoTracking()
                .Where(o => !o.IsOutsource
                         && Db.WorkOrders.Any(w => w.WorkOrderId == o.WorkOrderId && w.ProductionBatchId == batchId
                                                && (w.Status == WorkOrderStatus.Released || w.Status == WorkOrderStatus.InProgress)))
                .Select(o => new
                {
                    o.WorkOrderId, o.OperationSeq, o.OperationName, o.WorkCenterId,
                    Statuses = Db.Dispatches.Where(d => d.WorkOrderId == o.WorkOrderId && d.OperationSeq == o.OperationSeq
                                                     && d.Status != DispatchStatus.Cancelled)
                                            .Select(d => d.Status).ToList(),
                })
                .OrderBy(o => o.WorkOrderId).ThenBy(o => o.OperationSeq)
                .ToListAsync();
            return ops.Where(o => o.Statuses.Count > 0 && o.Statuses.All(s => SchedulingEngine.ReschedulableStatuses.Contains(s)))
                .Select(o => new DeliveryWhatIfOutsourceInput
                {
                    WorkOrderId = o.WorkOrderId, OperationSeq = o.OperationSeq,
                    OperationLabel = $"{o.OperationName} ({o.WorkCenterId})",
                })
                .ToList();
        }

        /// <summary>資源 → 工作中心（套用清單連到工作日曆時一律帶入工作中心，§9 #4）。</summary>
        private async Task<IReadOnlyDictionary<string, string>> ResourceWorkCentersAsync(string plantId)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            var machines = await Db.WorkCenterMachines.AsNoTracking()
                .Where(m => m.WorkCenter != null && m.WorkCenter.PlantId == plantId)
                .OrderBy(m => m.WorkCenterCode)
                .Select(m => new { m.MachineCode, m.WorkCenterCode })
                .ToListAsync();
            foreach (var m in machines) map.TryAdd(m.MachineCode, m.WorkCenterCode);   // 同代碼多個工作中心取第一筆，與試算同規則
            foreach (var wc in await Db.WorkCenters.AsNoTracking()
                         .Where(w => w.PlantId == plantId && w.IsProductionLine).Select(w => w.WorkCenterCode).ToListAsync())
                map.TryAdd(wc, wc);
            return map;
        }
    }

    /// <summary>試算表單與查詢列的生產批下拉（唯讀投影）。</summary>
    public readonly record struct WhatIfBatchOption(string BatchId, string ProductCode, int Priority, DateTime PlannedEndDate);
}
