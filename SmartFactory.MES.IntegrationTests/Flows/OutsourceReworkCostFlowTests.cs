using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.ACT;
using SmartFactory.MES.Modules.ACT.Services;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.FIN.Services;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.PUR.Controllers;
using SmartFactory.MES.Modules.PUR.Models;
using SmartFactory.MES.Modules.PUR.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.Flows
{
    /// <summary>
    /// 委外重工收回的成本（2026-11-19，比照廠內重工 2026-10-16 裁決「原值回庫、重工增量轉損失」）。
    ///
    /// 情境：100 個不良成品（帳面每個 55）以委外發料送回廠商重工，重工工單（Type＝Rework）委外，
    /// 收回 100 個，加工費每個 10。
    ///
    /// 原本：收回品單位成本＝55＋10＝65——重工加工費進了存貨，存貨被高估（IAS 2 異常耗損不得計入存貨）。
    /// 現在：單位成本回到 55（原值），加工費 1,000 借 5250 重工損失；2152 照常貸記、由應付沖平。
    ///
    /// 簡化模式（確認即過帳）與完整模式（上架才過帳）各走一次——兩條是不同的過帳呼叫點。
    /// </summary>
    [Collection("Integration")]
    public class OutsourceReworkCostFlowTests : FlowTestBase
    {
        protected override string Plant => "ZZORW";

        private const string Fg      = "FLOW-ORW-FG";
        private const string Batch   = "FLOW-ORW-PB";
        private const string Routing = "FLOW-ORW-RT";
        private const string Wo      = "FLOW-ORW-WO";
        private const string Opo     = "FLOW-ORW-OPO";
        private const string OoDoc   = "FLOW-ORW-OO";
        private const string Rcpt    = "FLOW-ORW-OR";

        private const decimal Qty = 100m, OrigUnit = 55m, Fee = 10m;

        private static readonly DateOnly StockDate = new(2097, 12, 1);
        private static readonly DateOnly IssueDate = new(2097, 12, 5);
        private static readonly DateOnly RecvDate  = new(2097, 12, 20);

        public OutsourceReworkCostFlowTests(TestWebApplicationFactory factory) : base(factory)
            => ResetAllAsync().GetAwaiter().GetResult();

        private async Task ResetAllAsync()
        {
            await ResetAsync((Fg, "委外重工成品"));
            using var scope = NewScope(out var db);
            await db.APInvoiceLines.IgnoreQueryFilters().Where(l => l.APInvoice!.PlantId == Plant).ExecuteDeleteAsync();
            await db.APInvoices.IgnoreQueryFilters().Where(i => i.PlantId == Plant).ExecuteDeleteAsync();
            await db.OutsourceReceipts.IgnoreQueryFilters().Where(r => r.PlantId == Plant).ExecuteDeleteAsync();
            await db.OutsourceMaterialDocs.IgnoreQueryFilters().Where(d => d.PlantId == Plant).ExecuteDeleteAsync();
            await db.OutsourcePurchaseOrderLines.IgnoreQueryFilters().Where(l => l.OutsourcePurchaseOrderId == Opo).ExecuteDeleteAsync();
            await db.OutsourcePurchaseOrders.IgnoreQueryFilters().Where(o => o.PlantId == Plant).ExecuteDeleteAsync();
            await db.WorkOrders.IgnoreQueryFilters().Where(w => w.WorkOrderId == Wo).ExecuteDeleteAsync();
            await db.ProductionBatches.IgnoreQueryFilters().Where(b => b.BatchId == Batch).ExecuteDeleteAsync();
            await db.RoutingOperations.IgnoreQueryFilters().Where(o => o.RoutingId == Routing).ExecuteDeleteAsync();
            await db.Routings.IgnoreQueryFilters().Where(r => r.RoutingId == Routing).ExecuteDeleteAsync();
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task 委外重工收回_原值回庫_加工費轉重工損失(bool simplified)
        {
            const decimal openVal = Qty * OrigUnit;   // 5,500
            const decimal feeVal  = Qty * Fee;        // 1,000

            await ArrangeReceiptAsync();

            await SetSimplifiedAsync(simplified ? "true" : null);
            try
            {
                await ConfirmReceiptAsync();
                if (!simplified)
                {
                    using var scope = NewScope(out var db);
                    var put = await NewWarehouse(scope, db).PutAway(new SmartFactory.MES.Modules.INV.Controllers.WarehouseApiController.PutAwayRequest
                    {
                        TypeCode = "OI", DocType = "OutsourceReceipt", DocNo = Rcpt, LineNo = 1,
                        WhCode = Wh, LocationCode = Loc, LotNo = "", Qty = Qty,
                    });
                    Assert.True(put is OkObjectResult, $"上架應成功：{(put as ObjectResult)?.Value}");
                }
            }
            finally { await SetSimplifiedAsync(null); }

            // ── ⑤ 驗證 ─────────────────────────────────────────────────────
            using (var scope = NewScope(out var db))
            {
                // 收回品只認原值，加工費沒有進存貨
                var fgInv = await db.Inventories.IgnoreQueryFilters().SingleAsync(i => i.PlantId == Plant && i.ProductCode == Fg);
                Assert.Equal(Qty, fgInv.QtyOnHand);
                Assert.Equal(OrigUnit, fgInv.UnitCost);

                await AssertEveryEntryBalancedAsync(db, Plant);
                var gl = await GlNetByAccountAsync(db, Plant);

                Assert.Equal(feeVal, Net(gl, StandardAccounts.ReworkLossCode));                 // 借 5250
                Assert.Equal(openVal, Net(gl, StandardAccounts.RawMaterialInventoryCode));      // 存貨科目＝期初，未被加工費墊高
                Assert.Equal(-openVal, Net(gl, StandardAccounts.GrIrAPClearingCode));           // 只剩期初進貨的暫估；收回那筆一借一貸沖平
                Assert.Equal(-feeVal, Net(gl, StandardAccounts.AccountsPayableCode));           // 應付照付加工費（扣款在 ERP）

                var ledger = (await db.Inventories.IgnoreQueryFilters().Where(i => i.PlantId == Plant)
                        .Select(i => new { i.QtyOnHand, i.UnitCost }).ToListAsync())
                    .Sum(i => i.QtyOnHand * i.UnitCost);
                Assert.Equal(Net(gl, StandardAccounts.RawMaterialInventoryCode), ledger);

                var audit = Svc<IDataAuditService>(scope);
                Assert.Empty(await audit.AuditOutsourceBalanceAsync(Plant));
                Assert.Empty(await audit.AuditJournalBalanceAsync(Plant));
            }
        }

        /// <summary>
        /// 完整模式上架時，加工費轉重工損失（借 5250）那筆分錄失敗：這次上架要整筆回滾。
        ///
        /// 修正前上架先自己開交易提交（庫存、異動、上架量都已寫入），加工費分錄才另一次存檔；
        /// 分錄失敗時成品已入庫、存貨含不含加工費取決於失敗點，而 5250 永遠缺一筆，且使用者看到 500。
        /// 現在加工費分錄與上架同一個交易：失敗就全部不算，回 400，可以重送。
        /// </summary>
        [Fact]
        public async Task 委外重工上架_加工費分錄失敗_上架整筆回滾()
        {
            await ArrangeReceiptAsync();
            await SetSimplifiedAsync(null);
            await ConfirmReceiptAsync();

            var fault = new FailOnReworkLossEntry();
            using (var app = Factory.WithWebHostBuilder(b =>
                       b.ConfigureServices(s => s.AddScoped<SmartFactory.MES.Data.IModuleSaveChangesInterceptor>(_ => fault))))
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<SmartFactory.MES.Data.ApplicationDbContext>();
                db.CurrentPlantId = Plant;
                db.CurrentRoleId  = RoleId;
                var put = await NewWarehouse(scope, db).PutAway(new SmartFactory.MES.Modules.INV.Controllers.WarehouseApiController.PutAwayRequest
                {
                    TypeCode = "OI", DocType = "OutsourceReceipt", DocNo = Rcpt, LineNo = 1,
                    WhCode = Wh, LocationCode = Loc, LotNo = "", Qty = Qty,
                });
                Assert.IsType<BadRequestObjectResult>(put);
            }
            Assert.True(fault.Fired, "故障沒有觸發——上架路徑沒有建加工費分錄，本測試沒驗到");

            using (var scope = NewScope(out var db))
            {
                var line = await db.OutsourceReceiptLines.IgnoreQueryFilters().AsNoTracking()
                    .SingleAsync(l => l.OutsourceReceiptId == Rcpt && l.LineNo == 1);
                Assert.Equal(0m, line.QtyPutAway);
                var rec = await db.OutsourceReceipts.IgnoreQueryFilters().AsNoTracking().SingleAsync(r => r.OutsourceReceiptId == Rcpt);
                Assert.Equal(DocStatus.Confirmed, rec.Status);
                Assert.False(await db.StockMovements.IgnoreQueryFilters().AnyAsync(m => m.PlantId == Plant && m.DocNo == Rcpt));
                Assert.Equal(0m, await db.Inventories.IgnoreQueryFilters()
                    .Where(i => i.PlantId == Plant && i.ProductCode == Fg).SumAsync(i => i.QtyOnHand));
                var gl = await GlNetByAccountAsync(db, Plant);
                Assert.Equal(0m, Net(gl, StandardAccounts.ReworkLossCode));
            }
        }

        /// <summary>加工費轉重工損失那筆分錄（含 5250 明細）要存檔時丟例外。</summary>
        private sealed class FailOnReworkLossEntry : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor,
            SmartFactory.MES.Data.IModuleSaveChangesInterceptor
        {
            public bool Fired;

            public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
                Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData,
                Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                if (eventData.Context?.ChangeTracker.Entries<SmartFactory.MES.Modules.ACT.Models.JournalLine>()
                        .Any(e => e.State == EntityState.Added && e.Entity.AccountCode == StandardAccounts.ReworkLossCode) == true)
                {
                    Fired = true;
                    throw new InvalidOperationException("injected: rework loss entry fails");
                }
                return ValueTask.FromResult(result);
            }
        }

        /// <summary>①–④：不良成品在庫 → 重工工單與委外採購單 → 委外發料送出 → 建立收貨單（草稿、已核准）。</summary>
        private async Task ArrangeReceiptAsync()
        {
            const decimal feeVal  = Qty * Fee;
            // ── ① 不良成品在庫（帳面 55）──────────────────────────────────────
            using (var scope = NewScope(out var db))
            {
                await Svc<IInventoryPostingService>(scope).PostLineDetailAsync(new PostLineDetailRequest
                {
                    PlantId = Plant, DocNo = "FLOW-ORW-OPEN", LineNo = 1,
                    ProductCode = Fg, LocationCode = Loc, LotNo = "",
                    Qty = Qty, TypeCode = "PI", TypeCategory = "Purchase",
                    MovementDate = StockDate, UomCode = Uom, StockUomCode = Uom, UnitPrice = OrigUnit,
                    UpdateQtyPutAwayAsync      = _ => Task.CompletedTask,
                    CheckAllLinesCompleteAsync = () => Task.FromResult(true),
                    SetDocPosted               = () => { },
                });
                // 完整模式要直接上架一般倉：免驗（否則只能先進待驗倉）
                (await db.Products.SingleAsync(p => p.ProductCode == Fg)).IqcExempt = true;
                await db.SaveChangesAsync();
            }

            // ── ② 委外的重工工單與委外採購單（重工不需要途程用料：結案批一次把送出去的原值掃回）──
            using (var scope = NewScope(out var db))
            {
                db.Routings.Add(new Routing { RoutingId = Routing, ProductCode = Fg, PlantId = Plant });
                db.RoutingOperations.Add(new RoutingOperation
                {
                    RoutingId = Routing, OperationSeq = 10, WorkCenterId = "FLOW-ORW-WC", TM_UNIT = 1m, UomCode = Uom,
                });
                db.ProductionBatches.Add(new ProductionBatch
                {
                    BatchId = Batch, MrpRunId = "FLOW-ORW-MRP", MrpRunLineSeq = 1,
                    ProductCode = Fg, Quantity = Qty, PlantId = Plant, CreatedByRoleId = RoleId,
                });
                db.WorkOrders.Add(new WorkOrder
                {
                    WorkOrderId = Wo, ProductionBatchId = Batch, ProductCode = Fg, RoutingId = Routing, Quantity = Qty,
                    Type = WorkOrderType.Rework, Status = WorkOrderStatus.Released, PlantId = Plant,
                    IsOutsource = true, OutsourceSupplierCode = Supplier,
                });
                db.OutsourcePurchaseOrders.Add(new OutsourcePurchaseOrder
                {
                    OutsourcePurchaseOrderId = Opo, SupplierCode = Supplier, OrderDate = IssueDate,
                    Status = OutsourcePoStatus.Confirmed, PlantId = Plant, CreatedByRoleId = RoleId,
                });
                db.OutsourcePurchaseOrderLines.Add(new OutsourcePurchaseOrderLine
                {
                    OutsourcePurchaseOrderId = Opo, LineNo = 1, SourceWorkOrderId = Wo,
                    OperationSeq = 10, ProductCode = Fg, Qty = Qty, UomCode = Uom,
                });
                await db.SaveChangesAsync();
            }

            // ── ③ 不良品以委外發料送回廠商（所有權未移轉，總帳不動）──────────────
            using (var scope = NewScope(out var db))
            {
                var oo = new OutsourceMaterialDoc
                {
                    OutsourceMaterialDocId = OoDoc, IssueDate = IssueDate, TypeCode = "OO", TypeCategory = "Outsource",
                    SupplierCode = Supplier, WorkOrderCode = Wo, OutsourcePurchaseOrderId = Opo,
                    PlantId = Plant, CreatedByRoleId = RoleId,
                };
                db.OutsourceMaterialDocs.Add(oo);
                await db.SaveChangesAsync();
                await Svc<IInventoryPostingService>(scope).PostDocSimplifiedAsync(new PostDocSimplifiedRequest
                {
                    PlantId = Plant, DocNo = OoDoc, MovementDate = IssueDate,
                    TypeCode = "OO", TypeCategory = "Outsource", CreatedBy = UserId,
                    Lines = new List<SimplifiedPostLine>
                    {
                        new() { LineNo = 1, ProductCode = Fg, WhCode = Wh, LocationCode = Loc, LotNo = "",
                                Qty = Qty, UomCode = Uom, SetQtyPutAway = _ => { } },
                    },
                    SetDocPosted = () => oo.Status = DocStatus.Posted,
                });
                await db.SaveChangesAsync();
            }

            // ── ④ 收回（全數＝結案批）────────────────────────────────────────
            using (var scope = NewScope(out var db))
            {
                var rec = new OutsourceReceipt
                {
                    OutsourceReceiptId = Rcpt, OutsourcePurchaseOrderId = Opo, SupplierCode = Supplier,
                    ReceiptDate = RecvDate, CreatedBy = UserId, ExchangeRate = 1m, TypeCode = "OI", TypeCategory = "Purchase",
                    Status = DocStatus.Draft, ApprovalStatus = DocumentApprovalStatus.Approved,
                    PlantId = Plant, CreatedByRoleId = RoleId,
                };
                rec.Lines.Add(new OutsourceReceiptLine
                {
                    OutsourceReceiptId = Rcpt, LineNo = 1, OpoLineNo = 1, ProductCode = Fg,
                    ReceiptQty = Qty, StockQty = Qty, UomCode = Uom, StockUomCode = Uom, UnitCost = Fee,
                    LineAmount = feeVal, TotalAmount = feeVal, AmountLocal = feeVal, ExchangeRate = 1m,
                    WhCode = Wh, LocationCode = Loc,
                });
                db.OutsourceReceipts.Add(rec);
                await db.SaveChangesAsync();
            }
        }

        private async Task ConfirmReceiptAsync()
        {
            using (var scope = NewScope(out var db))
            {
                var json = Assert.IsType<JsonResult>(await NewReceiptController(scope, db).Confirm(Rcpt));
                var ok = json.Value!.GetType().GetProperty("success")?.GetValue(json.Value);
                var msg = json.Value.GetType().GetProperty("message")?.GetValue(json.Value);
                Assert.True(Equals(ok, true), $"委外收貨確認應成功：{msg}");
            }
        }

        private async Task SetSimplifiedAsync(string? value)
        {
            using var scope = NewScope(out _);
            await Svc<ISystemParamService>(scope).SetAsync(ProjectZSystemParamKeys.InvSimplifiedMode, value);
        }

        private SmartFactory.MES.Modules.INV.Controllers.WarehouseApiController NewWarehouse(IServiceScope scope, SmartFactory.MES.Data.ApplicationDbContext db)
        {
            var sp = new TestControllerServices(scope.ServiceProvider, db, Plant, RoleId);
            return new SmartFactory.MES.Modules.INV.Controllers.WarehouseApiController(
                db, sp.GetRequiredService<IUserContext>(), sp.GetRequiredService<IInventoryPostingService>(),
                sp.GetRequiredService<IInventoryService>(), sp.GetRequiredService<IPermissionService>(),
                sp.GetRequiredService<IUomService>(), sp.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>(),
                sp.GetRequiredService<IAPInvoiceService>(), sp.GetRequiredService<IARInvoiceService>(),
                sp.GetRequiredService<IJournalEntryService>(), sp.GetRequiredService<IARCreditNoteService>(),
                sp.GetRequiredService<IAPDebitNoteService>(), sp.GetRequiredService<IInventoryReservationService>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = sp } },
            };
        }

        private OutsourceReceiptController NewReceiptController(IServiceScope scope, SmartFactory.MES.Data.ApplicationDbContext db)
        {
            var sp = new TestControllerServices(scope.ServiceProvider, db, Plant, RoleId);
            return new OutsourceReceiptController(
                db, sp.GetRequiredService<IUserContext>(), sp.GetRequiredService<IPermissionService>(),
                sp.GetRequiredService<IDateTimeService>(), sp.GetRequiredService<IApprovalService>(),
                sp.GetRequiredService<IDocNumberService>(), sp.GetRequiredService<IInventoryPostingService>(),
                sp.GetRequiredService<IPlantParamService>(), sp.GetRequiredService<IUomService>(),
                sp.GetRequiredService<ICurrencyService>(), sp.GetRequiredService<IAPInvoiceService>(),
                sp.GetRequiredService<IExportService>(), sp.GetRequiredService<IInventoryReservationService>(),
                sp.GetRequiredService<IOutsourceReceiptSettlementService>(), sp.GetRequiredService<IJournalEntryService>(),
                sp.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>())
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = sp } },
            };
        }
    }
}
