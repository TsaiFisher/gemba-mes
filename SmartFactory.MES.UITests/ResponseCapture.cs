using Microsoft.Playwright;

namespace SmartFactory.MES.UITests
{
    /// <summary>
    /// 讀「成功後頁面會自己 reload」的那個請求的回應本文。
    ///
    /// <para><b>為什麼不用 <c>WaitForResponseAsync</c> ＋ <c>TextAsync()</c></b>：本文存在瀏覽器裡，
    /// 頁面一 reload 就被丟掉；而動作成功後頁面多半 800ms 就 reload（crud-panel.js 的 refreshList，
    /// 見 <see cref="PageNav"/>）。回應事件交回 .NET 端本身就可能晚到——2026-12-11 nightly
    /// 按存檔後約 850ms 測試才拿到回應事件，緊接著讀本文已得
    /// 「Protocol error (Network.getResponseBody): No resource with given identifier found」
    /// （JournalEntryActionSmokeTests）。「回應一到就讀」只是把窗口縮到 800ms，沒有消除競態。</para>
    ///
    /// <para><b>做法</b>：路由攔截，由 Playwright 代送請求（<c>route.FetchAsync</c>）、先把本文讀進記憶體，
    /// 再原封不動交給頁面（<c>FulfillAsync</c>）。本文不再依賴瀏覽器保留，頁面何時 reload 都讀得到；
    /// 頁面收到的狀態碼、標頭、本文與直送相同，存檔後的畫面行為不變。</para>
    ///
    /// <para><b>前提</b>：<c>route.FetchAsync</c> 走 Context 的 APIRequest——<c>http://127.0.0.1</c> 下不送
    /// Secure cookie（驗證 cookie SecurePolicy=Always），會被導去登入頁；BaseUrl 要用 <c>localhost</c>（CI 即是）。</para>
    ///
    /// <para>用法：在觸發請求的動作<b>之前</b> <see cref="ArmAsync"/>，動作之後
    /// <see cref="WaitAsync"/>；只取第一個符合的請求，之後的一律放行。用完 <c>DisposeAsync</c> 解除攔截。</para>
    /// </summary>
    internal sealed class ResponseCapture : IAsyncDisposable
    {
        private readonly IPage _page;
        private readonly string _urlGlob;
        private readonly string _method;
        private readonly TaskCompletionSource<CapturedResponse> _captured =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Func<IRoute, Task> _handler;   // Route／Unroute 須是同一個委派實例
        private int _claimed;

        private ResponseCapture(IPage page, string urlGlob, string method)
        {
            _page = page;
            _urlGlob = urlGlob;
            _method = method;
            _handler = HandleAsync;
        }

        /// <param name="urlGlob">Playwright glob，須完整比對到路徑結尾（如 <c>**/JournalEntry/Create</c>）。</param>
        public static async Task<ResponseCapture> ArmAsync(IPage page, string urlGlob, string method = "POST")
        {
            var capture = new ResponseCapture(page, urlGlob, method);
            await page.RouteAsync(urlGlob, capture._handler);
            return capture;
        }

        /// <summary>等到第一個符合的請求完成；逾時拋 <see cref="TimeoutException"/>（多半是請求根本沒送出）。</summary>
        public Task<CapturedResponse> WaitAsync(TimeSpan timeout) => _captured.Task.WaitAsync(timeout);

        private async Task HandleAsync(IRoute route)
        {
            if (!string.Equals(route.Request.Method, _method, StringComparison.OrdinalIgnoreCase)
                || Interlocked.Exchange(ref _claimed, 1) == 1)
            {
                await route.FallbackAsync();
                return;
            }

            try
            {
                var response = await route.FetchAsync();
                var captured = new CapturedResponse(response.Status, await response.TextAsync());
                await route.FulfillAsync(new RouteFulfillOptions { Response = response });
                // 頁面拿到回應之後才放行呼叫端：呼叫端接著就會 DisposeAsync（解除攔截），不能與交付交錯。
                _captured.TrySetResult(captured);
            }
            catch (Exception ex)
            {
                // 代送失敗＝頁面那邊也該看到失敗，而不是永遠等不到回應；測試端拿到的是原始例外。
                _captured.TrySetException(ex);
                try { await route.AbortAsync(); } catch (PlaywrightException) { /* 已交付或頁面已關 */ }
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (!_page.IsClosed) await _page.UnrouteAsync(_urlGlob, _handler);
        }
    }

    internal sealed record CapturedResponse(int Status, string Body);
}
