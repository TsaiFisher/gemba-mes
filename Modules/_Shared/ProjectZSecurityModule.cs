using Microsoft.AspNetCore.RateLimiting;
using System.Threading.RateLimiting;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules._Shared;

public sealed class ProjectZSecurityModule : IAppModule
{
    public void RegisterServices(IServiceCollection services, IConfiguration configuration)
    {
            // 推播訂閱／測試推播限流。規則帶自己的 OnRejected，否則被限流時會走到 Core 全域那支、
            // 誤發 LoginRateLimitExceeded 資安警示（見 RateLimitRejection）。
            services.AddRateLimiter(options =>
                options.AddPolicy<string, PushRateLimitPolicy>(PushRateLimitPolicy.Name));

            // 離線佇列補送的排入者複核（見 QueuedUserFilter）。放在模組而非 Program.cs：Program.cs 是 Core 檔。
            // Order 取負值：身分不符時，後面的廠別快照等檢查都沒有意義，先擋。
            services.AddScoped<SmartFactory.MES.Filters.QueuedUserFilter>();
            services.Configure<Microsoft.AspNetCore.Mvc.MvcOptions>(o =>
                o.Filters.AddService<SmartFactory.MES.Filters.QueuedUserFilter>(order: -100));
    }
    public void Configure(WebApplication app) { }
}
