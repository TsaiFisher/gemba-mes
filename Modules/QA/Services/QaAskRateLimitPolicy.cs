using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;

namespace SmartFactory.MES.Modules.QA.Services;

/// <summary>
/// Q&amp;A 提問的每人每分鐘上限（2026-11-20）。
///
/// <para><b>與 <see cref="InferenceGate"/> 的分工</b>：閘門管「同一時間」——每人一題、全站名額、排隊深度；
/// 這裡管「一段時間內」。只有閘門的話，一個人可以在上一題結束的瞬間立刻再送（腳本迴圈、
/// 或斷路器開著時每題 0.1 秒就回來），連續占用唯一的推論名額。</para>
///
/// <para><b>自帶 <see cref="OnRejected"/>，不靠全域的</b>：全域的拒絕處理在 Core 的
/// <c>LoginRateLimiting</c>，會發出「LoginRateLimitExceeded」資安警示——Q&amp;A 被限流不是登入暴力嘗試。
/// 端點規則有自己的 OnRejected 時，中介軟體用它取代全域那支。</para>
///
/// <para>分組鍵是使用者 Id；未登入（理論上到不了，控制器要求登入）退回 IP。</para>
/// </summary>
public sealed class QaAskRateLimitPolicy : IRateLimiterPolicy<string>
{
    public const string Name = "qaAsk";
    public const string PerMinuteKey = "Features:QaAssistant:AskPerMinute";

    /// <summary>
    /// 一題至少要幾秒（查詢嵌入＋生成），正常手動提問一分鐘到不了 10 題；
    /// 會碰到這個上限的，幾乎只有自動化迴圈與「失敗後狂按重送」。
    /// </summary>
    public const int DefaultPerMinute = 10;

    private readonly int _permit;

    public QaAskRateLimitPolicy(IConfiguration configuration)
    {
        var v = configuration.GetValue<int?>(PerMinuteKey);
        _permit = v is > 0 ? v.Value : DefaultPerMinute;
    }

    public RateLimitPartition<string> GetPartition(HttpContext httpContext) =>
        RateLimitPartition.GetFixedWindowLimiter(
            SmartFactory.MES.Modules._Shared.RateLimitRejection.UserOrIp(httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = _permit,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            });

    // 與 Ask／AskData 失敗時的格式相同（success／message），畫面不必另寫一套判斷。
    public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected =>
        (context, ct) => SmartFactory.MES.Modules._Shared.RateLimitRejection.WriteJsonAsync(context, "QaAskRateLimited", ct);
}
