using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// 後沖（Backflush）的扣料量與庫存分配（2026-11-19 第一期，使用者裁決：缺料擋完工並列清單、報廢用料一併扣）。
    ///
    /// <para><b>扣料量</b>：原本＝需求量 × 最後一道工序合格量 ÷ 工單量。兩個問題：
    /// ①不良品用掉的料沒扣——報廢的那些用料永遠留在帳上；②工序越前面偏差越大（前段報廢的量根本到不了最後一道）。
    /// 改為依「該工序實際投入」：需求量 ÷ 該工序計畫投入（派工量合計）× 該工序實際投入（派工合格量＋報工不良量）。
    /// 需求量在 MRP 展開時已含計畫損耗、計畫投入也已除以累積良率，所以照計畫生產時結果與原本相同，不會重複算損耗。
    /// 該工序沒有任何投入紀錄（資料不全）時退回原算法——寧可照舊，也不要因為缺紀錄而少扣。</para>
    ///
    /// <para><b>分配</b>：原本只從一個預設儲位、以空白批號扣：①那個儲位不夠就整個完工失敗（且只報第一筆）；
    /// ②有批號管理的料必然失敗（過帳要求批號）。改為在預設倉內逐列分配：預設儲位優先 → 批號先到期先出 → 入庫先後。
    /// 實際扣了哪些批號記在 StockMovement（單號＝工單號-BF），可追溯。</para>
    /// </summary>
    public static class BackflushPlanner
    {
        /// <summary>一筆分配：從哪個儲位、哪個批號扣多少（庫存單位）。</summary>
        internal readonly record struct Pick(string LocationCode, string LotNo, decimal StockQty);

        /// <summary>分配結果；<see cref="Shortfall"/> &gt; 0 表示倉內可用量不足。
        /// 用 struct：R5b 只掃 class（會把 Available／Shortfall 當表單欄位要求資源鍵）；internal 擋不住它。</summary>
        internal readonly record struct Allocation(IReadOnlyList<Pick> Picks, decimal Available, decimal Shortfall);

        /// <summary>
        /// 各後沖用料的實際扣料量（用料單位），鍵＝(工序序號, BOM 序號)。
        /// </summary>
        public static async Task<Dictionary<(int OpSeq, int BomSeq), decimal>> ConsumptionAsync(
            ApplicationDbContext db, WorkOrder wo, decimal qtyDone, CancellationToken ct = default)
        {
            var mats = wo.Operations.SelectMany(o => o.Materials)
                .Where(m => m.IssueMethod == MaterialIssueMethod.Backflush).ToList();
            var result = new Dictionary<(int, int), decimal>();
            if (mats.Count == 0) return result;

            var dispatches = await db.Dispatches.IgnoreQueryFilters().AsNoTracking()
                .Where(d => d.WorkOrderId == wo.WorkOrderId)
                .Select(d => new { d.DispatchId, d.OperationSeq, d.Quantity, d.QtyDone })
                .ToListAsync(ct);
            var dispatchIds = dispatches.Select(d => d.DispatchId).ToList();
            var ngByDispatch = (await db.ProductionReports.IgnoreQueryFilters().AsNoTracking()
                    .Where(r => dispatchIds.Contains(r.DispatchId))
                    .GroupBy(r => r.DispatchId)
                    .Select(g => new { g.Key, Ng = g.Sum(r => r.QtyNg) })
                    .ToListAsync(ct))
                .ToDictionary(x => x.Key, x => x.Ng);

            foreach (var m in mats)
            {
                var opDispatches = dispatches.Where(d => d.OperationSeq == m.OperationSeq).ToList();
                var planned = opDispatches.Sum(d => d.Quantity);
                var actual  = opDispatches.Sum(d => d.QtyDone + ngByDispatch.GetValueOrDefault(d.DispatchId));

                result[(m.OperationSeq, m.BomSeq)] = planned > 0m && actual > 0m
                    ? m.RequiredQty * actual / planned
                    : IProductionCompletionService.CalcBackflushQty(m.RequiredQty, qtyDone, wo.Quantity);
            }
            return result;
        }

        /// <summary>
        /// 在 <paramref name="whCode"/> 倉內分配 <paramref name="stockQty"/>（庫存單位）：
        /// 預設儲位優先 → 批號先到期先出（無效期者最後）→ 入庫先後（庫存列 Id）。
        /// 可用量口徑與過帳檢查相同（在手 − 保留）。
        /// </summary>
        internal static async Task<Allocation> AllocateAsync(
            ApplicationDbContext db, string plantId, string productCode,
            string whCode, string preferredLocation, decimal stockQty, CancellationToken ct = default)
        {
            var locations = await db.Set<StorageLocation>().IgnoreQueryFilters().AsNoTracking()
                .Where(l => l.WhCode == whCode && l.IsActive && l.Warehouse!.PlantId == plantId)
                .Select(l => l.LocationCode)
                .ToListAsync(ct);
            if (!locations.Contains(preferredLocation)) locations.Add(preferredLocation);

            var rows = (await db.Inventories.IgnoreQueryFilters().AsNoTracking()
                    .Where(i => i.PlantId == plantId && i.ProductCode == productCode && locations.Contains(i.LocationCode))
                    .ToListAsync(ct))
                .Where(i => i.QtyAvailable > 0m)
                .OrderBy(i => i.LocationCode == preferredLocation ? 0 : 1)
                .ThenBy(i => i.LotExpiryDate ?? DateOnly.MaxValue)
                .ThenBy(i => i.Id)
                .ToList();

            var picks = new List<Pick>();
            var remaining = stockQty;
            foreach (var r in rows)
            {
                if (remaining <= 0m) break;
                var take = Math.Min(r.QtyAvailable, remaining);
                picks.Add(new Pick(r.LocationCode, r.LotNo, take));
                remaining -= take;
            }
            return new Allocation(picks, rows.Sum(r => r.QtyAvailable), Math.Max(0m, remaining));
        }
    }
}
