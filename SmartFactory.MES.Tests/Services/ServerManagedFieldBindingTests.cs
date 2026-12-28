using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Primitives;
using SmartFactory.MES.Models;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Tests.Services;

/// <summary>
/// 以 MVC 實際的繫結器把表單還原成物件，確認伺服器決定的欄位不採用請求的值、其餘欄位照常。
/// </summary>
public class ServerManagedFieldBindingTests
{
    // ── 測試用資料模型：一張單據、它的明細，以及一個主檔 ─────────────────────────
    private class Doc : IPlantEntity, IDataAuthEntity
    {
        public string Name { get; set; } = "";
        public string? PlantId { get; set; }
        public string? CreatedByRoleId { get; set; }
        public string? OrganizationUnitPath { get; set; }
        public DocumentApprovalStatus ApprovalStatus { get; set; }
        public string? ApprovalRequestId { get; set; }
        public string? ApprovedBy { get; set; }
        public DateTime? ApprovedAt { get; set; }
        public string? PartnerCode { get; set; }
        public Partner? Partner { get; set; }
        /// <summary>表單以 <c>Lines[0].X</c> 送明細，明確開放。</summary>
        [BindingBehavior(BindingBehavior.Optional)] public List<DocLine> Lines { get; set; } = [];
        public ICollection<DocAttachment> Attachments { get; set; } = [];
        public DocAttachment[] Photos { get; set; } = [];
        /// <summary>不是資料表的集合：與關聯無關。</summary>
        public List<string> Tags { get; set; } = [];
    }
    private sealed class DocLine : IPlantEntity
    {
        public string Item { get; set; } = "";
        public string? PlantId { get; set; }
        public Doc? Doc { get; set; }
    }
    private sealed class DocAttachment { public string File { get; set; } = ""; }
    private sealed class Partner { public string Code { get; set; } = ""; }
    /// <summary>沒有實作廠別介面、只是剛好有同名欄位（例如編號規則的「適用廠別」）。</summary>
    private sealed class Rule { public string PlantId { get; set; } = ""; public string CreatedByRoleId { get; set; } = ""; }
    private sealed class DocForm : Doc { public string? Note { get; set; } }
    private sealed class DocViewModel
    {
        public string? PlantId { get; set; }
        public DocumentApprovalStatus ApprovalStatus { get; set; }
        public Doc? Document { get; set; }
    }
    private sealed class Db : DbContext
    {
        public DbSet<Doc> Docs => Set<Doc>();
        public DbSet<DocLine> Lines => Set<DocLine>();
        public DbSet<DocAttachment> Attachments => Set<DocAttachment>();
        public DbSet<Partner> Partners => Set<Partner>();
        public DbSet<Rule> Rules => Set<Rule>();
        public DbSet<OrganizationUnit> Units => Set<OrganizationUnit>();
    }

    private static async Task<T> BindAsync<T>(params (string Key, string Value)[] form)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddControllers();
        services.AddServerManagedFieldBinding<Db>();
        var sp = services.BuildServiceProvider();
        var metadata = sp.GetRequiredService<IModelMetadataProvider>().GetMetadataForType(typeof(T));
        var binder = sp.GetRequiredService<IModelBinderFactory>().CreateBinder(new ModelBinderFactoryContext { Metadata = metadata });
        var values = new FormValueProvider(BindingSource.Form,
            new FormCollection(form.ToDictionary(f => f.Key, f => new StringValues(f.Value))), CultureInfo.InvariantCulture);
        var context = DefaultModelBindingContext.CreateBindingContext(
            new ActionContext(new DefaultHttpContext { RequestServices = sp }, new RouteData(), new ActionDescriptor()),
            values, metadata, bindingInfo: null, modelName: "");
        await binder.BindModelAsync(context);
        return Assert.IsType<T>(context.Result.Model);
    }

    [Fact]
    public async Task 單據_廠別簽核與資料範圍不採用請求的值_其餘照常()
    {
        var doc = await BindAsync<Doc>(
            ("Name", "A"), ("PartnerCode", "C1"),
            ("PlantId", "P2"), ("CreatedByRoleId", "BOSS"), ("OrganizationUnitPath", "/Other"),
            ("ApprovalStatus", "Approved"), ("ApprovalRequestId", "FAKE"), ("ApprovedBy", "BOSS"), ("ApprovedAt", "2020-01-01"));

        Assert.Equal(("A", "C1"), (doc.Name, doc.PartnerCode));
        Assert.Null(doc.PlantId);
        Assert.Null(doc.CreatedByRoleId);
        Assert.Null(doc.OrganizationUnitPath);
        Assert.Equal(DocumentApprovalStatus.Draft, doc.ApprovalStatus);
        Assert.Null(doc.ApprovalRequestId);
        Assert.Null(doc.ApprovedBy);
        Assert.Null(doc.ApprovedAt);
    }

    [Fact]
    public async Task 夾帶關聯的主檔_不還原()
    {
        var doc = await BindAsync<Doc>(("Name", "A"), ("Partner.Code", "NEW"), ("Lines[0].Item", "X"), ("Lines[0].Doc.Name", "B"));

        Assert.Null(doc.Partner);
        Assert.Null(Assert.Single(doc.Lines).Doc);
    }

    [Fact]
    public async Task 夾帶沒有開放的明細_不還原_一般集合照常()
    {
        var doc = await BindAsync<Doc>(("Name", "A"), ("Attachments[0].File", "X"), ("Photos[0].File", "Y"), ("Tags[0]", "急件"));

        Assert.Empty(doc.Attachments);
        Assert.Empty(doc.Photos);
        Assert.Equal(["急件"], doc.Tags);
    }

    [Fact]
    public async Task 開放的明細照常還原_但明細的廠別不採用請求的值()
    {
        var doc = await BindAsync<Doc>(("Name", "A"), ("Lines[0].Item", "X"), ("Lines[0].PlantId", "P2"), ("Lines[1].Item", "Y"));

        Assert.Equal(["X", "Y"], doc.Lines.Select(l => l.Item));
        Assert.All(doc.Lines, l => Assert.Null(l.PlantId));
    }

    [Fact]
    public async Task 繼承實體的表單型別_一樣擋()
    {
        var form = await BindAsync<DocForm>(("Note", "N"), ("PlantId", "P2"), ("ApprovalStatus", "Approved"));

        Assert.Equal("N", form.Note);
        Assert.Null(form.PlantId);
        Assert.Equal(DocumentApprovalStatus.Draft, form.ApprovalStatus);
    }

    [Fact]
    public async Task ViewModel的同名欄位照常綁定_裡面的實體照樣擋()
    {
        var vm = await BindAsync<DocViewModel>(
            ("PlantId", "P2"), ("ApprovalStatus", "Approved"), ("Document.Name", "A"), ("Document.PlantId", "P2"));

        Assert.Equal(("P2", DocumentApprovalStatus.Approved), (vm.PlantId, vm.ApprovalStatus));
        Assert.Equal("A", vm.Document!.Name);
        Assert.Null(vm.Document.PlantId);
    }

    [Fact]
    public async Task 只是同名但不屬於廠別或資料範圍的欄位_照常綁定()
    {
        var rule = await BindAsync<Rule>(("PlantId", "P1,P2"), ("CreatedByRoleId", "R"));
        Assert.Equal(("P1,P2", "R"), (rule.PlantId, rule.CreatedByRoleId));
    }

    [Fact]
    public async Task 例外清單的欄位照常綁定_同一實體的關聯仍然擋()
    {
        var unit = await BindAsync<OrganizationUnit>(("Name", "組裝課"), ("PlantId", "P2"), ("Parent.Name", "NEW"));

        Assert.Equal("P2", unit.PlantId);
        Assert.Null(unit.Parent);
    }
}
