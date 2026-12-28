using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SmartFactory.MES.Tests
{
    /// <summary>
    /// 服務層會建分錄的 public 方法必須在交易裡跑（<c>AmbientTransaction.RunAsync</c> 或自開交易）。
    ///
    /// <para><c>PostingActionTransactionGuardTests</c> 守的是 Controller 動作；但會建分錄的服務還有很多呼叫端不是
    /// Controller——簽核同步、進貨檢驗、倉庫與手機 API、背景作業——而且 FIN 五個 Controller（應收發票、應付借項、
    /// 應收貸項、付款、收款）本來就不開交易。這些服務多半「先存單據、再建分錄」兩次提交，分錄那步失敗就留下
    /// 已核准／已作廢卻沒有分錄的單據（2026-11-24 查出）。故改在服務入口收：呼叫端有交易就併入，沒有才自開。</para>
    ///
    /// <para>判定：同檔內「直接或經私有方法間接」呼叫日記帳服務的 public 方法即為過帳入口；
    /// 其本體須含 <c>AmbientTransaction.RunAsync(</c> 或 <c>BeginTransactionAsync</c>。
    /// 只轉呼叫同檔另一個 public 方法的箭頭多載（如 CompleteAsync 的簡式多載）不另計——被呼叫的那個會被檢查。</para>
    /// </summary>
    public class ServicePostingTransactionGuardTests
    {
        private static readonly string RepoRoot = FindRepoRoot();

        private static readonly Regex JournalCall = new(
            @"\b(CreateAutoEntryAsync|CreateAdjustmentEntryAsync|CreateManualEntryAsync|ReverseManualEntryAsync)\s*\(", RegexOptions.Compiled);

        private static readonly Regex MethodSignature = new(
            @"(?<vis>public|private|internal|protected)\s+(?:static\s+)?(?:async\s+)?Task(?:<[^>]+>)?\s+(?<name>\w+)\s*\(",
            RegexOptions.Compiled);

        private static readonly Regex LineComment = new(@"//[^\n]*", RegexOptions.Compiled);

        private sealed record Method(string Name, bool IsPublic, bool ExpressionBodied, string Body);

        [Fact]
        public void PublicPostingMethods_RunInsideATransaction()
        {
            var violations = new List<string>();
            foreach (var file in ServiceFiles())
            {
                var source = LineComment.Replace(File.ReadAllText(file), "");
                if (!JournalCall.IsMatch(source)) continue;
                violations.AddRange(Check(source).Select(n => $"{Path.GetRelativePath(RepoRoot, file)}  {n}()"));
            }

            Assert.True(violations.Count == 0,
                "以下服務方法會建分錄，但沒有在交易裡跑——分錄失敗時前面已存的單據不會回滾：\n  "
                + string.Join("\n  ", violations)
                + "\n改成 `public Task X(...) => AmbientTransaction.RunAsync(_db, () => XCoreAsync(...), ct);`"
                + "（呼叫端已開交易就併入，沒開才自開）。");
        }

        /// <summary>反向驗證：違規抓得到、合規放得過，而且真的掃到了過帳服務（否則恆綠）。</summary>
        [Fact]
        public void TheScanItselfIsNotVacuous()
        {
            const string bad = """
                public async Task VoidAsync(string id, CancellationToken ct = default)
                {
                    await _db.SaveChangesAsync(ct);
                    await ReverseAsync(id, ct);
                }
                private async Task ReverseAsync(string id, CancellationToken ct)
                {
                    // BeginTransactionAsync 寫在註解裡不算
                    await _journal.CreateAutoEntryAsync("X", id, d, p, lines, ct: ct);
                }
                """;
            Assert.Equal(new[] { "VoidAsync" }, Check(LineComment.Replace(bad, "")));

            const string good = """
                public Task VoidAsync(string id, CancellationToken ct = default)
                    => AmbientTransaction.RunAsync(_db, () => VoidCoreAsync(id, ct), ct);
                private async Task VoidCoreAsync(string id, CancellationToken ct)
                {
                    await _journal.CreateAutoEntryAsync("X", id, d, p, lines, ct: ct);
                }
                """;
            Assert.Empty(Check(good));

            var postingFiles = ServiceFiles().Count(f => JournalCall.IsMatch(File.ReadAllText(f)));
            Assert.True(postingFiles >= 8, $"只找到 {postingFiles} 支會建分錄的服務——掃描範圍或樣式已失效");
        }

        // ── 輔助方法 ─────────────────────────────────────────────────────────

        private static IEnumerable<string> Check(string source)
        {
            var methods = Parse(source);
            var posting = new HashSet<string>(methods.Where(m => JournalCall.IsMatch(m.Body)).Select(m => m.Name));
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var m in methods)
                    if (!posting.Contains(m.Name) && posting.Any(p => Regex.IsMatch(m.Body, $@"\b{p}\s*\(")))
                        changed = posting.Add(m.Name) || changed;
            }

            var publicNames = methods.Where(m => m.IsPublic).Select(m => m.Name).ToHashSet();
            foreach (var m in methods.Where(m => m.IsPublic && posting.Contains(m.Name)))
            {
                if (m.Body.Contains("AmbientTransaction.RunAsync(") || m.Body.Contains("BeginTransactionAsync")) continue;
                // 箭頭多載只轉呼叫同檔 public 方法：由被呼叫者負責（它自己會被檢查）
                if (m.ExpressionBodied && publicNames.Any(n => Regex.IsMatch(m.Body, $@"\b{n}\s*\("))) continue;
                yield return m.Name;
            }
        }

        private static List<Method> Parse(string source)
        {
            var list = new List<Method>();
            foreach (System.Text.RegularExpressions.Match m in MethodSignature.Matches(source))
            {
                var after = m.Index + m.Length;
                var open = source.IndexOf('{', after);
                var arrow = source.IndexOf("=>", after, StringComparison.Ordinal);
                var semi = source.IndexOf(';', after);
                var isPublic = m.Groups["vis"].Value == "public";
                if (arrow >= 0 && (open < 0 || arrow < open) && (semi < 0 || arrow < semi))
                {
                    var end = source.IndexOf(';', arrow);
                    list.Add(new Method(m.Groups["name"].Value, isPublic, true, source[arrow..(end < 0 ? source.Length : end)]));
                    continue;
                }
                if (open < 0 || (semi >= 0 && semi < open)) continue;   // 介面宣告／抽象方法
                int depth = 0, i = open;
                for (; i < source.Length; i++)
                {
                    if (source[i] == '{') depth++;
                    else if (source[i] == '}' && --depth == 0) break;
                }
                list.Add(new Method(m.Groups["name"].Value, isPublic, false, source[open..Math.Min(i + 1, source.Length)]));
            }
            return list;
        }

        private static IEnumerable<string> ServiceFiles()
            => Directory.EnumerateFiles(Path.Combine(RepoRoot, "Modules"), "*.cs", SearchOption.AllDirectories)
                .Where(f => f.Contains($"{Path.DirectorySeparatorChar}Services{Path.DirectorySeparatorChar}")
                         && !f.EndsWith("JournalEntryService.cs", StringComparison.Ordinal)
                         && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                         && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}"));

        private static string FindRepoRoot()
        {
            var dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "SmartFactory.MES.sln"))) return dir;
                dir = Path.GetDirectoryName(dir);
            }
            throw new InvalidOperationException("找不到 SmartFactory.MES.sln，無法定位 Repo 根目錄。");
        }
    }
}
