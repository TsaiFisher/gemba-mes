using System.Data.Common;
using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.ACT.Services;
using SmartFactory.MES.Modules.INV.Services.LotTrace;
using SmartFactory.MES.Services;
using Xunit;
using Xunit.Abstractions;

namespace SmartFactory.MES.IntegrationTests.INV
{
    /// <summary>
    /// 批號追溯效能量測（lot-traceability-a1.md §6.4，第 7 步）。平常沒設環境變數時什麼都不做，直接通過。
    ///
    /// <code>
    /// # 先建一個已套用 migration 的空庫（例如用私有測試庫當範本複製），庫名必須含 perf
    /// createdb -T PZ_LotTraceA1_Test PZ_LotTraceA1_Perf
    /// LOTTRACE_PERF_CONNECTION="Host=localhost;Database=PZ_LotTraceA1_Perf;Username=...;Password=..." \
    /// LOTTRACE_PERF_OUT=~/.cache/lot-trace-perf.md \
    ///   dotnet test SmartFactory.MES.IntegrationTests --filter LotTracePerformanceRunner
    /// </code>
    ///
    /// <para>第一次執行會在 <see cref="PerfSeed.Plant"/> 廠灌入約 50 萬筆合成異動（固定亂數種子，每次相同），
    /// 之後重跑只量測。**只對庫名含 perf 的資料庫灌資料**——它會改寫該庫的追溯起始時間，絕不可指向正式庫。</para>
    ///
    /// <para>合成資料的形狀（<see cref="PerfSeed"/>）：10 階 BOM，每階 7,000 張工單；每張工單投入上一階 1～2 批與 2～3 批原料、
    /// 產出 1～2 批；上一階的批平均被 1.35 張工單用掉（有的分給 2～3 張）。原料 6,000 批、每批平均被約 30 張工單用到——
    /// 這是「共用原料批」的召回，正向會擴散到很大的範圍，是最壞情況而不是典型情況。另有委外、報廢、同廠調撥、出貨與銷退，
    /// 以及追溯起始時間以前、沒有鍵的歷史異動。</para>
    /// </summary>
    public class LotTracePerformanceRunner(ITestOutputHelper output)
    {
        [Fact]
        public async Task 量測指定資料庫()
        {
            var conn = Environment.GetEnvironmentVariable("LOTTRACE_PERF_CONNECTION");
            if (string.IsNullOrWhiteSpace(conn)) return;

            var csb = new NpgsqlConnectionStringBuilder(conn);
            if (csb.Database is null || !csb.Database.Contains("perf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Refusing to seed/measure database '{csb.Database}': its name must contain 'perf'.");

            var sb = new StringBuilder();
            sb.AppendLine($"# Lot trace performance — {DateTime.Now:yyyy-MM-dd HH:mm}");
            sb.AppendLine();
            sb.AppendLine($"- Database: `{csb.Database}`");
            var seedLog = await PerfSeed.EnsureAsync(conn);
            sb.AppendLine($"- Seed: {seedLog}");
            await using (var c = new NpgsqlConnection(conn))
            {
                await c.OpenAsync();
                await using var cmd = new NpgsqlCommand("""SELECT count(*) FROM "StockMovements" """, c);
                sb.AppendLine($"- StockMovements rows (all plants): {(long)(await cmd.ExecuteScalarAsync())!:N0}");
            }
            sb.AppendLine();

            var counter = new CommandCounter();
            var options = new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(conn).AddInterceptors(counter).Options;
            var cache = new MemoryCache(new MemoryCacheOptions());
            var user = new PerfUser();
            var plants = new PerfPlants();

            async Task<(TraceGraph G, Measure M)> Trace(TraceLotKey start, TraceDirection dir, int? depth)
            {
                await using var db = new ApplicationDbContext(options);
                var svc = new LotTraceService(db, user, plants, new SystemParamService(db, cache));
                counter.Reset();
                var sw = Stopwatch.StartNew();
                var g = await svc.TraceAsync(start.PlantId, start.ProductCode, start.LotNo, dir, depth);
                sw.Stop();
                return (g, new Measure(sw.Elapsed.TotalMilliseconds, counter.Commands, counter.DbMs, g.Nodes.Count, g.Edges.Count, g.Truncated));
            }

            async Task<Measure> Recall(TraceGraph g)
            {
                await using var db = new ApplicationDbContext(options);
                var svc = new LotTraceReportService(db, user, plants);
                counter.Reset();
                var sw = Stopwatch.StartNew();
                var rc = await svc.BuildRecallAsync(g);
                sw.Stop();
                var rows = rc.Shipped.Count + rc.InStock.Count + rc.InProcess.Count + rc.Departed.Count + rc.Other.Count;
                return new Measure(sw.Elapsed.TotalMilliseconds, counter.Commands, counter.DbMs, rows, 0, false);
            }

            // 熱身：連線池、EF 模型建立、查詢編譯（不計入）
            var warm = await PerfSeed.StartsAsync(conn, "L10-%", "IT", 1, consumedOnly: false);
            await Trace(warm[0], TraceDirection.Backward, null);
            await Trace(warm[0], TraceDirection.Forward, null);

            // 正向的起點只挑「已被工單投入」的批：沒被投入的批正向只有自己一個節點，混進來會把中位數拉成輕案例。
            var scenarios = new (string Name, string Like, string Type, TraceDirection Dir, int? Depth, int N, bool Recall, bool Consumed)[]
            {
                ("反向：成品批（第 10 階）→ 原料，深度 20（舊預設）", "L10-%", "IT", TraceDirection.Backward, 20, 30, false, false),
                ("反向：成品批（第 10 階）→ 原料，預設深度 30（走到供應商）", "L10-%", "IT", TraceDirection.Backward, null, 30, false, false),
                ("反向：半成品批（第 5 階）", "L05-%", "IT", TraceDirection.Backward, null, 30, false, false),
                ("正向：第 9 階半成品批（召回）", "L09-%", "IT", TraceDirection.Forward, null, 30, true, true),
                ("正向：第 5 階半成品批（召回）", "L05-%", "IT", TraceDirection.Forward, null, 30, true, true),
                ("正向：第 1 階半成品批（召回，擴散 9 階）", "L01-%", "IT", TraceDirection.Forward, null, 20, true, true),
                ("正向：共用原料批（召回），深度 20（舊預設）", "R%", "PI", TraceDirection.Forward, 20, 10, true, true),
                ("正向：共用原料批（召回），深度 40（最壞情況、不截斷）", "R%", "PI", TraceDirection.Forward, 40, 10, true, true),
            };

            sb.AppendLine("| 情境 | 次數 | 耗時 p50 ms | p95 ms | 最大 ms | 其中 DB ms（p50） | 查詢數（p50） | 節點（p50／最大） | 邊（p50） | 截斷 |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|---:|---:|---:|");
            var recallLines = new List<string>();
            foreach (var s in scenarios)
            {
                var starts = await PerfSeed.StartsAsync(conn, s.Like, s.Type, s.N, s.Consumed);
                var ms = new List<Measure>();
                var rs = new List<Measure>();
                foreach (var st in starts)
                {
                    var (g, m) = await Trace(st, s.Dir, s.Depth);
                    ms.Add(m);
                    if (s.Recall) rs.Add(await Recall(g));
                }
                sb.AppendLine($"| {s.Name} | {ms.Count} | {P(ms, x => x.Ms, 50):F0} | {P(ms, x => x.Ms, 95):F0} | {ms.Max(x => x.Ms):F0} | {P(ms, x => x.DbMs, 50):F0} | {P(ms, x => x.Commands, 50):F0} | {P(ms, x => x.Nodes, 50):F0}／{ms.Max(x => x.Nodes)} | {P(ms, x => x.Edges, 50):F0} | {ms.Count(x => x.Truncated)}/{ms.Count} |");
                if (rs.Count > 0)
                    recallLines.Add($"| {s.Name} | {rs.Count} | {P(rs, x => x.Ms, 50):F0} | {P(rs, x => x.Ms, 95):F0} | {rs.Max(x => x.Ms):F0} | {P(rs, x => x.Commands, 50):F0} | {P(rs, x => x.Nodes, 50):F0}／{rs.Max(x => x.Nodes)} |");
                output.WriteLine($"{s.Name}: done");
            }

            sb.AppendLine();
            sb.AppendLine("召回範圍報表（同一批正向追溯圖，另外計時）：");
            sb.AppendLine();
            sb.AppendLine("| 情境 | 次數 | 耗時 p50 ms | p95 ms | 最大 ms | 查詢數（p50） | 報表列數（p50／最大） |");
            sb.AppendLine("|---|---:|---:|---:|---:|---:|---:|");
            foreach (var l in recallLines) sb.AppendLine(l);

            // 漏填稽核 TRACE_KEY_MISSING（第 5 步：StockMovement 沒有 CreatedAt 索引，耗時併入這裡量）
            sb.AppendLine();
            sb.AppendLine("漏填稽核 `TRACE_KEY_MISSING`（全廠、每日排程的那一次呼叫）：");
            sb.AppendLine();
            sb.AppendLine("| 次數 | 耗時 ms（各次） | 查詢數 | 列出的異常 |");
            sb.AppendLine("|---:|---|---:|---:|");
            var auditMs = new List<double>();
            int auditCmds = 0, findings = 0;
            for (var i = 0; i < 3; i++)
            {
                await using var db = new ApplicationDbContext(options);
                var audit = new DataAuditService(db, new DateTimeService(user));
                counter.Reset();
                var sw = Stopwatch.StartNew();
                var res = await audit.AuditTraceKeyMissingAsync(PerfSeed.Plant);
                sw.Stop();
                auditMs.Add(sw.Elapsed.TotalMilliseconds);
                auditCmds = counter.Commands;
                findings = res.Count;
            }
            sb.AppendLine($"| {auditMs.Count} | {string.Join("、", auditMs.Select(x => x.ToString("F0")))} | {auditCmds} | {findings} |");

            var report = sb.ToString();
            var outPath = Environment.GetEnvironmentVariable("LOTTRACE_PERF_OUT");
            if (!string.IsNullOrWhiteSpace(outPath))
                await File.WriteAllTextAsync(outPath.StartsWith("~/") ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), outPath[2..]) : outPath, report);
            output.WriteLine(report);
        }

        private static double P(List<Measure> xs, Func<Measure, double> f, int pct)
        {
            var v = xs.Select(f).OrderBy(x => x).ToList();
            var idx = (int)Math.Ceiling(pct / 100.0 * v.Count) - 1;
            return v[Math.Clamp(idx, 0, v.Count - 1)];
        }

        private readonly record struct Measure(double Ms, int Commands, double DbMs, int Nodes, int Edges, bool Truncated);

        /// <summary>算查詢次數與資料庫端耗時（每層至多三次批次查詢——D8——在大資料量下是否守住）。</summary>
        private sealed class CommandCounter : DbCommandInterceptor
        {
            private int _commands;
            private long _dbTicks;
            public int Commands => _commands;
            public double DbMs => TimeSpan.FromTicks(Interlocked.Read(ref _dbTicks)).TotalMilliseconds;
            public void Reset() { _commands = 0; Interlocked.Exchange(ref _dbTicks, 0); }

            public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
                DbDataReader result, CancellationToken cancellationToken = default)
            {
                Interlocked.Increment(ref _commands);
                Interlocked.Add(ref _dbTicks, eventData.Duration.Ticks);
                return base.ReaderExecutedAsync(command, eventData, result, cancellationToken);
            }
        }

        private sealed class PerfUser : IUserContext
        {
            public string? PlantId => PerfSeed.Plant;
            public string? TimeZoneId => "Asia/Taipei";
            public string? Language => "zh-TW";
            public string? UserId => "perf";
            public string? ActiveRoleId => null;
            public string? ActiveRolePath => null;
            public IReadOnlyList<string> AllowedPlantIds => new List<string> { PerfSeed.Plant };
        }

        private sealed class PerfPlants : IPlantSwitchService
        {
            public Task<SwitchablePlants> GetSwitchablePlantsAsync(string? userId)
                => Task.FromResult(new SwitchablePlants(new List<Plant> { new() { Id = PerfSeed.Plant } }, RoleIsRestricted: true));
            public Task<PlantSwitchOutcome> TrySwitchAsync(string? userId, string? plantId) => throw new NotSupportedException();
        }
    }

    /// <summary>
    /// 合成資料產生器。固定亂數種子：同一個空庫灌兩次會得到同樣的資料，量測可重現。
    /// 用 binary COPY 寫入；完成後 ANALYZE，讓查詢計畫反映真實的資料分布。
    /// </summary>
    internal static class PerfSeed
    {
        public const string Plant = "PERF1";
        public const int Levels = 10;
        public const int WorkOrdersPerLevel = 7_000;
        public const int RawLots = 6_000;
        public const int HistoryRows = 60_000;
        /// <summary>追溯起始時間改成這一刻；主體資料在它之後、歷史資料在它之前。</summary>
        public static readonly DateTime TraceStart = new(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        private static readonly DateTime MainEnd = new(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc);

        public static async Task<string> EnsureAsync(string conn)
        {
            await using var c = new NpgsqlConnection(conn);
            await c.OpenAsync();
            await using (var check = new NpgsqlCommand("""SELECT count(*) FROM "StockMovements" WHERE "PlantId" = @p""", c))
            {
                check.Parameters.AddWithValue("p", Plant);
                var n = (long)(await check.ExecuteScalarAsync())!;
                if (n > 0) return $"already seeded ({n:N0} rows in {Plant})";
            }

            var sw = Stopwatch.StartNew();
            var rows = Generate(out var wos, out var inventory);

            await using (var tx = await c.BeginTransactionAsync())
            {
                await Exec(c, $"""UPDATE "SystemParams" SET "Value" = '{TraceStart:yyyy-MM-ddTHH:mm:ssZ}' WHERE "Key" = '{ProjectZSystemParamKeys.TraceStartUtc}'""");
                await Exec(c, $"""
                    INSERT INTO "ProductionBatches" ("BatchId","MrpRunId","MrpRunLineSeq","ProductCode","Quantity","Priority","PlannedEndDate","Status","IsPredictedLate","CreatedAt","UpdatedAt","PlantId")
                    VALUES ('PERF-BATCH','PERF',0,'L10-001',0,0,now(),0,false,now(),now(),'{Plant}') ON CONFLICT DO NOTHING
                    """);

                await using (var imp = await c.BeginBinaryImportAsync("""
                    COPY "StockMovements" ("MovementId","TypeCode","TypeCategory","DocNo","DocLineNo","MovementDate","PlantId","ProductCode",
                        "LocationCode","LotNo","UomCode","Qty","StockUomCode","StockQty","Direction","CreatedAt","WorkOrderId","PartnerCode")
                    FROM STDIN (FORMAT BINARY)
                    """))
                {
                    foreach (var r in rows)
                    {
                        await imp.StartRowAsync();
                        await imp.WriteAsync(Guid.NewGuid(), NpgsqlDbType.Uuid);
                        await imp.WriteAsync(r.Type, NpgsqlDbType.Varchar);
                        await imp.WriteAsync(r.Category, NpgsqlDbType.Varchar);
                        await imp.WriteAsync(r.DocNo, NpgsqlDbType.Varchar);
                        await imp.WriteAsync(r.Line, NpgsqlDbType.Integer);
                        await imp.WriteAsync(DateOnly.FromDateTime(r.At), NpgsqlDbType.Date);
                        await imp.WriteAsync(Plant, NpgsqlDbType.Varchar);
                        await imp.WriteAsync(r.Product, NpgsqlDbType.Varchar);
                        await imp.WriteAsync(r.Location, NpgsqlDbType.Varchar);
                        await imp.WriteAsync(r.Lot, NpgsqlDbType.Varchar);
                        await imp.WriteAsync("PCS", NpgsqlDbType.Varchar);
                        await imp.WriteAsync(r.Qty, NpgsqlDbType.Numeric);
                        await imp.WriteAsync("PCS", NpgsqlDbType.Varchar);
                        await imp.WriteAsync(r.Qty, NpgsqlDbType.Numeric);
                        await imp.WriteAsync(r.Direction, NpgsqlDbType.Integer);
                        await imp.WriteAsync(r.At, NpgsqlDbType.TimestampTz);
                        if (r.WorkOrderId is null) await imp.WriteNullAsync(); else await imp.WriteAsync(r.WorkOrderId, NpgsqlDbType.Varchar);
                        if (r.Partner is null) await imp.WriteNullAsync(); else await imp.WriteAsync(r.Partner, NpgsqlDbType.Varchar);
                    }
                    await imp.CompleteAsync();
                }

                await using (var imp = await c.BeginBinaryImportAsync("""
                    COPY "WorkOrders" ("WorkOrderId","ProductionBatchId","ProductCode","RoutingId","Quantity","Status","PlannedStartDate","PlannedEndDate",
                        "CreatedAt","UpdatedAt","Type","IsOutsource","PlantId")
                    FROM STDIN (FORMAT BINARY)
                    """))
                {
                    foreach (var w in wos)
                    {
                        await imp.StartRowAsync();
                        await imp.WriteAsync(w.Id, NpgsqlDbType.Varchar);
                        await imp.WriteAsync("PERF-BATCH", NpgsqlDbType.Varchar);
                        await imp.WriteAsync(w.Product, NpgsqlDbType.Varchar);
                        await imp.WriteAsync("PERF", NpgsqlDbType.Varchar);
                        await imp.WriteAsync(100m, NpgsqlDbType.Numeric);
                        await imp.WriteAsync(w.Status, NpgsqlDbType.Integer);
                        await imp.WriteAsync(w.At, NpgsqlDbType.TimestampTz);
                        await imp.WriteAsync(w.At, NpgsqlDbType.TimestampTz);
                        await imp.WriteAsync(w.At, NpgsqlDbType.TimestampTz);
                        await imp.WriteAsync(w.At, NpgsqlDbType.TimestampTz);
                        await imp.WriteAsync(w.Outsource ? 2 : 0, NpgsqlDbType.Integer);
                        await imp.WriteAsync(w.Outsource, NpgsqlDbType.Boolean);
                        await imp.WriteAsync(Plant, NpgsqlDbType.Varchar);
                    }
                    await imp.CompleteAsync();
                }

                await using (var imp = await c.BeginBinaryImportAsync("""
                    COPY "Inventories" ("PlantId","ProductCode","LocationCode","LotNo","QtyOnHand","QtyReserved","UnitCost","LastUpdatedAt")
                    FROM STDIN (FORMAT BINARY)
                    """))
                {
                    foreach (var i in inventory)
                    {
                        await imp.StartRowAsync();
                        await imp.WriteAsync(Plant, NpgsqlDbType.Varchar);
                        await imp.WriteAsync(i.Product, NpgsqlDbType.Varchar);
                        await imp.WriteAsync(i.Location, NpgsqlDbType.Varchar);
                        await imp.WriteAsync(i.Lot, NpgsqlDbType.Varchar);
                        await imp.WriteAsync(i.Qty, NpgsqlDbType.Numeric);
                        await imp.WriteAsync(0m, NpgsqlDbType.Numeric);
                        await imp.WriteAsync(1m, NpgsqlDbType.Numeric);
                        await imp.WriteAsync(MainEnd, NpgsqlDbType.TimestampTz);
                    }
                    await imp.CompleteAsync();
                }
                await tx.CommitAsync();
            }
            await Exec(c, """ANALYZE "StockMovements"; ANALYZE "WorkOrders"; ANALYZE "Inventories";""");
            return $"seeded {rows.Count:N0} movements, {wos.Count:N0} work orders, {inventory.Count:N0} inventory rows in {sw.Elapsed.TotalSeconds:F0} s";
        }

        /// <summary>起點：依 md5 排序取前 n 個（固定、但不偏向單號小的那一端）。</summary>
        public static async Task<List<TraceLotKey>> StartsAsync(string conn, string productLike, string typeCode, int n, bool consumedOnly)
        {
            await using var c = new NpgsqlConnection(conn);
            await c.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                SELECT DISTINCT s."ProductCode", s."LotNo", md5(s."LotNo") FROM "StockMovements" s
                WHERE s."PlantId" = @p AND s."ProductCode" LIKE @like AND s."TypeCode" = @t AND s."CreatedAt" >= @start AND s."LotNo" <> ''
                  AND (NOT @consumed OR EXISTS (SELECT 1 FROM "StockMovements" i
                       WHERE i."PlantId" = s."PlantId" AND i."ProductCode" = s."ProductCode" AND i."LotNo" = s."LotNo" AND i."TypeCode" IN ('IO', 'OO')))
                ORDER BY md5(s."LotNo") LIMIT @n
                """, c);
            cmd.Parameters.AddWithValue("p", Plant);
            cmd.Parameters.AddWithValue("like", productLike);
            cmd.Parameters.AddWithValue("t", typeCode);
            cmd.Parameters.AddWithValue("start", TraceStart);
            cmd.Parameters.AddWithValue("n", n);
            cmd.Parameters.AddWithValue("consumed", consumedOnly);
            var list = new List<TraceLotKey>();
            await using var r = await cmd.ExecuteReaderAsync();
            while (await r.ReadAsync()) list.Add(new TraceLotKey(Plant, r.GetString(0), r.GetString(1)));
            return list;
        }

        private static async Task Exec(NpgsqlConnection c, string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, c);
            await cmd.ExecuteNonQueryAsync();
        }

        internal sealed record Row(string Type, string Category, string DocNo, int Line, DateTime At, string Product, string Location,
            string Lot, decimal Qty, int Direction, string? WorkOrderId, string? Partner);
        internal sealed record Wo(string Id, string Product, int Status, bool Outsource, DateTime At);
        internal sealed record Inv(string Product, string Location, string Lot, decimal Qty);

        private sealed class Pool
        {
            private readonly List<(string Product, string Lot, int Uses)> _items = new();
            public void Add(string product, string lot, int uses) => _items.Add((product, lot, uses));
            public int Count => _items.Count;
            /// <summary>取一批並用掉一次；用完就移出（交換到尾端刪除，O(1)）。</summary>
            public (string Product, string Lot) Take(Random rng)
            {
                var i = rng.Next(_items.Count);
                var it = _items[i];
                if (it.Uses <= 1) { _items[i] = _items[^1]; _items.RemoveAt(_items.Count - 1); }
                else _items[i] = (it.Product, it.Lot, it.Uses - 1);
                return (it.Product, it.Lot);
            }
            public IEnumerable<(string Product, string Lot)> Remaining => _items.Select(x => (x.Product, x.Lot));
        }

        internal static List<Row> Generate(out List<Wo> wos, out List<Inv> inventory)
        {
            var rng = new Random(20261221);
            var rows = new List<Row>(560_000);
            wos = new List<Wo>(Levels * WorkOrdersPerLevel);
            inventory = new List<Inv>();
            var totalWos = Levels * WorkOrdersPerLevel;
            var span = (MainEnd - TraceStart).TotalSeconds;
            DateTime At(int seq) => TraceStart.AddSeconds(span * seq / (totalWos + 1)).AddSeconds(rng.Next(0, 3600));
            string Supplier() => $"S{rng.Next(1, 201):000}";
            string Customer() => $"C{rng.Next(1, 301):000}";
            int Uses() { var x = rng.NextDouble(); return x < 0.70 ? 1 : x < 0.95 ? 2 : 3; }

            // 原料：收貨（含少數退貨），批號 R{品號}-{序}
            var raw = new List<(string Product, string Lot)>(RawLots);
            for (var i = 1; i <= RawLots; i++)
            {
                var prod = $"R{rng.Next(1, 401):000}";
                var lot = $"{prod}-{i:00000}";
                var at = TraceStart.AddSeconds(span * 0.9 * i / RawLots);
                var sup = Supplier();
                rows.Add(new Row("PI", "Purchase", $"PI-{i:000000}", 1, at, prod, "RM01", lot, 1000m, +1, null, sup));
                if (rng.NextDouble() < 0.03)
                    rows.Add(new Row("PF", "Purchase", $"PF-{i:000000}", 1, at.AddDays(2), prod, "RM01", lot, 20m, -1, null, sup));
                raw.Add((prod, lot));
                if (rng.NextDouble() < 0.3) inventory.Add(new Inv(prod, "RM01", lot, rng.Next(1, 500)));
            }

            var prev = new Pool();
            foreach (var r in raw) prev.Add(r.Product, r.Lot, 3);   // 第 1 階的「上一階」就是原料
            int seq = 0, scrapNo = 0, trNo = 0, shipNo = 0;
            for (var level = 1; level <= Levels; level++)
            {
                var next = new Pool();
                for (var w = 1; w <= WorkOrdersPerLevel; w++)
                {
                    seq++;
                    var wo = $"WO{level:00}-{w:00000}";
                    var product = $"L{level:00}-{rng.Next(1, 41):000}";
                    var at = At(seq);
                    var outsource = rng.NextDouble() < 0.05;
                    var processor = outsource ? Supplier() : null;
                    var x = rng.NextDouble();
                    var status = x < 0.80 ? 4 : x < 0.88 ? 2 : x < 0.94 ? 3 : x < 0.98 ? 1 : 5;
                    wos.Add(new Wo(wo, product, status, outsource, at));

                    // 投入：上一階 1～2 批＋原料 2～3 批
                    var inputs = new List<(string Product, string Lot)>();
                    if (prev.Count > 0) inputs.Add(prev.Take(rng));
                    if (prev.Count > 0 && rng.NextDouble() < 0.30) inputs.Add(prev.Take(rng));
                    var rawCount = rng.Next(2, 4);
                    for (var k = 0; k < rawCount; k++) inputs.Add(raw[rng.Next(raw.Count)]);
                    var line = 0;
                    foreach (var (p, l) in inputs)
                    {
                        line++;
                        var q = rng.Next(10, 101);
                        rows.Add(outsource
                            ? new Row("OO", "Outsource", $"OM-{seq:000000}", line, at, p, "ST01", l, q, -1, wo, processor)
                            : new Row("IO", "Production", $"MI-{seq:000000}", line, at, p, "ST01", l, q, -1, wo, null));
                        if (rng.NextDouble() < 0.10)
                            rows.Add(outsource
                                ? new Row("OR", "Outsource", $"OMR-{seq:000000}", line, at.AddHours(4), p, "ST01", l, Math.Max(1, q / 10), +1, wo, processor)
                                : new Row("IR", "Production", $"MR-{seq:000000}", line, at.AddHours(4), p, "ST01", l, Math.Max(1, q / 10), +1, wo, null));
                    }

                    // 產出：1～2 批（分箱）
                    var outs = rng.NextDouble() < 0.6 ? 1 : 2;
                    for (var j = 1; j <= outs; j++)
                    {
                        var lot = $"{wo}-{j:00}";
                        var done = at.AddHours(8 + j);
                        var q = rng.Next(20, 61);
                        rows.Add(outsource
                            ? new Row("OI", "Purchase", $"OR-{seq:000000}", j, done, product, "FG01", lot, q, +1, wo, processor)
                            : new Row("IT", "Production", wo, j, done, product, "FG01", lot, q, +1, wo, null));
                        var loc = "FG01";
                        if (rng.NextDouble() < 0.02)
                            rows.Add(new Row("IJ", "Scrap", $"SC-{++scrapNo:000000}", 1, done.AddHours(1), product, "FG01", lot, 2m, -1, wo, null));
                        if (rng.NextDouble() < 0.10)
                        {
                            var doc = $"TR-{++trNo:000000}";
                            rows.Add(new Row("WP", "Transfer", doc, 1, done.AddHours(2), product, "FG01", lot, q, -1, null, null));
                            rows.Add(new Row("WI", "Transfer", doc, 1, done.AddHours(2), product, "FG02", lot, q, +1, null, null));
                            loc = "FG02";
                        }
                        if (level < Levels)
                        {
                            next.Add(product, lot, Uses());
                        }
                        else
                        {
                            // 成品：出貨 1～3 次，少數銷退
                            var ships = rng.Next(1, 4);
                            for (var s = 0; s < ships; s++)
                            {
                                var cust = Customer();
                                var sn = ++shipNo;
                                rows.Add(new Row("GS", "Sales", $"GS-{sn:000000}", 1, done.AddDays(1 + s), product, loc, lot, 10m, -1, null, cust));
                                if (rng.NextDouble() < 0.05)
                                    rows.Add(new Row("GR", "Sales", $"SR-{sn:000000}", 1, done.AddDays(5 + s), product, loc, lot, 2m, +1, null, cust));
                            }
                            if (rng.NextDouble() < 0.2) inventory.Add(new Inv(product, loc, lot, rng.Next(1, 30)));
                        }
                    }
                }
                foreach (var (p, l) in next.Remaining) inventory.Add(new Inv(p, "FG01", l, rng.Next(1, 60)));
                prev = next;
            }

            // 追溯起始時間以前的歷史：同樣的品號、不同的批，沒有鍵（不回填）
            string[] histTypes = { "IO", "IT", "GS", "PI" };
            string[] histCats  = { "Production", "Production", "Sales", "Purchase" };
            for (var h = 1; h <= HistoryRows; h++)
            {
                var t = rng.Next(histTypes.Length);
                var prod = t == 3 ? $"R{rng.Next(1, 401):000}" : $"L{rng.Next(1, Levels + 1):00}-{rng.Next(1, 41):000}";
                var at = TraceStart.AddDays(-rng.Next(1, 365)).AddSeconds(rng.Next(0, 86400));
                rows.Add(new Row(histTypes[t], histCats[t], $"H{t}-{h:000000}", 1, at, prod, "ST01", $"H-{h / 4:000000}", rng.Next(1, 100),
                    t is 1 or 3 ? +1 : -1, null, null));
            }
            return rows;
        }
    }
}
