using Moq;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services.LotTrace;
using SmartFactory.MES.Modules.PUR.Models;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.INV.LotTrace
{
    /// <summary>
    /// 供應商批號 ↔ 我方批號（lot-traceability-a1.md F5、§10.8，第 8 步）。
    ///
    /// <para>有效值規則：上架明細自己填的 ?? 收貨明細的；沒有上架明細（簡化模式）就是收貨明細的。
    /// 只認已有收貨異動的（草稿、作廢不算）；只限查詢的那一廠、那一個供應商。</para>
    /// </summary>
    public class SupplierLotLookupTests : TestBase
    {
        private const string P1 = "P1", P2 = "P2";
        private int _detailId;

        // ── 純函式 ─────────────────────────────────────────────────

        [Fact]
        public void 有效值_沒有上架明細_用收貨明細的()
        {
            Assert.Equal(new[] { "SL-1" }, SupplierLotLookup.Effective(" SL-1 ", Array.Empty<string?>()));
            Assert.Empty(SupplierLotLookup.Effective("  ", Array.Empty<string?>()));
            Assert.Empty(SupplierLotLookup.Effective(null, Array.Empty<string?>()));
        }

        [Fact]
        public void 有效值_上架明細自己填的優先_沒填的退回收貨明細的()
        {
            var v = SupplierLotLookup.Effective("SL-1", new[] { "SL-2", null, " " });
            Assert.Equal(new[] { "SL-1", "SL-2" }, v.OrderBy(x => x, StringComparer.Ordinal));
            // 每筆上架明細都填了：收貨明細的值就不算（那一批實際上沒有 SL-1 的貨）
            Assert.Equal(new[] { "SL-2" }, SupplierLotLookup.Effective("SL-1", new[] { "SL-2", "SL-2" }));
        }

        // ── 資料 ───────────────────────────────────────────────────

        private void Receipt(string grId, string supplier, string? lineSupplierLot, params (string Lot, decimal Qty, string? SupLot)[] putAways)
            => ReceiptEx(grId, supplier, lineSupplierLot, P1, DocStatus.Posted, "RM", "L-LINE", putAways);

        /// <summary>造一張收貨單（一行）。有 putAways 時建上架明細＋各自的收貨異動；沒有時用收貨明細的批號建一筆異動（簡化模式）。</summary>
        private void ReceiptEx(string grId, string supplier, string? lineSupplierLot, string plant, DocStatus status, string product,
            string lineLot, params (string Lot, decimal Qty, string? SupLot)[] putAways)
        {
            _context.GoodsReceipts.Add(new GoodsReceipt
            {
                GoodsReceiptId = grId, PlantId = plant, SupplierCode = supplier, CreatedBy = "u", Status = status,
                ReceiptDate = new DateOnly(2026, 12, 21),
            });
            _context.GoodsReceiptLines.Add(new GoodsReceiptLine
            {
                GoodsReceiptId = grId, LineNo = 1, ProductCode = product, LotNo = lineLot, SupplierLotNo = lineSupplierLot,
                ReceiptQty = 100m, StockQty = 100m,
            });
            if (status == DocStatus.Draft) return;   // 草稿沒有異動
            if (putAways.Length == 0)
            {
                Move(grId, plant, supplier, product, lineLot, 100m);
                return;
            }
            foreach (var (lot, qty, supLot) in putAways)
            {
                _context.GoodsReceiptLocationDetails.Add(new GoodsReceiptLocationDetail
                {
                    Id = ++_detailId, GoodsReceiptId = grId, LineNo = 1, LocationCode = "LOC", LotNo = lot, Qty = qty, SupplierLotNo = supLot,
                });
                Move(grId, plant, supplier, product, lot, qty);
            }
        }

        private void Move(string doc, string plant, string supplier, string product, string lot, decimal qty)
            => _context.StockMovements.Add(new StockMovement
            {
                DocNo = doc, DocLineNo = 1, TypeCode = "PI", TypeCategory = "Purchase", Direction = 1,
                PlantId = plant, ProductCode = product, LotNo = lot, LocationCode = "LOC",
                StockQty = qty, Qty = qty, StockUomCode = "PCS", UomCode = "PCS", UnitCost = 1m, TotalCost = qty,
                MovementDate = new DateOnly(2026, 12, 21), PartnerCode = supplier, CreatedAt = DateTime.UtcNow,
            });

        private Task<IReadOnlyList<SupplierLotStart>> Resolve(string supLot, string supplier = "S1", string plant = P1)
            => SupplierLotLookup.ResolveAsync(_context, plant, supplier, supLot);

        // ── 換算 ───────────────────────────────────────────────────

        [Fact]
        public async Task 簡化模式_沒有上架明細_用收貨明細的批號與數量()
        {
            Receipt("GR-1", "S1", "SL-9");
            await _context.SaveChangesAsync();

            var s = Assert.Single(await Resolve(" SL-9 "));
            Assert.Equal((new TraceLotKey(P1, "RM", "L-LINE"), 100m), (s.Lot, s.Qty));
            Assert.Equal(new[] { "GR-1" }, s.DocNos);
        }

        [Fact]
        public async Task 完整模式_一筆明細分兩次上架_兩個供應商批號_各自只對到自己那份()
        {
            Receipt("GR-1", "S1", "SL-9", ("A1", 60m, null), ("A2", 40m, "SL-10"));
            await _context.SaveChangesAsync();

            var sl9 = Assert.Single(await Resolve("SL-9"));                 // 沒填的那次退回收貨明細的 SL-9
            Assert.Equal((new TraceLotKey(P1, "RM", "A1"), 60m), (sl9.Lot, sl9.Qty));
            var sl10 = Assert.Single(await Resolve("SL-10"));               // 只填在上架明細上也查得到
            Assert.Equal((new TraceLotKey(P1, "RM", "A2"), 40m), (sl10.Lot, sl10.Qty));
        }

        [Fact]
        public async Task 同一個我方批混了兩個供應商批號_數量只算相符的那幾次上架()
        {
            Receipt("GR-1", "S1", null, ("A1", 30m, "SL-9"), ("A1", 20m, "SL-10"));
            await _context.SaveChangesAsync();

            var s = Assert.Single(await Resolve("SL-9"));
            Assert.Equal(30m, s.Qty);
        }

        [Fact]
        public async Task 同一個供應商批號收了好幾次_合併成多個起點_同批跨單據加總()
        {
            Receipt("GR-1", "S1", "SL-9", ("A1", 50m, null));
            Receipt("GR-2", "S1", "SL-9", ("A1", 10m, null), ("B7", 25m, null));
            await _context.SaveChangesAsync();

            var r = await Resolve("SL-9");
            Assert.Equal(new[] { "A1", "B7" }, r.Select(x => x.Lot.LotNo));
            Assert.Equal(60m, r[0].Qty);
            Assert.Equal(new[] { "GR-1", "GR-2" }, r[0].DocNos);
        }

        [Fact]
        public async Task 只限指定的廠與供應商_草稿與作廢不算()
        {
            ReceiptEx("GR-P2", "S1", "SL-9", P2, DocStatus.Posted, "RM", "X1");      // 別廠
            Receipt("GR-S2", "S2", "SL-9");                                         // 別的供應商（同一個批號字串）
            ReceiptEx("GR-D", "S1", "SL-9", P1, DocStatus.Draft, "RM", "X2");        // 草稿：貨還沒進來
            ReceiptEx("GR-V", "S1", "SL-9", P1, DocStatus.Void, "RM", "X3");         // 作廢：正向異動還在，但不算
            await _context.SaveChangesAsync();

            Assert.Empty(await Resolve("SL-9"));
            Assert.Single(await Resolve("SL-9", supplier: "S2"));
            Assert.Single(await Resolve("SL-9", plant: P2));
        }

        [Theory]
        [InlineData("S1", " ")]
        [InlineData(" ", "SL-9")]
        public async Task 條件空白_回空(string supplier, string lot)
        {
            Receipt("GR-1", "S1", "SL-9");
            await _context.SaveChangesAsync();
            Assert.Empty(await SupplierLotLookup.ResolveAsync(_context, P1, supplier, lot));
        }

        [Fact]
        public async Task 大小寫不同_視為不同批號()
        {
            Receipt("GR-1", "S1", "SL-9");
            await _context.SaveChangesAsync();
            Assert.Empty(await Resolve("sl-9"));
        }

        // ── 顯示 ───────────────────────────────────────────────────

        [Fact]
        public async Task 顯示_每個我方批列出它的供應商批號_沒有的不列()
        {
            Receipt("GR-1", "S1", "SL-9", ("A1", 60m, null), ("A2", 40m, "SL-10"), ("A3", 7m, "SL-13"));   // A3 沒被要求
            Receipt("GR-2", "S1", "SL-11", ("A1", 5m, null));
            Receipt("GR-3", "S1", null);                                          // 沒填供應商批號
            Receipt("GR-4", "S1", "SL-12");                                       // 簡化模式
            ReceiptEx("GR-D", "S1", "SL-99", P1, DocStatus.Draft, "RM", "A1");      // 草稿不算
            await _context.SaveChangesAsync();

            var map = await SupplierLotLookup.OfLotsAsync(_context, new[]
            {
                new TraceLotKey(P1, "RM", "A1"), new TraceLotKey(P1, "RM", "A2"), new TraceLotKey(P1, "RM", "L-LINE"),
                new TraceLotKey(P2, "RM", "A1"), new TraceLotKey(P1, "RM", ""),
            });

            Assert.Equal(new[] { "SL-11", "SL-9" }, map[new TraceLotKey(P1, "RM", "A1")]);
            Assert.Equal(new[] { "SL-10" }, map[new TraceLotKey(P1, "RM", "A2")]);
            Assert.Equal(new[] { "SL-12" }, map[new TraceLotKey(P1, "RM", "L-LINE")]);   // GR-3 同批號沒填，不影響
            Assert.False(map.ContainsKey(new TraceLotKey(P2, "RM", "A1")));               // 別廠同批號不會串過去
            Assert.Equal(3, map.Count);                                                   // 同一筆明細的 A3 沒被要求，不夾帶
        }

        // ── 服務層：廠權限（D7）──────────────────────────────────────────

        [Fact]
        public async Task 服務_起點廠不在有權限的廠_回null_不洩漏收貨單號與數量()
        {
            ReceiptEx("GR-P2", "S1", "SL-X", P2, DocStatus.Posted, "RM", "B1");
            ReceiptEx("GR-P1", "S1", "SL-X", P1, DocStatus.Posted, "RM", "A1");
            await _context.SaveChangesAsync();

            var user = new Mock<IUserContext>();
            user.SetupGet(u => u.UserId).Returns("U1");
            var plants = new Mock<IPlantSwitchService>();
            plants.Setup(p => p.GetSwitchablePlantsAsync("U1"))
                  .ReturnsAsync(new SwitchablePlants(new[] { new Plant { Id = P1, Name = "P1" } }, RoleIsRestricted: true));
            var svc = new LotTraceService(_context, user.Object, plants.Object, Mock.Of<ISystemParamService>());

            // 只能看 P1：查 P2 不給任何結果（若放行，根節點連出的邊會帶出 P2 的收貨單號與數量）
            Assert.Null(await svc.TraceSupplierLotAsync(P2, "S1", "SL-X"));
            var g = await svc.TraceSupplierLotAsync(P1, " S1 ", " SL-X ");
            Assert.NotNull(g);
            var edge = Assert.Single(g.Value.EdgesFrom(g.Value.RootId));
            Assert.Equal((TraceNodeIds.Lot(new TraceLotKey(P1, "RM", "A1")), 100m), (edge.ToId, edge.Qty));
            Assert.Equal(new[] { "GR-P1" }, edge.DocNos);
        }
    }
}
