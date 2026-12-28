using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Data;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests
{
    /// <summary>
    /// 走訪全部端點：未登入打得開的只能是登記過的這些。忘了標 [Authorize] 由 <see cref="LoginByDefault"/> 擋下；
    /// 誤標 [AllowAnonymous]、或帳號套件多帶一頁進來，這裡會紅。
    /// </summary>
    [Collection("Integration")]
    public partial class PublicEndpointTests(TestWebApplicationFactory factory)
    {
        /// <summary>部署專案自己的公開端點寫在另一個檔案（同一個 partial class 實作這個方法），不必改這個檔。</summary>
        static partial void AddLocal(Dictionary<string, string> endpoints);

        /// <summary>端點 → 為什麼不必登入。</summary>
        private static Dictionary<string, string> Registered()
        {
            const string signIn = "登入流程的一步", error = "登入頁出錯時也要顯示得出來";
            var endpoints = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["/health"] = "監控與負載平衡的探針；未登入只回總狀態",
                ["/"] = "首頁只有公司名稱與標誌，登出後回到這裡",
                ["/Index"] = "同首頁",
                ["/Privacy"] = "隱私權政策，登入前就要看得到",
                ["/Error"] = error,
                ["/Error/{statusCode:int}"] = error,
                ["/login"] = "轉到登入頁",
                ["/mobile"] = "轉到手機入口；手機頁是靜態檔，資料由 API 驗證登入",
                ["/UserSettings/SetLanguage"] = "登入頁的語言切換，只寫語系 cookie",
                ["/Identity/Account/Login"] = signIn,
                ["/Identity/Account/LoginWith2fa"] = signIn,
                ["/Identity/Account/LoginWithRecoveryCode"] = signIn,
                ["/Identity/Account/Lockout"] = signIn,
                ["/api/mobile/auth/login"] = signIn,
                ["/api/mobile/auth/login-2fa"] = signIn,
            };
            AddLocal(endpoints);
            return endpoints;
        }

        private sealed record Target(string Name, string Method, string Url, bool Public);

        private List<Target> Targets()
        {
            var targets = new List<Target>();
            foreach (var e in factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
            {
                if (e.Metadata.GetMetadata<ISuppressMatchingMetadata>()?.SuppressMatching == true) continue;   // 只用來產生連結，請求走不到
                // 沒有自訂路由的控制器共用一條 {controller}/{action} 樣式，名稱改用實際的控制器與動作
                var url = "/" + string.Join('/', e.RoutePattern.PathSegments.Select(s => Fill(e.RoutePattern, s)).Where(s => s != ""));
                var name = e.RoutePattern.RawText is { } raw && !raw.Contains("{controller") ? "/" + raw.TrimStart('/') : url;
                foreach (var method in e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? ["GET"])
                    targets.Add(new(name, method, url, e.Metadata.GetMetadata<IAllowAnonymous>() != null));
            }
            return targets.Distinct().ToList();
        }

        /// <summary>給路由參數一個對得上的值；選填的省略。登入檢查在讀參數之前，內容是什麼都無妨。</summary>
        private static string Fill(RoutePattern route, RoutePatternPathSegment segment) =>
            string.Concat(segment.Parts.Select(part => part switch
            {
                RoutePatternLiteralPart l => l.Content,
                RoutePatternSeparatorPart s => s.Content,
                RoutePatternParameterPart p when route.RequiredValues.TryGetValue(p.Name, out var v) && v != null => v.ToString(),
                RoutePatternParameterPart { IsOptional: true } => "",
                RoutePatternParameterPart p => Sample(route, p),
                _ => throw new NotSupportedException($"{route.RawText} 的 {part}"),
            }));

        private static string Sample(RoutePattern route, RoutePatternParameterPart p)
        {
            var constraints = p.ParameterPolicies.Select(x => x.Content).Where(x => x != null).ToList();
            if (constraints.Count == 0) return "x";
            if (constraints.All(x => x is "int" or "long")) return "1";
            if (constraints.All(x => x == "guid")) return Guid.Empty.ToString();
            throw new NotSupportedException($"{route.RawText}：還沒有符合 {string.Join(":", constraints)} 的樣本值，請補上");
        }

        private HttpClient Anonymous() => factory.CreateClient(new() { AllowAutoRedirect = false });

        /// <summary>頁面被帶到登入頁，<c>/api</c> 回 401。</summary>
        private static bool Blocked(HttpResponseMessage r) =>
            r.StatusCode == HttpStatusCode.Unauthorized
            || r.StatusCode == HttpStatusCode.Redirect && r.Headers.Location!.ToString().Contains("/Identity/Account/Login?ReturnUrl=");

        [Fact]
        public void 公開的端點_都登記過()
        {
            var registered = Registered().Keys.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var open = Targets().Where(t => t.Public).Select(t => t.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);

            var unknown = open.Except(registered).Order().ToList();
            Assert.True(unknown.Count == 0, "這些端點未登入就打得開；確定要公開才登記並寫理由：\n  " + string.Join("\n  ", unknown));
            var closed = registered.Except(open).Order().ToList();
            Assert.True(closed.Count == 0, "登記為公開，實際上要登入或已經不存在：\n  " + string.Join("\n  ", closed));
        }

        [Fact]
        public async Task 其他端點_未登入一律擋下()
        {
            var targets = Targets().Where(t => !t.Public).ToList();
            Assert.True(targets.Count >= 80, $"只走到 {targets.Count} 個端點，篩選條件可能失效了");

            var client = Anonymous();
            var open = new List<string>();
            foreach (var t in targets)
            {
                using var r = await client.SendAsync(new HttpRequestMessage(new HttpMethod(t.Method), t.Url));
                if (!Blocked(r)) open.Add($"{t.Method} {t.Url} → {(int)r.StatusCode} {r.Headers.Location}");
            }
            Assert.True(open.Count == 0, "未登入也走得到：\n  " + string.Join("\n  ", open));
        }

        [Fact]
        public async Task 忘了標示的控制器_未登入時擋下_沒有的網址照舊404()
        {
            using var app = factory.WithWebHostBuilder(b => b.ConfigureServices(s =>
                s.AddControllers().AddApplicationPart(typeof(UnmarkedProbeController).Assembly)));
            var client = app.CreateClient(new() { AllowAutoRedirect = false });

            Assert.True(Blocked(await client.GetAsync("/unmarked-probe")));
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/unmarked-probe")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/no-such-page")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/mobile/js/no-such-file.js")).StatusCode);
        }

        [Fact]
        public async Task 健康檢查_未登入回自己的JSON_不含細節()
        {
            using var r = await Anonymous().GetAsync("/health");

            Assert.Equal("application/json", r.Content.Headers.ContentType?.MediaType);
            using var json = JsonDocument.Parse(await r.Content.ReadAsStringAsync());
            Assert.Equal(["status"], json.RootElement.EnumerateObject().Select(p => p.Name));
        }

        /// <summary>內建註冊頁沒有任何入口，路由卻曾經開著：未登入的人直接送 POST 就能建立帳號並登入。</summary>
        [Fact]
        public async Task 內建的帳號頁_只留在用的_不能自行註冊()
        {
            Assert.Equal(IdentityPages.InUse.Select(p => "/Identity" + p).Order(),
                Targets().Select(t => t.Name).Where(n => n.StartsWith("/Identity/")).Distinct().Order());

            var client = factory.CreateClient(new() { AllowAutoRedirect = false, BaseAddress = new("https://localhost") });
            var token = Regex.Match(await client.GetStringAsync("/Identity/Account/Login"),
                "name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;
            Assert.NotEqual("", token);
            var email = $"self-register-{Guid.NewGuid():N}@example.com";
            using var r = await client.PostAsync("/Identity/Account/Register", new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["__RequestVerificationToken"] = token, ["Input.Email"] = email,
                ["Input.Password"] = "Self!Register2026", ["Input.ConfirmPassword"] = "Self!Register2026",
            }));

            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
            using var scope = factory.Services.CreateScope();
            Assert.False(await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.IgnoreQueryFilters()
                .AnyAsync(u => u.UserName == email));
        }
    }

    /// <summary>刻意什麼都不標的控制器，只有 <see cref="PublicEndpointTests"/> 的一支測試會載入。</summary>
    public class UnmarkedProbeController : ControllerBase
    {
        [HttpGet("/unmarked-probe"), HttpGet("/api/unmarked-probe")]
        public string Get() => "reached";
    }
}
