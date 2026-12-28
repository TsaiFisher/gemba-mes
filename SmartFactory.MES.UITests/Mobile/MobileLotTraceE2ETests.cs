using Microsoft.Playwright;
using SmartFactory.MES.UITests.Acceptance;
using SmartFactory.MES.UITests.INV;
using Xunit;

namespace SmartFactory.MES.UITests.Mobile
{
    /// <summary>
    /// 手機追溯摘要 <c>/mobile/inv/lot-trace.html</c> 走真後端：輸入批號 → 起點、反向一層來源、召回範圍筆數都填上。
    ///
    /// <para><b>為什麼要補</b>：這頁讀 <c>GET /api/mobile/inv/lot-trace</c> 的回應欄位
    /// （<c>start.lotNo</c>、<c>sources</c>、<c>recall.customers</c>…）逐一填進 DOM，
    /// 欄位名稱一改或大小寫讀錯，畫面就靜默停在「—」。API 有控制器單元測試、頁面只有腳本載入煙霧測試，
    /// 兩者中間這一段在此之前沒有測試走過（2026-12-23 盤點）。手機頁不在側邊選單上，
    /// <c>MenuWalkSmokeTests</c> 也涵蓋不到。</para>
    /// </summary>
    [Collection("UI Tests")]
    public class MobileLotTraceE2ETests
    {
        private readonly UiTestFixture _fixture;
        public MobileLotTraceE2ETests(UiTestFixture fixture) => _fixture = fixture;

        [UiFact]
        public async Task 輸入成品批號_顯示來源原料批與已出貨客戶數()
        {
            await LotTraceSeed.InsertAsync();
            var (ctx, page) = await MobileUi.SignInAsync(_fixture);
            var errors = new List<string>();
            page.PageError += (_, e) => errors.Add(e);
            try
            {
                await page.GotoAsync($"{_fixture.BaseUrl}/mobile/inv/lot-trace.html");
                await page.FillAsync("#codeInput", LotTraceSeed.FgLot);
                await page.ClickAsync("[data-action='queryTrace']");

                await Assertions.Expect(page.Locator("#resultSection")).ToBeVisibleAsync(new() { Timeout = 10_000 });
                await Assertions.Expect(page.Locator("#startProduct")).ToHaveTextAsync(LotTraceSeed.FgProduct);
                await Assertions.Expect(page.Locator("#startLot")).ToHaveTextAsync(LotTraceSeed.FgLot);
                await Assertions.Expect(page.Locator("#sourceRows")).ToContainTextAsync(LotTraceSeed.WorkOrderId);
                await Assertions.Expect(page.Locator("#sourceRows")).ToContainTextAsync(LotTraceSeed.RmLot);
                await Assertions.Expect(page.Locator("#rcCustomers")).ToHaveTextAsync("1");

                // 「在桌機看」連到桌面追溯頁，帶著同一個起點
                var backward = await page.Locator("#desktopBackward").GetAttributeAsync("href");
                Assert.NotNull(backward);
                Assert.Contains("/LotTrace", backward);
                Assert.Contains(LotTraceSeed.FgLot, backward);

                Assert.Equal(0, await page.Locator("#toast-container .toast.text-bg-danger").CountAsync());
                Assert.Empty(errors);
            }
            finally
            {
                await ctx.CloseAsync();
                await LotTraceSeed.CleanAsync();
            }
        }

        [UiFact]
        public async Task 查不到的批號_提示錯誤且不顯示結果()
        {
            await LotTraceSeed.CleanAsync();
            var (ctx, page) = await MobileUi.SignInAsync(_fixture);
            try
            {
                await page.GotoAsync($"{_fixture.BaseUrl}/mobile/inv/lot-trace.html");
                await page.FillAsync("#codeInput", "UIT-A1-NONE");
                var (text, success) = await MobileUi.ToastAfterAsync(page, () => page.ClickAsync("[data-action='queryTrace']"));
                Assert.False(success, $"查不到的批號卻顯示成功：{text}");
                Assert.False(string.IsNullOrWhiteSpace(text));
                await Assertions.Expect(page.Locator("#resultSection")).ToBeHiddenAsync();
            }
            finally { await ctx.CloseAsync(); }
        }
    }
}
