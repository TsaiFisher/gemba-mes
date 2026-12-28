using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Moq;
using SmartFactory.MES.Modules.MFG.Controllers;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>
/// 交期試算畫面（delivery-whatif-b3.md §4、§9 #3）：每個動作只要讀取權限、沒有讀取權限一律拒絕；
/// 表單 → 試算指令的換算（交期＝當天結束前、小時→分鐘、只送有填天數的委外）；輸入錯誤回表單並落在對的欄位；
/// 紀錄只看本廠。
/// </summary>
public class DeliveryWhatIfControllerTests : TestBase
{
    private const string Plant = "P1";
    private static readonly DateTime Due = new(2026, 6, 17, 23, 59, 59);

    private readonly Mock<IDeliveryWhatIfService> _svc = new();
    private readonly Mock<IPermissionService> _perm = new();

    public DeliveryWhatIfControllerTests() => _context.CurrentPlantId = Plant;

    private DeliveryWhatIfController NewController(bool canRead = true)
    {
        _perm.Setup(p => p.CanRead("DeliveryWhatIf")).ReturnsAsync(canRead);
        // 試算只要讀取：其餘權限全關，Run 仍要能跑
        _perm.Setup(p => p.CanCreate(It.IsAny<string>())).ReturnsAsync(false);
        _perm.Setup(p => p.CanUpdate(It.IsAny<string>())).ReturnsAsync(false);
        _perm.Setup(p => p.CanDelete(It.IsAny<string>())).ReturnsAsync(false);
        var user = new Mock<IUserContext>();
        user.Setup(u => u.PlantId).Returns(Plant);
        user.Setup(u => u.UserId).Returns("u1");
        _svc.Setup(s => s.StaleRunIdsAsync(It.IsAny<string>(), It.IsAny<IReadOnlyCollection<DeliveryWhatIfRun>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<long>());
        return new DeliveryWhatIfController(_svc.Object, GetMockLocalizer<ProjectZSharedResource>().Object)
        {
            ControllerContext = GetControllerContextWithServices(permService: _perm.Object, userContext: user.Object),
        };
    }

    private static DeliveryWhatIfResult EmptyResult() =>
        new("B1", Due, Due.AddDays(-2), 0, new BatchOutcome(Due.AddHours(-1), Array.Empty<CriticalStep>(), Array.Empty<CriticalStep>()),
            true, Array.Empty<WhatIfPlanResult>(), PriorityLeverState.Available, 1, true);

    private DeliveryWhatIfRun AddRun(long id, string plant)
    {
        var run = new DeliveryWhatIfRun
        {
            RunId = id, PlantId = plant, BatchId = "B1", Rule = "Priority", DueBy = Due,
            ResultJson = JsonSerializer.Serialize(EmptyResult(), DeliveryWhatIfService.Json),
            OptionsJson = JsonSerializer.Serialize(new DeliveryWhatIfOptions(), DeliveryWhatIfService.Json),
        };
        _context.DeliveryWhatIfRuns.Add(run);
        _context.SaveChanges();
        return run;
    }

    private static DeliveryWhatIfFormVm Form() => new()
    {
        BatchId = "B1", TargetDueDate = new DateOnly(2026, 6, 17),
        AllowOvertime = true, MaxOvertimeHoursPerDay = 1.5m, AllowPriority = true, ProtectPriorityUpTo = 3, AllowUnlock = false,
        Outsource =
        {
            new DeliveryWhatIfOutsourceInput { WorkOrderId = "W1", OperationSeq = 10, Days = 4 },
            new DeliveryWhatIfOutsourceInput { WorkOrderId = "W1", OperationSeq = 20, Days = null },
        },
    };

    // ── 權限 ────────────────────────────────────────────────

    [Fact]
    public async Task 沒有讀取權限_四個動作都拒絕_也不呼叫試算()
    {
        var c = NewController(canRead: false);
        Assert.IsType<ForbidResult>(await c.Index(null));
        Assert.IsType<ForbidResult>(await c.Create("B1"));
        Assert.IsType<ForbidResult>(await c.Run(Form()));
        Assert.IsType<ForbidResult>(await c.Details(1));
        _svc.Verify(s => s.RunAsync(It.IsAny<DeliveryWhatIfCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    // ── Run ─────────────────────────────────────────────────

    [Fact]
    public async Task 只有讀取權限也能試算_表單換算成指令_回傳結果畫面()
    {
        AddRun(7, Plant);
        DeliveryWhatIfCommand? sent = null;
        _svc.Setup(s => s.RunAsync(It.IsAny<DeliveryWhatIfCommand>(), It.IsAny<CancellationToken>()))
            .Callback<DeliveryWhatIfCommand, CancellationToken>((cmd, _) => sent = cmd)
            .ReturnsAsync(new DeliveryWhatIfRunOutcome(7, EmptyResult()));

        var result = await NewController().Run(Form());

        var view = Assert.IsType<PartialViewResult>(result);
        Assert.Equal("_Result", view.ViewName);
        var vm = Assert.IsType<DeliveryWhatIfDetailsVm>(view.Model);
        Assert.False(vm.IsStale);
        Assert.Equal(7, vm.Run.RunId);

        Assert.NotNull(sent);
        Assert.Equal((Plant, "B1", "u1"), (sent!.PlantId, sent.BatchId, sent.RunBy));
        Assert.Equal(Due, sent.DueBy);
        Assert.Equal(DateTimeKind.Unspecified, sent.DueBy.Kind);   // 當地牆鐘時刻，服務存檔時才標 UTC
        var o = sent.Options;
        Assert.Equal((true, 90, true, 3, false), (o.AllowOvertime, o.MaxOvertimeMinutesPerDay, o.AllowPriority, o.ProtectPriorityUpTo, o.AllowUnlock));
        var trial = Assert.Single(o.OutsourceTrials!);
        Assert.Equal(new OutsourceTrial("W1", 10, 4), trial);
    }

    [Fact]
    public async Task 欄位驗證不過_回表單_不試算()
    {
        var c = NewController();
        c.ModelState.AddModelError(nameof(DeliveryWhatIfFormVm.TargetDueDate), "required");

        var view = Assert.IsType<PartialViewResult>(await c.Run(Form()));

        Assert.Equal("_Form", view.ViewName);
        Assert.NotNull(c.ViewBag.BatchOptions);
        _svc.Verify(s => s.RunAsync(It.IsAny<DeliveryWhatIfCommand>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(DeliveryWhatIfInputException.OutsourceDays, nameof(DeliveryWhatIfFormVm.Outsource))]
    [InlineData(DeliveryWhatIfInputException.OutsourceNotInBatch, nameof(DeliveryWhatIfFormVm.Outsource))]
    [InlineData(DeliveryWhatIfInputException.OutsourceNotPending, nameof(DeliveryWhatIfFormVm.Outsource))]
    [InlineData(DeliveryWhatIfInputException.BatchNotFound, nameof(DeliveryWhatIfFormVm.BatchId))]
    [InlineData(DeliveryWhatIfInputException.PriorityBelowOne, nameof(DeliveryWhatIfFormVm.BatchId))]
    public async Task 輸入錯誤_回表單_訊息落在對應欄位(string code, string field)
    {
        _svc.Setup(s => s.RunAsync(It.IsAny<DeliveryWhatIfCommand>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new DeliveryWhatIfInputException(code, "x"));
        var c = NewController();

        var view = Assert.IsType<PartialViewResult>(await c.Run(Form()));

        Assert.Equal("_Form", view.ViewName);
        var entry = Assert.Single(c.ModelState, kv => kv.Value!.Errors.Count > 0);
        Assert.Equal(field, entry.Key);
        Assert.Equal("WhatIfErr_" + code, entry.Value!.Errors.Single().ErrorMessage);
    }

    // ── Details / Index ─────────────────────────────────────

    [Fact]
    public async Task 明細只看本廠_別廠紀錄回404_本廠帶過時旗標()
    {
        AddRun(1, Plant);
        AddRun(2, "P2");
        _svc.Setup(s => s.IsStaleAsync(It.Is<DeliveryWhatIfRun>(r => r.RunId == 1), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var c = NewController();

        Assert.IsType<NotFoundResult>(await c.Details(2));
        var view = Assert.IsType<PartialViewResult>(await c.Details(1));
        Assert.Equal("_Result", view.ViewName);
        Assert.True(Assert.IsType<DeliveryWhatIfDetailsVm>(view.Model).IsStale);
    }

    [Fact]
    public async Task 清單只列本廠_帶自動開啟的批號與過時集合()
    {
        AddRun(1, Plant);
        AddRun(2, "P2");
        AddRun(3, Plant);
        var c = NewController();   // 先建：它設的空集合是預設值，下面這條較晚設定、優先
        _svc.Setup(s => s.StaleRunIdsAsync(Plant, It.IsAny<IReadOnlyCollection<DeliveryWhatIfRun>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<long> { 3 });

        var view = Assert.IsType<ViewResult>(await c.Index(null, batchId: "B9"));

        var list = Assert.IsAssignableFrom<IEnumerable<DeliveryWhatIfRun>>(view.Model);
        Assert.Equal(new long[] { 1, 3 }, list.Select(r => r.RunId).OrderBy(x => x));
        Assert.Equal("B9", (string)c.ViewBag.AutoOpenBatch);
        Assert.Equal(new long[] { 3 }, ((IReadOnlySet<long>)c.ViewBag.StaleRunIds).ToArray());
    }

    // ── Create ──────────────────────────────────────────────

    [Fact]
    public async Task 表單預設交期為計畫完工日_委外候選只列尚未開工的自製工序()
    {
        _context.ProductionBatches.Add(new ProductionBatch
        {
            BatchId = "B1", MrpRunId = "M", MrpRunLineSeq = 1, ProductCode = "P", Quantity = 1, Priority = 5,
            PlannedEndDate = new DateTime(2026, 6, 20, 17, 0, 0, DateTimeKind.Utc), PlantId = Plant,
        });
        _context.WorkOrders.Add(new WorkOrder
            { WorkOrderId = "W1", ProductionBatchId = "B1", ProductCode = "P", RoutingId = "R", Quantity = 1, Status = WorkOrderStatus.InProgress, PlantId = Plant });
        void Op(int seq, bool outsource, params DispatchStatus[] statuses)
        {
            _context.WorkOrderOperations.Add(new WorkOrderOperation
                { WorkOrderId = "W1", OperationSeq = seq, OperationName = $"OP{seq}", WorkCenterId = "WA", IsOutsource = outsource });
            for (var i = 0; i < statuses.Length; i++)
                _context.Dispatches.Add(new Dispatch
                    { DispatchId = $"D{seq}-{i}", WorkOrderId = "W1", OperationSeq = seq, Quantity = 1, Status = statuses[i], PlantId = Plant });
        }
        Op(10, false, DispatchStatus.InProgress);                          // 已開工
        Op(20, false, DispatchStatus.Scheduled, DispatchStatus.Cancelled); // 候選（取消的不算）
        Op(30, true, DispatchStatus.Pending);                              // 已是委外
        Op(40, false, DispatchStatus.Pending, DispatchStatus.Closed);      // 一部分已完工
        Op(50, false);                                                     // 沒有派工
        Op(60, false, DispatchStatus.Pending);                             // 候選
        _context.SaveChanges();

        var view = Assert.IsType<PartialViewResult>(await NewController().Create("B1"));

        Assert.Equal("_Form", view.ViewName);
        var vm = Assert.IsType<DeliveryWhatIfFormVm>(view.Model);
        Assert.Equal(new DateOnly(2026, 6, 20), vm.TargetDueDate);
        Assert.Equal(new[] { 20, 60 }, vm.Outsource.Select(o => o.OperationSeq));
        Assert.Equal("OP20 (WA)", vm.Outsource[0].OperationLabel);
        var options = Assert.IsType<List<WhatIfBatchOption>>(view.ViewData["BatchOptions"]);
        Assert.Equal(new[] { "B1" }, options.Select(o => o.BatchId));
    }

    // ── PlanGantt ───────────────────────────────────────────

    private static JsonElement Body(IActionResult r)
    {
        var json = Assert.IsType<JsonResult>(r);
        return JsonSerializer.SerializeToElement(json.Value, json.Value!.GetType(),
            json.SerializerSettings as JsonSerializerOptions ?? new JsonSerializerOptions());
    }

    [Fact]
    public async Task 甘特預覽_沒有讀取權限拒絕_別廠回404_都不重播()
    {
        AddRun(1, Plant);
        AddRun(2, "P2");

        Assert.IsType<ForbidResult>(await NewController(canRead: false).PlanGantt(1, 0));
        Assert.IsType<NotFoundResult>(await NewController().PlanGantt(2, 0));
        _svc.Verify(s => s.PlanGanttAsync(It.IsAny<DeliveryWhatIfRun>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(WhatIfGanttStatus.Stale)]
    [InlineData(WhatIfGanttStatus.Mismatch)]
    [InlineData(WhatIfGanttStatus.Legacy)]
    [InlineData(WhatIfGanttStatus.NoPlan)]
    public async Task 甘特預覽_畫不出來_回狀態與對應訊息鍵(WhatIfGanttStatus status)
    {
        AddRun(1, Plant);
        _svc.Setup(s => s.PlanGanttAsync(It.Is<DeliveryWhatIfRun>(r => r.RunId == 1), 2, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WhatIfGanttPreview.Of(status));

        var body = Body(await NewController().PlanGantt(1, 2));

        Assert.False(body.GetProperty("ok").GetBoolean());
        Assert.Equal(status.ToString(), body.GetProperty("status").GetString());
        Assert.Equal("WhatIfGantt_" + status, body.GetProperty("message").GetString());   // mock 本地化回鍵名
    }

    [Fact]
    public async Task 甘特預覽_畫得出來_回依工作中心分組的資料_camelCase()
    {
        AddRun(1, Plant);
        var t = new DateTime(2026, 6, 15, 8, 0, 0);
        _svc.Setup(s => s.PlanGanttAsync(It.Is<DeliveryWhatIfRun>(r => r.RunId == 1), 0, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WhatIfGanttPreview(WhatIfGanttStatus.Ok, new[]
            {
                new WhatIfGanttBar("M1", "WC1", WhatIfGanttCategory.Target, t, t.AddHours(2), "B1", "W1", 10, "D1"),
            }));

        var body = Body(await NewController().PlanGantt(1, 0));

        Assert.True(body.GetProperty("ok").GetBoolean());
        var group = Assert.Single(body.GetProperty("data").EnumerateArray());
        Assert.Equal("WC1", group.GetProperty("group").GetString());
        var row = Assert.Single(group.GetProperty("data").EnumerateArray());
        Assert.Equal("M1", row.GetProperty("label").GetString());
        var seg = Assert.Single(row.GetProperty("data").EnumerateArray());
        Assert.Equal("target", seg.GetProperty("val").GetString());
        Assert.Equal(new[] { "2026-06-15T08:00:00", "2026-06-15T10:00:00" },
                     seg.GetProperty("timeRange").EnumerateArray().Select(e => e.GetString()));
    }

    // ── Compare（第 4 步）───────────────────────────────────

    [Fact]
    public async Task 比對_沒有讀取權限拒絕_別廠回404_都不比對()
    {
        AddRun(1, Plant);
        AddRun(2, "P2");

        Assert.IsType<ForbidResult>(await NewController(canRead: false).Compare(1, 1));
        Assert.IsType<NotFoundResult>(await NewController().Compare(2, 1));
        _svc.Verify(s => s.CompareAsync(It.IsAny<DeliveryWhatIfRun>(), It.IsAny<int>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task 比對_沒有這個方案回404_有就回比對畫面()
    {
        AddRun(1, Plant);
        _svc.Setup(s => s.CompareAsync(It.Is<DeliveryWhatIfRun>(r => r.RunId == 1), 9, It.IsAny<CancellationToken>()))
            .ReturnsAsync(WhatIfComparison.NoPlan(9));
        var ok = new WhatIfComparison(WhatIfCompareStatus.Ok, 1, WhatIfScheduleState.Fresh, Due, null,
            Array.Empty<WhatIfBatchCompare>(), Array.Empty<WhatIfItemCompare>());
        _svc.Setup(s => s.CompareAsync(It.Is<DeliveryWhatIfRun>(r => r.RunId == 1), 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(ok);
        var c = NewController();

        Assert.IsType<NotFoundResult>(await c.Compare(1, 9));
        var view = Assert.IsType<PartialViewResult>(await c.Compare(1, 1));
        Assert.Equal("_Compare", view.ViewName);
        var vm = Assert.IsType<DeliveryWhatIfCompareVm>(view.Model);
        Assert.Same(ok, vm.Comparison);
        Assert.Equal(1, vm.Run.RunId);
    }
}
