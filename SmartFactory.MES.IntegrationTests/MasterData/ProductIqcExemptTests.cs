using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.IntegrationTests.MFG;
using SmartFactory.MES.Modules.BAS.Models;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.MasterData;

/// <summary>
/// 產品的「免驗」從畫面設定得了（2026-12-28 補上欄位；之前只有手冊與上架、品檢的判斷）。
/// 從端點打，因為新增動作列了可綁定的欄位清單，漏列的話畫面照樣勾得到、存進去卻是沒勾。
/// </summary>
[Collection("ScheduleIntegration")]
public class ProductIqcExemptTests(AuthedScheduleFactory factory) : LimitedPlantUserTestBase(factory)
{
    protected override string[] MenuKeys => ["ProductMaster"];

    [Fact]
    public async Task 免驗_新增與修改都存得進去_重開表單照樣顯示()
    {
        var client = await LimitedClientAsync();
        var code = NewTag();
        await DbAsync(async db =>
        {
            if (!await db.Uoms.AnyAsync(u => u.UomCode == "PC")) db.Uoms.Add(new Uom { UomCode = "PC", UomName = "個", DecimalPlaces = 4 });
            db.ProductCategories.Add(new ProductCategory { CategoryCode = code, CategoryName = code });
            return await db.SaveChangesAsync();
        });
        Task<(int Status, string Body)> Save(string url, bool exempt) => PostAsync(client, url, new()
        {
            ["ProductCode"] = code, ["ProductName"] = code, ["StockUom"] = "PC", ["CategoryCode"] = code, ["selectedCategories"] = code,
            ["IsActive"] = "true", ["IqcExempt"] = exempt ? "true" : "false",
        });
        async Task<(bool Saved, bool Shown)> StateAsync()
        {
            var form = WebUtility.HtmlDecode(await client.GetStringAsync($"/Product/Edit?code={code}"));
            var box = Regex.Match(form, "<input[^>]*type=\"checkbox\"[^>]*name=\"IqcExempt\"[^>]*>");
            Assert.True(box.Success, "產品表單沒有免驗欄位");
            return (await DbAsync(db => db.Products.Where(p => p.ProductCode == code).Select(p => p.IqcExempt).SingleAsync()), box.Value.Contains("checked"));
        }

        var created = await Save("/Product/Create", true);
        Assert.True(created.Body.Contains("\"success\":true"), created.Body[..Math.Min(800, created.Body.Length)]);
        Assert.Equal((true, true), await StateAsync());

        Assert.Contains("\"success\":true", (await Save($"/Product/Edit?code={code}", false)).Body);
        Assert.Equal((false, false), await StateAsync());
    }
}
