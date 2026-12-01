using System.Globalization;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Data;
using SmartFactory.MES.IntegrationTests.MFG;
using SmartFactory.MES.Models;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.IntegrationTests
{
    /// <summary>
    /// 稽核日誌畫面顯示資料表名稱而不是類別名稱（Core IAuditEntityTypeLabels ＋ ProjectZ contributor）。
    /// 走完整 HTTP 管線渲染真的 View——名稱服務的單元測試驗不到 View 有沒有真的改用它。
    /// </summary>
    [Collection("ScheduleIntegration")]
    public class AuditLogEntityLabelIntegrationTests : IAsyncLifetime
    {
        private const string Plant = "P1";
        private readonly string _entityId = "ITEST-AUDITLBL-" + Guid.NewGuid().ToString("N")[..8];
        private readonly string _logId = Guid.NewGuid().ToString();
        private readonly AuthedScheduleFactory _factory;

        public AuditLogEntityLabelIntegrationTests(AuthedScheduleFactory factory) => _factory = factory;

        public async Task InitializeAsync()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.AuditLogs.Add(new AuditLog
            {
                Id = _logId, Timestamp = DateTime.UtcNow, UserName = "itest", Action = "Update",
                EntityType = "WorkOrder", EntityId = _entityId, PlantId = Plant,
            });
            await db.SaveChangesAsync();
        }

        public async Task DisposeAsync()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await db.AuditLogs.IgnoreQueryFilters().Where(a => a.Id == _logId).ExecuteDeleteAsync();
        }

        /// <summary>兩種語系的名稱；回應用哪一種取決於請求文化，兩者其一出現即可，但不可只剩代碼。</summary>
        private (string Zh, string En) Labels()
        {
            using var scope = _factory.Services.CreateScope();
            var labels = scope.ServiceProvider.GetRequiredService<IAuditEntityTypeLabels>();
            string In(string c) { var o = CultureInfo.CurrentUICulture; CultureInfo.CurrentUICulture = new(c);
                try { return labels.Get("WorkOrder"); } finally { CultureInfo.CurrentUICulture = o; } }
            return (In("zh-TW"), In("en-US"));
        }

        [Fact]
        public async Task 列表與下拉_顯示資料表名稱()
        {
            var (zh, en) = Labels();
            Assert.NotEqual("WorkOrder", zh);   // 前提：ProjectZ 的 contributor 真的有註冊
            var resp = await _factory.CreateClient().GetAsync(
                $"/AuditLog?searched=true&entityType=WorkOrder&searchTerm={_entityId}");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());

            Assert.Contains(_entityId, html);
            Assert.True(html.Contains($">{zh}<") || html.Contains($">{en}<"), "列表／下拉沒有顯示資料表名稱");
            Assert.Contains("title=\"WorkOrder\"", html);              // 代碼留在 title
            Assert.Contains("<option value=\"WorkOrder\"", html);      // 篩選值仍是代碼
        }

        [Fact]
        public async Task 明細_名稱與代碼並列()
        {
            var (zh, en) = Labels();
            var client = _factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
            var resp = await client.GetAsync($"/AuditLog/Details/{_logId}");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            var html = WebUtility.HtmlDecode(await resp.Content.ReadAsStringAsync());

            Assert.True(html.Contains(zh) || html.Contains(en));
            Assert.Contains(">WorkOrder</code>", html);
        }
    }
}
