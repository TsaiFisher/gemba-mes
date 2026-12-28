using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace SmartFactory.MES.Modules.QA.Services;

/// <summary>
/// 把**不可信文字**編碼後才送進模型（規格 <c>prompt-injection-defense-c4.md</c> D3）。
///
/// <para><b>它是第二道防線，不是主防線。</b>小模型擋不住提示注入，「以下是資料」只能降低機率；
/// 主防線在結構（看過資料的那一次推論沒有工具、寫入參數不從模型的自由文字來，見 D2）。
/// 這裡做的是讓資料<b>無法改變 prompt 的結構</b>——提早關閉資料區塊、偽造結構行、偽造欄位——
/// 以及把肉眼看不見的字元拿掉，讓「畫面上看起來正常的品名」與「模型實際讀到的」是同一串字。</para>
///
/// <para><b>刻意不做的事</b>：搜尋「忽略以上指令」這類字串並刪除（D3 末段）。攻擊句可以無限改寫，
/// 黑名單只會給人安全的錯覺，還會誤刪正常內容。</para>
///
/// <para>所有送進模型的不可信文字都要經過這裡；不要在呼叫端各自再寫一份（§2.3：中和只在一處，必然漂移）。</para>
/// </summary>
public static class PromptDataEncoder
{
    /// <summary>
    /// 每格長度上限的預設值（字數，以 Unicode 字元計，不以 UTF-16 單位計）。
    ///
    /// <para><b>2026-12-24 依欄位宣告長度訂</b>：業務文字欄位宣告長度的分布是
    /// 500（備註、說明類 90 欄）、200（品名、地址、原因類 29 欄）、100（名稱類 30 欄）；
    /// 超過 500 的只有 3 個 1000 字的說明欄與 21 個不限長度欄。開發庫的實際資料最長 90 字（測試資料，不具代表性）。
    /// 取 500＝<b>任何一個標準備註欄存得下的內容都不會被截斷</b>；截得到的只有不限長度或 1000 字欄位裡的長篇文字——
    /// 長篇指令要放得進一格，本身就是異常（D3）。</para>
    /// </summary>
    public const int DefaultCellMaxChars = 500;

    /// <summary>系統參數可接受的範圍；範圍外一律視為未設定（＝預設），不讓參數把上限關掉。</summary>
    public const int MinCellMaxChars = 50;
    public const int MaxCellMaxChars = 5000;

    /// <summary>截斷標記。模型看得到「這格被截過」，不會把半句話當成完整內容敘述。</summary>
    public const string TruncatedMarker = "…（截斷）";

    private static readonly Regex TripleQuotes = new("\"{3,}", RegexOptions.Compiled);

    /// <summary>
    /// 表格的一格（報表摘要、日後 B1 的候選資料）：<b>一定是一行</b>。
    /// <list type="bullet">
    ///   <item>移除看不見的字元（<see cref="IsInvisible"/>）。</item>
    ///   <item>換行、tab 與所有分行字元改成空白——不能偽造「使用者的問題：」這類結構行。</item>
    ///   <item>連續三個以上的半形引號改全形——不能提早關閉 <c>"""</c> 資料區塊。</item>
    ///   <item>半形 <c>|</c> 改全形 <c>｜</c>——欄位以 <c>" | "</c> 分隔，格內的 <c>|</c> 能偽造欄位，
    ///     讓「備註」那一格的文字被模型讀成「狀態」欄的值。</item>
    ///   <item>超過 <paramref name="maxChars"/> 截斷並加 <see cref="TruncatedMarker"/>。</item>
    /// </list>
    /// </summary>
    public static string EncodeCell(string? text, int maxChars = DefaultCellMaxChars)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new StringBuilder(text.Length);
        var runes = 0;
        var truncated = false;
        var afterCr = false;
        foreach (var r in text.EnumerateRunes())
        {
            // \r\n 是一個換行，只換成一個空白
            var skip = afterCr && r.Value == '\n';
            afterCr = r.Value == '\r';
            if (skip) continue;

            Rune output;
            if (IsLineBreak(r) || r.Value == '\t') output = new Rune(' ');
            else if (IsInvisible(r)) continue;
            else if (r.Value == '|') output = new Rune('\uFF5C');
            else output = r;

            // >= 而不是 ==：計數若因任何改動跳過上限值，== 永遠不成立，上限整個失效（2026-12-24 突變驗證）
            if (runes >= maxChars) { truncated = true; break; }
            sb.Append(output.ToString());
            runes++;
        }

        var s = NeutralizeQuotes(sb.ToString());
        return truncated ? s + TruncatedMarker : s;
    }

    /// <summary>
    /// 多行的一段（手冊 Q&amp;A 的參考資料）：保留換行，其餘同 <see cref="EncodeCell"/> 的字元規則，<b>不截斷</b>。
    /// <para>不截斷是因為手冊段落已有整塊取捨的字數預算（<c>QaPromptBuilder.SelectWithinBudget</c>）：
    /// 半塊內容會讓模型引用到被切掉結論的規則，那比少一塊更糟。
    /// 換行保留是因為段落本來就是多行；它整段放在 <c>"""</c> 區塊內，偽造的結構行仍在區塊裡。
    /// <c>|</c> 不動——段落不是表格，手冊內文裡的 <c>|</c> 是正常內容。</para>
    /// </summary>
    public static string EncodeBlock(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;

        var sb = new StringBuilder(text.Length);
        var afterCr = false;
        foreach (var r in text.EnumerateRunes())
        {
            // \r\n 是一個換行；單獨的 \r 也是換行（舊 Mac），不能吃掉——兩段文字會黏成一句
            var skip = afterCr && r.Value == '\n';
            afterCr = r.Value == '\r';
            if (skip) continue;
            if (IsLineBreak(r)) { sb.Append('\n'); continue; }   // \r／U+2028／U+2029／NEL 等統一成 \n
            if (r.Value == '\t') { sb.Append('\t'); continue; }
            if (IsInvisible(r)) continue;
            sb.Append(r.ToString());
        }
        return NeutralizeQuotes(sb.ToString());
    }

    /// <summary>
    /// 系統參數 <c>ai_prompt_cell_max_chars</c> 的正規化：範圍內的整數回傳數值，其餘（空白、非數字、範圍外）回 null＝預設。
    /// 系統參數頁存檔與讀取端共用這一份。
    /// </summary>
    public static int? ParseCellMaxChars(string? raw) =>
        int.TryParse(raw?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v)
        && v >= MinCellMaxChars && v <= MaxCellMaxChars
            ? v
            : null;

    /// <summary>
    /// 看不見、或會改變顯示順序的字元——可以把指令藏在畫面上看起來正常的文字裡。
    /// <list type="bullet">
    ///   <item>控制字元（C0、DEL、C1）。換行與 tab 由呼叫端先處理，不會走到這裡被吃掉。</item>
    ///   <item>格式字元（Unicode 類別 Cf）：零寬空白／連接字、BOM、軟連字號、雙向文字控制（LRE…RLO、LRI…PDI、LRM／RLM）、
    ///     Unicode 標籤字元（U+E0000–U+E007F）都在這一類。用類別而不是逐一列舉，新版 Unicode 加的格式字元一併涵蓋。</item>
    ///   <item>變體選擇符（U+FE00–U+FE0F、U+E0100–U+E01EF）：可以逐位元組夾帶任意資料。
    ///     拿掉只影響字形變體（例如日文人名的異體字），基底字不變，對模型的語意沒有差別。</item>
    ///   <item>韓文填充字元（U+115F、U+1160、U+3164、U+FFA0）：類別是一般字母但畫面上是空白。</item>
    /// </list>
    /// </summary>
    internal static bool IsInvisible(Rune r)
    {
        var v = r.Value;
        if (v is >= 0xFE00 and <= 0xFE0F or >= 0xE0100 and <= 0xE01EF) return true;
        if (v is 0x115F or 0x1160 or 0x3164 or 0xFFA0) return true;
        var cat = Rune.GetUnicodeCategory(r);
        return cat is UnicodeCategory.Control or UnicodeCategory.Format;
    }

    /// <summary>會讓文字換行的字元：\n、\r、VT、FF、NEL、U+2028（行分隔）、U+2029（段分隔）。</summary>
    internal static bool IsLineBreak(Rune r) =>
        r.Value is '\n' or '\r' or '\u000B' or '\u000C' or 0x85 or 0x2028 or 0x2029;

    private static string NeutralizeQuotes(string s) =>
        s.Contains("\"\"\"", StringComparison.Ordinal)
            ? TripleQuotes.Replace(s, m => new string('\u201D', m.Length))
            : s;
}
