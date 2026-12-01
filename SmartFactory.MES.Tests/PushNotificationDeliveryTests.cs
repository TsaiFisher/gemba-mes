using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests
{
    /// <summary>
    /// 推播實際送出的請求（2026-11-23 由 WebPush 1.0.11 換成 Lib.Net.Http.WebPush）。
    ///
    /// <para><b>為什麼要有這一支</b>：換推播函式庫最怕的是「送出去了、推播服務也回 201，手機卻解不開」——
    /// 不會有任何錯誤，只是使用者收不到。這裡扮演瀏覽器：用訂閱者自己的私鑰依 RFC 8291（aes128gcm）
    /// 一步一步解開請求本文，解得回原本的 JSON 才算數；VAPID 的 JWT 依 RFC 8292 用伺服器公鑰驗簽、
    /// 檢查 aud／exp／sub。解密與驗簽都只用 .NET 內建密碼學，不借用被測的函式庫。</para>
    ///
    /// <para>另守既有行為：410／404 清掉失效訂閱、單筆失敗不擋後面的人、不在白名單的端點不送、TTL 沿用 4 週。</para>
    /// </summary>
    public class PushNotificationDeliveryTests
    {
        private const string Endpoint = "https://fcm.googleapis.com/fcm/send/e2e-subscription";
        private const string Subject  = "mailto:ops@example.test";

        private readonly ECDsa _vapid = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly ECDiffieHellman _receiver = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] _authSecret = RandomNumberGenerator.GetBytes(16);

        // ── 加密：瀏覽器端解得開 ──────────────────────────────────────────────

        [Fact]
        public async Task 送出的本文用訂閱者私鑰依RFC8291解得回原本的JSON()
        {
            var (svc, _, handler) = Build(HttpStatusCode.Created);

            await svc.SendToUserAsync("U1", "製程警示", "機台 M-01 停機", "/mobile/mfg/x.html");

            var req = Assert.Single(handler.Requests);
            Assert.Equal(HttpMethod.Post, req.Method);
            Assert.Equal(Endpoint, req.Uri);
            Assert.Equal("aes128gcm", req.ContentEncoding);

            using var json = JsonDocument.Parse(DecryptAes128Gcm(req.Body));
            Assert.Equal("製程警示", json.RootElement.GetProperty("title").GetString());
            Assert.Equal("機台 M-01 停機", json.RootElement.GetProperty("body").GetString());
            Assert.Equal("/mobile/mfg/x.html", json.RootElement.GetProperty("url").GetString());
        }

        [Fact]
        public async Task TTL沿用舊套件的四週_裝置離線再上線仍收得到()
        {
            var (svc, _, handler) = Build(HttpStatusCode.Created);

            await svc.SendToUserAsync("U1", "t", "b");

            Assert.Equal(PushNotificationService.TimeToLiveSeconds.ToString(), Assert.Single(handler.Requests).Ttl);
            Assert.Equal(2419200, PushNotificationService.TimeToLiveSeconds);
        }

        // ── VAPID：推播服務驗得過 ─────────────────────────────────────────────

        [Fact]
        public async Task VAPID的JWT以伺服器公鑰驗簽通過_aud是端點來源_exp在24小時內_sub是聯絡信箱()
        {
            var (svc, _, handler) = Build(HttpStatusCode.Created);

            await svc.SendToUserAsync("U1", "t", "b");

            var auth = Assert.Single(handler.Requests).Authorization;
            Assert.NotNull(auth);
            Assert.StartsWith("vapid ", auth);
            var parts = auth!["vapid ".Length..].Split(',').Select(p => p.Trim().Split('=', 2))
                .ToDictionary(p => p[0], p => p[1]);
            Assert.Equal(Base64Url(PublicKey(_vapid)), parts["k"]);

            var jwt = parts["t"].Split('.');
            Assert.Equal(3, jwt.Length);
            using var header = JsonDocument.Parse(FromBase64Url(jwt[0]));
            Assert.Equal("ES256", header.RootElement.GetProperty("alg").GetString());
            Assert.True(_vapid.VerifyData(Encoding.ASCII.GetBytes($"{jwt[0]}.{jwt[1]}"), FromBase64Url(jwt[2]), HashAlgorithmName.SHA256),
                "VAPID 簽章用伺服器公鑰驗不過——推播服務會回 401/403，手機收不到");

            using var claims = JsonDocument.Parse(FromBase64Url(jwt[1]));
            Assert.Equal("https://fcm.googleapis.com", claims.RootElement.GetProperty("aud").GetString());
            Assert.Equal(Subject, claims.RootElement.GetProperty("sub").GetString());
            var exp = DateTimeOffset.FromUnixTimeSeconds(claims.RootElement.GetProperty("exp").GetInt64());
            Assert.InRange(exp, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(24).AddMinutes(1));   // RFC 8292：最長 24 小時
        }

        // ── 回應處理（既有行為）──────────────────────────────────────────────

        [Theory]
        [InlineData(HttpStatusCode.Gone)]
        [InlineData(HttpStatusCode.NotFound)]
        public async Task 推播服務回410或404_清掉失效訂閱(HttpStatusCode status)
        {
            var (svc, db, _) = Build(status);

            await svc.SendToUserAsync("U1", "t", "b");

            Assert.Empty(db.PushSubscriptions);
        }

        [Fact]
        public async Task 推播服務回500_訂閱保留_後面的訂閱照送()
        {
            var (svc, db, handler) = Build(HttpStatusCode.InternalServerError, extraSubscriptions: 1);

            await svc.SendToUserAsync("U1", "t", "b");

            Assert.Equal(2, handler.Requests.Count);
            Assert.Equal(2, db.PushSubscriptions.Count());
        }

        [Fact]
        public async Task 不在白名單的端點_不送出任何請求()
        {
            var (svc, _, handler) = Build(HttpStatusCode.Created, endpoint: "https://evil.example.com/push/1");

            await svc.SendToUserAsync("U1", "t", "b");

            Assert.Empty(handler.Requests);
        }

        // ── VAPID 沒設定 ─────────────────────────────────────────────────────

        [Theory]
        [InlineData(null, null)]
        [InlineData("", "")]
        [InlineData("not-a-key", "also-not")]
        public async Task VAPID金鑰沒設定或格式錯_服務照樣建得起來_不送也不拋例外(string? pub, string? priv)
        {
            // 新函式庫在建構時就驗金鑰；這支服務被多處注入，建構失敗會連帶讓簽核通知等服務解析不出來
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase($"push-novapid-{Guid.NewGuid()}").Options);
            db.PushSubscriptions.Add(new PushSubscriptionRecord
            {
                UserId = "U1", Endpoint = Endpoint, P256dhKey = Base64Url(PublicKey(_receiver)), AuthKey = Base64Url(_authSecret),
            });
            db.SaveChanges();
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WebPush:VapidPublicKey"] = pub, ["WebPush:VapidPrivateKey"] = priv,
            }).Build();
            var handler = new CapturingHandler(HttpStatusCode.Created);

            var svc = new PushNotificationService(db, config, NullLogger<PushNotificationService>.Instance, new HttpClient(handler));
            await svc.SendToUserAsync("U1", "t", "b");

            Assert.Empty(handler.Requests);
            Assert.Single(db.PushSubscriptions);   // 不是訂閱失效，不可清掉
        }

        // ── 建構 ─────────────────────────────────────────────────────────────

        private (PushNotificationService Svc, ApplicationDbContext Db, CapturingHandler Handler) Build(
            HttpStatusCode status, string endpoint = Endpoint, int extraSubscriptions = 0)
        {
            var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
                .UseInMemoryDatabase($"push-delivery-{Guid.NewGuid()}").Options);
            for (var i = 0; i <= extraSubscriptions; i++)
                db.PushSubscriptions.Add(new PushSubscriptionRecord
                {
                    UserId = "U1", Endpoint = i == 0 ? endpoint : $"{endpoint}-{i}",
                    P256dhKey = Base64Url(PublicKey(_receiver)), AuthKey = Base64Url(_authSecret),
                });
            db.SaveChanges();

            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["WebPush:VapidSubject"]    = Subject,
                ["WebPush:VapidPublicKey"]  = Base64Url(PublicKey(_vapid)),
                ["WebPush:VapidPrivateKey"] = Base64Url(_vapid.ExportParameters(true).D!),
            }).Build();

            var handler = new CapturingHandler(status);
            var svc = new PushNotificationService(db, config, NullLogger<PushNotificationService>.Instance, new HttpClient(handler));
            return (svc, db, handler);
        }

        private sealed record Captured(HttpMethod Method, string Uri, string? ContentEncoding, string? Ttl, string? Authorization, byte[] Body);

        private sealed class CapturingHandler(HttpStatusCode status) : HttpMessageHandler
        {
            public readonly List<Captured> Requests = new();
            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            {
                var body = request.Content == null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
                Requests.Add(new Captured(request.Method, request.RequestUri!.ToString(),
                    request.Content?.Headers.ContentEncoding.FirstOrDefault(),
                    request.Headers.TryGetValues("TTL", out var ttl) ? ttl.First() : null,
                    request.Headers.Authorization?.ToString(), body));
                return new HttpResponseMessage(status);
            }
        }

        // ── RFC 8291 解密（扮演瀏覽器，只用 .NET 內建密碼學）────────────────────

        private string DecryptAes128Gcm(byte[] body)
        {
            // 標頭：salt(16) ‖ rs(4) ‖ idlen(1) ‖ keyid(idlen＝伺服器這次的臨時公鑰)
            var salt = body[..16];
            int idLen = body[20];
            var senderPublic = body[21..(21 + idLen)];
            var cipher = body[(21 + idLen)..];

            using var sender = ECDiffieHellman.Create(new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = senderPublic[1..33], Y = senderPublic[33..65] },
            });
            var ecdhSecret = _receiver.DeriveRawSecretAgreement(sender.PublicKey);

            var receiverPublic = PublicKey(_receiver);
            var keyInfo = Encoding.ASCII.GetBytes("WebPush: info\0").Concat(receiverPublic).Concat(senderPublic).ToArray();
            var prkKey = HKDF.Extract(HashAlgorithmName.SHA256, ecdhSecret, _authSecret);
            var ikm    = HKDF.Expand(HashAlgorithmName.SHA256, prkKey, 32, keyInfo);
            var prk    = HKDF.Extract(HashAlgorithmName.SHA256, ikm, salt);
            var cek    = HKDF.Expand(HashAlgorithmName.SHA256, prk, 16, Encoding.ASCII.GetBytes("Content-Encoding: aes128gcm\0"));
            var nonce  = HKDF.Expand(HashAlgorithmName.SHA256, prk, 12, Encoding.ASCII.GetBytes("Content-Encoding: nonce\0"));

            var plain = new byte[cipher.Length - 16];
            using (var gcm = new AesGcm(cek, 16))
                gcm.Decrypt(nonce, cipher[..^16], cipher[^16..], plain);

            // 單一記錄：內容後接分隔字元 0x02，再補 0
            var end = Array.LastIndexOf(plain, (byte)0x02);
            Assert.True(end >= 0, "解密後找不到記錄分隔字元 0x02");
            return Encoding.UTF8.GetString(plain, 0, end);
        }

        private static byte[] PublicKey(ECAlgorithm key)
        {
            var p = key.ExportParameters(false);
            return [0x04, .. p.Q.X!, .. p.Q.Y!];
        }

        private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        private static byte[] FromBase64Url(string s)
        {
            s = s.Replace('-', '+').Replace('_', '/');
            return Convert.FromBase64String(s.PadRight(s.Length + (4 - s.Length % 4) % 4, '='));
        }
    }
}
