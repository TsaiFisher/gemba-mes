using System.Globalization;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules.INV.Services.LotTrace
{
    /// <summary>批號追溯（lot-traceability-a1.md F1／F2）。畫面、召回報表（第 6 步）與日後的手機摘要共用這一個入口。</summary>
    public interface ILotTraceService
    {
        /// <summary>
        /// 從一個批號往來源（反向）或去向（正向）走訪。
        /// 起點所在的廠必須是使用者有權限的廠，否則只回一個無權限邊界節點（D7）。
        /// </summary>
        Task<TraceGraph> TraceAsync(string plantId, string productCode, string lotNo, TraceDirection direction,
            int? maxDepth = null, CancellationToken ct = default);

        /// <summary>
        /// 「供應商＋供應商批號」起點（F5）：換成 <paramref name="plantId"/> 這一廠對到的所有我方批，以供應商為根合併正向走訪。
        /// 廠不在使用者有權限的廠、或一個我方批都對不到時回 <c>null</c>。
        /// </summary>
        Task<TraceGraph?> TraceSupplierLotAsync(string plantId, string supplierCode, string supplierLotNo,
            int? maxDepth = null, CancellationToken ct = default);
    }

    /// <summary>
    /// 把資料庫與使用者的條件接到純函式走訪 <see cref="LotTraceWalker"/>：
    /// 追溯起始時間取系統參數 <c>trace_start_utc</c>（D5），有權限的廠取 <see cref="IPlantSwitchService"/>
    /// （「可以切到哪些廠」的唯一判定來源；沒有登入者時是空集合＝全部不准，default-deny）。
    /// </summary>
    public sealed class LotTraceService : ILotTraceService
    {
        private readonly ApplicationDbContext _db;
        private readonly IUserContext _user;
        private readonly IPlantSwitchService _plants;
        private readonly ISystemParamService _params;

        public LotTraceService(ApplicationDbContext db, IUserContext user, IPlantSwitchService plants, ISystemParamService sysParams)
        {
            _db = db; _user = user; _plants = plants; _params = sysParams;
        }

        public async Task<TraceGraph> TraceAsync(string plantId, string productCode, string lotNo, TraceDirection direction,
            int? maxDepth = null, CancellationToken ct = default)
        {
            var start = new TraceLotKey((plantId ?? "").Trim(), (productCode ?? "").Trim(), (lotNo ?? "").Trim());
            var allowed = (await _plants.GetSwitchablePlantsAsync(_user.UserId)).Plants
                .Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            var traceStart = ParseTraceStart(await _params.GetAsync(ProjectZSystemParamKeys.TraceStartUtc));

            return await LotTraceWalker.WalkAsync(start, direction, traceStart, allowed,
                new EfTraceMovementSource(_db), maxDepth ?? LotTraceRules.DefaultMaxDepth, ct);
        }

        public async Task<TraceGraph?> TraceSupplierLotAsync(string plantId, string supplierCode, string supplierLotNo,
            int? maxDepth = null, CancellationToken ct = default)
        {
            var plant = (plantId ?? "").Trim();
            var allowed = (await _plants.GetSwitchablePlantsAsync(_user.UserId)).Plants
                .Select(p => p.Id).ToHashSet(StringComparer.Ordinal);
            if (!allowed.Contains(plant)) return null;

            var starts = await SupplierLotLookup.ResolveAsync(_db, plant, supplierCode, supplierLotNo, ct);
            if (starts.Count == 0) return null;
            var traceStart = ParseTraceStart(await _params.GetAsync(ProjectZSystemParamKeys.TraceStartUtc));
            return await LotTraceWalker.WalkFromSupplierAsync(SupplierLotLookup.Normalize(supplierCode)!, starts, traceStart, allowed,
                new EfTraceMovementSource(_db), maxDepth ?? LotTraceRules.DefaultMaxDepth, ct);
        }

        /// <summary>
        /// 解析追溯起始時間（UTC ISO 8601）。參數不存在或無法解析時回 <see cref="DateTime.MinValue"/>：
        /// 所有異動都納入，結果的 <see cref="TraceGraph.TraceStartUtc"/> 讓畫面顯示「未設定」，不擋查詢。
        /// migration 一定會寫入（ON CONFLICT DO NOTHING），走到這裡代表有人動過系統參數表。
        /// </summary>
        internal static DateTime ParseTraceStart(string? value) =>
            DateTime.TryParse(value, CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t)
                ? DateTime.SpecifyKind(t, DateTimeKind.Utc)
                : DateTime.MinValue;
    }
}
