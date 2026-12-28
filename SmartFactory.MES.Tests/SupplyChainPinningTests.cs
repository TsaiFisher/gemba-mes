using System.Text.RegularExpressions;
using Xunit;

namespace SmartFactory.MES.Tests
{
    /// <summary>
    /// 建置時從外面抓進來的東西要釘住內容，不能只寫會移動的標籤：標籤指到的內容可以被換掉，
    /// 同一份原始碼在不同時間會建出不同結果（2026-12-26 白箱檢測 F6）。
    /// </summary>
    public class SupplyChainPinningTests
    {
        private static readonly string Root = FindRoot();

        private static string FindRoot()
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir != null && !File.Exists(Path.Combine(dir.FullName, "Dockerfile"))) dir = dir.Parent;
            return dir?.FullName ?? throw new InvalidOperationException("找不到 Dockerfile 所在的 repo 根目錄");
        }

        [Fact]
        public void Dockerfile_基底映像釘住內容_執行環境不比套件舊()
        {
            var images = Regex.Matches(File.ReadAllText(Path.Combine(Root, "Dockerfile")), @"^FROM\s+(\S+)", RegexOptions.Multiline)
                .Select(m => m.Groups[1].Value).ToList();
            Assert.NotEmpty(images);
            Assert.All(images, i => Assert.Matches(@"^[\w./-]+:\d+\.\d+\.\d+@sha256:[0-9a-f]{64}$", i));

            // 釘住之後不會自己拿到安全修補：升了套件卻忘了換映像，容器裡跑的還是有漏洞的執行環境
            var runtime = Version.Parse(Regex.Match(string.Join('\n', images), @"/aspnet:([\d.]+)@").Groups[1].Value);
            var package = Version.Parse(Regex.Match(File.ReadAllText(Path.Combine(Root, "SmartFactory.MES.csproj")),
                "\"Microsoft\\.AspNetCore\\.Identity\\.EntityFrameworkCore\" Version=\"([\\d.]+)\"").Groups[1].Value);
            Assert.True(runtime >= package, $"套件已升到 {package}，Dockerfile 的執行映像還是 {runtime}；標籤與 digest 要一起換（指令見 Dockerfile 開頭）");
        }

        /// <summary>GitHub 官方的 <c>actions/*</c> 維持大版號；其他來源一律釘 commit，版號寫在後面的註解。</summary>
        [Fact]
        public void 第三方Action_釘commit()
        {
            var files = new[] { ".github/workflows", "Modules/_TEMPLATE/.github/workflows" }
                .Select(d => Path.Combine(Root, d)).Where(Directory.Exists).SelectMany(d => Directory.GetFiles(d, "*.yml")).ToList();
            var uses = files.SelectMany(f => Regex.Matches(File.ReadAllText(f), @"^\s*(?:-\s*)?uses:\s*(\S+)", RegexOptions.Multiline)
                .Select(m => (File: Path.GetRelativePath(Root, f), Action: m.Groups[1].Value))).ToList();
            Assert.Contains(uses, u => u.Action.StartsWith("docker/"));   // 範本真的有掃到

            var floating = uses.Where(u => !u.Action.StartsWith("actions/") && !u.Action.StartsWith("./")
                                           && !Regex.IsMatch(u.Action, "@[0-9a-f]{40}$")).Select(u => $"{u.File}：{u.Action}").ToList();
            Assert.True(floating.Count == 0, "第三方 action 要釘 commit SHA，標籤可以被移到別的內容：\n  " + string.Join("\n  ", floating));
        }
    }
}
