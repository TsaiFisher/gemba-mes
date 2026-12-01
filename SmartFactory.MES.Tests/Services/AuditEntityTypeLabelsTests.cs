using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using SmartFactory.MES.Data;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.Services;

/// <summary>
/// 稽核日誌的物件類型名稱：原本直接顯示類別名稱（WorkOrder、MenuPermission），中英介面都一樣。
/// 用真的 resx 驗證——mock 掉 localizer 的話，驗到的是測試自己給的字串。
/// </summary>
public class AuditEntityTypeLabelsTests
{
    private sealed class FakeContributor : IAuditEntityTypeLabelContributor
    {
        public string? GetLabel(string entityType) => entityType switch
        {
            "WorkOrder" => CultureInfo.CurrentUICulture.Name == "en-US" ? "Work Order" : "工單",
            "Plant"     => "contributor-wins",
            _           => null
        };
    }

    private static ServiceProvider Services() => new ServiceCollection()
        .AddLogging()
        .AddLocalization(o => o.ResourcesPath = "Resources")
        .BuildServiceProvider();

    private static IAuditEntityTypeLabels Build(params IAuditEntityTypeLabelContributor[] contributors)
        => new AuditEntityTypeLabels(contributors, Services().GetRequiredService<IStringLocalizer<SharedResource>>());

    private static T InCulture<T>(string culture, Func<T> f)
    {
        var original = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = new CultureInfo(culture);
        try { return f(); }
        finally { CultureInfo.CurrentUICulture = original; }
    }

    [Theory]
    [InlineData("zh-TW", "選單權限")]
    [InlineData("en-US", "Menu Permission")]
    public void Core自己的資料表_依語系取SharedResource(string culture, string expected)
        => Assert.Equal(expected, InCulture(culture, () => Build().Get("MenuPermission")));

    [Theory]
    [InlineData("zh-TW", "工單")]
    [InlineData("en-US", "Work Order")]
    public void 部署專案的資料表_由contributor提供(string culture, string expected)
        => Assert.Equal(expected, InCulture(culture, () => Build(new FakeContributor()).Get("WorkOrder")));

    [Fact]
    public void contributor優先於Core()
        => Assert.Equal("contributor-wins", InCulture("zh-TW", () => Build(new FakeContributor()).Get("Plant")));

    [Fact]
    public void 沒有任何名稱_顯示代碼原樣而Find回null()
    {
        var labels = Build(new FakeContributor());
        Assert.Equal("NewEntity", InCulture("zh-TW", () => labels.Get("NewEntity")));
        Assert.Null(InCulture("zh-TW", () => labels.Find("NewEntity")));
    }

    [Theory]
    [InlineData("Authentication")]      // 登入／登出（Login、Logout 手寫）
    [InlineData("Mobile.Auth")]         // 手機登入（MobileAuthController 手寫）
    [InlineData("Mobile.Permission")]   // 手機權限設定（MobilePermissionController 手寫）
    [InlineData("ApplicationUser")]     // 舊紀錄：類別名稱對應改成 User 之前寫入的
    [InlineData("IdentityUserRole`1")]
    public void 手寫與舊版的類型代碼_也有名稱(string entityType)
    {
        Assert.NotNull(InCulture("zh-TW", () => Build().Find(entityType)));
        Assert.NotNull(InCulture("en-US", () => Build().Find(entityType)));
    }

    /// <summary>
    /// 每一張會被稽核的資料表都要有中英名稱——新增實體忘了補，畫面只會靜靜顯示類別名稱。
    ///
    /// <para>類型代碼用 <see cref="AuditInterceptor.EntityTypeName"/>（與寫入稽核紀錄同一份規則）；
    /// 名稱來源包含主組件裡所有 <see cref="IAuditEntityTypeLabelContributor"/>，
    /// 所以本測試同步到部署專案後，守的是「Core ＋ 部署專案」全部的資料表。</para>
    /// </summary>
    [Fact]
    public void 每個資料表都有中英名稱()
    {
        var sp = new ServiceCollection()
            .AddLogging()
            .AddLocalization(o => o.ResourcesPath = "Resources")
            .BuildServiceProvider();
        var contributors = typeof(AuditEntityTypeLabels).Assembly.GetTypes()
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IAuditEntityTypeLabelContributor).IsAssignableFrom(t))
            .Select(t => (IAuditEntityTypeLabelContributor)ActivatorUtilities.CreateInstance(sp, t))
            .ToList();
        var labels = new AuditEntityTypeLabels(contributors, sp.GetRequiredService<IStringLocalizer<SharedResource>>());

        var codes = typeof(ApplicationDbContext).GetProperties()
            .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .Select(p => AuditInterceptor.EntityTypeName(p.PropertyType.GetGenericArguments()[0]))
            .Distinct()
            .OrderBy(c => c)
            .ToList();
        Assert.NotEmpty(codes);

        var missing = new List<string>();
        foreach (var culture in new[] { "zh-TW", "en-US" })
            foreach (var code in codes)
                if (InCulture(culture, () => labels.Find(code)) == null)
                    missing.Add($"{culture}:{code}");

        Assert.True(missing.Count == 0,
            "下列資料表在稽核日誌沒有顯示名稱（Core 補 SharedResource 的 AuditEntity_{代碼}，" +
            "部署專案由自己的 IAuditEntityTypeLabelContributor 提供）：\n" + string.Join("\n", missing));
    }
}
