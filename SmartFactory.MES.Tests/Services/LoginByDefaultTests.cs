using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Infrastructure;
using Microsoft.AspNetCore.Http;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests.Services
{
    /// <summary>全站預設登入的判斷本身；有沒有接上由 PublicEndpointTests 走訪實際端點確認。</summary>
    public class LoginByDefaultTests
    {
        [Theory]
        [InlineData(false, true, false)]
        [InlineData(true, true, true)]
        [InlineData(false, false, true)]   // 沒有對應端點：放行給後面回 404
        public async Task 未登入只擋有端點的網址(bool signedIn, bool hasEndpoint, bool allowed)
        {
            var http = new DefaultHttpContext();
            if (hasEndpoint) http.SetEndpoint(new Endpoint(null, null, "probe"));
            var user = new ClaimsPrincipal(signedIn ? new ClaimsIdentity("test") : new ClaimsIdentity());
            var context = new AuthorizationHandlerContext(LoginByDefault.Policy.Requirements, user, http);

            await Assert.IsType<AssertionRequirement>(Assert.Single(LoginByDefault.Policy.Requirements)).HandleAsync(context);

            Assert.Equal(allowed, context.HasSucceeded);
        }
    }
}
