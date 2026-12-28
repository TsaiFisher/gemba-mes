using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SmartFactory.MES.Data;
using SmartFactory.MES.IntegrationTests.MFG;
using SmartFactory.MES.Models;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.MasterData;

/// <summary>
/// 以「不是管理員、只授權 P1、目前在 P1」的帳號打端點。種子的 admin 看得到全部廠，跨廠的缺口用它驗不出來。
/// </summary>
public abstract class LimitedPlantUserTestBase(AuthedScheduleFactory factory)
{
    protected const string Home = "P1", Foreign = "ZZOVERPOST";
    protected const string RoleId = "ZZOVERPOST-ROLE", UserId = "ZZOVERPOST-USER", UserName = "zzoverpost_p1";

    /// <summary>防偽標記取自這一頁，所以帳號一定要有它的權限（不必每個類別自己列）。</summary>
    private const string TokenPage = "/Shift", TokenPageMenuKey = "ShiftMaster";

    protected AuthedScheduleFactory Factory { get; } = factory;

    /// <summary>這個類別會用到的選單權限，讀、增、改、刪、印全給——被擋下時才能確定擋的是廠別，不是缺權限。</summary>
    protected abstract string[] MenuKeys { get; }

    public class LimitedAuthHandler(IOptionsMonitor<AuthenticationSchemeOptions> o, ILoggerFactory l, UrlEncoder e)
        : AuthenticationHandler<AuthenticationSchemeOptions>(o, l, e)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var id = new ClaimsIdentity(
                [new Claim(ClaimTypes.NameIdentifier, UserId), new Claim(ClaimTypes.Name, UserName), new Claim(ClaimTypes.Role, RoleId)], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(id), Scheme.Name)));
        }
    }

    // 換登入身分要另起一個 Host；繼承的類別都在同一個 collection、共用一個，由共用工廠結束時一併收掉
    private static WebApplicationFactory<Program>? _limited;

    protected async Task<HttpClient> LimitedClientAsync()
    {
        await using (var scope = Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            foreach (var p in new[] { Home, Foreign })
                if (!await db.Plants.AnyAsync(x => x.Id == p)) db.Plants.Add(new Plant { Id = p, Name = p });
            await db.SaveChangesAsync();
            if (!await db.Users.AnyAsync(u => u.Id == UserId))
            {
                db.Roles.Add(new ApplicationRole { Id = RoleId, Name = RoleId, NormalizedName = RoleId });
                db.Users.Add(new ApplicationUser
                {
                    Id = UserId, UserName = UserName, NormalizedUserName = UserName.ToUpperInvariant(),
                    SecurityStamp = Guid.NewGuid().ToString("N"), ActiveRoleId = RoleId, ActivePlantId = Home,
                });
                await db.SaveChangesAsync();
                db.UserRoles.Add(new IdentityUserRole<string> { UserId = UserId, RoleId = RoleId });
                db.RolePlantAssignments.Add(new RolePlantAssignment { RoleId = RoleId, PlantId = Home, IsDefault = true });
                await db.SaveChangesAsync();
            }
            // 帳號可能是別的類別（或上一輪）建的，缺的權限在這裡補
            var granted = await db.MenuPermissions.Where(m => m.RoleId == RoleId).Select(m => m.MenuKey).ToListAsync();
            db.MenuPermissions.AddRange(MenuKeys.Append(TokenPageMenuKey).Except(granted).Select(k => new MenuPermission
            { RoleId = RoleId, MenuKey = k, CanRead = true, CanCreate = true, CanUpdate = true, CanDelete = true, CanPrint = true }));
            await db.SaveChangesAsync();
        }
        _limited ??= Factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            s.AddAuthentication().AddScheme<AuthenticationSchemeOptions, LimitedAuthHandler>("Limited", _ => { });
            s.PostConfigure<AuthenticationOptions>(o =>
            {
                o.DefaultAuthenticateScheme = "Limited"; o.DefaultChallengeScheme = "Limited";
                o.DefaultForbidScheme = "Limited"; o.DefaultScheme = "Limited";
            });
        }));
        return _limited.CreateClient(new() { AllowAutoRedirect = false });
    }

    /// <summary>送出表單（畫面的做法：帶防偽標記）。<paramref name="ajax"/> 為 false 時是一般表單送出。</summary>
    protected static Task<(int Status, string Body)> PostAsync(HttpClient client, string url, Dictionary<string, string> form, bool ajax = true)
        => SendAsync(client, url, new FormUrlEncodedContent(form), ajax);

    protected static Task<(int Status, string Body)> PostJsonAsync(HttpClient client, string url, object payload)
        => SendAsync(client, url, new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"), true);

    private static async Task<(int Status, string Body)> SendAsync(HttpClient client, string url, HttpContent content, bool ajax)
    {
        var html = await client.GetStringAsync(TokenPage);
        var m = Regex.Match(html, "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"");
        Assert.True(m.Success, "未能取得 AntiForgery token");
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        req.Headers.Add("RequestVerificationToken", m.Groups[1].Value);
        if (ajax) req.Headers.Add("X-Requested-With", "XMLHttpRequest");
        var res = await client.SendAsync(req);
        return ((int)res.StatusCode, (await res.Content.ReadAsStringAsync()).ReplaceLineEndings(" "));
    }

    protected async Task<T> DbAsync<T>(Func<ApplicationDbContext, Task<T>> work)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());
    }

    protected static string NewTag() => "ZX" + Guid.NewGuid().ToString("N")[..8].ToUpperInvariant();
}
