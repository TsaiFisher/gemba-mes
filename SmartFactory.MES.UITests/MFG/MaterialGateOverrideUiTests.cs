using System.Text.Json;
using Microsoft.Playwright;
using Xunit;

namespace SmartFactory.MES.UITests.MFG
{
    /// <summary>
    /// 2026-11-19 兩個新畫面入口的畫面層測試：工單「缺料放行／撤銷放行」、品號表單「生產設定」。
    ///
    /// <para><b>為什麼要有這一支</b>：兩者的後端都有單元／整合測試，但畫面層的串接
    /// （data-action 委派、prompt 取原因、fetch 帶防偽權杖、存檔綁定與編輯寫回）沒有任何測試點過。
    /// 這一層壞掉的樣子是「按了沒反應」或「存了但沒存進去」，沒有錯誤訊息——
    /// 品號的最小批量／批量倍數正是這樣：控制器有綁定卻沒有欄位、編輯也不寫回，批量政策因此一直無法啟用。</para>
    ///
    /// <para>資料：scripts/seed-e2e-fixture.sql 的已投產工單 E2E-WO0001（種子會清掉放行三欄）。
    /// 品號由測試自己建，結束時以 SQL 刪除。</para>
    /// </summary>
    public class MaterialGateOverrideUiTests : FlowTestBase
    {
        private const string Wo = "E2E-WO0001";
        private const string Reason = "E2E 缺料放行：替代料已到線邊";

        public MaterialGateOverrideUiTests(UiTestFixture fixture) : base(fixture) { }

        // ── 工單缺料放行 ─────────────────────────────────────────────────────

        [UiFact]
        public async Task 已投產工單_明細面板按缺料放行填原因_寫入工單_再按撤銷_清除()
        {
            await ResetFixtureAsync();
            // prompt 要回答原因，不能用 NewFlowPageAsync 那個一律空白接受的 handler
            // （同一個 dialog 掛兩個 handler 會被處理兩次而打掛 test host）。
            var page = await _fixture.NewLoggedInPageAsync();
            page.PageError += (_, e) => JsErrors.Add(e);
            page.Dialog += (_, d) =>
            {
                DialogMessages.Add($"{d.Type}: {d.Message}");
                _ = d.Type == DialogType.Prompt ? d.AcceptAsync(Reason) : d.AcceptAsync();
            };

            // ① 放行
            await OpenWoPanelAsync(page, "overrideWoMaterialGate");
            var json = await ClickAndCaptureJsonAsync(page,
                "#sidePanelBody [data-action='overrideWoMaterialGate']", "/WorkOrder/OverrideMaterialGate");
            AssertSuccess(json, "缺料放行");

            Assert.Equal(Reason, await SeedFixture.ScalarAsync<string>(
                $"SELECT \"MaterialGateOverrideReason\" FROM \"WorkOrders\" WHERE \"WorkOrderId\" = '{Wo}'"));
            Assert.False(string.IsNullOrEmpty(await SeedFixture.ScalarAsync<string>(
                $"SELECT \"MaterialGateOverrideBy\" FROM \"WorkOrders\" WHERE \"WorkOrderId\" = '{Wo}'")),
                "缺料放行沒有記錄放行人");
            Assert.True(await SeedFixture.ScalarAsync<bool>(
                $"SELECT \"MaterialGateOverrideAt\" IS NOT NULL FROM \"WorkOrders\" WHERE \"WorkOrderId\" = '{Wo}'"),
                "缺料放行沒有記錄放行時間");

            // ② 重開面板：放行鈕換成撤銷鈕，且畫面看得到原因
            await page.WaitForTimeoutAsync(1500);   // 成功後 800ms reload
            await OpenWoPanelAsync(page, "revokeWoMaterialGate");
            Assert.Equal(0, await page.Locator("#sidePanelBody [data-action='overrideWoMaterialGate']").CountAsync());
            Assert.Contains(Reason, await page.InnerTextAsync("#sidePanelBody"));

            // ③ 撤銷
            json = await ClickAndCaptureJsonAsync(page,
                "#sidePanelBody [data-action='revokeWoMaterialGate']", "/WorkOrder/RevokeMaterialGateOverride");
            AssertSuccess(json, "撤銷缺料放行");
            Assert.Equal(0, await SeedFixture.ScalarAsync<int>(
                $"SELECT COUNT(*)::int FROM \"WorkOrders\" WHERE \"WorkOrderId\" = '{Wo}' AND (\"MaterialGateOverrideReason\" IS NOT NULL "
                + "OR \"MaterialGateOverrideBy\" IS NOT NULL OR \"MaterialGateOverrideAt\" IS NOT NULL)"));
            AssertNoJsErrors();
        }

        private async Task OpenWoPanelAsync(IPage page, string readyAction)
        {
            await GotoAsync(page, $"/WorkOrder?searched=true&searchText={Wo}&pageSize=50");
            await OpenRowPanelAsync(page, Wo, "/WorkOrder/Details", $"#sidePanelBody [data-action='{readyAction}']");
        }

        // ── 品號生產設定 ─────────────────────────────────────────────────────

        [UiFact]
        public async Task 品號表單生產設定_新增存得進去_編輯也寫得回去()
        {
            var code = $"E2EPS{DateTime.UtcNow:HHmmssfff}";
            var page = await NewFlowPageAsync();
            try
            {
                // ① 新增：預設發料方式＝後沖、最小批量 10、批量倍數 5
                await GotoAsync(page, "/Product");
                await page.ClickAsync("button[data-url$='/Product/Create']");
                await page.WaitForSelectorAsync("#crudPanelBody input[name='ProductCode']");
                await page.FillAsync("#crudPanelBody input[name='ProductCode']", code);
                await page.FillAsync("#crudPanelBody input[name='ProductName']", $"E2E 生產設定 {code}");
                await page.Locator("#crudPanelBody select[name='StockUom']").SelectOptionAsync(new SelectOptionValue { Index = 1 });
                await page.Locator("#crudPanelBody input[name='CategoryCode']").First.CheckAsync();
                await page.SelectOptionAsync("#crudPanelBody select[name='DefaultIssueMethod']", "Backflush");
                await page.FillAsync("#crudPanelBody input[name='MinLotSize']", "10");
                await page.FillAsync("#crudPanelBody input[name='LotMultiple']", "5");
                await SaveProductPanelAsync(page, "新增品號");

                Assert.Equal("2|10|5", await ProductionSettingsAsync(code));   // MaterialIssueMethod.Backflush = 2

                // ② 編輯：改成推式、最小批量 20、清掉批量倍數（原本編輯不寫回，改了也沒用）
                await GotoAsync(page, $"/Product?searched=true&searchTerm={code}");
                await page.Locator($"[data-url$='/Product/Edit?code={code}'], [data-url$='/Product/Edit/{code}']").First.ClickAsync();
                await page.WaitForSelectorAsync("#crudPanelBody select[name='DefaultIssueMethod']");
                Assert.Equal("Backflush", await page.InputValueAsync("#crudPanelBody select[name='DefaultIssueMethod']"));
                await page.SelectOptionAsync("#crudPanelBody select[name='DefaultIssueMethod']", "Push");
                await page.FillAsync("#crudPanelBody input[name='MinLotSize']", "20");
                await page.FillAsync("#crudPanelBody input[name='LotMultiple']", "");
                await SaveProductPanelAsync(page, "編輯品號");

                Assert.Equal("0|20|", await ProductionSettingsAsync(code));
                AssertNoJsErrors();
            }
            finally
            {
                await SeedFixture.ExecAsync($"DELETE FROM \"Products\" WHERE \"ProductCode\" = '{code}'");
            }
        }

        private static Task<string?> ProductionSettingsAsync(string code)
            => SeedFixture.ScalarAsync<string>(
                "SELECT COALESCE(\"DefaultIssueMethod\"::text,'') || '|' || COALESCE(trim_scale(\"MinLotSize\")::text,'') "
                + $"|| '|' || COALESCE(trim_scale(\"LotMultiple\")::text,'') FROM \"Products\" WHERE \"ProductCode\" = '{code}'");

        /// <summary>按存檔並確認真的送出 POST 且回成功（面板沒有驗證訊息不是證據：沒送出時一樣乾淨）。</summary>
        private async Task SaveProductPanelAsync(IPage page, string what)
        {
            var response = await page.RunAndWaitForResponseAsync(
                () => page.ClickAsync("#crudPanelBody button[type='submit']"),
                r => r.Request.Method == "POST" && r.Url.Contains("/Product/", StringComparison.OrdinalIgnoreCase),
                new PageRunAndWaitForResponseOptions { Timeout = 15_000 });
            // 存檔成功會重新整理列表（甚至整頁 reload）：等它安定再讀，否則會在導航中途讀到「執行環境已銷毀」
            string[] errors = [];
            for (var attempt = 0; attempt < 3; attempt++)
            {
                await page.WaitForTimeoutAsync(1200);
                await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
                try
                {
                    errors = await page.EvaluateAsync<string[]>(
                        "() => [...document.querySelectorAll('#crudPanelBody .field-validation-error, #crudPanelBody span.text-danger')]"
                        + ".map(e => e.textContent.trim()).filter(t => t)");
                    break;
                }
                catch (PlaywrightException) when (attempt < 2) { }
            }
            Assert.True(response.Status < 400 && errors.Length == 0,
                $"{what}存檔失敗：HTTP {response.Status}；欄位錯誤：{string.Join("／", errors)}{DescribeDialogs()}");
        }

        // ── 共用 ─────────────────────────────────────────────────────────────

        private async Task<JsonElement> ClickAndCaptureJsonAsync(IPage page, string selector, string urlFragment)
        {
            IResponse response;
            try
            {
                response = await page.RunAndWaitForResponseAsync(
                    () => page.ClickAsync(selector),
                    r => r.Request.Method == "POST" && r.Url.Contains(urlFragment, StringComparison.OrdinalIgnoreCase),
                    new PageRunAndWaitForResponseOptions { Timeout = 10_000 });
            }
            catch (TimeoutException)
            {
                throw new Xunit.Sdk.XunitException(
                    $"按下 {selector} 後沒有發出 POST {urlFragment}——按鈕沒有任何作用。{DescribeDialogs()}");
            }
            return JsonDocument.Parse(await response.TextAsync()).RootElement.Clone();
        }

        private void AssertSuccess(JsonElement json, string what)
            => Assert.True(json.TryGetProperty("success", out var s) && s.GetBoolean(),
                $"{what}失敗：{json}{DescribeDialogs()}");

        private void AssertNoJsErrors()
            => Assert.True(JsErrors.Count == 0, $"出現 JS 錯誤：\n{string.Join("\n", JsErrors)}");
    }
}
