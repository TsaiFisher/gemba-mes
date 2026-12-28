using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using SmartFactory.MES.Modules.INV.Services.LotTrace;
using SmartFactory.MES.Modules.INV.ViewModels;
using SmartFactory.MES.Modules._Shared;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules.INV.Controllers
{
    /// <summary>
    /// 批號追溯（唯讀，lot-traceability-a1.md F1–F4）：反向追來源、正向追去向，正向另附召回範圍報表。
    /// 沒有存檔，但有自己的權限項目——結果會列出客戶與供應商（F4）。
    /// 追溯本身跨廠，範圍由 <see cref="ILotTraceService"/> 依使用者可切換的廠決定（D7）。
    /// </summary>
    [Authorize]
    public class LotTraceController : ModuleControllerBase
    {
        private readonly ILotTraceService _trace;
        private readonly ILotTraceReportService _report;
        private readonly IPlantSwitchService _plants;
        private readonly IExportService _export;

        internal const string MenuKey = "LotTrace";

        public LotTraceController(ILotTraceService trace, ILotTraceReportService report,
            IPlantSwitchService plants, IExportService export)
        {
            _trace = trace; _report = report; _plants = plants; _export = export;
        }

        public async Task<IActionResult> Index(
            string? plantId = null, string? productCode = null, string? lotNo = null, string? containerId = null,
            TraceDirection direction = TraceDirection.Backward, string? supplierCode = null, string? supplierLotNo = null, bool searched = false, CancellationToken ct = default)
        {
            if (!await Permissions.CanRead(MenuKey)) return Forbid();
            await PrepareIndexPermissionsAsync(MenuKey);

            var plantOptions = (await _plants.GetSwitchablePlantsAsync(UserContext.UserId)).Plants
                .OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => new { p.Id, p.Name }).ToList();
            ViewBag.PlantOptions   = plantOptions;
            ViewBag.ProductOptions = await Db.Products.AsNoTracking().Where(p => p.IsActive)
                .OrderBy(p => p.ProductCode).Select(p => new { p.ProductCode, p.ProductName }).ToListAsync(ct);
            ViewBag.SupplierOptions = await Db.Companies.AsNoTracking().Where(c => c.IsSupplier && c.IsActive)
                .OrderBy(c => c.CompanyCode).Select(c => new { c.CompanyCode, c.CompanyName }).ToListAsync(ct);

            ViewBag.PlantId     = string.IsNullOrWhiteSpace(plantId) ? UserContext.PlantId : plantId.Trim();
            ViewBag.ProductCode = productCode;
            ViewBag.LotNo       = lotNo;
            ViewBag.ContainerId = containerId;
            ViewBag.Direction   = direction;
            ViewBag.SupplierCode  = supplierCode;
            ViewBag.SupplierLotNo = supplierLotNo;
            ViewBag.Searched    = searched;

            if (!searched) return View((LotTraceVm?)null);

            var (vm, errorKey) = await BuildAsync(plantId, productCode, lotNo, containerId, direction, supplierCode, supplierLotNo, ct);
            ViewBag.ErrorKey = errorKey;
            if (vm is { IsSupplierLotQuery: true } bySupplier)
            {
                // 供應商批號查詢：起點不是單一批，品號／批號欄留空；方向固定正向
                ViewBag.PlantId = bySupplier.Start.PlantId; ViewBag.Direction = TraceDirection.Forward;
                ViewBag.SupplierCode = bySupplier.SupplierCode; ViewBag.SupplierLotNo = bySupplier.SupplierLotNo;
            }
            else if (vm is { } ok)
            {
                // 輸入箱號時把換算出的批號回填到查詢列，使用者看得到「這個箱子是哪一批」
                ViewBag.PlantId = ok.Start.PlantId; ViewBag.ProductCode = ok.Start.ProductCode; ViewBag.LotNo = ok.Start.LotNo;
            }
            return View(vm);
        }

        public async Task<IActionResult> Export(
            string? plantId = null, string? productCode = null, string? lotNo = null, string? containerId = null,
            TraceDirection direction = TraceDirection.Backward, string? supplierCode = null, string? supplierLotNo = null, string format = "xlsx", CancellationToken ct = default)
        {
            if (!await Permissions.CanPrint(MenuKey)) return Forbid();
            var (vm, _) = await BuildAsync(plantId, productCode, lotNo, containerId, direction, supplierCode, supplierLotNo, ct);
            if (vm is not { } m) return BadRequest();

            var L = ScreenText("INV", "LotTrace");
            var req = new ExportRequest
            {
                Title   = m.IsSupplierLotQuery ? $"LotTrace_{m.SupplierLotNo}" : $"LotTrace_{m.Start.LotNo}",
                Headers = L["Ex_Headers"].Value.Split('|'),
                Rows    = LotTraceExportRows.Build(m, L),
            };
            var name = m.IsSupplierLotQuery
                ? $"LotTrace_{m.SupplierCode}_{m.SupplierLotNo}"
                : $"LotTrace_{m.Start.ProductCode}_{m.Start.LotNo}";
            return format?.ToLowerInvariant() switch
            {
                "csv" => File(_export.ToCsv(req), "text/csv", $"{name}.csv"),
                _     => File(_export.ToExcel(req), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"{name}.xlsx"),
            };
        }

        public async Task<IActionResult> Print(
            string? plantId = null, string? productCode = null, string? lotNo = null, string? containerId = null,
            TraceDirection direction = TraceDirection.Backward, string? supplierCode = null, string? supplierLotNo = null, CancellationToken ct = default)
        {
            if (!await Permissions.CanPrint(MenuKey)) return Forbid();
            var (vm, _) = await BuildAsync(plantId, productCode, lotNo, containerId, direction, supplierCode, supplierLotNo, ct);
            if (vm is not { } m) return BadRequest();

            var qr = m.IsSupplierLotQuery
                ? Url.Action("Index", null, new
                {
                    plantId = m.Start.PlantId, supplierCode = m.SupplierCode, supplierLotNo = m.SupplierLotNo,
                    direction = TraceDirection.Forward, searched = true,
                }, Request.Scheme)!
                : Url.Action("Index", null, new
                {
                    plantId = m.Start.PlantId, productCode = m.Start.ProductCode, lotNo = m.Start.LotNo,
                    direction, searched = true,
                }, Request.Scheme)!;
            await PreparePrintViewBagAsync(qr);
            return View(m);
        }

        /// <summary>
        /// 組裝結果。回傳 (結果, 錯誤訊息鍵)：條件不足或箱號查不到時結果為 null、鍵指出原因（鍵在 Index 的 resx）。
        /// 起點三選一，優先序：箱號 → 供應商＋供應商批號（F5，固定正向、多個我方批合併成一棵樹）→ 廠＋品號＋批號。
        /// </summary>
        private async Task<(LotTraceVm?, string?)> BuildAsync(
            string? plantId, string? productCode, string? lotNo, string? containerId, TraceDirection direction,
            string? supplierCode, string? supplierLotNo, CancellationToken ct)
        {
            if (!Enum.IsDefined(direction)) return (null, "Err_Criteria");

            TraceLotKey start;
            TraceGraph? supplierGraph = null;
            string? supplier = null, supplierLot = null;
            var box = string.IsNullOrWhiteSpace(containerId) ? null : containerId.Trim().ToUpperInvariant();
            var bySupplier = box == null && (!string.IsNullOrWhiteSpace(supplierCode) || !string.IsNullOrWhiteSpace(supplierLotNo));
            if (bySupplier)
            {
                var plant = string.IsNullOrWhiteSpace(plantId) ? UserContext.PlantId : plantId.Trim();
                if (string.IsNullOrEmpty(plant) || string.IsNullOrWhiteSpace(supplierCode) || string.IsNullOrWhiteSpace(supplierLotNo))
                    return (null, "Err_SupplierCriteria");
                supplier = supplierCode.Trim(); supplierLot = supplierLotNo.Trim();
                direction = TraceDirection.Forward;
                var found = await _trace.TraceSupplierLotAsync(plant, supplier, supplierLot, ct: ct);
                if (found is null) return (null, "Err_SupplierLotNotFound");
                supplierGraph = found;
                start = new TraceLotKey(plant, "", "");
            }
            else if (box != null)
            {
                var resolved = await _report.ResolveContainerAsync(box, ct);
                if (resolved is null) return (null, "Err_ContainerNotFound");
                start = resolved.Value;
            }
            else
            {
                var plant = string.IsNullOrWhiteSpace(plantId) ? UserContext.PlantId : plantId.Trim();
                // 批號必填：空字串是「未管控批號」，從它出發會把同品號所有異動都連進來（D6），沒有意義
                if (string.IsNullOrEmpty(plant) || string.IsNullOrWhiteSpace(productCode) || string.IsNullOrWhiteSpace(lotNo))
                    return (null, "Err_Criteria");
                start = new TraceLotKey(plant, productCode.Trim(), lotNo.Trim());
            }

            var graph = supplierGraph
                        ?? await _trace.TraceAsync(start.PlantId, start.ProductCode, start.LotNo, direction, ct: ct);
            var recall = direction == TraceDirection.Forward ? await _report.BuildRecallAsync(graph, ct) : RecallScope.Empty;

            var productCodes = graph.Nodes.Select(n => n.ProductCode)
                .Concat(recall.InProcess.Select(r => r.ProductCode))
                .Concat(recall.Departed.Select(r => r.ProductCode))
                .Append(start.ProductCode)
                .Where(c => !string.IsNullOrEmpty(c)).Select(c => c!).Distinct().ToList();
            var partnerCodes = graph.Nodes.Select(n => n.PartnerCode)
                .Concat(graph.Nodes.SelectMany(n => n.Processors))
                .Where(c => !string.IsNullOrEmpty(c)).Select(c => c!).Distinct().ToList();
            var productNames = await Db.Products.AsNoTracking().Where(p => productCodes.Contains(p.ProductCode))
                .ToDictionaryAsync(p => p.ProductCode, p => p.ProductName, ct);
            var partnerNames = await Db.Companies.AsNoTracking().Where(c => partnerCodes.Contains(c.CompanyCode))
                .ToDictionaryAsync(c => c.CompanyCode, c => c.CompanyName, ct);
            var supplierLots = await _report.SupplierLotsAsync(graph, ct)
                               ?? new Dictionary<TraceLotKey, IReadOnlyList<string>>();

            var vm = new LotTraceVm(
                start, direction, box, graph, TraceTreeFlattener.Flatten(graph), recall,
                graph.TraceStartUtc == DateTime.MinValue ? null : DateTimeSvc.ToLocalTime(graph.TraceStartUtc),
                DateTimeSvc.ToLocalTime(DateTime.UtcNow),
                User.Identity?.Name ?? UserContext.UserId ?? "",
                productNames, partnerNames, supplier, supplierLot, supplierLots);
            return (vm, null);
        }
    }

    /// <summary>匯出：一張工作表依序是表頭資訊、追溯樹、召回範圍各區（ExportService 只產單一工作表）。</summary>
    internal static class LotTraceExportRows
    {
        public static List<object?[]> Build(LotTraceVm m, IStringLocalizer L)
        {
            // 欄：區｜廠｜倉庫｜儲位｜品號｜品名｜批號｜箱號｜往來對象｜工單｜單號｜訂單｜日期｜數量｜說明
            static object?[] Row(string section, string? plant = null, string? wh = null, string? loc = null,
                string? product = null, string? productName = null, string? lot = null, string? box = null,
                string? partner = null, string? wo = null, string? docs = null, string? order = null,
                DateOnly? date = null, decimal? qty = null, string? note = null) =>
                [section, plant, wh, loc, product, productName, lot, box, partner, wo, docs, order, date, qty, note];

            string Docs(IReadOnlyList<string> d) => string.Join(", ", d);
            string Partner(string? code) => string.IsNullOrEmpty(code) ? "" : $"{code} {m.PartnerName(code)}".Trim();
            string SupLots(string text) => text.Length == 0 ? "" : $" ({L["SupplierLotsLabel"].Value} {text})";

            var hdr = L["Sec_Header"].Value;
            var rows = new List<object?[]>
            {
                Row(hdr, note: m.IsSupplierLotQuery
                    ? $"{L["Criteria"].Value}: {m.Start.PlantId} / {L["SupplierCode"].Value} {Partner(m.SupplierCode)}"
                      + $" / {L["SupplierLotNo"].Value} {m.SupplierLotNo} ({string.Format(L["SupplierLotMatched"].Value, m.StartLotCount)})"
                      + $" / {L[$"Dir_{m.Direction}"].Value}"
                    : $"{L["Criteria"].Value}: {m.Start.PlantId} / {m.Start.ProductCode} / {m.Start.LotNo}"
                      + (m.ContainerId != null ? $" ({L["ContainerId"].Value} {m.ContainerId})" : "")
                      + $" / {L[$"Dir_{m.Direction}"].Value}"),
                Row(hdr, note: $"{L["TraceStart"].Value}: " + (m.TraceStartLocal?.ToString("yyyy-MM-dd HH:mm") ?? L["TraceStartUnset"].Value)),
                Row(hdr, note: $"{L["QueriedBy"].Value}: {m.QueriedBy}"),
                Row(hdr, note: $"{L["QueriedAt"].Value}: {m.QueriedAtLocal:yyyy-MM-dd HH:mm}"),
                Row(hdr, note: L["StartNote"].Value),
            };

            var tree = L["Sec_Tree"].Value;
            foreach (var r in m.Tree)
            {
                var n = r.Node;
                var note = r.Guide.Replace('\u00A0', ' ') + L[$"NodeKind_{n.Kind}"].Value
                           + (r.Via is { } v ? $" ({L[$"EdgeKind_{v.Kind}"].Value})" : "")
                           + (r.AlreadyShown ? $" — {L["AlreadyShown"].Value}" : "")
                           + Flags(n, L)
                           + SupLots(m.SupplierLotsOf(n));
                rows.Add(Row(tree, n.PlantId, product: n.ProductCode, productName: m.ProductName(n.ProductCode), lot: n.LotNo,
                    partner: Partner(n.PartnerCode), wo: n.WorkOrderId, docs: r.Via is { } e ? Docs(e.DocNos) : null,
                    qty: r.Via?.Qty, note: note));
            }

            if (m.Direction != TraceDirection.Forward) return rows;

            foreach (var s in m.Recall.Shipped)
                rows.Add(Row(L["Sec_Shipped"].Value, s.PlantId, product: s.ProductCode, productName: m.ProductName(s.ProductCode), lot: s.LotNo,
                    partner: Partner(s.CustomerCode), docs: s.DocNo, order: s.SalesOrderId, date: s.DocDate, qty: s.Qty,
                    note: s.IsReturn ? L["SalesReturn"].Value : L["Shipment"].Value));
            foreach (var s in m.Recall.InStock)
                rows.Add(Row(L["Sec_InStock"].Value, s.PlantId, s.WhCode, s.LocationCode, s.ProductCode, m.ProductName(s.ProductCode), s.LotNo,
                    box: string.Join(", ", s.ContainerIds), qty: s.QtyOnHand,
                    note: SupLots(m.SupplierLotsOf(s.PlantId, s.ProductCode, s.LotNo)).TrimStart()));
            foreach (var s in m.Recall.InProcess)
                rows.Add(Row(L["Sec_InProcess"].Value, s.PlantId, product: s.ProductCode, productName: m.ProductName(s.ProductCode),
                    partner: string.Join(", ", s.Processors.Select(Partner)), wo: s.WorkOrderId, qty: s.NetInput,
                    note: (s.Status is { } st ? L[$"WoStatus_{st}"].Value : L["WoUnknown"].Value)
                          + $" / {L["OutputSoFar"].Value} {s.OutputSoFar:0.####}"));
            foreach (var s in m.Recall.Departed)
                rows.Add(Row(L["Sec_Departed"].Value, s.PlantId, product: s.ProductCode, productName: m.ProductName(s.ProductCode), lot: s.LotNo,
                    partner: Partner(s.PartnerCode), wo: s.WorkOrderId, docs: Docs(s.DocNos), qty: s.Qty,
                    note: L[$"Departed_{s.Kind}"].Value));
            foreach (var s in m.Recall.Other)
                rows.Add(Row(L["Sec_Other"].Value, s.PlantId, product: s.ProductCode, productName: m.ProductName(s.ProductCode), lot: s.LotNo,
                    docs: Docs(s.DocNos), qty: s.Kind == RecallOtherKind.Truncated ? null : s.Qty,
                    note: L[$"Other_{s.Kind}"].Value + (s.TypeCode != null ? $" ({s.TypeCode})" : "")));
            return rows;
        }

        internal static string Flags(TraceNode n, IStringLocalizer L)
        {
            var parts = new List<string>();
            if (n.Has(TraceNodeFlags.NotLotControlled)) parts.Add(L["Flag_NotLotControlled"].Value);
            if (n.Has(TraceNodeFlags.BeforeTraceStart)) parts.Add(L["Flag_BeforeTraceStart"].Value);
            if (n.Has(TraceNodeFlags.Truncated))        parts.Add(L["Flag_Truncated"].Value);
            if (n.Has(TraceNodeFlags.NoOutputYet))      parts.Add(L["Flag_NoOutputYet"].Value);
            return parts.Count == 0 ? "" : " [" + string.Join(", ", parts) + "]";
        }
    }
}
