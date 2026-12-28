using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.QA.Contracts;
using SmartFactory.MES.Modules.QA.Services;
using SmartFactory.MES.Services;
using SmartFactory.MES.Services.Security;
using Xunit;

namespace SmartFactory.MES.IntegrationTests.Flows
{
    /// <summary>
    /// 外部服務全斷時，業務流程照常完成（C7 D2）。
    ///
    /// <para>本系統每一個對外連線點都是輔助功能（<c>deploy/outbound-connections.md</c>）。
    /// 這組測試把它們全部換成「連線失敗」：</para>
    /// <list type="bullet">
    ///   <item><b>經 IHttpClientFactory 的所有 client</b>（推論、資安警示 webhook、授權相關的 typed client，
    ///   以及日後任何新增的）——以 <c>ConfigureAll</c> 把主處理常式換成一律擲出連線失敗。
    ///   日後有人讓過帳依賴某個對外呼叫（例如線上抓匯率）而走 IHttpClientFactory，
    ///   繼承來的 P2P 流程就會紅。</item>
    ///   <item><b>推播</b>：它的 HttpClient 不經 factory（為了 SSRF 防護自己建 SocketsHttpHandler），
    ///   改用測試用建構子注入同一種失敗處理常式。</item>
    /// </list>
    /// <para>不用 IHttpClientFactory 而自己 <c>new HttpClient</c> 的新連線點，R45 會要求登錄；
    /// 登錄時請一併確認它在這裡也被切斷。授權連線的斷線行為依授權文件，不在本測試範圍（C7 D2）。</para>
    ///
    /// <para><b>防止測試變成空轉</b>：<see cref="斷線確實生效_推論推播資安警示都被攔下且不影響呼叫端"/>
    /// 斷言三個連線點真的打到了失敗處理常式——只看「流程有完成」的話，
    /// 推播因為沒有訂閱、警示因為沒設網址而根本沒送，測試照樣綠，卻什麼也沒證明。</para>
    /// </summary>
    [Collection("Integration")]
    public class ExternalOutageFlowTests : P2PFlowTests, IClassFixture<ExternalOutageFactory>
    {
        protected override string Plant => "ZZOUTAGE";

        public ExternalOutageFlowTests(ExternalOutageFactory factory) : base(factory) { }

        // 繼承：P2PFlowTests.PurchaseToPayment_FullChain_KeepsInventoryApAndGlConsistent
        //       —— 採購→進貨→應付→付款→總帳，在全斷的主機上照跑一次。

        [Fact]
        public async Task 斷線確實生效_推論推播資安警示都被攔下且不影響呼叫端()
        {
            var before = OutageHandler.Snapshot();
            string adminId;
            string subscriptionId;
            const string docId = "ZZOUTAGE-DOC-1";
            const string docType = "ZZOUTAGE";
            string? templateId = null;

            using (var scope = NewScope(out var db))
            {
                adminId = await db.Users.IgnoreQueryFilters().Where(u => u.UserName == "admin").Select(u => u.Id).SingleAsync();
                var sub = ExternalOutageFactory.NewSubscription(adminId);
                subscriptionId = sub.Id;
                db.PushSubscriptions.Add(sub);

                var template = new ApprovalTemplate { Name = "ZZOUTAGE 一層簽核", TargetDocumentType = docType };
                template.Steps.Add(new ApprovalStep
                {
                    TemplateId = template.Id, Sequence = 1,
                    ApproverType = ApproverType.User, TargetUserId = adminId,
                });
                db.ApprovalTemplates.Add(template);
                await db.SaveChangesAsync();
                templateId = template.Id;
            }

            try
            {
                // ① 推播：送審會推播給簽核者。推播失敗不得影響送審。
                using (var scope = NewScope(out _))
                {
                    var request = await Svc<IApprovalService>(scope).SubmitForApproval(docId, docType, templateId!, adminId);
                    Assert.Equal(ApprovalStatus.Pending, request.Status);
                }

                // ② 資安警示 webhook：失敗只記 Debug，不往外拋。
                using (var scope = NewScope(out _))
                    await Svc<ISecurityAlertService>(scope).RaiseAsync("zz-outage-test", "C7 D2", "203.0.113.7");

                // ③ 推論：AI 功能會明確失敗（OllamaException），這是預期——業務不依賴它。
                using (var scope = NewScope(out _))
                    await Assert.ThrowsAnyAsync<Exception>(() =>
                        Svc<IEmbeddingClient>(scope).EmbedAsync(["outage"], EmbeddingKind.Query));

                var after = OutageHandler.Snapshot();
                int Hits(string host) => after.GetValueOrDefault(host) - before.GetValueOrDefault(host);
                Assert.True(Hits("fcm.googleapis.com") >= 1, "推播沒有打到失敗處理常式——測試可能在空轉（沒訂閱、VAPID 無效或沒走注入的 client）");
                Assert.True(Hits(ExternalOutageFactory.AlertHost) >= 1, "資安警示 webhook 沒有打到失敗處理常式");
                Assert.True(Hits("localhost") + Hits("127.0.0.1") >= 1, "推論沒有打到失敗處理常式");
            }
            finally
            {
                using var scope = NewScope(out var db);
                await db.PushSubscriptions.Where(s => s.Id == subscriptionId).ExecuteDeleteAsync();
                var reqIds = db.ApprovalRequests.IgnoreQueryFilters().Where(r => r.DocumentId == docId).Select(r => r.Id);
                await db.ApprovalLogs.IgnoreQueryFilters().Where(h => reqIds.Contains(h.RequestId)).ExecuteDeleteAsync();
                await db.ApprovalRequests.IgnoreQueryFilters().Where(r => r.DocumentId == docId).ExecuteDeleteAsync();
                await db.ApprovalSteps.IgnoreQueryFilters().Where(s => s.TemplateId == templateId).ExecuteDeleteAsync();
                await db.ApprovalTemplates.IgnoreQueryFilters().Where(t => t.Id == templateId).ExecuteDeleteAsync();
            }
        }
    }

    /// <summary>所有對外 HTTP 一律連線失敗的主機。設定只套在這個測試主機上。</summary>
    public class ExternalOutageFactory : TestWebApplicationFactory
    {
        public const string AlertHost = "alerts.outage.invalid";

        private static readonly ECDsa Vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>
            {
                // 推播要真的走到送出那一步，VAPID 必須有效（否則服務記一筆警告就返回，根本不連線）
                ["WebPush:VapidSubject"]    = "mailto:outage@example.invalid",
                ["WebPush:VapidPublicKey"]  = Base64Url(PublicKey(Vapid)),
                ["WebPush:VapidPrivateKey"] = Base64Url(Vapid.ExportParameters(true).D!),
                ["Security:AlertWebhookUrl"] = $"https://{AlertHost}/hook",
                // 推論要真的走到送出那一步，模型名稱必須有設定（否則 OllamaClient 送出前就擲例外）。用允許列。
                ["Features:QaAssistant:ChatModel"]      = "gemma4:latest",
                ["Features:QaAssistant:EmbeddingModel"] = "snowflake-arctic-embed2",
            }));
            builder.ConfigureTestServices(services =>
            {
                // 不要多一個寫手冊索引的背景服務：它與共用主機寫同一個測試庫，防併行的 semaphore 只在同一個
                // DI 容器內有效，兩個主機同時「先刪再插」曾撞出 23505（理由同 TestWebApplicationFactory 的
                // ExtractManifestDir 註解）。本測試要的只是推論 client 被切斷，不需要索引；
                // 少了背景嵌入，斷路器也不會在測試送出推論前先被打開。
                foreach (var d in services.Where(d => d.ServiceType == typeof(IHostedService)
                                                   && d.ImplementationType == typeof(DocIndexBackgroundService)).ToList())
                    services.Remove(d);

                // 每次建處理常式鏈都給新的實例：factory 會在輪替時 Dispose 舊的主處理常式。
                services.ConfigureAll<HttpClientFactoryOptions>(o =>
                    o.HttpMessageHandlerBuilderActions.Add(b => b.PrimaryHandler = new OutageHandler()));

                services.AddScoped<IPushNotificationService>(sp => new PushNotificationService(
                    sp.GetRequiredService<ApplicationDbContext>(),
                    sp.GetRequiredService<IConfiguration>(),
                    sp.GetRequiredService<ILogger<PushNotificationService>>(),
                    new HttpClient(new OutageHandler())));
            });
        }

        /// <summary>一筆格式有效的推播訂閱（加密要用到收件端的 P-256 公鑰與 auth secret）。端點在預設允許的推播網域。</summary>
        public static PushSubscriptionRecord NewSubscription(string userId)
        {
            using var receiver = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
            return new PushSubscriptionRecord
            {
                UserId = userId,
                Endpoint = $"https://fcm.googleapis.com/fcm/send/zz-outage-{Guid.NewGuid():N}",
                P256dhKey = Base64Url(PublicKey(receiver)),
                AuthKey = Base64Url(RandomNumberGenerator.GetBytes(16)),
            };
        }

        private static byte[] PublicKey(ECAlgorithm key)
        {
            var p = key.ExportParameters(false);
            return [0x04, .. p.Q.X!, .. p.Q.Y!];
        }

        private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>一律擲出連線失敗，並依目標主機計數（證明確實被攔下）。</summary>
    public sealed class OutageHandler : HttpMessageHandler
    {
        private static readonly ConcurrentDictionary<string, int> Hits = new();

        public static IReadOnlyDictionary<string, int> Snapshot() => new Dictionary<string, int>(Hits);

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Hits.AddOrUpdate(request.RequestUri?.Host ?? "(none)", 1, (_, n) => n + 1);
            throw new HttpRequestException("C7 D2 simulated outage", new SocketException((int)SocketError.ConnectionRefused));
        }
    }
}
