using Microsoft.EntityFrameworkCore;

namespace SmartFactory.MES.Modules._Shared
{
    /// <summary>
    /// 「呼叫端已開交易就併入，沒開才自開」。給會建分錄的服務方法用。
    ///
    /// <para><b>為什麼服務自己要管</b>：日記帳服務內部會 SaveChanges，這一次存檔會把 DbContext 上
    /// 已追蹤的變更一起提交；而 FIN 服務多半是「先存單據、再建分錄」兩次提交。呼叫端沒包交易時，
    /// 分錄那一步失敗就留下「已核准／已作廢，但沒有對應分錄」的單據（2026-11-24 查出：應收發票、
    /// 應付借項、應收貸項、付款、收款五個 Controller 都不開交易）。呼叫端除了 Controller 還有簽核同步、
    /// 進貨檢驗、倉庫 API——逐一補不完也守不住，故收在服務入口。</para>
    ///
    /// <para>已在交易中（例如進貨單確認已自開交易再呼叫應付認列）就不另開：PostgreSQL 不支援巢狀交易，
    /// 再 BeginTransaction 會直接拋例外；提交或回滾由外層決定。同一寫法原本散在
    /// WorkOrderReleaseService、SchedulingEngine、APInvoiceService.ReissueFromSourceAsync。</para>
    /// </summary>
    public static class AmbientTransaction
    {
        public static async Task<T> RunAsync<T>(DbContext db, Func<Task<T>> work, CancellationToken ct = default)
        {
            if (db.Database.CurrentTransaction != null) return await work();

            await using var tx = await db.Database.BeginTransactionAsync(ct);   // 例外時 DisposeAsync＝回滾
            var result = await work();
            await tx.CommitAsync(ct);
            return result;
        }

        public static Task RunAsync(DbContext db, Func<Task> work, CancellationToken ct = default)
            => RunAsync<bool>(db, async () => { await work(); return true; }, ct);
    }
}
