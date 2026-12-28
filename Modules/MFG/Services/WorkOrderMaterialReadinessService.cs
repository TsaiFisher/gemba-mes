using SmartFactory.MES.Modules._Shared;
using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// §21.5 物料備齊確認閘口實作（v1）。
    /// 規則（逐料）：
    ///   1. Backflush 料與一般料同口徑（2026-11-19 起；原本一律 Ready，完工時才發現缺料）。
    ///   2. 有 ChildWorkOrderId（自製半成品）→ 子工單須 Completed，否則 PendingSubassembly。
    ///   3. 其餘 → 本工單可用量（廠級自由量 ＋ 本工單自身 Active 在手預留）≥ RequiredQty，否則 Shortage。
    /// 整體：任一非 Ready → Shortage；全 Ready → Ready。寫回 WorkOrder.MaterialReadinessStatus。
    /// </summary>
    public class WorkOrderMaterialReadinessService : IWorkOrderMaterialReadinessService
    {
        private readonly ApplicationDbContext _db;
        private readonly IInventoryReservationService _reservations;

        public WorkOrderMaterialReadinessService(ApplicationDbContext db, IInventoryReservationService reservations)
        {
            _db = db;
            _reservations = reservations;
        }

        public async Task<MaterialReadinessResult> CheckAsync(string workOrderId, CancellationToken ct = default)
        {
            var result = await EvaluateAsync(workOrderId, ct);
            var wo = await _db.WorkOrders.FirstAsync(w => w.WorkOrderId == workOrderId, ct);
            wo.MaterialReadinessStatus = result.Overall;
            wo.UpdatedAt = DateTime.UtcNow;
            await _db.SaveChangesAsync(ct);
            return result;
        }

        public async Task<MaterialReadinessResult> EvaluateAsync(string workOrderId, CancellationToken ct = default)
        {
            var wo = await _db.WorkOrders.AsNoTracking()
                .Include(w => w.Operations).ThenInclude(o => o.Materials)
                .FirstOrDefaultAsync(w => w.WorkOrderId == workOrderId, ct)
                ?? throw new InvalidOperationException(PzText.Get("Mfg_WorkOrderNotFoundFmt", workOrderId));

            var plantId = wo.PlantId ?? string.Empty;
            var materials = wo.Operations.SelectMany(o => o.Materials).ToList();

            var lines = new List<MaterialReadinessLine>();
            foreach (var mat in materials)
            {
                // 1. 後沖料（Backflush）與一般料同口徑判定（2026-11-19）：原本一律視為備齊，
                //    完工時才發現不夠，整張完工入庫失敗——現在開工前的閘口就看得到。

                // 2. 自製半成品：子工單須完工
                if (!string.IsNullOrEmpty(mat.ChildWorkOrderId))
                {
                    var childCompleted = await _db.WorkOrders.AsNoTracking()
                        .AnyAsync(w => w.WorkOrderId == mat.ChildWorkOrderId
                                    && (w.Status == WorkOrderStatus.Completed || w.Status == WorkOrderStatus.Closed), ct);
                    lines.Add(new MaterialReadinessLine(
                        mat.ProductCode, mat.RequiredQty, 0m,
                        childCompleted ? MaterialLineReadiness.Ready : MaterialLineReadiness.PendingSubassembly));
                    continue;
                }

                // 3. 採購/庫存料：本工單可用量＝廠級自由量 ＋ 本工單自身已鎖住的預留
                //    （MRP 展開時已為本工單鎖住在手庫存，該預留同時被 GetPlantAvailableQtyAsync 扣掉；
                //     不加回的話，MRP 鎖料越成功、本工單越被自己的預留判為缺料。
                //     自身預留含「該工單的備料單」預留——備料確認時工單預留已轉移過去）
                //    要比的是「還沒發出去的量」：已發到現場的料不在倉庫、也不再佔本工單預留，
                //    拿全額需求去比會把「料全數發完」的工單判成缺料、Block 下開不了工（2026-12-10 手機驗收 G4）。
                var open = OpenQty(mat);
                var free = await _reservations.GetPlantAvailableQtyAsync(plantId, mat.ProductCode, ct);
                var own  = await _reservations.GetReservedForWorkOrderAsync(
                    workOrderId, mat.ProductCode, ct);
                var available = free + own;
                lines.Add(new MaterialReadinessLine(
                    mat.ProductCode, open, available,
                    available >= open ? MaterialLineReadiness.Ready : MaterialLineReadiness.Shortage));
            }

            var overall = lines.All(l => l.State == MaterialLineReadiness.Ready)
                ? MaterialReadinessStatus.Ready
                : MaterialReadinessStatus.Shortage;

            return new MaterialReadinessResult(overall, lines);
        }

        /// <summary>
        /// 尚需備齊量＝需求 −（已發 − 已退），最小 0。與「工單物料狀態」的未發量（OpenQty）同一算式；
        /// 後沖料完工前已發量為 0，等於全額需求。
        /// </summary>
        public static decimal OpenQty(WorkOrderMaterial m) =>
            Math.Max(m.RequiredQty - (m.IssuedQty - m.ReturnedQty), 0m);
    }
}
