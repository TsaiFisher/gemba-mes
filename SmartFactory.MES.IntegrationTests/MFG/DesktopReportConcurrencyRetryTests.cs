using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using SmartFactory.MES.Data;
using SmartFactory.MES.IntegrationTests.Flows;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.MFG.Controllers;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using MfgM = SmartFactory.MES.Modules.MFG.Models;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.MFG
{
    /// <summary>
    /// 桌機報工／完工的伺服器端並發重試（2026-11-23，比照手機 MobileMfgController.WithConcurrencyRetryAsync）。
    ///
    /// <para><b>要擋的失敗</b>：原本存檔撞到樂觀並發（派工／工單 xmin）就回 409「資料已被其他人修改」，
    /// 這次報工沒存進去要使用者重按。最常見的對象是報工後 2 秒的 ETA 背景重算（寫回這張派工的 ScheduledEnd）
    /// 與生產線多人同時報工——UI 測試實際撞到過。</para>
    ///
    /// <para>也擋重試帶來的錯：重試必須**重新判定守門**（別人那筆已把數量報到快滿，這筆重來時要被超量擋下，
    /// 不能用第一次讀到的舊數量硬存）、持續衝突要有上限、報工與成本不可重複寫入。</para>
    ///
    /// <para>衝突以 SaveChanges 攔截器製造：每次存檔前用另一條連線改這張派工（xmin 前進），讓這次存檔必定衝突。
    /// 真 PG 才有 xmin，故置於整合測試。</para>
    /// </summary>
    [Collection("Integration")]
    public class DesktopReportConcurrencyRetryTests
    {
        private const string Plant = "P1", RoleId = "1";
        private const decimal LaborRate = 300m, MachineRate = 100m;

        private readonly TestWebApplicationFactory _factory;
        private readonly string _sfx = Guid.NewGuid().ToString("N")[..8];
        private string DispatchId => $"DRCR-D-{_sfx}";
        private string SessionId  => $"DRCR-S-{_sfx}";
        private string WoId       => $"DRCR-WO-{_sfx}";
        private string Wc         => $"DRCR-WC-{_sfx}";

        public DesktopReportConcurrencyRetryTests(TestWebApplicationFactory factory)
        {
            _factory = factory;
            Seed();
        }

        [Fact]
        public async Task 報工撞到一次並發_伺服器重試後成功_只記一筆報工()
        {
            var (result, bumper, logs, http) = await RunAsync(bumpTimes: 1,
                c => c.CreateReport(DispatchId, SessionId, qtyOk: 3, qtyNg: 0, containerCode: null));

            Assert.True(Ok(result), Msg(result));
            Assert.Equal(2, bumper.Saves);   // 第一次衝突、第二次成功
            Assert.Contains(logs.Entries, e => e.EventId == ConcurrencyConflictLog.RetrySucceeded.Id);
            Assert.NotEqual(StatusCodes.Status409Conflict, http.Response.StatusCode);
            var (qtyDone, reports, _) = await LoadAsync();
            Assert.Equal(13m, qtyDone);   // 種子 10 ＋ 3，不是 16
            Assert.Equal(1, reports);
        }

        [Fact]
        public async Task 報工持續衝突_重試有上限_最後回409且什麼都沒寫入()
        {
            var (result, bumper, logs, http) = await RunAsync(bumpTimes: int.MaxValue,
                c => c.CreateReport(DispatchId, SessionId, qtyOk: 3, qtyNg: 0, containerCode: null));

            Assert.False(Ok(result));
            Assert.Equal(StatusCodes.Status409Conflict, http.Response.StatusCode);
            Assert.Equal(DispatchController.ServerConflictRetries + 1, bumper.Saves);
            Assert.Single(logs.Entries, e => e.EventId == ConcurrencyConflictLog.RetryExhausted.Id);
            Assert.DoesNotContain(logs.Entries, e => e.EventId == ConcurrencyConflictLog.RetrySucceeded.Id);
            var (qtyDone, reports, _) = await LoadAsync();
            Assert.Equal(10m, qtyDone);
            Assert.Equal(0, reports);
        }

        [Fact]
        public async Task 完工報滿撞到一次並發_重試後成功_上工只關一次_成本只入一次()
        {
            var (result, bumper, _, _) = await RunAsync(bumpTimes: 1,
                c => c.CompleteSession(DispatchId, SessionId, qtyOk: 90, qtyNg: 0));

            Assert.True(Ok(result), Msg(result));
            Assert.Equal(2, bumper.Saves);
            var (qtyDone, reports, status) = await LoadAsync();
            Assert.Equal(100m, qtyDone);
            Assert.Equal(1, reports);
            Assert.Equal(MfgM.DispatchStatus.Closed, status);

            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var s = await db.ProductionSessions.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.SessionId == SessionId);
            Assert.Equal(MfgM.ProductionSessionStatus.Closed, s.Status);
            var wo = await db.WorkOrders.IgnoreQueryFilters().AsNoTracking().SingleAsync(w => w.WorkOrderId == WoId);
            // 上工約 1 小時：人工 300、機台 100；重試若沒清掉第一次的追蹤變更會變兩倍
            Assert.InRange(wo.ActualLaborCost, 280m, 330m);
            Assert.InRange(wo.ActualOverheadCost, 90m, 110m);
        }

        [Fact]
        public async Task 重試時重新判定守門_別人已把數量報到快滿_這筆被超量擋下而非硬存()
        {
            // 第一次存檔前「別人」報了 85：資料庫 QtyDone 變 95。這筆 10 重來時 95＋10＞100 必須被擋。
            var (result, _, _, http) = await RunAsync(bumpTimes: 1,
                c => c.CreateReport(DispatchId, SessionId, qtyOk: 10, qtyNg: 0, containerCode: null),
                bumpSql: "UPDATE \"Dispatches\" SET \"QtyDone\" = 95, \"UpdatedAt\" = now() WHERE \"DispatchId\" = @id");

            Assert.False(Ok(result), "重試時應依最新數量判定超量，實際卻存進去了");
            Assert.NotEqual(StatusCodes.Status409Conflict, http.Response.StatusCode);   // 是守門的訊息，不是並發
            var (qtyDone, reports, _) = await LoadAsync();
            Assert.Equal(95m, qtyDone);
            Assert.Equal(0, reports);
        }

        // ── 輔助 ─────────────────────────────────────────────────────────────

        private async Task<(IActionResult Result, BumpDispatchOnSave Bumper, CapturingLoggerFactory Logs, HttpContext Http)> RunAsync(
            int bumpTimes, Func<DispatchController, Task<IActionResult>> act,
            string bumpSql = "UPDATE \"Dispatches\" SET \"UpdatedAt\" = now() WHERE \"DispatchId\" = @id")
        {
            using var scope = _factory.Services.CreateScope();
            var baseDb = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var bumper = new BumpDispatchOnSave(DispatchId, baseDb.Database.GetConnectionString()!, bumpTimes, bumpSql);
            var options = new DbContextOptionsBuilder<ApplicationDbContext>(
                    scope.ServiceProvider.GetRequiredService<DbContextOptions<ApplicationDbContext>>())
                .AddInterceptors(bumper).Options;
            await using var db = new ApplicationDbContext(options) { CurrentPlantId = Plant, CurrentRoleId = RoleId };

            var logs = new CapturingLoggerFactory();
            var sp = new LoggerOverride(new TestControllerServices(scope.ServiceProvider, db, Plant, RoleId), logs);
            var http = new DefaultHttpContext { RequestServices = sp };
            var controller = new DispatchController(
                sp.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>(),
                sp.GetRequiredService<IInventoryReservationService>(),
                sp.GetRequiredService<IPlantParamService>(),
                sp.GetRequiredService<IWorkOrderMaterialReadinessService>(),
                new ProductionCostAccrualService(db),   // 與控制器同一個 context（重試的 ChangeTracker.Clear 要涵蓋它）
                sp.GetRequiredService<IStagingSourceService>(),
                sp.GetRequiredService<IUomService>(),
                sp.GetRequiredService<IFpiGateService>(),
                sp.GetRequiredService<IMfgSimplifiedModeService>(),
                sp.GetRequiredService<IOperationSequenceGuard>())
            {
                ControllerContext = new ControllerContext { HttpContext = http },
            };
            return (await act(controller), bumper, logs, http);
        }

        private async Task<(decimal QtyDone, int Reports, MfgM.DispatchStatus Status)> LoadAsync()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var d = await db.Dispatches.IgnoreQueryFilters().AsNoTracking().SingleAsync(x => x.DispatchId == DispatchId);
            var n = await db.ProductionReports.IgnoreQueryFilters().CountAsync(r => r.DispatchId == DispatchId);
            return (d.QtyDone, n, d.Status);
        }

        private static bool Ok(IActionResult r)
            => Equals(Assert.IsType<JsonResult>(r).Value!.GetType().GetProperty("success")?.GetValue(((JsonResult)r).Value), true);

        private static string? Msg(IActionResult r)
            => (r as JsonResult)?.Value?.GetType().GetProperty("message")?.GetValue(((JsonResult)r).Value) as string;

        private void Seed()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var now = DateTime.UtcNow;
            db.WorkCenters.Add(new WorkCenter
            {
                WorkCenterCode = Wc, WorkCenterName = Wc, PlantId = Plant,
                StandardLaborCost = LaborRate, MachineHourlyRate = MachineRate,
            });
            db.ProductionBatches.Add(new MfgM.ProductionBatch
            {
                BatchId = $"DRCR-B-{_sfx}", MrpRunId = "DRCR-MRP", MrpRunLineSeq = 1, ProductCode = "DRCR-P",
                Quantity = 100, Priority = 50, PlannedEndDate = now.AddDays(7), PlantId = Plant, CreatedByRoleId = RoleId,
            });
            db.WorkOrders.Add(new MfgM.WorkOrder
            {
                WorkOrderId = WoId, ProductionBatchId = $"DRCR-B-{_sfx}", ProductCode = "DRCR-P", RoutingId = "DRCR-R",
                Quantity = 100, Status = MfgM.WorkOrderStatus.InProgress,
                PlannedStartDate = now, PlannedEndDate = now.AddDays(7), PlantId = Plant, CreatedByRoleId = RoleId,
            });
            db.WorkOrderOperations.Add(new MfgM.WorkOrderOperation
            {
                WorkOrderId = WoId, OperationSeq = 10, WorkCenterId = Wc, UnitTime = 1, BatchQty = 1,
                OperationName = "DRCR OP", RequiresInspection = false, RequiresFpi = false,
            });
            db.Dispatches.Add(new MfgM.Dispatch
            {
                DispatchId = DispatchId, WorkOrderId = WoId, OperationSeq = 10, Quantity = 100, QtyDone = 10,
                Status = MfgM.DispatchStatus.InProgress, PlantId = Plant, CreatedByRoleId = RoleId,
            });
            db.ProductionSessions.Add(new MfgM.ProductionSession
            {
                SessionId = SessionId, DispatchId = DispatchId, WorkOrderId = WoId, PlantId = Plant,
                Status = MfgM.ProductionSessionStatus.Open, StartAt = now.AddHours(-1), OperatorId = $"DRCR-OP-{_sfx}",
            });
            db.SaveChanges();
        }

        /// <summary>前 <c>times</c> 次存檔前用另一條連線改這張派工（xmin 前進），讓那幾次存檔必定衝突。</summary>
        private sealed class BumpDispatchOnSave(string dispatchId, string connectionString, int times, string sql) : SaveChangesInterceptor
        {
            public int Saves;
            public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                if (Saves++ < times)
                {
                    await using var conn = new Npgsql.NpgsqlConnection(connectionString);
                    await conn.OpenAsync(cancellationToken);
                    await using var cmd = new Npgsql.NpgsqlCommand(sql, conn);
                    cmd.Parameters.AddWithValue("id", dispatchId);
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }
                return result;
            }
        }

        /// <summary>在 TestControllerServices 之上再換掉 ILoggerFactory，抓重試紀錄。</summary>
        private sealed class LoggerOverride(IServiceProvider inner, Microsoft.Extensions.Logging.ILoggerFactory logs) : IServiceProvider
        {
            public object? GetService(Type t) => t == typeof(Microsoft.Extensions.Logging.ILoggerFactory) ? logs : inner.GetService(t);
        }

        private sealed class CapturingLoggerFactory : Microsoft.Extensions.Logging.ILoggerFactory, Microsoft.Extensions.Logging.ILogger
        {
            public readonly System.Collections.Concurrent.ConcurrentBag<(int EventId, string Message)> Entries = new();
            public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => this;
            public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider) { }
            public void Dispose() { }
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
            public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter) => Entries.Add((eventId.Id, formatter(state, exception)));
        }
    }
}
