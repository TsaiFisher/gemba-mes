using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules.INV.Services.LotTrace
{
    /// <summary>批號追溯畫面的資料組裝（第 6 步）：箱號換批號、正向追溯圖彙總成召回範圍。</summary>
    public interface ILotTraceReportService
    {
        /// <summary>
        /// 箱號 → 批號（F1「可輸入箱號，經箱與批號的對應換成批號」）。
        /// 箱子目前綁著批號就用它；已清空（出貨、領用完）就取最後一次綁定的批號——召回時手上常常只剩箱子的標籤。
        /// 查不到、從未裝過、或箱子所在的廠使用者沒有權限時回 null（不透露別廠的箱子存在）。
        /// </summary>
        Task<TraceLotKey?> ResolveContainerAsync(string containerUnitId, CancellationToken ct = default);

        /// <summary>正向追溯圖 → 召回範圍（F3）。反向圖沒有「去向」，傳進來會丟例外。</summary>
        Task<RecallScope> BuildRecallAsync(TraceGraph forward, CancellationToken ct = default);

        /// <summary>顯示用：圖上每個批的供應商批號（F5；只有收貨來、且填了供應商批號的批才有）。</summary>
        Task<IReadOnlyDictionary<TraceLotKey, IReadOnlyList<string>>> SupplierLotsAsync(TraceGraph graph, CancellationToken ct = default);
    }

    /// <summary>
    /// <para>所有查詢都用 <c>.IgnorePlantFilter()</c>（追溯本質上跨廠，D7；R43 只准具名過濾），
    /// 範圍一律由追溯圖決定：圖上的批號節點只會出現在使用者有權限的廠（走訪已經處理過 D7），
    /// 這裡不會多看到任何別廠的資料。資料權限（DataAuth）照舊生效。</para>
    /// </summary>
    public sealed class LotTraceReportService : ILotTraceReportService
    {
        private readonly ApplicationDbContext _db;
        private readonly IUserContext _user;
        private readonly IPlantSwitchService _plants;

        public LotTraceReportService(ApplicationDbContext db, IUserContext user, IPlantSwitchService plants)
        {
            _db = db; _user = user; _plants = plants;
        }

        public async Task<TraceLotKey?> ResolveContainerAsync(string containerUnitId, CancellationToken ct = default)
        {
            var id = (containerUnitId ?? "").Trim().ToUpperInvariant();
            if (id.Length == 0) return null;

            var box = await _db.ContainerUnits.IgnorePlantFilter().AsNoTracking()
                .Where(u => u.ContainerUnitId == id)
                .Select(u => new { u.PlantId, u.ProductCode, u.LotNo })
                .FirstOrDefaultAsync(ct);
            if (box is null || string.IsNullOrEmpty(box.PlantId)) return null;

            var allowed = (await _plants.GetSwitchablePlantsAsync(_user.UserId)).Plants.Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            if (!allowed.Contains(box.PlantId)) return null;

            if (!string.IsNullOrEmpty(box.ProductCode) && !string.IsNullOrEmpty(box.LotNo))
                return new TraceLotKey(box.PlantId, box.ProductCode, box.LotNo);

            // 已清空：取最後一次帶批號的歷程（綁定、在製裝箱……）
            var last = await _db.ContainerUnitHistories.IgnorePlantFilter().AsNoTracking()
                .Where(h => h.ContainerUnitId == id && h.ProductCode != null && h.LotNo != null && h.LotNo != "")
                .OrderByDescending(h => h.OccurredAt).ThenByDescending(h => h.Id)
                .Select(h => new { h.PlantId, h.ProductCode, h.LotNo })
                .FirstOrDefaultAsync(ct);
            if (last is null) return null;
            var plant = string.IsNullOrEmpty(last.PlantId) ? box.PlantId : last.PlantId;
            return allowed.Contains(plant) ? new TraceLotKey(plant, last.ProductCode!, last.LotNo!) : null;
        }

        public Task<IReadOnlyDictionary<TraceLotKey, IReadOnlyList<string>>> SupplierLotsAsync(TraceGraph graph, CancellationToken ct = default) =>
            SupplierLotLookup.OfLotsAsync(_db,
                graph.Nodes.Where(n => n.Kind == TraceNodeKind.Lot && !string.IsNullOrEmpty(n.LotNo))
                    .Select(n => new TraceLotKey(n.PlantId!, n.ProductCode!, n.LotNo!)).ToList(), ct);

        public async Task<RecallScope> BuildRecallAsync(TraceGraph g, CancellationToken ct = default)
        {
            if (g.Direction != TraceDirection.Forward)
                throw new ArgumentException("A recall scope can only be built from a forward trace.", nameof(g));

            var nodes = g.Nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
            var lotNodes = g.Nodes.Where(n => n.Kind == TraceNodeKind.Lot).ToList();
            var controlledLots = lotNodes.Where(n => !n.Has(TraceNodeFlags.NotLotControlled))
                .Select(n => new TraceLotKey(n.PlantId!, n.ProductCode!, n.LotNo!)).ToList();

            var shipped   = await ShippedAsync(g, nodes, ct);
            var inStock   = await InStockAsync(controlledLots, ct);
            var (inProcess, woDeparted) = await WorkOrdersAsync(g, ct);
            var departed  = Departed(g, nodes).Concat(woDeparted).ToList();
            var other     = Other(g, nodes);
            return new RecallScope(shipped, inStock, inProcess, departed, other);
        }

        // ── 已出貨 ───────────────────────────────────────────────────────

        /// <summary>
        /// 每條「批 → 客戶」的邊拆回單據：讀這些批的異動，套用與走訪<b>同一個</b>判斷（<see cref="LotTraceRules.IsPartnerFlow"/>、
        /// 起始時間），所以同一客戶同一批的列加總一定等於邊上的淨量。銷退列為負數，「扣除銷退」在畫面上看得到是哪一張。
        /// </summary>
        private async Task<List<RecallShippedRow>> ShippedAsync(TraceGraph g, Dictionary<string, TraceNode> nodes, CancellationToken ct)
        {
            var edges = g.Edges.Where(e => e.Kind == TraceEdgeKind.PartnerOutflow
                                        && nodes.TryGetValue(e.ToId, out var to) && to.Kind == TraceNodeKind.Customer).ToList();
            if (edges.Count == 0) return [];

            var pairs = edges.Select(e => (Lot: LotKeyOf(nodes[e.FromId]), Customer: nodes[e.ToId].PartnerCode!)).ToList();
            var moves = await new EfTraceMovementSource(_db).ByLotsAsync(pairs.Select(p => p.Lot).Distinct().ToList(), ct);

            var raw = new List<(TraceLotKey Lot, string Customer, string DocNo, decimal Qty)>();
            foreach (var (lot, customer) in pairs)
            {
                foreach (var d in moves.Where(m => m.Lot == lot && m.PartnerCode == customer
                                                   && LotTraceRules.IsPartnerFlow(m)
                                                   && !LotTraceRules.IsBeforeTraceStart(m, g.TraceStartUtc))
                                       .GroupBy(m => m.DocNo))
                {
                    var qty = -d.Sum(m => m.SignedQty);     // 出庫為正、銷退入庫為負
                    if (qty != 0m) raw.Add((lot, customer, d.Key, qty));
                }
            }

            var docNos = raw.Select(r => r.DocNo).Distinct().ToList();
            var shipments = await _db.GoodsShipments.IgnorePlantFilter().AsNoTracking()
                .Where(s => docNos.Contains(s.GoodsShipmentId))
                .Select(s => new { s.GoodsShipmentId, s.SalesOrderId, s.ShipDate })
                .ToDictionaryAsync(s => s.GoodsShipmentId, ct);
            var returns = await _db.SalesReturns.IgnorePlantFilter().AsNoTracking()
                .Where(r => docNos.Contains(r.SalesReturnId))
                .Select(r => new { r.SalesReturnId, r.GoodsShipmentId, r.ReturnDate })
                .ToDictionaryAsync(r => r.SalesReturnId, ct);
            // 銷退單的訂單號經它的出貨單取
            var returnShipIds = returns.Values.Where(r => r.GoodsShipmentId != null && !shipments.ContainsKey(r.GoodsShipmentId))
                .Select(r => r.GoodsShipmentId!).Distinct().ToList();
            var returnOrders = returnShipIds.Count == 0
                ? new Dictionary<string, string?>()
                : await _db.GoodsShipments.IgnorePlantFilter().AsNoTracking()
                    .Where(s => returnShipIds.Contains(s.GoodsShipmentId))
                    .ToDictionaryAsync(s => s.GoodsShipmentId, s => s.SalesOrderId, ct);

            return raw.Select(r =>
                {
                    if (returns.TryGetValue(r.DocNo, out var ret))
                    {
                        string? so = null;
                        if (ret.GoodsShipmentId != null)
                            so = shipments.TryGetValue(ret.GoodsShipmentId, out var s0) ? s0.SalesOrderId
                               : returnOrders.GetValueOrDefault(ret.GoodsShipmentId);
                        return new RecallShippedRow(r.Lot.PlantId, r.Customer, r.DocNo, true, so, ret.ReturnDate, r.Lot.ProductCode, r.Lot.LotNo, r.Qty);
                    }
                    shipments.TryGetValue(r.DocNo, out var s);
                    return new RecallShippedRow(r.Lot.PlantId, r.Customer, r.DocNo, r.Qty < 0m, s?.SalesOrderId, s?.ShipDate,
                        r.Lot.ProductCode, r.Lot.LotNo, r.Qty);
                })
                .OrderBy(r => r.CustomerCode, StringComparer.Ordinal)
                .ThenBy(r => r.ProductCode, StringComparer.Ordinal).ThenBy(r => r.LotNo, StringComparer.Ordinal)
                .ThenBy(r => r.IsReturn).ThenBy(r => r.DocDate).ThenBy(r => r.DocNo, StringComparer.Ordinal)
                .ToList();
        }

        // ── 仍在庫 ───────────────────────────────────────────────────────

        private async Task<List<RecallInStockRow>> InStockAsync(List<TraceLotKey> lots, CancellationToken ct)
        {
            if (lots.Count == 0) return [];
            var wanted = lots.ToHashSet();
            var plants   = lots.Select(k => k.PlantId).Distinct().ToList();
            var products = lots.Select(k => k.ProductCode).Distinct().ToList();
            var lotNos   = lots.Select(k => k.LotNo).Distinct().ToList();

            // 「廠 IN、品號 IN、批號 IN」撈出後在記憶體精確比對（與 EfTraceMovementSource 同一做法，EF 不支援 tuple IN）
            var inv = (await _db.Inventories.IgnorePlantFilter().AsNoTracking()
                    .Where(i => plants.Contains(i.PlantId) && products.Contains(i.ProductCode) && lotNos.Contains(i.LotNo) && i.QtyOnHand != 0m)
                    .Select(i => new { i.PlantId, i.ProductCode, i.LotNo, i.LocationCode, i.QtyOnHand })
                    .ToListAsync(ct))
                .Where(i => wanted.Contains(new TraceLotKey(i.PlantId, i.ProductCode, i.LotNo)))
                .ToList();
            if (inv.Count == 0) return [];

            // 儲位 → 倉庫：儲位主檔沒有廠別，經倉庫（有廠別）對回來
            var locCodes = inv.Select(i => i.LocationCode).Distinct().ToList();
            // （R30：StorageLocation 沒有廠別過濾，經 Join 倉庫表態範圍）
            var locWh = await _db.StorageLocations.AsNoTracking()
                .Where(l => locCodes.Contains(l.LocationCode))
                .Join(_db.Warehouses.IgnorePlantFilter().AsNoTracking().Where(w => w.PlantId != null && plants.Contains(w.PlantId)),
                      l => l.WhCode, w => w.WhCode, (l, w) => new { w.PlantId, l.LocationCode, l.WhCode })
                .ToListAsync(ct);
            var whOf = locWh.GroupBy(x => (x.PlantId!, x.LocationCode)).ToDictionary(x => x.Key, x => x.First().WhCode);

            var boxes = (await _db.ContainerUnits.IgnorePlantFilter().AsNoTracking()
                    .Where(u => u.IsActive && u.PlantId != null && plants.Contains(u.PlantId)
                                && u.ProductCode != null && products.Contains(u.ProductCode)
                                && u.LotNo != null && lotNos.Contains(u.LotNo))
                    .Select(u => new { u.PlantId, u.ProductCode, u.LotNo, u.ContainerUnitId })
                    .ToListAsync(ct))
                .GroupBy(u => new TraceLotKey(u.PlantId!, u.ProductCode!, u.LotNo!))
                .ToDictionary(x => x.Key, x => (IReadOnlyList<string>)x.Select(u => u.ContainerUnitId).OrderBy(s => s, StringComparer.Ordinal).ToList());

            return inv
                .Select(i =>
                {
                    var key = new TraceLotKey(i.PlantId, i.ProductCode, i.LotNo);
                    return new RecallInStockRow(i.PlantId, whOf.GetValueOrDefault((i.PlantId, i.LocationCode)), i.LocationCode,
                        i.ProductCode, i.LotNo, boxes.GetValueOrDefault(key) ?? [], i.QtyOnHand);
                })
                .OrderBy(r => r.PlantId, StringComparer.Ordinal).ThenBy(r => r.ProductCode, StringComparer.Ordinal)
                .ThenBy(r => r.LotNo, StringComparer.Ordinal).ThenBy(r => r.WhCode, StringComparer.Ordinal)
                .ThenBy(r => r.LocationCode, StringComparer.Ordinal)
                .ToList();
        }

        // ── 工單：仍在製，或已結案卻沒有產出 ───────────────────────────────

        /// <summary>工單還沒結束：已規劃、已釋出、生產中、已完工待入庫（完工但還沒入庫的量仍在現場）。</summary>
        internal static bool IsStillInProcess(WorkOrderStatus? status) =>
            status is null or WorkOrderStatus.Planned or WorkOrderStatus.Released or WorkOrderStatus.InProgress or WorkOrderStatus.Completed;

        private async Task<(List<RecallInProcessRow>, List<RecallDepartedRow>)> WorkOrdersAsync(TraceGraph g, CancellationToken ct)
        {
            var woNodes = g.Nodes.Where(n => n.Kind == TraceNodeKind.WorkOrder).ToList();
            if (woNodes.Count == 0) return ([], []);

            var ids = woNodes.Select(n => n.WorkOrderId!).Distinct().ToList();
            var wos = (await _db.WorkOrders.IgnorePlantFilter().AsNoTracking()
                    .Where(w => ids.Contains(w.WorkOrderId))
                    .Select(w => new { w.PlantId, w.WorkOrderId, w.ProductCode, w.Status, w.Type })
                    .ToListAsync(ct))
                .Where(w => w.PlantId != null)
                .ToDictionary(w => (w.PlantId!, w.WorkOrderId));

            var inProcess = new List<RecallInProcessRow>();
            var departed = new List<RecallDepartedRow>();
            foreach (var n in woNodes.OrderBy(n => n.PlantId, StringComparer.Ordinal).ThenBy(n => n.WorkOrderId, StringComparer.Ordinal))
            {
                var inEdges = g.EdgesTo(n.Id).Where(e => e.Kind == TraceEdgeKind.WorkOrderInput).ToList();
                var input = inEdges.Sum(e => e.Qty);
                var output = g.EdgesFrom(n.Id).Where(e => e.Kind == TraceEdgeKind.WorkOrderOutput).Sum(e => e.Qty);
                var found = wos.TryGetValue((n.PlantId!, n.WorkOrderId!), out var wo);
                var status = found ? wo!.Status : (WorkOrderStatus?)null;

                if (IsStillInProcess(status))
                {
                    inProcess.Add(new RecallInProcessRow(n.PlantId!, n.WorkOrderId!, found ? wo!.ProductCode : null, status, input, output, n.Processors));
                }
                else if (n.Has(TraceNodeFlags.NoOutputYet))
                {
                    var kind = wo!.Type == WorkOrderType.Rework ? RecallDepartedKind.ReworkLoss : RecallDepartedKind.ClosedWithoutOutput;
                    departed.Add(new RecallDepartedRow(kind, n.PlantId, wo.ProductCode, null, null, n.WorkOrderId, input,
                        inEdges.SelectMany(e => e.DocNos).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList()));
                }
                // 已結案且有產出：量已經流到產出的批，由那些批的去向表達，這裡不重複列
            }
            return (inProcess, departed);
        }

        // ── 已離開：報廢、退回供應商 ─────────────────────────────────────

        private static IEnumerable<RecallDepartedRow> Departed(TraceGraph g, Dictionary<string, TraceNode> nodes)
        {
            foreach (var e in g.Edges)
            {
                if (!nodes.TryGetValue(e.FromId, out var from) || from.Kind != TraceNodeKind.Lot) continue;
                var to = nodes[e.ToId];
                if (e.Kind == TraceEdgeKind.Scrap)
                    yield return new RecallDepartedRow(RecallDepartedKind.Scrap, from.PlantId, from.ProductCode, from.LotNo, null, null, e.Qty, e.DocNos);
                else if (e.Kind == TraceEdgeKind.PartnerOutflow && to.Kind == TraceNodeKind.Supplier)
                    yield return new RecallDepartedRow(RecallDepartedKind.ReturnedToSupplier, from.PlantId, from.ProductCode, from.LotNo, to.PartnerCode, null, e.Qty, e.DocNos);
            }
        }

        // ── 另列 ─────────────────────────────────────────────────────────

        private static List<RecallOtherRow> Other(TraceGraph g, Dictionary<string, TraceNode> nodes)
        {
            var rows = new List<RecallOtherRow>();
            decimal Inflow(string id) => g.EdgesTo(id).Sum(e => e.Qty);
            List<string> InDocs(string id) => g.EdgesTo(id).SelectMany(e => e.DocNos).Distinct().OrderBy(d => d, StringComparer.Ordinal).ToList();

            foreach (var n in g.Nodes)
            {
                switch (n.Kind)
                {
                    case TraceNodeKind.Lot:
                        if (n.Has(TraceNodeFlags.NotLotControlled))
                            rows.Add(new RecallOtherRow(RecallOtherKind.NotLotControlled, n.PlantId, n.ProductCode, n.LotNo, null, Inflow(n.Id), InDocs(n.Id)));
                        if (n.Has(TraceNodeFlags.BeforeTraceStart))
                            rows.Add(new RecallOtherRow(RecallOtherKind.BeforeTraceStart, n.PlantId, n.ProductCode, n.LotNo, null, n.BeforeTraceStartNetQty, []));
                        foreach (var u in n.UnlinkedFlows)
                            rows.Add(new RecallOtherRow(RecallOtherKind.Unlinked, n.PlantId, n.ProductCode, n.LotNo, u.TypeCode, -u.NetQty, u.DocNos));
                        break;
                    case TraceNodeKind.OtherPlant:
                        rows.Add(new RecallOtherRow(RecallOtherKind.OtherPlant, null, n.ProductCode, null, null, Inflow(n.Id), []));
                        break;
                    case TraceNodeKind.InTransit:
                        foreach (var e in g.EdgesTo(n.Id))
                        {
                            var from = nodes[e.FromId];
                            rows.Add(new RecallOtherRow(RecallOtherKind.InTransit, from.PlantId, from.ProductCode, from.LotNo, null, e.Qty, e.DocNos));
                        }
                        break;
                }
                if (n.Has(TraceNodeFlags.Truncated))
                    rows.Add(new RecallOtherRow(RecallOtherKind.Truncated, n.PlantId, n.ProductCode, n.LotNo, null, 0m, []));
            }
            return rows.OrderBy(r => r.Kind).ThenBy(r => r.PlantId, StringComparer.Ordinal)
                .ThenBy(r => r.ProductCode, StringComparer.Ordinal).ThenBy(r => r.LotNo, StringComparer.Ordinal)
                .ThenBy(r => r.TypeCode, StringComparer.Ordinal).ToList();
        }

        private static TraceLotKey LotKeyOf(TraceNode n) => new(n.PlantId!, n.ProductCode!, n.LotNo!);
    }
}
