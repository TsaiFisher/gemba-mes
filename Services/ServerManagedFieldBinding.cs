using System.Reflection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using Microsoft.EntityFrameworkCore;
using SmartFactory.MES.Models;

namespace SmartFactory.MES.Services;

/// <summary>
/// 伺服器決定的欄位不從請求綁定：廠別、資料範圍、簽核狀態與核准人，以及通往其他資料表的關聯（單筆與明細）。
///
/// <para>控制器直接以實體當參數時，請求多帶一個表單上沒有的欄位就會寫進資料庫。存檔前的補值
/// （<c>ApplicationDbContext.ApplyGlobalValues</c>）只補空白，不覆蓋也不擋：自帶 <c>PlantId</c>
/// 能把資料寫進沒有權限的廠；自帶 <c>Supplier.CompanyCode</c> 能讓只有報價權限的人順帶建出一家往來對象；
/// 自帶 <c>Items[0].RecountedBy</c> 能讓盤點單一建立就是「已複盤」。</para>
///
/// <para>作法是在繫結的中繼資料關掉這些屬性，控制器與表單都不必改。只管實體（<c>TContext</c> 有
/// <c>DbSet</c> 的型別）；ViewModel 的同名欄位照常綁定，採不採用由控制器決定。</para>
///
/// <para>表單真的以 <c>Lines[0].X</c> 送明細時，在實體的明細屬性標
/// <c>[BindingBehavior(BindingBehavior.Optional)]</c> 開放。沒標的話明細會是空的，存檔看得出來。</para>
///
/// <para>⚠️ 管不到 <c>[FromBody]</c>：JSON 由序列化器還原，不看這份中繼資料。API 一律用專屬的請求型別，
/// 不可以直接收實體。這兩件事由 <c>RequestBindingSurfaceTests</c> 走訪全部動作守著。</para>
/// </summary>
public static class ServerManagedFieldBinding
{
    /// <summary>刻意讓畫面從請求指定的欄位。每一項都要在旁邊寫下理由，沒有理由就不要加。</summary>
    public static readonly IReadOnlySet<(Type Entity, string Property)> Exceptions = new HashSet<(Type, string)>
    {
        // 部門屬於哪個廠，本來就是管理員在組織維護畫面指定的
        (typeof(OrganizationUnit), nameof(OrganizationUnit.PlantId)),
    };

    public static IServiceCollection AddServerManagedFieldBinding<TContext>(this IServiceCollection services)
        where TContext : DbContext
    {
        var provider = new Provider(EntityTypesOf(typeof(TContext)));
        return services.Configure<MvcOptions>(o => o.ModelMetadataDetailsProviders.Add(provider));
    }

    /// <summary><paramref name="context"/> 有 <c>DbSet</c> 的型別（含繼承來的 Identity 資料表）。</summary>
    public static IReadOnlySet<Type> EntityTypesOf(Type context) => context
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Select(p => p.PropertyType)
        .Where(t => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(DbSet<>))
        .Select(t => t.GetGenericArguments()[0])
        .ToHashSet();

    private sealed class Provider(IReadOnlySet<Type> entities) : IBindingMetadataProvider
    {
        public void CreateBindingMetadata(BindingMetadataProviderContext context)
        {
            if (context.Key is not { MetadataKind: ModelMetadataKind.Property, ContainerType: { } container, Name: { } name })
                return;
            // 繼承實體的表單型別也算：存進資料庫的仍是同一張表
            var entity = container;
            while (entity != null && !entities.Contains(entity)) entity = entity.BaseType;
            if (entity == null || Exceptions.Contains((entity, name))) return;

            var relation = entities.Contains(ElementOf(context.Key.ModelType))
                && context.PropertyAttributes?.OfType<BindingBehaviorAttribute>().Any() != true;
            if (relation || IsServerManaged(entity, name))
                context.BindingMetadata.IsBindingAllowed = false;
        }

        /// <summary>集合取元素型別（<c>List&lt;Line&gt;</c> → <c>Line</c>），其餘原樣。</summary>
        private static Type ElementOf(Type type) => type.GetInterfaces().Append(type)
            .FirstOrDefault(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IEnumerable<>))
            ?.GetGenericArguments()[0] ?? type;

        private static bool IsServerManaged(Type entity, string name) => name switch
        {
            nameof(IPlantEntity.PlantId) => typeof(IPlantEntity).IsAssignableFrom(entity),
            nameof(IDataAuthEntity.CreatedByRoleId) or nameof(IDataAuthEntity.OrganizationUnitPath)
                => typeof(IDataAuthEntity).IsAssignableFrom(entity),
            "ApprovalStatus" or "ApprovalRequestId" or "ApprovedBy" or "ApprovedAt" => true,
            _ => false,
        };
    }
}
