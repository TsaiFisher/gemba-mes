using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.ACT;
using SmartFactory.MES.Modules.ACT.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.PUR.Models;
using SmartFactory.MES.Modules._Shared;

namespace SmartFactory.MES.Modules.PUR.Services
{
    /// <summary>
    /// 委外重工收回的成本規則（2026-11-19，比照廠內重工 2026-10-16 裁決「原值回庫、重工增量轉損失」）。
    ///
    /// <para><b>判定</b>：收貨明細的委外採購單行來源工單是<b>重工工單</b>（<see cref="WorkOrderType.Rework"/>）。
    /// 不以委外重工單（<see cref="OutsourceRework"/>）判定——它連到採購單的欄位可後補，沒填就會靜默漏掉；
    /// 重工工單才是委外採購單一定有的來源。工序委外（加工費累計進工單、完工時由
    /// <c>ProductionCompletionService</c> 算重工損失）不走這裡，否則同一筆加工費會轉兩次損失。</para>
    ///
    /// <para><b>帳</b>：送出去的不良品原值（結算的在外原料）照常併回成品；<b>加工費不進存貨</b>，
    /// 改借 5250 重工損失、貸 2152 進貨暫估應付。2152 照常貸記，應付發票沖 2152 的邏輯完全不動。
    /// IAS 2：異常耗損（重工）不得計入存貨成本；原本收回品的單位成本含加工費，存貨被高估。</para>
    /// </summary>
    public static class OutsourceReworkCosting
    {
        /// <summary>本收貨單中屬於重工工單、且非工序委外的明細行號。</summary>
        public static async Task<HashSet<int>> ReworkLineNosAsync(
            ApplicationDbContext db, OutsourceReceipt rec, CancellationToken ct = default)
        {
            var opoLineNos = rec.Lines.Where(l => l.OpoLineNo.HasValue).Select(l => l.OpoLineNo!.Value).Distinct().ToList();
            if (opoLineNos.Count == 0 || string.IsNullOrEmpty(rec.OutsourcePurchaseOrderId)) return new HashSet<int>();

            var opoLines = await db.OutsourcePurchaseOrderLines.IgnoreQueryFilters().AsNoTracking()
                .Where(l => l.OutsourcePurchaseOrderId == rec.OutsourcePurchaseOrderId && opoLineNos.Contains(l.LineNo))
                .Select(l => new { l.LineNo, l.SourceWorkOrderId })
                .ToListAsync(ct);
            var woIds = opoLines.Select(l => l.SourceWorkOrderId).Distinct().ToList();
            var reworkWos = (await db.WorkOrders.IgnoreQueryFilters().AsNoTracking()
                    .Where(w => woIds.Contains(w.WorkOrderId) && w.Type == WorkOrderType.Rework)
                    .Select(w => w.WorkOrderId)
                    .ToListAsync(ct))
                .ToHashSet();
            var reworkOpoLines = opoLines.Where(l => reworkWos.Contains(l.SourceWorkOrderId)).Select(l => l.LineNo).ToHashSet();

            return rec.Lines
                .Where(l => l.OpoLineNo.HasValue && reworkOpoLines.Contains(l.OpoLineNo.Value))
                .Select(l => l.LineNo)
                .ToHashSet();
        }

        /// <summary>重工明細入庫的加工費（本幣）：與過帳引擎「單價 × 匯率 × 數量」同一算式。</summary>
        public static decimal FeeLocal(OutsourceReceiptLine line, decimal qty) =>
            Math.Round(line.UnitCost * (line.ExchangeRate == 0m ? 1m : line.ExchangeRate) * qty, 4, MidpointRounding.AwayFromZero);

        /// <summary>借 5250 重工損失／貸 2152 進貨暫估應付。金額 ≤ 0 不入帳。
        /// 呼叫端已開交易（委外收貨確認）就併入；沒開才自開（見 <see cref="AmbientTransaction"/>）。</summary>
        public static Task PostFeeAsReworkLossAsync(
            ApplicationDbContext db, IJournalEntryService journal, OutsourceReceipt rec, decimal feeLocal, CancellationToken ct = default)
        {
            if (feeLocal <= 0m) return Task.CompletedTask;
            return AmbientTransaction.RunAsync(db, () => journal.CreateAutoEntryAsync(
                "INV", rec.OutsourceReceiptId, rec.ReceiptDate, rec.PlantId ?? "",
                new List<JournalLineRequest>
                {
                    new(StandardAccounts.ReworkLossCode, StandardAccounts.ReworkLossName, feeLocal, 0m),
                    new(StandardAccounts.GrIrAPClearingCode, StandardAccounts.GrIrAPClearingName, 0m, feeLocal),
                },
                description: "委外重工加工費轉重工損失", ct: ct), ct);
        }
    }
}
