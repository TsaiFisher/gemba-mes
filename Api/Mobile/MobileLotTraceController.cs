using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules._Shared;
using SmartFactory.MES.Modules.INV.Services.LotTrace;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Api.Mobile
{
    /// <summary>
    /// 手機追溯摘要（lot-traceability-a1.md F4 第二步、§10.9）：掃箱號或輸入批號，回「反向一層＋召回範圍的數字」。
    /// 明細（整棵樹、逐張單據）不在手機上展開，回傳桌機「批號追溯」的連結。
    ///
    /// <para><b>兩道權限</b>：手機作業「批號追溯摘要」決定入口；桌機「批號追溯」的讀取權決定看不看得到資料——
    /// 結果列出供應商、客戶與單號，桌機刻意不給現場作業員（OP），手機不能變成繞過的後門。</para>
    /// </summary>
    [Route("api/mobile/inv/lot-trace")]
    [ApiController]
    [Authorize(Policy = "AuthenticatedUser")]
    public class MobileLotTraceController : ControllerBase
    {
        /// <summary>桌機「批號追溯」的選單鍵（與 <c>LotTraceController.MenuKey</c> 同一個）。</summary>
        internal const string DesktopMenuKey = "LotTrace";

        /// <summary>同一個批號對到的品號最多列幾個讓使用者選（批號在不同品號間重複通常只有少數幾個）。</summary>
        internal const int MaxCandidates = 20;

        private readonly ApplicationDbContext _db;
        private readonly IUserContext _user;
        private readonly IMobilePermissionService _mobilePermission;
        private readonly IPermissionService _permissions;
        private readonly ILotTraceService _trace;
        private readonly ILotTraceReportService _report;

        public MobileLotTraceController(
            ApplicationDbContext db, IUserContext user, IMobilePermissionService mobilePermission,
            IPermissionService permissions, ILotTraceService trace, ILotTraceReportService report)
        {
            _db = db; _user = user; _mobilePermission = mobilePermission;
            _permissions = permissions; _trace = trace; _report = report;
        }

        private async Task<IActionResult?> RequireMobilePermissionAsync(string moduleKey, string actionKey)
        {
            var roleId = _user.ActiveRoleId;
            if (!string.IsNullOrEmpty(roleId)
                && await _mobilePermission.CanExecuteAsync(roleId, moduleKey, actionKey)
                && await _permissions.CanRead(DesktopMenuKey))
                return null;

            return StatusCode(StatusCodes.Status403Forbidden,
                new MobileErrorResult(Error: new("FORBIDDEN", PzText.Get("Mob_ForbiddenAction"))));
        }

        /// <summary>
        /// <paramref name="code"/> 先當箱號查（箱子已清空就取最後一次裝的批），不是箱號再當目前廠的批號。
        /// 同一個批號對到不只一個品號、又沒給 <paramref name="productCode"/> 時，回 <c>candidates</c> 讓使用者選。
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> Get([FromQuery] string? code, [FromQuery] string? productCode, CancellationToken ct)
        {
            if (await RequireMobilePermissionAsync("Inv", "LotTrace") is { } forbidden) return forbidden;

            var input = (code ?? "").Trim();
            if (input.Length == 0)
                return BadRequest(new MobileErrorResult(Error: new("INVALID_CODE", PzText.Get("Mob_LotTraceCodeRequired"))));

            TraceLotKey start;
            string? containerId = null;
            if (await _report.ResolveContainerAsync(input, ct) is { } boxLot)
            {
                start = boxLot;
                containerId = input.ToUpperInvariant();
            }
            else
            {
                var plant = _user.PlantId;
                if (string.IsNullOrEmpty(plant)) return NotFoundResult();
                var product = string.IsNullOrWhiteSpace(productCode) ? null : productCode.Trim();
                // 部分索引 (PlantId, LotNo)：手機只掃得到批號標籤，不知道品號
                var products = await _db.StockMovements.IgnorePlantFilter().AsNoTracking()
                    .Where(m => m.PlantId == plant && m.LotNo == input && (product == null || m.ProductCode == product))
                    .Select(m => m.ProductCode).Distinct().OrderBy(p => p).Take(MaxCandidates + 1)
                    .ToListAsync(ct);
                if (products.Count == 0) return NotFoundResult();
                if (products.Count > 1)
                {
                    var names = await ProductNamesAsync(products, ct);
                    return Ok(new MobileOkResult(Data: new
                    {
                        candidates = products.Take(MaxCandidates)
                            .Select(p => new { productCode = p, productName = names.GetValueOrDefault(p) ?? "" }),
                        lotNo = input,
                        more = products.Count > MaxCandidates,
                    }));
                }
                start = new TraceLotKey(plant, products[0], input);
            }

            var backward = await _trace.TraceAsync(start.PlantId, start.ProductCode, start.LotNo, TraceDirection.Backward,
                LotTraceMobileSummaryBuilder.BackwardDepth, ct);
            var forward = await _trace.TraceAsync(start.PlantId, start.ProductCode, start.LotNo, TraceDirection.Forward, ct: ct);
            var recall = await _report.BuildRecallAsync(forward, ct);
            var supplierLots = await _report.SupplierLotsAsync(backward, ct);
            var s = LotTraceMobileSummaryBuilder.Build(start, backward, forward, recall);

            var productCodes = s.Sources.SelectMany(x => x.Inputs.Select(i => i.ProductCode).Append(x.ProductCode))
                .Append(start.ProductCode).OfType<string>().Distinct().ToList();
            var productNames = await ProductNamesAsync(productCodes, ct);
            var uoms = await _db.Products.AsNoTracking().Where(p => productCodes.Contains(p.ProductCode))
                .ToDictionaryAsync(p => p.ProductCode, p => p.StockUom ?? "", ct);
            var partnerCodes = s.Sources.Select(x => x.PartnerCode).OfType<string>().Distinct().ToList();
            var partnerNames = await _db.Companies.AsNoTracking().Where(c => partnerCodes.Contains(c.CompanyCode))
                .ToDictionaryAsync(c => c.CompanyCode, c => c.CompanyName, ct);

            string Desktop(TraceDirection d) =>
                $"/LotTrace?plantId={Uri.EscapeDataString(start.PlantId)}&productCode={Uri.EscapeDataString(start.ProductCode)}"
                + $"&lotNo={Uri.EscapeDataString(start.LotNo)}&direction={d}&searched=true";

            return Ok(new MobileOkResult(Data: new
            {
                start = new
                {
                    plantId = start.PlantId, productCode = start.ProductCode, productName = productNames.GetValueOrDefault(start.ProductCode) ?? "",
                    lotNo = start.LotNo, containerId, uom = uoms.GetValueOrDefault(start.ProductCode) ?? "",
                    supplierLots = supplierLots.GetValueOrDefault(start) ?? Array.Empty<string>(),
                },
                sources = s.Sources.Select(x => new
                {
                    kind = x.Kind, relation = x.Relation, plantId = x.PlantId, productCode = x.ProductCode,
                    productName = x.ProductCode is { } pc ? productNames.GetValueOrDefault(pc) ?? "" : "",
                    lotNo = x.LotNo, workOrderId = x.WorkOrderId, partnerCode = x.PartnerCode,
                    partnerName = x.PartnerCode is { } c ? partnerNames.GetValueOrDefault(c) ?? "" : "",
                    qty = x.Qty, docNos = x.DocNos,
                    inputs = x.Inputs.Select(i => new
                    {
                        kind = i.Kind, productCode = i.ProductCode,
                        productName = i.ProductCode is { } ip ? productNames.GetValueOrDefault(ip) ?? "" : "",
                        lotNo = i.LotNo, qty = i.Qty, notLotControlled = i.NotLotControlled,
                        uom = i.ProductCode is { } iu ? uoms.GetValueOrDefault(iu) ?? "" : "",
                    }),
                }),
                unlinkedInQty = s.UnlinkedInQty,
                beforeTraceStartQty = s.BeforeTraceStartQty,
                recall = new
                {
                    customers = s.Recall.Customers, shipmentDocs = s.Recall.ShipmentDocs,
                    inStockLocations = s.Recall.InStockLocations, inStockLots = s.Recall.InStockLots,
                    inProcessWorkOrders = s.Recall.InProcessWorkOrders, departed = s.Recall.Departed, other = s.Recall.Other,
                },
                forwardTruncated = s.ForwardTruncated,
                desktopBackwardUrl = Desktop(TraceDirection.Backward),
                desktopForwardUrl  = Desktop(TraceDirection.Forward),
            }));
        }

        private IActionResult NotFoundResult() =>
            NotFound(new MobileErrorResult(Error: new("NOT_FOUND", PzText.Get("Mob_LotTraceNotFound"))));

        private Task<Dictionary<string, string>> ProductNamesAsync(IReadOnlyCollection<string> codes, CancellationToken ct) =>
            _db.Products.AsNoTracking().Where(p => codes.Contains(p.ProductCode))
                .ToDictionaryAsync(p => p.ProductCode, p => p.ProductName, ct);
    }
}
