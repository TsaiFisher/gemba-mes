using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules._Shared.ReferenceValidation;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.PUR.Models;
using Xunit;

namespace SmartFactory.MES.Tests.Shared;

/// <summary>
/// 引用來源單的檢查：單號要存在、要屬本廠（security-findings-20261226 #11）。
/// 走訪 <see cref="ReferenceRules"/> 裡每一條單據規則，新增規則時自動涵蓋。
/// </summary>
public class DocumentReferenceValidationTests : TestBase
{
    private const string Home = "P1", Foreign = "P2", Id = "SRC-1";

    /// <summary>每條單據規則；種類由另一個欄位決定的，每個種類各一列。</summary>
    public static TheoryData<string, string, string, ReferenceMaster> DocumentRules()
    {
        var data = new TheoryData<string, string, string, ReferenceMaster>();
        foreach (var r in ReferenceRules.Rules.Where(r => ReferenceValidator.IsDocument(r.Master)))
        {
            var kinds = r.Master switch
            {
                ReferenceMaster.SourceDocument => ReferenceValidator.SourceDocumentTypes.Select(t => (t.Key, t.Value)),
                ReferenceMaster.InventorySource => ReferenceValidator.InventorySourceDocuments.Select(t => (t.Key, t.Value)),
                _ => [("", r.Master)],
            };
            foreach (var (kind, document) in kinds) data.Add(r.Entity.Name, r.Property, kind, document);
        }
        return data;
    }

    private static ReferenceRule Rule(string entity, string property) =>
        ReferenceRules.Rules.Single(r => r.Entity.Name == entity && r.Property == property);

    /// <summary>種類名稱＝實體名稱；一種對多張表的逐張都要認得。</summary>
    private static string[] TablesOf(ReferenceMaster document) => document switch
    {
        ReferenceMaster.SalesOrInternalOrder => ["SalesOrder", "InternalOrder"],
        ReferenceMaster.AnyReceipt => ["GoodsReceipt", "OutsourceReceipt"],
        _ => [document.ToString()],
    };

    private EntityEntry AddNew(IEntityType type, string? key, string? plant)
    {
        var entity = Activator.CreateInstance(type.ClrType)!;
        if (entity is IPlantEntity p) p.PlantId = plant;
        var entry = _context.Entry(entity);
        if (key != null) entry.Property(type.FindPrimaryKey()!.Properties.Single().Name).CurrentValue = key;
        entry.State = EntityState.Added;
        return entry;
    }

    private async Task SeedSourceAsync(string table, string plant)
    {
        _context.CurrentPlantId = null;   // 建資料時不讓存檔自動填廠別
        AddNew(_context.Model.GetEntityTypes().Single(t => t.ClrType.Name == table), Id, plant);
        await _context.SaveChangesAsync();
        _context.ChangeTracker.Clear();
    }

    /// <summary>新增一列帶著來源單號的資料；明細列另外建單頭，廠別只寫在單頭上。</summary>
    private async Task AddReferencingRowAsync(ReferenceRule rule, string kind, string plant)
    {
        var type = _context.Model.FindEntityType(rule.Entity)!;
        if (rule.Master == ReferenceMaster.InventorySource && !await _context.InventoryTransactionTypes.AnyAsync(t => t.TypeCode == "ZZ-BACK"))
        {
            _context.InventoryTransactionTypes.AddRange(
                new InventoryTransactionType { TypeCode = "ZZ-OUT", TypeName = "o", TypeCategory = kind },
                new InventoryTransactionType { TypeCode = "ZZ-BACK", TypeName = "b", TypeCategory = kind, SourceTypeCode = "ZZ-OUT" });
            await _context.SaveChangesAsync();
        }
        EntityEntry? header = null;
        if (!typeof(IPlantEntity).IsAssignableFrom(rule.Entity))
        {
            var fk = type.GetForeignKeys().Single(k => k.PrincipalToDependent?.IsCollection == true && k.Properties[0].Name != rule.Property
                && typeof(IPlantEntity).IsAssignableFrom(k.PrincipalEntityType.ClrType));
            header = AddNew(fk.PrincipalEntityType, "HDR-1", plant);
            if (rule.Master == ReferenceMaster.InventorySource) header.Property("TypeCode").CurrentValue = "ZZ-BACK";
            var line = Activator.CreateInstance(rule.Entity)!;
            var e = _context.Entry(line);
            e.Property(fk.Properties[0].Name).CurrentValue = "HDR-1";
            Fill(e);
            e.State = EntityState.Added;
        }
        else
        {
            var e = AddNew(type, "ROW-1", plant);
            Fill(e);
        }

        void Fill(EntityEntry e)
        {
            e.Property(rule.Property).CurrentValue = Id;
            if (rule.TypeProperty != null) e.Property(rule.TypeProperty).CurrentValue = kind;
        }
    }

    private async Task<ReferenceProblem?> ProblemAsync(ReferenceRule rule)
    {
        var hits = (await ReferenceValidator.ValidateAsync(_context)).Where(v => v.Entity == rule.Entity.Name && v.Property == rule.Property).ToList();
        return hits.Count == 0 ? null : Assert.Single(hits).Problem;
    }

    [Theory, MemberData(nameof(DocumentRules))]
    public async Task 引用本廠的單通過_別廠或不存在的擋下(string entity, string property, string kind, ReferenceMaster document)
    {
        var rule = Rule(entity, property);
        foreach (var table in TablesOf(document))
            foreach (var (sourcePlant, expected) in new (string?, ReferenceProblem?)[]
                     { (Home, null), (Foreign, ReferenceProblem.OtherPlant), (null, ReferenceProblem.NotFound) })
            {
                await _context.Database.EnsureDeletedAsync();
                _context.ChangeTracker.Clear();
                if (sourcePlant != null) await SeedSourceAsync(table, sourcePlant);
                _context.CurrentPlantId = Home;
                await AddReferencingRowAsync(rule, kind, Home);

                Assert.Equal((table, sourcePlant, expected), (table, sourcePlant, await ProblemAsync(rule)));
            }
    }

    /// <summary>對照寫死在這裡：上面那支拿對照表自己來走訪，對照錯了它看不出來。</summary>
    [Fact]
    public void 種類對到哪一種單據()
    {
        static string Text(IEnumerable<KeyValuePair<string, ReferenceMaster>> map) => string.Join(" ", map.Select(t => $"{t.Key}={t.Value}").Order(StringComparer.Ordinal));

        Assert.Equal("Dispatch=Dispatch GoodsReceipt=AnyReceipt InspectionOrder=InspectionOrder OPO=OutsourcePurchaseOrder "
            + "OutsourcePurchaseOrder=OutsourcePurchaseOrder ProductionBatch=ProductionBatch ProductionReport=ProductionReport SalesOrder=SalesOrder WorkOrder=WorkOrder",
            Text(ReferenceValidator.SourceDocumentTypes));
        // 與過帳時沖銷來源量的分支一致（InventoryPostingService.UpdateSourceClearedQtyAsync）
        Assert.Equal("Adjustment=StockAdjustment Loan=LoanDoc Outsource=OutsourceMaterialDoc Purchase=GoodsReceipt Rework=ReworkMaterialDoc "
            + "Sample=SampleDoc Scrap=ScrapDoc Transfer=StockTransfer",
            Text(ReferenceValidator.InventorySourceDocuments));
    }

    [Fact]
    public async Task 明細列比單頭的廠別_不是操作者目前的廠別()
    {
        await SeedSourceAsync(nameof(PurchaseOrder), Foreign);
        _context.CurrentPlantId = Foreign;                 // 操作者切到 P2，但這張進貨單是 P1 的
        var rule = Rule(nameof(GoodsReceiptLine), nameof(GoodsReceiptLine.PurchaseOrderId));
        await AddReferencingRowAsync(rule, "", Home);

        Assert.Equal(ReferenceProblem.OtherPlant, await ProblemAsync(rule));
    }

    [Theory]
    [InlineData("Manual")]
    [InlineData("Other")]
    [InlineData("")]
    public async Task 種類不是系統會去查的單據_單號只是備註_不檢查(string kind)
    {
        _context.CurrentPlantId = Home;
        var rule = Rule(nameof(MaterialSlip), nameof(MaterialSlip.SourceDocId));
        await AddReferencingRowAsync(rule, kind, Home);

        Assert.Null(await ProblemAsync(rule));
    }

    [Fact]
    public async Task 庫存單的異動類別沒有來源類別_不檢查()
    {
        _context.CurrentPlantId = Home;
        var rule = Rule(nameof(LoanDocLine), nameof(LoanDocLine.SourceDocId));
        await AddReferencingRowAsync(rule, "Loan", Home);
        _context.ChangeTracker.Entries<LoanDoc>().Single().Entity.TypeCode = "ZZ-OUT";   // 借出本身，不是歸還

        Assert.Null(await ProblemAsync(rule));
    }

    [Fact]
    public async Task 同一次存檔新增的來源單_視為存在()
    {
        _context.CurrentPlantId = Home;
        var rule = Rule(nameof(GoodsReceiptLine), nameof(GoodsReceiptLine.PurchaseOrderId));
        AddNew(_context.Model.FindEntityType(typeof(PurchaseOrder))!, Id, null);
        await AddReferencingRowAsync(rule, "", Home);

        Assert.Null(await ProblemAsync(rule));
    }

    // ── 只驗有變更的值；種類改了，同一個單號就是另一張單 ────────────────────

    [Theory]
    [InlineData("WorkOrder", false)]   // 只改備註
    [InlineData("SalesOrder", true)]   // 單號沒變，種類改成訂單
    public async Task 修改時_單號沒變但種類變了_重新檢查(string newKind, bool blocked)
    {
        _context.CurrentPlantId = Home;
        _context.MaterialSlips.Add(new MaterialSlip { SlipId = "S1", SlipNo = "S1", PlantId = Home, SourceDocType = "WorkOrder", SourceDocId = "OLD" });
        await _context.SaveChangesAsync();   // 沒掛攔截器：模擬啟用前就有的資料
        var slip = _context.MaterialSlips.Single();
        slip.Remarks = "changed";
        slip.SourceDocType = newKind;

        Assert.Equal(blocked ? ReferenceProblem.NotFound : null, await ProblemAsync(Rule(nameof(MaterialSlip), nameof(MaterialSlip.SourceDocId))));
    }

    // ── 存檔前的核對與訊息 ─────────────────────────────────────────────────

    [Fact]
    public async Task 存檔前核對_別廠與不存在的訊息只差單號_不透露別廠有沒有這張單()
    {
        await SeedSourceAsync(nameof(PurchaseOrder), Foreign);
        _context.CurrentPlantId = Home;
        async Task<string> MessageAsync(string id) => (await Assert.ThrowsAsync<ReferenceValidationException>(
            () => ReferenceValidator.EnsureDocumentsAsync(_context, ReferenceMaster.PurchaseOrder, [id]))).Message;

        Assert.Equal((await MessageAsync("NO-SUCH")).Replace("NO-SUCH", Id), await MessageAsync(Id));
    }

    [Fact]
    public async Task 存檔前核對_本廠的單與空單號通過()
    {
        await SeedSourceAsync(nameof(PurchaseOrder), Home);
        _context.CurrentPlantId = Home;

        await ReferenceValidator.EnsureDocumentsAsync(_context, ReferenceMaster.PurchaseOrder, [Id, null, ""]);
        await ReferenceValidator.EnsureInventorySourceAsync(_context, "NoSuchCategory", "ANY");
    }

    // ── 既有資料盤點 ────────────────────────────────────────────────────────

    [Theory, MemberData(nameof(DocumentRules))]
    public async Task 盤點_既有的別廠引用列得出來_本廠的不列(string entity, string property, string kind, ReferenceMaster document)
    {
        var rule = Rule(entity, property);
        foreach (var sourcePlant in new[] { Home, Foreign })
        {
            await _context.Database.EnsureDeletedAsync();
            _context.ChangeTracker.Clear();
            await SeedSourceAsync(TablesOf(document)[0], sourcePlant);
            await AddReferencingRowAsync(rule, kind, Home);
            await _context.SaveChangesAsync();
            _context.ChangeTracker.Clear();

            var found = (await ReferenceValidator.AuditAsync(_context)).Where(f => f.Violation.Entity == entity && f.Violation.Property == property).ToList();

            if (sourcePlant == Home) Assert.Empty(found);
            else
            {
                var f = Assert.Single(found);
                Assert.Equal((ReferenceProblem.OtherPlant, Home, 1), (f.Violation.Problem, f.Plant, f.Count));
            }
        }
    }
}
