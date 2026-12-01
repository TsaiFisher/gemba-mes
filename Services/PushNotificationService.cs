using Microsoft.EntityFrameworkCore;
using Lib.Net.Http.WebPush.Authentication;
using SmartFactory.MES.Data;
using LibPush = Lib.Net.Http.WebPush;

namespace SmartFactory.MES.Services
{
    /// <summary>
    /// Web Push 送出（RFC 8030／8291 aes128gcm 加密／8292 VAPID）。
    ///
    /// <para>2026-11-23 由 WebPush 1.0.11（2019 年起停更、依賴鏈帶舊版 Newtonsoft.Json／System.Net.Http，要靠頂層釘定蓋掉）
    /// 換成 Lib.Net.Http.WebPush（MIT，維護中，net6+ 只依賴同作者的加密內容編碼套件）。
    /// 送出仍走 <see cref="PushEndpointPolicy.CreateClient"/> 那支 HttpClient：不跟隨轉址、不走代理、
    /// 解析到非公開位址即拒絕（SSRF 防護），函式庫只負責加密與 VAPID 簽章。</para>
    /// </summary>
    public class PushNotificationService : IPushNotificationService, IDisposable
    {
        /// <summary>推播服務保留訊息的時間（秒）：沿用舊套件的預設 4 週，裝置離線再上線時仍收得到。</summary>
        internal const int TimeToLiveSeconds = 2419200;

        private readonly ApplicationDbContext _db;
        private readonly LibPush.PushServiceClient _client;
        private readonly HttpClient _http;
        private readonly PushEndpointPolicy _endpoints;
        private readonly ILogger<PushNotificationService> _logger;
        /// <summary>VAPID 金鑰無效（沒設定、格式錯）時為 null：不送，但服務照樣建得起來。</summary>
        private readonly string? _vapidProblem;

        public PushNotificationService(
            ApplicationDbContext db,
            IConfiguration config,
            ILogger<PushNotificationService> logger)
            : this(db, config, logger, http: null) { }

        /// <summary>測試用：注入 HttpClient 以攔截實際送出的請求（正式環境一律用端點政策建的那支）。</summary>
        internal PushNotificationService(
            ApplicationDbContext db,
            IConfiguration config,
            ILogger<PushNotificationService> logger,
            HttpClient? http)
        {
            _db     = db;
            _logger = logger;
            _endpoints = new PushEndpointPolicy(config);
            _http = http ?? _endpoints.CreateClient();

            var section = config.GetSection("WebPush");
            // 新函式庫在建構 VapidAuthentication 時就驗金鑰，沒設定會直接拋例外。這支服務被簽核通知、
            // 排程提醒等多處注入：建構失敗＝那些服務全部解析不出來。舊套件是送出時才失敗（被下方 catch 記錄），
            // 這裡維持「建得起來、送不出去並留紀錄」——全新安裝或開發機沒設 VAPID 時不可連帶打壞其他功能。
            VapidAuthentication? vapid = null;
            try
            {
                vapid = new VapidAuthentication(section["VapidPublicKey"]!, section["VapidPrivateKey"]!)
                {
                    Subject = section["VapidSubject"] ?? "mailto:admin@smartfactory.local",
                };
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or System.Security.Cryptography.CryptographicException)
            {
                _vapidProblem = ex.Message;
            }
            _client = new LibPush.PushServiceClient(_http)
            {
                DefaultAuthentication = vapid,
                DefaultAuthenticationScheme = VapidAuthenticationScheme.Vapid,
                DefaultTimeToLive = TimeToLiveSeconds,
                // 不自動依 Retry-After 重送：整批有 30 秒上限，重送會把後面的訂閱擠掉（舊套件也不重送）
                AutoRetryAfter = false,
            };
        }

        public void Dispose() => _http.Dispose();

        public Task SendToUserAsync(string userId, string title, string body, string? url = null)
            => SendAsync(_db.PushSubscriptions.Where(s => s.UserId == userId), title, body, url);

        public Task SendToRoleAsync(string roleId, string title, string body, string? url = null)
        {
            var userIds = _db.UserRoles
                .Where(ur => ur.RoleId == roleId)
                .Select(ur => ur.UserId);
            return SendAsync(_db.PushSubscriptions.Where(s => userIds.Contains(s.UserId)), title, body, url);
        }

        public Task SendToUserAsync(string userId, Func<PushMessage> compose, string? url = null)
            => SendLocalizedAsync(_db.PushSubscriptions.Where(s => s.UserId == userId), compose, url);

        public Task SendToRoleAsync(string roleId, Func<PushMessage> compose, string? url = null)
        {
            var userIds = _db.UserRoles
                .Where(ur => ur.RoleId == roleId)
                .Select(ur => ur.UserId);
            return SendLocalizedAsync(_db.PushSubscriptions.Where(s => userIds.Contains(s.UserId)), compose, url);
        }

        /// <summary>
        /// 依訂閱者的 Language 分組，每組在該語系下產生一次內容。語系只在同步呼叫 compose 的
        /// 這一段切換、立刻還原，不跨 await，避免汙染同一執行緒上的其他工作。
        /// 未設定語系者比照 RequestLocalization 的預設（zh-TW）。
        /// </summary>
        private async Task SendLocalizedAsync(
            IQueryable<Models.PushSubscriptionRecord> query, Func<PushMessage> compose, string? url)
        {
            var subs = await query.AsNoTracking().ToListAsync();
            if (subs.Count == 0) return;
            var userIds = subs.Select(s => s.UserId).Distinct().ToList();
            var langByUser = await _db.Users.AsNoTracking()
                .Where(u => userIds.Contains(u.Id))
                .ToDictionaryAsync(u => u.Id, u => u.Language);

            foreach (var group in subs.GroupBy(s => CultureFor(langByUser.GetValueOrDefault(s.UserId))))
            {
                var previous = System.Globalization.CultureInfo.CurrentUICulture;
                PushMessage msg;
                try
                {
                    System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(group.Key);
                    msg = compose();
                }
                finally
                {
                    System.Globalization.CultureInfo.CurrentUICulture = previous;
                }
                await SendToSubscriptionsAsync(group.ToList(), msg.Title, msg.Body, url);
            }
        }

        internal static string CultureFor(string? language)
            => language != null && language.StartsWith("en", StringComparison.OrdinalIgnoreCase) ? "en-US" : "zh-TW";

        private async Task SendAsync(
            IQueryable<Models.PushSubscriptionRecord> query,
            string title, string body, string? url)
        {
            var subs = await query.AsNoTracking().ToListAsync();
            await SendToSubscriptionsAsync(subs, title, body, url);
        }

        private async Task SendToSubscriptionsAsync(
            List<Models.PushSubscriptionRecord> subs, string title, string body, string? url)
        {
            if (subs.Count == 0) return;
            if (_vapidProblem != null)
            {
                _logger.LogWarning("Web Push VAPID keys are missing or invalid ({Problem}); {Count} notifications not sent",
                    _vapidProblem, subs.Count);
                return;
            }

            var stale = new List<string>();

            var payload = System.Text.Json.JsonSerializer.Serialize(new
            {
                title,
                body,
                url = url ?? "/mobile/home.html",
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
            });

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            foreach (var sub in subs)
            {
                if (timeout.IsCancellationRequested)
                {
                    // 整批 30 秒上限：用完就停，剩下的不送，但要留下紀錄，否則看起來像全部送出。
                    _logger.LogWarning("Push batch time budget exhausted; {Remaining} subscriptions not attempted",
                        subs.Count - subs.IndexOf(sub));
                    break;
                }
                if (!_endpoints.IsAllowed(sub.Endpoint))
                {
                    _logger.LogWarning("Blocked untrusted stored push subscription {SubscriptionId}", sub.Id);
                    continue;
                }
                try
                {
                    var push = new LibPush.PushSubscription { Endpoint = sub.Endpoint };
                    push.SetKey(LibPush.PushEncryptionKeyName.P256DH, sub.P256dhKey);
                    push.SetKey(LibPush.PushEncryptionKeyName.Auth, sub.AuthKey);
                    await _client.RequestPushMessageDeliveryAsync(push, new LibPush.PushMessage(payload), timeout.Token);
                }
                catch (LibPush.PushServiceClientException ex)
                    when (ex.StatusCode is System.Net.HttpStatusCode.Gone or System.Net.HttpStatusCode.NotFound)
                {
                    // 410/404：訂閱已失效（使用者取消、重裝 App），清掉以免每次都白送
                    stale.Add(sub.Id);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "推送失敗: {Endpoint}", sub.Endpoint[..Math.Min(40, sub.Endpoint.Length)]);
                }
            }

            if (stale.Count > 0)
            {
                var toRemove = _db.PushSubscriptions.Where(s => stale.Contains(s.Id));
                _db.PushSubscriptions.RemoveRange(toRemove);
                await _db.SaveChangesAsync();
            }
        }
    }
}
