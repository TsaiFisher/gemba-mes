using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using SmartFactory.MES.Modules._Shared;
using Xunit;

namespace SmartFactory.MES.Tests
{
    /// <summary>
    /// 推播限流（2026-11-20）。額度與分組與原本的匿名規則相同；改成類別是為了帶自己的 OnRejected——
    /// 原本被限流時走到 Core 全域那支，實測會發出 LoginRateLimitExceeded 資安警示（誤報）。
    /// </summary>
    public class PushRateLimitPolicyTests
    {
        private static HttpContext User(string? id)
        {
            var http = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection()
                    .AddSingleton<IStringLocalizer<ProjectZSharedResource>, KeyLocalizer>()
                    .BuildServiceProvider(),
            };
            if (id != null)
                http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, id) }, "Test"));
            http.Connection.RemoteIpAddress = System.Net.IPAddress.Loopback;
            http.Response.Body = new MemoryStream();
            return http;
        }

        [Fact]
        public void 額度與分組維持原樣_每人每分鐘10次_未登入依IP()
        {
            var p = new PushRateLimitPolicy();
            Assert.Equal("alice", p.GetPartition(User("alice")).PartitionKey);
            Assert.Equal("ip:127.0.0.1", p.GetPartition(User(null)).PartitionKey);

            var part = p.GetPartition(User("alice"));
            var limiter = part.Factory(part.PartitionKey);
            for (var i = 0; i < PushRateLimitPolicy.PerMinute; i++) Assert.True(limiter.AttemptAcquire().IsAcquired);
            Assert.False(limiter.AttemptAcquire().IsAcquired);
        }

        [Fact]
        public async Task 有自己的拒絕處理_回429與手機看得懂的JSON()
        {
            var p = new PushRateLimitPolicy();
            Assert.NotNull(p.OnRejected);   // null 就會落到 Core 全域那支、誤發登入警示

            var http = User("alice");
            var part = p.GetPartition(http);
            var limiter = part.Factory(part.PartitionKey);
            for (var i = 0; i < PushRateLimitPolicy.PerMinute; i++) limiter.AttemptAcquire();
            using var lease = limiter.AttemptAcquire();

            await p.OnRejected!(new OnRejectedContext { HttpContext = http, Lease = lease }, default);

            Assert.Equal(StatusCodes.Status429TooManyRequests, http.Response.StatusCode);
            http.Response.Body.Position = 0;
            var body = JsonDocument.Parse(http.Response.Body).RootElement;
            Assert.Equal("PushRateLimited", body.GetProperty("error").GetProperty("message").GetString());   // 手機 api.js 讀這個
            Assert.Equal("PushRateLimited", body.GetProperty("message").GetString());
            Assert.Equal(RateLimitRejection.Code, body.GetProperty("error").GetProperty("code").GetString());
        }

        private sealed class KeyLocalizer : IStringLocalizer<ProjectZSharedResource>
        {
            public LocalizedString this[string name] => new(name, name, false);
            public LocalizedString this[string name, params object[] arguments] => new(name, name, false);
            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => Array.Empty<LocalizedString>();
        }
    }
}
