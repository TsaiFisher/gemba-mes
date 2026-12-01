using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    /// <summary>
    /// 下工（ProductionSession Closed）時累計實際人工/機台成本（mfg-domain.md §16.3）。
    /// Web（DispatchController）與 Mobile（MobileMfgController）共用同一份邏輯，
    /// 避免各自實作日後改一邊漏一邊。
    /// </summary>
    public interface IProductionCostAccrualService
    {
        /// <summary>
        /// <paramref name="closedSession"/> 需已設好 <c>EndAt</c>/<c>Status=Closed</c>（尚未 SaveChanges 皆可），
        /// 呼叫端仍須自行 SaveChangesAsync。
        /// </summary>
        Task AccrueOnSessionStopAsync(ProductionSession closedSession);

        /// <summary>
        /// 關閉派工上仍開著的上工（以 <paramref name="endAt"/> 為下工時間，早於上工時刻者以上工時刻計），逐筆入帳。
        /// 用於報工報滿、派工自動結案時（2026-11-23）：否則作業員沒按下工，上工會一直開著，
        /// 下一道工序開工被一人多機守門擋下、與下一段上工重疊而切走人工時數。
        /// 已在記憶體中關閉（尚未 SaveChanges）的不再處理；呼叫端負責 SaveChanges。回傳關閉筆數。
        /// </summary>
        Task<int> CloseOpenSessionsAsync(Dispatch dispatch, DateTime endAt);

        /// <summary>
        /// 這段上工分到的人工小時數（一人多機時與同一作業員重疊的上工平分，見 <see cref="LaborTimeAllocator"/>）。
        /// 沒有作業員的舊紀錄回傳 EndAt − StartAt。
        /// </summary>
        Task<decimal> AllocatedLaborHoursAsync(ProductionSession session);

        /// <summary>
        /// 作業員在 [from, to) 內的已關閉上工重新分攤人工時數，差額記回各工單實際人工成本。
        /// 用於上工起訖事後被修正（殭屍上工審核）時；呼叫端負責 SaveChanges。
        /// </summary>
        Task ReallocateOperatorLaborAsync(string operatorId, DateTime from, DateTime to);

        /// <summary>
        /// 備料完成（ProductionSetup 全數 Closed）時累計準備工時成本：
        /// <list type="bullet">
        /// <item>人工：<b>逐人</b>各自的備料時長 × WorkCenter.StandardLaborCost —— 備料人員與生產人員
        /// 可能不同人，這段人工原本完全沒入帳。</item>
        /// <item>製造費用：依「最早開始備料 → 完成」的<b>時間窗結算一次</b>，不隨備料人數疊加
        /// （與下工 overhead 防灌水同一原則）。</item>
        /// </list>
        /// <paramref name="closedSetups"/> 需已設好 <c>SetupEndAt</c>（尚未 SaveChanges 皆可），
        /// 呼叫端仍須自行 SaveChangesAsync。
        /// </summary>
        Task AccrueOnSetupDoneAsync(IReadOnlyList<ProductionSetup> closedSetups, Dispatch dispatch);
    }
}
