using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.BAS.Models;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.MFG
{
    /// <summary>
    /// 領料單表單把品號清單塞進 JS：品號是使用者維護、沒有格式限制的主檔，
    /// 含引號、反斜線、<c>&lt;/script&gt;</c> 的代碼也必須原樣回到 JS，不得跳出字串（2026-11-24）。
    ///
    /// <para>原本寫法是 <c>'@Html.Raw(code.Replace("'", "\\'"))'</c>：只換引號、不換反斜線，
    /// 代碼含 <c>\'</c> 就變成 <c>\\'</c>，字串提前結束、後面當程式執行——那個 script 區塊帶 CSP nonce，
    /// CSP 擋不住。改為 JSON 序列化後，本測試從真的回應裡取出那段陣列、以 JSON 解析，
    /// 必須解得開且代碼一字不差。R42 在原始碼層守寫法，這裡守實際輸出。</para>
    /// </summary>
    [Collection("ScheduleIntegration")]
    public class MaterialSlipFormJsLiteralTests
    {
        private const string Hostile = @"ZZJS\'+1+'</script>";

        private readonly AuthedScheduleFactory _factory;

        public MaterialSlipFormJsLiteralTests(AuthedScheduleFactory factory) => _factory = factory;

        [Fact]
        public async Task ProductCodeWithQuoteBackslashAndScriptTag_RoundTripsAsJson()
        {
            using (var scope = _factory.Services.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await db.Products.IgnoreQueryFilters().Where(p => p.ProductCode == Hostile).ExecuteDeleteAsync();
                db.Products.Add(new Product { ProductCode = Hostile, ProductName = "JS 跳脫整測品", StockUom = "PC", IsActive = true });
                await db.SaveChangesAsync();
            }

            try
            {
                var client = _factory.CreateClient();
                client.DefaultRequestHeaders.Add("X-Requested-With", "XMLHttpRequest");
                var resp = await client.GetAsync("/MaterialSlip/Form?category=InternalIssue");
                var html = await resp.Content.ReadAsStringAsync();
                Assert.True(resp.StatusCode == HttpStatusCode.OK, $"HTTP {(int)resp.StatusCode}：{html[..Math.Min(400, html.Length)]}");

                // </script> 不得原樣出現在 script 區塊裡（序列化器會轉成 \u003C）
                Assert.DoesNotContain("</script>'", html);

                var m = Regex.Match(html, @"var _msProducts\s*=\s*(\[.*?\]);", RegexOptions.Singleline);
                Assert.True(m.Success, "回應裡找不到 _msProducts——表單結構變了，本測試沒驗到東西");

                using var doc = JsonDocument.Parse(m.Groups[1].Value);   // 解不開＝語法已被代碼破壞
                var codes = doc.RootElement.EnumerateArray().Select(e => e.GetProperty("code").GetString()).ToList();
                Assert.Contains(Hostile, codes);
            }
            finally
            {
                using var scope = _factory.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await db.Products.IgnoreQueryFilters().Where(p => p.ProductCode == Hostile).ExecuteDeleteAsync();
            }
        }
    }
}
