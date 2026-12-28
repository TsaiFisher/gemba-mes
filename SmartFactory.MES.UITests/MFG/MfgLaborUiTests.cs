using System.Text.Json;
using Microsoft.Playwright;
using Xunit;

namespace SmartFactory.MES.UITests.MFG
{
    /// <summary>
    /// 2026-11-20／23 製造人工相關改動的畫面層測試：一人多機（工作中心開關＋開工守門）、
    /// 超量報工容許率（工作中心欄位）、報工報滿一併下工（含結案前問尾數）、上工待確認。
    ///
    /// <para><b>為什麼要有這一支</b>：後端都有單元／整合測試，但畫面層的串接——工作中心表單兩個新欄位
    /// 存得進去、編輯寫得回去；開工被擋時使用者看得到是哪張派工；報工面板在報滿前先問尾數；
    /// 上工待確認的清單與確認面板——沒有任何 Playwright 走過。這一層壞掉的樣子是
    /// 「勾了沒存進去」「按了沒反應」「被擋卻不知道為什麼」，沒有錯誤訊息。</para>
    ///
    /// <para>資料：scripts/seed-e2e-fixture.sql ㉙。種子不放任何未下工（Open）的上工——
    /// 守門看的是同一作業員有沒有未下工，admin 留一筆會擋下其他所有以 admin 開工的測試。
    /// 需要未下工上工的測試自己以 SQL 建，在 finally 清掉並重跑種子。</para>
    /// </summary>
    public class MfgLaborUiTests : FlowTestBase
    {
        // ProductionSessionStatus：0=Open、1=Closed、2=AutoClosed；DispatchStatus：5=Closed
        private const int SessionOpen = 0, SessionClosed = 1, SessionAutoClosed = 2, DispatchClosed = 5;
        private const string AdminId = "(SELECT \"Id\" FROM \"AspNetUsers\" WHERE \"UserName\" = 'admin')";

        public MfgLaborUiTests(UiTestFixture fixture) : base(fixture) { }

        // ── 一人多機：開工守門 × 工作中心開關 ─────────────────────────────────────

        [UiFact]
        public async Task 別張派工還沒下工_開工被擋並指出派工_工作中心開放一人多機後_可開工()
        {
            await ResetFixtureAsync();
            try
            {
                // 只留 DP0061 這一筆未下工：其他測試若中途失敗留下 admin 的未下工，訊息會多列幾張、
                // 開放 WC03 之後仍被別處擋——那是別支測試的殘留，不是這裡要驗的行為。
                await SeedFixture.ExecAsync(
                    $"UPDATE \"ProductionSessions\" SET \"Status\" = {SessionClosed}, \"EndAt\" = now() "
                    + $"WHERE \"OperatorId\" = {AdminId} AND \"Status\" = {SessionOpen}");
                await AddOpenSessionAsync("E2E-SS0061", "E2E-DP0061", "E2E-WO0061");

                var page = await NewFlowPageAsync();

                // ① WC03 未開放：DP0062（WC04 已開放）開工被擋，訊息指出 DP0061
                var json = await StartSessionAsync(page, "E2E-DP0062");
                Assert.False(Success(json), $"另有未下工且 WC03 未開放一人多機，開工應被擋：{json}");
                Assert.Contains("E2E-DP0061", Message(json));
                Assert.Contains(DialogMessages, m => m.Contains("E2E-DP0061"));   // 使用者看得到，不只回應裡有
                Assert.Equal(0, await OpenSessionCountAsync("E2E-DP0062"));

                // ② 在工作中心畫面打開 WC03 的「允許一人多機」，順便設超量報工容許率 2.5%
                await EditWorkCenterAsync(page, "E2E-WC03", allowMulti: true, tolerance: "2.5");
                Assert.Equal("true|2.5", await WorkCenterSettingsAsync("E2E-WC03"));

                // ③ 兩邊都開放：同一位作業員可以同時開著兩張
                json = await StartSessionAsync(page, "E2E-DP0062");
                Assert.True(Success(json), $"兩邊工作中心都開放一人多機，開工應成功：{json}{DescribeDialogs()}");
                Assert.Equal(1, await OpenSessionCountAsync("E2E-DP0062"));
                Assert.Equal(1, await OpenSessionCountAsync("E2E-DP0061"));

                // ④ 編輯寫得回去：關掉開關、清空容許率（空白＝沿用廠別參數）
                await EditWorkCenterAsync(page, "E2E-WC03", allowMulti: false, tolerance: "");
                Assert.Equal("false|", await WorkCenterSettingsAsync("E2E-WC03"));
                AssertNoJsErrors();
            }
            finally
            {
                await SeedFixture.ExecAsync("DELETE FROM \"ProductionSessions\" WHERE \"DispatchId\" IN ('E2E-DP0061','E2E-DP0062')");
                await ResetFixtureAsync();
            }
        }

        // ── 報工報滿：先問尾數、派工結案、上工一併下工 ─────────────────────────────

        [UiFact]
        public async Task 報工一次報滿_先問尾數_派工結案且上工一併下工並入帳()
        {
            await ResetFixtureAsync();
            try
            {
                await AddOpenSessionAsync("E2E-SS0063", "E2E-DP0063", "E2E-WO0063", startedHoursAgo: 1);
                var page = await NewFlowPageAsync();

                // 先報一部分：不問尾數、上工仍開著（批次轉移：人還在線上）
                await ReportAsync(page, "E2E-DP0063", "2");
                Assert.True(DialogMessages.Count == 0, $"沒報滿不該問尾數：{DescribeDialogs()}");
                Assert.Equal(SessionOpen, await SessionStatusAsync("E2E-SS0063"));
                // 不刻意等：報工後 2 秒（ReportEtaNotifier.DebounceMs）背景重算這張派工的 ETA、寫回 ScheduledEnd，
                // 第二次報工常剛好撞上。原本桌機直接回「資料已被其他人修改」要人重按（這支測試第一版就撞到）；
                // 2026-11-23 起伺服器端自動重試，這裡照真實節奏連報，順便守著重試。

                // 剩下 3 一次報滿：送出前先問尾數（結案後不能再補報）
                await ReportAsync(page, "E2E-DP0063", "3");
                Assert.True(DialogMessages.Count >= 1, "報到滿量前應先跳出「還有尾數要一起報嗎」確認，實際沒有任何對話框。");

                Assert.Equal(DispatchClosed, await SeedFixture.ScalarAsync<int>(
                    "SELECT \"Status\" FROM \"Dispatches\" WHERE \"DispatchId\" = 'E2E-DP0063'"));
                Assert.Equal(SessionClosed, await SessionStatusAsync("E2E-SS0063"));
                Assert.True(await SeedFixture.ScalarAsync<bool>(
                    "SELECT \"EndAt\" IS NOT NULL FROM \"ProductionSessions\" WHERE \"SessionId\" = 'E2E-SS0063'"),
                    "報滿結案後上工應有下工時間");
                // 上工約 1 小時 × 人工 300：入帳了，而且只入一次（不是 600）
                Assert.InRange(await SeedFixture.ScalarAsync<decimal>(
                    "SELECT \"ActualLaborCost\" FROM \"WorkOrders\" WHERE \"WorkOrderId\" = 'E2E-WO0063'"), 280m, 330m);
                AssertNoJsErrors();
            }
            finally
            {
                await ResetFixtureAsync();
            }
        }

        // ── 上工待確認 ─────────────────────────────────────────────────────────

        [UiFact]
        public async Task 上工待確認_列出自動收斂的上工_晚於現在被拒_填實際下工後轉已確認並補差額()
        {
            await ResetFixtureAsync();
            try
            {
                var page = await NewFlowPageAsync();
                await GotoAsync(page, "/SessionReview?searched=true");
                await AssertVisibleInListAsync(page, "E2E-DP0064", "上工待確認清單（預設＝待確認）");

                // ① 不合理的下工時間（晚於現在）：拒絕、資料不變
                await OpenRowPanelAsync(page, "E2E-DP0064", "/SessionReview/Review", "#srActualEnd");
                var future = TaipeiNow().AddHours(3);
                await page.FillAsync("#srActualEnd", future.ToString("yyyy-MM-ddTHH:mm"));
                var json = await SubmitReviewAsync(page);
                Assert.False(Success(json), $"下工時間晚於現在應被拒：{json}");
                Assert.Equal(SessionAutoClosed, await SessionStatusAsync("E2E-SS0064"));

                // ② 實際 16:00 下工（推定 17:00）：轉已確認、記確認人與說明、人工與機台各退 1 小時
                await GotoAsync(page, "/SessionReview?searched=true");
                await OpenRowPanelAsync(page, "E2E-DP0064", "/SessionReview/Review", "#srActualEnd");
                var actual = TaipeiNow().Date.AddDays(-1).AddHours(16);
                await page.FillAsync("#srActualEnd", actual.ToString("yyyy-MM-ddTHH:mm"));
                await page.FillAsync("#srRemark", "E2E 實際 16:00 下工");
                json = await SubmitReviewAsync(page);
                Assert.True(Success(json), $"確認失敗：{json}{DescribeDialogs()}");

                Assert.Equal(SessionClosed, await SessionStatusAsync("E2E-SS0064"));
                Assert.Equal("E2E 實際 16:00 下工|t", await SeedFixture.ScalarAsync<string>(
                    "SELECT \"ReviewRemark\" || '|' || (\"ReviewedBy\" IS NOT NULL AND \"ReviewedAt\" IS NOT NULL)::text::char(1) "
                    + "FROM \"ProductionSessions\" WHERE \"SessionId\" = 'E2E-SS0064'"));
                Assert.Equal("2400|800", await SeedFixture.ScalarAsync<string>(
                    "SELECT trim_scale(\"ActualLaborCost\")::text || '|' || trim_scale(\"ActualOverheadCost\")::text "
                    + "FROM \"WorkOrders\" WHERE \"WorkOrderId\" = 'E2E-WO0064'"));   // 2700−300、900−100

                // ③ 已確認的不再出現在預設清單
                await GotoAsync(page, "/SessionReview?searched=true");
                Assert.Equal(0, await page.Locator("table tbody tr", new PageLocatorOptions { HasText = "E2E-DP0064" }).CountAsync());
                AssertNoJsErrors();
            }
            finally
            {
                await ResetFixtureAsync();
            }
        }

        // ── 共用 ─────────────────────────────────────────────────────────────

        private static Task AddOpenSessionAsync(string sessionId, string dispatchId, string woId, double startedHoursAgo = 1)
            => SeedFixture.ExecAsync(
                "INSERT INTO \"ProductionSessions\" (\"SessionId\",\"DispatchId\",\"WorkOrderId\",\"Status\",\"StartAt\",\"OperatorId\",\"PlantId\",\"CreatedAt\",\"UpdatedAt\") "
                + $"VALUES ('{sessionId}','{dispatchId}','{woId}',{SessionOpen},now() - interval '{startedHoursAgo} hour',{AdminId},'P1',now(),now())");

        private static Task<int> OpenSessionCountAsync(string dispatchId)
            => SeedFixture.ScalarAsync<int>(
                $"SELECT count(*)::int FROM \"ProductionSessions\" WHERE \"DispatchId\" = '{dispatchId}' AND \"Status\" = {SessionOpen}");

        private static Task<int> SessionStatusAsync(string sessionId)
            => SeedFixture.ScalarAsync<int>($"SELECT \"Status\" FROM \"ProductionSessions\" WHERE \"SessionId\" = '{sessionId}'");

        private static Task<string?> WorkCenterSettingsAsync(string wc)
            => SeedFixture.ScalarAsync<string>(
                "SELECT \"AllowMultiMachineTending\"::text || '|' || COALESCE(trim_scale(\"OverReportTolerancePct\")::text,'') "
                + $"FROM \"WorkCenters\" WHERE \"WorkCenterCode\" = '{wc}'");

        private static DateTime TaipeiNow()
            => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei"));

        private async Task<JsonElement> StartSessionAsync(IPage page, string dispatchId)
        {
            await GotoAsync(page, $"/Dispatch?searched=true&searchText={dispatchId}&pageSize=50");
            await OpenRowPanelAsync(page, dispatchId, "SessionForm", "#panelForm button[value='start']");
            var json = await ClickAndCaptureJsonAsync(page, "#panelForm button[value='start']", "/Dispatch/StartSession");
            await page.WaitForTimeoutAsync(800);   // 失敗走 alert、成功走 toast＋重新整理：讓它收斂再往下
            return json;
        }

        private async Task ReportAsync(IPage page, string dispatchId, string qtyOk)
        {
            await GotoAsync(page, $"/Dispatch?searched=true&searchText={dispatchId}&pageSize=50");
            await OpenRowPanelAsync(page, dispatchId, "ReportForm", "#panelForm");
            await page.FillAsync("#panelForm input[name='qtyOk']", qtyOk);
            var json = await ClickAndCaptureJsonAsync(page, "#panelForm button[value='report']", "/Dispatch/CreateReport");
            Assert.True(Success(json), $"報工 {qtyOk} 失敗：{json}{DescribeDialogs()}");
            await page.WaitForTimeoutAsync(800);
        }

        private async Task<JsonElement> SubmitReviewAsync(IPage page)
        {
            var json = await ClickAndCaptureJsonAsync(page, "#panelForm button[type='submit']", "/SessionReview/Review");
            await page.WaitForTimeoutAsync(800);
            return json;
        }

        private async Task EditWorkCenterAsync(IPage page, string wc, bool allowMulti, string tolerance)
        {
            await GotoAsync(page, $"/WorkCenter?searched=true&searchTerm={wc}");
            await page.Locator($"[data-url*='/WorkCenter/Edit?workCenterCode={wc}']").First.ClickAsync();
            await page.WaitForSelectorAsync("#crudPanelBody #wcAllowMultiMachine");
            if (allowMulti) await page.CheckAsync("#crudPanelBody #wcAllowMultiMachine");
            else await page.UncheckAsync("#crudPanelBody #wcAllowMultiMachine");
            await page.FillAsync("#crudPanelBody #wcOverReportTolerancePct", tolerance);

            var response = await page.RunAndWaitForResponseAsync(
                () => page.ClickAsync("#crudPanelBody button[type='submit']"),
                r => r.Request.Method == "POST" && r.Url.Contains("/WorkCenter/Edit", StringComparison.OrdinalIgnoreCase),
                new PageRunAndWaitForResponseOptions { Timeout = 15_000 });
            await page.WaitForTimeoutAsync(1200);
            await page.WaitForLoadStateAsync(LoadState.NetworkIdle);
            Assert.True(response.Status < 400, $"工作中心 {wc} 存檔失敗：HTTP {response.Status}{DescribeDialogs()}");
        }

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

        private static bool Success(JsonElement json)
            => json.TryGetProperty("success", out var s) && s.GetBoolean();

        private static string Message(JsonElement json)
            => json.TryGetProperty("message", out var m) ? m.GetString() ?? "" : "";

        private void AssertNoJsErrors()
            => Assert.True(JsErrors.Count == 0, $"出現 JS 錯誤：\n{string.Join("\n", JsErrors)}");
    }
}
