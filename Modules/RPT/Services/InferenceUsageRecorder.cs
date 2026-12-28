using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using SmartFactory.MES.Data;
using SmartFactory.MES.Modules.RPT.Models;
using SmartFactory.MES.Services;
using SmartFactory.MES.Services.Ai;

namespace SmartFactory.MES.Modules.RPT.Services
{
    /// <summary>
    /// 推論用量記錄器（B6 D1–D3、D5）。推論出口每次呼叫結束（含失敗與取消）後交一筆給它。
    ///
    /// <para><b>放在 RPT 模組</b>：QA 模組只在 Q&amp;A 開啟時註冊，而日後的語音（B4）可以單獨開啟；
    /// 記錄器與紀錄表要放在一定會註冊的地方。</para>
    ///
    /// <para><b>功能歸屬自動判定</b>（D3）：背景範圍（<see cref="InferenceUsageScope"/>）優先，其次是目前 HTTP 請求的
    /// 控制器與動作，兩者都沒有時記為 <see cref="UnattributedFeature"/>——那只會出現在程式漏接的地方，報表單獨列出。
    /// 呼叫端不傳任何東西：讓呼叫端自己傳，漏傳就是一筆沒有歸屬的紀錄。</para>
    ///
    /// <para><b>不擲例外、自己限時 2 秒、不用請求的取消權杖</b>（介面契約）。Singleton：每次寫入開自己的 scope。</para>
    /// </summary>
    public sealed class InferenceUsageRecorder : IInferenceUsageRecorder
    {
        /// <summary>沒有背景範圍、也沒有 HTTP 端點時的功能鍵。</summary>
        public const string UnattributedFeature = "Unattributed";

        /// <summary>寫入上限。計量是附帶的：寧可漏一筆，也不讓提問多等。</summary>
        public static readonly TimeSpan WriteTimeout = TimeSpan.FromSeconds(2);

        private readonly IServiceScopeFactory _scopes;
        private readonly IHttpContextAccessor _http;
        private readonly ILogger<InferenceUsageRecorder> _log;

        public InferenceUsageRecorder(IServiceScopeFactory scopes, IHttpContextAccessor http,
                                      ILogger<InferenceUsageRecorder> log)
        {
            _scopes = scopes;
            _http = http;
            _log = log;
        }

        public async Task RecordAsync(InferenceUsageEntry entry)
        {
            try
            {
                var row = BuildRow(entry, _http.HttpContext);

                // 刻意不用請求的取消權杖：使用者取消時它已經觸發，「取消」那一筆會正好寫不進去（D5）。
                using var cts = new CancellationTokenSource(WriteTimeout);
                using var scope = _scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
                await InsertAsync(db, row, cts.Token);
            }
            catch (Exception ex)
            {
                _log.LogWarning(ex, "推論用量紀錄寫入失敗（不影響推論結果）：{Stage} {Outcome}", entry.Stage, entry.Outcome);
            }
        }

        /// <summary>把出口量到的數字補上情境（廠別、使用者、功能、關聯鍵），截到欄位長度。</summary>
        internal static InferenceUsageRecord BuildRow(InferenceUsageEntry e, HttpContext? http)
        {
            var jobFeature = InferenceUsageScope.CurrentFeature;
            var user = http?.User;
            var authenticated = user?.Identity?.IsAuthenticated == true;

            return new InferenceUsageRecord
            {
                StartedAt = DateTime.SpecifyKind(e.StartedAtUtc, DateTimeKind.Utc),
                PlantId = Clip(jobFeature is null && authenticated ? PlantOf(http!) : null, 10),
                UserId = Clip(jobFeature is null && authenticated ? user!.FindFirstValue(ClaimTypes.NameIdentifier) : null, 450),
                Feature = Clip(ResolveFeature(http), 100) ?? UnattributedFeature,
                Stage = Clip(e.Stage, 20) ?? "",
                CorrelationKey = Clip(jobFeature is not null ? InferenceUsageScope.CurrentCorrelation : http?.TraceIdentifier, 64),
                Lane = Clip(e.Lane, 12) ?? "",
                Host = Clip(e.Host, 200) ?? "",
                Model = Clip(e.Model, 100),
                Outcome = Clip(e.Outcome, 16) ?? "",
                ErrorCategory = Clip(e.ErrorCategory, 24),
                WaitMs = e.WaitMs,
                SlotMs = e.SlotMs,
                LoadMs = e.LoadMs,
                PromptEvalMs = e.PromptEvalMs,
                EvalMs = e.EvalMs,
                ServerTotalMs = e.ServerTotalMs,
                PromptTokens = e.PromptTokens,
                EvalTokens = e.EvalTokens,
                InputCount = e.InputCount,
                Incomplete = e.Incomplete,
            };
        }

        /// <summary>
        /// 功能鍵。背景範圍優先：它是工作自己明講的，比「剛好在哪個請求裡」更精確。
        /// 端點取控制器與動作（<c>QaAssistant.AskStream</c>）——端點改名會產生新的鍵，歷史資料不改寫（D3）。
        /// </summary>
        internal static string ResolveFeature(HttpContext? http)
        {
            if (InferenceUsageScope.CurrentFeature is { } job) return job;
            return FeatureOf(http?.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>())
                   ?? UnattributedFeature;
        }

        /// <summary>控制器動作的功能鍵；一致性規則與報表的對照表都用這一支，不另寫一份。</summary>
        public static string? FeatureOf(ControllerActionDescriptor? action) =>
            action is null ? null : $"{action.ControllerName}.{action.ActionName}";

        /// <summary>
        /// 廠別取請求自己的 <see cref="IUserContext"/>（這個請求早就載入過，不會多查一次）。
        /// 取不到不是錯誤——計量不能因為廠別解不出來就整筆丟掉。
        /// </summary>
        private static string? PlantOf(HttpContext http)
        {
            try
            {
                return http.RequestServices?.GetService<IUserContext>()?.PlantId;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                return null;
            }
        }

        private static string? Clip(string? s, int max) =>
            string.IsNullOrEmpty(s) ? null : (s.Length <= max ? s : s[..max]);

        private static readonly string[] Columns =
        {
            "StartedAt", "PlantId", "UserId", "Feature", "Stage", "CorrelationKey", "Lane", "Host", "Model", "Outcome",
            "ErrorCategory", "WaitMs", "SlotMs", "LoadMs", "PromptEvalMs", "EvalMs", "ServerTotalMs", "PromptTokens",
            "EvalTokens", "InputCount", "Incomplete",
        };

        // 型別逐欄指定：NULL 參數不指定型別時 PostgreSQL 會推成 text，寫進 integer 欄位就失敗（同現場遙測的教訓）。
        private static readonly NpgsqlDbType[] Types =
        {
            NpgsqlDbType.TimestampTz, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar,
            NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar, NpgsqlDbType.Varchar,
            NpgsqlDbType.Varchar, NpgsqlDbType.Integer, NpgsqlDbType.Integer, NpgsqlDbType.Integer, NpgsqlDbType.Integer,
            NpgsqlDbType.Integer, NpgsqlDbType.Integer, NpgsqlDbType.Integer, NpgsqlDbType.Integer, NpgsqlDbType.Integer,
            NpgsqlDbType.Boolean,
        };

        private static readonly string InsertSql =
            "INSERT INTO \"InferenceUsageRecords\" (" + string.Join(',', Columns.Select(c => $"\"{c}\"")) + ") VALUES (" +
            string.Join(',', Columns.Select((_, i) => $"@p{i}")) + ")";

        /// <summary>
        /// 參數化 INSERT。不經 SaveChanges：那條路上的稽核攔截器會替每一筆記一筆 AuditLog。
        /// 仍走 EF 的命令管線，授權唯讀等命令攔截器照樣生效。
        /// </summary>
        internal static async Task InsertAsync(ApplicationDbContext db, InferenceUsageRecord r, CancellationToken ct)
        {
            object?[] values =
            {
                r.StartedAt, r.PlantId, r.UserId, r.Feature, r.Stage, r.CorrelationKey, r.Lane, r.Host, r.Model, r.Outcome,
                r.ErrorCategory, r.WaitMs, r.SlotMs, r.LoadMs, r.PromptEvalMs, r.EvalMs, r.ServerTotalMs, r.PromptTokens,
                r.EvalTokens, r.InputCount, r.Incomplete,
            };
            var ps = values.Select((v, i) => new NpgsqlParameter($"p{i}", Types[i]) { Value = v ?? DBNull.Value }).ToArray();
            await db.Database.ExecuteSqlRawAsync(InsertSql, ps, ct);
        }
    }
}
