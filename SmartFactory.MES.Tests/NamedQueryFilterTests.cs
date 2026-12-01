using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using Xunit;

namespace SmartFactory.MES.Tests
{
    /// <summary>
    /// 廠別與資料權限拆成兩個具名過濾（<see cref="QueryFilterNames"/>）：可以只解除其中一個，
    /// 而 <c>IgnoreQueryFilters()</c> 不帶引數仍兩個一起解除（既有 50 多處呼叫的行為不能變）。
    ///
    /// 資料：兩廠 × 兩個組織分支各一筆；目前使用者在 P1、組織 Root/A。
    /// </summary>
    public class NamedQueryFilterTests
    {
        private static async Task<ApplicationDbContext> SeedAsync(string dbName)
        {
            var ctx = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(dbName).Options);
            ctx.ApprovalTemplates.AddRange(
                new ApprovalTemplate { Id = "P1-A", Name = "P1-A", PlantId = "P1", OrganizationUnitPath = "Root/A" },
                new ApprovalTemplate { Id = "P1-X", Name = "P1-X", PlantId = "P1", OrganizationUnitPath = "Root/X" },
                new ApprovalTemplate { Id = "P2-A", Name = "P2-A", PlantId = "P2", OrganizationUnitPath = "Root/A" },
                new ApprovalTemplate { Id = "P2-X", Name = "P2-X", PlantId = "P2", OrganizationUnitPath = "Root/X" });
            await ctx.SaveChangesAsync();
            ctx.ChangeTracker.Clear();
            ctx.CurrentPlantId = "P1";
            ctx.CurrentRolePath = "Root/A";
            return ctx;
        }

        private static async Task<string[]> Ids(IQueryable<ApprovalTemplate> q)
            => (await q.Select(t => t.Id).ToListAsync()).OrderBy(x => x).ToArray();

        [Fact]
        public async Task 預設_廠別與資料權限都套用()
        {
            await using var ctx = await SeedAsync(nameof(預設_廠別與資料權限都套用));
            Assert.Equal(["P1-A"], await Ids(ctx.ApprovalTemplates));
        }

        [Fact]
        public async Task 不帶引數的IgnoreQueryFilters_兩個一起解除_行為不變()
        {
            await using var ctx = await SeedAsync(nameof(不帶引數的IgnoreQueryFilters_兩個一起解除_行為不變));
            Assert.Equal(["P1-A", "P1-X", "P2-A", "P2-X"], await Ids(ctx.ApprovalTemplates.IgnoreQueryFilters()));
        }

        [Fact]
        public async Task 只解除廠別_看得到別廠_但資料權限照舊()
        {
            await using var ctx = await SeedAsync(nameof(只解除廠別_看得到別廠_但資料權限照舊));
            Assert.Equal(["P1-A", "P2-A"], await Ids(ctx.ApprovalTemplates.IgnorePlantFilter()));
            Assert.Equal(["P1-A", "P2-A"],
                await Ids(ctx.ApprovalTemplates.IgnoreQueryFilters([QueryFilterNames.Plant])));
        }

        [Fact]
        public async Task 只解除資料權限_看得到別的組織_但廠別照舊()
        {
            await using var ctx = await SeedAsync(nameof(只解除資料權限_看得到別的組織_但廠別照舊));
            Assert.Equal(["P1-A", "P1-X"], await Ids(ctx.ApprovalTemplates.IgnoreDataAuthFilter()));
        }

        /// <summary>只實作 IPlantEntity 的實體只有廠別過濾；解除不存在的資料權限名稱不影響它。</summary>
        [Fact]
        public async Task 只有廠別過濾的實體_解除資料權限名稱無作用()
        {
            await using var ctx = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(nameof(只有廠別過濾的實體_解除資料權限名稱無作用)).Options);
            ctx.ApprovalLogs.AddRange(
                new ApprovalLog { RequestId = "R1", PlantId = "P1" },
                new ApprovalLog { RequestId = "R2", PlantId = "P2" });
            await ctx.SaveChangesAsync();
            ctx.ChangeTracker.Clear();
            ctx.CurrentPlantId = "P1";

            Assert.Equal(["R1"], (await ctx.ApprovalLogs.IgnoreDataAuthFilter().Select(l => l.RequestId).ToListAsync()).ToArray());
            Assert.Equal(2, await ctx.ApprovalLogs.IgnorePlantFilter().CountAsync());
        }

        [Fact]
        public void 模型上兩個名字都在_沒有匿名過濾()
        {
            using var ctx = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase(nameof(模型上兩個名字都在_沒有匿名過濾)).Options);
            var et = ctx.Model.FindEntityType(typeof(ApprovalTemplate))!;
            var keys = et.GetDeclaredQueryFilters().Select(f => f.Key).OrderBy(k => k).ToArray();
            Assert.Equal([QueryFilterNames.DataAuth, QueryFilterNames.Plant], keys);
        }
    }
}
