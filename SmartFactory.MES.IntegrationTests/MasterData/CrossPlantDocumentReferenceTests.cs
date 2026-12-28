using System.Net;
using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.IntegrationTests.MFG;
using SmartFactory.MES.Modules._Shared;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.ORD.Models;
using SmartFactory.MES.Modules.PUR.Models;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.MasterData;

/// <summary>
/// 單據引用來源單（security-findings-20261226 #11）：甲廠存單時填乙廠的單號，要擋下、不改乙廠的累計量、
/// 也不在訊息裡透露乙廠的數量；填本廠的單照常存檔並累計。每條規則的組合在單元測試。
/// </summary>
[Collection("ScheduleIntegration")]
public class CrossPlantDocumentReferenceTests(AuthedScheduleFactory factory) : LimitedPlantUserTestBase(factory)
{
    protected override string[] MenuKeys => ["PurchaseOrder", "GoodsReceipt", "GoodsReturn", "GoodsShipment", "SalesReturn", "LoanDoc"];

    /// <summary>來源單的數量：挑一個不會碰巧出現在別處的數字，才驗得出訊息有沒有把它寫出來。</summary>
    private const decimal SourceQty = 4321m;
    private static readonly DateOnly Day = new(2026, 12, 1);

    /// <summary>六種來源單各一張，單號＝標籤＋後綴，都屬 <paramref name="plant"/>。</summary>
    private async Task<string> SeedAsync(string plant)
    {
        var tag = NewTag();
        await DbAsync(async db =>
        {
            db.CurrentPlantId = Home;
            if (!await db.Uoms.AnyAsync(u => u.UomCode == "PC")) db.Uoms.Add(new Uom { UomCode = "PC", UomName = "個", DecimalPlaces = 4 });
            if (!await db.Currencies.AnyAsync(c => c.CurrencyCode == "TWD")) db.Currencies.Add(new Currency { CurrencyCode = "TWD", CurrencyName = "TWD" });
            if (!await db.Taxes.AnyAsync(t => t.TaxCode == "ZXTAX")) db.Taxes.Add(new Tax { TaxCode = "ZXTAX", TaxName = "ZXTAX", IsActive = true });
            db.Products.Add(new Product { ProductCode = tag, ProductName = tag, StockUom = "PC" });
            db.Companies.Add(new Company { CompanyCode = tag, CompanyName = tag, IsSupplier = true, IsCustomer = true });
            db.Warehouses.Add(new Warehouse { WhCode = tag, WhName = tag, PlantId = Home });
            db.StorageLocations.Add(new StorageLocation { WhCode = tag, LocationCode = tag, LocationName = tag });
            await db.SaveChangesAsync();

            db.PurchaseRequests.Add(new PurchaseRequest { PurchaseRequestId = tag + "PR", PlantId = plant, RequestDate = Day, RequestedBy = UserId,
                Lines = { new PurchaseRequestLine { LineNo = 1, ProductCode = tag, RequestQty = SourceQty, UomCode = "PC", StockQty = SourceQty, StockUomCode = "PC" } } });
            db.PurchaseOrders.Add(new PurchaseOrder { PurchaseOrderId = tag + "PO", PlantId = plant, OrderDate = Day, SupplierCode = tag, CreatedBy = UserId,
                Lines = { new PurchaseOrderLine { LineNo = 1, ProductCode = tag, OrderQty = SourceQty, UomCode = "PC", StockQty = SourceQty, StockUomCode = "PC" } } });
            db.GoodsReceipts.Add(new GoodsReceipt { GoodsReceiptId = tag + "GR", PlantId = plant, ReceiptDate = Day, SupplierCode = tag, CreatedBy = UserId, TypeCode = "PI",
                Lines = { new GoodsReceiptLine { LineNo = 1, ProductCode = tag, ReceiptQty = SourceQty, UomCode = "PC", StockQty = SourceQty, StockUomCode = "PC" } } });
            db.SalesOrders.Add(new SalesOrder { SalesOrderId = tag + "SO", PlantId = plant, OrderDate = Day, CompanyCode = tag, CreatedBy = UserId,
                Lines = { new SalesOrderLine { LineNo = 1, ProductCode = tag, OrderQty = SourceQty, UomCode = "PC", StockQty = SourceQty, StockUomCode = "PC" } } });
            db.GoodsShipments.Add(new GoodsShipment { GoodsShipmentId = tag + "GS", PlantId = plant, ShipDate = Day, CompanyCode = tag, CreatedBy = UserId, TypeCode = "GS",
                Lines = { new GoodsShipmentLine { LineNo = 1, ProductCode = tag, ShipQty = SourceQty, UomCode = "PC", StockQty = SourceQty, StockUomCode = "PC" } } });
            db.LoanDocs.Add(new LoanDoc { LoanDocId = tag + "LN", PlantId = plant, LoanDate = Day, TypeCode = "IB", TypeCategory = "Loan", EntityType = "Customer", EntityCode = tag, CreatedBy = UserId,
                Lines = { new LoanDocLine { LineNo = 1, ProductCode = tag, Qty = SourceQty, UomCode = "PC", StockQty = SourceQty, StockUomCode = "PC" } } });
            return await db.SaveChangesAsync();
        });
        return tag;
    }

    /// <summary>一種存檔：哪個端點、填哪張來源單、存成功時哪個累計量會變。</summary>
    private static (string Url, Dictionary<string, string> Form) Request(string flow, string tag, decimal qty)
    {
        var q = qty.ToString("0");
        var form = new Dictionary<string, string>
        {
            ["CreatedBy"] = UserId, ["Lines[0].LineNo"] = "1", ["Lines[0].ProductCode"] = tag, ["Lines[0].UomCode"] = "PC", ["Lines[0].StockUomCode"] = "PC",
            ["Lines[0].StockQty"] = q, ["Lines[0].CurrencyCode"] = "TWD", ["Lines[0].TaxCode"] = "ZXTAX", ["Lines[0].ExchangeRate"] = "1",
        };
        void Set(params (string Key, string Value)[] items) { foreach (var (k, v) in items) form[k] = v; }
        switch (flow)
        {
            case "PurchaseOrder":
                Set(("OrderDate", "2026-12-02"), ("SupplierCode", tag), ("Lines[0].OrderQty", q), ("Lines[0].PurchaseRequestId", tag + "PR"), ("Lines[0].PrLineNo", "1")); break;
            case "GoodsReceipt":
                Set(("ReceiptDate", "2026-12-02"), ("SupplierCode", tag), ("Lines[0].ReceiptQty", q), ("Lines[0].QtyGood", q), ("Lines[0].WhCode", tag), ("Lines[0].LocationCode", tag),
                    ("Lines[0].PurchaseOrderId", tag + "PO"), ("Lines[0].PoLineNo", "1")); break;
            case "GoodsReturn":
                Set(("ReturnDate", "2026-12-02"), ("SupplierCode", tag), ("Lines[0].ReturnQty", q), ("Lines[0].WhCode", tag), ("Lines[0].LocationCode", tag),
                    ("Lines[0].GoodsReceiptId", tag + "GR"), ("Lines[0].ReceiptLineNo", "1")); break;
            case "GoodsShipment":
                Set(("ShipDate", "2026-12-02"), ("CompanyCode", tag), ("Lines[0].ShipQty", q), ("Lines[0].SalesOrderId", tag + "SO"), ("Lines[0].SoLineNo", "1")); break;
            case "SalesReturn":
                Set(("ReturnDate", "2026-12-02"), ("CompanyCode", tag), ("Lines[0].ReturnQty", q), ("Lines[0].GoodsShipmentId", tag + "GS"), ("Lines[0].ShipmentLineNo", "1")); break;
            case "LoanDoc":
                Set(("LoanDate", "2026-12-02"), ("TypeCode", "BR"), ("EntityType", "Customer"), ("EntityCode", tag), ("Lines[0].Qty", q), ("Lines[0].WhCode", tag), ("Lines[0].LocationCode", tag),
                    ("Lines[0].SourceDocId", tag + "LN"), ("Lines[0].SourceLineNo", "1")); break;
        }
        return ($"/{flow}/Save", form);
    }

    /// <summary>（來源單的累計量, 新存的單據數）。借出單的累計量到過帳才變，存檔時只看單據數。</summary>
    private Task<(decimal Accumulated, int Documents)> StateAsync(string flow, string tag) => DbAsync(async db => flow switch
    {
        "PurchaseOrder" => (await db.PurchaseRequestLines.Where(l => l.PurchaseRequestId == tag + "PR").SumAsync(l => l.OrderedQty),
                            await db.PurchaseOrderLines.CountAsync(l => l.PurchaseRequestId == tag + "PR")),
        "GoodsReceipt" => (await db.PurchaseOrderLines.Where(l => l.PurchaseOrderId == tag + "PO").SumAsync(l => l.ReceivedQty),
                           await db.GoodsReceiptLines.CountAsync(l => l.PurchaseOrderId == tag + "PO")),
        "GoodsReturn" => (await db.GoodsReceiptLines.Where(l => l.GoodsReceiptId == tag + "GR").SumAsync(l => l.ReturnedQty),
                          await db.GoodsReturnLines.CountAsync(l => l.GoodsReceiptId == tag + "GR")),
        "GoodsShipment" => (await db.SalesOrderLines.Where(l => l.SalesOrderId == tag + "SO").SumAsync(l => l.ShippedQty),
                            await db.GoodsShipmentLines.CountAsync(l => l.SalesOrderId == tag + "SO")),
        "SalesReturn" => (await db.GoodsShipmentLines.Where(l => l.GoodsShipmentId == tag + "GS").SumAsync(l => l.ReturnedQty),
                          await db.SalesReturnLines.CountAsync(l => l.GoodsShipmentId == tag + "GS")),
        _ => (0m, await db.LoanDocLines.CountAsync(l => l.SourceDocId == tag + "LN")),
    });

    private static readonly string[] Suffixes = ["PR", "PO", "GR", "SO", "GS", "LN"];
    public static TheoryData<string> Flows => new("PurchaseOrder", "GoodsReceipt", "GoodsReturn", "GoodsShipment", "SalesReturn", "LoanDoc");

    [Theory, MemberData(nameof(Flows))]
    public async Task 引用別廠的單_擋下且不改它的累計量(string flow)
    {
        var client = await LimitedClientAsync();
        var tag = await SeedAsync(Foreign);
        // 量在範圍內與超量各送一次：超量那次會走到「超過來源單數量」的訊息
        foreach (var qty in new[] { 3m, SourceQty + 1000m })
        {
            var (url, form) = Request(flow, tag, qty);
            var (_, body) = await PostAsync(client, url, form);
            var text = WebUtility.HtmlDecode(System.Text.RegularExpressions.Regex.Unescape(body));

            Assert.True(Suffixes.Any(s => text.Contains(PzText.Get("RefVal_DocumentNotInPlant", "§", tag + s).Split('§')[1])), Head(body));
            Assert.DoesNotContain(SourceQty.ToString("0"), text);
            Assert.Equal((0m, 0), await StateAsync(flow, tag));
        }
    }

    [Theory, MemberData(nameof(Flows))]
    public async Task 引用本廠的單_照常存檔並累計_超量時講得出數量(string flow)
    {
        var client = await LimitedClientAsync();
        var tag = await SeedAsync(Home);

        var (overUrl, overForm) = Request(flow, tag, SourceQty + 1000m);
        var over = await PostAsync(client, overUrl, overForm);
        Assert.Contains(SourceQty.ToString("0"), over.Body);
        Assert.Equal((0m, 0), await StateAsync(flow, tag));

        var (url, form) = Request(flow, tag, 3m);
        var (_, body) = await PostAsync(client, url, form);
        Assert.True(body.Contains("toastSuccess"), Head(body));
        Assert.Equal((flow == "LoanDoc" ? 0m : 3m, 1), await StateAsync(flow, tag));
    }

    private static string Head(string body) => body[..Math.Min(1500, body.Length)];
}
