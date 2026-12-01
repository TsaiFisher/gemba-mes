using Microsoft.Extensions.Localization;
using SmartFactory.MES.Services;

namespace SmartFactory.MES.Modules._Shared
{
    /// <summary>
    /// ProjectZ 資料表在稽核日誌的顯示名稱：ProjectZSharedResource 的 <c>AuditEntity_{代碼}</c>。
    /// 代碼即 <c>AuditInterceptor.EntityTypeName</c> 產生的類別名稱；
    /// Core 的 AuditEntityTypeLabelsTests 守門每一張表都有中英名稱（新增實體必須一併補）。
    /// </summary>
    public class AuditEntityTypeLabelContributor : IAuditEntityTypeLabelContributor
    {
        private readonly IStringLocalizer<ProjectZSharedResource> _localizer;

        public AuditEntityTypeLabelContributor(IStringLocalizer<ProjectZSharedResource> localizer)
            => _localizer = localizer;

        public string? GetLabel(string entityType)
        {
            var s = _localizer["AuditEntity_" + entityType];
            return s.ResourceNotFound ? null : s.Value;
        }
    }
}
