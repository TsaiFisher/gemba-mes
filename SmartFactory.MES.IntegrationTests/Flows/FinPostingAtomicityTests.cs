using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.ACT.Models;
using SmartFactory.MES.Modules.FIN.Models;
using SmartFactory.MES.Modules.FIN.Services;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.PUR.Models;
using SmartFactory.MES.Modules.PUR.Services;
using SmartFactory.MES.Modules.PUR.ViewModels;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.Flows
{
    /// <summary>
    /// FIN 服務「先存單據、再建分錄」要是一筆交易（2026-11-24）。
    ///
    /// <para>應付發票作廢原本是：狀態改作廢 → SaveChanges（提交）→ 建回沖分錄（日記帳服務再 SaveChanges）。
    /// 而應收發票、應付借項、應收貸項、付款、收款五個 Controller 都不開交易——回沖分錄那步失敗，
    /// 發票就停在「已作廢、但沒有回沖」，應付帳款與暫估應付從此對不上，而畫面只看到一個錯誤訊息。
    /// 修法收在服務入口（AmbientTransaction：呼叫端有交易就併入，沒有才自開）；這裡在真 PostgreSQL 上
    /// 讓回沖分錄的存檔失敗，斷言作廢整個沒發生。其餘 FIN 方法由 ServicePostingTransactionGuardTests 守寫法。</para>
    /// </summary>
    [Collection("Integration")]
    public class FinPostingAtomicityTests : FlowTestBase
    {
        protected override string Plant => "ZZFINTX";

        private const string Mat = "FLOW-FINTX-MAT";
        private const string Po  = "FLOW-FINTX-PO";

        private static readonly DateOnly OrderDate = new(2098, 9, 1);
        private static readonly DateOnly DealDate  = new(2098, 9, 10);

        private const decimal Qty = 100m, Price = 250m, TaxRate = 0.05m;
        private const decimal Net = Qty * Price;
        private const decimal Gross = Net + Net * TaxRate;

        public FinPostingAtomicityTests(TestWebApplicationFactory factory) : base(factory)
            => ResetAsync((Mat, "FIN 交易整測原料")).GetAwaiter().GetResult();

        [Fact]
        public async Task VoidApInvoice_ReversalJournalFails_InvoiceStaysUnvoided()
        {
            var grId = await SeedReceiptAsync();

            string apId;
            using (var scope = NewScope(out var db))
                apId = (await Svc<IAPInvoiceService>(scope).AccrueForReceivedQtyAsync(grId, 1, Qty)).APInvoiceId;

            APInvoiceStatus before;
            int journalsBefore;
            using (var scope = NewScope(out var db))
            {
                before = (await db.APInvoices.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.APInvoiceId == apId)).Status;
                journalsBefore = await db.JournalEntries.IgnoreQueryFilters().CountAsync(j => j.PlantId == Plant);
            }
            Assert.NotEqual(APInvoiceStatus.Void, before);

            var fault = new FailOnJournalFor(apId);
            using var app = Factory.WithWebHostBuilder(b =>
                b.ConfigureServices(s => s.AddScoped<IModuleSaveChangesInterceptor>(_ => fault)));
            using (var scope = app.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                db.CurrentPlantId = Plant;
                db.CurrentRoleId  = RoleId;
                await Assert.ThrowsAsync<InvalidOperationException>(
                    () => scope.ServiceProvider.GetRequiredService<IAPInvoiceService>().VoidAsync(apId));
            }
            Assert.True(fault.Fired, "回沖分錄沒有走到存檔——作廢流程變了，本測試沒驗到東西");

            using (var scope = NewScope(out var db))
            {
                var inv = await db.APInvoices.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.APInvoiceId == apId);
                Assert.Equal(before, inv.Status);   // 修正前：Void（已作廢、沒有回沖）
                Assert.Equal(journalsBefore, await db.JournalEntries.IgnoreQueryFilters().CountAsync(j => j.PlantId == Plant));
            }
        }

        /// <summary>這張發票的分錄要存檔時丟例外（只在作廢那一次，認列已在前面的 scope 做完）。</summary>
        private sealed class FailOnJournalFor(string sourceDocId) : SaveChangesInterceptor, IModuleSaveChangesInterceptor
        {
            public bool Fired;

            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                if (eventData.Context?.ChangeTracker.Entries<JournalEntry>()
                        .Any(e => e.State == EntityState.Added && e.Entity.SourceDocId == sourceDocId) == true)
                {
                    Fired = true;
                    throw new InvalidOperationException("injected: reversal journal fails");
                }
                return ValueTask.FromResult(result);
            }
        }

        private async Task<string> SeedReceiptAsync()
        {
            using (var scope = NewScope(out var db))
            {
                var po = new PurchaseOrder
                {
                    PurchaseOrderId = Po, OrderDate = OrderDate, CreatedBy = UserId,
                    SupplierCode = Supplier, ApprovalStatus = DocumentApprovalStatus.Approved,
                    PlantId = Plant, CreatedByRoleId = RoleId,
                };
                po.Lines.Add(new PurchaseOrderLine
                {
                    PurchaseOrderId = Po, LineNo = 1, ProductCode = Mat,
                    OrderQty = Qty, UomCode = Uom, UnitPrice = Price, TaxRate = TaxRate,
                });
                db.PurchaseOrders.Add(po);
                await db.SaveChangesAsync();
            }

            string grId;
            using (var scope = NewScope(out var db))
            {
                var gr = await Svc<IPurchaseService>(scope).CreateGoodsReceiptAsync(new GoodsReceiptFormVm
                {
                    ReceiptDate = DealDate, CreatedBy = UserId, SupplierCode = Supplier,
                    Lines =
                    [
                        new GoodsReceiptLineVm
                        {
                            LineNo = 1, PurchaseOrderId = Po, PoLineNo = 1, ProductCode = Mat,
                            ReceiptQty = Qty, StockQty = Qty,
                            UomCode = Uom, StockUomCode = Uom, UnitPrice = Price,
                            TaxRate = TaxRate, LineAmount = Net, TotalAmount = Gross,
                        }
                    ],
                }, UserId, Plant);
                grId = gr.GoodsReceiptId;
            }

            using (var scope = NewScope(out var db))
            {
                var gr = await db.GoodsReceipts.IgnoreQueryFilters()
                    .Include(g => g.Lines).SingleAsync(g => g.GoodsReceiptId == grId);
                var line = gr.Lines.Single();

                await Svc<IInventoryPostingService>(scope).PostLineDetailAsync(new PostLineDetailRequest
                {
                    PlantId = Plant, DocNo = grId, LineNo = line.LineNo,
                    ProductCode = Mat, LocationCode = Loc, LotNo = "",
                    Qty = line.StockQty, TypeCode = "PI", TypeCategory = "Purchase", PartnerCode = Supplier,
                    MovementDate = DealDate, UomCode = Uom, StockUomCode = Uom, UnitPrice = Price,
                    UpdateQtyPutAwayAsync      = q => { line.QtyPutAway = q; return Task.CompletedTask; },
                    CheckAllLinesCompleteAsync = () => Task.FromResult(true),
                    SetDocPosted               = () => gr.Status = DocStatus.Posted,
                });
                await db.SaveChangesAsync();
            }

            return grId;
        }

    }
}
