using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SmartFactory.MES.Services;
using Xunit;

namespace SmartFactory.MES.Tests
{
    /// <summary>
    /// DataProtection 金鑰落地保護（Gemini 12/1 建議①）。
    /// 斷言看的是**磁碟上的 key-*.xml 長什麼樣**——「有呼叫 ProtectKeysWithCertificate」不等於
    /// 檔案真的加密了，也不等於重啟後解得開。
    /// </summary>
    public sealed class DataProtectionKeyProtectionTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "dpk-" + Guid.NewGuid().ToString("N"));
        private readonly string _keys;

        public DataProtectionKeyProtectionTests()
        {
            _keys = Path.Combine(_dir, "keys");
            Directory.CreateDirectory(_keys);
        }

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* 暫存目錄，清不掉不影響 */ }
        }

        private (string pfx, string pwFile) MakePfx(string password = "p@ss-word")
        {
            using var rsa = RSA.Create(2048);
            var req = new CertificateRequest("CN=SmartFactory DP Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var cert = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            var pfx = Path.Combine(_dir, "dp.pfx");
            File.WriteAllBytes(pfx, cert.Export(X509ContentType.Pfx, password));
            var pwFile = Path.Combine(_dir, "dp.pw");
            File.WriteAllText(pwFile, password + "\n");   // Docker secret 常帶結尾換行
            return (pfx, pwFile);
        }

        private static IConfiguration Config(params (string k, string? v)[] kv)
            => new ConfigurationBuilder()
                .AddInMemoryCollection(kv.Select(x => new KeyValuePair<string, string?>(x.k, x.v)))
                .Build();

        /// <summary>依設定建一個 provider，回傳套用的保護模式。每次都是全新的 DI 容器＝模擬重啟。</summary>
        private (IDataProtectionProvider provider, DataProtectionKeyProtectionMode mode) Build(IConfiguration config)
        {
            var services = new ServiceCollection();
            var dp = services.AddDataProtection().SetApplicationName("SmartFactory.MES")
                .PersistKeysToFileSystem(new DirectoryInfo(_keys));
            var mode = DataProtectionKeyProtection.Apply(dp, config, _keys);
            return (services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>(), mode);
        }

        private string KeyXml() => File.ReadAllText(Directory.GetFiles(_keys, "key-*.xml").Single());

        [Fact]
        public void 設了憑證_金鑰檔是加密的_而且重啟後解得開()
        {
            var (pfx, pwFile) = MakePfx();
            var config = Config(("DataProtection:CertificatePath", pfx),
                                ("DataProtection:CertificatePasswordFile", pwFile));

            var (p1, mode) = Build(config);
            Assert.Equal(DataProtectionKeyProtectionMode.Certificate, mode);
            var token = p1.CreateProtector("cookie").Protect("admin-session");

            var xml = KeyXml();
            Assert.Contains("EncryptedData", xml);
            Assert.DoesNotContain("<value>", xml);   // 明文主金鑰的形狀是 <masterKey><value>…</value>

            // 全新容器、重新從檔案載入憑證（不靠同一個物件實例、不靠憑證存放區）
            var (p2, _) = Build(config);
            Assert.Equal("admin-session", p2.CreateProtector("cookie").Unprotect(token));
        }

        [Fact]
        public void 沒設憑證_Linux上是明文並回報Plaintext()
        {
            if (OperatingSystem.IsWindows()) return;   // Windows 走 DPAPI，另有分支

            var (p, mode) = Build(Config());
            Assert.Equal(DataProtectionKeyProtectionMode.Plaintext, mode);
            p.CreateProtector("cookie").Protect("x");
            Assert.Contains("<value>", KeyXml());      // 確認「明文」的判定與檔案實況一致
        }

        [Fact]
        public void 沒設金鑰目錄但設了憑證_仍套用憑證()
        {
            // 裸機 Linux 不設 DATAPROTECTION_KEYS_DIR，金鑰落在 ~/.aspnet 也是明文
            var (pfx, pwFile) = MakePfx();
            var services = new ServiceCollection();
            var dp = services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(_keys));
            var mode = DataProtectionKeyProtection.Apply(dp,
                Config(("DataProtection:CertificatePath", pfx), ("DataProtection:CertificatePasswordFile", pwFile)),
                keysDir: null);

            Assert.Equal(DataProtectionKeyProtectionMode.Certificate, mode);
            services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>()
                .CreateProtector("cookie").Protect("x");
            Assert.Contains("EncryptedData", KeyXml());
        }

        [Fact]
        public void 沒設金鑰目錄_不介入()
        {
            var services = new ServiceCollection();
            var mode = DataProtectionKeyProtection.Apply(services.AddDataProtection(), Config(), keysDir: null);
            Assert.Equal(DataProtectionKeyProtectionMode.NotPersisted, mode);
        }

        [Fact]
        public void 設了憑證但載不起來_一律擲出而不是退回明文()
        {
            var (pfx, _) = MakePfx("right");

            var missing = Assert.Throws<InvalidOperationException>(() =>
                Build(Config(("DataProtection:CertificatePath", Path.Combine(_dir, "nope.pfx")))));
            Assert.Contains("不存在", missing.Message);

            var wrongPw = Assert.Throws<InvalidOperationException>(() =>
                Build(Config(("DataProtection:CertificatePath", pfx), ("DataProtection:CertificatePassword", "wrong"))));
            Assert.Contains("密碼", wrongPw.Message);

            Assert.Empty(Directory.GetFiles(_keys));   // 沒有任何明文金鑰被寫出來
        }

        [Fact]
        public void 憑證沒有私鑰_擲出()
        {
            var (pfx, pwFile) = MakePfx();
            using var full = X509CertificateLoader.LoadPkcs12FromFile(pfx, File.ReadAllText(pwFile).TrimEnd());
            var publicOnly = Path.Combine(_dir, "public.pfx");
            using (var pub = X509CertificateLoader.LoadCertificate(full.Export(X509ContentType.Cert)))
                File.WriteAllBytes(publicOnly, pub.Export(X509ContentType.Pfx, "x"));

            var ex = Assert.Throws<InvalidOperationException>(() =>
                Build(Config(("DataProtection:CertificatePath", publicOnly), ("DataProtection:CertificatePassword", "x"))));
            Assert.Contains("私鑰", ex.Message);
        }
    }
}
