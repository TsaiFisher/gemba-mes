using Microsoft.AspNetCore.DataProtection;

namespace SmartFactory.MES.Services
{
    /// <summary>
    /// DataProtection（登入 cookie、antiforgery token 的主金鑰）的共用設定。
    /// Core 與部署專案的 Program.cs 各自客製，透過本類別共用同一套政策（比照 <see cref="ProxyHeaders"/>）。
    ///
    /// <para><b>為什麼要持久化</b>：預設金鑰存在容器內的 <c>~/.aspnet/DataProtection-Keys</c>，
    /// 容器一重建（每次版本更新）就遺失 → 既有登入 cookie 與畫面上的 antiforgery token 全數失效、全員被登出。
    /// 設 <c>DataProtection:KeysDirectory</c>／<c>DATAPROTECTION_KEYS_DIR</c>（正式環境指向掛載 volume）
    /// 讓金鑰跨容器重建存活；沒設定時（本機開發）維持 ASP.NET Core 預設行為。</para>
    ///
    /// <para><b>為什麼固定 ApplicationName</b>：預設的應用程式識別取自內容根目錄路徑，
    /// 多副本或換部署路徑就解不開彼此的 cookie。固定成 <c>SmartFactory.MES</c> 後可共用同一組金鑰。
    /// 代價：從未固定過的既有部署，升級後第一次啟動所有人要重新登入一次。</para>
    ///
    /// <para><b>落地保護</b>見 <see cref="DataProtectionKeyProtection"/>：有設定憑證時一律以憑證加密；
    /// 否則 Windows 用 DPAPI（<c>protectToLocalMachine: true</c>——以服務帳號執行時不需要載入使用者設定檔，
    /// 管理員重設該帳號密碼也不會讓既有金鑰解不開；代價是金鑰綁該台機器，備份還原到別台只會讓 session 失效），
    /// Linux／容器沒設憑證則是明文，由 <see cref="IsPlaintextAtRest"/> 判定後在啟動日誌警告。</para>
    /// </summary>
    public static class DataProtectionSetup
    {
        public const string ApplicationName = "SmartFactory.MES";

        /// <summary>
        /// 註冊 DataProtection：固定 ApplicationName、依設定持久化金鑰目錄並套用落地保護。
        /// 回傳實際套用的保護模式；<paramref name="keysDirectory"/> 為解析後的金鑰目錄（未設定為 null）。
        /// </summary>
        public static DataProtectionKeyProtectionMode AddMesDataProtection(
            this IServiceCollection services, IConfiguration configuration, out string? keysDirectory)
        {
            keysDirectory = ResolveKeysDirectory(configuration);
            var dataProtection = services.AddDataProtection().SetApplicationName(ApplicationName);
            if (!string.IsNullOrWhiteSpace(keysDirectory))
            {
                Directory.CreateDirectory(keysDirectory);
                dataProtection.PersistKeysToFileSystem(new DirectoryInfo(keysDirectory));
            }
            return DataProtectionKeyProtection.Apply(dataProtection, configuration, keysDirectory);
        }

        /// <summary>組態 <c>DataProtection:KeysDirectory</c> 優先，其次環境變數 <c>DATAPROTECTION_KEYS_DIR</c>。</summary>
        public static string? ResolveKeysDirectory(IConfiguration configuration)
        {
            var configured = configuration["DataProtection:KeysDirectory"];
            return string.IsNullOrWhiteSpace(configured)
                ? Environment.GetEnvironmentVariable("DATAPROTECTION_KEYS_DIR")
                : configured;
        }

        /// <summary>
        /// 金鑰是否以明文落地：指定了金鑰目錄卻沒加密（容器 volume），
        /// 或正式環境在非 Windows 用預設位置（裸機 Linux 的 ~/.aspnet 也是明文）。開發環境的預設位置不算。
        /// </summary>
        public static bool IsPlaintextAtRest(DataProtectionKeyProtectionMode mode, bool isDevelopment)
            => IsPlaintextAtRest(mode, isDevelopment, OperatingSystem.IsWindows());

        internal static bool IsPlaintextAtRest(DataProtectionKeyProtectionMode mode, bool isDevelopment, bool isWindows)
            => mode == DataProtectionKeyProtectionMode.Plaintext
               || (mode == DataProtectionKeyProtectionMode.NotPersisted && !isWindows && !isDevelopment);
    }
}
