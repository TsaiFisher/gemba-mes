using System.Security.Claims;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Localization;

namespace SmartFactory.MES.Modules._Shared;

/// <summary>
/// 端點限流規則的共用拒絕回應：429＋Retry-After＋前端看得懂的 JSON。
///
/// <para><b>為什麼每條端點規則都要有自己的 OnRejected</b>：沒有的話，中介軟體會改用全域那支——
/// 它在 Core 的 <c>LoginRateLimiting</c>，會發出 <c>LoginRateLimitExceeded</c> 資安警示。
/// 2026-11-20 實測：推播測試連按到被限流，日誌就出現
/// 「SECURITY_ALERT kind=LoginRateLimitExceeded … Credential request rate limit exceeded」，
/// 而根本沒有人在嘗試登入。誤報多了，真的暴力嘗試就會被當成雜訊。</para>
///
/// <para>回應同時給兩種格式：桌機讀 <c>success／message</c>，手機 <c>api.js</c> 讀 <c>error.message</c>。</para>
/// </summary>
public static class RateLimitRejection
{
    public const string Code = "RATE_LIMITED";

    public static async ValueTask WriteJsonAsync(OnRejectedContext context, string messageKey, CancellationToken ct)
    {
        var http = context.HttpContext;
        http.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            http.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString();

        var message = http.RequestServices.GetRequiredService<IStringLocalizer<ProjectZSharedResource>>()[messageKey].Value;
        await http.Response.WriteAsJsonAsync(
            new { success = false, message, error = new { code = Code, message } }, ct);
    }

    /// <summary>依使用者分組；未登入退回 IP。</summary>
    public static string UserOrIp(HttpContext http) =>
        http.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? "ip:" + (http.Connection.RemoteIpAddress?.ToString() ?? "unknown");
}

/// <summary>
/// 推播訂閱／測試推播的每人每分鐘上限（原本是 ProjectZSecurityModule 裡的匿名規則，
/// 額度與分組不變）。改成類別是為了帶自己的 OnRejected，見 <see cref="RateLimitRejection"/>。
/// </summary>
public sealed class PushRateLimitPolicy : IRateLimiterPolicy<string>
{
    public const string Name = "pushRateLimit";
    public const int PerMinute = 10;

    public RateLimitPartition<string> GetPartition(HttpContext httpContext) =>
        RateLimitPartition.GetFixedWindowLimiter(RateLimitRejection.UserOrIp(httpContext),
            _ => new FixedWindowRateLimiterOptions
            { PermitLimit = PerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });

    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected =>
        (context, ct) => RateLimitRejection.WriteJsonAsync(context, "PushRateLimited", ct);
}
