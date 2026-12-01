using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.MFG.Services;
using Xunit;

namespace SmartFactory.MES.Tests.MFG;

/// <summary>發料方式三層 fallback 的判定（2026-11-19）。</summary>
public class IssueMethodDefaultsTests
{
    [Theory]
    [InlineData("backflush", MaterialIssueMethod.Backflush)]   // 大小寫不拘
    [InlineData(" Pull ", MaterialIssueMethod.Pull)]
    [InlineData("亂填", MaterialIssueMethod.Push)]               // 無法辨識 → Push，不丟例外
    [InlineData("9", MaterialIssueMethod.Push)]                  // 數字但不在列舉內 → Push
    [InlineData(null, MaterialIssueMethod.Push)]
    public void 廠別參數字串解析(string? plant, MaterialIssueMethod expected)
        => Assert.Equal(expected, IssueMethodDefaults.Resolve(null, null, plant));

    [Fact]
    public void 優先序_工序用料_品號_廠別()
    {
        Assert.Equal(MaterialIssueMethod.Pull,
            IssueMethodDefaults.Resolve(MaterialIssueMethod.Pull, MaterialIssueMethod.Backflush, "Push"));
        Assert.Equal(MaterialIssueMethod.Backflush,
            IssueMethodDefaults.Resolve(null, MaterialIssueMethod.Backflush, "Pull"));
    }
}
