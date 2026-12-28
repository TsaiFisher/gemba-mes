using Microsoft.AspNetCore.Authorization;

namespace SmartFactory.MES.Services;

/// <summary>
/// 全站預設要登入：控制器、頁面或模組自己加的端點忘了標 <c>[Authorize]</c> 時，未登入的人會被帶到登入頁
/// （<c>/api</c> 回 401），不會直接公開。刻意公開的要明寫 <c>AllowAnonymous</c>，並在
/// <c>PublicEndpointTests</c> 登記理由。
/// </summary>
public static class LoginByDefault
{
    /// <summary>
    /// 沒有對應端點的網址（打錯、缺檔）不管，照舊回 404：轉到登入頁的話，手機的 Service Worker 會把登入頁
    /// 當成缺少的那支 JS 快取下來，監控也會把打錯的網址看成正常。
    /// </summary>
    public static readonly AuthorizationPolicy Policy = new AuthorizationPolicyBuilder()
        .RequireAssertion(c => c.User.Identity?.IsAuthenticated == true
                               || c.Resource is HttpContext http && http.GetEndpoint() is null)
        .Build();
}
