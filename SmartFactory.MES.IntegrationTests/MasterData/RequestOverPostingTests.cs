using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.IntegrationTests.MFG;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.MFG.Models;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.MasterData;

/// <summary>
/// 請求多帶欄位：新增動作直接以實體當參數時，伺服器決定的欄位不得由請求指定
/// （security-findings-20261226 #3）。
///
/// <para>凡是「多帶之後要存得進去、但值不採用」的案例，都另有一組不多帶的對照
/// ——表單本身就存不進去時會紅在對照組，不會被誤認成擋下了。</para>
/// </summary>
[Collection("ScheduleIntegration")]
public class RequestOverPostingTests(AuthedScheduleFactory factory) : LimitedPlantUserTestBase(factory)
{
    protected override string[] MenuKeys =>
    [
        "WarehouseMaster", "SpecialDayMaster", "PlannedDowntime", "MrpRun", "DocumentApprovalConfig", "ApprovalTemplateSetting",
        "Schedule", "ShiftMaster", "VendorEvaluation", "Routing", "WorkCalendar", "VendorPriceList", "CompanyMaster",
        "BankAccount", "MaterialSlip", "Ncr", "InventoryCount", "Instrument", "InspectionSpec",
    ];

    private const string LongAgo = "2020-01-01T00:00:00Z";
    private static string Saved(int status, string body) => $"沒有存進去：HTTP {status} {(body.Length > 600 ? body[..600] : body)}";

    // ── 廠別 ────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("Warehouse", false)] [InlineData("Warehouse", true)]
    [InlineData("SpecialDay", false)] [InlineData("SpecialDay", true)]
    [InlineData("PlannedDowntime", false)] [InlineData("PlannedDowntime", true)]
    [InlineData("MrpRun", false)] [InlineData("MrpRun", true)]
    [InlineData("Routing", false)] [InlineData("Routing", true)]
    [InlineData("WorkCalendar", false)] [InlineData("WorkCalendar", true)]
    [InlineData("DocumentApprovalConfig", false)] [InlineData("DocumentApprovalConfig", true)]
    [InlineData("ApprovalTemplate", false)] [InlineData("ApprovalTemplate", true)]
    public async Task 新增時自帶別廠的PlantId_一律存進登入廠(string screen, bool forged)
    {
        var client = await LimitedClientAsync();
        var tag = NewTag();
        var day = new DateOnly(2090, 1, 1).AddDays(Random.Shared.Next(1, 3000));
        var dayType = await DbAsync(async db =>
        {
            if (!await db.WorkCenters.IgnoreQueryFilters().AnyAsync(w => w.WorkCenterCode == "ZXWC"))
            {
                db.ShiftGroups.Add(new ShiftGroup { GroupCode = "ZXSG", GroupName = "ZXSG", IsDefault = true, IsActive = true, PlantId = Home });
                db.WorkCenters.Add(new WorkCenter { WorkCenterCode = "ZXWC", WorkCenterName = "ZXWC", ShiftGroupCode = "ZXSG", IsActive = true, PlantId = Home });
                await db.SaveChangesAsync();
            }
            return await db.CodeEntries.Where(c => c.Category == "special_day_type" && c.IsActive).Select(c => c.Code).FirstOrDefaultAsync();
        });
        Dictionary<string, string> form = screen switch
        {
            "Warehouse" => new() { ["WhCode"] = tag, ["WhName"] = tag, ["IsActive"] = "true" },
            "SpecialDay" => new() { ["Date"] = day.ToString("yyyy-MM-dd"), ["DayType"] = dayType ?? "Holiday", ["Description"] = tag },
            "PlannedDowntime" => new() { ["WorkCenterId"] = "ZXWC", ["StartTime"] = "2090-01-01T08:00", ["EndTime"] = "2090-01-01T09:00", ["Reason"] = tag, ["IsActive"] = "true" },
            "MrpRun" => new() { ["Remarks"] = tag },
            "Routing" => new() { ["RoutingId"] = tag, ["RoutingName"] = tag, ["BatchSize"] = "1", ["IsActive"] = "true" },
            "WorkCalendar" => new() { ["Date"] = day.ToString("yyyy-MM-dd"), ["ShiftGroupCode"] = "ZXSG", ["TM_WKS"] = "8", ["TM_WKO"] = "0", ["Note"] = tag },
            "DocumentApprovalConfig" => new() { ["DocumentType"] = tag, ["DocumentTypeName"] = tag, ["IsApprovalRequired"] = "false" },
            "ApprovalTemplate" => new() { ["Name"] = tag },
            _ => throw new ArgumentOutOfRangeException(nameof(screen)),
        };
        if (forged) form["PlantId"] = Foreign;

        var (status, body) = await PostAsync(client, $"/{screen}/Create", form);

        var saved = await DbAsync(db => screen switch
        {
            "Warehouse" => db.Warehouses.IgnoreQueryFilters().Where(x => x.WhCode == tag).Select(x => x.PlantId).ToListAsync(),
            "SpecialDay" => db.SpecialDays.IgnoreQueryFilters().Where(x => x.Description == tag).Select(x => x.PlantId).ToListAsync(),
            "PlannedDowntime" => db.Set<PlannedDowntime>().IgnoreQueryFilters().Where(x => x.Reason == tag).Select(x => x.PlantId).ToListAsync(),
            "MrpRun" => db.MrpRuns.IgnoreQueryFilters().Where(x => x.Remarks == tag).Select(x => x.PlantId).ToListAsync(),
            "Routing" => db.Routings.IgnoreQueryFilters().Where(x => x.RoutingId == tag).Select(x => x.PlantId).ToListAsync(),
            "WorkCalendar" => db.Set<WorkCalendar>().IgnoreQueryFilters().Where(x => x.Note == tag).Select(x => x.PlantId).ToListAsync(),
            "DocumentApprovalConfig" => db.DocumentApprovalConfigs.IgnoreQueryFilters().Where(x => x.DocumentType == tag).Select(x => x.PlantId).ToListAsync(),
            _ => db.ApprovalTemplates.IgnoreQueryFilters().Where(x => x.Name == tag).Select(x => x.PlantId).ToListAsync(),
        });
        Assert.True(saved.Count == 1, Saved(status, body));
        Assert.Equal(Home, saved[0]);
    }

    /// <summary>
    /// 停機計畫與工作日曆有參照檢查，只換廠別存不進去；連工作中心、班制都換成別廠的就全部對得上，
    /// 原本真的能替別廠安排停機、改日曆，進而改變它的排程結果。
    /// </summary>
    [Theory] [InlineData("PlannedDowntime")] [InlineData("WorkCalendar")]
    public async Task 整組欄位都換成別廠的_別廠不會多出資料(string screen)
    {
        var client = await LimitedClientAsync();
        var tag = NewTag();
        await DbAsync(db =>
        {
            db.ShiftGroups.Add(new ShiftGroup { GroupCode = tag, GroupName = tag, IsActive = true, PlantId = Foreign });
            db.WorkCenters.Add(new WorkCenter { WorkCenterCode = tag, WorkCenterName = tag, ShiftGroupCode = tag, IsActive = true, PlantId = Foreign });
            return db.SaveChangesAsync();
        });

        await PostAsync(client, $"/{screen}/Create", screen == "PlannedDowntime"
            ? new() { ["PlantId"] = Foreign, ["WorkCenterId"] = tag, ["StartTime"] = "2090-01-01T08:00", ["EndTime"] = "2090-01-01T09:00", ["Reason"] = tag, ["IsActive"] = "true" }
            : new() { ["PlantId"] = Foreign, ["WorkCenterId"] = tag, ["ShiftGroupCode"] = tag, ["Date"] = "2090-01-02", ["TM_WKS"] = "8", ["TM_WKO"] = "0", ["Note"] = tag });

        Assert.Equal(0, await DbAsync(async db =>
            await db.Set<PlannedDowntime>().IgnoreQueryFilters().CountAsync(x => x.PlantId == Foreign && x.Reason == tag)
            + await db.Set<WorkCalendar>().IgnoreQueryFilters().CountAsync(x => x.PlantId == Foreign && x.Note == tag)));
    }

    [Fact]
    public async Task 對沒有權限的廠執行排程_被拒絕且沒有執行()
    {
        var client = await LimitedClientAsync();
        Task<int> Logs() => DbAsync(db => db.ScheduleRunLogs.CountAsync(l => l.PlantId == Foreign));
        var before = await Logs();

        var (status, _) = await PostAsync(client, "/Schedule/Run", new() { ["plantId"] = Foreign, ["rule"] = "Priority" });

        Assert.Equal(403, status);
        Assert.Equal(before, await Logs());
        // 對照：同一個人對自己的廠可以執行，不是整個動作都壞了
        Assert.NotEqual(403, (await PostAsync(client, "/Schedule/Run", new() { ["plantId"] = Home, ["rule"] = "Priority" })).Status);
    }

    [Theory] [InlineData("Index")] [InlineData("RunPreview")] [InlineData("RunHistory")]
    public async Task 查沒有權限的廠的排程_被拒絕(string action)
    {
        var client = await LimitedClientAsync();
        Assert.Equal(403, (int)(await client.GetAsync($"/Schedule/{action}?plantId={Foreign}")).StatusCode);
        Assert.Equal(200, (int)(await client.GetAsync($"/Schedule/{action}?plantId={Home}")).StatusCode);
        Assert.Equal(200, (int)(await client.GetAsync($"/Schedule/{action}")).StatusCode);
    }

    // ── 簽核與資格 ───────────────────────────────────────────────────────────

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增廠商評鑑自帶已核准_存成草稿(bool forged)
    {
        var client = await LimitedClientAsync();
        var sup = await NewSupplierAsync();
        var form = EvaluationForm(sup);
        if (forged) { form["ApprovalStatus"] = nameof(DocumentApprovalStatus.Approved); form["ApprovalRequestId"] = "FAKE-REQ"; }

        var (status, body) = await PostAsync(client, "/VendorEvaluation/Save", form);

        var saved = await DbAsync(db => db.VendorEvaluations.IgnoreQueryFilters().Where(v => v.SupplierCode == sup)
            .Select(v => new { v.ApprovalStatus, v.ApprovalRequestId }).ToListAsync());
        Assert.True(saved.Count == 1, Saved(status, body));
        Assert.Equal(DocumentApprovalStatus.Draft, saved[0].ApprovalStatus);
        Assert.Null(saved[0].ApprovalRequestId);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增往來對象自帶合格資格_存成未評核(bool forged)
    {
        var client = await LimitedClientAsync();
        var tag = NewTag();
        var form = new Dictionary<string, string> { ["CompanyCode"] = tag, ["CompanyName"] = tag, ["IsSupplier"] = "true", ["IsActive"] = "true" };
        if (forged) { form["QualificationStatus"] = nameof(SupplierQualificationStatus.Qualified); form["QualificationExpiry"] = "2099-12-31"; }

        var (status, body) = await PostAsync(client, "/Company/Create", form);

        var saved = await DbAsync(db => db.Companies.Where(c => c.CompanyCode == tag).Select(c => new { c.QualificationStatus, c.QualificationExpiry }).ToListAsync());
        Assert.True(saved.Count == 1, Saved(status, body));
        Assert.Equal(SupplierQualificationStatus.Unqualified, saved[0].QualificationStatus);
        Assert.Null(saved[0].QualificationExpiry);
    }

    // ── 夾帶關聯主檔 ─────────────────────────────────────────────────────────

    /// <summary>只有「廠商報價」等單一權限的人，不得順帶建出別的主檔；往來對象預設就是已核准，等於繞過簽核。</summary>
    [Theory]
    [InlineData("VendorPriceList")] [InlineData("VendorEvaluation")] [InlineData("CompanyContact")] [InlineData("DocumentApprovalConfig")] [InlineData("ApprovalStep")]
    public async Task 夾帶關聯主檔_主檔不會被建立而本單照存(string screen)
    {
        var client = await LimitedClientAsync();
        var (tag, sup, product) = (NewTag(), await NewSupplierAsync(), await NewProductAsync());
        var template = NewTag();
        await DbAsync(async db =>
        {
            if (!await db.Currencies.AnyAsync(c => c.CurrencyCode == "TWD")) db.Currencies.Add(new Currency { CurrencyCode = "TWD", CurrencyName = "TWD" });
            db.ApprovalTemplates.Add(new ApprovalTemplate { Id = template, Name = template, PlantId = Home, CreatedByRoleId = RoleId });
            return await db.SaveChangesAsync();
        });
        Dictionary<string, string> Company(string prefix) => new()
        { [$"{prefix}.CompanyCode"] = tag, [$"{prefix}.CompanyName"] = tag, [$"{prefix}.IsSupplier"] = "true", [$"{prefix}.IsActive"] = "true" };
        Dictionary<string, string> Template(string prefix) => new() { [$"{prefix}.Id"] = tag, [$"{prefix}.Name"] = tag };

        var (url, form, extra) = screen switch
        {
            "VendorPriceList" => ("/VendorPriceList/Save",
                new Dictionary<string, string> { ["Id"] = "0", ["SupplierCode"] = sup, ["ProductCode"] = product, ["CurrencyCode"] = "TWD", ["UnitPrice"] = "1", ["ValidFrom"] = "2026-01-01", ["IsActive"] = "true" },
                Company("Supplier").Append(new("Product.ProductCode", tag)).Append(new("Product.ProductName", tag)).Append(new("Product.StockUom", "PCS"))),
            "VendorEvaluation" => ("/VendorEvaluation/Save", EvaluationForm(sup), Company("Supplier")),
            "CompanyContact" => ("/Company/SaveContact",
                new Dictionary<string, string> { ["Id"] = "0", ["CompanyCode"] = sup, ["ContactName"] = "聯絡人" }, Company("Company")),
            "DocumentApprovalConfig" => ("/DocumentApprovalConfig/Create",
                new Dictionary<string, string> { ["DocumentType"] = template, ["DocumentTypeName"] = template, ["IsApprovalRequired"] = "true", ["ApprovalTemplateId"] = template }, Template("ApprovalTemplate")),
            "ApprovalStep" => ("/ApprovalTemplate/AddStep",
                new Dictionary<string, string> { ["TemplateId"] = template, ["ApproverType"] = "User", ["TargetUserId"] = UserId }, Template("Template")),
            _ => throw new ArgumentOutOfRangeException(nameof(screen)),
        };
        foreach (var (k, v) in extra) form[k] = v;

        var (status, body) = await PostAsync(client, url, form);

        var (companies, products, templates) = await DbAsync(async db => (
            await db.Companies.IgnoreQueryFilters().CountAsync(c => c.CompanyCode == tag),
            await db.Products.IgnoreQueryFilters().CountAsync(p => p.ProductCode == tag),
            await db.ApprovalTemplates.IgnoreQueryFilters().CountAsync(t => t.Id == tag)));
        Assert.True(companies + products + templates == 0, $"夾帶的主檔被建立了：往來對象 {companies}、產品 {products}、簽核範本 {templates}（HTTP {status}）");
        var saved = await DbAsync(db => screen switch
        {
            "VendorPriceList" => db.VendorPriceLists.CountAsync(p => p.SupplierCode == sup && p.ProductCode == product),
            "VendorEvaluation" => db.VendorEvaluations.CountAsync(v => v.SupplierCode == sup),
            "CompanyContact" => db.CompanyContacts.CountAsync(c => c.CompanyCode == sup),
            "DocumentApprovalConfig" => db.DocumentApprovalConfigs.IgnoreQueryFilters().CountAsync(c => c.DocumentType == template && c.ApprovalTemplateId == template),
            _ => db.ApprovalSteps.CountAsync(s => s.TemplateId == template),
        });
        Assert.True(saved == 1, Saved(status, body));
    }

    // ── 系統計算與執行紀錄 ───────────────────────────────────────────────────

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增銀行帳戶自帶餘額_存成零(bool forged)
    {
        var client = await LimitedClientAsync();
        var tag = NewTag();
        var form = new Dictionary<string, string> { ["AccountId"] = tag, ["BankName"] = tag, ["AccountNo"] = tag, ["IsActive"] = "true" };
        if (forged) form["Balance"] = "9999999";

        var (status, body) = await PostAsync(client, "/BankAccount/Save", form);

        var saved = await DbAsync(db => db.BankAccounts.IgnoreQueryFilters().Where(a => a.AccountId == tag).Select(a => a.Balance).ToListAsync());
        Assert.True(saved.Count == 1, Saved(status, body));
        Assert.Equal(0m, saved[0]);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增發退料單自帶核准與發料紀錄_一律空白(bool forged)
    {
        var client = await LimitedClientAsync();
        var (tag, product) = (NewTag(), await NewProductAsync());
        var form = new Dictionary<string, string>
        {
            ["Category"] = nameof(MaterialSlipCategory.InternalRequisition), ["SlipDate"] = "2026-12-28", ["SourceDocType"] = "Other", ["SourceDocId"] = tag,
            ["Lines[0].LineNo"] = "1", ["Lines[0].ProductCode"] = product, ["Lines[0].RequestedQty"] = "1", ["Lines[0].UomCode"] = "PCS",
        };
        if (forged)
            foreach (var (k, v) in new Dictionary<string, string>
                     { ["ApprovedBy"] = "BOSS", ["ApprovedAt"] = LongAgo, ["IssuedBy"] = "BOSS", ["IssuedAt"] = LongAgo, ["Lines[0].SourceLineId"] = "99_99" }) form[k] = v;

        var (status, body) = await PostAsync(client, "/MaterialSlip/Save", form);

        var saved = await DbAsync(db => db.MaterialSlips.IgnoreQueryFilters().Where(s => s.SourceDocId == tag)
            .Select(s => new { s.ApprovedBy, s.ApprovedAt, s.IssuedBy, s.IssuedAt, Links = s.Lines.Select(l => l.SourceLineId).ToList() }).ToListAsync());
        Assert.True(saved.Count == 1, Saved(status, body));
        Assert.Equal((null, null, null, null), (saved[0].ApprovedBy, saved[0].ApprovedAt, saved[0].IssuedBy, saved[0].IssuedAt));
        Assert.Null(Assert.Single(saved[0].Links));   // 明細有存，但對應哪一筆工單用料由伺服器決定
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增不良單自帶核准與執行結果_一律空白(bool forged)
    {
        var client = await LimitedClientAsync();
        var (tag, product) = (NewTag(), await NewProductAsync());
        var form = new Dictionary<string, string>
        { ["SourceType"] = "Manual", ["ProductCode"] = product, ["Qty"] = "1", ["UomCode"] = "PCS", ["Disposition"] = "UseAsIs", ["Remarks"] = tag };
        string[] links = ["ScrapDocId", "ReworkWorkOrderId", "GoodsReturnId", "OutsourceReworkId"];
        if (forged)
        {
            foreach (var k in links) form[k] = "FAKE";
            foreach (var k in new[] { "ApprovedBy", "ExecutedBy", "ApprovalRequestId" }) form[k] = "BOSS";
            foreach (var k in new[] { "ApprovedAt", "ExecutedAt", "ClosedAt" }) form[k] = LongAgo;
        }

        var (status, body) = await PostAsync(client, "/Ncr/Create", form);

        var saved = await DbAsync(db => db.NonConformanceReports.IgnoreQueryFilters().Where(n => n.Remarks == tag).ToListAsync());
        Assert.True(saved.Count == 1, Saved(status, body));
        var n = saved[0];
        Assert.Equal([], new object?[]
        {
            n.ScrapDocId, n.ReworkWorkOrderId, n.GoodsReturnId, n.OutsourceReworkId,
            n.ApprovedBy, n.ApprovedAt, n.ApprovalRequestId, n.ExecutedBy, n.ExecutedAt, n.ClosedAt,
        }.Where(v => v != null));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增盤點單自帶結案資料_一律空白(bool forged)
    {
        var client = await LimitedClientAsync();
        var tag = NewTag();
        var form = new Dictionary<string, string> { ["CountMode"] = "WithoutSheet", ["Remarks"] = tag };
        if (forged) { form["AdjustmentDocId"] = "FAKE"; form["ClosedBy"] = "BOSS"; form["ClosedAt"] = LongAgo; }

        var (status, body) = await PostAsync(client, "/InventoryCount/Create", form);

        var saved = await DbAsync(db => db.InventoryCountSheets.IgnoreQueryFilters().Where(s => s.Remarks == tag)
            .Select(s => new { s.AdjustmentDocId, s.ClosedBy, s.ClosedAt }).ToListAsync());
        Assert.True(saved.Count == 1, Saved(status, body));
        Assert.Equal((null, null, null), (saved[0].AdjustmentDocId, saved[0].ClosedBy, saved[0].ClosedAt));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增需求計算自帶執行紀錄_一律空白(bool forged)
    {
        var client = await LimitedClientAsync();
        var tag = NewTag();
        var form = new Dictionary<string, string> { ["Remarks"] = tag };
        if (forged) { form["ExecutedBy"] = "BOSS"; form["ExecutedAt"] = LongAgo; form["IsDirty"] = "true"; }

        var (status, body) = await PostAsync(client, "/MrpRun/Create", form);

        var saved = await DbAsync(db => db.MrpRuns.IgnoreQueryFilters().Where(r => r.Remarks == tag)
            .Select(r => new { r.ExecutedBy, r.ExecutedAt, r.IsDirty }).ToListAsync());
        Assert.True(saved.Count == 1, Saved(status, body));
        Assert.Equal((null, null, false), (saved[0].ExecutedBy, saved[0].ExecutedAt, saved[0].IsDirty));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增時自帶資料範圍_以登入者的角色與部門為準(bool forged)
    {
        var client = await LimitedClientAsync();
        var tag = NewTag();
        var form = new Dictionary<string, string> { ["Remarks"] = tag };
        if (forged) { form["CreatedByRoleId"] = "SOMEONE-ELSE"; form["OrganizationUnitPath"] = "/Other/Dept"; }

        var (status, body) = await PostAsync(client, "/MrpRun/Create", form);

        var saved = await DbAsync(db => db.MrpRuns.IgnoreQueryFilters().Where(r => r.Remarks == tag)
            .Select(r => new { r.CreatedByRoleId, r.OrganizationUnitPath }).ToListAsync());
        Assert.True(saved.Count == 1, Saved(status, body));
        Assert.Equal(RoleId, saved[0].CreatedByRoleId);
        Assert.True(string.IsNullOrEmpty(saved[0].OrganizationUnitPath), $"部門路徑被採用：{saved[0].OrganizationUnitPath}");
    }

    // ── 夾帶明細 ─────────────────────────────────────────────────────────────

    /// <summary>明細另有自己的入口與檢查（途程的用料不可等於自己、盤點的初盤人與複盤人不可同一人……），不得在主檔表單裡順帶建出來。</summary>
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增途程夾帶工序_不會繞過用料檢查寫進去(bool forged)
    {
        var client = await LimitedClientAsync();
        var (tag, product) = (NewTag(), await NewProductAsync());
        var form = new Dictionary<string, string> { ["RoutingId"] = tag, ["RoutingName"] = tag, ["ProductCode"] = product, ["BatchSize"] = "1", ["IsActive"] = "true" };
        if (forged)
            foreach (var (k, v) in new Dictionary<string, string>
                     { ["RoutingId"] = tag, ["OperationSeq"] = "10", ["OperationName"] = "X", ["WorkCenterId"] = "ZXWC", ["UomCode"] = "PCS", ["Boms[0].RoutingId"] = tag, ["Boms[0].OperationSeq"] = "10", ["Boms[0].BomSeq"] = "1", ["Boms[0].ProductCode"] = product, ["Boms[0].Quantity"] = "1", ["Boms[0].UomCode"] = "PCS" })
                form[$"Operations[0].{k}"] = v;

        var (status, body) = await PostAsync(client, "/Routing/Create", form);

        var (saved, ops, boms) = await DbAsync(async db => (
            await db.Routings.IgnoreQueryFilters().CountAsync(r => r.RoutingId == tag),
            await db.RoutingOperations.IgnoreQueryFilters().CountAsync(o => o.RoutingId == tag),
            await db.Set<RoutingBom>().IgnoreQueryFilters().CountAsync(b => b.RoutingId == tag)));
        Assert.True(saved == 1, Saved(status, body));
        Assert.Equal((0, 0), (ops, boms));
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增盤點單夾帶已盤明細_不會寫進去(bool forged)
    {
        var client = await LimitedClientAsync();
        var (tag, product) = (NewTag(), await NewProductAsync());
        var form = new Dictionary<string, string> { ["CountMode"] = "WithoutSheet", ["Remarks"] = tag };
        if (forged)
            foreach (var (k, v) in new Dictionary<string, string>
                     { ["SheetId"] = "X", ["SeqNo"] = "1", ["ProductCode"] = product, ["BookQty"] = "0", ["FirstCountQty"] = "999", ["FirstCountedBy"] = "SOMEONE", ["RecountQty"] = "999", ["RecountedBy"] = "BOSS", ["ItemStatus"] = "Recounted" })
                form[$"Items[0].{k}"] = v;

        var (status, body) = await PostAsync(client, "/InventoryCount/Create", form);

        var sheet = await DbAsync(db => db.InventoryCountSheets.IgnoreQueryFilters().Include(s => s.Items).Where(s => s.Remarks == tag).ToListAsync());
        Assert.True(sheet.Count == 1, Saved(status, body));
        Assert.Empty(sheet[0].Items);
    }

    /// <summary>量具全公司共用，序號則屬於各廠：夾帶序號原本能直接寫進別廠。</summary>
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增量具夾帶別廠的序號_不會寫進去(bool forged)
    {
        var client = await LimitedClientAsync();
        var tag = NewTag();
        var form = new Dictionary<string, string> { ["InstrumentCode"] = tag, ["InstrumentName"] = tag, ["CalibrationFrequencyDays"] = "365", ["IsActive"] = "true" };
        if (forged)
            foreach (var (k, v) in new Dictionary<string, string> { ["SerialId"] = tag, ["InstrumentCode"] = tag, ["SerialNo"] = tag, ["Status"] = "Active", ["PlantId"] = Foreign })
                form[$"Serials[0].{k}"] = v;

        var (status, body) = await PostAsync(client, "/Instrument/Create", form);

        var (saved, serials) = await DbAsync(async db => (
            await db.Instruments.IgnoreQueryFilters().CountAsync(i => i.InstrumentCode == tag),
            await db.InstrumentSerials.IgnoreQueryFilters().CountAsync(s => s.SerialNo == tag)));
        Assert.True(saved == 1, Saved(status, body));
        Assert.Equal(0, serials);
    }

    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增需求計算夾帶明細_不會寫進去(bool forged)
    {
        var client = await LimitedClientAsync();
        var (tag, product) = (NewTag(), await NewProductAsync());
        var form = new Dictionary<string, string> { ["Remarks"] = tag };
        if (forged)
            foreach (var (k, v) in new Dictionary<string, string> { ["LineSeq"] = "1", ["ProductCode"] = product, ["RequiredQty"] = "5", ["RequiredDate"] = LongAgo, ["PurchaseQty"] = "5" })
                form[$"Lines[0].{k}"] = v;

        var (status, body) = await PostAsync(client, "/MrpRun/Create", form);

        var run = await DbAsync(db => db.MrpRuns.IgnoreQueryFilters().Include(r => r.Lines).Where(r => r.Remarks == tag).ToListAsync());
        Assert.True(run.Count == 1, Saved(status, body));
        Assert.Empty(run[0].Lines);
    }

    /// <summary>
    /// 檢驗項目由另一個參數接收；規格本身也有同名的 <c>Items</c>，兩邊都綁就是每一項存兩次，
    /// 兩項以上直接撞序號唯一鍵、整張存不進去（2026-12-28 前一直如此）。
    /// </summary>
    [Theory] [InlineData(false)] [InlineData(true)]
    public async Task 新增檢驗規格_檢驗項目逐筆存一次_抽樣狀態從正常開始(bool forged)
    {
        var client = await LimitedClientAsync();
        var tag = NewTag();
        var form = new Dictionary<string, string>
        {
            ["SpecCode"] = tag, ["SpecName"] = tag, ["SamplingType"] = "Attribute", ["TriggerMode"] = "Always", ["IsActive"] = "true",
            ["Items[0].ItemName"] = "外徑", ["Items[0].LowerSpec"] = "1", ["Items[0].UpperSpec"] = "2", ["Items[0].IsActive"] = "true",
            ["Items[1].ItemName"] = "長度", ["Items[1].IsActive"] = "true",
        };
        if (forged) { form["SamplingState"] = "SkipLot"; form["ConsecutivePasses"] = "99"; form["LotCounter"] = "1"; form["PlantId"] = Foreign; }

        var (status, body) = await PostAsync(client, "/InspectionSpec/Create", form);

        var spec = await DbAsync(db => db.InspectionSpecs.IgnoreQueryFilters().Include(s => s.Items).Where(s => s.SpecCode == tag).ToListAsync());
        Assert.True(spec.Count == 1, Saved(status, body));
        Assert.Equal([(1, "外徑"), (2, "長度")], spec[0].Items.OrderBy(i => i.SeqNo).Select(i => (i.SeqNo, i.ItemName)));
        Assert.Equal(("Normal", 0, 0, Home), (spec[0].SamplingState, spec[0].ConsecutivePasses, spec[0].LotCounter, spec[0].PlantId));
    }

    // ── 主檔 ────────────────────────────────────────────────────────────────

    private static Dictionary<string, string> EvaluationForm(string supplier) => new()
    {
        ["Id"] = "0", ["SupplierCode"] = supplier, ["EvaluationYear"] = "2026", ["EvaluationQuarter"] = "1", ["EvaluationDate"] = "2026-03-31",
        ["PriceScore"] = "80", ["ServiceScore"] = "80", ["FollowUpAction"] = "x",
    };

    private async Task<string> NewSupplierAsync()
    {
        var code = NewTag();
        await DbAsync(db => { db.Companies.Add(new Company { CompanyCode = code, CompanyName = code, IsSupplier = true, IsActive = true }); return db.SaveChangesAsync(); });
        return code;
    }

    private async Task<string> NewProductAsync()
    {
        var code = NewTag();
        await DbAsync(async db =>
        {
            if (!await db.Uoms.AnyAsync(u => u.UomCode == "PCS")) db.Uoms.Add(new Uom { UomCode = "PCS", UomName = "PCS", IsActive = true, DecimalPlaces = 4 });
            db.Products.Add(new Product { ProductCode = code, ProductName = code, StockUom = "PCS", IsActive = true });
            return await db.SaveChangesAsync();
        });
        return code;
    }
}
