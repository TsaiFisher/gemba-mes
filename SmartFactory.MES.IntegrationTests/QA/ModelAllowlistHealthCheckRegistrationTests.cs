using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using SmartFactory.MES.Modules.QA.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.QA
{
    /// <summary>
    /// 模型允許清單的健康檢查真的註冊進應用程式（C7 D4、§9 #1）。
    /// 放在 fork 自己的檔案：<c>HealthCheckTests.cs</c> 是 Core 既有檔，就地加測試會被漂移守門擋下。
    /// </summary>
    [Collection("Integration")]
    public class ModelAllowlistHealthCheckRegistrationTests
    {
        private readonly TestWebApplicationFactory _factory;

        public ModelAllowlistHealthCheckRegistrationTests(TestWebApplicationFactory factory) => _factory = factory;

        [Fact]
        public async Task 模型允許清單檢查有註冊且從不回Unhealthy()
        {
            // 共用 factory 開著 Q&A，所以這一項必須在；它只能是 Healthy 或 Degraded——
            // 不管開發機設定的是哪顆模型，都不可以讓 /health 變成 503。
            _ = _factory.CreateClient();
            var report = await _factory.Services.GetRequiredService<HealthCheckService>()
                .CheckHealthAsync(r => r.Name == ModelAllowlistHealthCheck.Name);
            var entry = Assert.Single(report.Entries);
            Assert.NotEqual(HealthStatus.Unhealthy, entry.Value.Status);
        }
    }
}
