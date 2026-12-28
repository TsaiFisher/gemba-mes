using System.Net;
using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.IntegrationTests.MasterData;
using SmartFactory.MES.IntegrationTests.MFG;
using SmartFactory.MES.Modules._Shared;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.INV;

/// <summary>
/// 客供倉與其他倉庫之間不可互搬（2026-12-28 使用者裁決）：調撥單、改倉庫類型、刪掉有庫存的儲位，
/// 從端點打進真的資料庫。規則本身的各種組合在單元測試。
/// </summary>
[Collection("ScheduleIntegration")]
public class CustomerSuppliedTransferTests(AuthedScheduleFactory factory) : LimitedPlantUserTestBase(factory)
{
    protected override string[] MenuKeys => ["StockTransfer", "WarehouseMaster"];

    /// <summary>一般倉一個儲位（{tag}A）、客供倉兩個儲位（{tag}C、{tag}D），客供料 10 個在 {tag}C。</summary>
    private async Task<string> SeedAsync()
    {
        var tag = NewTag();
        await DbAsync(async db =>
        {
            db.CurrentPlantId = Home;
            if (!await db.Uoms.AnyAsync(u => u.UomCode == "PC")) db.Uoms.Add(new Uom { UomCode = "PC", UomName = "個", DecimalPlaces = 4 });
            db.ProductCategories.Add(new ProductCategory { CategoryCode = tag, CategoryName = tag, CostMethod = CostMethod.MovingAverage });
            db.Products.Add(new Product { ProductCode = tag, ProductName = tag, StockUom = "PC", CategoryCode = tag });
            db.Warehouses.Add(new Warehouse { WhCode = tag + "R", WhName = tag, PlantId = Home, WarehouseType = WarehouseType.Raw });
            db.Warehouses.Add(new Warehouse { WhCode = tag + "S", WhName = tag, PlantId = Home, WarehouseType = WarehouseType.CustomerSupplied });
            foreach (var (wh, loc) in new[] { ("R", "A"), ("S", "C"), ("S", "D") })
                db.StorageLocations.Add(new StorageLocation { WhCode = tag + wh, LocationCode = tag + loc, LocationName = loc });
            db.Inventories.Add(new Inventory { PlantId = Home, ProductCode = tag, LocationCode = tag + "C", LotNo = "", QtyOnHand = 10 });
            return await db.SaveChangesAsync();
        });
        return tag;
    }

    private Task<Dictionary<string, decimal>> StockAsync(string product) => DbAsync(db => db.Inventories.IgnoreQueryFilters()
        .Where(i => i.ProductCode == product && i.QtyOnHand != 0).ToDictionaryAsync(i => i.LocationCode, i => i.QtyOnHand));

    [Fact]
    public async Task 調撥單_客供倉調到一般倉被擋_調到另一個客供儲位照常過帳()
    {
        var client = await LimitedClientAsync();
        var tag = await SeedAsync();
        Task<(int Status, string Body)> Save(string to) => PostAsync(client, "/StockTransfer/Save", new()
        {
            ["TransferDate"] = DateTime.UtcNow.ToString("yyyy-MM-dd"), ["CreatedBy"] = UserId,
            ["Lines[0].ProductCode"] = tag, ["Lines[0].Qty"] = "4", ["Lines[0].UomCode"] = "PC",
            ["Lines[0].FromWhCode"] = tag + "S", ["Lines[0].FromLocationCode"] = tag + "C",
            ["Lines[0].ToWhCode"] = tag + (to == "A" ? "R" : "S"), ["Lines[0].ToLocationCode"] = tag + to,
        });

        var blocked = await Save("A");
        Assert.Contains(PzText.Get("Inv_CustomerSuppliedTransferBlockedFmt", tag, tag + "C", tag + "A"), WebUtility.HtmlDecode(blocked.Body));
        Assert.Equal(new() { [tag + "C"] = 10m }, await StockAsync(tag));
        Assert.False(await DbAsync(db => db.StockTransferLines.AnyAsync(l => l.ProductCode == tag)));

        var allowed = await Save("D");
        Assert.True(allowed.Body.Contains("toastSuccess"), allowed.Body[..Math.Min(600, allowed.Body.Length)]);
        Assert.Equal(new() { [tag + "C"] = 6m, [tag + "D"] = 4m }, await StockAsync(tag));
    }

    [Fact]
    public async Task 倉庫_有庫存時改不了類型也刪不了儲位_出清後可以()
    {
        var client = await LimitedClientAsync();
        var tag = await SeedAsync();
        var wh = tag + "S";
        Task<(int Status, string Body)> ChangeType() => PostAsync(client, $"/Warehouse/Edit?code={wh}", new()
        { ["WhCode"] = wh, ["WhName"] = "changed", ["WarehouseType"] = "Raw", ["IsActive"] = "true" });
        Task<(int Status, string Body)> DeleteLocation() => PostAsync(client, "/Warehouse/DeleteLocation", new()
        { ["whCode"] = wh, ["locationCode"] = tag + "C" });
        Task<(WarehouseType Type, bool HasLocation)> State() => DbAsync(async db => (
            await db.Warehouses.IgnoreQueryFilters().Where(w => w.WhCode == wh).Select(w => w.WarehouseType).SingleAsync(),
            await db.StorageLocations.AnyAsync(l => l.LocationCode == tag + "C")));

        Assert.DoesNotContain("\"success\":true", (await ChangeType()).Body);
        Assert.Contains("\"success\":false", (await DeleteLocation()).Body);
        Assert.Equal((WarehouseType.CustomerSupplied, true), await State());

        await DbAsync(db => db.Inventories.IgnoreQueryFilters().Where(i => i.ProductCode == tag)
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.QtyOnHand, 0m)));

        Assert.Contains("\"success\":true", (await ChangeType()).Body);
        Assert.Contains("\"success\":true", (await DeleteLocation()).Body);
        Assert.Equal((WarehouseType.Raw, false), await State());
    }
}
