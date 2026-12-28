using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 交期試算第 3 步讀取段（delivery-whatif-b3.md §10 第 3 步）：加班空間取「實際生效那一層」日曆的表頭，
/// 原有加班＝TM_WKO、實體上限＝24−TM_WKS；假日／週末／無表頭不列；生產線與排程引擎同鍵；讀取不寫入。
///
/// <para>情境：2026-06-15（週一）。工作中心 WA（機台 A1、A2）、WB（機台 B1）、生產線 L（未登錄線別）、
/// 生產線 LR（已登錄線別 LR-1）。每個案例用不同日期，互不干擾。</para>
/// </summary>
public class DeliveryWhatIfLoaderTests
{
    private const string PlantId = SchedulingEngineGoldenTests.PlantId;
    private static readonly DateTime Today = SchedulingEngineGoldenTests.Today;
    private static readonly DateOnly Mon = DateOnly.FromDateTime(Today);

    private static DbContextOptions<ApplicationDbContext> NewDb() =>
        new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase($"whatif-load-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

    private static SchedulingEngine Engine(ApplicationDbContext db)
    {
        var param = new Mock<IPlantParamService>();
        param.Setup(s => s.GetAsync(ProjectZSystemParamKeys.MfgStandbySchedulable, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
             .ReturnsAsync("false");
        return new SchedulingEngine(db, param.Object);
    }

    private static void SeedResources(ApplicationDbContext db)
    {
        db.WorkCenters.Add(new WorkCenter { WorkCenterCode = "WA", WorkCenterName = "WA", PlantId = PlantId });
        db.WorkCenters.Add(new WorkCenter { WorkCenterCode = "WB", WorkCenterName = "WB", PlantId = PlantId });
        db.WorkCenters.Add(new WorkCenter { WorkCenterCode = "L", WorkCenterName = "L", PlantId = PlantId, IsProductionLine = true });
        db.WorkCenters.Add(new WorkCenter { WorkCenterCode = "LR", WorkCenterName = "LR", PlantId = PlantId, IsProductionLine = true });
        void M(string wc, string code) => db.WorkCenterMachines.Add(new WorkCenterMachine
            { WorkCenterCode = wc, MachineCode = code, MachineStatus = MachineStatus.Available });
        M("WA", "A1"); M("WA", "A2"); M("WB", "B1"); M("LR", "LR-1");
    }

    /// <summary>某一層某一天：時段 08–17（扣午休），表頭正班／加班小時。header=false 只放時段。</summary>
    private static void Level(ApplicationDbContext db, string? machine, string? wc, DateOnly date,
                              decimal regular = 8, decimal overtime = 0, bool header = true, bool segments = true)
    {
        if (segments)
        {
            db.Add(new WorkCalendarSegment { PlantId = PlantId, MachineCode = machine, WorkCenterId = wc, Date = date, Seq = 1, StartMinute = 480, EndMinute = 720 });
            db.Add(new WorkCalendarSegment { PlantId = PlantId, MachineCode = machine, WorkCenterId = wc, Date = date, Seq = 2, StartMinute = 780, EndMinute = 1020 + (int)(overtime * 60) });
        }
        if (header)
            db.Add(new WorkCalendar { PlantId = PlantId, MachineCode = machine, WorkCenterId = wc, Date = date, TM_WKS = regular, TM_WKO = overtime });
    }

    private static async Task<(ApplicationDbContext Db, DeliveryWhatIfInput Input)> LoadAsync(Action<ApplicationDbContext> seed)
    {
        var db = new ApplicationDbContext(NewDb()) { CurrentPlantId = PlantId };
        SeedResources(db);
        seed(db);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        var svc = new DeliveryWhatIfService(db, Engine(db), new Mock<IPlantParamService>().Object, Mock.Of<IDateTimeService>());
        return (db, await svc.LoadInputAsync(PlantId, Today));
    }

    [Fact]
    public async Task 取實際生效那一層的表頭_機台優先_再工作中心_再全廠()
    {
        var d1 = Mon; var d2 = Mon.AddDays(1);
        var (db, input) = await LoadAsync(db =>
        {
            // d1：A1 有機台層（加班 1h），WA 工作中心層（加班 3h），全廠（加班 0）
            Level(db, "A1", "WA", d1, overtime: 1);
            Level(db, null, "WA", d1, overtime: 3);
            Level(db, null, null, d1, overtime: 0);
            // d2：只有全廠層，正班 10h、加班 2h
            Level(db, null, null, d2, regular: 10, overtime: 2);
        });
        await using var _ = db;
        var room = input.OvertimeRoom;

        Assert.Equal(new OvertimeDay(60, 960), room[("A1", d1)]);    // 機台層
        Assert.Equal(new OvertimeDay(180, 960), room[("A2", d1)]);   // A2 沒有機台層 → 工作中心層
        Assert.Equal(new OvertimeDay(0, 960), room[("B1", d1)]);     // WB 沒有工作中心層 → 全廠
        Assert.Equal(new OvertimeDay(120, 840), room[("A1", d2)]);   // 實體上限＝24−10
        Assert.Equal(new OvertimeDay(120, 840), room[("L", d2)]);    // 未登錄線別的生產線以工作中心代碼為資源
        Assert.False(room.ContainsKey(("LR", d2)));                   // 已登錄線別：資源是線別，不是工作中心
        Assert.Equal(new OvertimeDay(120, 840), room[("LR-1", d2)]);
    }

    [Fact]
    public async Task 不列_假日正班為0_週末沒有表頭_原有加班已達實體上限_沒有時段()
    {
        var holiday = Mon.AddDays(2);   // 週三
        var sat = Mon.AddDays(5);
        var full = Mon.AddDays(3);
        var noSeg = Mon.AddDays(4);
        var (db, input) = await LoadAsync(db =>
        {
            Level(db, null, null, holiday, regular: 0, overtime: 3);          // 假日：表頭在、正班 0
            Level(db, null, null, sat, header: false);                        // 週末：只有跨夜帶入的時段、沒有表頭
            Level(db, null, null, full, regular: 16, overtime: 8);            // 已加滿 24 小時
            Level(db, null, null, noSeg, segments: false);                    // 有表頭沒時段（尚未重建）
        });
        await using var _ = db;
        foreach (var d in new[] { holiday, sat, full, noSeg })
            Assert.DoesNotContain(input.OvertimeRoom.Keys, k => k.Date == d);
    }

    [Fact]
    public async Task 只填機台的舊表頭比對不到_生效層與表頭層不同就不列()
    {
        var d1 = Mon; var d2 = Mon.AddDays(1);
        var (db, input) = await LoadAsync(db =>
        {
            // d1：只填機台的舊資料（排程讀不到）＋全廠層 → A1 依全廠層算，不是舊表頭的 2h
            db.Add(new WorkCalendar { PlantId = PlantId, MachineCode = "A1", WorkCenterId = null, Date = d1, TM_WKS = 8, TM_WKO = 2 });
            Level(db, null, null, d1, overtime: 0.5m);
            // d2：A1 機台層只有時段、沒有表頭（資料不一致）→ 不猜，A1 不列；A2 走全廠層照列
            Level(db, "A1", "WA", d2, header: false);
            Level(db, null, null, d2);
        });
        await using var _ = db;
        Assert.Equal(new OvertimeDay(30, 960), input.OvertimeRoom[("A1", d1)]);
        Assert.False(input.OvertimeRoom.ContainsKey(("A1", d2)));
        Assert.True(input.OvertimeRoom.ContainsKey(("A2", d2)));
    }

    [Fact]
    public async Task 讀取段帶出計畫完工_只取本廠_而且不寫入()
    {
        var (db, input) = await LoadAsync(db =>
        {
            Level(db, null, null, Mon);
            db.ProductionBatches.Add(new ProductionBatch { BatchId = "B-1", MrpRunId = "M", ProductCode = "P", Quantity = 1, PlannedEndDate = Today.AddDays(9), PlantId = PlantId });
            db.ProductionBatches.Add(new ProductionBatch { BatchId = "X-1", MrpRunId = "M", ProductCode = "P", Quantity = 1, PlannedEndDate = Today, PlantId = "OTHER" });
            db.Add(new WorkCalendar { PlantId = "OTHER", Date = Mon, TM_WKS = 8, TM_WKO = 0 });
        });
        await using var _ = db;
        Assert.Equal(Today.AddDays(9), input.BatchPlannedEnd["B-1"]);
        Assert.False(input.BatchPlannedEnd.ContainsKey("X-1"));
        Assert.False(db.ChangeTracker.HasChanges());
        Assert.Empty(db.ChangeTracker.Entries());   // 全程 AsNoTracking：試算不會順手存到任何東西
    }
}
