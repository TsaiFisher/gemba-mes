using SmartFactory.MES.Modules.INV.Services.LotTrace;

namespace SmartFactory.MES.Tests.INV.LotTrace
{
    /// <summary>
    /// 記憶體中的異動來源：走訪的單元測試用（不放進產品組件）。記錄每次查詢，讓測試能檢查「每層一次批次查詢」（D8）。
    /// </summary>
    public sealed class InMemoryTraceMovementSource : ITraceMovementSource
    {
        private readonly IReadOnlyList<TraceMovement> _all;
        private readonly List<string> _calls = new();
        public InMemoryTraceMovementSource(IEnumerable<TraceMovement> movements) => _all = movements.ToList();

        /// <summary>依序記下每次呼叫的種類（Lots／WorkOrders／TransferDocs）與鍵數。</summary>
        public IReadOnlyList<string> Calls => _calls;

        public Task<IReadOnlyList<TraceMovement>> ByLotsAsync(IReadOnlyCollection<TraceLotKey> lots, CancellationToken ct)
        {
            _calls.Add($"Lots:{lots.Count}");
            var set = lots.ToHashSet();
            return Task.FromResult<IReadOnlyList<TraceMovement>>(_all.Where(m => set.Contains(m.Lot)).ToList());
        }

        public Task<IReadOnlyList<TraceMovement>> ByWorkOrdersAsync(IReadOnlyCollection<TraceWorkOrderKey> workOrders, CancellationToken ct)
        {
            _calls.Add($"WorkOrders:{workOrders.Count}");
            var set = workOrders.ToHashSet();
            return Task.FromResult<IReadOnlyList<TraceMovement>>(
                _all.Where(m => m.WorkOrderId != null && set.Contains(new TraceWorkOrderKey(m.PlantId, m.WorkOrderId))).ToList());
        }

        public Task<IReadOnlyList<TraceMovement>> ByTransferDocsAsync(IReadOnlyCollection<string> docNos, CancellationToken ct)
        {
            _calls.Add($"TransferDocs:{docNos.Count}");
            var set = docNos.ToHashSet();
            return Task.FromResult<IReadOnlyList<TraceMovement>>(
                _all.Where(m => set.Contains(m.DocNo) && LotTraceRules.IsTransfer(m)).ToList());
        }
    }
}
