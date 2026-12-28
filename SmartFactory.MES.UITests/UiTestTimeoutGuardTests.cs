using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace SmartFactory.MES.UITests
{
    /// <summary>
    /// 守門：本組件每一支**非同步**測試都要有單支逾時（見 <see cref="UiTestTimeout"/>）。
    /// 新測試寫成 xUnit 原生 <c>[Fact]</c>／<c>[Theory]</c>、或自訂的 FactAttribute 子類別忘了設 Timeout，
    /// 這支就紅——否則下次 driver 卡住又會整輪中斷。
    /// 同步測試反過來**不可**設 Timeout：xUnit 2 會直接判紅（「Tests marked with Timeout are only supported
    /// for async tests」）；同步測試呼叫不到 Playwright（API 全是非同步），本來就不會卡在 driver 上。
    /// 不需要受測 app，也不碰瀏覽器（本類別兩支都是同步，所以用原生 [Fact]）。
    /// </summary>
    public class UiTestTimeoutGuardTests
    {
        private static IEnumerable<(MethodInfo Method, FactAttribute Fact)> AllTests() =>
            typeof(UiTestTimeoutGuardTests).Assembly.GetTypes()
                .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                .Select(m => (Method: m, Fact: m.GetCustomAttribute<FactAttribute>(inherit: true)!))
                .Where(x => x.Fact != null);

        private static bool IsAsync(MethodInfo m) =>
            m.GetCustomAttribute<AsyncStateMachineAttribute>() != null
            || typeof(Task).IsAssignableFrom(m.ReturnType)
            || m.ReturnType == typeof(ValueTask);

        private static string Name((MethodInfo Method, FactAttribute Fact) x) =>
            $"{x.Method.DeclaringType!.FullName}.{x.Method.Name}（{x.Fact.GetType().Name}）";

        [Fact]
        public void 非同步測試都有單支逾時_同步測試都沒有()
        {
            var tests = AllTests().ToList();
            var asyncMissing = tests.Where(x => IsAsync(x.Method) && x.Fact.Timeout <= 0).Select(Name).OrderBy(s => s).ToList();
            var syncWithTimeout = tests.Where(x => !IsAsync(x.Method) && x.Fact.Timeout > 0).Select(Name).OrderBy(s => s).ToList();

            Assert.True(asyncMissing.Count == 0,
                "下列非同步測試沒有單支逾時，請改用 [UiFact]／[UiTheory]（自訂 FactAttribute 子類別在建構子設 Timeout = UiTestTimeout.TimeoutMs）：\n"
                + string.Join("\n", asyncMissing));
            Assert.True(syncWithTimeout.Count == 0,
                "下列同步測試設了 Timeout，xUnit 2 會直接判紅，請改用原生 [Fact]／[Theory]：\n"
                + string.Join("\n", syncWithTimeout));
        }

        [Fact]
        public void 守門本身看得到測試()
        {
            // 反射條件寫錯時上一支會「零筆＝綠」，這裡確認它真的掃到了東西。
            // 用 LoginTests 當錨點（Core 與部署專案都有；本檔是 Core 檔，不寫死測試數量）。
            var tests = AllTests().ToList();
            Assert.Contains(tests, x => x.Method.DeclaringType == typeof(LoginTests) && IsAsync(x.Method) && x.Fact.Timeout > 0);
            Assert.Contains(tests, x => x.Method.DeclaringType == typeof(UiTestTimeoutGuardTests) && !IsAsync(x.Method));
        }
    }
}
