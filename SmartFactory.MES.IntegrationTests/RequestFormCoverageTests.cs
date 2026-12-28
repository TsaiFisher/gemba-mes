using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Data;
using SmartFactory.MES.Filters;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests;

/// <summary>
/// 動作直接收資料表型別時，請求能帶進來的欄位必須是畫面上真的有的欄位。
///
/// <para>畫面沒有、請求卻帶得進去的欄位，通常就是「應該由系統寫」的那一種：2026-12-28 靠這個比對找出
/// 新增往來對象可自帶「合格」、新增銀行帳戶可自帶餘額。處理方式依序是：在模型上標 <c>[BindNever]</c>；
/// 動作改收專屬的請求型別；確定無害才登記到下面的清單並寫理由。</para>
///
/// <para>比對的是該控制器 Views 目錄裡有沒有出現同名欄位，屬於文字比對：抓得到「畫面完全沒有」，
/// 抓不到「畫面只拿來顯示」。廠別、簽核、關聯等通用欄位由 <see cref="RequestBindingSurfaceTests"/> 守。</para>
/// </summary>
[Collection("Integration")]
public class RequestFormCoverageTests(TestWebApplicationFactory factory)
{
    /// <summary>每張表都有、每個存檔動作都自己處理的欄位。</summary>
    private static readonly HashSet<string> Common = ["CreatedAt", "UpdatedAt", "CreatedBy", "xmin"];

    private const string Recomputed = "存檔時由伺服器重填，請求的值不採用";
    private const string NotCopied = "修改時不採用請求的值；新增動作沒有綁這個欄位";
    private const string EditorDecides = "屬於這張資料本身的設定，有維護權限的人本來就能決定";
    private const string NobodyReads = "沒有任何程式讀取";
    private const string RouteKey = "修改時由網址帶入做比對；新增時自帶只會撞既有主鍵而失敗，改不到別筆";

    /// <summary>畫面沒有、請求帶得進去，但確認過無害的欄位。鍵是「資料表.欄位」。</summary>
    private static readonly Dictionary<string, string> Reviewed = new()
    {
        ["ApprovalDelegation.DelegatorId"] = "委託人固定是登入者本人，請求的值不採用",
        ["ApprovalStep.Condition"] = NobodyReads,
        ["ApprovalStep.Sequence"] = Recomputed,
        ["Company.SalesPersonId"] = NobodyReads,
        ["CompanyContact.SeqNo"] = Recomputed,
        ["DocNumberConfig.IsSystemType"] = NotCopied,
        ["InspectionSpec.PeriodHours"] = EditorDecides,
        ["InspectionSpec.SamplingScope"] = EditorDecides,
        ["InspectionSpec.SpecId"] = Recomputed,
        ["InspectionSpec.VerificationLevel"] = EditorDecides,
        ["InspectionSpecItem.SeqNo"] = Recomputed,
        ["InspectionSpecItem.SpecId"] = Recomputed,
        ["InspectionSpecItem.SpecItemId"] = Recomputed,
        ["InspectionSpecItem.TargetStdDev"] = EditorDecides,
        ["InstrumentSerial.SerialId"] = Recomputed,
        ["MaterialSlip.RequestedAt"] = Recomputed,
        ["MaterialSlip.RequestedBy"] = Recomputed,
        ["MaterialSlip.SlipNo"] = Recomputed,
        ["MaterialSlipLine.LineNo"] = Recomputed,
        ["MaterialSlipLine.SerialNo"] = NobodyReads,
        ["OutsourceReceiptLine.AmountLocal"] = Recomputed,
        ["OutsourceReceiptLine.LineAmount"] = Recomputed,
        ["OutsourceReceiptLine.LocationCode"] = "上架儲位，確認收貨時沒指定才帶預設；收到待驗倉的規則照樣套用",
        ["OutsourceReceiptLine.LotNo"] = EditorDecides,
        ["OutsourceReceiptLine.StockQty"] = Recomputed,
        ["OutsourceReceiptLine.StockUomCode"] = Recomputed,
        ["OutsourceReceiptLine.TaxAmount"] = Recomputed,
        ["OutsourceReceiptLine.TaxCode"] = EditorDecides,
        ["OutsourceReceiptLine.TaxRate"] = "金額由填單人決定：單價本來就是他輸入的",
        ["OutsourceReceiptLine.WhCode"] = "同上架儲位",
        ["PlannedDowntime.Id"] = RouteKey,
        ["SpecialDay.Year"] = Recomputed,
        ["VendorEvaluation.ResultStatus"] = Recomputed,
        ["VendorEvaluation.TotalScore"] = Recomputed,
        ["WorkCalendar.Id"] = RouteKey,
    };

    /// <summary>
    /// 讓請求指定廠別的動作，與它怎麼確認這個人能用那個廠。鍵是「控制器.動作(欄位)」。
    /// <c>POST /Schedule/Run</c> 就是少了這一步：不核對權限，任何人都能重排別廠的派工（2026-12-28）。
    /// </summary>
    private static readonly Dictionary<string, string> PlantInputs = new()
    {
        ["ConsolidatedStatement.Export(plantIds)"] = CompanyWide,
        ["ConsolidatedStatement.Index(plantIds)"] = CompanyWide,
        ["CrossPlantTransfer.GetPlantOptions(plantId)"] = "跨廠調撥要選目的廠的倉庫與儲位；只給倉庫、儲位的代碼與名稱",
        ["CrossPlantTransfer.Save(vm.SourcePlantId)"] = "不採用：來源廠固定是登入廠，修改時還要是同一廠的單",
        ["CrossPlantTransfer.Save(vm.ToPlantId)"] = "跨廠調撥本來就要指定目的廠；收貨由目的廠的人確認",
        ["DocNumberConfig.Create(model.PlantId)"] = NumberingRules,
        ["DocNumberConfig.Create(plantIds)"] = NumberingRules,
        ["DocNumberConfig.Edit(plantIds)"] = NumberingRules,
        ["DocNumberConfig.Edit(updated.PlantId)"] = NumberingRules,
        ["DocNumberConfig.Preview(plantId)"] = NumberingRules,
        ["LotTrace.Export(plantId)"] = TraceMasked,
        ["LotTrace.Index(plantId)"] = TraceMasked,
        ["LotTrace.Print(plantId)"] = TraceMasked,
        ["MobilePlant.Switch(req.PlantId)"] = SwitchService,
        ["ReportSchedule.Index(plantFilter)"] = "報表排程是管理視角，看得到全部廠別的排程（規格 §17.4）",
        ["Schedule.GanttData(plantId)"] = QueryFilter,
        ["Schedule.Index(plantId)"] = CanSeePlant,
        ["Schedule.MachineLoadData(plantId)"] = QueryFilter,
        ["Schedule.PreparationData(plantId)"] = QueryFilter,
        ["Schedule.Run(plantId)"] = CanSeePlant,
        ["Schedule.RunHistory(plantId)"] = CanSeePlant,
        ["Schedule.RunPreview(plantId)"] = CanSeePlant,
        ["Schedule.ToolingConflicts(plantId)"] = QueryFilter,
        ["UserSettings.SwitchPlant(plantId)"] = SwitchService,
    };

    private const string CompanyWide = "合併報表刻意是全公司範圍，權限與單廠財報分開授權";
    private const string NumberingRules = "編號規則是全公司設定，指定的是規則適用哪些廠，不是把資料寫進那個廠";
    private const string TraceMasked = "追溯時逐一核對授權的廠，其他廠只顯示代號";
    private const string SwitchService = "就是切換廠別本身，由 IPlantSwitchService 核對角色授權";
    private const string QueryFilter = "查詢仍套全域廠別過濾，指定別廠只會得到空的結果";
    private const string CanSeePlant = "ScheduleController.CanSeePlant 核對目前廠別或角色授權的廠，不符就拒絕";

    private sealed record Leak(string Entity, string Field, string Action);

    private List<Leak> Find(out int inspected)
    {
        var entities = ServerManagedFieldBinding.EntityTypesOf(typeof(ApplicationDbContext));
        var metadata = factory.Services.GetRequiredService<IModelMetadataProvider>();
        var root = factory.Services.GetRequiredService<IWebHostEnvironment>().ContentRootPath;
        var views = Directory.GetDirectories(Path.Combine(root, "Modules")).Select(m => Path.Combine(m, "Views")).Append(Path.Combine(root, "Views")).ToList();
        var texts = new Dictionary<string, string>();
        string ViewText(string controller) => texts.TryGetValue(controller, out var t) ? t : texts[controller] = string.Join('\n',
            views.Select(v => Path.Combine(v, controller)).Where(Directory.Exists)
                .SelectMany(d => Directory.GetFiles(d, "*.cshtml")).Select(File.ReadAllText));

        var leaks = new List<Leak>();
        inspected = 0;
        foreach (var action in factory.Services.GetRequiredService<IActionDescriptorCollectionProvider>()
                     .ActionDescriptors.Items.OfType<ControllerActionDescriptor>())
        {
            // 帳號、角色、組織、廠別只有系統管理員能維護，本來就能改任何欄位
            if (action.ControllerTypeInfo.IsDefined(typeof(RequireActiveAdminAttribute), true)) continue;
            foreach (var p in action.Parameters.OfType<ControllerParameterDescriptor>())
            {
                var type = metadata.GetMetadataForType(p.ParameterType);
                if (type.IsEnumerableType && type.ElementMetadata is { } element) type = element;
                if (!entities.Contains(type.ModelType)) continue;
                inspected++;
                Walk(type, p.ParameterInfo.GetCustomAttribute<BindAttribute>()?.Include, [], $"{action.ControllerName}.{action.ActionName}", ViewText(action.ControllerName));
            }
        }
        return leaks;

        void Walk(ModelMetadata type, string[]? only, HashSet<Type> parents, string action, string view)
        {
            if (!parents.Add(type.ModelType)) return;
            foreach (var f in type.Properties.Where(f => f.IsBindingAllowed))
            {
                var name = f.PropertyName!;
                if (only is { Length: > 0 } && !only.Contains(name)) continue;
                if (f.IsEnumerableType && f.ElementMetadata is { } element && entities.Contains(element.ModelType))
                { Walk(element, null, parents, action, view); continue; }
                if (f.IsReadOnly || Common.Contains(name)) continue;
                // asp-for="X"、asp-for="@Model.Lines[i].X"、name="X"、name="Lines[0].X"、腳本裡的 `].X` 與 'X'
                if (!Regex.IsMatch(view, $@"asp-for=""(?:[^""]*\.)?{name}""|name=""[^""]*\b{name}""|\]\.{name}\b|['""`]{name}['""`]"))
                    leaks.Add(new(type.ModelType.Name, name, action));
            }
            parents.Remove(type.ModelType);
        }
    }

    [Fact]
    public void 直接收資料表型別的動作_能帶進來的欄位都在畫面上()
    {
        var leaks = Find(out var inspected).Where(l => !Reviewed.ContainsKey($"{l.Entity}.{l.Field}")).ToList();
        Assert.True(inspected > 40, $"只檢查到 {inspected} 個參數，走訪壞了");
        Assert.True(leaks.Count == 0,
            "畫面沒有這些欄位，請求卻帶得進去。由系統寫的標 [BindNever]；確認無害才登記到 Reviewed 並寫理由：\n  "
            + string.Join("\n  ", leaks.GroupBy(l => $"{l.Entity}.{l.Field}").OrderBy(g => g.Key).Select(g => $"{g.Key}（{string.Join("、", g.Select(l => l.Action).Distinct())}）")));
    }

    private IEnumerable<string> FindPlantInputs()
    {
        var entities = ServerManagedFieldBinding.EntityTypesOf(typeof(ApplicationDbContext));
        var metadata = factory.Services.GetRequiredService<IModelMetadataProvider>();
        foreach (var action in factory.Services.GetRequiredService<IActionDescriptorCollectionProvider>()
                     .ActionDescriptors.Items.OfType<ControllerActionDescriptor>())
        {
            if (action.ControllerTypeInfo.IsDefined(typeof(RequireActiveAdminAttribute), true)) continue;
            foreach (var p in action.Parameters)
            {
                var source = p.BindingInfo?.BindingSource;
                if (source == BindingSource.Services || source == BindingSource.Special) continue;
                foreach (var name in Names(metadata.GetMetadataForType(p.ParameterType), p.Name, source == BindingSource.Body, []))
                    yield return $"{action.ControllerName}.{action.ActionName}({name})";
            }
        }

        IEnumerable<string> Names(ModelMetadata type, string name, bool body, HashSet<Type> parents)
        {
            while (type.IsEnumerableType && type.ElementMetadata is { } element) type = element;
            if (type.ModelType == typeof(string) && Regex.IsMatch(name, "Plant(Id|Code)?s?$|PlantFilter$", RegexOptions.IgnoreCase)) yield return name;
            if (!type.IsComplexType || !parents.Add(type.ModelType)) yield break;
            foreach (var f in type.Properties.Where(f => body || f.IsBindingAllowed))
                foreach (var n in Names(f, $"{name}.{f.PropertyName}", body, parents)) yield return n;
            parents.Remove(type.ModelType);
        }
    }

    [Fact]
    public void 讓請求指定廠別的動作_都核對過權限()
    {
        var inputs = FindPlantInputs().Distinct().Order().ToList();
        var unknown = inputs.Except(PlantInputs.Keys).ToList();
        Assert.True(unknown.Count == 0,
            "這些動作讓請求指定廠別。確認它會核對登入者能不能用那個廠，再登記到 PlantInputs 並寫下怎麼核對：\n  " + string.Join("\n  ", unknown));
        var gone = PlantInputs.Keys.Except(inputs).ToList();
        Assert.True(gone.Count == 0, "已經不存在的動作，從 PlantInputs 移除：\n  " + string.Join("\n  ", gone));
        Assert.All(PlantInputs.Values, v => Assert.False(string.IsNullOrWhiteSpace(v)));
    }

    [Fact]
    public void 已確認清單_每一項都還成立且有理由()
    {
        var current = Find(out _).Select(l => $"{l.Entity}.{l.Field}").ToHashSet();
        Assert.All(Reviewed, r =>
        {
            Assert.False(string.IsNullOrWhiteSpace(r.Value));
            Assert.True(current.Contains(r.Key), $"{r.Key} 已經帶不進來或畫面已有這個欄位，從清單移除");
        });
    }
}
