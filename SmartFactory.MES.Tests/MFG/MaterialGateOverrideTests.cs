using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Moq;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.BAS.Services;
using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.MFG.Controllers;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 開工物料備齊閘口（廠別參數 <c>mfg_material_gate</c>）＋主管缺料放行（mfg-domain.md §21.5）。
///
/// <para>規格原本寫「Block 時主管填理由覆寫」，但從未實作：Block 下缺料就完全開不了工，
/// 只能補料或改廠別參數。放行記在工單上（<see cref="WorkOrder.MaterialGateOverrideReason"/>），
/// 桌機與手機上工共用 <see cref="MaterialGate"/> 判定。</para>
/// </summary>
public class MaterialGateOverrideTests : TestBase
{
    private const string PlantId = "P001";

    private readonly Mock<IPlantParamService> _params = new();
    private readonly Mock<IWorkOrderMaterialReadinessService> _readiness = new();
    private readonly Mock<IPermissionService> _perm = new();

    public MaterialGateOverrideTests()
    {
        _context.CurrentPlantId = PlantId;
        _params.Setup(s => s.GetAsync(ProjectZSystemParamKeys.MfgMachineStatusGate, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync("None");
        _perm.Setup(p => p.CanRead(It.IsAny<string>())).ReturnsAsync(true);
        _perm.Setup(p => p.CanUpdate(It.IsAny<string>())).ReturnsAsync(true);
    }

    private void Gate(string? mode) =>
        _params.Setup(s => s.GetAsync(ProjectZSystemParamKeys.MfgMaterialGate, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
               .ReturnsAsync(mode);

    private void Readiness(MaterialReadinessStatus overall) =>
        _readiness.Setup(r => r.EvaluateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                  .ReturnsAsync(new MaterialReadinessResult(overall, []));

    // ── 判定規則 ─────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(null,      MaterialReadinessStatus.Shortage, false, false, true,  false)]  // 未設定＝預設 Warning
    [InlineData("Warning", MaterialReadinessStatus.Shortage, false, false, true,  false)]
    [InlineData("Warning", MaterialReadinessStatus.Shortage, true,  false, true,  false)]  // Warning 下放行不改變結果
    [InlineData("Block",   MaterialReadinessStatus.Shortage, false, true,  false, false)]
    [InlineData("block",   MaterialReadinessStatus.Shortage, true,  false, true,  true)]   // 大小寫不拘；放行→警示
    [InlineData("Block",   MaterialReadinessStatus.Ready,    false, false, false, false)]
    [InlineData("None",    MaterialReadinessStatus.Shortage, false, false, false, false)]
    public async Task 依閘口模式_備齊狀態與缺料放行判定(
        string? mode, MaterialReadinessStatus overall, bool overridden,
        bool blocked, bool warned, bool reportedOverride)
    {
        Gate(mode);
        Readiness(overall);
        await SeedWorkOrderAsync(overrideReason: overridden ? "急單，主管核可" : null);

        var r = await MaterialGate.CheckStartAsync(_context, _params.Object, _readiness.Object, PlantId, "WO1");

        Assert.Equal((blocked, warned, reportedOverride), (r.Blocked, r.Warned, r.Overridden));
    }

    [Fact]
    public async Task 開工閘口只判定_不寫回工單備齊狀態()
    {
        // 開工途中存檔會在手機的併發重試迴圈裡多出一次 SaveChanges
        Gate("Warning");
        Readiness(MaterialReadinessStatus.Shortage);
        await SeedWorkOrderAsync();

        await MaterialGate.CheckStartAsync(_context, _params.Object, _readiness.Object, PlantId, "WO1");

        _readiness.Verify(r => r.CheckAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task 閘口None_不呼叫備齊檢查()
    {
        // 備齊檢查會寫回工單狀態；None 是「不檢查」，不該留下任何副作用
        Gate("None");
        await SeedWorkOrderAsync();

        await MaterialGate.CheckStartAsync(_context, _params.Object, _readiness.Object, PlantId, "WO1");

        _readiness.Verify(r => r.EvaluateAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── 桌機上工 ─────────────────────────────────────────────────────────────

    [Fact]
    public async Task 桌機上工_Block且缺料未放行_不開工()
    {
        Gate("Block");
        Readiness(MaterialReadinessStatus.Shortage);
        await SeedWorkOrderAsync(withDispatch: true);

        var result = await MakeDispatchController().StartSession("D1", null, null);

        Assert.False(Prop<bool>(result, "success"));
        Assert.Equal("DispatchMaterialShortageBlocked", Prop<string>(result, "message"));
        Assert.Empty(_context.ProductionSessions);
    }

    [Fact]
    public async Task 桌機上工_Block且缺料但主管已放行_照常開工並回放行警示()
    {
        Gate("Block");
        Readiness(MaterialReadinessStatus.Shortage);
        await SeedWorkOrderAsync(withDispatch: true, overrideReason: "急單，主管核可");

        var result = await MakeDispatchController().StartSession("D1", null, null);

        Assert.True(Prop<bool>(result, "success"));
        Assert.Equal("DispatchMaterialShortageOverridden", Prop<string>(result, "warning"));
        Assert.Single(_context.ProductionSessions);
    }

    // ── 工單：設定／撤銷缺料放行 ──────────────────────────────────────────

    [Fact]
    public async Task 設定缺料放行_記錄原因放行人與時間()
    {
        await SeedWorkOrderAsync();

        var result = await MakeWorkOrderController().OverrideMaterialGate("WO1", "  急單，主管核可  ");

        Assert.True(Prop<bool>(result, "success"));
        var wo = await _context.WorkOrders.AsNoTracking().SingleAsync();
        Assert.Equal("急單，主管核可", wo.MaterialGateOverrideReason);
        Assert.Equal("User1", wo.MaterialGateOverrideBy);
        Assert.NotNull(wo.MaterialGateOverrideAt);
    }

    [Fact]
    public async Task 設定缺料放行_沒有工單更新權限_拒絕且不變()
    {
        // 作業員對派工有更新權、對工單只有唯讀——主管＝對工單有更新權限者
        _perm.Setup(p => p.CanUpdate("WorkOrder")).ReturnsAsync(false);
        await SeedWorkOrderAsync();

        var result = await MakeWorkOrderController().OverrideMaterialGate("WO1", "急單");

        Assert.False(Prop<bool>(result, "success"));
        Assert.Equal("NoUpdatePermission", Prop<string>(result, "message"));
        Assert.Null((await _context.WorkOrders.AsNoTracking().SingleAsync()).MaterialGateOverrideReason);
    }

    [Theory]
    [InlineData(null,  "MaterialGateOverrideReasonRequired")]
    [InlineData("   ", "MaterialGateOverrideReasonRequired")]
    public async Task 設定缺料放行_原因必填(string? reason, string expectedKey)
    {
        await SeedWorkOrderAsync();

        var result = await MakeWorkOrderController().OverrideMaterialGate("WO1", reason);

        Assert.False(Prop<bool>(result, "success"));
        Assert.Equal(expectedKey, Prop<string>(result, "message"));
    }

    [Fact]
    public async Task 設定缺料放行_原因超過200字_拒絕()
    {
        await SeedWorkOrderAsync();

        var result = await MakeWorkOrderController().OverrideMaterialGate("WO1", new string('料', 201));

        Assert.Equal("MaterialGateOverrideReasonTooLong", Prop<string>(result, "message"));
    }

    [Theory]
    [InlineData(WorkOrderStatus.Planned)]
    [InlineData(WorkOrderStatus.Completed)]
    [InlineData(WorkOrderStatus.Void)]
    public async Task 設定缺料放行_未投產或已結束的工單_拒絕(WorkOrderStatus status)
    {
        await SeedWorkOrderAsync(status: status);

        var result = await MakeWorkOrderController().OverrideMaterialGate("WO1", "急單");

        Assert.Equal("MaterialGateOverrideInvalidStatus", Prop<string>(result, "message"));
        Assert.Null((await _context.WorkOrders.AsNoTracking().SingleAsync()).MaterialGateOverrideReason);
    }

    [Fact]
    public async Task 撤銷缺料放行_清掉三個欄位()
    {
        await SeedWorkOrderAsync(overrideReason: "急單");

        var result = await MakeWorkOrderController().RevokeMaterialGateOverride("WO1");

        Assert.True(Prop<bool>(result, "success"));
        var wo = await _context.WorkOrders.AsNoTracking().SingleAsync();
        Assert.Null(wo.MaterialGateOverrideReason);
        Assert.Null(wo.MaterialGateOverrideBy);
        Assert.Null(wo.MaterialGateOverrideAt);
    }

    [Fact]
    public async Task 撤銷缺料放行_沒有工單更新權限_拒絕且不變()
    {
        _perm.Setup(p => p.CanUpdate("WorkOrder")).ReturnsAsync(false);
        await SeedWorkOrderAsync(overrideReason: "急單");

        var result = await MakeWorkOrderController().RevokeMaterialGateOverride("WO1");

        Assert.False(Prop<bool>(result, "success"));
        Assert.Equal("急單", (await _context.WorkOrders.AsNoTracking().SingleAsync()).MaterialGateOverrideReason);
    }

    [Fact]
    public async Task 物料備齊確認_沒有工單讀取權限_拒絕且不寫回()
    {
        // 原本沒有任何權限檢查，而 CheckAsync 會寫回工單的 MaterialReadinessStatus
        _perm.Setup(p => p.CanRead("WorkOrder")).ReturnsAsync(false);
        await SeedWorkOrderAsync();

        var result = await MakeWorkOrderController().CheckReadiness("WO1");

        Assert.False(Prop<bool>(result, "success"));
        _readiness.Verify(r => r.CheckAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── 輔助 ─────────────────────────────────────────────────────────────────

    private async Task SeedWorkOrderAsync(
        WorkOrderStatus status = WorkOrderStatus.Released, string? overrideReason = null, bool withDispatch = false)
    {
        _context.WorkOrders.Add(new WorkOrder
        {
            WorkOrderId = "WO1", ProductionBatchId = "B1", ProductCode = "P-1",
            RoutingId = "R1", Quantity = 10m, PlantId = PlantId, Status = status,
            ApprovalStatus = DocumentApprovalStatus.Approved,
            MaterialGateOverrideReason = overrideReason,
            MaterialGateOverrideBy     = overrideReason == null ? null : "supervisor",
            MaterialGateOverrideAt     = overrideReason == null ? null : DateTime.UtcNow,
        });
        if (withDispatch)
        {
            _context.WorkOrderOperations.Add(new WorkOrderOperation
            {
                WorkOrderId = "WO1", OperationSeq = 10, OperationName = "OP", WorkCenterId = "WC1",
            });
            _context.Dispatches.Add(new Dispatch
            {
                DispatchId = "D1", WorkOrderId = "WO1", OperationSeq = 10, PlantId = PlantId,
                Quantity = 10m, Status = DispatchStatus.ReadyToStart,
            });
        }
        await _context.SaveChangesAsync();
    }

    private static IStringLocalizer<ProjectZSharedResource> KeyLocalizer()
    {
        var mockLoc = new Mock<IStringLocalizer<ProjectZSharedResource>>();
        mockLoc.Setup(x => x[It.IsAny<string>()]).Returns<string>(k => new LocalizedString(k, k));
        mockLoc.Setup(x => x[It.IsAny<string>(), It.IsAny<object[]>()])
               .Returns<string, object[]>((k, _) => new LocalizedString(k, k));
        return mockLoc.Object;
    }

    private DispatchController MakeDispatchController()
    {
        var mode = MfgSimplified(false);
        return new DispatchController(
            KeyLocalizer(),
            new Mock<IInventoryReservationService>().Object,
            _params.Object,
            _readiness.Object,
            new ProductionCostAccrualService(_context),
            new Mock<IStagingSourceService>().Object,
            PassThroughUom.Create(),
            new FpiGateService(_context),
            mode,
            new OperationSequenceGuard(_context, mode))
        {
            ControllerContext = GetControllerContextWithServices(
                permService: _perm.Object,
                configureServices: s =>
                {
                    s.AddSingleton(new Mock<IReportEtaNotifier>().Object);
                    s.AddSingleton(new Mock<IToolingShotService>().Object);
                })
        };
    }

    private WorkOrderController MakeWorkOrderController() =>
        new(KeyLocalizer(),
            new Mock<IApprovalService>().Object,
            new Mock<IInventoryReservationService>().Object,
            _readiness.Object,
            new Mock<IWorkOrderReleaseService>().Object,
            PassThroughUom.Create(),
            new Mock<ICurrencyService>().Object,
            new Mock<IReworkWorkOrderService>().Object)
        {
            ControllerContext = GetControllerContextWithServices(permService: _perm.Object)
        };

    private static T Prop<T>(IActionResult result, string name)
    {
        var value = Assert.IsType<JsonResult>(result).Value!;
        return (T)value.GetType().GetProperty(name)!.GetValue(value)!;
    }
}
