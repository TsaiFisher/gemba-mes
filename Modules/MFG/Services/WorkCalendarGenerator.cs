using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Models;

namespace SmartFactory.MES.Modules.MFG.Services
{
    public enum WorkCalendarGenerateStatus { Done, NoShiftGroup, ShiftGroupEmpty }

    public sealed record WorkCalendarGenerateResult(WorkCalendarGenerateStatus Status, int Inserted)
    {
        public bool Ok => Status == WorkCalendarGenerateStatus.Done;
    }

    /// <summary>機台範疇解析的結果：成功時帶出正規化後的工作中心與機台；失敗時帶錯誤代碼與機台所屬的工作中心。</summary>
    public sealed record WorkCalendarScope(
        string? WorkCenterId, string? MachineCode, string? ErrorKey = null, IReadOnlyList<string>? MachineWorkCenters = null)
    {
        public bool Ok => ErrorKey == null;
        public const string MachineUnknown        = "WorkCalendar_MachineUnknownFmt";
        public const string MachineAmbiguous      = "WorkCalendar_MachineAmbiguousFmt";
        public const string MachineNotInWorkCenter = "WorkCalendar_MachineNotInWorkCenterFmt";
    }

    /// <summary>
    /// 一台機台在某廠「只填機台、沒填工作中心」的工作日曆（表頭與時段筆數、日期範圍）。
    /// <c>WorkCenterId</c>＝可補上的工作中心（機台在本廠只屬一個工作中心時）；null＝查無機台或屬於多個工作中心，要人處理。
    /// </summary>
    public sealed record MachineOnlyCalendar(
        string? PlantId, string MachineCode, int Headers, int Segments, DateOnly From, DateOnly To,
        string? WorkCenterId, IReadOnlyList<string> MachineWorkCenters);

    /// <summary>修補結果：補上工作中心的表頭與時段筆數、因同日已有完整範疇資料而刪掉的重複時段、留給人處理的表頭。</summary>
    public sealed record MachineScopeRepairResult(int HeadersMoved, int SegmentsMoved, int SegmentsDropped, int HeadersConflict, int Unresolved);

    /// <summary>
    /// 工作日曆展開（表頭 <see cref="WorkCalendar"/> 與可用時段 <see cref="WorkCalendarSegment"/>）。
    ///
    /// <para>2026-12-23 由 <c>WorkCalendarController.GenerateAsync</c> 原樣搬出：「補上工作中心」修補要在搬完列之後
    /// 依原本的加班重建時段，資料稽核也要共用機台範疇的判定，都叫不到控制器的私有方法。
    /// 邏輯沒有改，只多了 <c>insertHeaders</c>。</para>
    ///
    /// <para>查詢沿用呼叫端 DbContext 的全域過濾（廠別），與搬出前相同；廠別另以參數傳入（寫入用）。</para>
    /// </summary>
    public sealed class WorkCalendarGenerator
    {
        private readonly ApplicationDbContext _db;

        public WorkCalendarGenerator(ApplicationDbContext db) => _db = db;

        // 取某日排班所用的班別主檔（過濾空碼、查無者略過）
        private static List<Shift> ShiftsOf(ShiftGroupDay sgd, IReadOnlyDictionary<string, Shift> map)
        {
            var list = new List<Shift>();
            foreach (var c in new[] { sgd.Shift1Code, sgd.Shift2Code, sgd.Shift3Code, sgd.Shift4Code })
                if (!string.IsNullOrWhiteSpace(c) && map.TryGetValue(c.Trim(), out var sh)) list.Add(sh);
            return list;
        }


        /// <summary>
        /// 批次展開的本體。**原本抽成方法是為了讓編輯也能叫它**：
        /// 可用時段（<c>WorkCalendarSegment</c>）自 2026-08-26 起含加班（<c>TM_WKO</c>），
        /// 而加班時數是在工作日曆畫面上逐日改的——改完不重建時段，排程就吃不到那個改動，
        /// 而且**不會有任何錯誤訊息**：使用者把加班從 0 改成 2 小時、按存檔、成功，
        /// 然後排程結果一模一樣。權限檢查留在呼叫端（展開是 Create、編輯是 Update）。
        /// </summary>
        /// <param name="insertHeaders">
        /// false＝只重建時段、不補缺的表頭。編輯把某一列搬到別的範疇（日期、工作中心、機台）時，舊範疇只要重建時段：
        /// 補表頭會把剛搬走的那一天又在舊範疇長回來（2026-12-23 前就是如此）。
        /// </param>
        /// <param name="onlyDates">
        /// 非 null＝只重建（刪除並寫入）這幾天的時段、不補表頭；跨午夜接續仍逐日從月初算起。
        /// 新增單日用：整月重建會讓這個範疇整月都有自己的時段，蓋過較粗範疇（例如工作中心層）別天手調過的加班。
        /// </param>
        public async Task<WorkCalendarGenerateResult> GenerateAsync(
            string? plantId, int year, int? month, string? shiftGroupCode,
            string? workCenterId, string? machineCode, bool overwrite, bool insertHeaders = true,
            IReadOnlyCollection<DateOnly>? onlyDates = null)
        {
            var only = onlyDates?.ToList();
            if (only != null) insertHeaders = false;
            var wcId = string.IsNullOrWhiteSpace(workCenterId) ? null : workCenterId;
            var mcId = string.IsNullOrWhiteSpace(machineCode)  ? null : machineCode;

            // 班制未指定時 fallback：指定工作中心 → 該 WC 預設班制；否則 → 本廠預設班制（ShiftGroup.IsDefault）。
            // ShiftGroup / WorkCenter 皆為 IPlantEntity，查詢已自動限本廠。
            var effectiveGroup = string.IsNullOrWhiteSpace(shiftGroupCode) ? null : shiftGroupCode;
            if (effectiveGroup == null && wcId != null)
                effectiveGroup = await _db.Set<WorkCenter>()
                    .Where(w => w.WorkCenterCode == wcId)
                    .Select(w => w.ShiftGroupCode)
                    .FirstOrDefaultAsync();
            if (string.IsNullOrWhiteSpace(effectiveGroup))
                effectiveGroup = await _db.Set<ShiftGroup>()
                    .Where(g => g.IsDefault)
                    .Select(g => g.GroupCode)
                    .FirstOrDefaultAsync();
            if (string.IsNullOrWhiteSpace(effectiveGroup))
                return new WorkCalendarGenerateResult(WorkCalendarGenerateStatus.NoShiftGroup, 0);

            // 載入班制每日排班（含正班/加班工時）
            var shiftGroupDays = await _db.Set<ShiftGroupDay>()
                .Where(d => d.GroupCode == effectiveGroup)
                .ToListAsync();

            if (!shiftGroupDays.Any())
                return new WorkCalendarGenerateResult(WorkCalendarGenerateStatus.ShiftGroupEmpty, 0);

            // 建立每週各天的工時 Map（DayOfWeek 1=週一…7=週日）
            var dayMap = shiftGroupDays.ToDictionary(d => d.DayOfWeek);

            // 預載班制各日所用班別（供可用時段物化：StartTime/EndTime/Break）
            var shiftCodes = shiftGroupDays
                .SelectMany(sgd => new[] { sgd.Shift1Code, sgd.Shift2Code, sgd.Shift3Code, sgd.Shift4Code })
                .Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c!.Trim()).Distinct().ToList();
            var shiftMap = shiftCodes.Count == 0
                ? new Dictionary<string, Shift>()
                : await _db.Shifts.AsNoTracking()
                    .Where(s => shiftCodes.Contains(s.ShiftCode))
                    .ToDictionaryAsync(s => s.ShiftCode);

            // 決定展開範圍（月份可選，空白=整年）
            var monthStart = month.HasValue ? month.Value : 1;
            var monthEnd   = month.HasValue ? month.Value : 12;

            var rangeStart = new DateOnly(year, monthStart, 1);
            var rangeEnd   = new DateOnly(year, monthEnd, DateTime.DaysInMonth(year, monthEnd));

            // 去重/覆蓋鍵對齊唯一索引 (PlantId, WorkCenterId, MachineCode, Date)，不含 ShiftGroupCode。
            HashSet<DateOnly> existingKeys;
            var existingOvertime = new Dictionary<DateOnly, decimal>();
            if (overwrite)
            {
                // 重產即覆蓋：先刪除範圍內同範圍(廠/WC/機台)既有列，再全部重建（先存檔避免與重建撞唯一索引）
                var toDelete = await _db.Set<WorkCalendar>()
                    .Where(wc => wc.PlantId == plantId
                              && wc.Date >= rangeStart && wc.Date <= rangeEnd
                              && wc.WorkCenterId == wcId
                              && wc.MachineCode == mcId)
                    .ToListAsync();
                if (toDelete.Count > 0)
                {
                    _db.Set<WorkCalendar>().RemoveRange(toDelete);
                    await _db.SaveChangesAsync();
                }
                existingKeys = new HashSet<DateOnly>();
            }
            else
            {
                // 連 TM_WKO 一起撈：可用時段一律重建，而既有表頭列的加班時數可能被使用者
                // 在畫面上改過，重建時要以**現存的那個值**為準，不能拿班制的預設值蓋回去
                // ——否則使用者調過的加班會在下次批次展開時安靜地被還原。
                existingOvertime = (await _db.Set<WorkCalendar>()
                    .Where(wc => wc.PlantId == plantId
                              && wc.Date >= rangeStart && wc.Date <= rangeEnd
                              && wc.WorkCenterId == wcId
                              && wc.MachineCode == mcId)
                    .Select(wc => new { wc.Date, wc.TM_WKO })
                    .ToListAsync()).ToDictionary(x => x.Date, x => x.TM_WKO);
                existingKeys = existingOvertime.Keys.ToHashSet();
            }

            // 載入特殊日（假日 / 補班）
            var specialDays = await _db.Set<SpecialDay>()
                .Where(sd => sd.Date >= rangeStart && sd.Date <= rangeEnd)
                .ToListAsync();
            var specialDayMap = specialDays.ToDictionary(sd => sd.Date);

            // 可用時段（WorkCalendarSegment）一律就範圍/範疇重建（純班別衍生，物化供 Phase C 走步器）。
            var oldSegs = await _db.Set<WorkCalendarSegment>()
                .Where(s => s.PlantId == plantId && s.Date >= rangeStart && s.Date <= rangeEnd
                         && s.WorkCenterId == wcId && s.MachineCode == mcId
                         && (only == null || only.Contains(s.Date)))
                .ToListAsync();
            if (oldSegs.Count > 0)
            {
                _db.Set<WorkCalendarSegment>().RemoveRange(oldSegs);
                await _db.SaveChangesAsync();
            }

            var toInsert = new List<WorkCalendar>();
            var segInsert = new List<WorkCalendarSegment>();
            var emptyShifts = new List<Shift>();
            var carry = new List<WorkCalendarSegmentBuilder.Segment>();   // 跨午夜尾段，逐日串接

            for (var m = monthStart; m <= monthEnd; m++)
            {
                var daysInMonth = DateTime.DaysInMonth(year, m);
                for (var d = 1; d <= daysInMonth; d++)
                {
                    var date = new DateOnly(year, m, d);
                    // ISO DayOfWeek：1=週一…7=週日
                    var isoDow = ((int)date.DayOfWeek + 6) % 7 + 1;

                    // 決定當日適用排班（供工時與時段共用）
                    ShiftGroupDay? sgd = null;
                    bool isHoliday = false, weekendNoWork = false;
                    string? note = null;
                    if (specialDayMap.TryGetValue(date, out var sd))
                    {
                        if (sd.DayType == "Holiday") { isHoliday = true; note = sd.Description; }
                        else if (sd.DayType == "Overtime")
                        {
                            var targetDow = sd.CompensatoryDayOfWeek ?? isoDow;
                            dayMap.TryGetValue(targetDow, out sgd);
                            note = sd.Description;
                        }
                    }
                    else if (isoDow <= 5) dayMap.TryGetValue(isoDow, out sgd);
                    else weekendNoWork = true;

                    // 物化可用時段（每日皆算以串接跨午夜 carry；假日/週末無班別 → 僅 carry）
                    var dayShifts = (isHoliday || sgd == null) ? emptyShifts : ShiftsOf(sgd, shiftMap);

                    // 加班時數：既有表頭列以現存的 TM_WKO 為準（使用者可能改過），否則用班制當日值。
                    // 不含加班的話排程走步器永遠只看得到正班，而甘特與 OEE 都是含加班算的。
                    var otHours = existingOvertime.TryGetValue(date, out var storedOt)
                        ? storedOt
                        : (!isHoliday && sgd != null ? sgd.DailyOvertimeHours : 0m);
                    var otMinutes = (int)Math.Round(otHours * 60m, MidpointRounding.AwayFromZero);

                    var segs = WorkCalendarSegmentBuilder.BuildDay(
                        dayShifts, carry, out var nextCarry, otMinutes);
                    carry = nextCarry;
                    if (only != null && !only.Contains(date)) continue;
                    int seq = 0;
                    foreach (var seg in segs)
                        segInsert.Add(new WorkCalendarSegment
                        {
                            PlantId = plantId, WorkCenterId = wcId, MachineCode = mcId,
                            Date = date, Seq = ++seq, StartMinute = seg.Start, EndMinute = seg.End
                        });

                    // WorkCalendar 表頭列：沿用 skip/週末/假日規則
                    if (!insertHeaders) continue;                // 只重建時段（見 insertHeaders 說明）
                    if (existingKeys.Contains(date)) continue;   // 既有列略過（時段已重建於上）
                    if (weekendNoWork) continue;                 // 週末無特殊日 → 不產生表頭列（節省筆數）

                    decimal tmWks = 0, tmWko = 0;
                    TimeOnly? workStart = null, workEnd = null;
                    if (!isHoliday && sgd != null)
                    {
                        tmWks = sgd.DailyRegularHours;
                        tmWko = sgd.DailyOvertimeHours;
                        workStart = sgd.WorkStart;
                        workEnd   = sgd.WorkEnd;
                        if (tmWks >= 24) { workStart = null; workEnd = null; }   // 24h 連續
                    }

                    toInsert.Add(new WorkCalendar
                    {
                        PlantId        = plantId,
                        ShiftGroupCode = effectiveGroup,
                        WorkCenterId   = wcId,
                        MachineCode    = mcId,
                        Date           = date,
                        WorkStart      = workStart,
                        WorkEnd        = workEnd,
                        TM_WKS         = tmWks,
                        TM_WKO         = tmWko,
                        Note           = note
                    });
                }
            }

            if (toInsert.Count > 0) _db.Set<WorkCalendar>().AddRange(toInsert);
            if (segInsert.Count > 0) _db.Set<WorkCalendarSegment>().AddRange(segInsert);
            if (toInsert.Count > 0 || segInsert.Count > 0) await _db.SaveChangesAsync();

            return new WorkCalendarGenerateResult(WorkCalendarGenerateStatus.Done, toInsert.Count);
        }
        // ── 機台範疇（2026-12-23，delivery-whatif-b3.md §9 #4）────────────────────────
        //
        // 排程查機台層時段用的是 (機台, 工作中心, 日期) 完整比對（CalendarContext.GetSegments）。
        // 工作日曆畫面的機台代碼是自由文字、工作中心可空，只填機台的列（含加班）排程完全看不到，
        // 存檔成功、重排不變、沒有錯誤訊息。修法是在寫入端補齊，不放寬查表：
        // 放寬會讓同一台機台在不同工作中心各有一份時段時取哪一份變得不確定。

        /// <summary>
        /// 解析機台範疇：機台有值時由機台主檔（本廠工作中心下的機台）補上工作中心；查無機台、屬於多個工作中心而沒指定、
        /// 或指定的工作中心沒有這台機台時回錯誤代碼。機台空白時原樣通過（工作中心層或全廠層）。
        /// </summary>
        public static async Task<WorkCalendarScope> ResolveScopeAsync(
            ApplicationDbContext db, string? plantId, string? workCenterId, string? machineCode, CancellationToken ct = default)
        {
            var wcId = string.IsNullOrWhiteSpace(workCenterId) ? null : workCenterId.Trim();
            var mcId = string.IsNullOrWhiteSpace(machineCode)  ? null : machineCode.Trim();
            if (mcId == null) return new WorkCalendarScope(wcId, null);

            var owners = await MachineWorkCentersAsync(db, plantId, new[] { mcId }, ct);
            var wcs = owners.TryGetValue(mcId, out var list) ? list : new List<string>();
            if (wcs.Count == 0)
                return new WorkCalendarScope(wcId, mcId, WorkCalendarScope.MachineUnknown, wcs);
            if (wcId == null)
                return wcs.Count == 1
                    ? new WorkCalendarScope(wcs[0], mcId)
                    : new WorkCalendarScope(null, mcId, WorkCalendarScope.MachineAmbiguous, wcs);
            return wcs.Contains(wcId, StringComparer.Ordinal)
                ? new WorkCalendarScope(wcId, mcId)
                : new WorkCalendarScope(wcId, mcId, WorkCalendarScope.MachineNotInWorkCenter, wcs);
        }

        /// <summary>機台代碼 → 本廠所屬工作中心（依代碼排序）。機台主檔以 (工作中心, 機台) 為鍵，同一代碼可能掛在多個工作中心。</summary>
        private static async Task<Dictionary<string, List<string>>> MachineWorkCentersAsync(
            ApplicationDbContext db, string? plantId, IReadOnlyCollection<string> machineCodes, CancellationToken ct)
        {
            if (machineCodes.Count == 0) return new();
            var plantWcs = await db.WorkCenters.IgnorePlantFilter().AsNoTracking()
                .Where(w => w.PlantId == plantId).Select(w => w.WorkCenterCode).ToListAsync(ct);
            var codes = machineCodes.ToList();
            var rows = await db.WorkCenterMachines.IgnorePlantFilter().AsNoTracking()
                .Where(m => codes.Contains(m.MachineCode) && plantWcs.Contains(m.WorkCenterCode))
                .Select(m => new { m.MachineCode, m.WorkCenterCode })
                .ToListAsync(ct);
            return rows.GroupBy(r => r.MachineCode)
                .ToDictionary(g => g.Key, g => g.Select(r => r.WorkCenterCode).Distinct().OrderBy(x => x, StringComparer.Ordinal).ToList());
        }

        /// <summary>
        /// 列出只填機台、沒填工作中心的工作日曆（表頭或時段），每廠每台一筆。<paramref name="plantId"/> 為 null＝全部廠別
        /// （資料稽核的每日排程沒有登入使用者，一律略過全域過濾、以參數限廠）。
        /// </summary>
        public static async Task<List<MachineOnlyCalendar>> FindMachineOnlyAsync(
            ApplicationDbContext db, string? plantId, CancellationToken ct = default)
        {
            var headers = await db.Set<WorkCalendar>().IgnorePlantFilter().AsNoTracking()
                .Where(w => w.MachineCode != null && w.WorkCenterId == null && (plantId == null || w.PlantId == plantId))
                .Select(w => new { w.PlantId, MachineCode = w.MachineCode!, w.Date })
                .ToListAsync(ct);
            var segs = await db.Set<WorkCalendarSegment>().IgnorePlantFilter().AsNoTracking()
                .Where(x => x.MachineCode != null && x.WorkCenterId == null && (plantId == null || x.PlantId == plantId))
                .Select(x => new { x.PlantId, MachineCode = x.MachineCode!, x.Date })
                .ToListAsync(ct);

            var result = new List<MachineOnlyCalendar>();
            foreach (var plant in headers.Select(h => h.PlantId).Concat(segs.Select(x => x.PlantId)).Distinct().OrderBy(p => p, StringComparer.Ordinal))
            {
                var ph = headers.Where(h => h.PlantId == plant).ToList();
                var ps = segs.Where(x => x.PlantId == plant).ToList();
                var machines = ph.Select(h => h.MachineCode).Concat(ps.Select(x => x.MachineCode)).Distinct().OrderBy(m => m, StringComparer.Ordinal).ToList();
                var owners = await MachineWorkCentersAsync(db, plant, machines, ct);
                foreach (var m in machines)
                {
                    var dates = ph.Where(h => h.MachineCode == m).Select(h => h.Date)
                        .Concat(ps.Where(x => x.MachineCode == m).Select(x => x.Date)).ToList();
                    var wcs = owners.TryGetValue(m, out var l) ? l : new List<string>();
                    result.Add(new MachineOnlyCalendar(
                        plant, m, ph.Count(h => h.MachineCode == m), ps.Count(x => x.MachineCode == m),
                        dates.Min(), dates.Max(), wcs.Count == 1 ? wcs[0] : null, wcs));
                }
            }
            return result;
        }

        /// <summary>
        /// 修補本廠只填機台的工作日曆：機台在本廠只屬一個工作中心時，就地補上工作中心——
        /// 表頭：同日已有 (工作中心, 機台) 表頭的不動（留給人刪，回報筆數），其餘補上；
        /// 時段：同日已有完整範疇時段的刪掉（排程本來就讀不到它們，讀得到的是那一份），其餘補上。
        /// 補完後依表頭的加班重建受影響月份的時段（只重建、不補表頭）。查無機台或屬多個工作中心的不動，回報台數。
        /// </summary>
        public async Task<MachineScopeRepairResult> RepairMachineOnlyAsync(string plantId, CancellationToken ct = default)
        {
            var found = await FindMachineOnlyAsync(_db, plantId, ct);
            int headersMoved = 0, segsMoved = 0, segsDropped = 0, conflicts = 0;
            var rebuild = new HashSet<(string Wc, string Mc, int Year, int Month, string? Group)>();

            foreach (var f in found.Where(f => f.WorkCenterId != null))
            {
                var wc = f.WorkCenterId!;
                var heads = await _db.Set<WorkCalendar>().IgnorePlantFilter()
                    .Where(w => w.PlantId == plantId && w.MachineCode == f.MachineCode && (w.WorkCenterId == null || w.WorkCenterId == wc))
                    .ToListAsync(ct);
                var taken = heads.Where(h => h.WorkCenterId == wc).Select(h => h.Date).ToHashSet();
                foreach (var h in heads.Where(h => h.WorkCenterId == null))
                {
                    if (taken.Contains(h.Date)) { conflicts++; continue; }
                    h.WorkCenterId = wc;
                    headersMoved++;
                    rebuild.Add((wc, f.MachineCode, h.Date.Year, h.Date.Month, h.ShiftGroupCode));
                }

                var segRows = await _db.Set<WorkCalendarSegment>().IgnorePlantFilter()
                    .Where(x => x.PlantId == plantId && x.MachineCode == f.MachineCode && (x.WorkCenterId == null || x.WorkCenterId == wc))
                    .ToListAsync(ct);
                var segTaken = segRows.Where(x => x.WorkCenterId == wc).Select(x => x.Date).ToHashSet();
                foreach (var x in segRows.Where(x => x.WorkCenterId == null))
                {
                    if (segTaken.Contains(x.Date)) { _db.Remove(x); segsDropped++; }
                    else { x.WorkCenterId = wc; segsMoved++; }
                }
            }
            await _db.SaveChangesAsync(ct);

            // 依（搬過來的）表頭重建時段：搬過來的時段是舊範疇依它自己的表頭算的，但同月份在新範疇可能還有別的表頭
            foreach (var r in rebuild.GroupBy(r => (r.Wc, r.Mc, r.Year, r.Month))
                                     .OrderBy(g => g.Key.Wc, StringComparer.Ordinal).ThenBy(g => g.Key.Mc, StringComparer.Ordinal)
                                     .ThenBy(g => g.Key.Year).ThenBy(g => g.Key.Month))
            {
                var group = r.Select(x => x.Group).Where(g => g != null).GroupBy(g => g).OrderByDescending(g => g.Count())
                             .ThenBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key).FirstOrDefault();
                await GenerateAsync(plantId, r.Key.Year, r.Key.Month, group, r.Key.Wc, r.Key.Mc, overwrite: false, insertHeaders: false);
            }

            return new MachineScopeRepairResult(headersMoved, segsMoved, segsDropped, conflicts, found.Count(f => f.WorkCenterId == null));
        }
    }
}
