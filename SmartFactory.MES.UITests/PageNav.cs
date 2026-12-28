using Microsoft.Playwright;

namespace SmartFactory.MES.UITests
{
    /// <summary>
    /// 撞上頁面自己 reload 的導覽。動作成功後頁面多半會 <c>setTimeout(() =&gt; location.reload(), 800)</c>
    /// （crud-panel.js 面板存檔、deleteItem／postAction、月結頁每顆動作鈕）；測試以回應或資料庫輪詢
    /// 判定完成後立刻 <c>GotoAsync</c>，兩者時間一撞，頁面的 reload 會把測試的導覽中斷成
    /// <c>net::ERR_ABORTED</c>（2026-12-04 PeriodCloseUiTests、2026-12-08 ReworkFlowTests），
    /// 或是 Playwright 自己的 <c>Navigation to "…" is interrupted by another navigation to "…"</c>
    /// （2026-12-09 ReworkFlowTests：reload 在測試的導覽還沒送出請求前就搶先開始）。
    /// 被中斷就再導一次：新文件載入後舊頁的計時器隨之消失，不會再撞第二次。
    /// </summary>
    internal static class PageNav
    {
        public static async Task GotoAsync(IPage page, string url)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await page.GotoAsync(url, new PageGotoOptions { WaitUntil = WaitUntilState.NetworkIdle });
                    return;
                }
                catch (PlaywrightException ex) when (attempt < 3 && IsInterruptedByPageReload(ex))
                {
                    // 讓頁面自己的 reload 跑完再導，避免第二次又撞上同一個 reload。
                    await page.WaitForLoadStateAsync(LoadState.Load);
                }
            }
        }

        internal static bool IsInterruptedByPageReload(PlaywrightException ex) =>
            ex.Message.Contains("ERR_ABORTED") || ex.Message.Contains("is interrupted by another navigation");
    }
}
