using System.Security.Claims;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using SmartFactory.MES.Modules.QA.Services;
using Xunit;

namespace SmartFactory.MES.Tests.QA;

/// <summary>Q&amp;A 提問每人每分鐘上限（2026-11-20）。</summary>
public class QaAskRateLimitPolicyTests
{
    private static QaAskRateLimitPolicy Policy(int? perMinute = null) => new(
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [QaAskRateLimitPolicy.PerMinuteKey] = perMinute?.ToString(),
        }).Build());

    private static HttpContext User(string id)
    {
        var services = new ServiceCollection()
            .AddSingleton<IStringLocalizer<ProjectZSharedResource>, KeyLocalizer>()
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id) }, "Test"));
        http.Response.Body = new MemoryStream();
        return http;
    }

    private static RateLimiter Limiter(QaAskRateLimitPolicy p, HttpContext http)
    {
        var partition = p.GetPartition(http);
        return partition.Factory(partition.PartitionKey);
    }

    [Fact]
    public void 同一人超過上限就拒絕_別人不受影響()
    {
        var p = Policy(3);
        var alice = User("alice");

        Assert.Equal("alice", p.GetPartition(alice).PartitionKey);
        Assert.Equal("bob", p.GetPartition(User("bob")).PartitionKey);   // 依人分組，不是全站共用一個額度

        var limiter = Limiter(p, alice);
        for (var i = 0; i < 3; i++) Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.False(limiter.AttemptAcquire().IsAcquired);
    }

    [Fact]
    public void 未設定時預設每分鐘10題()
    {
        var limiter = Limiter(Policy(), User("alice"));
        for (var i = 0; i < QaAskRateLimitPolicy.DefaultPerMinute; i++) Assert.True(limiter.AttemptAcquire().IsAcquired);
        Assert.False(limiter.AttemptAcquire().IsAcquired);
    }

    [Fact]
    public async Task 拒絕時回429與畫面看得懂的JSON_不走全域的登入警示()
    {
        var p = Policy(1);
        var http = User("alice");
        var limiter = Limiter(p, http);
        limiter.AttemptAcquire();
        using var lease = limiter.AttemptAcquire();

        Assert.NotNull(p.OnRejected);
        await p.OnRejected!(new OnRejectedContext { HttpContext = http, Lease = lease }, default);

        Assert.Equal(StatusCodes.Status429TooManyRequests, http.Response.StatusCode);
        http.Response.Body.Position = 0;
        var body = JsonDocument.Parse(http.Response.Body).RootElement;
        Assert.False(body.GetProperty("success").GetBoolean());
        Assert.Equal("QaAskRateLimited", body.GetProperty("message").GetString());
    }

    private sealed class KeyLocalizer : IStringLocalizer<ProjectZSharedResource>
    {
        public LocalizedString this[string name] => new(name, name, false);
        public LocalizedString this[string name, params object[] arguments] => new(name, name, false);
        public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => Array.Empty<LocalizedString>();
    }
}
