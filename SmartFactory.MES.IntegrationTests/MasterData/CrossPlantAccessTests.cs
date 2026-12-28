using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.ActionConstraints;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.IntegrationTests.MFG;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.ACT.Models;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.PUR.Models;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.MasterData;

/// <summary>
/// 只授權一個廠的人拿別廠的代碼或單號來查、存、刪（security-findings-20261226 #6）。
///
/// <para>每一案都對本廠的同一種資料再做一次：對照組要成功，否則「被擋下」可能只是請求本身就不對。</para>
/// </summary>
[Collection("ScheduleIntegration")]
public class CrossPlantAccessTests(AuthedScheduleFactory factory) : LimitedPlantUserTestBase(factory)
{
    protected override string[] MenuKeys =>
    [
        "WarehouseMaster", "ShiftMaster", "ShiftGroupMaster", "SpecialDayMaster", "WorkCenterMaster", "ToolingMaster",
        "MonthEnd", "OutsourceReceipt", "InventoryCount", "InspectionOrder", "Oee",
    ];

    private static bool Succeeded((int Status, string Body) r) => r.Status == 200 && r.Body.Contains("\"success\":true");

    /// <summary>有說沒做成：查無此頁，或回失敗並附上原因（不是直接印出資源檔的鍵）。</summary>
    private static bool Refused((int Status, string Body) r) =>
        r.Status == 404
        || r.Status is 200 or 400 && r.Body.Contains("\"success\":false")
            && Regex.Match(r.Body, "\"message\":\"([^\"]+)\"") is { Success: true } m && !Regex.IsMatch(m.Groups[1].Value, "^[A-Za-z0-9_]+$");

    private static string Show((int Status, string Body) r) => $"HTTP {r.Status} {(r.Body.Length > 300 ? r.Body[..300] : r.Body)}";

    // ── 刪除 ────────────────────────────────────────────────────────────────

    /// <summary>不照「查無資料」回報的動作與理由；其中一個已經會照規矩回報時，測試會紅，提醒把它移除。</summary>
    private static readonly Dictionary<string, string> DeleteExceptions = new()
    {
        ["SavedQuery.Delete"] = "「不是你的」與「不存在」一律回 403：分開回報等於能拿編號探測別人存了什麼",
    };

    /// <summary>
    /// 走訪全部刪除動作，各給一個不存在的鍵值。別廠的資料對操作者就是「查無資料」——回「刪除成功」，
    /// 他會以為自己刪掉了別廠的東西；同一筆剛被別人刪掉時也一樣。
    /// </summary>
    [Theory] [InlineData(true)] [InlineData(false)]
    public async Task 全部刪除動作_查無資料時不回報成功(bool ajax)
    {
        var client = Factory.CreateClient(new() { AllowAutoRedirect = false });
        var actions = Factory.Services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items
            .OfType<ControllerActionDescriptor>()
            .Where(a => a.MethodInfo.Name.StartsWith("Delete")
                        && a.ActionConstraints?.OfType<HttpMethodActionConstraint>().Any(c => c.HttpMethods.Contains("POST")) == true)
            .ToDictionary(a => $"{a.ControllerName}.{a.ActionName}");
        Assert.True(actions.Count >= 65, $"只走到 {actions.Count} 個刪除動作，篩選條件可能失效了");
        Assert.Empty(DeleteExceptions.Keys.Except(actions.Keys));

        static string Missing(string name, Type type) =>
            type == typeof(int) ? "2147480000" : name.Contains("date", StringComparison.OrdinalIgnoreCase) ? "1999-12-31" : "ZZ-NOT-EXIST";

        List<string> wrong = [], obsolete = [];
        foreach (var (name, a) in actions.OrderBy(x => x.Key))
        {
            var r = await PostAsync(client, $"/{a.ControllerName}/{a.ActionName}",
                a.Parameters.ToDictionary(p => p.Name, p => Missing(p.Name, p.ParameterType)), ajax);
            if (Refused(r)) { if (DeleteExceptions.ContainsKey(name)) obsolete.Add(name); }
            else if (!DeleteExceptions.ContainsKey(name)) wrong.Add($"{name} → {Show(r)}");
        }
        Assert.True(wrong.Count == 0, $"{wrong.Count} 個刪除動作沒有回報「查無資料」：\n  " + string.Join("\n  ", wrong));
        Assert.True(obsolete.Count == 0, "已經會回報，請從例外清單移除：" + string.Join("、", obsolete));
    }

    [Theory]
    [InlineData("Warehouse", "code")] [InlineData("Shift", "shiftCode")] [InlineData("ShiftGroup", "code")]
    [InlineData("WorkCenter", "workCenterCode")] [InlineData("Tooling", "toolingCode")]
    public async Task 刪除別廠的主檔_回報查無資料且資料還在(string screen, string key)
    {
        var client = await LimitedClientAsync();
        var (mine, theirs) = (NewTag(), NewTag());
        await DbAsync(db =>
        {
            foreach (var (code, plant) in new[] { (mine, Home), (theirs, Foreign) })
                db.Add(screen switch
                {
                    "Warehouse" => new Warehouse { WhCode = code, WhName = code, IsActive = true, PlantId = plant },
                    "Shift" => new Shift { ShiftCode = code, ShiftName = code, PlantId = plant },
                    "ShiftGroup" => new ShiftGroup { GroupCode = code, GroupName = code, PlantId = plant },
                    "WorkCenter" => new WorkCenter { WorkCenterCode = code, WorkCenterName = code, IsActive = true, PlantId = plant },
                    "Tooling" => (object)new Tooling { ToolingCode = code, ToolingName = code, PlantId = plant },
                    _ => throw new ArgumentOutOfRangeException(nameof(screen)),
                });
            return db.SaveChangesAsync();
        });
        Task<bool> Exists(string code) => DbAsync(db => screen switch
        {
            "Warehouse" => db.Warehouses.IgnoreQueryFilters().AnyAsync(x => x.WhCode == code),
            "Shift" => db.Shifts.IgnoreQueryFilters().AnyAsync(x => x.ShiftCode == code),
            "ShiftGroup" => db.ShiftGroups.IgnoreQueryFilters().AnyAsync(x => x.GroupCode == code),
            "WorkCenter" => db.WorkCenters.IgnoreQueryFilters().AnyAsync(x => x.WorkCenterCode == code),
            _ => db.Toolings.IgnoreQueryFilters().AnyAsync(x => x.ToolingCode == code),
        });

        var other = await PostAsync(client, $"/{screen}/Delete", new() { [key] = theirs });
        Assert.True(Refused(other), Show(other));
        Assert.True(await Exists(theirs));

        var own = await PostAsync(client, $"/{screen}/Delete", new() { [key] = mine });
        Assert.True(Succeeded(own), Show(own));
        Assert.False(await Exists(mine));
    }

    [Fact]
    public async Task 刪除別廠的特殊日_回報查無資料且資料還在()
    {
        var client = await LimitedClientAsync();
        var mine = new DateOnly(2100, 1, 1).AddDays(Random.Shared.Next(0, 9000));
        var theirs = mine.AddDays(1);
        var tag = NewTag();
        await DbAsync(db =>
        {
            db.SpecialDays.Add(new SpecialDay { Date = mine, DayType = "Holiday", Description = tag, Year = mine.Year, PlantId = Home });
            db.SpecialDays.Add(new SpecialDay { Date = theirs, DayType = "Holiday", Description = tag, Year = theirs.Year, PlantId = Foreign });
            return db.SaveChangesAsync();
        });

        var other = await PostAsync(client, "/SpecialDay/Delete", new() { ["date"] = theirs.ToString("yyyy-MM-dd") });
        var own = await PostAsync(client, "/SpecialDay/Delete", new() { ["date"] = mine.ToString("yyyy-MM-dd") });

        Assert.True(Refused(other), Show(other));
        Assert.True(Succeeded(own), Show(own));
        Assert.Equal([theirs], await DbAsync(db => db.SpecialDays.IgnoreQueryFilters().Where(x => x.Description == tag).Select(x => x.Date).ToListAsync()));
    }

    // ── 沒有廠別欄位的明細：廠別由單頭決定 ───────────────────────────────────

    [Fact]
    public async Task 別廠倉庫的儲位_查不到也改不到()
    {
        var client = await LimitedClientAsync();
        var (mine, theirs) = (NewTag(), NewTag());
        await DbAsync(db =>
        {
            foreach (var (code, plant) in new[] { (mine, Home), (theirs, Foreign) })
            {
                db.Warehouses.Add(new Warehouse { WhCode = code, WhName = code, IsActive = true, PlantId = plant });
                db.StorageLocations.Add(new StorageLocation { WhCode = code, LocationCode = code + "A", LocationName = "原名", IsActive = true });   // 儲位代碼全公司唯一
            }
            return db.SaveChangesAsync();
        });
        async Task<string> Locations(string wh) => string.Join(",", await DbAsync(db =>
            db.StorageLocations.Where(l => l.WhCode == wh).OrderBy(l => l.LocationCode).Select(l => l.LocationCode.Replace(wh, "") + "=" + l.LocationName).ToListAsync()));
        Task<(int, string)> Save(string wh, string location) =>
            PostAsync(client, "/Warehouse/SaveLocation", new() { ["whCode"] = wh, ["locationCode"] = wh + location, ["locationName"] = "改名", ["isActive"] = "true" });
        Task<(int, string)> Delete(string wh) => PostAsync(client, "/Warehouse/DeleteLocation", new() { ["whCode"] = wh, ["locationCode"] = wh + "A" });

        Assert.Equal("[]", await client.GetStringAsync($"/Warehouse/GetLocations?whCode={theirs}"));
        foreach (var r in new[] { await Save(theirs, "A"), await Save(theirs, "B"), await Delete(theirs) }) Assert.True(Refused(r), Show(r));
        Assert.Equal("A=原名", await Locations(theirs));

        Assert.Contains($"\"{mine}A\"", await client.GetStringAsync($"/Warehouse/GetLocations?whCode={mine}"));
        foreach (var r in new[] { await Save(mine, "A"), await Save(mine, "B") }) Assert.True(Succeeded(r), Show(r));
        Assert.Equal("A=改名,B=改名", await Locations(mine));
        var deleted = await Delete(mine);
        Assert.True(Succeeded(deleted), Show(deleted));
        Assert.Equal("B=改名", await Locations(mine));
    }

    /// <summary>工作日曆與排程都由班制的每日設定展開，改得到別廠的就等於改它的上班時段。</summary>
    [Fact]
    public async Task 別廠班制的每日設定_查不到也改不到()
    {
        var client = await LimitedClientAsync();
        var (mine, theirs) = (NewTag(), NewTag());
        await DbAsync(db =>
        {
            foreach (var (code, plant) in new[] { (mine, Home), (theirs, Foreign) })
            {
                db.ShiftGroups.Add(new ShiftGroup { GroupCode = code, GroupName = code, IsActive = true, PlantId = plant });
                db.ShiftGroupDays.Add(new ShiftGroupDay { GroupCode = code, DayOfWeek = 1, DailyOvertimeHours = 1 });
            }
            return db.SaveChangesAsync();
        });
        async Task<string> Days(string group) => string.Join(",", await DbAsync(async db =>
            (await db.ShiftGroupDays.Where(d => d.GroupCode == group).OrderBy(d => d.DayOfWeek).ToListAsync())
            .Select(d => $"{d.DayOfWeek}={d.DailyOvertimeHours:0}")));
        Task<(int, string)> SaveOne(string group) =>
            PostAsync(client, "/ShiftGroup/SaveDay", new() { ["groupCode"] = group, ["dayOfWeek"] = "1", ["dailyOvertimeHours"] = "2" });
        Task<(int, string)> SaveWeek(string group) =>
            PostJsonAsync(client, "/ShiftGroup/SaveDays", new { groupCode = group, days = new[] { new { dayOfWeek = 1, dailyOvertimeHours = 3 }, new { dayOfWeek = 2, dailyOvertimeHours = 3 } } });

        Assert.Equal("[]", await client.GetStringAsync($"/ShiftGroup/GetDays?groupCode={theirs}"));
        foreach (var r in new[] { await SaveOne(theirs), await SaveWeek(theirs) }) Assert.True(Refused(r), Show(r));
        Assert.Equal("1=1", await Days(theirs));

        Assert.Contains("\"dayOfWeek\":1", await client.GetStringAsync($"/ShiftGroup/GetDays?groupCode={mine}"));
        var one = await SaveOne(mine);
        Assert.True(Succeeded(one), Show(one));
        Assert.Equal("1=2", await Days(mine));
        var week = await SaveWeek(mine);
        Assert.True(Succeeded(week), Show(week));
        Assert.Equal("1=3,2=3", await Days(mine));
    }

    /// <summary>月結步驟能被別廠略過的話，那個廠少了期末調整分錄仍關得了帳。</summary>
    [Theory] [InlineData("SkipStep")] [InlineData("CompleteStep")]
    public async Task 別廠月結清單的步驟_改不到(string action)
    {
        var client = await LimitedClientAsync();
        var (mine, theirs) = (NewTag(), NewTag());
        await DbAsync(db =>
        {
            foreach (var (id, plant) in new[] { (mine, Home), (theirs, Foreign) })
                db.MonthEndChecklists.Add(new MonthEndChecklist
                {
                    ChecklistId = id, PeriodId = id[2..8], PlantId = plant,
                    Items = { new ChecklistItem { ChecklistId = id, StepNo = 1, StepName = "確認所有進貨/出貨已過帳" } },
                });
            return db.SaveChangesAsync();
        });
        Task<ChecklistItemStatus> Status(string id) => DbAsync(db => db.ChecklistItems.Where(i => i.ChecklistId == id).Select(i => i.Status).SingleAsync());
        Task<(int, string)> Act(string id) =>
            PostAsync(client, $"/MonthEnd/{action}", new() { ["checklistId"] = id, ["stepNo"] = "1", ["reason"] = "x", ["notes"] = "x" });

        var other = await Act(theirs);
        Assert.True(Refused(other), Show(other));
        Assert.Equal(ChecklistItemStatus.Pending, await Status(theirs));

        var own = await Act(mine);
        Assert.True(Succeeded(own), Show(own));
        Assert.NotEqual(ChecklistItemStatus.Pending, await Status(mine));
    }

    /// <summary>委外單價是與廠商議定的價格。</summary>
    [Fact]
    public async Task 別廠委外採購單的明細與單價_查不到()
    {
        var client = await LimitedClientAsync();
        var (mine, theirs) = (NewTag(), NewTag());
        await DbAsync(db =>
        {
            foreach (var (id, plant) in new[] { (mine, Home), (theirs, Foreign) })
                db.OutsourcePurchaseOrders.Add(new OutsourcePurchaseOrder
                {
                    OutsourcePurchaseOrderId = id, SupplierCode = "ZXSUP", OrderDate = new DateOnly(2026, 12, 1), PlantId = plant, CreatedByRoleId = RoleId,
                    Lines = { new OutsourcePurchaseOrderLine { OutsourcePurchaseOrderId = id, LineNo = 1, SourceWorkOrderId = "ZXWO", OperationSeq = 10, ProductCode = "ZXPROD", Qty = 5, UomCode = "PCS", UnitPrice = 123.5m } },
                });
            return db.SaveChangesAsync();
        });

        Assert.Equal("[]", await client.GetStringAsync($"/OutsourceReceipt/GetOpoLines?opoId={theirs}"));
        Assert.Contains("\"unitCost\":123.5", await client.GetStringAsync($"/OutsourceReceipt/GetOpoLines?opoId={mine}"));
    }

    [Fact]
    public async Task 別廠的盤點清冊_匯不出來()
    {
        var client = await LimitedClientAsync();
        var (mine, theirs) = (NewTag(), NewTag());
        await DbAsync(db =>
        {
            foreach (var (id, plant) in new[] { (mine, Home), (theirs, Foreign) })
                db.InventoryCountSheets.Add(new InventoryCountSheet
                {
                    SheetId = id, PlantId = plant, CreatedBy = UserId, CreatedByRoleId = RoleId,
                    Items = { new InventoryCountItem { SheetId = id, SeqNo = 1, ProductCode = "ZXPROD", BookQty = 7 } },
                });
            return db.SaveChangesAsync();
        });

        Assert.Equal(404, (int)(await client.GetAsync($"/InventoryCount/Export/{theirs}")).StatusCode);
        Assert.Equal(200, (int)(await client.GetAsync($"/InventoryCount/Export/{mine}")).StatusCode);
    }

    /// <summary>設備效率的機台下拉：機台沒有廠別欄位，原本列出全部廠的機台。</summary>
    [Fact]
    public async Task 設備效率的機台下拉_只有本廠的機台()
    {
        var client = await LimitedClientAsync();
        var (mine, theirs) = (NewTag(), NewTag());
        await DbAsync(db =>
        {
            foreach (var (code, plant) in new[] { (mine, Home), (theirs, Foreign) })
            {
                db.WorkCenters.Add(new WorkCenter { WorkCenterCode = code, WorkCenterName = code, IsActive = true, PlantId = plant });
                db.WorkCenterMachines.Add(new WorkCenterMachine { WorkCenterCode = code, MachineCode = code, MachineName = code });
            }
            return db.SaveChangesAsync();
        });

        var html = await client.GetStringAsync("/Oee");

        Assert.Contains(mine, html);
        Assert.DoesNotContain(theirs, html);
    }

    // ── 檢驗 ────────────────────────────────────────────────────────────────

    /// <summary>檢驗單有廠別欄位，但原本不套用廠別過濾：檢視、列印、登錄結果拿單號就到得了別廠。</summary>
    [Fact]
    public async Task 別廠的檢驗單_看不到印不出也登錄不了結果()
    {
        var client = await LimitedClientAsync();
        var (mine, theirs) = (NewTag(), NewTag());
        await DbAsync(db =>
        {
            foreach (var (id, plant) in new[] { (mine, Home), (theirs, Foreign) })
                db.InspectionOrders.Add(new InspectionOrder
                { InspectionOrderId = id, InspectionType = "FQC", PlantId = plant, SourceDocId = id, ProductCode = "ZXPROD", LotSize = 10, SampleSize = 2 });
            return db.SaveChangesAsync();
        });
        async Task<int> Get(string action, string id) => (int)(await client.GetAsync($"/InspectionOrder/{action}/{id}")).StatusCode;
        Task<(int, string)> Submit(string id) =>
            PostAsync(client, "/InspectionOrder/Submit", new() { ["id"] = id, ["ActualSampleQty"] = "2", ["FailQty"] = "0" });
        Task<string> Status(string id) => DbAsync(db => db.InspectionOrders.IgnoreQueryFilters().Where(o => o.InspectionOrderId == id).Select(o => o.Status).SingleAsync());

        Assert.Equal((404, 404), (await Get("Details", theirs), await Get("Print", theirs)));
        var other = await Submit(theirs);
        Assert.True(Refused(other), Show(other));
        Assert.Equal("Pending", await Status(theirs));

        Assert.Equal((200, 200), (await Get("Details", mine), await Get("Print", mine)));
        var own = await Submit(mine);
        Assert.True(Succeeded(own), Show(own));
        Assert.Equal("Pass", await Status(mine));
    }

    /// <summary>
    /// 上架的品檢閘門只看「這張收貨單有沒有合格紀錄」：能替別廠的收貨單登錄合格，別廠沒驗過的貨就直接進一般倉。
    /// 品號與批量一律以收貨單為準——抽樣的加嚴、減量依品號累計，應抽數依批量計算。
    /// </summary>
    [Fact]
    public async Task 進料檢驗_不能替別廠的收貨單登錄合格_品號與批量以收貨單為準()
    {
        var client = await LimitedClientAsync();
        var (mine, theirs, product) = (NewTag(), NewTag(), NewTag());
        await DbAsync(db =>
        {
            foreach (var (id, plant) in new[] { (mine, Home), (theirs, Foreign) })
                db.GoodsReceipts.Add(new GoodsReceipt
                {
                    GoodsReceiptId = id, ReceiptDate = new DateOnly(2026, 12, 1), CreatedBy = UserId, SupplierCode = "ZXSUP", Status = DocStatus.Confirmed,
                    PlantId = plant, CreatedByRoleId = RoleId,
                    Lines = { new GoodsReceiptLine { GoodsReceiptId = id, LineNo = 1, ProductCode = product, ReceiptQty = 500, UomCode = "PCS", StockQty = 500, StockUomCode = "PCS" } },
                });
            return db.SaveChangesAsync();
        });
        Task<(int, string)> Submit(string id, int line = 1) => PostAsync(client, "/InspectionOrder/SubmitIqc", new()
        {
            ["GoodsReceiptId"] = id, ["LineNo"] = line.ToString(), ["ProductCode"] = "ZX-OTHER-PRODUCT", ["LotSize"] = "1",
            ["VerificationLevel"] = "4", ["SampleQty"] = "5", ["FailQty"] = "0",
        });
        Task<List<string>> Records(string id) => DbAsync(async db =>
            (await db.InspectionOrders.IgnoreQueryFilters().Where(o => o.SourceDocId == id).ToListAsync()).Select(o => $"檢驗單 {o.PlantId} {o.ProductCode} {o.LotSize:0} {o.Status}")
            .Concat((await db.MobileIqcRecords.IgnoreQueryFilters().Where(r => r.GoodsReceiptId == id).ToListAsync()).Select(r => $"合格紀錄 {r.PlantId} {r.ProductCode} {r.Result}")).ToList());

        foreach (var r in new[] { await Submit(theirs), await Submit(mine, line: 2) }) Assert.True(Refused(r), Show(r));
        Assert.Empty(await Records(theirs));
        Assert.Empty(await Records(mine));

        var own = await Submit(mine);
        Assert.True(Succeeded(own), Show(own));
        Assert.Equal([$"檢驗單 {Home} {product} 500 Pass", $"合格紀錄 {Home} {product} Pass"], await Records(mine));
    }
}
