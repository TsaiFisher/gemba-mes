using SmartFactory.MES.Modules.INV.Services.LotTrace;
using Xunit;

namespace SmartFactory.MES.Tests.INV.LotTrace;

/// <summary>
/// lot-traceability-a1.md §6.3：哪些異動必須帶追溯鍵（D3 表的「必填」）。
/// 規則是「預設要、列舉豁免」——認不出來源的異動照類別要求，日後新增的入口漏帶鍵才抓得到。
/// </summary>
public class TraceKeyRequirementTests
{
    private static TraceSourceFacts Src(TraceSourceKind kind, bool hasWo = false) => new(kind, hasWo);

    [Theory]
    [InlineData("Purchase", true)]
    [InlineData("Sales", true)]
    [InlineData("Outsource", true)]
    [InlineData("Production", false)]
    [InlineData("Rework", false)]
    [InlineData("Scrap", false)]
    [InlineData("Transfer", false)]
    [InlineData("Adjustment", false)]
    [InlineData("Loan", false)]
    [InlineData("Sample", false)]
    [InlineData(null, false)]
    public void 往來對象_只有採購銷售委外三類必填(string? category, bool expected)
        => Assert.Equal(expected, TraceKeyRequirement.RequiresPartner(category));

    /// <summary>後沖、完工入庫不是任何單據表的列（單號是工單號或「工單號-BF」），也代表日後新增的入口。</summary>
    [Theory]
    [InlineData("Production")]
    [InlineData("Rework")]
    [InlineData("Outsource")]
    public void 工單_生產重工委外_認不出來源時預設必填(string category)
        => Assert.True(TraceKeyRequirement.RequiresWorkOrder(category, TraceSourceFacts.Unknown));

    [Theory]
    [InlineData("Production")]
    [InlineData("Rework")]
    [InlineData("Outsource")]
    public void 工單_發退料單有工單線索才必填(string category)
    {
        Assert.True(TraceKeyRequirement.RequiresWorkOrder(category, Src(TraceSourceKind.MaterialSlip, hasWo: true)));
        Assert.False(TraceKeyRequirement.RequiresWorkOrder(category, Src(TraceSourceKind.MaterialSlip, hasWo: false)));
    }

    [Fact]
    public void 工單_庫存委外發退料單有工單線索才必填()
    {
        Assert.True(TraceKeyRequirement.RequiresWorkOrder("Outsource", Src(TraceSourceKind.OutsourceMaterialDoc, hasWo: true)));
        Assert.False(TraceKeyRequirement.RequiresWorkOrder("Outsource", Src(TraceSourceKind.OutsourceMaterialDoc, hasWo: false)));
    }

    /// <summary>D3：INV 重工發退料單是追溯終點，單上即使手填了工單號也不帶。</summary>
    [Fact]
    public void 工單_INV重工發退料單一律不要求()
    {
        Assert.False(TraceKeyRequirement.RequiresWorkOrder("Rework", Src(TraceSourceKind.ReworkMaterialDoc, hasWo: true)));
        Assert.False(TraceKeyRequirement.RequiresWorkOrder("Rework", Src(TraceSourceKind.ReworkMaterialDoc, hasWo: false)));
    }

    [Fact]
    public void 工單_採購類只有委外收回與來源是委外採購單的收貨要()
    {
        Assert.True(TraceKeyRequirement.RequiresWorkOrder("Purchase", Src(TraceSourceKind.OutsourceReceipt, hasWo: true)));
        Assert.True(TraceKeyRequirement.RequiresWorkOrder("Purchase", Src(TraceSourceKind.GoodsReceipt, hasWo: true)));
        Assert.False(TraceKeyRequirement.RequiresWorkOrder("Purchase", Src(TraceSourceKind.GoodsReceipt, hasWo: false)));
        // 採購退貨、以及認不出來源的採購類異動：一般收退貨沒有工單
        Assert.False(TraceKeyRequirement.RequiresWorkOrder("Purchase", TraceSourceFacts.Unknown));
    }

    /// <summary>NCR 報廢只有製程檢驗才帶工單（條件式），由 NcrScrapTraceKeyTests 守，不在漏填稽核要求內。</summary>
    [Theory]
    [InlineData("Sales")]
    [InlineData("Scrap")]
    [InlineData("Transfer")]
    [InlineData("Adjustment")]
    [InlineData("Loan")]
    [InlineData("Sample")]
    [InlineData("InternalOrder")]
    [InlineData(null)]
    public void 工單_其餘類別不要求(string? category)
        => Assert.False(TraceKeyRequirement.RequiresWorkOrder(category, TraceSourceFacts.Unknown));

    /// <summary>
    /// 稽核先用 <see cref="TraceKeyRequirement.PartnerCategories"/>／<see cref="TraceKeyRequirement.WorkOrderDefaultCategories"/>
    /// （加上採購類的兩種來源）在資料庫預篩，再用純函式判定。預篩必須是規則的<b>超集合</b>：
    /// 規則說要、預篩卻沒撈，那筆就永遠不會被報，而且沒有任何訊號。
    /// </summary>
    [Fact]
    public void 資料庫預篩是規則的超集合()
    {
        var categories = new[] { "Production", "Rework", "Outsource", "Purchase", "Sales", "Scrap", "Transfer",
                                 "Adjustment", "Loan", "Sample", "InternalOrder", "SomethingNew", null };
        var sources = Enum.GetValues<TraceSourceKind>()
            .SelectMany(k => new[] { Src(k, true), Src(k, false) }).ToList();

        foreach (var c in categories)
        {
            Assert.Equal(TraceKeyRequirement.RequiresPartner(c),
                c != null && TraceKeyRequirement.PartnerCategories.Contains(c));
            foreach (var s in sources.Where(s => TraceKeyRequirement.RequiresWorkOrder(c, s)))
            {
                var prefiltered = c != null && (TraceKeyRequirement.WorkOrderDefaultCategories.Contains(c)
                    || (c == "Purchase" && s.Kind is TraceSourceKind.OutsourceReceipt
                        || c == "Purchase" && s.Kind is TraceSourceKind.GoodsReceipt && s.HasWorkOrderReference));
                Assert.True(prefiltered, $"類別 {c}、來源 {s} 規則要求工單，但資料庫預篩不會撈它");
            }
        }
    }
}
