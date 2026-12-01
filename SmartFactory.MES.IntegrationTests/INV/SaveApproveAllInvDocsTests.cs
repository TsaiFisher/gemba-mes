using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Controllers;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.ViewModels;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.INV
{
    /// <summary>
    /// 七支「存檔即核准」在真 PostgreSQL 上的正常路徑：新增單據 → 取單號 → 存檔即核准 → 過帳，
    /// 交易內不得出錯，且單據確實轉為已過帳、庫存確實異動。
    ///
    /// <para>2026-11-24 七支 Save 補上交易（見 <c>SaveApproveAtomicityTests</c>）。故障注入只用借入單代表，
    /// 單元測試又是 InMemory（交易被忽略）——另外六支「包了交易之後在真資料庫上照常運作」沒有證據，
    /// 本檔補上。也順帶走新增路徑：取單號在交易外、日記帳取號在交易內，兩者借用同一條連線。</para>
    ///
    /// <para>簡化模式開啟：借出／樣品／委外發料／重工發料四支只在簡化模式過帳；
    /// 報廢／調整／調撥三支不論模式都在存檔即核准時過帳。</para>
    /// </summary>
    [Collection("Integration")]
    public class SaveApproveAllInvDocsTests : IDisposable
    {
        private const string Plant     = "ZZSAVALL";
        private const string RoleId    = "1";
        private const string Category  = "SAVALL-CAT";
        private const string Product   = "SAVALL-P1";
        private const string Wh1       = "SAVALL-WH1";
        private const string Loc1      = "SAVALL-L1";
        private const string Wh2       = "SAVALL-WH2";
        private const string Loc2      = "SAVALL-L2";
        private const string Customer  = "SAVALL-CUS";
        private const string Supplier  = "SAVALL-SUP";
        private const string Wc        = "SAVALL-WC";
        private const string PeriodId  = "208708";
        private static readonly DateOnly DocDate = new(2087, 8, 15);

        private readonly TestWebApplicationFactory _factory;
        private readonly WebApplicationFactory<Program> _app;

        public SaveApproveAllInvDocsTests(TestWebApplicationFactory factory)
        {
            _factory = factory;
            _app = factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
            {
                s.AddScoped<IUserContext>(_ => new FakeUser(Plant, RoleId));
                s.AddScoped<IPermissionService, AllowAllPermission>();
            }));
            Seed();
            SetSimplified("true");
        }

        public void Dispose()
        {
            SetSimplified(null);
            _app.Dispose();
        }

        public static TheoryData<string> Docs => new()
        {
            "LoanDoc", "SampleDoc", "ScrapDoc", "StockAdjustment", "StockTransfer", "OutsourceMaterial", "ReworkMaterial",
        };

        [Theory]
        [MemberData(nameof(Docs))]
        public async Task NewDoc_SaveApprove_PostsInsideTransaction(string docType)
        {
            using var scope = _app.Services.CreateScope();
            var sp = scope.ServiceProvider;
            var db = sp.GetRequiredService<ApplicationDbContext>();
            db.CurrentPlantId = Plant;
            db.CurrentRoleId  = RoleId;

            var movementsBefore = await CountMovementsAsync();

            var (controller, save) = Build(docType, sp);
            var result = await save();

            if (result is not ContentResult)
            {
                var errors = string.Join(" / ", controller.ModelState.Values
                    .SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
                Assert.Fail($"{docType} 存檔沒有成功：{result.GetType().Name}；{errors}");
            }

            using var verify = _factory.Services.CreateScope();
            var vdb = verify.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var statuses = await StatusesAsync(vdb, docType);
            Assert.True(statuses.Count == 1, $"{docType} 應有一張單，實際 {statuses.Count} 張");
            Assert.Equal(DocStatus.Posted, statuses[0]);
            Assert.True(await CountMovementsAsync() > movementsBefore, $"{docType} 已過帳卻沒有庫存異動");
        }

        // ─────────────────────── 每支單據的建構 ───────────────────────

        private static (Controller, Func<Task<IActionResult>>) Build(string docType, IServiceProvider sp)
        {
            switch (docType)
            {
                case "LoanDoc":
                {
                    var c = Make<LoanDocController>(sp);
                    return (c, () => c.Save(new LoanDocFormVm
                    {
                        LoanDate = DocDate, TypeCode = "IB", EntityType = "Customer", EntityCode = Customer,
                        Lines = { new LoanDocLineVm { LineNo = 1, ProductCode = Product, Qty = 10m, UomCode = "PC", UnitPrice = 5m, WhCode = Wh1, LocationCode = Loc1 } },
                    }));
                }
                case "SampleDoc":
                {
                    var c = Make<SampleDocController>(sp);
                    return (c, () => c.Save(new SampleDocFormVm
                    {
                        SampleDate = DocDate, TypeCode = "SO", EntityType = "Customer", EntityCode = Customer,
                        Lines = { new SampleDocLineVm { LineNo = 1, ProductCode = Product, Qty = 2m, UomCode = "PC", WhCode = Wh1, LocationCode = Loc1 } },
                    }));
                }
                case "ScrapDoc":
                {
                    var c = Make<ScrapDocController>(sp);
                    return (c, () => c.Save(new ScrapDocFormVm
                    {
                        ScrapDate = DocDate, TypeCode = "IJ",
                        Lines = { new ScrapDocLineVm { LineNo = 1, ProductCode = Product, Qty = 1m, UomCode = "PC", WhCode = Wh1, LocationCode = Loc1 } },
                    }));
                }
                case "StockAdjustment":
                {
                    var c = Make<StockAdjustmentController>(sp);
                    return (c, () => c.Save(new StockAdjustmentFormVm
                    {
                        AdjustDate = DocDate, TypeCode = "IA",
                        Lines = { new StockAdjustmentLineVm { LineNo = 1, ProductCode = Product, Qty = 1m, UomCode = "PC", WhCode = Wh1, LocationCode = Loc1, Direction = -1 } },
                    }));
                }
                case "StockTransfer":
                {
                    var c = Make<StockTransferController>(sp);
                    return (c, () => c.Save(new StockTransferFormVm
                    {
                        TransferDate = DocDate, FromWhCode = Wh1, ToWhCode = Wh2,
                        Lines = { new StockTransferLineVm
                        {
                            LineNo = 1, ProductCode = Product, Qty = 3m, UomCode = "PC",
                            FromWhCode = Wh1, FromLocationCode = Loc1, ToWhCode = Wh2, ToLocationCode = Loc2,
                        } },
                    }));
                }
                case "OutsourceMaterial":
                {
                    var c = Make<OutsourceMaterialController>(sp);
                    return (c, () => c.Save(new OutsourceMaterialDocFormVm
                    {
                        IssueDate = DocDate, TypeCode = "OO", SupplierCode = Supplier,
                        Lines = { new OutsourceMaterialDocLineVm { LineNo = 1, ProductCode = Product, Qty = 2m, UomCode = "PC", WhCode = Wh1, LocationCode = Loc1 } },
                    }));
                }
                case "ReworkMaterial":
                {
                    var c = Make<ReworkMaterialController>(sp);
                    return (c, () => c.Save(new ReworkMaterialDocFormVm
                    {
                        IssueDate = DocDate, TypeCode = "RI", WorkCenterCode = Wc,
                        Lines = { new ReworkMaterialDocLineVm { LineNo = 1, ProductCode = Product, Qty = 2m, UomCode = "PC", WhCode = Wh1, LocationCode = Loc1 } },
                    }));
                }
                default: throw new ArgumentOutOfRangeException(nameof(docType));
            }
        }

        private static T Make<T>(IServiceProvider sp) where T : Controller
        {
            var c = ActivatorUtilities.CreateInstance<T>(sp);
            c.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = sp } };
            c.TempData = new TempDataDictionary(c.HttpContext, new NoopTempDataProvider());
            return c;
        }

        private static async Task<List<DocStatus>> StatusesAsync(ApplicationDbContext db, string docType) => docType switch
        {
            "LoanDoc"           => await db.LoanDocs.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.Status).ToListAsync(),
            "SampleDoc"         => await db.SampleDocs.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.Status).ToListAsync(),
            "ScrapDoc"          => await db.ScrapDocs.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.Status).ToListAsync(),
            "StockAdjustment"   => await db.StockAdjustments.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.Status).ToListAsync(),
            "StockTransfer"     => await db.StockTransfers.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.Status).ToListAsync(),
            "OutsourceMaterial" => await db.OutsourceMaterialDocs.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.Status).ToListAsync(),
            "ReworkMaterial"    => await db.ReworkMaterialDocs.IgnoreQueryFilters().Where(d => d.PlantId == Plant).Select(d => d.Status).ToListAsync(),
            _ => throw new ArgumentOutOfRangeException(nameof(docType)),
        };

        private async Task<int> CountMovementsAsync()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            return await db.StockMovements.IgnoreQueryFilters().CountAsync(m => m.PlantId == Plant);
        }

        // ─────────────────────── 基礎建設 ───────────────────────

        private void SetSimplified(string? value)
        {
            using var scope = _factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<ISystemParamService>()
                .SetAsync(ProjectZSystemParamKeys.InvSimplifiedMode, value).GetAwaiter().GetResult();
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
                { CategoryCode = Category, CategoryName = "存檔即核准整測料", CostMethod = CostMethod.MovingAverage });

            db.Companies.Add(new Company { CompanyCode = Customer, CompanyName = "存檔即核准整測客戶", IsCustomer = true, IsActive = true });
            db.Companies.Add(new Company { CompanyCode = Supplier, CompanyName = "存檔即核准整測廠商", IsSupplier = true, IsActive = true });
            db.Products.Add(new Product { ProductCode = Product, ProductName = "存檔即核准整測品", StockUom = "PC", CategoryCode = Category });
            db.Warehouses.Add(new Warehouse { WhCode = Wh1, WhName = "存檔即核准整測倉一", PlantId = Plant, WarehouseType = WarehouseType.Raw });
            db.Warehouses.Add(new Warehouse { WhCode = Wh2, WhName = "存檔即核准整測倉二", PlantId = Plant, WarehouseType = WarehouseType.Raw });
            db.StorageLocations.Add(new StorageLocation { WhCode = Wh1, LocationCode = Loc1, LocationName = "存檔即核准整測儲位一" });
            db.StorageLocations.Add(new StorageLocation { WhCode = Wh2, LocationCode = Loc2, LocationName = "存檔即核准整測儲位二" });
            db.Set<WorkCenter>().Add(new WorkCenter
            {
                WorkCenterCode = Wc, WorkCenterName = "存檔即核准整測工作中心",
                StandardLaborCost = 0m, MachineHourlyRate = 0m, IsProductionLine = false, PlantId = Plant,
            });
            db.Inventories.Add(new Inventory
            {
                PlantId = Plant, ProductCode = Product, LocationCode = Loc1, LotNo = "",
                QtyOnHand = 100m, UnitCost = 5m,
            });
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

            db.RemoveRange(db.LoanDocs.IgnoreQueryFilters().Include(d => d.Lines).Where(d => d.PlantId == Plant).ToList());
            db.RemoveRange(db.SampleDocs.IgnoreQueryFilters().Include(d => d.Lines).Where(d => d.PlantId == Plant).ToList());
            db.RemoveRange(db.ScrapDocs.IgnoreQueryFilters().Include(d => d.Lines).Where(d => d.PlantId == Plant).ToList());
            db.RemoveRange(db.StockAdjustments.IgnoreQueryFilters().Include(d => d.Lines).Where(d => d.PlantId == Plant).ToList());
            db.RemoveRange(db.StockTransfers.IgnoreQueryFilters().Include(d => d.Lines).Where(d => d.PlantId == Plant).ToList());
            db.RemoveRange(db.OutsourceMaterialDocs.IgnoreQueryFilters().Include(d => d.Lines).Where(d => d.PlantId == Plant).ToList());
            db.RemoveRange(db.ReworkMaterialDocs.IgnoreQueryFilters().Include(d => d.Lines).Where(d => d.PlantId == Plant).ToList());
            db.SaveChanges();

            db.StockMovements.IgnoreQueryFilters().Where(m => m.PlantId == Plant).ExecuteDelete();
            db.InventoryReservations.IgnoreQueryFilters().Where(r => r.PlantId == Plant).ExecuteDelete();
            db.Inventories.IgnoreQueryFilters().Where(i => i.PlantId == Plant).ExecuteDelete();
            db.AccountingPeriods.IgnoreQueryFilters().Where(p => p.PeriodId == PeriodId).ExecuteDelete();

            db.StorageLocations.Where(l => l.WhCode == Wh1 || l.WhCode == Wh2).ExecuteDelete();
            db.Warehouses.IgnoreQueryFilters().Where(w => w.PlantId == Plant).ExecuteDelete();
            db.Set<WorkCenter>().IgnoreQueryFilters().Where(w => w.WorkCenterCode == Wc).ExecuteDelete();
            db.RemoveRange(db.Companies.IgnoreQueryFilters().Where(c => c.CompanyCode == Customer || c.CompanyCode == Supplier).ToList());
            db.RemoveRange(db.Products.IgnoreQueryFilters().Where(p => p.ProductCode == Product).ToList());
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
