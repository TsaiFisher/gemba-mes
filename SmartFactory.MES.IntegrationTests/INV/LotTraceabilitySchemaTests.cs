using System.Data.Common;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.INV.Models;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.INV
{
    /// <summary>
    /// 批號追溯地基第 1 步（lot-traceability-a1.md §5、§7 第 1 步）在**真 PostgreSQL** 上的樣子：
    /// migration 套用後欄位、索引、系統參數確實存在，且起始時間的寫入是冪等的。
    ///
    /// 模型與 migration 的「設計」由單元測試 <c>LotTraceabilityModelTests</c> 守；
    /// 這裡守的是「實際落到資料庫」——部分索引的 WHERE 條件、timestamptz 的時間、
    /// ON CONFLICT 的行為，都只有真庫才驗得出來（InMemory 不產生 SQL）。
    /// </summary>
    [Collection("Integration")]
    public class LotTraceabilitySchemaTests
    {
        private readonly TestWebApplicationFactory _factory;
        public LotTraceabilitySchemaTests(TestWebApplicationFactory factory) => _factory = factory;

        private static async Task<List<object?[]>> QueryAsync(ApplicationDbContext db, string sql, params object[] args)
        {
            var conn = db.Database.GetDbConnection();
            await db.Database.OpenConnectionAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            foreach (var a in args)
            {
                var p = cmd.CreateParameter();
                p.Value = a;
                cmd.Parameters.Add(p);
            }
            var rows = new List<object?[]>();
            await using DbDataReader r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                var row = new object?[r.FieldCount];
                for (var i = 0; i < r.FieldCount; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
                rows.Add(row);
            }
            return rows;
        }

        [Theory]
        [InlineData("StockMovements", "WorkOrderId")]
        [InlineData("StockMovements", "PartnerCode")]
        [InlineData("GoodsReceiptLines", "SupplierLotNo")]
        public async Task 新欄位存在_可為空_varchar50(string table, string column)
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var rows = await QueryAsync(db, """
                SELECT data_type, character_maximum_length, is_nullable
                  FROM information_schema.columns
                 WHERE table_schema = current_schema() AND table_name = $1 AND column_name = $2
                """, table, column);

            var row = Assert.Single(rows);
            Assert.Equal("character varying", row[0]);
            Assert.Equal(50, Convert.ToInt32(row[1]));
            Assert.Equal("YES", row[2]);
        }

        [Fact]
        public async Task 廠品號批號索引存在()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var rows = await QueryAsync(db, """
                SELECT indexdef FROM pg_indexes
                 WHERE schemaname = current_schema() AND indexname = 'IX_StockMovements_PlantId_ProductCode_LotNo'
                """);
            var def = (string)Assert.Single(rows)[0]!;
            Assert.Contains("(\"PlantId\", \"ProductCode\", \"LotNo\")", def);
        }

        [Fact]
        public async Task 工單索引是部分索引_只收有值的列()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var rows = await QueryAsync(db, """
                SELECT indexdef FROM pg_indexes
                 WHERE schemaname = current_schema() AND indexname = 'IX_StockMovements_WorkOrderId'
                """);
            var def = (string)Assert.Single(rows)[0]!;
            Assert.Contains("WHERE (\"WorkOrderId\" IS NOT NULL)", def);
        }

        [Fact]
        public async Task 追溯起始時間已寫入_是UTC的ISO8601_而且不在未來()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var value = await db.SystemParams.AsNoTracking()
                .Where(p => p.Key == ProjectZSystemParamKeys.TraceStartUtc)
                .Select(p => p.Value)
                .SingleOrDefaultAsync();

            Assert.False(string.IsNullOrWhiteSpace(value), "migration 沒有寫入 trace_start_utc");
            Assert.True(DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture,
                    DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var start),
                $"trace_start_utc 格式不符：{value}");
            Assert.Equal(DateTimeKind.Utc, start.Kind);
            // 容忍一分鐘：WSL 時鐘會回撥數秒（記憶：WSL 時鐘頻繁回撥），測試機與 DB 也可能有小偏差
            Assert.True(start <= DateTime.UtcNow.AddMinutes(1), $"起始時間 {value} 在未來");
        }

        [Fact]
        public async Task 重跑起始時間寫入_不會覆蓋既有值()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            async Task<string?> ReadAsync() => await db.SystemParams.AsNoTracking()
                .Where(p => p.Key == ProjectZSystemParamKeys.TraceStartUtc)
                .Select(p => p.Value).SingleAsync();

            var before = await ReadAsync();
            // 等過一秒再跑：若寫入是覆蓋，秒數一定會變，才分得出「沒動」與「剛好同一秒覆蓋」
            await Task.Delay(TimeSpan.FromSeconds(1.1));
            var affected = await db.Database.ExecuteSqlRawAsync(LotTraceabilitySeedSql.InsertTraceStartUtc);

            Assert.Equal(0, affected);
            Assert.Equal(before, await ReadAsync());
        }

        [Fact]
        public async Task 異動的追溯鍵可寫入並讀回_未填時是NULL不是空字串()
        {
            using var scope = _factory.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();

            var doc = "LTA1-" + Guid.NewGuid().ToString("N")[..12];
            var withKeys = new StockMovement
            {
                TypeCode = "IT", TypeCategory = "Production", DocNo = doc, DocLineNo = 1,
                MovementDate = new DateOnly(2026, 12, 18), PlantId = "P1",
                ProductCode = "LTA1-P", LocationCode = "L1", LotNo = "LOT-1",
                Qty = 1, StockQty = 1, Direction = 1,
                WorkOrderId = "WO-LTA1", PartnerCode = null,
            };
            var withoutKeys = new StockMovement
            {
                TypeCode = "IA", DocNo = doc, DocLineNo = 2,
                MovementDate = new DateOnly(2026, 12, 18), PlantId = "P1",
                ProductCode = "LTA1-P", LocationCode = "L1", LotNo = "LOT-1",
                Qty = 1, StockQty = 1, Direction = -1,
            };
            db.StockMovements.AddRange(withKeys, withoutKeys);
            await db.SaveChangesAsync();

            try
            {
                var rows = await QueryAsync(db, """
                    SELECT "DocLineNo", "WorkOrderId", "PartnerCode"
                      FROM "StockMovements" WHERE "DocNo" = $1 ORDER BY "DocLineNo"
                    """, doc);
                Assert.Equal(2, rows.Count);
                Assert.Equal("WO-LTA1", rows[0][1]);
                Assert.Null(rows[0][2]);
                // 未填必須是 NULL：部分索引與第 5 步的漏填守門都以 IS NULL 判斷
                Assert.Null(rows[1][1]);
                Assert.Null(rows[1][2]);
            }
            finally
            {
                // 異動表依設計只寫不改，測試資料直接以單號清掉，不留在共用測試庫
                await db.Database.ExecuteSqlRawAsync("DELETE FROM \"StockMovements\" WHERE \"DocNo\" = {0}", doc);
            }
        }
    }
}
