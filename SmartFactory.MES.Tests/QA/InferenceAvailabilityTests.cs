using System.Net;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFactory.MES.Modules.QA.Contracts;
using SmartFactory.MES.Modules.QA.Services;
using Xunit;

namespace SmartFactory.MES.Tests.QA;

/// <summary>
/// 推論服務斷路器與查詢嵌入時限（2026-11-20）。
///
/// <para>要擋的失敗：Ollama 活著卻不回應時，每一次呼叫都等滿 180 秒才失敗——
/// 實測單題 544 秒（排在背景補嵌入後＋查詢嵌入 180 秒＋生成 180 秒），使用者只看到轉圈。</para>
/// </summary>
public class InferenceAvailabilityTests
{
    private const string Url = "http://127.0.0.1:11435";

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 11, 20, 6, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    /// <summary>可控的假端點；<c>Calls</c> 用來證明「斷路器開著時根本沒送出去」。</summary>
    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _respond;
        public FakeHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> respond) => _respond = respond;
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            return _respond(request, ct);
        }
    }

    private sealed class FakeFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public FakeFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) =>
            new(_handler, disposeHandler: false) { BaseAddress = new Uri(Url) };
    }

    private static IConfiguration Config(params (string Key, string Value)[] extra)
    {
        var settings = new Dictionary<string, string?>
        {
            [OllamaClient.UrlKey] = Url,
            [OllamaClient.ChatModelKey] = "gemma4",
            [OllamaClient.EmbeddingModelKey] = "snowflake-arctic-embed2",
            [InferenceGate.MaxConcurrentKey] = "1",
        };
        foreach (var (k, v) in extra) settings[k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
    }

    private static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK) =>
        new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private const string ChatOk = """
        { "model": "gemma4:latest", "message": { "role": "assistant", "content": "答" },
          "done": true, "done_reason": "stop" }
        """;

    private const string EmbedOk = """{ "embeddings": [[0.1, 0.2, 0.3]] }""";

    private static Task<HttpResponseMessage> Refused(HttpRequestMessage _, CancellationToken __) =>
        throw new HttpRequestException("Connection refused");

    /// <summary>接受請求、永遠不回應（只等取消）——模擬「活著但卡住」。</summary>
    private static async Task<HttpResponseMessage> Hang(HttpRequestMessage _, CancellationToken ct)
    {
        await Task.Delay(Timeout.Infinite, ct);
        throw new InvalidOperationException("不會到這裡");
    }

    private static (OllamaClient Client, InferenceAvailability Availability, InferenceGate Gate) Build(
        FakeHandler handler, ManualClock? clock = null, params (string Key, string Value)[] extra)
    {
        var config = Config(extra);
        var availability = new InferenceAvailability(config, clock: clock ?? new ManualClock());
        var gate = new InferenceGate(config);
        var client = new OllamaClient(new FakeFactory(handler), config, NullLogger<OllamaClient>.Instance,
                                      gate, availability);
        return (client, availability, gate);
    }

    // ── 斷路器本身 ──────────────────────────────────────────────────────────

    [Fact]
    public void 故障後冷卻期內是開的_過了冷卻期自動關閉()
    {
        var clock = new ManualClock();
        var a = new InferenceAvailability(Config((InferenceAvailability.CooldownSecondsKey, "60")), clock: clock);

        Assert.False(a.TryGetOutage(out _));

        a.ReportTransportFailure("逾時");
        Assert.True(a.TryGetOutage(out var o));
        Assert.Equal("逾時", o.Reason);

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.True(a.TryGetOutage(out _));

        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(a.TryGetOutage(out _));   // 冷卻期過了：下一個請求就是試探
    }

    [Fact]
    public void 收到回應就立即解除_不必等冷卻期()
    {
        var a = new InferenceAvailability(Config(), clock: new ManualClock());
        a.ReportTransportFailure("連不上");

        a.ReportReachable();

        Assert.False(a.TryGetOutage(out _));
    }

    // ── 接在 OllamaClient 上 ───────────────────────────────────────────────

    [Fact]
    public async Task 連不上之後_冷卻期內的提問直接失敗而且根本沒送出()
    {
        var handler = new FakeHandler(Refused);
        var (client, availability, _) = Build(handler);

        var first = await Assert.ThrowsAsync<OllamaException>(() => client.ChatAsync("s", "u"));
        Assert.IsNotType<InferenceUnavailableException>(first);
        Assert.True(availability.TryGetOutage(out _));
        Assert.Equal(1, handler.Calls);

        await Assert.ThrowsAsync<InferenceUnavailableException>(() => client.ChatAsync("s", "u"));
        await Assert.ThrowsAsync<InferenceUnavailableException>(
            () => client.EmbedAsync(new[] { "q" }, EmbeddingKind.Query));
        await Assert.ThrowsAsync<InferenceUnavailableException>(async () =>
        {
            await foreach (var _ in client.ChatStreamAsync("s", "u")) { }
        });

        Assert.Equal(1, handler.Calls);   // 後面三次一個都沒送出去
    }

    [Fact]
    public async Task 錯誤狀態碼代表服務有回應_不開斷路器()
    {
        // 404＝模型沒拉。那是組態問題；擋住後續請求只會讓「修好組態」之後還要白等一個冷卻期。
        var handler = new FakeHandler((_, _) => Task.FromResult(
            Json("""{ "error": "model \"gemma4\" not found, try pulling it first" }""", HttpStatusCode.NotFound)));
        var (client, availability, _) = Build(handler);

        await Assert.ThrowsAsync<OllamaException>(() => client.ChatAsync("s", "u"));

        Assert.False(availability.TryGetOutage(out _));
    }

    [Fact]
    public async Task 冷卻期過後的第一個請求是試探_成功就恢復()
    {
        var clock = new ManualClock();
        var up = false;
        var handler = new FakeHandler((_, ct) => up ? Task.FromResult(Json(ChatOk)) : Refused(null!, ct));
        var (client, availability, _) = Build(handler, clock);

        await Assert.ThrowsAsync<OllamaException>(() => client.ChatAsync("s", "u"));
        up = true;
        clock.Advance(TimeSpan.FromSeconds(InferenceAvailability.DefaultCooldownSeconds + 1));

        var answer = await client.ChatAsync("s", "u");

        Assert.Equal("答", answer.Text);
        Assert.False(availability.TryGetOutage(out _));
    }

    [Fact]
    public async Task 健康檢查連得上就解除_服務修好後重新整理頁面即可()
    {
        var handler = new FakeHandler((req, _) => Task.FromResult(req.RequestUri!.AbsolutePath switch
        {
            "/api/version" => Json("""{ "version": "0.32.14" }"""),
            _ => Json("""{ "models": [ { "name": "gemma4:latest" } ] }"""),
        }));
        var (client, availability, _) = Build(handler);
        availability.ReportTransportFailure("剛剛逾時");

        await client.CheckAsync();

        Assert.False(availability.TryGetOutage(out _));
    }

    [Fact]
    public async Task 健康檢查連不上就開斷路器()
    {
        var (client, availability, _) = Build(new FakeHandler(Refused));

        var health = await client.CheckAsync();

        Assert.False(health.Reachable);
        Assert.True(availability.TryGetOutage(out _));
    }

    [Fact]
    public async Task 排隊期間別人發現服務掛了_拿到名額後不再去等一輪逾時()
    {
        var handler = new FakeHandler((_, _) => Task.FromResult(Json(ChatOk)));
        var (client, availability, gate) = Build(handler);

        var held = await gate.EnterAsync(InferenceLane.Background);   // 名額被一個卡住的請求占著
        var waiting = client.ChatAsync("s", "u");
        await Task.Delay(50);
        Assert.False(waiting.IsCompleted);

        availability.ReportTransportFailure("前一個請求逾時");   // 占著名額的那一個逾時了
        held.Dispose();

        await Assert.ThrowsAsync<InferenceUnavailableException>(() => waiting);
        Assert.Equal(0, handler.Calls);
    }

    // ── 查詢嵌入時限 ────────────────────────────────────────────────────────

    [Fact]
    public async Task 查詢嵌入卡在HTTP_時限到就失敗並開斷路器()
    {
        var handler = new FakeHandler(Hang);
        var (client, availability, _) = Build(handler, null, (OllamaClient.QueryEmbedTimeoutSecondsKey, "1"));

        var started = DateTime.UtcNow;
        var ex = await Assert.ThrowsAsync<OllamaException>(
            () => client.EmbedAsync(new[] { "q" }, EmbeddingKind.Query));

        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10), "應在查詢時限附近失敗，不是等 HttpClient 的 180 秒");
        Assert.Contains("1 秒", ex.Message);
        Assert.True(availability.TryGetOutage(out _));
    }

    [Fact]
    public async Task 查詢嵌入卡在排隊_時限到就失敗但不開斷路器()
    {
        // 名額被占著不代表服務壞了（可能只是有人在生成長答案）。
        var handler = new FakeHandler((_, _) => Task.FromResult(Json(EmbedOk)));
        var (client, availability, gate) = Build(handler, null, (OllamaClient.QueryEmbedTimeoutSecondsKey, "1"));
        using var held = await gate.EnterAsync(InferenceLane.Background);

        // 2026-12-23（B6 D1）起擲忙碌例外、帶原因代碼：時限花在排隊上是「忙碌」不是「故障」。
        // 它繼承 OllamaException，查詢嵌入退回純詞彙檢索的那個接住點不受影響。
        var ex = await Assert.ThrowsAsync<InferenceBusyException>(
            () => client.EmbedAsync(new[] { "q" }, EmbeddingKind.Query));

        Assert.Equal(InferenceBusyReason.NoSlotInTime, ex.Reason);
        Assert.IsAssignableFrom<OllamaException>(ex);
        Assert.False(availability.TryGetOutage(out _));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task 文件嵌入不套查詢時限()
    {
        // 背景重建一批 16 段，CPU 上本來就可能超過 15 秒；只有使用者在等的查詢才該縮短。
        var handler = new FakeHandler(async (_, ct) =>
        {
            await Task.Delay(1500, ct);
            return Json(EmbedOk);
        });
        var (client, _, _) = Build(handler, null, (OllamaClient.QueryEmbedTimeoutSecondsKey, "1"));

        var vectors = await client.EmbedAsync(new[] { "p" }, EmbeddingKind.Passage);

        Assert.Single(vectors);
    }

    [Fact]
    public async Task 呼叫端取消不算故障()
    {
        var (client, availability, _) = Build(new FakeHandler(Hang));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ChatAsync("s", "u", cts.Token));

        Assert.False(availability.TryGetOutage(out _));
    }
}
