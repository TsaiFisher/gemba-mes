using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.INV.Controllers;
using SmartFactory.MES.Modules.INV.Services.LotTrace;
using SmartFactory.MES.Modules.INV.ViewModels;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.INV.LotTrace
{
    /// <summary>
    /// 批號追溯畫面（lot-traceability-a1.md F1–F4，第 6 步）：權限閘門、查詢條件、箱號換算、
    /// 「只有正向才算召回範圍」、匯出內容。追溯與召回本身由各自的服務測試釘住，這裡只管接線。
    /// </summary>
    public class LotTraceControllerTests : TestBase
    {
        private const string P1 = "P1";
        private readonly Mock<IPermissionService> _perm = new();
        private readonly Mock<IUserContext> _user = new();
        private readonly Mock<ILotTraceService> _trace = new();
        private readonly Mock<ILotTraceReportService> _report = new();
        private readonly Mock<IPlantSwitchService> _plants = new();
        private readonly Mock<IExportService> _export;
        private ExportRequest? _exported;

        public LotTraceControllerTests()
        {
            _perm.Setup(p => p.CanRead(It.IsAny<string>())).ReturnsAsync(true);
            _perm.Setup(p => p.CanPrint(It.IsAny<string>())).ReturnsAsync(true);
            _user.SetupGet(u => u.UserId).Returns("U1");
            _user.SetupGet(u => u.PlantId).Returns(P1);
            _plants.Setup(p => p.GetSwitchablePlantsAsync("U1"))
                   .ReturnsAsync(new SwitchablePlants(new[] { new Plant { Id = P1, Name = "Plant 1" } }, true));
            _trace.Setup(t => t.TraceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TraceDirection>(),
                    It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync((string pl, string pr, string lo, TraceDirection d, int? _, CancellationToken _) => Graph(new(pl, pr, lo), d));
            _report.Setup(r => r.BuildRecallAsync(It.IsAny<TraceGraph>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new RecallScope(
                       [new RecallShippedRow(P1, "C1", "GS-1", false, "SO-1", new DateOnly(2026, 12, 20), "FG", "F1", 5m)],
                       [], [], [], []));
            _export = GetMockExportService();
            _export.Setup(x => x.ToExcel(It.IsAny<ExportRequest>())).Callback<ExportRequest>(r => _exported = r).Returns([]);
        }

        private static TraceGraph Graph(TraceLotKey k, TraceDirection d)
        {
            var root = new TraceNode(TraceNodeIds.Lot(k), TraceNodeKind.Lot, 0, k.PlantId, k.ProductCode, k.LotNo, null, null,
                TraceNodeFlags.None, 0m, [], []);
            return new TraceGraph(root.Id, d, new DateTime(2026, 12, 18, 7, 0, 0, DateTimeKind.Utc), 20, false, [root], []);
        }

        private LotTraceController Build()
        {
            var c = new LotTraceController(_trace.Object, _report.Object, _plants.Object, _export.Object);
            c.ControllerContext = GetControllerContextWithServices(userName: "alice", userId: "U1", permService: _perm.Object,
                userContext: _user.Object, configureServices: s => s.AddSingleton(GetMockLocalizerFactory().Object));
            return c;
        }

        // ── 權限 ───────────────────────────────────────────────────

        [Fact]
        public async Task 沒有讀取權限_Forbid()
        {
            _perm.Setup(p => p.CanRead("LotTrace")).ReturnsAsync(false);
            Assert.IsType<ForbidResult>(await Build().Index(P1, "FG", "F1", searched: true));
            _trace.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task 沒有列印權限_匯出與列印都Forbid()
        {
            _perm.Setup(p => p.CanPrint("LotTrace")).ReturnsAsync(false);
            Assert.IsType<ForbidResult>(await Build().Export(P1, "FG", "F1"));
            Assert.IsType<ForbidResult>(await Build().Print(P1, "FG", "F1"));
            _trace.VerifyNoOtherCalls();
        }

        // ── 查詢條件 ───────────────────────────────────────────────

        [Fact]
        public async Task 尚未查詢_不追溯()
        {
            var v = Assert.IsType<ViewResult>(await Build().Index());
            Assert.Null(v.Model);
            Assert.Equal(P1, v.ViewData["PlantId"]);     // 廠別預設目前廠
            _trace.VerifyNoOtherCalls();
        }

        /// <summary>批號必填：空字串是「未管控批號」，從它出發會把同品號所有異動都連進來（D6）。</summary>
        [Theory]
        [InlineData("FG", null)]
        [InlineData("FG", "  ")]
        [InlineData(null, "F1")]
        public async Task 缺品號或批號_提示條件不足_不追溯(string? product, string? lot)
        {
            var v = Assert.IsType<ViewResult>(await Build().Index(P1, product, lot, searched: true));
            Assert.Null(v.Model);
            Assert.Equal("Err_Criteria", v.ViewData["ErrorKey"]);
            _trace.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task 未指定廠別_用目前廠()
        {
            await Build().Index(null, " FG ", " F1 ", searched: true);
            _trace.Verify(t => t.TraceAsync(P1, "FG", "F1", TraceDirection.Backward, null, It.IsAny<CancellationToken>()), Times.Once);
        }

        // ── 箱號 ───────────────────────────────────────────────────

        [Fact]
        public async Task 輸入箱號_換成批號追溯_並回填查詢列()
        {
            _report.Setup(r => r.ResolveContainerAsync("BOX1", It.IsAny<CancellationToken>())).ReturnsAsync(new TraceLotKey(P1, "FG", "F7"));

            var v = Assert.IsType<ViewResult>(await Build().Index(containerId: " box1 ", searched: true));

            _trace.Verify(t => t.TraceAsync(P1, "FG", "F7", TraceDirection.Backward, null, It.IsAny<CancellationToken>()), Times.Once);
            var vm = Assert.IsType<LotTraceVm>(v.Model);
            Assert.Equal("BOX1", vm.ContainerId);
            Assert.Equal(("FG", "F7"), ((string)v.ViewData["ProductCode"]!, (string)v.ViewData["LotNo"]!));
        }

        [Fact]
        public async Task 箱號查不到_提示且不追溯()
        {
            _report.Setup(r => r.ResolveContainerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync((TraceLotKey?)null);
            var v = Assert.IsType<ViewResult>(await Build().Index(P1, "FG", "F1", containerId: "NOPE", searched: true));
            Assert.Null(v.Model);
            Assert.Equal("Err_ContainerNotFound", v.ViewData["ErrorKey"]);
            _trace.VerifyNoOtherCalls();
        }

        // ── 方向 ───────────────────────────────────────────────────

        [Fact]
        public async Task 反向_不算召回範圍()
        {
            var v = Assert.IsType<ViewResult>(await Build().Index(P1, "FG", "F1", direction: TraceDirection.Backward, searched: true));
            var vm = Assert.IsType<LotTraceVm>(v.Model);
            Assert.Empty(vm.Recall.Shipped);
            _report.Verify(r => r.BuildRecallAsync(It.IsAny<TraceGraph>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task 正向_算召回範圍_表頭帶查詢人與追溯起始時間()
        {
            var v = Assert.IsType<ViewResult>(await Build().Index(P1, "RM", "V1", direction: TraceDirection.Forward, searched: true));
            var vm = Assert.IsType<LotTraceVm>(v.Model);
            Assert.Single(vm.Recall.Shipped);
            Assert.Equal("alice", vm.QueriedBy);
            Assert.Equal(new DateTime(2026, 12, 18, 7, 0, 0), vm.TraceStartLocal);
            Assert.Single(vm.Tree);
        }

        [Fact]
        public async Task 不合法的方向_提示條件不足()
        {
            var v = Assert.IsType<ViewResult>(await Build().Index(P1, "FG", "F1", direction: (TraceDirection)9, searched: true));
            Assert.Equal("Err_Criteria", v.ViewData["ErrorKey"]);
            _trace.VerifyNoOtherCalls();
        }

        // ── 匯出 ───────────────────────────────────────────────────

        [Fact]
        public async Task 匯出_正向含表頭_追溯樹_召回範圍()
        {
            Assert.IsType<FileContentResult>(await Build().Export(P1, "RM", "V1", direction: TraceDirection.Forward));
            var sections = _exported!.Rows.Select(r => (string)r[0]!).Distinct().ToList();
            Assert.Equal(new[] { "Sec_Header", "Sec_Tree", "Sec_Shipped" }, sections);
            var shipped = _exported.Rows.Single(r => (string)r[0]! == "Sec_Shipped");
            Assert.Equal(("GS-1", "SO-1", 5m), ((string)shipped[10]!, (string)shipped[11]!, (decimal)shipped[13]!));
            Assert.All(_exported.Rows, r => Assert.Equal(15, r.Length));   // 與 Ex_Headers 的 15 欄一致（見下一支）
        }

        [Fact]
        public async Task 匯出_反向沒有召回範圍()
        {
            await Build().Export(P1, "FG", "F1", direction: TraceDirection.Backward);
            Assert.DoesNotContain(_exported!.Rows, r => (string)r[0]! == "Sec_Shipped");
        }

        [Fact]
        public async Task 匯出_條件不足_BadRequest()
        {
            Assert.IsType<BadRequestResult>(await Build().Export(P1, "FG", ""));
        }

        // ── 供應商＋供應商批號（F5，第 8 步）────────────────────────

        private static readonly TraceLotKey R1 = new(P1, "RM", "R1"), R2 = new(P1, "RM", "R2");

        /// <summary>供應商根節點底下兩個我方批（同一個供應商批號收了兩次）。</summary>
        private static TraceGraph SupplierGraph()
        {
            var root = new TraceNode(TraceNodeIds.Supplier("S1"), TraceNodeKind.Supplier, 0, null, null, null, null, "S1",
                TraceNodeFlags.None, 0m, [], []);
            TraceNode Lot(TraceLotKey k) => new(TraceNodeIds.Lot(k), TraceNodeKind.Lot, 1, k.PlantId, k.ProductCode, k.LotNo, null, null,
                TraceNodeFlags.None, 0m, [], []);
            return new TraceGraph(root.Id, TraceDirection.Forward, DateTime.MinValue, 30, false, [root, Lot(R1), Lot(R2)],
                [new(root.Id, TraceNodeIds.Lot(R1), TraceEdgeKind.PartnerInflow, 60m, ["GR-1"]),
                 new(root.Id, TraceNodeIds.Lot(R2), TraceEdgeKind.PartnerInflow, 40m, ["GR-2"])]);
        }

        private void SetupSupplierLot()
        {
            _trace.Setup(t => t.TraceSupplierLotAsync(P1, "S1", "SL-9", It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(SupplierGraph());
            _report.Setup(r => r.SupplierLotsAsync(It.IsAny<TraceGraph>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new Dictionary<TraceLotKey, IReadOnlyList<string>> { [R1] = ["SL-9"], [R2] = ["SL-9", "SL-10"] });
        }

        [Fact]
        public async Task 供應商批號_固定正向_合併成一棵樹_算召回_回填查詢列()
        {
            SetupSupplierLot();

            // 方向給反向也一樣走正向：供應商批號只有「去了哪裡」這個問題
            var v = Assert.IsType<ViewResult>(await Build().Index(direction: TraceDirection.Backward,
                supplierCode: " S1 ", supplierLotNo: " SL-9 ", searched: true));

            var vm = Assert.IsType<LotTraceVm>(v.Model);
            Assert.True(vm.IsSupplierLotQuery);
            Assert.Equal(("S1", "SL-9", TraceDirection.Forward), (vm.SupplierCode, vm.SupplierLotNo, vm.Direction));
            Assert.Equal(2, vm.StartLotCount);
            Assert.Equal(new TraceLotKey(P1, "", ""), vm.Start);
            Assert.Single(vm.Recall.Shipped);
            Assert.Equal(TraceDirection.Forward, v.ViewData["Direction"]);
            Assert.Equal(("S1", "SL-9"), ((string)v.ViewData["SupplierCode"]!, (string)v.ViewData["SupplierLotNo"]!));
            Assert.Equal("SL-9、SL-10", vm.SupplierLotsOf(vm.Graph.Node(TraceNodeIds.Lot(R2))));
            Assert.Equal("", vm.SupplierLotsOf(vm.Graph.Node(vm.Graph.RootId)));   // 供應商節點本身不是批
            _trace.Verify(t => t.TraceAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TraceDirection>(),
                It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
            _report.Verify(r => r.BuildRecallAsync(It.Is<TraceGraph>(g => g.RootId == TraceNodeIds.Supplier("S1")), It.IsAny<CancellationToken>()), Times.Once);
        }

        [Theory]
        [InlineData("S1", null)]
        [InlineData(null, "SL-9")]
        [InlineData("  ", "SL-9")]
        public async Task 供應商批號_缺供應商或批號_提示條件不足_不追溯(string? supplier, string? lot)
        {
            // 品號＋批號都有也不會改走批號查詢：使用者填了供應商欄，就是要查供應商批號
            var v = Assert.IsType<ViewResult>(await Build().Index(P1, "FG", "F1", supplierCode: supplier, supplierLotNo: lot, searched: true));
            Assert.Null(v.Model);
            Assert.Equal("Err_SupplierCriteria", v.ViewData["ErrorKey"]);
            _trace.VerifyNoOtherCalls();
        }

        [Fact]
        public async Task 供應商批號_查不到_提示()
        {
            _trace.Setup(t => t.TraceSupplierLotAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync((TraceGraph?)null);
            var v = Assert.IsType<ViewResult>(await Build().Index(P1, supplierCode: "S1", supplierLotNo: "NOPE", searched: true));
            Assert.Null(v.Model);
            Assert.Equal("Err_SupplierLotNotFound", v.ViewData["ErrorKey"]);
            _report.Verify(r => r.BuildRecallAsync(It.IsAny<TraceGraph>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task 箱號優先於供應商批號()
        {
            SetupSupplierLot();
            _report.Setup(r => r.ResolveContainerAsync("BOX1", It.IsAny<CancellationToken>())).ReturnsAsync(new TraceLotKey(P1, "FG", "F7"));
            var v = Assert.IsType<ViewResult>(await Build().Index(containerId: "BOX1", supplierCode: "S1", supplierLotNo: "SL-9", searched: true));
            Assert.False(Assert.IsType<LotTraceVm>(v.Model).IsSupplierLotQuery);
            _trace.Verify(t => t.TraceSupplierLotAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>(), It.IsAny<CancellationToken>()), Times.Never);
        }

        [Fact]
        public async Task 匯出_供應商批號_表頭寫供應商條件_批列帶供應商批號()
        {
            SetupSupplierLot();
            var r = Assert.IsType<FileContentResult>(await Build().Export(P1, supplierCode: "S1", supplierLotNo: "SL-9"));
            Assert.Equal("LotTrace_S1_SL-9.xlsx", r.FileDownloadName);
            var criteria = (string)_exported!.Rows.First()[14]!;
            Assert.Contains("SupplierCode S1", criteria);
            Assert.Contains("SupplierLotNo SL-9", criteria);
            Assert.Contains("Dir_Forward", criteria);
            var r2 = _exported.Rows.Single(x => (string)x[0]! == "Sec_Tree" && (string?)x[6] == "R2");
            Assert.EndsWith("(SupplierLotsLabel SL-9、SL-10)", (string)r2[14]!);
            Assert.Contains(_exported.Rows, x => (string)x[0]! == "Sec_Shipped");
            Assert.All(_exported.Rows, x => Assert.Equal(15, x.Length));
        }

        [Fact]
        public async Task 匯出_批號查詢_庫存列帶供應商批號()
        {
            _report.Setup(r => r.BuildRecallAsync(It.IsAny<TraceGraph>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new RecallScope([], [new RecallInStockRow(P1, "W1", "L1", "RM", "R1", [], 3m)], [], [], []));
            _report.Setup(r => r.SupplierLotsAsync(It.IsAny<TraceGraph>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync(new Dictionary<TraceLotKey, IReadOnlyList<string>> { [R1] = ["SL-9"] });
            await Build().Export(P1, "RM", "R1", direction: TraceDirection.Forward);
            var row = _exported!.Rows.Single(x => (string)x[0]! == "Sec_InStock");
            Assert.Equal("(SupplierLotsLabel SL-9)", (string)row[14]!);
        }

        [Fact]
        public async Task 沒有供應商批號資料_服務回null也不炸()
        {
            _report.Setup(r => r.SupplierLotsAsync(It.IsAny<TraceGraph>(), It.IsAny<CancellationToken>()))
                   .ReturnsAsync((IReadOnlyDictionary<TraceLotKey, IReadOnlyList<string>>)null!);
            var v = Assert.IsType<ViewResult>(await Build().Index(P1, "FG", "F1", searched: true));
            Assert.Empty(Assert.IsType<LotTraceVm>(v.Model).SupplierLots);
        }

        /// <summary>匯出欄頭與每列欄數一致（resx 的 Ex_Headers 與程式的欄序是兩處，漏改一邊 Excel 會錯欄）。</summary>
        [Fact]
        public void 匯出欄頭數與列的欄數一致()
        {
            foreach (var lang in new[] { "zh-TW", "en-US" })
            {
                var path = Path.Combine(FindRepoRoot(), "Resources", "Modules", "INV", "Views", "LotTrace", $"Index.{lang}.resx");
                var doc = System.Xml.Linq.XDocument.Load(path);
                var headers = doc.Root!.Elements("data").Single(d => (string?)d.Attribute("name") == "Ex_Headers").Element("value")!.Value;
                Assert.Equal(15, headers.Split('|').Length);
            }
        }

        private static string FindRepoRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SmartFactory.MES.csproj"))) dir = dir.Parent;
            return dir!.FullName;
        }
    }
}
