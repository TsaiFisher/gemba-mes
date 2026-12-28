using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// 排程輸入快照：讀取段一次從資料庫撈齊、之後規劃段只讀它（delivery-whatif-b3.md D1）。
    ///
    /// <para><b>規劃段不得修改快照</b>——工單、工序、派工是 AsNoTracking 讀出的實體，規劃段的
    /// 每張派工狀態另存在 <see cref="SchedulePlan.Dispatches"/>。交期試算（B3）在同一份快照上
    /// 改輸入、重複規劃很多次，快照被改過一次，之後每次試算的起點就都不一樣了。</para>
    /// </summary>
    public sealed record ScheduleSnapshot(
        string PlantId,
        DateTime Today,
        // 開始讀資料的時刻（見 ScheduleFreshness）。
        DateTime DataAsOf,
        DateOnly WindowFrom,
        DateOnly WindowTo,
        long CalendarFingerprint,
        CalendarContext Calendar,
        // 已投產／生產中、未送審中、未被退回的工單（含工序與派工）。
        IReadOnlyList<WorkOrder> WorkOrders,
        IReadOnlyDictionary<string, int> BatchPriority,
        // 可排程的機台（狀態已依系統參數過濾）。
        IReadOnlyList<WorkCenterMachine> Machines,
        IReadOnlyList<string> ProductionLineWcs,
        IReadOnlySet<string> LineRegisteredWcs,
        // 凍結派工（生產中家族）與其重估所需的 BOM 母子鏈、工序。
        IReadOnlyList<FrozenDispatchInput> FrozenInputs,
        IReadOnlyDictionary<string, string?> ParentOf,
        IReadOnlyDictionary<(string WorkOrderId, int OperationSeq), WorkOrderOperation> FrozenOpMap);

    /// <summary>規劃後一張派工的狀態、機台與時段（快照中工單的每一張派工都有）。</summary>
    public readonly record struct PlannedDispatch(
        DispatchStatus Status, string? MachineCode, DateTime? ScheduledStart, DateTime? ScheduledEnd);

    /// <summary>本次（重新）配置到時段的派工。起訖已是 UTC（timestamptz）。</summary>
    public sealed record PlannedSlot(
        string DispatchId, string WorkOrderId, int OperationSeq, string? MachineCode, DateTime Start, DateTime End);

    /// <summary>排程前一張可（重）排派工的狀態、機台與起點（排程紀錄比對用）。</summary>
    public readonly record struct ScheduleSlotBefore(
        DispatchStatus Status, string? MachineCode, DateTime? Start, string WorkOrderId, int OperationSeq);

    /// <summary>規劃段的結果：純資料，寫回段照著寫，交期試算拿來比較。</summary>
    public sealed record SchedulePlan(
        // 本次配置到時段的派工，依配置順序。
        IReadOnlyList<PlannedSlot> Scheduled,
        // 本次排不進的派工（無可用機台或視窗內沒有產能）。
        IReadOnlyList<string> Skipped,
        // 凍結派工依未完成量重算後的計畫時段（UTC）。
        IReadOnlyDictionary<string, (DateTime Start, DateTime End)> FrozenNewSlots,
        // 凍結時界內保留原時段的已排派工。
        IReadOnlySet<string> Fenced,
        IReadOnlyDictionary<string, ScheduleSlotBefore> Before,
        // 快照中每張派工規劃後的狀態（未動到的保留原值）。
        IReadOnlyDictionary<string, PlannedDispatch> Dispatches);
}
