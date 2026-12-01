using Microsoft.EntityFrameworkCore;

namespace SmartFactory.MES.Data
{
    /// <summary>
    /// <see cref="ApplicationDbContext"/> 全域查詢過濾的名稱（EF Core 10 具名過濾）。
    ///
    /// <para>原本廠別與資料權限合成「一個」過濾，<c>IgnoreQueryFilters()</c> 只能兩個一起拿掉——
    /// 為了跨廠查存在與否而解除過濾，連資料權限也一起失效。拆成兩個名字後，呼叫端可以只解除需要的那一個：</para>
    /// <code>
    /// // 跨廠檢查代碼是否已被別廠使用：只解除廠別，資料權限照舊
    /// _context.Warehouses.IgnorePlantFilter().AnyAsync(...)
    /// </code>
    /// <para><c>IgnoreQueryFilters()</c> 不帶引數仍是兩個一起解除，既有呼叫行為不變。</para>
    /// </summary>
    public static class QueryFilterNames
    {
        /// <summary>廠別過濾：<c>PlantId == CurrentPlantId</c>（<see cref="Models.IPlantEntity"/>）。</summary>
        public const string Plant = "Plant";

        /// <summary>層級資料權限過濾：組織路徑／建立角色（<see cref="Models.IDataAuthEntity"/>）。</summary>
        public const string DataAuth = "DataAuth";
    }

    public static class QueryFilterExtensions
    {
        /// <summary>只解除廠別過濾（資料權限仍套用）。</summary>
        public static IQueryable<T> IgnorePlantFilter<T>(this IQueryable<T> source) where T : class
            => source.IgnoreQueryFilters([QueryFilterNames.Plant]);

        /// <summary>只解除資料權限過濾（廠別仍套用）。</summary>
        public static IQueryable<T> IgnoreDataAuthFilter<T>(this IQueryable<T> source) where T : class
            => source.IgnoreQueryFilters([QueryFilterNames.DataAuth]);
    }
}
