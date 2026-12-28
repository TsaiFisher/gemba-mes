namespace SmartFactory.MES.Modules.INV.Services.LotTrace
{
    /// <summary>
    /// 異動來自哪一種單據。漏填稽核（<c>TRACE_KEY_MISSING</c>）只用它來<b>豁免</b>「本來就沒有工單可填」的來源，
    /// 認不出來的一律是 <see cref="Other"/>，照類別的預設規則要求——新增的過帳入口忘了帶鍵，第一筆正式資料就會被列出來。
    /// </summary>
    public enum TraceSourceKind
    {
        /// <summary>不在下列已知單據裡（後沖、完工入庫，以及日後新增的入口）。</summary>
        Other,
        /// <summary>MFG 工單發退料單（<c>MaterialSlip</c>）。</summary>
        MaterialSlip,
        /// <summary>INV 庫存委外發退料單（<c>OutsourceMaterialDoc</c>）。</summary>
        OutsourceMaterialDoc,
        /// <summary>INV 重工發退料單（<c>ReworkMaterialDoc</c>）：D3 定為追溯終點，不帶工單。</summary>
        ReworkMaterialDoc,
        /// <summary>PUR 委外收回（<c>OutsourceReceipt</c>）。</summary>
        OutsourceReceipt,
        /// <summary>PUR 採購收貨（<c>GoodsReceipt</c>）。</summary>
        GoodsReceipt,
    }

    /// <summary>
    /// 一筆異動的來源單據事實。<paramref name="HasWorkOrderReference"/>＝單據上有指向工單的線索
    /// （來源是工單或委外採購單、派工單、手填工單號）。有線索卻沒寫進鍵，代表接不回去（歧義或打錯），照樣要列出來。
    /// </summary>
    public readonly record struct TraceSourceFacts(TraceSourceKind Kind, bool HasWorkOrderReference)
    {
        public static readonly TraceSourceFacts Unknown = new(TraceSourceKind.Other, false);
    }

    /// <summary>
    /// lot-traceability-a1.md §6.3：哪些異動<b>必須</b>帶追溯鍵（D3 表的「必填」）。純函式，稽核與單元測試共用。
    ///
    /// <para><b>往來對象</b>：採購、銷售、委外三類一律要有——這三類的每一個寫入端單據上都有供應商／客戶／加工廠。</para>
    /// <para><b>工單</b>：生產、重工、委外三類預設要有，只豁免「來源單據本來就沒有工單」的情況
    /// （沒有來源的發退料單、沒有任何工單線索的委外發退料單、INV 重工發退料單）；
    /// 採購類預設不要，只有委外收回、以及來源是委外採購單的收貨要。
    /// 報廢只有製程檢驗的 NCR 才帶工單，屬於條件式，不在這裡要求（由 <c>NcrScrapTraceKeyTests</c> 守）。</para>
    ///
    /// <para>刻意用「預設要、列舉豁免」而不是「列舉要」：要求清單只會涵蓋寫規則當下已知的入口，
    /// 日後新增的入口忘了帶鍵時正好不在清單裡——那就是這條稽核存在的理由。</para>
    /// </summary>
    public static class TraceKeyRequirement
    {
        public const string Production = "Production";
        public const string Rework     = "Rework";
        public const string Outsource  = "Outsource";
        public const string Purchase   = "Purchase";
        public const string Sales      = "Sales";

        /// <summary>往來對象必填的類別。</summary>
        public static readonly IReadOnlyList<string> PartnerCategories = new[] { Purchase, Sales, Outsource };

        /// <summary>工單「預設」必填的類別（來源豁免另判）。採購類不在其中：只有特定來源才要，見 <see cref="RequiresWorkOrder"/>。</summary>
        public static readonly IReadOnlyList<string> WorkOrderDefaultCategories = new[] { Production, Rework, Outsource };

        /// <summary>這個類別的異動是否必須有往來對象（<c>PartnerCode</c>）。</summary>
        public static bool RequiresPartner(string? typeCategory) =>
            typeCategory != null && PartnerCategories.Contains(typeCategory);

        /// <summary>這個類別、這種來源的異動是否必須有工單（<c>WorkOrderId</c>）。</summary>
        public static bool RequiresWorkOrder(string? typeCategory, TraceSourceFacts source) => typeCategory switch
        {
            Production or Rework or Outsource => source.Kind switch
            {
                TraceSourceKind.ReworkMaterialDoc    => false,
                TraceSourceKind.MaterialSlip         => source.HasWorkOrderReference,
                TraceSourceKind.OutsourceMaterialDoc => source.HasWorkOrderReference,
                _                                    => true,
            },
            Purchase => source.Kind switch
            {
                TraceSourceKind.OutsourceReceipt => true,
                TraceSourceKind.GoodsReceipt     => source.HasWorkOrderReference,
                _                                => false,
            },
            _ => false,
        };
    }
}
