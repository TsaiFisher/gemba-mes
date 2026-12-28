using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Tests
{
    /// <summary>
    /// <see cref="DataProtectionSetup"/>：Core／部署專案共用的 DataProtection 註冊。
    /// 要守的是「容器重建後舊 cookie 仍解得開」——每次 Build 都是全新的 DI 容器，模擬重啟。
    /// </summary>
    public sealed class DataProtectionSetupTests : IDisposable
    {
        private readonly string _dir = Path.Combine(Path.GetTempPath(), "dps-" + Guid.NewGuid().ToString("N"));

        public void Dispose()
        {
            try { Directory.Delete(_dir, recursive: true); } catch { /* 暫存目錄，清不掉不影響 */ }
        }

        private static IConfiguration Config(params (string k, string? v)[] kv)
            => new ConfigurationBuilder()
                .AddInMemoryCollection(kv.Select(x => new KeyValuePair<string, string?>(x.k, x.v)))
                .Build();

        private static IDataProtectionProvider Build(IConfiguration config, out DataProtectionKeyProtectionMode mode, out string? keysDir)
        {
            var services = new ServiceCollection();
            mode = services.AddMesDataProtection(config, out keysDir);
            return services.BuildServiceProvider().GetRequiredService<IDataProtectionProvider>();
        }

        [Fact]
        public void 設了金鑰目錄_金鑰寫進該目錄_重啟後仍解得開舊token()
        {
            var keys = Path.Combine(_dir, "keys");   // 不存在也要自己建
            var config = Config(("DataProtection:KeysDirectory", keys));

            var p1 = Build(config, out _, out var resolved);
            Assert.Equal(keys, resolved);
            var token = p1.CreateProtector("cookie").Protect("admin-session");
            Assert.NotEmpty(Directory.GetFiles(keys, "key-*.xml"));

            var p2 = Build(config, out _, out _);
            Assert.Equal("admin-session", p2.CreateProtector("cookie").Unprotect(token));
        }

        [Fact]
        public void ApplicationName固定_換部署路徑或多副本仍共用同一組金鑰()
        {
            var services = new ServiceCollection();
            services.AddMesDataProtection(Config(), out _);
            var options = services.BuildServiceProvider().GetRequiredService<IOptions<DataProtectionOptions>>().Value;
            Assert.Equal(DataProtectionSetup.ApplicationName, options.ApplicationDiscriminator);
        }

        [Fact]
        public void 沒設金鑰目錄_不持久化也不介入保護()
        {
            // 設定鍵留空字串（例如 compose 未填），視同未設定；環境變數沒設的話就是 NotPersisted
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DATAPROTECTION_KEYS_DIR"))) return;

            Build(Config(("DataProtection:KeysDirectory", "")), out var mode, out var keysDir);
            Assert.Null(keysDir);
            Assert.Equal(DataProtectionKeyProtectionMode.NotPersisted, mode);
        }

        [Fact]
        public void 設定鍵有值就用設定鍵()
        {
            var keys = Path.Combine(_dir, "from-config");
            Assert.Equal(keys, DataProtectionSetup.ResolveKeysDirectory(Config(("DataProtection:KeysDirectory", keys))));
        }

        [Theory]
        // 指定目錄卻沒加密（Linux 容器 volume）：不論環境一律算明文
        [InlineData(DataProtectionKeyProtectionMode.Plaintext, false, false, true)]
        [InlineData(DataProtectionKeyProtectionMode.Plaintext, true, false, true)]
        // 預設位置：正式環境的 Linux 是明文；開發環境與 Windows（預設即 DPAPI）不算
        [InlineData(DataProtectionKeyProtectionMode.NotPersisted, false, false, true)]
        [InlineData(DataProtectionKeyProtectionMode.NotPersisted, true, false, false)]
        [InlineData(DataProtectionKeyProtectionMode.NotPersisted, false, true, false)]
        // 有加密
        [InlineData(DataProtectionKeyProtectionMode.Certificate, false, false, false)]
        [InlineData(DataProtectionKeyProtectionMode.Dpapi, false, true, false)]
        public void 明文落地判定(DataProtectionKeyProtectionMode mode, bool isDevelopment, bool isWindows, bool expected)
        {
            Assert.Equal(expected, DataProtectionSetup.IsPlaintextAtRest(mode, isDevelopment, isWindows));
        }
    }
}
