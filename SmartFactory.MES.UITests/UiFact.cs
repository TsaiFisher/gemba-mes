using Xunit;

namespace SmartFactory.MES.UITests
{
    /// <summary>
    /// UI 測試的單支逾時。本專案所有非同步測試一律用 <see cref="UiFactAttribute"/>／<see cref="UiTheoryAttribute"/>，
    /// 不用 xUnit 原生的 <c>[Fact]</c>／<c>[Theory]</c>（<c>UiTestTimeoutGuardTests</c> 會擋）。
    /// 例外：同步測試（回傳 void）必須用原生 <c>[Fact]</c>——xUnit 2 的 Timeout 只支援非同步測試，同步的設了會直接判紅。
    ///
    /// <para><b>為什麼需要</b>：Playwright .NET 的逾時是由背後的 driver（node 進程）計時，
    /// 不是用戶端自己計時。driver 卡住或死掉時，用戶端的 await 永遠不會回來——
    /// 每個呼叫都設了 20～30 秒逾時也沒用。2026-12-01 nightly 因此空轉到 GitHub 6 小時上限；
    /// 2026-12-08 卡在 W14 十分鐘後被 blame-hang 終止，後面 80 多支全部沒跑到。
    /// 兩次卡在不同測試，hang dump 顯示沒有任何執行緒在跑測試碼（純 await 不回來）。</para>
    ///
    /// <para><b>效果</b>：超過 <see cref="TimeoutMs"/> 的測試由 xUnit 判紅（TestTimeoutException）並放棄，
    /// 輪到下一支。共用的 <see cref="UiTestFixture"/> 看到逾時後會整組重建 Playwright／瀏覽器／登入
    /// （見 <see cref="UiTestFixture.RecoverIfTimedOutAsync"/>），避免後面每一支都卡在同一個死掉的 driver 上。</para>
    ///
    /// <para><b>數值</b>：12/7 整輪最慢的單支 42 秒；5 分鐘約 7 倍餘裕，又遠低於 blame-hang 的 10 分鐘，
    /// 確保逾時先觸發、整輪不會被中斷。</para>
    /// </summary>
    public static class UiTestTimeout
    {
        public const int TimeoutMs = 5 * 60 * 1000;
    }

    /// <inheritdoc cref="UiTestTimeout"/>
    public sealed class UiFactAttribute : FactAttribute
    {
        public UiFactAttribute() => Timeout = UiTestTimeout.TimeoutMs;
    }

    /// <inheritdoc cref="UiTestTimeout"/>
    public sealed class UiTheoryAttribute : TheoryAttribute
    {
        public UiTheoryAttribute() => Timeout = UiTestTimeout.TimeoutMs;
    }
}
