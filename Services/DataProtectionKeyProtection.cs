using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection;

namespace SmartFactory.MES.Services
{
    /// <summary>落地的 DataProtection 金鑰用什麼保護。</summary>
    public enum DataProtectionKeyProtectionMode
    {
        /// <summary>沒設金鑰目錄也沒設憑證：維持 ASP.NET Core 預設位置與保護（Windows 為 DPAPI；Linux 為明文）。</summary>
        NotPersisted,
        /// <summary>以 X.509 憑證加密（任何平台；有設定時優先）。</summary>
        Certificate,
        /// <summary>Windows DPAPI（LocalMachine）。</summary>
        Dpapi,
        /// <summary>⚠️ 明文落地：Linux／容器且沒設憑證。拿到金鑰檔即可偽造登入 cookie。</summary>
        Plaintext,
    }

    /// <summary>
    /// 決定 DataProtection 金鑰（登入 cookie、antiforgery 的主金鑰）落地時的保護方式。
    ///
    /// <para><b>為什麼要有憑證這條路</b>（2026-12-01）：原本只在 Windows 用 DPAPI；Linux 容器
    /// （docker-compose 的 dpkeys volume）上 key-*.xml 是明文，任何拿得到 volume 備份或主機檔案的人
    /// 都能直接偽造管理員登入 cookie。DPAPI 在 Linux 不存在，所以改用憑證：私鑰以 Docker secret
    /// 注入（不在 volume 裡、不跟著 volume 備份走），volume 單獨外流就沒有用。</para>
    ///
    /// <para><b>設定</b>（組態或環境變數，二擇一）：
    /// <c>DataProtection:CertificatePath</c>／<c>DATAPROTECTION_CERT_PATH</c>＝PFX 路徑；
    /// 密碼用 <c>DataProtection:CertificatePasswordFile</c>／<c>DATAPROTECTION_CERT_PASSWORD_FILE</c>
    /// （Docker secret 檔，建議）或 <c>DataProtection:CertificatePassword</c>／<c>DATAPROTECTION_CERT_PASSWORD</c>。</para>
    ///
    /// <para><b>設了就必須載得起來</b>：路徑錯、密碼錯、沒有私鑰一律在啟動時擲出——
    /// 默默退回明文正是這段要擋的事。</para>
    ///
    /// <para>啟用前已落地的明文金鑰仍可讀（DataProtection 讀未加密金鑰不需解密），之後新產生的才加密；
    /// 舊金鑰到期（預設 90 天）前仍以明文留在 volume。要立即收斂，見部署手冊「登入金鑰加密」
    /// （Core：CONSULTANT-ONBOARDING.md；ProjectZ：INSTALL.md）。</para>
    /// </summary>
    public static class DataProtectionKeyProtection
    {
        public static DataProtectionKeyProtectionMode Apply(
            IDataProtectionBuilder dataProtection, IConfiguration config, string? keysDir)
        {
            // 憑證不論有沒有指定金鑰目錄都套用：沒指定時金鑰落在服務帳號的
            // ~/.aspnet/DataProtection-Keys，Linux 上同樣是明文（裸機部署不設金鑰目錄就是這種）。
            var certPath = Setting(config, "DataProtection:CertificatePath", "DATAPROTECTION_CERT_PATH");
            if (!string.IsNullOrWhiteSpace(certPath))
            {
                var cert = LoadCertificate(certPath, ResolvePassword(config));
                // 這個多載同時把憑證登記為解密用（XmlKeyDecryptionOptions），
                // 所以不必把憑證匯入 X509Store——容器裡也沒有可用的憑證存放區。
                dataProtection.ProtectKeysWithCertificate(cert);
                return DataProtectionKeyProtectionMode.Certificate;
            }

            if (string.IsNullOrWhiteSpace(keysDir))
                return DataProtectionKeyProtectionMode.NotPersisted;   // 預設位置與預設保護（Windows 預設即 DPAPI）

            // protectToLocalMachine: true 的理由見 DataProtectionSetup（服務帳號不載入設定檔、重設密碼不失效）。
            if (OperatingSystem.IsWindows())
            {
                dataProtection.ProtectKeysWithDpapi(protectToLocalMachine: true);
                return DataProtectionKeyProtectionMode.Dpapi;
            }

            return DataProtectionKeyProtectionMode.Plaintext;
        }

        internal static X509Certificate2 LoadCertificate(string path, string? password)
        {
            if (!File.Exists(path))
                throw new InvalidOperationException(
                    $"DataProtection 憑證檔不存在：{path}。已設定 DataProtection:CertificatePath 就必須載得起來，"
                    + "不會退回明文保存金鑰。");

            X509Certificate2 cert;
            try
            {
                cert = X509CertificateLoader.LoadPkcs12FromFile(path, password);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException(
                    $"DataProtection 憑證無法載入（{path}）：多半是密碼錯誤或不是 PFX／PKCS#12 檔。", ex);
            }

            if (!cert.HasPrivateKey)
            {
                cert.Dispose();
                throw new InvalidOperationException(
                    $"DataProtection 憑證沒有私鑰（{path}）：只有公鑰能加密、不能解密，重啟後所有人都會被登出。");
            }
            return cert;
        }

        private static string? ResolvePassword(IConfiguration config)
        {
            var file = Setting(config, "DataProtection:CertificatePasswordFile", "DATAPROTECTION_CERT_PASSWORD_FILE");
            if (!string.IsNullOrWhiteSpace(file))
            {
                if (!File.Exists(file))
                    throw new InvalidOperationException($"DataProtection 憑證密碼檔不存在：{file}");
                // Docker secret 檔常帶結尾換行
                return File.ReadAllText(file).TrimEnd('\r', '\n');
            }
            return Setting(config, "DataProtection:CertificatePassword", "DATAPROTECTION_CERT_PASSWORD");
        }

        private static string? Setting(IConfiguration config, string key, string envVar)
        {
            var v = config[key];
            return string.IsNullOrWhiteSpace(v) ? Environment.GetEnvironmentVariable(envVar) : v;
        }
    }
}
