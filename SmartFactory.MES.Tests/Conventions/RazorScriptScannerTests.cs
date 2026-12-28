using Xunit;

namespace SmartFactory.MES.Tests.Conventions
{
    /// <summary>
    /// <see cref="RazorScriptScanner"/> 的正反例。R42 全靠它判斷「Razor 值是不是在 JS 字串裡」，
    /// 判錯一種寫法，那種寫法就等於沒有守門。
    /// </summary>
    public class RazorScriptScannerTests
    {
        private static RazorScriptScanner.Result Scan(string script) =>
            RazorScriptScanner.Scan($"<div title=\"@Model.Outside\"></div>\n<script nonce=\"@(Context.Items[Key] as string)\">\n{script}\n</script>");

        [Theory]
        // 白箱 F1：反引號字串裡以 @foreach 組選項
        [InlineData("var o = `<option></option>@foreach(var p in products){\n@:<option value=\"@p.Code\">@p.Name</option>\n}`;", "p.Code|p.Name")]
        // 查證時另外找到的：單引號字串，反斜線會吃掉收尾引號
        [InlineData("var a = [{ code: '@c.CompanyCode', name: '@((string?)c.Name ?? \"\")' }];", "c.CompanyCode|((string?)c.Name ?? \"\")")]
        [InlineData("var w = \"@Model.WorkCenterId\";", "Model.WorkCenterId")]
        [InlineData("var h = `<input step=\"@moneyStep\" />`;", "moneyStep")]
        [InlineData("var h = `${a ? '@x.Name' : ''}`;", "x.Name")]
        [InlineData("var h = '@Localizer[\"K\", Model.Name]';", "Localizer[\"K\", Model.Name]")]
        // 前面有註解、正規式或 ${ } 巢狀時不能跟丟
        [InlineData("// it's fine\nvar a = '@x';", "x")]
        [InlineData("/* don't */ var a = '@x';", "x")]
        [InlineData("s = s.replace(/['\"`]/g, ''); var a = '@x';", "x")]
        [InlineData("function f(s) { return /'/.test(s); } var a = '@x';", "x")]
        [InlineData("var r = a / b; var c = '@x' / 2;", "x")]
        [InlineData("var h = `${rows.map(r => `<td>${ { a: 1 }.a }</td>`).join('')}@x`;", "x")]
        [InlineData("var s = 'it\\'s @x';", "x")]
        [InlineData("var a = 1; @if (cond) { <text>var b = '@x';</text> }", "x")]
        public void 字串裡的Razor值都找得到(string script, string expected)
        {
            var result = Scan(script);
            Assert.Equal(expected.Split('|'), result.Hits.Select(h => h.Expression));
            Assert.Empty(result.LostAtLines);
        }

        [Theory]
        [InlineData("var a = @Json.Serialize(products.Select(p => new { value = p.Code, text = $\"{p.Code} — {p.Name}\" }));")]
        [InlineData("var h = `<td title=\"${@(Json.Serialize(SL[\"Hint\"].Value))}\">`;")]
        [InlineData("var h = `<td>${@Json.Serialize(isNew) ? '' : '<b>0</b>'}</td>`;")]
        [InlineData("var n = @(Model?.Lines.Count ?? 0);")]
        [InlineData("var mail = 'a@@b.com'; var other = 'someone@example';")]
        [InlineData("@* 錯誤示範：var a = '@x'; *@ var b = 1;")]
        [InlineData("var a = 1;\n@{ var q = 'c'; var t = \"text\"; }\nvar b = 2;")]
        public void 不在字串裡的不算(string script)
        {
            var result = Scan(script);
            Assert.Empty(result.Hits);
            Assert.Empty(result.LostAtLines);
        }

        [Fact]
        public void 外部腳本不看_行號以整份檔案計()
        {
            var result = RazorScriptScanner.Scan("<script src=\"@Url\"></script>\n<p>@x</p>\n<script>\nvar a = '@y';\n</script>");
            Assert.Equal(1, result.Scripts);
            var hit = Assert.Single(result.Hits);
            Assert.Equal((4, '\'', "y"), (hit.Line, hit.Quote, hit.Expression));
        }

        [Theory]
        [InlineData("var a = 'abc\nvar b = 1;")]
        [InlineData("var a = `abc ${b;")]
        [InlineData("var a = `abc")]
        public void 跟丟時要回報_不可當作沒有違規(string script)
            => Assert.NotEmpty(Scan(script).LostAtLines);
    }
}
