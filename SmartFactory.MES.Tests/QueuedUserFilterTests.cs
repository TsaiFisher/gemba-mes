using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFactory.MES.Filters;
using Xunit;

namespace SmartFactory.MES.Tests
{
    /// <summary>
    /// 離線佇列補送的排入者複核（2026-11-20）。共用手機上 A 斷線排了報工、B 登入後補送，
    /// 原本會以 B 的 Cookie 寫入、伺服端分不出來；前端 flush 已擋，這是伺服端第二道。
    /// </summary>
    public class QueuedUserFilterTests
    {
        private const string Alice = "8d2f6a10-0000-4000-8000-00000000000a";
        private const string Bob   = "8d2f6a10-0000-4000-8000-00000000000b";

        private readonly QueuedUserFilter _filter =
            new(new KeyLocalizer(), NullLogger<QueuedUserFilter>.Instance);

        [Fact]
        public void 排入者與目前登入者不同_回409且不寫入()
        {
            var ctx = Build("POST", signedIn: Bob, enqueuedBy: Alice);

            _filter.OnActionExecuting(ctx);

            var json = Assert.IsType<JsonResult>(ctx.Result);
            Assert.Equal(StatusCodes.Status409Conflict, json.StatusCode);
            Assert.Equal(QueuedUserFilter.MismatchCode, Prop(json.Value!, "code"));
            Assert.Equal(false, Prop(json.Value!, "success"));
            // 手機 API 的前端讀 error.code
            Assert.Equal(QueuedUserFilter.MismatchCode, Prop(Prop(json.Value!, "error")!, "code"));
            // 訊息不回顯任何使用者 Id
            var message = (string)Prop(json.Value!, "message")!;
            Assert.DoesNotContain(Alice, message);
            Assert.DoesNotContain(Bob, message);
        }

        [Fact]
        public void 排入者就是目前登入者_放行()
        {
            // 反面對照：少了這一支，「永遠擋下」的實作也會讓上一支變綠——症狀是離線補送全部失敗
            var ctx = Build("POST", signedIn: Alice, enqueuedBy: Alice);

            _filter.OnActionExecuting(ctx);

            Assert.Null(ctx.Result);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        public void 沒帶排入者標頭的一般請求_不比對(string? header)
        {
            // 只有離線佇列會送這個標頭；即時送出由 Cookie 決定身分即可
            var ctx = Build("POST", signedIn: Bob, enqueuedBy: header);

            _filter.OnActionExecuting(ctx);

            Assert.Null(ctx.Result);
        }

        [Fact]
        public void 未登入不搶著回409_交給認證回401()
        {
            // 佇列對 401 是「停下等重新登入」；回 409 會讓它把這筆標成錯誤
            var ctx = Build("POST", signedIn: null, enqueuedBy: Alice);

            _filter.OnActionExecuting(ctx);

            Assert.Null(ctx.Result);
        }

        [Fact]
        public void 讀取請求不比對()
        {
            var ctx = Build("GET", signedIn: Bob, enqueuedBy: Alice);

            _filter.OnActionExecuting(ctx);

            Assert.Null(ctx.Result);
        }

        [Theory]
        [InlineData("<script>")]
        [InlineData("8d2f6a10 or 1=1")]
        public void 標頭格式不合_視為不符(string header)
        {
            var ctx = Build("POST", signedIn: Bob, enqueuedBy: header);

            _filter.OnActionExecuting(ctx);

            Assert.IsType<JsonResult>(ctx.Result);
        }

        [Fact]
        public void 大小寫不同也算不同人()
        {
            // Identity 的 Id 是固定格式字串，比對用 Ordinal——不替「看起來差不多」的值放行
            var ctx = Build("POST", signedIn: Alice, enqueuedBy: Alice.ToUpperInvariant());

            _filter.OnActionExecuting(ctx);

            Assert.IsType<JsonResult>(ctx.Result);
        }

        private static ActionExecutingContext Build(string method, string? signedIn, string? enqueuedBy)
        {
            var http = new DefaultHttpContext();
            http.Request.Method = method;
            if (enqueuedBy != null) http.Request.Headers[QueuedUserFilter.HeaderName] = enqueuedBy;
            if (signedIn != null)
                http.User = new ClaimsPrincipal(new ClaimsIdentity(
                    new[] { new Claim(ClaimTypes.NameIdentifier, signedIn) }, "Test"));

            var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
            return new ActionExecutingContext(action, new List<IFilterMetadata>(),
                new Dictionary<string, object?>(), controller: new object());
        }

        private static object? Prop(object o, string name) => o.GetType().GetProperty(name)!.GetValue(o);

        private sealed class KeyLocalizer : IStringLocalizer<ProjectZSharedResource>
        {
            public LocalizedString this[string name] => new(name, name, false);
            public LocalizedString this[string name, params object[] arguments] => new(name, name, false);
            public IEnumerable<LocalizedString> GetAllStrings(bool includeParentCultures) => Array.Empty<LocalizedString>();
        }
    }
}
