using Microsoft.Playwright;
using Xunit;

namespace SmartFactory.MES.UITests.INV
{
    /// <summary>
    /// 批號追溯（A1）桌面畫面 <c>/LotTrace</c>：從查詢列送出，追溯樹與召回範圍真的畫得出來。
    ///
    /// <para><b>為什麼要補</b>：A1 的單元與整合測試驗到 Controller 回的 ViewModel，
    /// 但「品號」是 select2 下拉——原生 select 被藏起來，選了沒寫回、或腳本把表單攔下，
    /// 畫面就停在「請先查詢」且沒有任何錯誤。選單巡覽（<c>MenuWalkSmokeTests</c>）只開頁、不送查詢，
    /// 所以這一層在此之前沒有任何測試走過（2026-12-23 盤點）。</para>
    ///
    /// <para>資料見 <see cref="LotTraceSeed"/>：測試前鋪四筆批號異動、結束一定刪掉。</para>
    /// </summary>
    [Collection("UI Tests")]
    public class LotTraceUiTests
    {
        private readonly UiTestFixture _fixture;
        public LotTraceUiTests(UiTestFixture fixture) => _fixture = fixture;

        private static Task PickProductAsync(IPage page, string productCode) =>
            // select2 的原生 select 是隱藏的；照使用者選取後 select2 做的事：寫值並觸發 change
            page.EvaluateAsync("""
                code => { const s = $('select[name="productCode"]'); s.val(code).trigger('change'); return s.val(); }
                """, productCode);

        private async Task<IPage> OpenAsync(List<string> pageErrors)
        {
            var page = await _fixture.NewPageAsync();
            await _fixture.SignInAsync(page);
            page.PageError += (_, e) => pageErrors.Add(e);
            await page.GotoAsync($"{_fixture.BaseUrl}/LotTrace", new() { WaitUntil = WaitUntilState.NetworkIdle });
            // 沒查之前只有提示，不畫結果
            Assert.Equal(0, await page.Locator("#traceTree").CountAsync());
            return page;
        }

        private static async Task SubmitAsync(IPage page, string productCode, string lotNo, string direction)
        {
            await PickProductAsync(page, productCode);
            await page.FillAsync("input[name='lotNo']", lotNo);
            await page.SelectOptionAsync("select[name='direction']", direction);
            await page.RunAndWaitForNavigationAsync(
                () => page.ClickAsync("form[method='get'] button[type='submit']"),
                new() { WaitUntil = WaitUntilState.NetworkIdle });
        }

        [UiFact]
        public async Task 反向追溯_成品批查得到投入的原料批與供應商()
        {
            var errors = new List<string>();
            await LotTraceSeed.InsertAsync();
            try
            {
                var page = await OpenAsync(errors);
                await SubmitAsync(page, LotTraceSeed.FgProduct, LotTraceSeed.FgLot, "Backward");

                // 查詢條件留在查詢列上（品號經 select2 送出後回填）
                Assert.Contains("searched=true", page.Url);
                Assert.Equal(LotTraceSeed.FgProduct,
                    await page.Locator("select[name='productCode']").InputValueAsync());

                var tree = page.Locator("#traceTree");
                await Assertions.Expect(tree).ToBeVisibleAsync();
                await Assertions.Expect(tree.Locator("tbody tr.table-primary")).ToContainTextAsync(LotTraceSeed.FgLot);
                await Assertions.Expect(tree).ToContainTextAsync(LotTraceSeed.WorkOrderId);
                await Assertions.Expect(tree).ToContainTextAsync(LotTraceSeed.RmLot);
                await Assertions.Expect(tree).ToContainTextAsync(LotTraceSeed.Partner);
                Assert.Empty(errors);
            }
            finally { await LotTraceSeed.CleanAsync(); }
        }

        [UiFact]
        public async Task 正向追溯_原料批的召回範圍列出出貨客戶與單號()
        {
            var errors = new List<string>();
            await LotTraceSeed.InsertAsync();
            try
            {
                var page = await OpenAsync(errors);
                await SubmitAsync(page, LotTraceSeed.RmProduct, LotTraceSeed.RmLot, "Forward");

                var tree = page.Locator("#traceTree");
                await Assertions.Expect(tree).ToBeVisibleAsync();
                await Assertions.Expect(tree).ToContainTextAsync(LotTraceSeed.FgLot);

                await Assertions.Expect(page.Locator("#recallScope")).ToBeVisibleAsync();
                var shipped = page.Locator(".card", new() { Has = page.Locator("td", new() { HasText = LotTraceSeed.ShipDoc }) });
                await Assertions.Expect(shipped.First).ToContainTextAsync(LotTraceSeed.Partner);
                Assert.Empty(errors);
            }
            finally { await LotTraceSeed.CleanAsync(); }
        }

        /// <summary>
        /// 沒選品號：伺服器回「條件不足」警告，不畫追溯樹。
        /// 批號必填、品號必選是因為空批號＝未管控批號，從它出發會把同品號全部異動連進來（D6）。
        /// </summary>
        [UiFact]
        public async Task 沒選品號_顯示條件不足警告而不是空白或錯誤頁()
        {
            var errors = new List<string>();
            var page = await OpenAsync(errors);
            await SubmitAsync(page, "", LotTraceSeed.FgLot, "Backward");

            await Assertions.Expect(page.Locator("div.alert-warning[role='alert']")).ToBeVisibleAsync();
            Assert.Equal(0, await page.Locator("#traceTree").CountAsync());
            Assert.Empty(errors);
        }
    }
}
