using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using SmartFactory.MES.Modules._Shared;

namespace SmartFactory.MES.Modules.QA.Services;

/// <summary>模型名稱與允許清單比對的結果（C7 D4）。</summary>
public enum ModelAllowlistVerdict
{
    /// <summary>允許列，且來自 Ollama 官方倉庫。</summary>
    Allowed,
    /// <summary>不在清單上（含允許系列的衍生版、非官方命名空間）。</summary>
    Unlisted,
    /// <summary>禁止列（中國大陸來源，定案 #24）。</summary>
    Forbidden,
}

/// <summary>
/// 清單的一列。<see cref="Family"/> 已轉小寫。
/// 用 <c>readonly record struct</c>：R5b 會把 Modules 命名空間下 class 的 bool 屬性當成表單必填欄位。
/// </summary>
public readonly record struct ModelAllowlistEntry(string Family, bool Forbidden, string Purpose);

/// <summary>
/// 模型允許清單（C7 D4）。<b>單一來源是 <c>deploy/model-allowlist.md</c></b>：
/// 以 EmbeddedResource 編進主組件，安裝腳本 <c>scripts/setup-qa-assistant.sh</c> 讀同一份檔案。
///
/// <para>⚠️ <b>比對演算法有兩份實作</b>：這裡與安裝腳本內嵌的 Python。兩邊以相同的案例各自測試
/// （<c>ModelAllowlistTests</c>、<c>scripts/model-allowlist-selftest.py</c>），改一邊要改另一邊。
/// 規則寫在清單檔〈比對方式〉，這裡只是照做。</para>
///
/// <para><b>只回答「在不在清單上」，不擋任何事</b>（§9 #1 裁決）：應用程式只在健康檢查顯示警告，
/// 不擋啟動、AI 功能照常運作。擋的位置在安裝腳本。</para>
/// </summary>
public static class ModelAllowlist
{
    /// <summary>嵌入資源名稱（csproj 的 LogicalName）。</summary>
    public const string ResourceName = "SmartFactory.MES.deploy.model-allowlist.md";

    public const string BeginMarker = "<!-- model-allowlist:begin -->";
    public const string EndMarker = "<!-- model-allowlist:end -->";

    private static readonly Lazy<IReadOnlyList<ModelAllowlistEntry>> Embedded = new(LoadEmbedded);

    /// <summary>編進組件的清單。找不到資源或解析不出任何列時擲例外——那是建置錯誤，不是執行期狀況。</summary>
    public static IReadOnlyList<ModelAllowlistEntry> Entries => Embedded.Value;

    private static IReadOnlyList<ModelAllowlistEntry> LoadEmbedded()
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException(
                $"Embedded resource {ResourceName} not found; check EmbeddedResource in SmartFactory.MES.csproj.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd());
    }

    /// <summary>
    /// 解析清單檔標記之間的 Markdown 表格：第 1 欄系列（反引號包住）、第 2 欄狀態（允許／禁止）、第 3 欄用途。
    /// 狀態不是這兩個值、系列空白、沒有任何列，一律擲例外——清單寫錯要在測試就紅，不能默默少一列。
    /// </summary>
    public static IReadOnlyList<ModelAllowlistEntry> Parse(string markdown)
    {
        var begin = markdown.IndexOf(BeginMarker, StringComparison.Ordinal);
        var end = markdown.IndexOf(EndMarker, StringComparison.Ordinal);
        if (begin < 0 || end < begin)
            throw new FormatException("model-allowlist markers not found.");

        var list = new List<ModelAllowlistEntry>();
        var body = markdown[(begin + BeginMarker.Length)..end];
        var header = true;
        foreach (var raw in body.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith('|')) continue;
            var cells = line.Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            if (header) { header = false; continue; }                    // 表頭
            if (cells.All(c => c.Length == 0 || c.All(ch => ch is '-' or ':'))) continue;  // 分隔列
            if (cells.Length < 3)
                throw new FormatException($"model-allowlist row has fewer than 3 cells: {line}");

            var family = cells[0].Trim('`').Trim().ToLowerInvariant();
            if (family.Length == 0 || !Regex.IsMatch(family, "^[a-z0-9][a-z0-9._-]*$"))
                throw new FormatException($"model-allowlist family is invalid: {line}");

            var forbidden = cells[1] switch
            {
                "允許" => false,
                "禁止" => true,
                _ => throw new FormatException($"model-allowlist status cell is not a recognized value: {line}"),
            };
            list.Add(new ModelAllowlistEntry(family, forbidden, cells[2]));
        }

        if (list.Count == 0) throw new FormatException("model-allowlist has no rows.");
        var dup = list.GroupBy(e => e.Family).FirstOrDefault(g => g.Count() > 1);
        if (dup is not null) throw new FormatException($"model-allowlist family listed twice: {dup.Key}");
        return list;
    }

    /// <summary>以編進組件的清單比對。</summary>
    public static ModelAllowlistVerdict Evaluate(string model) => Evaluate(model, Entries);

    /// <summary>
    /// 比對規則（清單檔〈比對方式〉）：
    /// 轉小寫、只去掉最後一段的 tag；禁止列以「切段後任一段以系列開頭、接著是結尾或數字」比對、優先；
    /// 允許列要求去掉 tag 後的名稱與系列完全相同，且沒有命名空間或命名空間是官方 <c>library</c>。
    /// </summary>
    public static ModelAllowlistVerdict Evaluate(string model, IReadOnlyList<ModelAllowlistEntry> entries)
    {
        var (ns, name) = Split(model);
        if (name.Length == 0) return ModelAllowlistVerdict.Unlisted;

        var tokens = Regex.Split(ns.Length == 0 ? name : ns + "/" + name, "[-_./]")
            .Where(t => t.Length > 0).ToArray();
        foreach (var e in entries.Where(e => e.Forbidden))
            if (tokens.Any(t => TokenHitsFamily(t, e.Family)) || name == e.Family || ns.Split('/').Contains(e.Family))
                return ModelAllowlistVerdict.Forbidden;

        var official = ns.Length == 0 || ns == "library" || ns == "registry.ollama.ai/library";
        if (official && entries.Any(e => !e.Forbidden && e.Family == name))
            return ModelAllowlistVerdict.Allowed;

        return ModelAllowlistVerdict.Unlisted;
    }

    /// <summary>某一段以系列開頭，且緊接的是結尾或數字（<c>qwen2</c> 命中 <c>qwen</c>；<c>yield</c> 不命中 <c>yi</c>）。</summary>
    private static bool TokenHitsFamily(string token, string family)
    {
        // 系列本身含分隔符（例如 01-ai、zai-org）時切段後不會整段出現，交給上面的命名空間整段比對。
        if (family.IndexOfAny(['-', '_', '.', '/']) >= 0) return false;
        if (!token.StartsWith(family, StringComparison.Ordinal)) return false;
        return token.Length == family.Length || char.IsAsciiDigit(token[family.Length]);
    }

    /// <summary>拆成（命名空間, 名稱）並去掉 tag。tag 只認最後一段的冒號——前面可能是 <c>host:port</c>。</summary>
    internal static (string Namespace, string Name) Split(string model)
    {
        var s = (model ?? string.Empty).Trim().ToLowerInvariant();
        var slash = s.LastIndexOf('/');
        var ns = slash < 0 ? string.Empty : s[..slash];
        var name = slash < 0 ? s : s[(slash + 1)..];
        var colon = name.IndexOf(':');
        if (colon >= 0) name = name[..colon];
        return (ns, name);
    }
}

/// <summary>
/// 健康檢查「目前設定的模型是否在允許清單內」（C7 D4、§9 #1）。
/// <b>只回 Healthy 或 Degraded</b>，從不回 Unhealthy：Degraded 的 /health 仍是 HTTP 200，
/// 負載平衡探針不會因此把節點拿掉，AI 功能照常運作——部署屬於客戶，警告讓偏離被看見即可。
/// 只在 Q&amp;A 功能開啟時註冊（關燈時沒有使用任何模型）。
/// </summary>
public sealed class ModelAllowlistHealthCheck(IConfiguration configuration) : IHealthCheck
{
    public const string Name = "qa-model-allowlist";

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        var problems = Findings(configuration).ToList();
        return Task.FromResult(problems.Count == 0
            ? HealthCheckResult.Healthy(PzText.Get("Qa_ModelAllowlistOk"))
            : HealthCheckResult.Degraded(string.Join(" ", problems.Select(p => p.Verdict == ModelAllowlistVerdict.Forbidden
                ? PzText.Get("Qa_ModelForbiddenFmt", p.Model)
                : PzText.Get("Qa_ModelUnlistedFmt", p.Model)))));
    }

    /// <summary>設定了、但不是允許列的模型。沒設定的不在這裡管（OllamaClient 的健康檢查會說）。</summary>
    public static IEnumerable<(string Model, ModelAllowlistVerdict Verdict)> Findings(IConfiguration configuration)
    {
        foreach (var key in new[] { OllamaClient.ChatModelKey, OllamaClient.EmbeddingModelKey })
        {
            var model = configuration[key]?.Trim();
            if (string.IsNullOrEmpty(model)) continue;
            var verdict = ModelAllowlist.Evaluate(model);
            if (verdict != ModelAllowlistVerdict.Allowed) yield return (model, verdict);
        }
    }
}
