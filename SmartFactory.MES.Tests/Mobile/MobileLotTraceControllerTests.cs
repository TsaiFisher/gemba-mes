using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Moq;
using SmartFactory.MES.Api.Mobile;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services.LotTrace;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.Mobile
{
    /// <summary>
    /// 手機追溯摘要 API（lot-traceability-a1.md F4 第二步、§10.9，第 9 步）：兩道權限、箱號／批號換起點、
    /// 同批號多品號讓使用者選、反向只走兩層、正向照預設深度算召回。追溯與召回本身由各自的服務測試釘住。
    /// </summary>
    public class MobileLotTraceControllerTests : TestBase
    {
        private const string P1 = "P1", P2 = "P2";
        private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

        private readonly Mock<IUserContext> _user = new();
        private readonly Mock<IMobilePermissionService> _mobilePerm = new();
        private readonly Mock<IPermissionService> _perm = new();
        private readonly Mock<ILotTraceService> _trace = new();
        private readonly Mock<ILotTraceReportService> _report = new();
        private readonly List<(TraceLotKey Start, TraceDirection Direction, int? Depth)> _traced = new();

        public MobileLotTraceControllerTests()
        {
            _user.SetupGet(u => u.UserId).Returns("U1");
            _user.SetupGet(u => u.PlantId).Returns(P1);
            _user.SetupGet(u => u.ActiveRoleId).Returns("WH");
            _mobilePerm.Setup(m => m.CanExecuteAsync("WH", "Inv", "LotTrace")).ReturnsAsync(true);
            _perm.Setup(p => p.CanRead("LotTrace")).ReturnsAsync(true);
            _trace.Setup(t => t.TraceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TraceDirection>(),
                    It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync((string pl, string pr, string lo, TraceDirection d, int? depth, CancellationToken _) =>
                  {
                      _traced.Add((new TraceLotKey(pl, pr, lo), d, depth));
                      return Graph(new(pl, pr, lo), d);
                  });
            _report.Setup(r => r.ResolveContainerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((TraceLotKey?)null);
            _report.Setup(r => r.BuildRecallAsync(It.IsAny<TraceGraph>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new RecallScope(
                       [new RecallShippedRow(P1, "C1", "GS-1", false, "SO-1", null, "FG", "F1", 5m)],
                       [new RecallInStockRow(P1, "FG01", "A1", "FG", "F1", [], 3m)], [], [], []));
            _report.Setup(r => r.SupplierLotsAsync(It.IsAny<TraceGraph>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new Dictionary<TraceLotKey, IReadOnlyList<string>> { [new(P1, "RM", "V1")] = ["SL-9"] });

            _context.Products.AddRange(
                new Product { ProductCode = "FG", ProductName = "控制箱", StockUom = "PCS" },
                new Product { ProductCode = "RM", ProductName = "鋼板", StockUom = "KG" },
                new Product { ProductCode = "SFG", ProductName = "支架", StockUom = "PCS" });
            _context.Companies.Add(new Company { CompanyCode = "S1", CompanyName = "大成鋼鐵" });
            Move(P1, "FG", "F1"); Move(P1, "FG", "F1");
            Move(P1, "RM", "V1");
            Move(P1, "RM", "DUP"); Move(P1, "SFG", "DUP");    // 同一個批號兩個品號
            Move(P2, "FG", "P2ONLY");                            // 別廠的批
            _context.SaveChanges();
        }

        private int _seq;
        private void Move(string plant, string product, string lot) => _context.StockMovements.Add(new StockMovement
        {
            DocNo = $"D-{++_seq}", DocLineNo = 1, TypeCode = "PI", TypeCategory = "Purchase", Direction = 1,
            PlantId = plant, ProductCode = product, LotNo = lot, LocationCode = "LOC",
            StockQty = 1m, Qty = 1m, StockUomCode = "PCS", UomCode = "PCS", UnitCost = 1m, TotalCost = 1m,
            MovementDate = new DateOnly(2026, 12, 21), CreatedAt = DateTime.UtcNow,
        });

        /// <summary>反向圖：起點 ← 供應商 S1（RM 批）或 ← 工單 WO-1 ← RM 批 V1（FG 批）。正向圖只有起點。</summary>
        private static TraceGraph Graph(TraceLotKey k, TraceDirection d)
        {
            var root = new TraceNode(TraceNodeIds.Lot(k), TraceNodeKind.Lot, 0, k.PlantId, k.ProductCode, k.LotNo, null, null,
                TraceNodeFlags.None, 0m, [], []);
            if (d == TraceDirection.Forward)
                return new TraceGraph(root.Id, d, DateTime.MinValue, 30, false, [root], []);
            if (k.ProductCode == "RM")
            {
                var s = new TraceNode(TraceNodeIds.Supplier("S1"), TraceNodeKind.Supplier, 1, null, null, null, null, "S1", TraceNodeFlags.None, 0m, [], []);
                return new TraceGraph(root.Id, d, DateTime.MinValue, 2, false, [root, s],
                    [new TraceEdge(s.Id, root.Id, TraceEdgeKind.PartnerInflow, 500m, ["GR-1"])]);
            }
            var wo = new TraceNode(TraceNodeIds.WorkOrder(new(k.PlantId, "WO-1")), TraceNodeKind.WorkOrder, 1, k.PlantId, k.ProductCode, null, "WO-1", null, TraceNodeFlags.None, 0m, [], []);
            var rm = new TraceNode(TraceNodeIds.Lot(new(k.PlantId, "RM", "V1")), TraceNodeKind.Lot, 2, k.PlantId, "RM", "V1", null, null, TraceNodeFlags.Truncated, 0m, [], []);
            return new TraceGraph(root.Id, d, DateTime.MinValue, 2, true, [root, wo, rm],
                [new TraceEdge(wo.Id, root.Id, TraceEdgeKind.WorkOrderOutput, 60m, ["WO-1"]),
                 new TraceEdge(rm.Id, wo.Id, TraceEdgeKind.WorkOrderInput, 120m, ["MS-1"])]);
        }

        private MobileLotTraceController Build() => new(_context, _user.Object, _mobilePerm.Object, _perm.Object, _trace.Object, _report.Object);

        private static JsonElement Data(IActionResult r)
        {
            var ok = Assert.IsType<OkObjectResult>(r);
            return JsonDocument.Parse(JsonSerializer.Serialize(ok.Value, Web)).RootElement.GetProperty("data");
        }

        private static int Status(IActionResult r) => Assert.IsAssignableFrom<ObjectResult>(r).StatusCode ?? 200;

        // ── 權限 ───────────────────────────────────────────────────

        [Fact]
        public async Task 沒有手機作業權限_403_不追溯()
        {
            _mobilePerm.Setup(m => m.CanExecuteAsync("WH", "Inv", "LotTrace")).ReturnsAsync(false);
            Assert.Equal(403, Status(await Build().Get("F1", null, default)));
            _trace.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task 有手機作業權限但沒有桌機批號追溯的讀取權_403_不追溯()
        {
            // 結果列出供應商、客戶與單號；桌機刻意不給的角色（OP），手機不能變成後門
            _perm.Setup(p => p.CanRead("LotTrace")).ReturnsAsync(false);
            Assert.Equal(403, Status(await Build().Get("F1", null, default)));
            _trace.VerifyNoOtherCalls();
            _report.Verify(r => r.ResolveContainerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task 沒有角色_403()
        {
            _user.SetupGet(u => u.ActiveRoleId).Returns((string?)null);
            Assert.Equal(403, Status(await Build().Get("F1", null, default)));
        }

        // ── 起點 ───────────────────────────────────────────────────

        [Theory]
        [InlineData(null)]
        [InlineData("   ")]
        public async Task 沒有輸入_400(string? code)
        {
            Assert.Equal(400, Status(await Build().Get(code, null, default)));
            _trace.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task 批號在目前廠只有一個品號_反向走兩層_正向用預設深度()
        {
            var d = Data(await Build().Get(" F1 ", null, default));

            Assert.Equal(new[] { (new TraceLotKey(P1, "FG", "F1"), TraceDirection.Backward, (int?)LotTraceMobileSummaryBuilder.BackwardDepth),
                                 (new TraceLotKey(P1, "FG", "F1"), TraceDirection.Forward, (int?)null) }, _traced);
            var start = d.GetProperty("start");
            Assert.Equal(("FG", "控制箱", "F1", "PCS"), (start.GetProperty("productCode").GetString(), start.GetProperty("productName").GetString(),
                start.GetProperty("lotNo").GetString(), start.GetProperty("uom").GetString()));
            Assert.Equal(JsonValueKind.Null, start.GetProperty("containerId").ValueKind);

            var src = Assert.Single(d.GetProperty("sources").EnumerateArray());
            Assert.Equal(("WorkOrder", "WorkOrderOutput", "WO-1", 60m), (src.GetProperty("kind").GetString(), src.GetProperty("relation").GetString(),
                src.GetProperty("workOrderId").GetString(), src.GetProperty("qty").GetDecimal()));
            var input = Assert.Single(src.GetProperty("inputs").EnumerateArray());
            Assert.Equal(("RM", "鋼板", "V1", 120m, "KG"), (input.GetProperty("productCode").GetString(), input.GetProperty("productName").GetString(),
                input.GetProperty("lotNo").GetString(), input.GetProperty("qty").GetDecimal(), input.GetProperty("uom").GetString()));

            var rc = d.GetProperty("recall");
            Assert.Equal((1, 1, 1), (rc.GetProperty("customers").GetInt32(), rc.GetProperty("shipmentDocs").GetInt32(), rc.GetProperty("inStockLocations").GetInt32()));
            Assert.Equal("/LotTrace?plantId=P1&productCode=FG&lotNo=F1&direction=Forward&searched=true", d.GetProperty("desktopForwardUrl").GetString());
            Assert.Equal("/LotTrace?plantId=P1&productCode=FG&lotNo=F1&direction=Backward&searched=true", d.GetProperty("desktopBackwardUrl").GetString());
        }

        [Fact]
        public async Task 供應商來源帶名稱_起點帶供應商批號()
        {
            var d = Data(await Build().Get("V1", null, default));
            var src = Assert.Single(d.GetProperty("sources").EnumerateArray());
            Assert.Equal(("Supplier", "S1", "大成鋼鐵", 500m), (src.GetProperty("kind").GetString(), src.GetProperty("partnerCode").GetString(),
                src.GetProperty("partnerName").GetString(), src.GetProperty("qty").GetDecimal()));
            Assert.Equal(new[] { "GR-1" }, src.GetProperty("docNos").EnumerateArray().Select(x => x.GetString()));
            Assert.Equal(new[] { "SL-9" }, d.GetProperty("start").GetProperty("supplierLots").EnumerateArray().Select(x => x.GetString()));
        }

        [Fact]
        public async Task 同一個批號有兩個品號_沒指定品號_列出讓使用者選_不追溯()
        {
            var d = Data(await Build().Get("DUP", null, default));
            Assert.Equal(new[] { ("RM", "鋼板"), ("SFG", "支架") },
                d.GetProperty("candidates").EnumerateArray().Select(c => (c.GetProperty("productCode").GetString(), c.GetProperty("productName").GetString())));
            Assert.False(d.GetProperty("more").GetBoolean());
            _trace.VerifyNoOtherCalls();
        }

        [Theory]
        [InlineData(MobileLotTraceController.MaxCandidates, false)]      // 剛好上限：全列，不提示還有
        [InlineData(MobileLotTraceController.MaxCandidates + 1, true)]   // 超過：只列上限，提示到桌機查
        public async Task 候選品號超過上限_只列上限並標示還有更多(int count, bool more)
        {
            for (var i = 0; i < count; i++) Move(P1, $"X{i:D2}", "MANY");
            _context.SaveChanges();

            var d = Data(await Build().Get("MANY", null, default));
            Assert.Equal(MobileLotTraceController.MaxCandidates, d.GetProperty("candidates").GetArrayLength());
            Assert.Equal(more, d.GetProperty("more").GetBoolean());
            _trace.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task 同一個批號有兩個品號_指定品號後追溯那一個()
        {
            var d = Data(await Build().Get("DUP", "SFG", default));
            Assert.Equal("SFG", d.GetProperty("start").GetProperty("productCode").GetString());
            Assert.All(_traced, t => Assert.Equal(new TraceLotKey(P1, "SFG", "DUP"), t.Start));
        }

        [Fact]
        public async Task 批號只在別廠_404()
        {
            Assert.Equal(404, Status(await Build().Get("P2ONLY", null, default)));
            Assert.Equal(404, Status(await Build().Get("NO-SUCH", null, default)));
            _trace.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task 箱號優先_換成箱子的批_回傳箱號()
        {
            _report.Setup(r => r.ResolveContainerAsync("bx-00017", It.IsAny<CancellationToken>())).ReturnsAsync(new TraceLotKey(P2, "FG", "P2ONLY"));
            var d = Data(await Build().Get("bx-00017", null, default));
            var start = d.GetProperty("start");
            Assert.Equal(("P2", "FG", "P2ONLY", "BX-00017"), (start.GetProperty("plantId").GetString(), start.GetProperty("productCode").GetString(),
                start.GetProperty("lotNo").GetString(), start.GetProperty("containerId").GetString()));
            Assert.All(_traced, t => Assert.Equal(new TraceLotKey(P2, "FG", "P2ONLY"), t.Start));
        }

        [Fact]
        public async Task 沒有目前廠_404()
        {
            _user.SetupGet(u => u.PlantId).Returns((string?)null);
            Assert.Equal(404, Status(await Build().Get("F1", null, default)));
        }

        [Fact]
        public async Task 桌機連結的參數有跳脫()
        {
            Move(P1, "FG", "A&B=1"); _context.SaveChanges();
            var d = Data(await Build().Get("A&B=1", null, default));
            Assert.Contains("lotNo=A%26B%3D1&", d.GetProperty("desktopForwardUrl").GetString());
        }

        /// <summary>
        /// 這支控制器歸在 <c>StalePlantContextFilter.MobileOtherControllers</c>（不檢查廠別快照），前提是它不寫入。
        /// 日後加了寫入動作，要改歸廠別名單，這裡會先紅。
        /// </summary>
        [Fact]
        public void 只有唯讀動作_才能留在不檢查廠別快照的名單()
        {
            Assert.Contains("MobileLotTrace", SmartFactory.MES.Filters.StalePlantContextFilter.MobileOtherControllers);
            var verbs = typeof(MobileLotTraceController).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
                .SelectMany(m => m.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute), true)
                    .Cast<Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute>())
                .SelectMany(a => a.HttpMethods).Distinct().ToList();
            Assert.Equal(new[] { "GET" }, verbs);
        }
    }
}
