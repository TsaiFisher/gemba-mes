using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using SmartFactory.MES.Modules.QA.Services;
using SmartFactory.MES.Tests.Conventions;
using Xunit;

namespace SmartFactory.MES.Tests.QA;

/// <summary>
/// 模型允許清單（C7 D4、§9 #1）。比對案例與安裝腳本的自我測試共用
/// <c>scripts/model-allowlist-cases.txt</c>——兩份實作各自照同一份案例跑，才不會一邊改了另一邊沒跟。
/// </summary>
public class ModelAllowlistTests
{
    private static string ReadRepo(string rel) => File.ReadAllText(Path.Combine(ConventionScan.RepoRoot(), rel));

    public static IEnumerable<object[]> Cases()
    {
        var text = File.ReadAllText(Path.Combine(ConventionScan.RepoRoot(), "scripts", "model-allowlist-cases.txt"));
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var model = string.Join(' ', parts[..^1]);
            yield return [model == "\"\"" ? "" : model, Enum.Parse<ModelAllowlistVerdict>(parts[^1])];
        }
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public void 比對結果與共用案例一致(string model, ModelAllowlistVerdict expected)
        => Assert.Equal(expected, ModelAllowlist.Evaluate(model));

    [Fact]
    public void 共用案例三種結果都有且數量足夠()
    {
        var cases = Cases().Select(c => (ModelAllowlistVerdict)c[1]).ToList();
        Assert.True(cases.Count >= 40, $"案例只有 {cases.Count} 筆，檔案可能被截斷");
        foreach (var v in Enum.GetValues<ModelAllowlistVerdict>())
            Assert.Contains(v, cases);
    }

    [Fact]
    public void 編進組件的清單與倉庫裡的檔案相同()
    {
        // EmbeddedResource 的 Include 路徑寫錯、或檔案改了沒重建，健康檢查就會拿舊清單比對。
        var onDisk = ModelAllowlist.Parse(ReadRepo("deploy/model-allowlist.md"));
        Assert.Equal(onDisk, ModelAllowlist.Entries);
    }

    [Fact]
    public void 初始允許列與禁止列符合規格()
    {
        var e = ModelAllowlist.Entries;
        Assert.Equal(new[] { "gemma3", "gemma4", "snowflake-arctic-embed2" },
            e.Where(x => !x.Forbidden).Select(x => x.Family).OrderBy(x => x, StringComparer.Ordinal));
        foreach (var f in new[] { "qwen", "deepseek", "bge" })
            Assert.Contains(e, x => x.Family == f && x.Forbidden);
    }

    [Theory]
    [InlineData("| `gemma4` | 可以 | 生成 |")]   // 狀態不是允許／禁止
    [InlineData("| `` | 允許 | 生成 |")]       // 系列空白
    [InlineData("| `ge mma` | 允許 | 生成 |")]  // 系列含空白
    public void 清單寫錯時解析擲例外而不是默默少一列(string row)
    {
        var md = $"{ModelAllowlist.BeginMarker}\n| 系列 | 狀態 | 用途 |\n|---|---|---|\n{row}\n{ModelAllowlist.EndMarker}";
        Assert.Throws<FormatException>(() => ModelAllowlist.Parse(md));
    }

    [Fact]
    public void 同一系列登錄兩次擲例外()
    {
        var md = $"{ModelAllowlist.BeginMarker}\n| 系列 | 狀態 | 用途 |\n|---|---|---|\n| `qwen` | 禁止 | — |\n| `QWEN` | 允許 | 生成 |\n{ModelAllowlist.EndMarker}";
        Assert.Throws<FormatException>(() => ModelAllowlist.Parse(md));
    }

    private static IConfiguration Cfg(string? chat, string? embed) => new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            [OllamaClient.ChatModelKey] = chat,
            [OllamaClient.EmbeddingModelKey] = embed,
        }).Build();

    private static Task<HealthCheckResult> Check(string? chat, string? embed)
        => new ModelAllowlistHealthCheck(Cfg(chat, embed)).CheckHealthAsync(new HealthCheckContext());

    [Fact]
    public async Task 健康檢查_允許列回Healthy()
        => Assert.Equal(HealthStatus.Healthy, (await Check("gemma4:latest", "snowflake-arctic-embed2")).Status);

    [Fact]
    public async Task 健康檢查_未設定模型不歸它管()
        => Assert.Equal(HealthStatus.Healthy, (await Check("", null)).Status);

    [Theory]
    [InlineData("llama3.1:8b", "snowflake-arctic-embed2")]   // 清單外的生成模型
    [InlineData("gemma4", "bge-m3")]                         // 禁止列的嵌入模型
    [InlineData("qwen2.5:14b", "nomic-embed-text")]          // 兩顆都不行
    public async Task 健康檢查_清單外或禁止列只回Degraded從不回Unhealthy(string chat, string embed)
    {
        // §9 #1：只警告、不擋。Degraded 的 /health 仍是 HTTP 200，探針不會把節點拿掉。
        var r = await Check(chat, embed);
        Assert.Equal(HealthStatus.Degraded, r.Status);
        Assert.False(string.IsNullOrWhiteSpace(r.Description));
        foreach (var m in new[] { chat, embed }.Where(m => ModelAllowlist.Evaluate(m) != ModelAllowlistVerdict.Allowed))
            Assert.Contains(m, r.Description);
    }
}
