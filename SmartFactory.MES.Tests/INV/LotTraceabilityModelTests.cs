using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using SmartFactory.MES.Data;
using SmartFactory.MES.Migrations;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.PUR.Models;
using Xunit;

namespace SmartFactory.MES.Tests.INV
{
    /// <summary>
    /// 批號追溯地基第 1 步（lot-traceability-a1.md §5、§7 第 1 步）：模型、索引與 migration 內容。
    ///
    /// 這裡不連資料庫，守的是「設計寫成什麼樣」；資料庫裡實際長成什麼樣由
    /// 整合測試 <c>LotTraceabilitySchemaTests</c> 守。兩邊都要：模型對了但 migration 漏一句，
    /// 只有連真庫才看得到；反過來，migration 對了但有人改了模型設定，下一次產生 migration
    /// 會把索引默默拿掉，只有這裡看得到。
    /// </summary>
    public class LotTraceabilityModelTests
    {
        private static IModel BuildModel()
        {
            // 只建模型、不開連線：用 Npgsql 供應者才拿得到關聯式中繼資料（欄型別、部分索引條件）
            using var ctx = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseNpgsql("Host=localhost;Database=modelonly;Username=none;Password=none").Options);
            return ctx.GetService<IDesignTimeModel>().Model;
        }

        private static IProperty Prop<T>(IModel model, string name) =>
            model.FindEntityType(typeof(T))!.FindProperty(name)
            ?? throw new Xunit.Sdk.XunitException($"{typeof(T).Name} 沒有屬性 {name}");

        // ── 欄位 ────────────────────────────────────────────────────────────

        [Theory]
        [InlineData(nameof(StockMovement.WorkOrderId))]
        [InlineData(nameof(StockMovement.PartnerCode))]
        public void 異動的兩個追溯鍵_可為空_長度50(string name)
        {
            var p = Prop<StockMovement>(BuildModel(), name);
            // 可為空是裁決的直接結果：舊資料不回填（future-outlook-2027.md §9 #3），
            // 而且多數異動本來就不屬於工單、也沒有往來對象。改成必填會讓既有過帳全部失敗。
            Assert.True(p.IsNullable);
            Assert.Equal(50, p.GetMaxLength());
        }

        [Fact]
        public void 收貨明細的供應商批號_可為空_長度50_與我方批號同長()
        {
            var model = BuildModel();
            var supplierLot = Prop<GoodsReceiptLine>(model, nameof(GoodsReceiptLine.SupplierLotNo));
            var ourLot = Prop<GoodsReceiptLine>(model, nameof(GoodsReceiptLine.LotNo));
            Assert.True(supplierLot.IsNullable);   // 選填（lot-traceability-a1.md F5）
            Assert.Equal(ourLot.GetMaxLength(), supplierLot.GetMaxLength());
        }

        [Fact]
        public void 新建的異動_追溯鍵預設是空_不會被預設值偷偷填上()
        {
            // 預設值若是空字串，「沒填」與「填了空字串」分不出來，
            // 第 5 步的漏填守門（TRACE_KEY_MISSING）就只能靠 IS NULL OR = '' 兩種寫法並存。
            var sm = new StockMovement();
            Assert.Null(sm.WorkOrderId);
            Assert.Null(sm.PartnerCode);
            Assert.Null(new GoodsReceiptLine().SupplierLotNo);
        }

        // ── 索引 ────────────────────────────────────────────────────────────

        [Fact]
        public void 有以廠品號批號查異動的索引()
        {
            var entity = BuildModel().FindEntityType(typeof(StockMovement))!;
            Assert.Contains(entity.GetIndexes(), ix =>
                ix.Properties.Select(p => p.Name).SequenceEqual(
                    new[] { nameof(StockMovement.PlantId), nameof(StockMovement.ProductCode), nameof(StockMovement.LotNo) }));
        }

        [Fact]
        public void 工單索引是只收有值列的部分索引()
        {
            var entity = BuildModel().FindEntityType(typeof(StockMovement))!;
            var ix = Assert.Single(entity.GetIndexes(), ix =>
                ix.Properties.Count == 1 && ix.Properties[0].Name == nameof(StockMovement.WorkOrderId));
            Assert.Equal("\"WorkOrderId\" IS NOT NULL", ix.GetFilter());
        }

        // ── 系統參數寫入 SQL ────────────────────────────────────────────────

        [Fact]
        public void 起始時間寫入_鍵已存在就不動()
        {
            var sql = LotTraceabilitySeedSql.InsertTraceStartUtc;
            Assert.Contains($"'{ProjectZSystemParamKeys.TraceStartUtc}'", sql);
            // 改成 DO UPDATE 會在重跑時把起始時間往後移，已有追溯鍵的異動就被誤判成「起始以前」
            Assert.Contains("ON CONFLICT (\"Key\") DO NOTHING", sql);
            Assert.DoesNotContain("DO UPDATE", sql);
        }

        [Fact]
        public void 起始時間寫入_值是UTC的ISO8601格式()
        {
            var sql = LotTraceabilitySeedSql.InsertTraceStartUtc;
            Assert.Contains("now() AT TIME ZONE 'UTC'", sql);
            Assert.Contains("'YYYY-MM-DD\"T\"HH24:MI:SS\"Z\"'", sql);
        }

        [Fact]
        public void 起始時間移除_只刪這一個鍵()
        {
            var sql = LotTraceabilitySeedSql.DeleteTraceStartUtc;
            Assert.Contains($"WHERE \"Key\" = '{ProjectZSystemParamKeys.TraceStartUtc}'", sql);
        }

        // ── migration 內容 ─────────────────────────────────────────────────

        private static INV_LotTraceabilityKeys Migration() => new();

        [Fact]
        public void Migration_加三個可空欄位與兩個索引()
        {
            var up = Migration().UpOperations;

            var cols = up.OfType<AddColumnOperation>()
                .Select(c => (c.Table, c.Name, c.IsNullable, c.MaxLength))
                .OrderBy(c => c.Table).ThenBy(c => c.Name)
                .ToList();
            Assert.Equal(new[]
            {
                ("GoodsReceiptLines", "SupplierLotNo", true, (int?)50),
                ("StockMovements",    "PartnerCode",   true, (int?)50),
                ("StockMovements",    "WorkOrderId",   true, (int?)50),
            }, cols);

            var idx = up.OfType<CreateIndexOperation>().ToList();
            Assert.Equal(2, idx.Count);
            Assert.Contains(idx, i => i.Name == "IX_StockMovements_PlantId_ProductCode_LotNo");
            Assert.Contains(idx, i => i.Name == "IX_StockMovements_WorkOrderId" && i.Filter == "\"WorkOrderId\" IS NOT NULL");
        }

        [Fact]
        public void Migration_不回填舊資料_唯一的SQL是寫入起始時間()
        {
            // 釘住 future-outlook-2027.md §9 #3「不需要回填」：哪天有人在這支 migration 裡
            // 加一段 UPDATE StockMovements 去推估舊資料的工單，這支會紅，逼他先回頭改裁決與規格
            // （回填天生補不全，結果要能區分推定與確定，那是另一份設計）。
            var up = Migration().UpOperations;
            var sql = Assert.Single(up.OfType<SqlOperation>());
            Assert.Equal(LotTraceabilitySeedSql.InsertTraceStartUtc, sql.Sql);
            Assert.Empty(up.OfType<UpdateDataOperation>());
            Assert.Empty(up.OfType<InsertDataOperation>());
        }

        [Fact]
        public void Migration_Down_移除起始時間與全部新增結構()
        {
            var down = Migration().DownOperations;
            var sql = Assert.Single(down.OfType<SqlOperation>());
            Assert.Equal(LotTraceabilitySeedSql.DeleteTraceStartUtc, sql.Sql);
            Assert.Equal(3, down.OfType<DropColumnOperation>().Count());
            Assert.Equal(2, down.OfType<DropIndexOperation>().Count());
        }
    }
}
