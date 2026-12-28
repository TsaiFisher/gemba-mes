using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.INV.Models;

namespace SmartFactory.MES.Modules.INV.Services.LotTrace
{
    /// <summary>
    /// 供應商批號 ↔ 我方批號（lot-traceability-a1.md F5、§10.8）。
    ///
    /// <para><b>有效值</b>：收貨明細記一個供應商批號（桌機輸入）；完整倉儲模式在手機上架時可以逐次另填，記在上架明細。
    /// 一筆收貨明細＋一個我方批號的有效供應商批號＝每筆上架明細的「自己填的 ?? 收貨明細的」；
    /// 沒有上架明細（簡化模式，過帳不建上架明細）就是收貨明細的。</para>
    ///
    /// <para><b>以收貨異動為準</b>：只認已經過帳進庫的收貨（<c>StockMovement</c> 有那一筆），
    /// 草稿、未上架的收貨明細雖然填了供應商批號，貨還沒有進來，沒有東西可追。草稿與作廢的收貨單兩個方法都不看
    /// （作廢以反向異動沖銷，原本那筆正向異動還在）。</para>
    /// </summary>
    public static class SupplierLotLookup
    {
        /// <summary>一筆收貨明細＋一個我方批號的有效供應商批號（純函式）。</summary>
        /// <param name="lineValue">收貨明細的供應商批號。</param>
        /// <param name="detailValues">這個我方批號在這筆明細下的各筆上架明細所填的值（沒填是 null）；沒有上架明細給空集合。</param>
        public static IReadOnlySet<string> Effective(string? lineValue, IReadOnlyCollection<string?> detailValues)
        {
            var set = new HashSet<string>(StringComparer.Ordinal);
            if (detailValues.Count == 0)
            {
                if (Normalize(lineValue) is { } l) set.Add(l);
                return set;
            }
            foreach (var d in detailValues)
                if ((Normalize(d) ?? Normalize(lineValue)) is { } v) set.Add(v);
            return set;
        }

        /// <summary>去頭尾空白，空字串視為沒填。</summary>
        public static string? Normalize(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

        /// <summary>
        /// 「供應商＋供應商批號」對到的我方批（只限 <paramref name="plantId"/> 這一廠）。
        /// 數量：該批在那筆明細下有上架明細時，取有效值相符的上架明細數量（同一個我方批可能混了兩個供應商批）；
        /// 沒有上架明細時取收貨異動的數量。
        /// </summary>
        public static async Task<IReadOnlyList<SupplierLotStart>> ResolveAsync(
            ApplicationDbContext db, string plantId, string supplierCode, string supplierLotNo, CancellationToken ct = default)
        {
            var lot = Normalize(supplierLotNo);
            var supplier = Normalize(supplierCode);
            if (lot is null || supplier is null || string.IsNullOrWhiteSpace(plantId)) return Array.Empty<SupplierLotStart>();

            // 先以部分索引的供應商批號縮小範圍，再比對表頭的廠與供應商
            var lines = await db.GoodsReceiptLines.AsNoTracking()
                .Where(l => l.SupplierLotNo == lot || l.LocationDetails.Any(d => d.SupplierLotNo == lot))
                .Join(db.GoodsReceipts.IgnorePlantFilter().AsNoTracking()
                        .Where(g => g.PlantId == plantId && g.SupplierCode == supplier
                                 && g.Status != DocStatus.Draft && g.Status != DocStatus.Void),
                    l => l.GoodsReceiptId, g => g.GoodsReceiptId,
                    (l, g) => new { l.GoodsReceiptId, l.LineNo, l.ProductCode, l.SupplierLotNo })
                .ToListAsync(ct);
            if (lines.Count == 0) return Array.Empty<SupplierLotStart>();

            var grIds = lines.Select(l => l.GoodsReceiptId).Distinct().ToList();
            var details = await db.GoodsReceiptLocationDetails.AsNoTracking()
                .Where(d => grIds.Contains(d.GoodsReceiptId))
                .Select(d => new { d.GoodsReceiptId, d.LineNo, LotNo = d.LotNo ?? "", d.SupplierLotNo, d.Qty })
                .ToListAsync(ct);
            var moves = await db.StockMovements.IgnorePlantFilter().AsNoTracking()
                .Where(m => m.PlantId == plantId && grIds.Contains(m.DocNo) && m.PartnerCode == supplier && m.Direction > 0)
                .Select(m => new { m.DocNo, m.DocLineNo, m.ProductCode, m.LotNo, m.StockQty })
                .ToListAsync(ct);

            var result = new Dictionary<TraceLotKey, (decimal Qty, SortedSet<string> Docs)>();
            foreach (var line in lines)
            {
                foreach (var g in moves.Where(m => m.DocNo == line.GoodsReceiptId && m.DocLineNo == line.LineNo && m.ProductCode == line.ProductCode)
                                       .GroupBy(m => m.LotNo))
                {
                    var ds = details.Where(d => d.GoodsReceiptId == line.GoodsReceiptId && d.LineNo == line.LineNo && d.LotNo == g.Key).ToList();
                    if (!Effective(line.SupplierLotNo, ds.Select(d => d.SupplierLotNo).ToList()).Contains(lot)) continue;
                    var qty = ds.Count == 0
                        ? g.Sum(m => m.StockQty)
                        : ds.Where(d => (Normalize(d.SupplierLotNo) ?? Normalize(line.SupplierLotNo)) == lot).Sum(d => d.Qty);
                    var key = new TraceLotKey(plantId, line.ProductCode, g.Key);
                    if (!result.TryGetValue(key, out var acc)) acc = (0m, new SortedSet<string>(StringComparer.Ordinal));
                    acc.Docs.Add(line.GoodsReceiptId);
                    result[key] = (acc.Qty + qty, acc.Docs);
                }
            }
            return result
                .OrderBy(kv => kv.Key.ProductCode, StringComparer.Ordinal).ThenBy(kv => kv.Key.LotNo, StringComparer.Ordinal)
                .Select(kv => new SupplierLotStart(kv.Key, kv.Value.Qty, kv.Value.Docs.ToList()))
                .ToList();
        }

        /// <summary>
        /// 顯示用：每個我方批的供應商批號（可能不只一個）。只查收貨來的批；沒有供應商批號的批不在結果裡。
        /// </summary>
        public static async Task<IReadOnlyDictionary<TraceLotKey, IReadOnlyList<string>>> OfLotsAsync(
            ApplicationDbContext db, IReadOnlyCollection<TraceLotKey> lots, CancellationToken ct = default)
        {
            var wanted = lots.Where(k => !string.IsNullOrEmpty(k.LotNo)).ToHashSet();
            if (wanted.Count == 0) return new Dictionary<TraceLotKey, IReadOnlyList<string>>();
            var plants   = wanted.Select(k => k.PlantId).Distinct().ToList();
            var products = wanted.Select(k => k.ProductCode).Distinct().ToList();
            var lotNos   = wanted.Select(k => k.LotNo).Distinct().ToList();

            // 收貨明細：有填供應商批號、或底下有上架明細填了的
            var lines = await db.GoodsReceiptLines.AsNoTracking()
                .Where(l => products.Contains(l.ProductCode)
                         && ((l.SupplierLotNo != null && (lotNos.Contains(l.LotNo!) || l.LocationDetails.Any(d => lotNos.Contains(d.LotNo!))))
                             || l.LocationDetails.Any(d => d.SupplierLotNo != null && lotNos.Contains(d.LotNo!))))
                .Join(db.GoodsReceipts.IgnorePlantFilter().AsNoTracking()
                        .Where(g => plants.Contains(g.PlantId!) && g.Status != DocStatus.Draft && g.Status != DocStatus.Void),
                    l => l.GoodsReceiptId, g => g.GoodsReceiptId,
                    (l, g) => new { g.PlantId, l.GoodsReceiptId, l.LineNo, l.ProductCode, LotNo = l.LotNo ?? "", l.SupplierLotNo })
                .ToListAsync(ct);
            if (lines.Count == 0) return new Dictionary<TraceLotKey, IReadOnlyList<string>>();

            var grIds = lines.Select(l => l.GoodsReceiptId).Distinct().ToList();
            var details = await db.GoodsReceiptLocationDetails.AsNoTracking()
                .Where(d => grIds.Contains(d.GoodsReceiptId))
                .Select(d => new { d.GoodsReceiptId, d.LineNo, LotNo = d.LotNo ?? "", d.SupplierLotNo })
                .ToListAsync(ct);

            var map = new Dictionary<TraceLotKey, SortedSet<string>>();
            void Add(TraceLotKey k, IEnumerable<string> vs)
            {
                if (!wanted.Contains(k)) return;
                if (!map.TryGetValue(k, out var set)) map[k] = set = new SortedSet<string>(StringComparer.Ordinal);
                set.UnionWith(vs);
            }
            foreach (var line in lines)
            {
                var ds = details.Where(d => d.GoodsReceiptId == line.GoodsReceiptId && d.LineNo == line.LineNo).ToList();
                if (ds.Count == 0)
                {
                    Add(new TraceLotKey(line.PlantId!, line.ProductCode, line.LotNo), Effective(line.SupplierLotNo, Array.Empty<string?>()));
                    continue;
                }
                foreach (var byLot in ds.GroupBy(d => d.LotNo))
                    Add(new TraceLotKey(line.PlantId!, line.ProductCode, byLot.Key), Effective(line.SupplierLotNo, byLot.Select(d => d.SupplierLotNo).ToList()));
            }
            return map.Where(kv => kv.Value.Count > 0)
                .ToDictionary(kv => kv.Key, kv => (IReadOnlyList<string>)kv.Value.ToList());
        }
    }
}
