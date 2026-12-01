using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Api.Mobile;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using MfgM = SmartFactory.MES.Modules.MFG.Models;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.Mobile
{
    /// <summary>
    /// 報滿結案一併下工（2026-11-23，mfg-domain §5.3），手機端。
    ///
    /// <para><b>要擋的失敗</b>：派工報滿自動結案後，作業員沒按下工，上工一直開著——
    /// 手機待辦清單看不到已結案的派工、無從下工；下一道工序開工被一人多機守門擋下；
    /// 殘留的上工與下一段上工重疊，把下一段的人工時數切走，直到收班後自動收斂才停。</para>
    ///
    /// <para>也擋修正帶來的副作用：報滿已下工後，再送純下工／純完工（作業員照習慣再按、
    /// 或離線佇列「報工 → 完工」依序同步）不可變成 SESSION_NOT_OPEN——佇列會把它當同步失敗留在畫面上；
    /// 也不可再入帳一次。</para>
    ///
    /// <para>專屬廠別 <c>ZZMRF</c>；工作中心帶費率（人工 100、機台 60），才斷言得到成本有沒有重複入帳。</para>
    /// </summary>
    [Collection("Integration")]
    public class MobileReportFullClockOutTests
    {
        private const string Plant = "ZZMRF";
        private const decimal LaborRate = 100m, MachineRate = 60m;

        private readonly TestWebApplicationFactory _factory;
        private readonly MobileMfgTestKit.Ids _ids = MobileMfgTestKit.Ids.For("MRF", Guid.NewGuid().ToString("N")[..8]);
        private readonly string _wc = $"MRFWC-{Guid.NewGuid().ToString("N")[..8]}";

        // 每個測試實例自己的作業員：一人多機分攤會把同一作業員時間重疊的上工（含已關閉的）平分，
        // 共用 admin 時，同類別前面測試留下的上工會把這裡的人工切成好幾份。報工／完工不比對作業員。
        private readonly string _op  = $"MRF-OP-{Guid.NewGuid().ToString("N")[..8]}";
        private readonly string _op2 = $"MRF-OP2-{Guid.NewGuid().ToString("N")[..8]}";

        private string DispatchId => _ids.DispatchId;
        private string SessionId  => _ids.DispatchId.Replace("-D-", "-S-");
        private string OtherSessionId => _ids.DispatchId.Replace("-D-", "-S2-");

        private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(30);

        public MobileReportFullClockOutTests(TestWebApplicationFactory factory)
        {
            _factory = factory;
            Seed(isProductionLine: false);
        }

        // ── 報工報滿 ─────────────────────────────────────────────────────────

        [Fact]
        public async Task 報工報滿_派工結案且上工以報工時刻一併下工並入帳()
        {
            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 90));

            var (dispatch, wo) = await LoadAsync();
            Assert.Equal(MfgM.DispatchStatus.Closed, dispatch.Status);
            var s = await LoadSessionAsync(SessionId);
            Assert.Equal(MfgM.ProductionSessionStatus.Closed, s.Status);
            var report = Assert.Single(await LoadReportsAsync());
            AssertNear(report.ReportedAt, s.EndAt!.Value);
            // 上工 1 小時：人工 1 × 100、機台 1 × 60
            Assert.InRange(wo.ActualLaborCost, 95m, 105m);
            Assert.InRange(wo.ActualOverheadCost, 57m, 63m);
        }

        [Fact]
        public async Task 部分報工_上工維持開啟()
        {
            // 批次轉移：每轉一批報一次工、人還在線上，只有報滿那一次才下工
            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 30));
            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 30));

            var (dispatch, wo) = await LoadAsync();
            Assert.Equal(MfgM.DispatchStatus.InProgress, dispatch.Status);
            Assert.Equal(70m, dispatch.QtyDone);
            Assert.Equal(MfgM.ProductionSessionStatus.Open, (await LoadSessionAsync(SessionId)).Status);
            Assert.Equal(0m, wo.ActualLaborCost);
        }

        [Fact]
        public async Task 多次報工_最後一次報滿才下工()
        {
            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 40));
            Assert.Equal(MfgM.ProductionSessionStatus.Open, (await LoadSessionAsync(SessionId)).Status);
            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 50));   // 10 + 40 + 50 = 100

            Assert.Equal(MfgM.ProductionSessionStatus.Closed, (await LoadSessionAsync(SessionId)).Status);
            Assert.Equal(2, (await LoadReportsAsync()).Count);
        }

        [Fact]
        public async Task 斷線報滿排隊5分鐘_一併下工時間是按下的那一刻()
        {
            var pressed = DateTime.UtcNow;
            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 90, pressed: pressed, sent: pressed.AddMinutes(5)));

            AssertNear(DateTime.UtcNow.AddMinutes(-5), (await LoadSessionAsync(SessionId)).EndAt!.Value);
        }

        // ── 報滿之後再送下工／完工 ────────────────────────────────────────────

        [Fact]
        public async Task 報滿後再按完工不帶數量_視為已完成且不重複入帳()
        {
            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 90));
            var (_, before) = await LoadAsync();
            var endBefore = (await LoadSessionAsync(SessionId)).EndAt;

            Assert.IsType<OkObjectResult>(await CompleteAsync(qtyOk: 0));

            var (_, after) = await LoadAsync();
            Assert.Equal(before.ActualLaborCost, after.ActualLaborCost);
            Assert.Equal(before.ActualOverheadCost, after.ActualOverheadCost);
            Assert.Equal(endBefore, (await LoadSessionAsync(SessionId)).EndAt);
        }

        [Fact]
        public async Task 報滿後再按下工_視為已完成且不重複入帳()
        {
            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 90));
            var (_, before) = await LoadAsync();

            Assert.IsType<OkObjectResult>(await StopAsync());

            var (_, after) = await LoadAsync();
            Assert.Equal(before.ActualLaborCost, after.ActualLaborCost);
            Assert.Equal(before.ActualOverheadCost, after.ActualOverheadCost);
        }

        [Fact]
        public async Task 離線佇列依序同步_報滿再完工_兩筆都成功()
        {
            // 斷線時先報工（報滿）再按完工，連線後佇列依序送出；第二筆不可變同步失敗
            var pressed = DateTime.UtcNow.AddMinutes(-3);
            var sent    = DateTime.UtcNow;
            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 90, pressed: pressed, sent: sent));
            Assert.IsType<OkObjectResult>(await CompleteAsync(qtyOk: 0, pressed: pressed.AddMinutes(1), sent: sent));

            var s = await LoadSessionAsync(SessionId);
            Assert.Equal(MfgM.ProductionSessionStatus.Closed, s.Status);
            AssertNear(DateTime.UtcNow.AddMinutes(-3), s.EndAt!.Value);   // 以報滿那一刻為準
        }

        [Fact]
        public async Task 報滿後再完工帶數量_仍拒絕且不寫報工()
        {
            // 派工已結案，多出來的量不可再報（應在最後一次報工一起報）；這條不因「視為已完成」而放寬
            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 90));

            MobileMfgTestKit.AssertError<BadRequestObjectResult>(await CompleteAsync(qtyOk: 2), "SESSION_NOT_OPEN");
            Assert.Single(await LoadReportsAsync());
        }

        [Fact]
        public async Task 派工未結案_已下工的上工再下工_仍拒絕()
        {
            Assert.IsType<OkObjectResult>(await CompleteAsync(qtyOk: 0));   // 一般下工，派工 10/100

            MobileMfgTestKit.AssertError<BadRequestObjectResult>(await StopAsync(), "SESSION_NOT_OPEN");
        }

        // ── 完工並報工報滿 ───────────────────────────────────────────────────

        [Fact]
        public async Task 完工並報工報滿_只入帳一次()
        {
            Assert.IsType<OkObjectResult>(await CompleteAsync(qtyOk: 90));

            var (dispatch, wo) = await LoadAsync();
            Assert.Equal(MfgM.DispatchStatus.Closed, dispatch.Status);
            Assert.Equal(MfgM.ProductionSessionStatus.Closed, (await LoadSessionAsync(SessionId)).Status);
            Assert.InRange(wo.ActualLaborCost, 95m, 105m);    // 1 小時，不是 2 小時
            Assert.InRange(wo.ActualOverheadCost, 57m, 63m);
        }

        // ── 生產線多人 ───────────────────────────────────────────────────────

        [Fact]
        public async Task 生產線一人報滿_線上其他人一併下工_製費只結算一次()
        {
            ReseedAsProductionLine();
            AddOtherOperatorSession(DateTime.UtcNow.AddMinutes(-30));

            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 90));

            Assert.Equal(MfgM.ProductionSessionStatus.Closed, (await LoadSessionAsync(SessionId)).Status);
            Assert.Equal(MfgM.ProductionSessionStatus.Closed, (await LoadSessionAsync(OtherSessionId)).Status);
            var (_, wo) = await LoadAsync();
            Assert.InRange(wo.ActualLaborCost, 142m, 158m);     // 1 小時＋0.5 小時，各 × 100
            Assert.InRange(wo.ActualOverheadCost, 57m, 63m);    // 運轉時間窗 1 小時 × 60，不隨人數疊加
        }

        [Fact]
        public async Task 生產線完工並報工報滿_其他人一併下工_製費只結算一次()
        {
            ReseedAsProductionLine();
            AddOtherOperatorSession(DateTime.UtcNow.AddMinutes(-30));

            Assert.IsType<OkObjectResult>(await CompleteAsync(qtyOk: 90));

            Assert.Equal(MfgM.ProductionSessionStatus.Closed, (await LoadSessionAsync(OtherSessionId)).Status);
            var (_, wo) = await LoadAsync();
            Assert.InRange(wo.ActualLaborCost, 142m, 158m);
            Assert.InRange(wo.ActualOverheadCost, 57m, 63m);
        }

        [Fact]
        public async Task 斷線報滿回推的時間早於別人上工_那人下工時間取其上工時刻_不產生負工時()
        {
            ReseedAsProductionLine();
            var otherStart = DateTime.UtcNow.AddMinutes(-2);
            AddOtherOperatorSession(otherStart);

            var pressed = DateTime.UtcNow;   // 排隊 10 分鐘 → 回推到別人上工之前
            Assert.IsType<OkObjectResult>(await ReportAsync(qtyOk: 90, pressed: pressed, sent: pressed.AddMinutes(10)));

            var other = await LoadSessionAsync(OtherSessionId);
            Assert.Equal(MfgM.ProductionSessionStatus.Closed, other.Status);
            Assert.True(other.EndAt >= other.StartAt, $"EndAt {other.EndAt:O} < StartAt {other.StartAt:O}");
            var (_, wo) = await LoadAsync();
            Assert.True(wo.ActualLaborCost >= 0m);
        }

        // ── 輔助 ─────────────────────────────────────────────────────────────

        private async Task<IActionResult> ReportAsync(decimal qtyOk, DateTime? pressed = null, DateTime? sent = null)
        {
            using var scope = _factory.Services.CreateScope();
            var c = MobileMfgTestKit.MakeController(scope, Plant);
            if (sent is { } s) c.ControllerContext.HttpContext.Request.Headers[MobileOccurredAt.SentAtHeader] = s.ToString("O");
            return await c.CreateReport(new ReportCreateRequest(SessionId, qtyOk, 0, ContainerId: null,
                ClientId: MobileMfgTestKit.NewClientId(), ClientTimestamp: pressed ?? DateTime.UtcNow));
        }

        private async Task<IActionResult> CompleteAsync(decimal qtyOk, DateTime? pressed = null, DateTime? sent = null)
        {
            using var scope = _factory.Services.CreateScope();
            var c = MobileMfgTestKit.MakeController(scope, Plant);
            if (sent is { } s) c.ControllerContext.HttpContext.Request.Headers[MobileOccurredAt.SentAtHeader] = s.ToString("O");
            return await c.CompleteSession(SessionId, new SessionCompleteRequest(
                MobileMfgTestKit.NewClientId(), pressed ?? DateTime.UtcNow, qtyOk, 0));
        }

        private async Task<IActionResult> StopAsync()
        {
            using var scope = _factory.Services.CreateScope();
            return await MobileMfgTestKit.MakeController(scope, Plant)
                .StopSession(SessionId, new SetupDoneRequest(MobileMfgTestKit.NewClientId(), DateTime.UtcNow));
        }

        private async Task<(MfgM.Dispatch Dispatch, MfgM.WorkOrder Wo)> LoadAsync()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var d  = await db.Dispatches.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.DispatchId == DispatchId);
            var wo = await db.WorkOrders.IgnoreQueryFilters().AsNoTracking().FirstAsync(x => x.WorkOrderId == _ids.WoId);
            return (d, wo);
        }

        private async Task<List<MfgM.ProductionReport>> LoadReportsAsync()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            return await db.ProductionReports.IgnoreQueryFilters().AsNoTracking()
                .Where(x => x.DispatchId == DispatchId).ToListAsync();
        }

        private async Task<MfgM.ProductionSession> LoadSessionAsync(string sessionId)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            return await db.ProductionSessions.IgnoreQueryFilters().AsNoTracking().FirstAsync(s => s.SessionId == sessionId);
        }

        private static void AssertNear(DateTime expectedUtc, DateTime actual)
        {
            static DateTime U(DateTime t) => t.Kind == DateTimeKind.Local ? t.ToUniversalTime() : DateTime.SpecifyKind(t, DateTimeKind.Utc);
            Assert.True((U(actual) - U(expectedUtc)).Duration() < Tolerance, $"預期約 {U(expectedUtc):O}，實際 {U(actual):O}");
        }

        private void Seed(bool isProductionLine)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            MobileMfgTestKit.SeedDispatch(db, Plant, _ids, MfgM.DispatchStatus.InProgress, quantity: 100, qtyDone: 10);
            db.WorkCenters.Add(new WorkCenter
            {
                WorkCenterCode = _wc, WorkCenterName = _wc, PlantId = Plant,
                IsProductionLine = isProductionLine, StandardLaborCost = LaborRate, MachineHourlyRate = MachineRate,
            });
            db.WorkOrderOperations.IgnoreQueryFilters()
                .Single(o => o.WorkOrderId == _ids.WoId && o.OperationSeq == 10).WorkCenterId = _wc;
            db.ProductionSessions.Add(new MfgM.ProductionSession
            {
                SessionId = SessionId, DispatchId = DispatchId, WorkOrderId = _ids.WoId,
                Status = MfgM.ProductionSessionStatus.Open, StartAt = DateTime.UtcNow.AddHours(-1),
                OperatorId = _op, MachineCode = MobileMfgTestKit.Machine(Plant), PlantId = Plant,
            });
            db.SaveChanges();
        }

        private void ReseedAsProductionLine()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.WorkCenters.IgnoreQueryFilters().Single(w => w.WorkCenterCode == _wc && w.PlantId == Plant).IsProductionLine = true;
            db.SaveChanges();
        }

        private void AddOtherOperatorSession(DateTime startAt)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.ProductionSessions.Add(new MfgM.ProductionSession
            {
                SessionId = OtherSessionId, DispatchId = DispatchId, WorkOrderId = _ids.WoId,
                Status = MfgM.ProductionSessionStatus.Open, StartAt = startAt,
                OperatorId = _op2, MachineCode = MobileMfgTestKit.Machine(Plant), PlantId = Plant,
            });
            db.SaveChanges();
        }
    }
}
