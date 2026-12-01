using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// 發料方式的三層 fallback（mfg-domain.md §17，2026-11-19 補齊中、下兩層）：
    /// 途程工序用料（RoutingBom.IssueMethod）→ 品號預設（Product.DefaultIssueMethod）
    /// → 廠別參數 <c>mfg_default_issue_method</c> → Push。
    ///
    /// <para>原本只有兩層（工序用料 → 固定 Push），廠別參數已宣告卻無人讀取。要大量改用後沖時只能逐筆改途程用料。</para>
    ///
    /// <para>⚠️ 委外工單的送外料不套用：委外工單不走完工入庫，後沖料永遠不會被扣——送外料一律靠委外發料單出去。</para>
    /// </summary>
    public static class IssueMethodDefaults
    {
        public static MaterialIssueMethod Resolve(
            MaterialIssueMethod? routingBom, MaterialIssueMethod? productDefault, string? plantDefault)
        {
            if (routingBom.HasValue) return routingBom.Value;
            if (productDefault.HasValue) return productDefault.Value;
            return Enum.TryParse<MaterialIssueMethod>(plantDefault?.Trim(), ignoreCase: true, out var p)
                   && Enum.IsDefined(p)
                ? p
                : MaterialIssueMethod.Push;
        }
    }
}
