using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SmartFactory.MES.Tests
{
    /// <summary>
    /// 會過帳的 Controller 動作必須包交易。
    ///
    /// 過帳服務（<c>InventoryPostingService</c>）本身不開交易，但它呼叫的
    /// <c>JournalEntryService.CreateAutoEntryAsync</c> 內部會 <c>SaveChanges</c>——這一次存檔會把
    /// 同一個 DbContext 上已追蹤的單據、庫存、異動、分錄<b>一起提交</b>；單據的 <c>Status = Posted</c>
    /// 則要等動作最後那次存檔才寫入。沒有交易包住時，兩次存檔之間任何失敗都會留下
    /// 「已核准、庫存與分錄已入、單據未過帳」的半套狀態，而且不報錯。
    ///
    /// 2026-06-22 收斂過一輪（Confirm 類與 GET 同步核准路徑），但「存檔即核准」的 Save
    /// 有七支 INV 單據漏掉（借出／樣品／報廢／調整／調撥／委外發料／重工發料），
    /// 2026-11-24 外部評估才查出來。行為測試抓不到：單元測試用 InMemory，交易被忽略。
    /// 所以在原始碼層釘住：動作本體只要呼叫了過帳入口，就必須看得到開交易。
    ///
    /// 例外：本體呼叫 <c>SyncApprovalStatusAsync</c> 的 GET 動作——交易由基底
    /// <c>ModuleControllerBase.SyncApprovalStatusAsync</c> 集中開立。
    /// </summary>
    public class PostingActionTransactionGuardTests
    {
        private static readonly string RepoRoot = FindRepoRoot();

        private static readonly Regex ActionSignature = new(
            @"public\s+async\s+Task<IActionResult>\s+(?<name>\w+)\s*\(", RegexOptions.Compiled);

        /// <summary>過帳入口：庫存過帳服務的兩個過帳方法，以及各 Controller 的「核准後處理」。</summary>
        private static readonly Regex PostingCall = new(
            @"\b(HandleApprovedAsync|PostDocSimplifiedAsync|PostDocAsync)\s*\(", RegexOptions.Compiled);

        private static readonly Regex LineComment = new(@"//[^\n]*", RegexOptions.Compiled);

        [Fact]
        public void ActionsThatPost_OpenATransaction()
        {
            var violations = new List<string>();
            foreach (var (file, name, body) in EnumerateActionBodies())
            {
                if (!PostingCall.IsMatch(body)) continue;
                if (body.Contains("BeginTransactionAsync") || body.Contains("SyncApprovalStatusAsync")) continue;
                violations.Add($"{Path.GetRelativePath(RepoRoot, file)}  {name}()");
            }

            Assert.True(violations.Count == 0,
                "以下動作會過帳但沒有包交易，日記帳服務的中段存檔會留下半套狀態：\n  "
                + string.Join("\n  ", violations)
                + "\n照 GoodsReceiptController.Save 的寫法：`await using var tx = await _context.Database.BeginTransactionAsync();`"
                + " → 過帳 → SaveChangesAsync → `await tx.CommitAsync();`。");
        }

        /// <summary>
        /// 會過帳的動作必須處理並發衝突。過帳會改庫存列，而庫存列有樂觀鎖（xmin）：
        /// 兩人同時對同一品號過帳時，後到的那筆存檔會丟 <c>DbUpdateConcurrencyException</c>。
        /// 沒接住就是 500；應比照 GoodsReceiptController.Save 回表單並顯示 ConcurrencyConflict
        /// （交易已回滾，使用者重新載入再存即可）。2026-11-24 七支存檔即核准的 Save 漏接，同批補上。
        /// GET 同步核准路徑由基底 SyncApprovalStatusAsync 集中處理，不在此列。
        /// </summary>
        [Fact]
        public void ActionsThatPost_HandleConcurrencyConflict()
        {
            var violations = new List<string>();
            foreach (var (file, name, body) in EnumerateActionBodies())
            {
                if (!PostingCall.IsMatch(body)) continue;
                if (body.Contains("DbUpdateConcurrencyException") || body.Contains("SyncApprovalStatusAsync")) continue;
                violations.Add($"{Path.GetRelativePath(RepoRoot, file)}  {name}()");
            }

            Assert.True(violations.Count == 0,
                "以下動作會過帳但沒有接住 DbUpdateConcurrencyException，同品號同時過帳會變成 500：\n  "
                + string.Join("\n  ", violations)
                + "\n比照 GoodsReceiptController.Save：`catch (DbUpdateConcurrencyException)` → "
                + "ModelState 加 ConcurrencyConflict → 回表單。");
        }

        /// <summary>反向驗證：規則抓得到違規，而且真的掃到了會過帳的動作（否則恆綠＝形同關閉）。</summary>
        [Fact]
        public void TheScanItselfIsNotVacuous()
        {
            const string bad = """
                public async Task<IActionResult> Save(Vm vm)
                {
                    // BeginTransactionAsync 寫在註解裡不算
                    if (ok) await HandleApprovedAsync(doc, plantId, userId);
                    await _context.SaveChangesAsync();
                }
                """;
            var (_, body) = ExtractBodies(bad).Single();
            Assert.Matches(PostingCall, body);
            Assert.DoesNotContain("BeginTransactionAsync", body);

            var posting = EnumerateActionBodies().Count(a => PostingCall.IsMatch(a.Body));
            Assert.True(posting >= 15, $"只找到 {posting} 個會過帳的動作，掃描範圍或樣式已失效");
        }

        // ── 輔助方法 ─────────────────────────────────────────────────────────

        private static IEnumerable<(string File, string Name, string Body)> EnumerateActionBodies()
        {
            var modules = Path.Combine(RepoRoot, "Modules");
            foreach (var file in Directory.EnumerateFiles(modules, "*Controller*.cs", SearchOption.AllDirectories))
            {
                var rel = Path.GetRelativePath(RepoRoot, file);
                if (rel.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")
                    || rel.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")) continue;
                foreach (var (name, body) in ExtractBodies(File.ReadAllText(file)))
                    yield return (file, name, body);
            }
        }

        /// <summary>取每個 async 動作的方法本體（大括號配對；箭頭委派略過），並剝掉行註解。</summary>
        private static IEnumerable<(string Name, string Body)> ExtractBodies(string source)
        {
            foreach (System.Text.RegularExpressions.Match m in ActionSignature.Matches(source))
            {
                var open = source.IndexOf('{', m.Index + m.Length);
                var arrow = source.IndexOf("=>", m.Index + m.Length, StringComparison.Ordinal);
                if (open < 0 || (arrow >= 0 && arrow < open)) continue;

                int depth = 0, i = open;
                for (; i < source.Length; i++)
                {
                    if (source[i] == '{') depth++;
                    else if (source[i] == '}' && --depth == 0) break;
                }
                yield return (m.Groups["name"].Value, LineComment.Replace(source[open..Math.Min(i + 1, source.Length)], ""));
            }
        }

        private static string FindRepoRoot()
        {
            var dir = AppContext.BaseDirectory;
            while (!string.IsNullOrEmpty(dir))
            {
                if (File.Exists(Path.Combine(dir, "SmartFactory.MES.sln")))
                    return dir;
                dir = Path.GetDirectoryName(dir);
            }
            throw new InvalidOperationException("找不到 SmartFactory.MES.sln，無法定位 Repo 根目錄。");
        }
    }
}
