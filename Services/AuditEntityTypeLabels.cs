using Microsoft.Extensions.Localization;

namespace SmartFactory.MES.Services
{
    /// <summary>
    /// 部署專案提供自家資料表（稽核紀錄的物件類型）的顯示名稱（依目前 UI 語系）。
    /// 稽核紀錄存的是類別名稱（WorkOrder、PurchaseOrder…），畫面要顯示成「工單」／Work Order；
    /// Core 不認識部署專案的實體，名稱只能由各模組註冊此介面提供——與
    /// <see cref="IApprovalDocumentTypeLabelContributor"/> 同一種擴充方式。
    /// </summary>
    public interface IAuditEntityTypeLabelContributor
    {
        /// <summary>不認識此類型回 null，交給下一個來源。</summary>
        string? GetLabel(string entityType);
    }

    /// <summary>稽核日誌畫面用：物件類型代碼 → 目前語系的顯示名稱。</summary>
    public interface IAuditEntityTypeLabels
    {
        /// <summary>顯示名稱；沒有任何來源認得時回代碼原樣。</summary>
        string Get(string entityType);

        /// <summary>有登錄名稱才回傳，否則 null（守門測試用來分辨「有名稱」與「退回代碼」）。</summary>
        string? Find(string entityType);
    }

    /// <summary>
    /// 解析順序：部署專案的 contributor → Core SharedResource 的 <c>AuditEntity_{代碼}</c> → 代碼原樣。
    /// 找不到名稱時回代碼而不是空白：新增實體忘了補名稱，畫面上仍看得出是哪一張表。
    /// </summary>
    public class AuditEntityTypeLabels : IAuditEntityTypeLabels
    {
        public const string CoreKeyPrefix = "AuditEntity_";

        private readonly IEnumerable<IAuditEntityTypeLabelContributor> _contributors;
        private readonly IStringLocalizer<SharedResource> _localizer;

        public AuditEntityTypeLabels(
            IEnumerable<IAuditEntityTypeLabelContributor> contributors,
            IStringLocalizer<SharedResource> localizer)
        {
            _contributors = contributors;
            _localizer    = localizer;
        }

        public string Get(string entityType)
            => string.IsNullOrEmpty(entityType) ? entityType : Find(entityType) ?? entityType;

        public string? Find(string entityType)
        {
            if (string.IsNullOrEmpty(entityType)) return null;

            foreach (var c in _contributors)
            {
                var label = c.GetLabel(entityType);
                if (!string.IsNullOrWhiteSpace(label)) return label;
            }

            var core = _localizer[CoreKeyPrefix + entityType];
            return core.ResourceNotFound ? null : core.Value;
        }
    }
}
