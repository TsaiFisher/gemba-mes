using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFactory.MES.Modules.QA.Contracts;
using SmartFactory.MES.Modules.QA.Services;
using SmartFactory.MES.Services.Ai;
using Xunit;

namespace SmartFactory.MES.Tests.QA
{
    /// <summary>
    /// 推論計量的出口守門（B6 規格 §6「出口全覆蓋」「失敗路徑」「記錄失敗不影響推論」）。
    ///
    /// <para><b>最重要的一條是「每個出口方法恰好寫一筆」</b>：計量放在出口，就是為了日後新增功能時不會忘了記；
    /// 拿掉任何一個出口的記錄呼叫，這裡至少有一支會紅。失敗路徑每一種都要寫得進去——
    /// 「忙碌拒絕」代表沒被滿足的需求，2026-12-22 以前完全數不到，正是這份計量存在的理由。</para>
    /// </summary>
    public class InferenceUsageMeteringTests
    {
        private const string Url = "http://127.0.0.1:11435";

        private sealed class FakeHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;
            public FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;
            public FakeHandler(Func<HttpResponseMessage> respond) => _respond = (_, _) => Task.FromResult(respond());
            public int Calls { get; private set; }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                Calls++;
                return _respond(request, ct);
            }
        }

        private sealed class FakeFactory : IHttpClientFactory
        {
            private readonly HttpMessageHandler _handler;
            public FakeFactory(HttpMessageHandler handler) => _handler = handler;
            public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false) { BaseAddress = new Uri(Url) };
        }

        private sealed class CapturingRecorder : IInferenceUsageRecorder
        {
            public List<InferenceUsageEntry> Entries { get; } = new();
            public Task RecordAsync(InferenceUsageEntry entry)
            {
                lock (Entries) Entries.Add(entry);
                return Task.CompletedTask;
            }
        }

        private sealed class ThrowingRecorder : IInferenceUsageRecorder
        {
            public Task RecordAsync(InferenceUsageEntry entry) => throw new InvalidOperationException("db down");
        }

        private sealed class HangingRecorder : IInferenceUsageRecorder
        {
            public Task RecordAsync(InferenceUsageEntry entry) => new TaskCompletionSource().Task;
        }

        private sealed class FakeHttp : IHttpContextAccessor
        {
            public HttpContext? HttpContext { get; set; } = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, "alice") }, "test")),
            };
        }

        private static IConfiguration Config(params (string Key, string Value)[] extra)
        {
            var settings = new Dictionary<string, string?>
            {
                [OllamaClient.UrlKey] = Url,
                [OllamaClient.ChatModelKey] = "gemma4",
                [OllamaClient.EmbeddingModelKey] = "snowflake-arctic-embed2",
            };
            foreach (var (k, v) in extra) settings[k] = v;
            return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        }

        private static OllamaClient Build(HttpMessageHandler handler, IInferenceUsageRecorder recorder,
            IInferenceGate? gate = null, IInferenceAvailability? availability = null, IConfiguration? config = null) =>
            new(new FakeFactory(handler), config ?? Config(), NullLogger<OllamaClient>.Instance, gate, availability, recorder);

        private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

        // 奈秒刻意帶零頭：換算要無條件捨去到毫秒，不能四捨五入，也不能誤當成 tick 或微秒。
        private const string Durations = """
            "total_duration": 4100999999, "load_duration": 2500123456,
            "prompt_eval_count": 812, "prompt_eval_duration": 600000001,
            "eval_count": 58, "eval_duration": 1000999999
            """;

        private static string ChatJson(string content, string doneReason = "stop", string extra = "") => $$"""
            { "model": "gemma4:latest",
              "message": { "role": "assistant", "content": {{JsonSerializer.Serialize(content)}} {{extra}} },
              "done": true, "done_reason": "{{doneReason}}", {{Durations}} }
            """;

        private const string EmbedJson = """
            { "model": "snowflake-arctic-embed2:latest", "embeddings": [[0.1, 0.2], [0.3, 0.4]],
              "total_duration": 194000000, "load_duration": 138500000, "prompt_eval_count": 16 }
            """;

        private static void AssertServerDurations(InferenceUsageEntry e)
        {
            Assert.Equal(2500, e.LoadMs);
            Assert.Equal(600, e.PromptEvalMs);
            Assert.Equal(1000, e.EvalMs);
            Assert.Equal(4100, e.ServerTotalMs);
            Assert.Equal(812, e.PromptTokens);
            Assert.Equal(58, e.EvalTokens);
        }

        // ── 出口全覆蓋：每個出口方法恰好寫一筆、欄位正確 ──────────────────────

        [Fact]
        public async Task 生成_完成時恰好寫一筆_三段耗時由奈秒捨去換算成毫秒()
        {
            var rec = new CapturingRecorder();
            var client = Build(new FakeHandler(() => Json(ChatJson("答案"))), rec);

            var answer = await client.ChatAsync("sys", "問題");

            Assert.Equal("答案", answer.Text);
            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceStage.Chat, InferenceUsageLane.Interactive, InferenceOutcome.Completed, (string?)null),
                         (e.Stage, e.Lane, e.Outcome, e.ErrorCategory));
            Assert.Equal("gemma4:latest", e.Model);        // 取回應裡的名稱，不是組態寫的 gemma4
            Assert.Equal(Url, e.Host);
            AssertServerDurations(e);
            Assert.NotNull(e.WaitMs);
            Assert.NotNull(e.SlotMs);
            Assert.Null(e.InputCount);
            Assert.False(e.Incomplete);
            Assert.True(e.StartedAtUtc.Kind == DateTimeKind.Utc && e.StartedAtUtc <= DateTime.UtcNow);
        }

        [Fact]
        public async Task 選工具_完成時恰好寫一筆()
        {
            var rec = new CapturingRecorder();
            var json = ChatJson("", extra: """, "tool_calls": [ { "function": { "name": "sales_by_month", "arguments": {} } } ]""");
            var client = Build(new FakeHandler(() => Json(json)), rec);

            var answer = await client.ChatWithToolsAsync("sys", "上月營收",
                new[] { new QaToolDefinition("sales_by_month", "d", new Dictionary<string, QaToolProperty>()) });

            Assert.Single(answer.ToolCalls);
            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceStage.ToolSelect, InferenceOutcome.Completed), (e.Stage, e.Outcome));
            AssertServerDurations(e);
        }

        [Fact]
        public async Task 串流生成_完成時恰好寫一筆_服務端數字取最後一行()
        {
            var rec = new CapturingRecorder();
            var lines = string.Join("\n",
                """{"model":"gemma4:latest","message":{"role":"assistant","content":"答"},"done":false}""",
                """{"model":"gemma4:latest","message":{"role":"assistant","content":"案"},"done":false}""",
                "{" + $$"""
                    "model":"gemma4:latest","message":{"role":"assistant","content":""},"done":true,"done_reason":"stop", {{Durations.ReplaceLineEndings(" ")}}
                    """ + "}") + "\n";
            var client = Build(new FakeHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(lines, Encoding.UTF8, "application/x-ndjson"),
            }), rec);

            var text = new StringBuilder();
            await foreach (var d in client.ChatStreamAsync("sys", "問題")) text.Append(d.Text);

            Assert.Equal("答案", text.ToString());
            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceStage.ChatStream, InferenceOutcome.Completed), (e.Stage, e.Outcome));
            AssertServerDurations(e);
            Assert.False(e.Incomplete);
        }

        [Fact]
        public async Task 查詢嵌入_互動車道_記輸入筆數與嵌入回報的數字()
        {
            var rec = new CapturingRecorder();
            var client = Build(new FakeHandler(() => Json(EmbedJson)), rec);

            await client.EmbedAsync(new[] { "工單", "派工" }, EmbeddingKind.Query);

            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceStage.QueryEmbed, InferenceUsageLane.Interactive, InferenceOutcome.Completed),
                         (e.Stage, e.Lane, e.Outcome));
            Assert.Equal("snowflake-arctic-embed2:latest", e.Model);
            Assert.Equal(2, e.InputCount);
            Assert.Equal((194, 138, 16), (e.ServerTotalMs, e.LoadMs, e.PromptTokens));
            // /api/embed 沒有這兩段（Ollama 0.32.14 實測）；不能填 0，否則看起來像「推論花了 0 毫秒」。
            Assert.Null(e.PromptEvalMs);
            Assert.Null(e.EvalMs);
        }

        [Fact]
        public async Task 索引嵌入_背景車道()
        {
            var rec = new CapturingRecorder();
            var client = Build(new FakeHandler(() => Json(EmbedJson)), rec);

            await client.EmbedAsync(new[] { "a", "b" }, EmbeddingKind.Passage);

            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceStage.IndexEmbed, InferenceUsageLane.Background, InferenceOutcome.Completed),
                         (e.Stage, e.Lane, e.Outcome));
        }

        [Fact]
        public async Task 前置條件不成立沒有送出_不記()
        {
            // 模型沒設定、沒有任何有權限的工具、嵌入沒有輸入：都不是推論，也不是容量問題（組態由健康檢查顯示）。
            var rec = new CapturingRecorder();
            var handler = new FakeHandler(() => Json(ChatJson("x")));
            var noModel = Build(handler, rec, config: Config((OllamaClient.ChatModelKey, "")));

            await Assert.ThrowsAsync<OllamaException>(() => noModel.ChatAsync("s", "u"));
            await Assert.ThrowsAsync<OllamaException>(() =>
                Build(handler, rec).ChatWithToolsAsync("s", "u", Array.Empty<QaToolDefinition>()));
            await Build(handler, rec).EmbedAsync(Array.Empty<string>(), EmbeddingKind.Query);

            Assert.Empty(rec.Entries);
            Assert.Equal(0, handler.Calls);
        }

        // ── 作廢：回應到了但不能用，服務端數字照記（算力花了） ────────────────

        [Fact]
        public async Task 截斷_記作廢且保留服務端數字()
        {
            var rec = new CapturingRecorder();
            var client = Build(new FakeHandler(() => Json(ChatJson("", doneReason: "length"))), rec);

            await Assert.ThrowsAsync<OllamaException>(() => client.ChatAsync("s", "u"));

            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceOutcome.Discarded, "Truncated"), (e.Outcome, e.ErrorCategory));
            AssertServerDurations(e);
        }

        [Fact]
        public async Task 空內容與選工具什麼都沒選_記作廢()
        {
            var rec = new CapturingRecorder();
            var client = Build(new FakeHandler(() => Json(ChatJson("   "))), rec);

            await Assert.ThrowsAsync<OllamaException>(() => client.ChatAsync("s", "u"));
            await Assert.ThrowsAsync<OllamaException>(() => client.ChatWithToolsAsync("s", "u",
                new[] { new QaToolDefinition("t", "d", new Dictionary<string, QaToolProperty>()) }));

            Assert.Equal(2, rec.Entries.Count);
            Assert.All(rec.Entries, e => Assert.Equal((InferenceOutcome.Discarded, "Empty"), (e.Outcome, e.ErrorCategory)));
        }

        [Fact]
        public async Task 嵌入數量不符_記作廢()
        {
            var rec = new CapturingRecorder();
            var client = Build(new FakeHandler(() => Json(EmbedJson)), rec);

            await Assert.ThrowsAsync<OllamaException>(() => client.EmbedAsync(new[] { "only-one" }, EmbeddingKind.Query));

            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceOutcome.Discarded, "EmbedCount", 194), (e.Outcome, e.ErrorCategory, e.ServerTotalMs));
        }

        // ── 忙碌拒絕：三種原因、沒有送出 ──────────────────────────────────────

        [Fact]
        public async Task 忙碌_排隊已滿()
        {
            var rec = new CapturingRecorder();
            var gate = new InferenceGate(Config((InferenceGate.MaxQueueDepthKey, "0")));
            var handler = new FakeHandler(() => Json(ChatJson("x")));
            var client = Build(handler, rec, gate);

            using (await gate.EnterAsync(InferenceLane.Interactive))
            {
                var ex = await Assert.ThrowsAsync<InferenceBusyException>(() => client.ChatAsync("s", "u"));
                Assert.Equal(InferenceBusyReason.QueueFull, ex.Reason);
            }

            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceOutcome.Busy, InferenceBusyCategory.QueueFull), (e.Outcome, e.ErrorCategory));
            Assert.NotNull(e.WaitMs);
            Assert.Null(e.SlotMs);
            Assert.Null(e.ServerTotalMs);
            Assert.False(e.Incomplete);
            Assert.Equal(0, handler.Calls);
        }

        [Fact]
        public async Task 忙碌_本人已有一則在推論()
        {
            var rec = new CapturingRecorder();
            var gate = new InferenceGate(Config(), new FakeHttp());
            var client = Build(new FakeHandler(() => Json(ChatJson("x"))), rec, gate);

            using (await gate.EnterAsync(InferenceLane.Interactive))   // 同一位 alice 的第一則
            {
                var ex = await Assert.ThrowsAsync<InferenceBusyException>(() => client.ChatAsync("s", "u"));
                Assert.Equal(InferenceBusyReason.UserInFlight, ex.Reason);
            }

            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceOutcome.Busy, InferenceBusyCategory.UserInFlight), (e.Outcome, e.ErrorCategory));
        }

        [Fact]
        public async Task 忙碌_時限內排不到名額_是忙碌不是故障_等候時間記到被拒為止()
        {
            var rec = new CapturingRecorder();
            var config = Config((OllamaClient.QueryEmbedTimeoutSecondsKey, "1"));
            var gate = new InferenceGate(config);
            var availability = new InferenceAvailability(config);
            var client = Build(new FakeHandler(() => Json(EmbedJson)), rec, gate, availability, config);

            using (await gate.EnterAsync(InferenceLane.Interactive))
            {
                var ex = await Assert.ThrowsAsync<InferenceBusyException>(() =>
                    client.EmbedAsync(new[] { "a", "b" }, EmbeddingKind.Query));
                Assert.Equal(InferenceBusyReason.NoSlotInTime, ex.Reason);
            }

            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceOutcome.Busy, InferenceBusyCategory.NoSlotInTime), (e.Outcome, e.ErrorCategory));
            Assert.True(e.WaitMs >= 900, $"等候 {e.WaitMs} ms，應接近 1 秒時限");
            Assert.Null(e.SlotMs);
            Assert.False(availability.TryGetOutage(out _), "排不到名額是忙碌，不得通報斷路器");
        }

        // ── 服務中斷、逾時、失敗 ─────────────────────────────────────────────

        [Fact]
        public async Task 服務中斷_斷路器開著_沒有送出也沒有排隊()
        {
            var rec = new CapturingRecorder();
            var availability = new InferenceAvailability(Config());
            availability.ReportTransportFailure("connection refused");
            var handler = new FakeHandler(() => Json(ChatJson("x")));
            var client = Build(handler, rec, availability: availability);

            await Assert.ThrowsAsync<InferenceUnavailableException>(() => client.ChatAsync("s", "u"));
            await Assert.ThrowsAsync<InferenceUnavailableException>(async () =>
            {
                await foreach (var _ in client.ChatStreamAsync("s", "u")) { }
            });

            Assert.Equal(2, rec.Entries.Count);
            Assert.All(rec.Entries, e =>
            {
                Assert.Equal(InferenceOutcome.Unavailable, e.Outcome);
                Assert.Null(e.WaitMs);
                Assert.Null(e.SlotMs);
            });
            Assert.Equal(0, handler.Calls);
        }

        [Fact]
        public async Task 逾時_與呼叫端取消分得開()
        {
            var rec = new CapturingRecorder();
            // HttpClient 逾時在 .NET 是 TaskCanceledException，而呼叫端的權杖沒有觸發。
            var client = Build(new FakeHandler((_, _) => throw new TaskCanceledException("timeout")), rec);

            await Assert.ThrowsAsync<OllamaException>(() => client.ChatAsync("s", "u"));

            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceOutcome.Timeout, (string?)null), (e.Outcome, e.ErrorCategory));
            Assert.NotNull(e.SlotMs);
            Assert.False(e.Incomplete);
        }

        [Fact]
        public async Task 連線失敗_HTTP錯誤_回應無法解析_各記失敗與類別()
        {
            var rec = new CapturingRecorder();
            await Assert.ThrowsAsync<OllamaException>(() =>
                Build(new FakeHandler((_, _) => throw new HttpRequestException("refused")), rec).ChatAsync("s", "u"));
            await Assert.ThrowsAsync<OllamaException>(() =>
                Build(new FakeHandler(() => Json("""{"error":"model not found"}""", HttpStatusCode.NotFound)), rec)
                    .ChatAsync("s", "u"));
            await Assert.ThrowsAnyAsync<Exception>(() =>
                Build(new FakeHandler(() => Json("<html>proxy</html>")), rec).ChatAsync("s", "u"));
            await Assert.ThrowsAsync<OllamaException>(() =>
                Build(new FakeHandler(() => Json("null")), rec).EmbedAsync(new[] { "a" }, EmbeddingKind.Query));

            Assert.Equal(
                new[] { "Connect", "Http404", "Parse", "Parse" },
                rec.Entries.Select(e => e.ErrorCategory).ToArray());
            Assert.All(rec.Entries, e => Assert.Equal(InferenceOutcome.Failed, e.Outcome));
        }

        [Fact]
        public async Task 串流_收不到結束標記_記失敗並標示不完整()
        {
            var rec = new CapturingRecorder();
            var client = Build(new FakeHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"message":{"role":"assistant","content":"半"},"done":false}""" + "\n"),
            }), rec);

            await Assert.ThrowsAsync<OllamaException>(async () =>
            {
                await foreach (var _ in client.ChatStreamAsync("s", "u")) { }
            });

            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceOutcome.Failed, "StreamCut"), (e.Outcome, e.ErrorCategory));
            Assert.True(e.Incomplete);
            Assert.Null(e.ServerTotalMs);
        }

        // ── 取消：一定寫得進去 ──────────────────────────────────────────────

        [Fact]
        public async Task 呼叫端取消_那一筆照樣寫進去_標示不完整()
        {
            var rec = new CapturingRecorder();
            using var cts = new CancellationTokenSource();
            var client = Build(new FakeHandler(async (_, ct) =>
            {
                cts.Cancel();                        // 送出後使用者按了取消
                await Task.Delay(Timeout.Infinite, ct);
                return Json("{}");
            }), rec);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ChatAsync("s", "u", cts.Token));

            var e = Assert.Single(rec.Entries);
            Assert.Equal(InferenceOutcome.Cancelled, e.Outcome);
            Assert.True(e.Incomplete);
            Assert.NotNull(e.SlotMs);
        }

        [Fact]
        public async Task 串流_呼叫端讀到一半就停_記取消並標示不完整()
        {
            var rec = new CapturingRecorder();
            var lines = string.Join("\n",
                """{"message":{"role":"assistant","content":"一"},"done":false}""",
                """{"message":{"role":"assistant","content":"二"},"done":false}""",
                """{"message":{"role":"assistant","content":""},"done":true,"done_reason":"stop","total_duration":1000000}""") + "\n";
            var client = Build(new FakeHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(lines),
            }), rec);

            await foreach (var _ in client.ChatStreamAsync("s", "u")) break;

            var e = Assert.Single(rec.Entries);
            Assert.Equal(InferenceOutcome.Cancelled, e.Outcome);
            Assert.True(e.Incomplete);
            Assert.Null(e.ServerTotalMs);   // 只記應用端時間，不推估
        }

        [Fact]
        public async Task 串流_讀取中取消權杖觸發_記取消()
        {
            var rec = new CapturingRecorder();
            using var cts = new CancellationTokenSource();
            var pipe = new System.IO.Pipelines.Pipe();
            await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes("""{"message":{"role":"assistant","content":"一"},"done":false}""" + "\n"));
            var client = Build(new FakeHandler(() => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(pipe.Reader.AsStream()),
            }), rec);

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            {
                await foreach (var _ in client.ChatStreamAsync("s", "u", cts.Token)) cts.Cancel();
            });

            var e = Assert.Single(rec.Entries);
            Assert.Equal((InferenceOutcome.Cancelled, true), (e.Outcome, e.Incomplete));
            await pipe.Writer.CompleteAsync();
        }

        // ── 記錄失敗不影響推論 ──────────────────────────────────────────────

        [Fact]
        public async Task 記錄器擲例外_推論照常回傳()
        {
            var client = Build(new FakeHandler(() => Json(ChatJson("答案"))), new ThrowingRecorder());

            var answer = await client.ChatAsync("s", "u");

            Assert.Equal("答案", answer.Text);
        }

        [Fact]
        public async Task 記錄器卡住_推論在時限後照常回傳()
        {
            var client = Build(new FakeHandler(() => Json(EmbedJson)), new HangingRecorder());
            var sw = System.Diagnostics.Stopwatch.StartNew();

            var vectors = await client.EmbedAsync(new[] { "a", "b" }, EmbeddingKind.Query);

            Assert.Equal(2, vectors.Count);
            Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"等了 {sw.Elapsed}");
        }

        [Fact]
        public async Task 記錄器擲例外時_原本的失敗照樣往上拋_不被記錄失敗蓋掉()
        {
            var client = Build(new FakeHandler(() => Json(ChatJson("", doneReason: "length"))), new ThrowingRecorder());

            var ex = await Assert.ThrowsAsync<OllamaException>(() => client.ChatAsync("s", "u"));

            Assert.Contains("截斷", ex.Message);
        }

        // ── 其他 ────────────────────────────────────────────────────────────

        [Theory]
        [InlineData("http://user:secret@ollama.lan:11434/some/path", "http://ollama.lan:11434")]
        [InlineData("http://localhost", "http://localhost:80")]
        [InlineData("https://gpu-01:8443/", "https://gpu-01:8443")]
        public void 紀錄裡的推論主機不含帳密與路徑(string configured, string expected) =>
            Assert.Equal(expected, OllamaClient.UsageHostOf(new Uri(configured)));

        [Fact]
        public void 出口交出的紀錄沒有內容欄位()
        {
            // 提問、答案、提示詞、檢索段落、工具參數一律不存（D2）。紀錄的文字欄位只能是這幾個代碼類欄位。
            var strings = typeof(InferenceUsageEntry).GetProperties()
                .Where(p => p.PropertyType == typeof(string))
                .Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();

            Assert.Equal(new[] { "ErrorCategory", "Host", "Lane", "Model", "Outcome", "Stage" }, strings);
        }

        [Fact]
        public async Task 背景範圍_巢狀時內層優先_結束後回到外層()
        {
            Assert.Null(InferenceUsageScope.CurrentFeature);
            using (InferenceUsageScope.BeginJob("Outer"))
            {
                var outerCorrelation = InferenceUsageScope.CurrentCorrelation;
                using (InferenceUsageScope.BeginJob("Inner"))
                {
                    Assert.Equal("Job.Inner", InferenceUsageScope.CurrentFeature);
                    Assert.NotEqual(outerCorrelation, InferenceUsageScope.CurrentCorrelation);
                }
                Assert.Equal("Job.Outer", InferenceUsageScope.CurrentFeature);
                await Task.Yield();   // 跟著 async 流程走
                Assert.Equal(outerCorrelation, InferenceUsageScope.CurrentCorrelation);
            }
            Assert.Null(InferenceUsageScope.CurrentFeature);
        }

        // ── 模型駐留位置（D4，/api/ps）────────────────────────────────────────

        [Fact]
        public async Task 駐留位置_依顯示記憶體佔比判定GPU_CPU_混合()
        {
            const string ps = """
                { "models": [
                  { "name": "gemma4:latest", "model": "gemma4:latest", "size": 9000000000, "size_vram": 9000000000 },
                  { "name": "snowflake-arctic-embed2:latest", "size": 1200000000, "size_vram": 0 },
                  { "name": "gemma3:12b", "size": 10000000000, "size_vram": 6000000000 } ] }
                """;
            HttpRequestMessage? seen = null;
            var handler = new FakeHandler((req, _) => { seen = req; return Task.FromResult(Json(ps)); });
            var rec = new CapturingRecorder();
            var client = Build(handler, rec);

            var list = await client.GetResidencyAsync();

            Assert.Equal(HttpMethod.Get, seen!.Method);
            Assert.Equal("/api/ps", seen.RequestUri!.AbsolutePath);
            Assert.Equal(
                new[] { ("gemma4:latest", ModelPlacement.Gpu), ("snowflake-arctic-embed2:latest", ModelPlacement.Cpu),
                        ("gemma3:12b", ModelPlacement.Mixed) },
                list.Select(m => (m.Model, m.Placement)).ToArray());
            // 不是推論：不計量
            Assert.Empty(rec.Entries);
        }

        [Fact]
        public async Task 駐留位置_沒有載入任何模型回空清單_不經閘門()
        {
            var gate = new InferenceGate(Config((InferenceGate.MaxQueueDepthKey, "0")));
            var client = Build(new FakeHandler(() => Json("""{ "models": [] }""")), new CapturingRecorder(), gate);

            // 名額被佔滿、排隊深度 0：走閘門的話會當場被拒。駐留資訊必須在系統忙碌時照樣答得出來。
            using (await gate.EnterAsync(InferenceLane.Interactive))
                Assert.Empty(await client.GetResidencyAsync());
        }

        [Theory]
        [InlineData(0L, 0L, ModelPlacement.Cpu)]
        [InlineData(0L, 5L, ModelPlacement.Cpu)]     // size 沒回報：不猜成 GPU
        [InlineData(10L, 0L, ModelPlacement.Cpu)]
        [InlineData(10L, 4L, ModelPlacement.Mixed)]
        [InlineData(10L, 10L, ModelPlacement.Gpu)]
        public void 駐留位置_判定邊界(long size, long vram, ModelPlacement expected) =>
            Assert.Equal(expected, new ModelResidency("m", size, vram).Placement);
    }
}
