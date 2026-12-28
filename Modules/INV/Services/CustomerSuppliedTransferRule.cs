using SmartFactory.MES.Data;
using SmartFactory.MES.Modules._Shared;

namespace SmartFactory.MES.Modules.INV.Services
{
    /// <summary>
    /// 調撥的兩端必須同是客供倉，或同是計價的倉（2026-12-28 使用者裁決，security-findings-20261226 #10）。
    ///
    /// <para>客供倉不計價，而調撥沒有分錄：客供料調到一般倉會以自有料的均價計價，庫存明細帳多出總帳沒有的價值；
    /// 自有料調進客供倉則價值直接消失。兩種都讓存貨總帳對不起來、擋住關帳，而且沒有單據可以補。</para>
    ///
    /// <para>只由調撥單與跨廠調撥單呼叫，**不放進共用的過帳服務**：備料單、裝箱、品檢放行也走那支服務，
    /// 而客供料本來就要能備到產線去用。</para>
    /// </summary>
    public static class CustomerSuppliedTransferRule
    {
        public static async Task EnsureAsync(ApplicationDbContext db,
            IEnumerable<(string ProductCode, string? From, string? To)> lines, CancellationToken ct = default)
        {
            var customerSupplied = await new InventoryService(db).GetCustomerSuppliedLocationsAsync(ct);
            foreach (var (product, from, to) in lines)
                // 儲位還沒填的行不判斷：過帳時另有可用量檢查會擋
                if (!string.IsNullOrEmpty(from) && !string.IsNullOrEmpty(to)
                    && customerSupplied.Contains(from) != customerSupplied.Contains(to))
                    throw new InvalidOperationException(PzText.Get("Inv_CustomerSuppliedTransferBlockedFmt", product, from, to));
        }
    }
}
