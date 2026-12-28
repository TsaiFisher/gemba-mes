using SmartFactory.MES.Modules.INV.Services;
using SmartFactory.MES.Modules.MFG.Models;
using Xunit;

namespace SmartFactory.MES.Tests.INV;

/// <summary>
/// 追溯鍵查詢（lot-traceability-a1.md §D3）：單據上沒有直接寫工單號、要經別的單據接回去的情況。
///
/// <para>這組測試釘的是「查不到或有歧義就回 null，不猜」：鍵寫錯會把兩張不相干的工單接成同一條追溯鏈，
/// 召回範圍跟著錯而且沒有訊號；鍵沒寫至少會被第 5 步的 TRACE_KEY_MISSING 稽核列出來。</para>
/// </summary>
public class TraceKeyLookupTests : TestBase
{
    private const string Plant = "P001";

    public TraceKeyLookupTests()
    {
        _context.CurrentPlantId = Plant;
        _context.OutsourcePurchaseOrderLines.AddRange(
            new OutsourcePurchaseOrderLine { OutsourcePurchaseOrderId = "OPO-ONE", LineNo = 1, SourceWorkOrderId = "WO-A", ProductCode = "P" },
            new OutsourcePurchaseOrderLine { OutsourcePurchaseOrderId = "OPO-ONE", LineNo = 2, SourceWorkOrderId = "WO-A", ProductCode = "P" },
            new OutsourcePurchaseOrderLine { OutsourcePurchaseOrderId = "OPO-TWO", LineNo = 1, SourceWorkOrderId = "WO-A", ProductCode = "P" },
            new OutsourcePurchaseOrderLine { OutsourcePurchaseOrderId = "OPO-TWO", LineNo = 2, SourceWorkOrderId = " WO-B ", ProductCode = "P" });
        _context.Dispatches.Add(new Dispatch { DispatchId = "DSP-1", WorkOrderId = "WO-D", OperationSeq = 10, Quantity = 1m, PlantId = Plant });
        _context.WorkOrders.Add(new WorkOrder { WorkOrderId = "WO-TYPED", ProductCode = "P", RoutingId = "R", Quantity = 1m, PlantId = Plant });
        _context.SaveChanges();
    }

    [Theory]
    [InlineData("OPO-TWO", 1, "WO-A")]
    [InlineData("OPO-TWO", 2, "WO-B")]     // 前後空白去掉
    [InlineData("OPO-TWO", 9, null)]       // 行號不存在
    [InlineData("OPO-ONE", null, "WO-A")]  // 沒有行號、整張只對應一張工單
    [InlineData("OPO-TWO", null, null)]    // 沒有行號、整張對應兩張工單：有歧義，不猜
    [InlineData("OPO-NONE", null, null)]
    [InlineData(" ", null, null)]
    [InlineData(null, 1, null)]
    public async Task 委外採購單接回工單(string? opo, int? line, string? expected)
        => Assert.Equal(expected, await TraceKeyLookup.WorkOrderOfOutsourceOrderAsync(_context, opo, line));

    [Theory]
    [InlineData("DSP-1", "WO-D")]
    [InlineData("DSP-404", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public async Task 派工單接回工單(string? dispatch, string? expected)
        => Assert.Equal(expected, await TraceKeyLookup.WorkOrderOfDispatchAsync(_context, dispatch));

    [Theory]
    [InlineData("WorkOrder", " WO-X ", "WO-X")]              // 來源就是工單：直接用（去空白）
    [InlineData("OutsourcePurchaseOrder", "OPO-ONE", "WO-A")]
    [InlineData("OutsourcePurchaseOrder", "OPO-TWO", null)]  // 多張工單：不猜
    [InlineData("PurchaseOrder", "PO-1", null)]              // 一般採購：沒有工單
    [InlineData(null, "WO-X", null)]                         // 類型不明：不把單號當工單號
    [InlineData("WorkOrder", "", null)]
    public async Task 依來源類型取工單(string? type, string? id, string? expected)
        => Assert.Equal(expected, await TraceKeyLookup.WorkOrderOfSourceAsync(_context, type, id));

    [Theory]
    [InlineData("DSP-1", "WO-TYPED", "OPO-ONE", "WO-D")]       // 派工單最準，優先
    [InlineData(null, "WO-TYPED", "OPO-TWO", "WO-TYPED")]      // 其次手填工單號——必須真的是一張工單
    [InlineData(null, " WO-TYPED ", null, "WO-TYPED")]
    [InlineData(null, "隨手打的字", "OPO-ONE", "WO-A")]         // 手填的不是工單 → 不採用，改經委外採購單
    [InlineData(null, "隨手打的字", null, null)]                // 手填的不是工單、也沒有別的來源 → 留空
    [InlineData("DSP-404", null, "OPO-ONE", "WO-A")]           // 派工單查不到 → 往下找
    [InlineData(null, null, "OPO-TWO", null)]
    public async Task 庫存委外發退料單取工單的優先順序(string? dispatch, string? typed, string? opo, string? expected)
        => Assert.Equal(expected, await TraceKeyLookup.WorkOrderOfOutsourceMaterialDocAsync(_context, dispatch, typed, opo));
}
