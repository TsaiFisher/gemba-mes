using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using Match = System.Text.RegularExpressions.Match;

namespace SmartFactory.MES.Tests.Conventions;

/// <summary>
/// 不受全域廠別過濾保護的資料表與查詢（R50／R51 的掃描，規則本體在 ConventionTests）。
///
/// <para>全域過濾只掛在實作 <see cref="IPlantEntity"/> 的實體上。兩種表不在其中，而且都不會有任何錯誤訊息：
/// ① 有廠別欄位卻沒實作介面；② 明細——廠別只記在單頭，直接查明細拿到的是全公司的資料。</para>
/// </summary>
internal static class PlantScopeScan
{
    /// <param name="Parents">有廠別過濾的上層資料表（DbSet 名稱）。</param>
    /// <param name="Navigations">一路往上層的導覽屬性；條件或投影經過它，EF 會一併套上層的過濾。</param>
    internal sealed record Child(Type Type, string Set, HashSet<string> Parents, HashSet<string> Navigations);

    internal static IModel Model()
    {
        using var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseNpgsql("Host=localhost;Database=modelonly;Username=none;Password=none").Options);
        return db.GetService<IDesignTimeModel>().Model;
    }

    private static bool IsPlant(IReadOnlyEntityType e) => typeof(IPlantEntity).IsAssignableFrom(e.ClrType);

    /// <summary>有 PlantId 欄位、卻沒有實作 <see cref="IPlantEntity"/> 的實體。</summary>
    internal static IEnumerable<string> Unfiltered() =>
        Model().GetEntityTypes().Where(e => !IsPlant(e) && e.FindProperty(nameof(IPlantEntity.PlantId)) != null)
            .Select(e => e.ClrType.Name).OrderBy(n => n, StringComparer.Ordinal);

    /// <summary>沒有廠別、但屬於某張有廠別的單據（可隔多層）的資料表。</summary>
    internal static List<Child> Children()
    {
        var sets = typeof(ApplicationDbContext).GetProperties()
            .Where(p => p.PropertyType.IsGenericType && p.PropertyType.GetGenericTypeDefinition() == typeof(DbSet<>))
            .ToDictionary(p => p.PropertyType.GetGenericArguments()[0], p => p.Name);
        string SetOf(IReadOnlyEntityType e) => sets.GetValueOrDefault(e.ClrType, e.ClrType.Name);

        // 必填且隨上層刪除，或上層有這份明細的集合＝上層的明細；一般的參照欄位不算
        static IEnumerable<IReadOnlyForeignKey> Owners(IReadOnlyEntityType e) => e.GetForeignKeys().Where(f =>
            f.IsRequired && f.DeleteBehavior == DeleteBehavior.Cascade || f.PrincipalToDependent?.IsCollection == true);

        var children = new List<Child>();
        foreach (var e in Model().GetEntityTypes().Where(e => !IsPlant(e) && !e.IsOwned()))
        {
            var (parents, navs) = (new HashSet<string>(), new HashSet<string>());
            var seen  = new HashSet<IReadOnlyEntityType> { e };
            var queue = new Queue<IReadOnlyEntityType>([e]);
            while (queue.TryDequeue(out var t))
                foreach (var f in Owners(t))
                {
                    if (f.DependentToPrincipal?.Name is { } nav) navs.Add(nav);
                    if (IsPlant(f.PrincipalEntityType)) parents.Add(SetOf(f.PrincipalEntityType));
                    else if (seen.Add(f.PrincipalEntityType)) queue.Enqueue(f.PrincipalEntityType);
                }
            if (parents.Count > 0) children.Add(new(e.ClrType, SetOf(e), parents, navs));
        }
        return children;
    }

    private sealed record Member(string Name, bool IsPrivate, int Start, int End, string Body);

    private static readonly Regex MethodHead = new(
        @"\b(public|private|protected|internal)\s+[^;{}=]*?\b(\w+)\s*(?:<[^<>()]*>)?\s*\((?:[^()]|\((?:[^()]|\([^()]*\))*\))*\)\s*(?:where[^{;=]+)?(\{|=>)",
        RegexOptions.Compiled);

    /// <summary>檔案裡的方法與範圍（含簽章）；運算式主體取到分號。</summary>
    private static List<Member> Members(string text)
    {
        var list = new List<Member>();
        foreach (Match m in MethodHead.Matches(text))
        {
            var i = m.Index + m.Length;
            if (m.Groups[3].Value == "{")
                for (var depth = 1; depth > 0 && i < text.Length; i++) depth += text[i] switch { '{' => 1, '}' => -1, _ => 0 };
            else i = text.IndexOf(';', i) is var end and >= 0 ? end : text.Length;
            list.Add(new(m.Groups[2].Value, m.Groups[1].Value == "private", m.Index, i, text[m.Index..i]));
        }
        return list;
    }

    private static bool Calls(Member caller, Member callee) =>
        caller != callee && Regex.IsMatch(caller.Body, $@"\b{callee.Name}\s*\(");

    /// <summary>
    /// 方法裡看得到廠別依據：查過上層單據，或自己寫了 PlantId 條件；也可以由同檔案的輔助方法做
    /// （例如 <c>IsOwnWarehouseAsync</c>）。私有方法沒有自己的依據時，看呼叫它的方法是不是都有。
    /// </summary>
    private static bool HasEvidence(Member m, Child child, List<Member> all, int depth = 0)
    {
        bool Direct(Member x) => child.Parents.Any(p => Regex.IsMatch(x.Body, $@"\.{p}\b"))
            || Regex.IsMatch(x.Body, @"\bPlantId\s*==|==\s*\w*[pP]lantId\b");

        if (Direct(m) || all.Any(x => Calls(m, x) && Direct(x))) return true;
        if (!m.IsPrivate || depth > 3) return false;
        var callers = all.Where(x => Calls(x, m)).ToList();
        return callers.Count > 0 && callers.All(x => HasEvidence(x, child, all, depth + 1));
    }

    /// <summary>直接查明細、而且看不到廠別依據的地方。</summary>
    internal static (int Probed, List<string> Violations) ChildQueries()
    {
        var children = Children();
        var use = new Regex(@"\.(?:(" + string.Join('|', children.Select(c => c.Set)) + @")\b|Set<(?:[\w.]+\.)?("
            + string.Join('|', children.Select(c => c.Type.Name)) + @")>\(\))(?!\s*\.\s*(?:Add|Remove|Update)\w*\()", RegexOptions.Compiled);
        var (probed, violations) = (0, new List<string>());

        foreach (var file in new[] { "Modules", "Services", "Controllers", "Api" }.SelectMany(d => ConventionScan.Files(d, "*.cs")))
        {
            var text = ConventionScan.StripComments(File.ReadAllText(file));
            var members = Members(text);
            foreach (Match m in use.Matches(text))
            {
                probed++;
                var child = children.First(c => c.Set == m.Groups[1].Value || c.Type.Name == m.Groups[2].Value);
                var end   = text.IndexOf(';', m.Index);
                var stmt  = text[m.Index..(end < 0 ? text.Length : end)];
                if (stmt.Contains(".IgnoreQueryFilters(") || stmt.Contains(".ForCurrentPlant(")) continue;   // 明寫範圍
                if (child.Navigations.Any(n => Regex.IsMatch(stmt, $@"\.{n}\b"))) continue;                 // 經過上層，EF 會套它的過濾

                var member = members.Where(x => x.Start <= m.Index && m.Index < x.End).OrderByDescending(x => x.Start).FirstOrDefault();
                if (member?.Name.Contains("InUse") == true) continue;   // 刪主檔前查有沒有被用到：本來就要看全部的廠
                if (member != null && HasEvidence(member, child, members)) continue;
                violations.Add($"{ConventionScan.Rel(file)}#{member?.Name}: {child.Set}");
            }
        }
        return (probed, violations.Distinct().OrderBy(v => v, StringComparer.Ordinal).ToList());
    }
}
