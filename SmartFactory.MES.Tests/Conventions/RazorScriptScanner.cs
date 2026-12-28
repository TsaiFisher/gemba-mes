using System.Text.RegularExpressions;

namespace SmartFactory.MES.Tests.Conventions
{
    /// <summary>
    /// 找出 .cshtml 的 script 區塊裡，寫在 JS 字串（單引號、雙引號、反引號）內的 Razor 運算式。給 R42 用。
    ///
    /// <para>為什麼不用正規式：<c>title="${@(Json.Serialize(x))}"</c> 安全（<c>${ }</c> 裡是程式碼），
    /// <c>title="@x"</c> 不安全，差別在「走到這裡時是不是在字串裡」，必須逐字走訪。</para>
    ///
    /// <para>走訪時分辨 JS 程式碼、三種字串、<c>${ }</c> 巢狀、註解與正規式；Razor 運算式連同括號與 C# 字串整段跳過。
    /// 走到區塊結尾還在字串裡，表示剖析跟不上那段寫法，會列入 <see cref="Result.LostAtLines"/>——
    /// 跟丟之後的內容等於沒檢查，不能當作沒有違規。</para>
    /// </summary>
    internal static class RazorScriptScanner
    {
        internal readonly record struct Hit(int Line, char Quote, string Expression);

        internal sealed class Result
        {
            public List<Hit> Hits { get; } = new();
            public List<int> LostAtLines { get; } = new();
            public int Scripts { get; set; }
        }

        private static readonly Regex RazorComment = new(@"@\*.*?\*@", RegexOptions.Compiled | RegexOptions.Singleline);
        private static readonly Regex ScriptOpen = new(@"<script\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SrcAttribute = new(@"\ssrc\s*=", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        // @foreach (…) { 主體 }：標頭跳過，主體照常走訪（主體裡的 @x 才是輸出）
        private static readonly HashSet<string> BlockKeywords = new(StringComparer.Ordinal)
            { "foreach", "for", "if", "while", "switch", "using", "lock", "try", "do", "section", "functions" };

        // 這些字後面的 / 是正規式，不是除號
        private static readonly HashSet<string> RegexAfterWord = new(StringComparer.Ordinal)
            { "return", "typeof", "case", "in", "of", "delete", "void", "throw", "new", "else", "do" };

        internal static Result Scan(string cshtml)
        {
            // 註解裡可能提到 <script> 或示範錯誤寫法；換成空白、保留換行，行號不變
            var s = RazorComment.Replace(cshtml, m => Regex.Replace(m.Value, @"[^\n]", " "));
            var result = new Result();
            foreach (System.Text.RegularExpressions.Match open in ScriptOpen.Matches(s))
            {
                var start = EndOfTag(s, open.Index + open.Length);
                if (SrcAttribute.IsMatch(s[open.Index..start])) continue;
                var end = s.IndexOf("</script", start, StringComparison.OrdinalIgnoreCase);
                ScanBlock(s, start, end < 0 ? s.Length : end, result);
                result.Scripts++;
            }
            return result;
        }

        private static void ScanBlock(string s, int start, int end, Result result)
        {
            const char Code = '\0';
            var state = Code;               // Code，或目前所在字串的引號字元
            var braces = 0;                 // 目前這一層 ${ } 裡還沒收的 {
            var outer = new Stack<int>();   // 進入 ${ 時，外層的 braces

            for (var i = start; i < end;)
            {
                var c = s[i];
                if (c == '@')
                {
                    var next = SkipRazor(s, i, out var expression);
                    if (expression != null && state != Code)
                        result.Hits.Add(new Hit(LineOf(s, i), state, expression));
                    i = next;
                    continue;
                }

                if (state == Code)
                {
                    if (c is '\'' or '"' or '`') { state = c; i++; continue; }
                    if (c == '/' && i + 1 < end)
                    {
                        if (s[i + 1] == '/') { i = Until(s, "\n", i, end); continue; }
                        if (s[i + 1] == '*') { i = Until(s, "*/", i + 2, end) + 2; continue; }
                        if (IsRegexStart(s, i, start)) { i = SkipRegex(s, i, end); continue; }
                    }
                    if (c == '{') braces++;
                    else if (c == '}')
                    {
                        if (braces == 0 && outer.Count > 0) { braces = outer.Pop(); state = '`'; }
                        else if (braces > 0) braces--;
                    }
                    i++;
                    continue;
                }

                // 字串內
                if (c == '\\') { i += 2; continue; }
                if (c == state) state = Code;
                else if (state == '`' && c == '$' && i + 1 < end && s[i + 1] == '{')
                {
                    outer.Push(braces);
                    braces = 0;
                    state = Code;
                    i++;
                }
                else if (c == '\n' && state != '`') { result.LostAtLines.Add(LineOf(s, i)); state = Code; }
                i++;
            }

            if (state != Code || outer.Count > 0) result.LostAtLines.Add(LineOf(s, end));
        }

        /// <summary>
        /// s[i] 是 @。回傳跳過整個 Razor 片段後的位置；是輸出值的運算式才把 <paramref name="expression"/> 設成運算式文字，
        /// 其餘（@@、@:、程式區塊、區塊關鍵字、不是 Razor 的 @）為 null。
        /// </summary>
        private static int SkipRazor(string s, int i, out string? expression)
        {
            expression = null;
            var next = i + 1 < s.Length ? s[i + 1] : '\0';
            if (next is '@' or ':') return i + 2;
            if (next == '{') return SkipBalanced(s, i + 1);
            if (next == '(')
            {
                var close = SkipBalanced(s, i + 1);
                expression = s[(i + 1)..close];
                return close;
            }
            if (!IsWord(next) || char.IsDigit(next) || (i > 0 && IsWord(s[i - 1]))) return i + 1;   // 例：a@b.com

            var e = EndOfWord(s, i + 1);
            var word = s[(i + 1)..e];
            if (BlockKeywords.Contains(word))
            {
                var j = SkipSpaces(s, e);
                if (j < s.Length && s[j] == '(') j = SkipSpaces(s, SkipBalanced(s, j));
                return j < s.Length && s[j] == '{' ? j + 1 : j;
            }
            if (word == "await") e = EndOfWord(s, SkipSpaces(s, e));

            // 隱式運算式：.成員、?.成員、(…)、[…] 一路接下去
            while (e < s.Length)
            {
                if (s[e] is '(' or '[') { e = SkipBalanced(s, e); continue; }
                var dot = s[e] == '?' ? e + 1 : e;
                if (dot + 1 < s.Length && s[dot] == '.' && IsWord(s[dot + 1])) { e = EndOfWord(s, dot + 1); continue; }
                break;
            }
            expression = s[(i + 1)..e];
            return e;
        }

        /// <summary>s[i] 是左括號；回傳配對右括號之後的位置，中間的 C# 字串整段略過。</summary>
        private static int SkipBalanced(string s, int i)
        {
            var depth = 0;
            while (i < s.Length)
            {
                var c = s[i];
                if (c is '"' or '\'') { i = SkipCSharpString(s, i); continue; }
                if (c is '(' or '[' or '{') depth++;
                else if (c is ')' or ']' or '}') depth--;
                i++;
                if (depth == 0) break;
            }
            return i;
        }

        private static int SkipCSharpString(string s, int i)
        {
            var quote = s[i];
            var verbatim = quote == '"' && i > 0 && (s[i - 1] == '@' || (s[i - 1] == '$' && i > 1 && s[i - 2] == '@'));
            for (i++; i < s.Length; i++)
            {
                if (!verbatim && s[i] == '\\') { i++; continue; }
                if (s[i] != quote) continue;
                if (verbatim && i + 1 < s.Length && s[i + 1] == quote) { i++; continue; }
                return i + 1;
            }
            return i;
        }

        /// <summary>開始標籤的結尾（&gt; 之後）。屬性裡可能有 Razor（nonce="@(… as string)"），不能直接找第一個 &gt;。</summary>
        private static int EndOfTag(string s, int i)
        {
            var quote = '\0';
            while (i < s.Length)
            {
                var c = s[i];
                if (c == '@') { i = SkipRazor(s, i, out _); continue; }
                i++;
                if (quote != '\0') { if (c == quote) quote = '\0'; }
                else if (c is '"' or '\'') quote = c;
                else if (c == '>') break;
            }
            return i;
        }

        /// <summary>斜線是正規式的開頭還是除號：看前一個非空白字元。</summary>
        private static bool IsRegexStart(string s, int slash, int start)
        {
            var i = slash - 1;
            if (i >= start && s[i] == '<') return false;   // </text> 之類的標籤
            while (i >= start && char.IsWhiteSpace(s[i])) i--;
            if (i < start) return true;
            if (IsWord(s[i]))
            {
                var last = i;
                while (i >= start && IsWord(s[i])) i--;
                return RegexAfterWord.Contains(s[(i + 1)..(last + 1)]);
            }
            return s[i] is not (')' or ']' or '"' or '\'' or '`');
        }

        private static int SkipRegex(string s, int i, int end)
        {
            var inClass = false;
            for (i++; i < end && s[i] != '\n'; i++)
            {
                if (s[i] == '\\') { i++; continue; }
                if (s[i] == '[') inClass = true;
                else if (s[i] == ']') inClass = false;
                else if (s[i] == '/' && !inClass) return i + 1;
            }
            return i;
        }

        private static int Until(string s, string token, int from, int end)
        {
            var i = s.IndexOf(token, from, end - from, StringComparison.Ordinal);
            return i < 0 ? end : i;
        }

        private static int SkipSpaces(string s, int i)
        {
            while (i < s.Length && char.IsWhiteSpace(s[i])) i++;
            return i;
        }

        private static int EndOfWord(string s, int i)
        {
            while (i < s.Length && IsWord(s[i])) i++;
            return i;
        }

        private static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

        private static int LineOf(string s, int index)
        {
            var line = 1;
            for (var i = 0; i < index && i < s.Length; i++) if (s[i] == '\n') line++;
            return line;
        }
    }
}
