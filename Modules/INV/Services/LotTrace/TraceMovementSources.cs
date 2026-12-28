using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;

namespace SmartFactory.MES.Modules.INV.Services.LotTrace
{
    /// <summary>
    /// 正式環境的異動來源：查 <c>StockMovement</c>。
    ///
    /// <para>追溯本質上跨廠（D7），所以用 <c>.IgnorePlantFilter()</c>（具名過濾，只解除廠別、資料權限照舊；
    /// R43 不准不帶引數的 <c>IgnoreQueryFilters()</c>）。「只展開有權限的廠」由走訪決定，不在這裡。</para>
    ///
    /// <para>批號查詢以「廠 IN、品號 IN、批號 IN」撈出後在記憶體精確比對（EF 不支援 tuple IN）；
    /// 走得到 (PlantId, ProductCode, LotNo) 索引，多撈的只是同層品號與批號的交叉組合。</para>
    /// </summary>
    public sealed class EfTraceMovementSource : ITraceMovementSource
    {
        private readonly ApplicationDbContext _db;
        public EfTraceMovementSource(ApplicationDbContext db) => _db = db;

        private IQueryable<SmartFactory.MES.Modules.INV.Models.StockMovement> Moves =>
            _db.StockMovements.IgnorePlantFilter().AsNoTracking();

        public async Task<IReadOnlyList<TraceMovement>> ByLotsAsync(IReadOnlyCollection<TraceLotKey> lots, CancellationToken ct)
        {
            var plants   = lots.Select(k => k.PlantId).Distinct().ToList();
            var products = lots.Select(k => k.ProductCode).Distinct().ToList();
            var lotNos   = lots.Select(k => k.LotNo).Distinct().ToList();
            var rows = await Project(Moves.Where(m => plants.Contains(m.PlantId) && products.Contains(m.ProductCode) && lotNos.Contains(m.LotNo)))
                .ToListAsync(ct);
            var wanted = lots.ToHashSet();
            return rows.Where(m => wanted.Contains(m.Lot)).ToList();
        }

        public async Task<IReadOnlyList<TraceMovement>> ByWorkOrdersAsync(IReadOnlyCollection<TraceWorkOrderKey> workOrders, CancellationToken ct)
        {
            var ids = workOrders.Select(k => k.WorkOrderId).Distinct().ToList();
            var rows = await Project(Moves.Where(m => m.WorkOrderId != null && ids.Contains(m.WorkOrderId))).ToListAsync(ct);
            var wanted = workOrders.ToHashSet();
            return rows.Where(m => wanted.Contains(new TraceWorkOrderKey(m.PlantId, m.WorkOrderId!))).ToList();
        }

        public async Task<IReadOnlyList<TraceMovement>> ByTransferDocsAsync(IReadOnlyCollection<string> docNos, CancellationToken ct)
        {
            var docs  = docNos.Distinct().ToList();
            var codes = LotTraceRules.TransferTypeCodes.ToList();
            return await Project(Moves.Where(m => docs.Contains(m.DocNo) && codes.Contains(m.TypeCode))).ToListAsync(ct);
        }

        private static IQueryable<TraceMovement> Project(IQueryable<SmartFactory.MES.Modules.INV.Models.StockMovement> q) =>
            q.Select(m => new TraceMovement(m.PlantId, m.TypeCode, m.TypeCategory, m.Direction, m.DocNo, m.DocLineNo,
                m.ProductCode, m.LotNo, m.StockQty, m.WorkOrderId, m.PartnerCode, m.CreatedAt));
    }
}
