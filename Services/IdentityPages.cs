using Microsoft.AspNetCore.Mvc.ApplicationModels;

namespace SmartFactory.MES.Services;

/// <summary>
/// 帳號套件的內建畫面（<c>AddDefaultUI</c>）只留系統在用的，其餘拿掉路由，對外就是 404。
///
/// <para>帳號由管理員建立，改密碼與兩步驟驗證都有自己的畫面；內建的註冊、寄信找回密碼、個資下載與刪除帳號
/// 沒有任何入口，路由卻還在——未登入的人直接對註冊頁送 POST，就能建立帳號並登入（2026-12-28 實測）。</para>
///
/// <para>列「在用的」而不是逐頁封鎖：套件改版多帶的頁面不會自己開放。</para>
/// </summary>
public static class IdentityPages
{
    public static readonly IReadOnlySet<string> InUse = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "/Account/Login", "/Account/Logout", "/Account/LoginWith2fa", "/Account/LoginWithRecoveryCode", "/Account/Lockout",
    };

    public static IMvcBuilder KeepOnlyIdentityPagesInUse(this IMvcBuilder builder) =>
        builder.AddRazorPagesOptions(o => o.Conventions.AddAreaFolderRouteModelConvention("Identity", "/", page =>
        {
            if (!InUse.Contains(page.ViewEnginePath)) page.Selectors.Clear();
        }));
}
