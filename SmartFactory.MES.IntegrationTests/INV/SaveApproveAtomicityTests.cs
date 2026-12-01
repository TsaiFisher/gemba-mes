using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Npgsql;
using SmartFactory.MES;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.ACT.Models;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.INV.Controllers;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.INV.ViewModels;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.INV
{
    /// <summary>
    /// 「存檔即核准」（未設簽核流程）在簡化模式下要是一筆交易（2026-11-24 外部評估查出）。
    ///
    /// <para>簡化模式在 Save 裡直接過帳；過帳時日記帳服務內部的 <c>SaveChanges</c> 會先把單據、
    /// 明細、庫存異動、庫存量、分錄<b>一起提交</b>，單據 <c>Status = Posted</c> 則要等 Save 最後那次存檔。
    /// 原本沒有交易包住：最後那次存檔失敗 → 留下「已核准、庫存已入、分錄已入、單據仍是草稿」。</para>
    ///
    /// <para>以借入單（IB：借存貨／貸其他應付款—借入物料）為代表——借出（IL）所有權不變、本來就不入帳，
    /// 走不到中段存檔。同一樣板的另外六支（樣品／報廢／調整／調撥／委外發料／重工發料）
    /// 由 <c>PostingActionTransactionGuardTests</c> 在原始碼層守住。只有真的 PostgreSQL 才看得出回滾，
    /// InMemory 會忽略交易，所以放整合測試。</para>
    /// </summary>
    [Collection("Integration")]
    public class SaveApproveAtomicityTests : IDisposable
    {
        private const string Plant     = "ZZSAVTX";
        private const string RoleId    = "1";
        private const string Category  = "SAVTX-CAT";
        private const string Product   = "SAVTX-P1";
        private const string Warehouse = "SAVTX-WH";
        private const string Location  = "SAVTX-LOC";
        private const string Customer  = "SAVTX-CUS";
        private const string LoanId    = "SAVTX-IB1";
        private const string PeriodId  = "208707";
        private static readonly DateOnly DocDate = new(2087, 7, 15);

        private readonly TestWebApplicationFactory _factory;

        public SaveApproveAtomicityTests(TestWebApplicationFactory factory)
        {
            _factory = factory;
            Seed();
            SetSimplified("true");
        }

        /// <summary>簡化模式是全域參數，不得留給後續測試。</summary>
        public void Dispose() => SetSimplified(null);

        /// <summary>對照組：沒有故障時存檔即核准會過帳完成，證明下面那支的「沒過帳」是回滾造成的。</summary>
        [Fact]
        public async Task SaveApprove_NoFault_PostsDocInventoryAndJournal()
        {
            using (var scope = _factory.Services.CreateScope())
            {
                var result = await BuildController(scope).Save(BuildVm());
                Assert.IsType<ContentResult>(result);
            }

            using var verify = _factory.Services.CreateScope();
            var db = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var doc = await db.LoanDocs.IgnoreQueryFilters().AsNoTracking().SingleAsync(d => d.LoanDocId == LoanId);
            Assert.Equal(DocStatus.Posted, doc.Status);
            Assert.Equal(DocumentApprovalStatus.Approved, doc.ApprovalStatus);
            Assert.Equal(110m, await QtyOnHandAsync(db));
            Assert.True(await db.StockMovements.IgnoreQueryFilters().AnyAsync(m => m.DocNo == LoanId && m.PlantId == Plant));
            Assert.True(await db.JournalEntries.IgnoreQueryFilters().AnyAsync(j => j.SourceDocId == LoanId && j.PlantId == Plant),
                "對照組沒有產生分錄——日記帳服務沒有中段存檔，下面那支故障注入就驗不到它要驗的東西");
        }

        /// <summary>
        /// 分錄已存檔、單據改成已過帳的那次存檔失敗：單據、庫存、異動、分錄必須全部退回存檔前。
        /// 修正前：單據已核准但仍是草稿、庫存已從 100 加到 110、異動與分錄都在。
        /// </summary>
        [Fact]
        public async Task SaveApprove_FinalSaveFails_RollsBackEverything()
        {
            var fault = new FailWhenDocMarkedPosted(LoanId);
            using var app = _factory.WithWebHostBuilder(b =>
                b.ConfigureServices(s => s.AddScoped<IModuleSaveChangesInterceptor>(_ => fault)));

            using (var scope = app.Services.CreateScope())
            {
                var result = await BuildController(scope).Save(BuildVm());
                // 控制器把 InvalidOperationException 轉成表單錯誤回傳
                Assert.IsType<PartialViewResult>(result);
            }
            Assert.True(fault.JournalSaveSeen, "沒有看到分錄的中段存檔——過帳路徑變了，本測試沒驗到半套狀態");
            Assert.True(fault.Fired, "故障沒有觸發——最後那次存檔沒把單據改成已過帳");

            using var verify = _factory.Services.CreateScope();
            var db = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var doc = await db.LoanDocs.IgnoreQueryFilters().AsNoTracking().SingleAsync(d => d.LoanDocId == LoanId);
            Assert.Equal(DocStatus.Draft, doc.Status);
            Assert.Equal(DocumentApprovalStatus.Draft, doc.ApprovalStatus);
            Assert.Equal(100m, await QtyOnHandAsync(db));
            Assert.False(await db.StockMovements.IgnoreQueryFilters().AnyAsync(m => m.DocNo == LoanId && m.PlantId == Plant));
            Assert.False(await db.JournalEntries.IgnoreQueryFilters().AnyAsync(j => j.SourceDocId == LoanId && j.PlantId == Plant));
        }

        /// <summary>
        /// 別人同時改了同一筆庫存列（真的樂觀鎖衝突，不是假造的例外）：存檔要回表單並顯示
        /// 「資料已被其他人修改」，且單據、庫存、異動、分錄全部不變。修正前這個例外沒人接，使用者看到 500。
        /// </summary>
        [Fact]
        public async Task SaveApprove_InventoryChangedByOthers_ShowsConflictAndRollsBack()
        {
            string cs;
            using (var s = _factory.Services.CreateScope())
                cs = s.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database.GetConnectionString()!;

            var race = new BumpInventoryBeforeSave(cs);
            using var app = _factory.WithWebHostBuilder(b =>
                b.ConfigureServices(s => s.AddScoped<IModuleSaveChangesInterceptor>(_ => race)));

            IActionResult result;
            LoanDocController ctrl;
            string expected;
            using (var scope = app.Services.CreateScope())
            {
                ctrl = BuildController(scope);
                result = await ctrl.Save(BuildVm());
                expected = scope.ServiceProvider.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>()["ConcurrencyConflict"].Value;
            }
            Assert.True(race.Fired, "沒有觸發競爭——過帳沒有更新庫存列，本測試沒驗到衝突");
            Assert.IsType<PartialViewResult>(result);
            Assert.Contains(ctrl.ModelState.Values.SelectMany(v => v.Errors), e => e.ErrorMessage == expected);

            using var verify = _factory.Services.CreateScope();
            var db = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var doc = await db.LoanDocs.IgnoreQueryFilters().AsNoTracking().SingleAsync(d => d.LoanDocId == LoanId);
            Assert.Equal(DocStatus.Draft, doc.Status);
            Assert.Equal(DocumentApprovalStatus.Draft, doc.ApprovalStatus);
            Assert.Equal(100m, await QtyOnHandAsync(db));
            Assert.False(await db.StockMovements.IgnoreQueryFilters().AnyAsync(m => m.DocNo == LoanId && m.PlantId == Plant));
            Assert.False(await db.JournalEntries.IgnoreQueryFilters().AnyAsync(j => j.SourceDocId == LoanId && j.PlantId == Plant));
        }

        // ─────────────────────── 故障注入 ───────────────────────

        /// <summary>
        /// 本次存檔要更新庫存列時，先用另一條連線把同一列改掉（xmin 隨之變動），
        /// 於是 EF 的 UPDATE … WHERE xmin = 舊值 影響 0 列 → 真的 DbUpdateConcurrencyException。
        /// </summary>
        private sealed class BumpInventoryBeforeSave(string connectionString) : SaveChangesInterceptor, IModuleSaveChangesInterceptor
        {
            public bool Fired;

            public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                var ctx = eventData.Context;
                if (!Fired && ctx != null && ctx.ChangeTracker.Entries<Inventory>().Any(e =>
                        e.State == EntityState.Modified && e.Entity.PlantId == Plant && e.Entity.ProductCode == Product))
                {
                    Fired = true;
                    await using var conn = new NpgsqlConnection(connectionString);
                    await conn.OpenAsync(cancellationToken);
                    await using var cmd = new NpgsqlCommand(
                        """UPDATE "Inventories" SET "LastUpdatedAt" = now() WHERE "PlantId" = @p AND "ProductCode" = @c""", conn);
                    cmd.Parameters.AddWithValue("p", Plant);
                    cmd.Parameters.AddWithValue("c", Product);
                    await cmd.ExecuteNonQueryAsync(cancellationToken);
                }
                return result;
            }
        }

        /// <summary>
        /// 單據被改成已過帳的那次存檔丟例外；同時記下有沒有經過「帶分錄的中段存檔」，
        /// 避免過帳路徑日後改成一次存檔時，本測試恆綠卻什麼都沒驗。
        /// </summary>
        private sealed class FailWhenDocMarkedPosted(string docId) : SaveChangesInterceptor, IModuleSaveChangesInterceptor
        {
            public bool JournalSaveSeen;
            public bool Fired;

            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                var ctx = eventData.Context;
                if (ctx == null) return ValueTask.FromResult(result);

                if (ctx.ChangeTracker.Entries<JournalEntry>().Any(e => e.State == EntityState.Added && e.Entity.SourceDocId == docId))
                    JournalSaveSeen = true;

                if (ctx.ChangeTracker.Entries<LoanDoc>().Any(e =>
                        e.Entity.LoanDocId == docId && e.State == EntityState.Modified && e.Entity.Status == DocStatus.Posted))
                {
                    Fired = true;
                    throw new InvalidOperationException("injected: final save fails");
                }
                return ValueTask.FromResult(result);
            }
        }

        // ─────────────────────── 基礎建設 ───────────────────────

        private static LoanDocFormVm BuildVm() => new()
        {
            LoanDocId = LoanId, LoanDate = DocDate, TypeCode = "IB",
            EntityType = "Customer", EntityCode = Customer,
            Lines =
            {
                new LoanDocLineVm
                {
                    LineNo = 1, ProductCode = Product, Qty = 10m, UomCode = "PC",
                    UnitPrice = 5m, WhCode = Warehouse, LocationCode = Location,
                },
            },
        };

        private static async Task<decimal> QtyOnHandAsync(ApplicationDbContext db)
            => (await db.Inventories.IgnoreQueryFilters().AsNoTracking()
                .SingleAsync(i => i.PlantId == Plant && i.ProductCode == Product && i.LocationCode == Location)).QtyOnHand;

        private void SetSimplified(string? value)
        {
            using var scope = _factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<ISystemParamService>()
                .SetAsync(ProjectZSystemParamKeys.InvSimplifiedMode, value).GetAwaiter().GetResult();
        }

        private static LoanDocController BuildController(IServiceScope scope)
        {
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<ApplicationDbContext>();
            db.CurrentPlantId = Plant;
            db.CurrentRoleId  = RoleId;
            var ctrl = new LoanDocController(
                db,
                new FakeUser(Plant, RoleId),
                new AllowAllPermission(),
                sp.GetRequiredService<IDateTimeService>(),
                sp.GetRequiredService<IApprovalService>(),
                sp.GetRequiredService<IPlantParamService>(),
                sp.GetRequiredService<IDocNumberService>(),
                sp.GetRequiredService<IInventoryPostingService>(),
                sp.GetRequiredService<IUomService>(),
                sp.GetRequiredService<ICurrencyService>(),
                sp.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>());
            ctrl.ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { RequestServices = sp }
            };
            ctrl.TempData = new TempDataDictionary(ctrl.HttpContext, new NoopTempDataProvider());
            return ctrl;
        }

        private void Seed()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.CurrentPlantId = Plant;
            db.CurrentRoleId  = RoleId;
            Purge(db);

            if (!db.ProductCategories.Any(c => c.CategoryCode == Category))
                db.ProductCategories.Add(new ProductCategory
                { CategoryCode = Category, CategoryName = "存檔交易整測料", CostMethod = CostMethod.MovingAverage });

            db.Companies.Add(new Company
            { CompanyCode = Customer, CompanyName = "存檔交易整測客戶", IsCustomer = true, IsActive = true });
            db.Products.Add(new Product
            { ProductCode = Product, ProductName = "存檔交易整測品", StockUom = "PC", CategoryCode = Category });
            db.Warehouses.Add(new Warehouse
            { WhCode = Warehouse, WhName = "存檔交易整測倉", PlantId = Plant, WarehouseType = WarehouseType.Raw });
            db.StorageLocations.Add(new StorageLocation
            { WhCode = Warehouse, LocationCode = Location, LocationName = "存檔交易整測儲位" });

            // 期初庫存 100（借入 10 後應為 110）
            db.Inventories.Add(new Inventory
            {
                PlantId = Plant, ProductCode = Product, LocationCode = Location, LotNo = "",
                QtyOnHand = 100m, UnitCost = 5m,
            });

            // 既有草稿：Save 走編輯路徑（不取單號，免依賴單號設定）
            var loan = new LoanDoc
            {
                LoanDocId = LoanId, LoanDate = DocDate, TypeCode = "IB", TypeCategory = "Loan",
                EntityType = "Customer", EntityCode = Customer, CreatedBy = "tester",
                Status = DocStatus.Draft, ApprovalStatus = DocumentApprovalStatus.Draft,
                PlantId = Plant, CreatedByRoleId = RoleId,
            };
            loan.Lines.Add(new LoanDocLine
            {
                LoanDocId = LoanId, LineNo = 1, ProductCode = Product,
                Qty = 10m, UomCode = "PC", StockQty = 10m, StockUomCode = "PC",
                UnitPrice = 5m, WhCode = Warehouse, LocationCode = Location,
            });
            db.LoanDocs.Add(loan);

            db.SaveChanges();
        }

        private static void Purge(ApplicationDbContext db)
        {
            var journalIds = db.JournalEntries.IgnoreQueryFilters()
                .Where(j => j.PlantId == Plant).Select(j => j.JournalId).ToList();
            if (journalIds.Count > 0)
            {
                db.JournalLines.Where(l => journalIds.Contains(l.JournalId)).ExecuteDelete();
                db.JournalEntries.IgnoreQueryFilters().Where(j => j.PlantId == Plant).ExecuteDelete();
            }

            var loans = db.LoanDocs.IgnoreQueryFilters().Include(d => d.Lines)
                .Where(d => d.PlantId == Plant).ToList();
            if (loans.Count > 0) { db.LoanDocs.RemoveRange(loans); db.SaveChanges(); }

            db.StockMovements.IgnoreQueryFilters().Where(m => m.PlantId == Plant).ExecuteDelete();
            db.InventoryReservations.IgnoreQueryFilters().Where(r => r.PlantId == Plant).ExecuteDelete();
            db.Inventories.IgnoreQueryFilters().Where(i => i.PlantId == Plant).ExecuteDelete();

            // 會計期間為全域：刪掉本測試用到的月份，確保「期間不存在→無鎖→放行」
            db.AccountingPeriods.IgnoreQueryFilters().Where(p => p.PeriodId == PeriodId).ExecuteDelete();

            db.StorageLocations.Where(l => l.WhCode == Warehouse).ExecuteDelete();
            db.Warehouses.IgnoreQueryFilters().Where(w => w.PlantId == Plant).ExecuteDelete();
            var cos = db.Companies.IgnoreQueryFilters().Where(c => c.CompanyCode == Customer).ToList();
            if (cos.Count > 0) db.Companies.RemoveRange(cos);
            var prods = db.Products.IgnoreQueryFilters().Where(p => p.ProductCode == Product).ToList();
            if (prods.Count > 0) db.Products.RemoveRange(prods);

            db.SaveChanges();
        }

        // ── 測試替身 ──

        private sealed class NoopTempDataProvider : ITempDataProvider
        {
            public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();
            public void SaveTempData(HttpContext context, IDictionary<string, object> values) { }
        }

        private sealed class FakeUser(string plant, string role) : IUserContext
        {
            public string? PlantId => plant;
            public string? TimeZoneId => "Asia/Taipei";
            public string? Language => "zh-TW";
            public string? UserId => "tester";
            public string? ActiveRoleId => role;
            public string? ActiveRolePath => null;
            public IReadOnlyList<string> AllowedPlantIds => new List<string> { plant };
        }

        private sealed class AllowAllPermission : IPermissionService
        {
            public Task<bool> CanViewData(string ownerRoleId) => Task.FromResult(true);
            public IQueryable<T> FilterByPermission<T>(IQueryable<T> query) where T : class, IOwnedByRole => query;
            public Task<bool> CanRead(string menuKey) => Task.FromResult(true);
            public Task<bool> CanCreate(string menuKey) => Task.FromResult(true);
            public Task<bool> CanUpdate(string menuKey) => Task.FromResult(true);
            public Task<bool> CanDelete(string menuKey) => Task.FromResult(true);
            public Task<bool> CanPrint(string menuKey) => Task.FromResult(true);
        }
    }
}
