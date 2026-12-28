using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;
using SmartFactory.MES.Data;
using SmartFactory.MES.Models;
using SmartFactory.MES.Modules.ACT.Models;
using SmartFactory.MES.Modules.BAS.Models;
using SmartFactory.MES.Modules.FIN.Models;
using SmartFactory.MES.Modules.INV.Models;
using SmartFactory.MES.Modules.MFG.Models;
using SmartFactory.MES.Modules.ORD.Models;
using SmartFactory.MES.Modules.PUR.Models;
using SmartFactory.MES.Modules.QCR.Models;

namespace SmartFactory.MES.Modules._Shared.ReferenceValidation
{
    /// <summary>參照欄位指向的主檔。</summary>
    public enum ReferenceMaster
    {
        Product, Company, Uom, Currency, Tax, Container, Instrument,
        Warehouse, StorageLocation, WorkCenter, Machine, Tooling, Routing, ShiftGroup,
        AccountingPeriod, CodeEntry, Shift, ProductCategory, Plant, DefectCode, ChartOfAccount, BankAccount, User,
        /// <summary>組織單位（部門）。廠別可為空，沿上層繼承。</summary>
        Organization,
        /// <summary>機台，或未登錄線別的生產線工作中心（排程把整條線當單一資源，MachineCode 存工作中心代碼）。</summary>
        MachineOrLine,

        // ── 單據（引用來源單）：只驗存在與本廠，沒有「停用」 ──
        PurchaseRequest, PurchaseOrder, GoodsReceipt, OutsourcePurchaseOrder,
        SalesOrder, GoodsShipment,
        /// <summary>需求單號：銷售訂單或內部訂單（MRP 需求明細兩種共用一欄）。</summary>
        SalesOrInternalOrder,
        MrpRun, ProductionBatch, WorkOrder, Dispatch, ProductionReport, InspectionOrder, NonConformanceReport,
        /// <summary>進貨單或委外收貨單（待檢清單兩種並列，不合格單的「進貨單」來源兩種都可能填）。</summary>
        AnyReceipt,
        APInvoice, ARInvoice, ApprovalTemplate,
        LoanDoc, SampleDoc, ReworkMaterialDoc, OutsourceMaterialDoc, ScrapDoc, StockAdjustment, StockTransfer,
        /// <summary>單據種類寫在同一筆資料的另一欄（<see cref="ReferenceRule.TypeProperty"/>，例如 SourceDocType）。
        /// 對照見 <see cref="ReferenceValidator.SourceDocumentTypes"/>；不在對照內的種類沒有程式會去查那張單，不檢查。</summary>
        SourceDocument,
        /// <summary>庫存單據的來源單：種類由單頭異動類別所設定的「來源類別」決定（與過帳時沖銷來源量同一套判斷）。</summary>
        InventorySource,
    }

    /// <summary>
    /// 一條參照規則：<paramref name="Entity"/>.<paramref name="Property"/> 的值必須是 <paramref name="Master"/> 中
    /// 存在、屬本廠（分廠主檔）、仍可用的一筆。
    /// <para><paramref name="Category"/>：代碼維護（CodeEntry）的類別。
    /// <paramref name="WarehouseProperty"/>：儲位所屬倉庫取自同一筆資料的哪個欄位（儲位主鍵是倉庫＋儲位）。
    /// <paramref name="CheckActive"/>：false＝只驗存在與廠別，不驗啟用（系統也會寫入、且不該因主檔停用而失敗者，例如月結）。
    /// <paramref name="CheckPlant"/>：false＝不比本廠（跨廠調撥的目的倉庫屬於目的廠）。
    /// <paramref name="TypeProperty"/>：<see cref="ReferenceMaster.SourceDocument"/> 的單據種類取自同一筆資料的哪個欄位。</para>
    /// </summary>
    public readonly record struct ReferenceRule(
        Type Entity, string Property, ReferenceMaster Master,
        string? Category = null, string? WarehouseProperty = null, bool CheckActive = true, bool CheckPlant = true,
        string? TypeProperty = null);

    /// <summary>
    /// 刻意不檢查的參照欄位與理由（守門測試 R41 要求每個參照欄位非規則即豁免）。
    /// 以屬性宣告在 <see cref="ReferenceRules"/> 上：理由是給開發者看的說明，不是使用者訊息。
    /// </summary>
    [AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
    public sealed class ReferenceExemptAttribute(Type entity, string property, string reason) : Attribute
    {
        public Type Entity { get; } = entity;
        public string Property { get; } = property;
        public string Reason { get; } = reason;
    }

    public enum ReferenceProblem { NotFound, OtherPlant, Inactive }

    public readonly record struct ReferenceViolation(
        string Entity, string Property, ReferenceMaster Master, string Value, ReferenceProblem Problem);

    /// <summary>既有資料盤點的一筆結果：<paramref name="Count"/> 列資料帶著同一個不合格的值。</summary>
    public readonly record struct ReferenceAuditFinding(ReferenceViolation Violation, string? Plant, int Count);

    /// <summary>存檔時參照欄位不通過檢查。訊息已在地化，可直接顯示給使用者。</summary>
    public sealed class ReferenceValidationException : Exception
    {
        public IReadOnlyList<ReferenceViolation> Violations { get; }

        public ReferenceValidationException(IReadOnlyList<ReferenceViolation> violations)
            : base(string.Join("\n", violations.Select(ReferenceValidator.Describe)))
            => Violations = violations;
    }

    /// <summary>
    /// 下拉參照欄位的伺服器端有效性檢查：存檔前掃 ChangeTracker 的新增／修改實體，
    /// 依 <see cref="ReferenceRules"/> 確認每個參照值存在、屬本廠、仍可用。
    ///
    /// <para><b>只驗有變更的值</b>（2026-10-02 定案）：新增列全驗；修改列只驗目前值與原始值不同的欄位。
    /// 舊單據引用的主檔後來停用了，不影響修改這張單的其他欄位。⚠️ 不看 <c>IsModified</c>——
    /// Identity 的 Update 會把整列標成已修改，必須比值。</para>
    ///
    /// <para><b>同一次存檔中新增的主檔視為存在</b>（例如匯入時先建品號再建明細）。</para>
    ///
    /// <para><b>廠別</b>：實體本身有 PlantId 就比它；明細列（本身不分廠）比 DbContext 的 CurrentPlantId；
    /// 兩者皆空（背景作業）時略過廠別、只驗存在與可用。</para>
    ///
    /// <para><b>引用來源單</b>（採購單引用請購單、出貨單引用訂單…）用同一套規則：單據要存在、要屬本廠。
    /// 來源單號由請求帶入，而存檔時會直接改寫來源單的已收、已出數量，明細表又沒有廠別欄位、全域過濾對它不生效——
    /// 沒有這道檢查，甲廠的人填乙廠的單號就能改到乙廠的單。明細列比單頭的廠別。
    /// 存檔前就會用到來源單數量的地方（超量訊息、中途存檔），另外先呼叫 <see cref="EnsureDocumentsAsync"/>。</para>
    ///
    /// <para>空值不在此檢查——必填與否是另一件事，由各自的驗證處理。</para>
    /// </summary>
    public static class ReferenceValidator
    {
        private sealed record Request(ReferenceRule Rule, string Entity, string Key, string Display, string? Plant, int Count = 1);
        private sealed record MasterRow(string Key, string? PlantId, bool Usable);

        public static async Task EnsureValidAsync(ApplicationDbContext db, CancellationToken ct = default)
        {
            var violations = await ValidateAsync(db, ct);
            if (violations.Count > 0) throw new ReferenceValidationException(violations);
        }

        public static async Task<IReadOnlyList<ReferenceViolation>> ValidateAsync(ApplicationDbContext db, CancellationToken ct = default)
        {
            var requests = new List<Request>();
            var entries = db.ChangeTracker.Entries().ToList();
            Dictionary<string, ReferenceMaster>? inventorySources = null;
            foreach (var entry in entries)
            {
                if (entry.State is not (EntityState.Added or EntityState.Modified)) continue;
                var rules = ReferenceRules.For(entry.Metadata.ClrType);
                if (rules.Count == 0) continue;

                var plant = (entry.Entity as IPlantEntity)?.PlantId is { Length: > 0 } p ? p : db.CurrentPlantId;
                foreach (var declared in rules)
                {
                    var rule = declared;
                    var value = Current(entry, rule.Property);
                    if (string.IsNullOrWhiteSpace(value)) continue;

                    var wh = rule.WarehouseProperty == null ? null : Current(entry, rule.WarehouseProperty);
                    if (entry.State == EntityState.Modified
                        && !Changed(entry, rule.Property)
                        && (rule.WarehouseProperty == null || !Changed(entry, rule.WarehouseProperty))
                        && (rule.TypeProperty == null || !Changed(entry, rule.TypeProperty)))
                        continue;

                    var rulePlant = plant;
                    if (IsDocument(rule.Master))
                    {
                        var header = entry.Entity is IPlantEntity ? null : HeaderOf(entries, entry, rule.Property);
                        if ((header?.Entity as IPlantEntity)?.PlantId is { Length: > 0 } hp) rulePlant = hp;

                        if (rule.Master == ReferenceMaster.SourceDocument)
                        {
                            if (!SourceDocumentTypes.TryGetValue(Current(entry, rule.TypeProperty!) ?? "", out var type)) continue;
                            rule = rule with { Master = type };
                        }
                        else if (rule.Master == ReferenceMaster.InventorySource)
                        {
                            inventorySources ??= await InventorySourcesAsync(db, ct);
                            if (header == null || !inventorySources.TryGetValue(Current(header, TypeCodeProperty) ?? "", out var type)) continue;
                            rule = rule with { Master = type };
                        }
                    }

                    var key = rule.Master switch
                    {
                        ReferenceMaster.StorageLocation => $"{wh}|{value}",
                        ReferenceMaster.CodeEntry => $"{rule.Category}|{value}",
                        _ => value,
                    };
                    var display = rule.Master == ReferenceMaster.StorageLocation ? $"{wh}/{value}" : value;
                    requests.Add(new Request(rule, entry.Metadata.ClrType.Name, key, display, rulePlant));
                }
            }
            if (requests.Count == 0) return Array.Empty<ReferenceViolation>();

            return (await CheckAsync(db, requests, includeAddedInThisSave: true, ct)).Select(x => x.Violation).ToList();
        }

        /// <summary>
        /// 存檔前先核對來源單（判定與存檔檢查相同，不通過丟 <see cref="ReferenceValidationException"/>）。
        /// 用在「還沒存檔就會用到來源單內容」的地方：超量訊息會寫出來源單的數量，在途預留轉換會中途存檔——
        /// 等到存檔才擋，別廠的數量已經給人看到，或已經有一半寫進去。
        /// </summary>
        public static async Task EnsureDocumentsAsync(
            ApplicationDbContext db, ReferenceMaster document, IEnumerable<string?> ids, CancellationToken ct = default)
        {
            var rule = new ReferenceRule(typeof(object), "", document);
            var requests = ids.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct()
                .Select(i => new Request(rule, document.ToString(), i!, i!, db.CurrentPlantId)).ToList();
            if (requests.Count == 0) return;
            var violations = await CheckAsync(db, requests, includeAddedInThisSave: true, ct);
            if (violations.Count > 0) throw new ReferenceValidationException(violations.Select(x => x.Violation).ToList());
        }

        /// <summary>同 <see cref="EnsureDocumentsAsync"/>，單據種類由庫存異動類別的來源類別（TypeCategory）決定；沒有對應種類時不檢查。</summary>
        public static Task EnsureInventorySourceAsync(
            ApplicationDbContext db, string? sourceTypeCategory, string? id, CancellationToken ct = default)
            => InventorySourceDocuments.TryGetValue(sourceTypeCategory ?? "", out var document)
                ? EnsureDocumentsAsync(db, document, [id], ct)
                : Task.CompletedTask;

        /// <summary>
        /// 既有資料盤點（上線前／啟用前用）：把每條規則套到資料庫裡**現有的每一列**，回報哪些值
        /// 現在修改那筆資料時會被擋下。與存檔檢查共用同一套主檔查詢與判定，結果不會兩套標準。
        /// <para>唯讀：只查詢，不改任何資料。<see cref="ReferenceProblem.Inactive"/> 在舊單據上屬正常
        /// （主檔後來停用了，只驗變更值所以不影響修改其他欄位），要處理的是 NotFound 與 OtherPlant。</para>
        /// <para>本身沒有 PlantId 的明細列無從得知所屬廠別，只驗存在與可用（存檔時則比當下廠別）；
        /// 引用來源單的欄位例外，廠別取自單頭。</para>
        /// </summary>
        public static async Task<IReadOnlyList<ReferenceAuditFinding>> AuditAsync(ApplicationDbContext db, CancellationToken ct = default)
        {
            var requests = new List<Request>();
            Dictionary<string, ReferenceMaster>? inventorySources = null;
            foreach (var group in ReferenceRules.Rules.GroupBy(r => r.Entity))
            {
                var entityType = db.Model.FindEntityType(group.Key);
                if (entityType == null) continue;
                var hasPlant = typeof(IPlantEntity).IsAssignableFrom(group.Key);
                foreach (var rule in group)
                {
                    // 引用來源單的明細列：廠別與異動類別取自單頭
                    var headerKey = IsDocument(rule.Master) && !hasPlant ? HeaderKey(entityType, rule.Property) : null;
                    var load = typeof(ReferenceValidator).GetMethod(
                            headerKey == null ? nameof(DistinctValuesAsync) : nameof(DistinctLineValuesAsync),
                            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
                    var values = await (Task<List<StoredValue>>)(headerKey == null
                        ? load.MakeGenericMethod(group.Key).Invoke(null, [db, rule, hasPlant, ct])!
                        : load.MakeGenericMethod(group.Key, headerKey.PrincipalEntityType.ClrType).Invoke(null, [db, rule, headerKey, ct])!);
                    if (rule.Master == ReferenceMaster.InventorySource) inventorySources ??= await InventorySourcesAsync(db, ct);
                    foreach (var v in values)
                    {
                        var checkedRule = rule;
                        if (rule.Master is ReferenceMaster.SourceDocument or ReferenceMaster.InventorySource)
                        {
                            var types = rule.Master == ReferenceMaster.SourceDocument ? SourceDocumentTypes : inventorySources!;
                            if (!types.TryGetValue(v.Type ?? "", out var type)) continue;
                            checkedRule = rule with { Master = type };
                        }
                        var key = rule.Master switch
                        {
                            ReferenceMaster.StorageLocation => $"{v.Warehouse}|{v.Value}",
                            ReferenceMaster.CodeEntry => $"{rule.Category}|{v.Value}",
                            _ => v.Value,
                        };
                        var display = rule.Master == ReferenceMaster.StorageLocation ? $"{v.Warehouse}/{v.Value}" : v.Value;
                        requests.Add(new Request(checkedRule, group.Key.Name, key, display, v.Plant, v.Count));
                    }
                }
            }

            return (await CheckAsync(db, requests, includeAddedInThisSave: false, ct))
                .Select(x => new ReferenceAuditFinding(x.Violation, x.Request.Plant, x.Request.Count))
                .OrderBy(f => f.Violation.Problem == ReferenceProblem.Inactive)
                .ThenBy(f => f.Violation.Entity, StringComparer.Ordinal)
                .ThenBy(f => f.Violation.Property, StringComparer.Ordinal)
                .ThenBy(f => f.Violation.Value, StringComparer.Ordinal)
                .ToList();
        }

        private sealed record StoredValue(string Value, string? Warehouse, string? Plant, int Count, string? Type = null);

        private static async Task<List<StoredValue>> DistinctValuesAsync<T>(
            ApplicationDbContext db, ReferenceRule rule, bool hasPlant, CancellationToken ct) where T : class
        {
            var rows = await db.Set<T>().IgnoreQueryFilters().AsNoTracking()
                .Select(e => new
                {
                    Value = EF.Property<string?>(e, rule.Property),
                    Warehouse = rule.WarehouseProperty == null ? null : EF.Property<string?>(e, rule.WarehouseProperty),
                    Plant = hasPlant ? EF.Property<string?>(e, nameof(IPlantEntity.PlantId)) : null,
                    Type = rule.TypeProperty == null ? null : EF.Property<string?>(e, rule.TypeProperty),
                })
                .Where(x => x.Value != null && x.Value != "")
                .GroupBy(x => new { x.Value, x.Warehouse, x.Plant, x.Type })
                .Select(g => new { g.Key.Value, g.Key.Warehouse, g.Key.Plant, g.Key.Type, Count = g.Count() })
                .ToListAsync(ct);
            return rows.Where(r => !string.IsNullOrWhiteSpace(r.Value))
                .Select(r => new StoredValue(r.Value!, r.Warehouse, string.IsNullOrEmpty(r.Plant) ? null : r.Plant, r.Count, r.Type))
                .ToList();
        }

        private static async Task<List<StoredValue>> DistinctLineValuesAsync<T, THeader>(
            ApplicationDbContext db, ReferenceRule rule, IForeignKey headerKey, CancellationToken ct)
            where T : class where THeader : class
        {
            string fk = headerKey.Properties.Single().Name, pk = headerKey.PrincipalKey.Properties.Single().Name;
            var byTypeCode = rule.Master == ReferenceMaster.InventorySource;
            var rows = await db.Set<T>().AsNoTracking()
                .Join(db.Set<THeader>().IgnoreQueryFilters(BothFilters),
                    l => EF.Property<string>(l, fk), h => EF.Property<string>(h, pk),
                    (l, h) => new
                    {
                        Value = EF.Property<string?>(l, rule.Property),
                        Plant = EF.Property<string?>(h, nameof(IPlantEntity.PlantId)),
                        Type = byTypeCode ? EF.Property<string?>(h, TypeCodeProperty)
                             : rule.TypeProperty == null ? null : EF.Property<string?>(l, rule.TypeProperty),
                    })
                .Where(x => x.Value != null && x.Value != "")
                .GroupBy(x => new { x.Value, x.Plant, x.Type })
                .Select(g => new { g.Key.Value, g.Key.Plant, g.Key.Type, Count = g.Count() })
                .ToListAsync(ct);
            return rows.Where(r => !string.IsNullOrWhiteSpace(r.Value))
                .Select(r => new StoredValue(r.Value!, null, string.IsNullOrEmpty(r.Plant) ? null : r.Plant, r.Count, r.Type))
                .ToList();
        }

        private static async Task<List<(Request Request, ReferenceViolation Violation)>> CheckAsync(
            ApplicationDbContext db, List<Request> requests, bool includeAddedInThisSave, CancellationToken ct)
        {
            var violations = new List<(Request, ReferenceViolation)>();
            foreach (var group in requests.GroupBy(r => r.Rule.Master))
            {
                var keys = group.Select(r => r.Key).Distinct().ToList();
                var loaded = await LoadAsync(db, group.Key, keys, ct);
                var rows = (includeAddedInThisSave ? loaded.Concat(AddedInThisSave(db, group.Key)) : loaded)
                    .ToLookup(r => r.Key, StringComparer.Ordinal);

                foreach (var r in group)
                {
                    var problem = Evaluate(rows[r.Key].ToList(), IsPlantScoped(r.Rule.Master) && r.Rule.CheckPlant ? r.Plant : null);
                    if (problem == ReferenceProblem.Inactive && !r.Rule.CheckActive) problem = null;
                    if (problem != null)
                        violations.Add((r, new ReferenceViolation(r.Entity, r.Rule.Property, r.Rule.Master, r.Display, problem.Value)));
                }
            }
            return violations;
        }

        /// <summary>在地化的單筆說明，例如「機台「M01」已停用或廢棄」。</summary>
        /// <remarks>鍵逐一寫成靜態字串（不用 "RefVal_" + 列舉值 組字），資源鍵守門才看得到每一個鍵。</remarks>
        public static string Describe(ReferenceViolation v)
        {
            var master = v.Master switch
            {
                ReferenceMaster.Product => PzText.Get("RefMaster_Product"),
                ReferenceMaster.Company => PzText.Get("RefMaster_Company"),
                ReferenceMaster.Uom => PzText.Get("RefMaster_Uom"),
                ReferenceMaster.Currency => PzText.Get("RefMaster_Currency"),
                ReferenceMaster.Tax => PzText.Get("RefMaster_Tax"),
                ReferenceMaster.Container => PzText.Get("RefMaster_Container"),
                ReferenceMaster.Instrument => PzText.Get("RefMaster_Instrument"),
                ReferenceMaster.Warehouse => PzText.Get("RefMaster_Warehouse"),
                ReferenceMaster.StorageLocation => PzText.Get("RefMaster_StorageLocation"),
                ReferenceMaster.WorkCenter => PzText.Get("RefMaster_WorkCenter"),
                ReferenceMaster.Machine => PzText.Get("RefMaster_Machine"),
                ReferenceMaster.MachineOrLine => PzText.Get("RefMaster_MachineOrLine"),
                ReferenceMaster.Tooling => PzText.Get("RefMaster_Tooling"),
                ReferenceMaster.Routing => PzText.Get("RefMaster_Routing"),
                ReferenceMaster.ShiftGroup => PzText.Get("RefMaster_ShiftGroup"),
                ReferenceMaster.AccountingPeriod => PzText.Get("RefMaster_AccountingPeriod"),
                ReferenceMaster.CodeEntry => PzText.Get("RefMaster_CodeEntry"),
                ReferenceMaster.Shift => PzText.Get("RefMaster_Shift"),
                ReferenceMaster.Plant => PzText.Get("RefMaster_Plant"),
                ReferenceMaster.ChartOfAccount => PzText.Get("RefMaster_ChartOfAccount"),
                ReferenceMaster.User => PzText.Get("RefMaster_User"),
                ReferenceMaster.BankAccount => PzText.Get("RefMaster_BankAccount"),
                ReferenceMaster.DefectCode => PzText.Get("RefMaster_DefectCode"),
                ReferenceMaster.ProductCategory => PzText.Get("RefMaster_ProductCategory"),
                ReferenceMaster.Organization => PzText.Get("RefMaster_Organization"),
                ReferenceMaster.PurchaseRequest => PzText.Get("RefMaster_PurchaseRequest"),
                ReferenceMaster.PurchaseOrder => PzText.Get("RefMaster_PurchaseOrder"),
                ReferenceMaster.GoodsReceipt => PzText.Get("RefMaster_GoodsReceipt"),
                ReferenceMaster.OutsourcePurchaseOrder => PzText.Get("RefMaster_OutsourcePurchaseOrder"),
                ReferenceMaster.SalesOrder => PzText.Get("RefMaster_SalesOrder"),
                ReferenceMaster.GoodsShipment => PzText.Get("RefMaster_GoodsShipment"),
                ReferenceMaster.SalesOrInternalOrder => PzText.Get("RefMaster_SalesOrInternalOrder"),
                ReferenceMaster.MrpRun => PzText.Get("RefMaster_MrpRun"),
                ReferenceMaster.ProductionBatch => PzText.Get("RefMaster_ProductionBatch"),
                ReferenceMaster.WorkOrder => PzText.Get("RefMaster_WorkOrder"),
                ReferenceMaster.Dispatch => PzText.Get("RefMaster_Dispatch"),
                ReferenceMaster.ProductionReport => PzText.Get("RefMaster_ProductionReport"),
                ReferenceMaster.InspectionOrder => PzText.Get("RefMaster_InspectionOrder"),
                ReferenceMaster.NonConformanceReport => PzText.Get("RefMaster_NonConformanceReport"),
                ReferenceMaster.AnyReceipt => PzText.Get("RefMaster_AnyReceipt"),
                ReferenceMaster.APInvoice => PzText.Get("RefMaster_APInvoice"),
                ReferenceMaster.ARInvoice => PzText.Get("RefMaster_ARInvoice"),
                ReferenceMaster.ApprovalTemplate => PzText.Get("RefMaster_ApprovalTemplate"),
                ReferenceMaster.LoanDoc => PzText.Get("RefMaster_LoanDoc"),
                ReferenceMaster.SampleDoc => PzText.Get("RefMaster_SampleDoc"),
                ReferenceMaster.ReworkMaterialDoc => PzText.Get("RefMaster_ReworkMaterialDoc"),
                ReferenceMaster.OutsourceMaterialDoc => PzText.Get("RefMaster_OutsourceMaterialDoc"),
                ReferenceMaster.ScrapDoc => PzText.Get("RefMaster_ScrapDoc"),
                ReferenceMaster.StockAdjustment => PzText.Get("RefMaster_StockAdjustment"),
                ReferenceMaster.StockTransfer => PzText.Get("RefMaster_StockTransfer"),
                ReferenceMaster.SourceDocument or ReferenceMaster.InventorySource => PzText.Get("RefMaster_SourceDocument"),
                _ => v.Master.ToString(),
            };
            // 別廠的單據與不存在的單據用同一句話：不透露別廠有沒有這張單
            if (IsDocument(v.Master)) return PzText.Get("RefVal_DocumentNotInPlant", master, v.Value);
            return v.Problem switch
            {
                ReferenceProblem.NotFound => PzText.Get("RefVal_NotFound", master, v.Value),
                ReferenceProblem.OtherPlant => PzText.Get("RefVal_OtherPlant", master, v.Value),
                _ => PzText.Get("RefVal_Inactive", master, v.Value),
            };
        }

        private static ReferenceProblem? Evaluate(List<MasterRow> rows, string? plant)
        {
            if (rows.Count == 0) return ReferenceProblem.NotFound;
            if (plant != null)
            {
                rows = rows.Where(r => r.PlantId == null || r.PlantId == plant).ToList();
                if (rows.Count == 0) return ReferenceProblem.OtherPlant;
            }
            return rows.Any(r => r.Usable) ? null : ReferenceProblem.Inactive;
        }

        private static bool IsPlantScoped(ReferenceMaster m) => m is
            ReferenceMaster.Warehouse or ReferenceMaster.StorageLocation or ReferenceMaster.WorkCenter
            or ReferenceMaster.Machine or ReferenceMaster.MachineOrLine or ReferenceMaster.Tooling or ReferenceMaster.Routing
            or ReferenceMaster.ShiftGroup or ReferenceMaster.Shift or ReferenceMaster.AccountingPeriod
            or ReferenceMaster.Organization or ReferenceMaster.BankAccount
            || Documents.ContainsKey(m);

        // ── 引用來源單 ────────────────────────────────────────────────────────

        private const string TypeCodeProperty = "TypeCode";
        private static readonly string[] BothFilters = [QueryFilterNames.Plant, QueryFilterNames.DataAuth];

        /// <summary>單據種類 → 資料表。一種單據對到多張表的是「哪一張都可以」。</summary>
        private static readonly Dictionary<ReferenceMaster, DocumentTable[]> Documents = new()
        {
            [ReferenceMaster.PurchaseRequest] = [new DocumentTable<PurchaseRequest>()],
            [ReferenceMaster.PurchaseOrder] = [new DocumentTable<PurchaseOrder>()],
            [ReferenceMaster.GoodsReceipt] = [new DocumentTable<GoodsReceipt>()],
            [ReferenceMaster.OutsourcePurchaseOrder] = [new DocumentTable<OutsourcePurchaseOrder>()],
            [ReferenceMaster.SalesOrder] = [new DocumentTable<SalesOrder>()],
            [ReferenceMaster.GoodsShipment] = [new DocumentTable<GoodsShipment>()],
            [ReferenceMaster.SalesOrInternalOrder] = [new DocumentTable<SalesOrder>(), new DocumentTable<InternalOrder>()],
            [ReferenceMaster.MrpRun] = [new DocumentTable<MrpRun>()],
            [ReferenceMaster.ProductionBatch] = [new DocumentTable<ProductionBatch>()],
            [ReferenceMaster.WorkOrder] = [new DocumentTable<WorkOrder>()],
            [ReferenceMaster.Dispatch] = [new DocumentTable<Dispatch>()],
            [ReferenceMaster.ProductionReport] = [new DocumentTable<ProductionReport>()],
            [ReferenceMaster.InspectionOrder] = [new DocumentTable<InspectionOrder>()],
            [ReferenceMaster.NonConformanceReport] = [new DocumentTable<NonConformanceReport>()],
            [ReferenceMaster.AnyReceipt] = [new DocumentTable<GoodsReceipt>(), new DocumentTable<OutsourceReceipt>()],
            [ReferenceMaster.APInvoice] = [new DocumentTable<APInvoice>()],
            [ReferenceMaster.ARInvoice] = [new DocumentTable<ARInvoice>()],
            [ReferenceMaster.ApprovalTemplate] = [new DocumentTable<ApprovalTemplate>()],
            [ReferenceMaster.LoanDoc] = [new DocumentTable<LoanDoc>()],
            [ReferenceMaster.SampleDoc] = [new DocumentTable<SampleDoc>()],
            [ReferenceMaster.ReworkMaterialDoc] = [new DocumentTable<ReworkMaterialDoc>()],
            [ReferenceMaster.OutsourceMaterialDoc] = [new DocumentTable<OutsourceMaterialDoc>()],
            [ReferenceMaster.ScrapDoc] = [new DocumentTable<ScrapDoc>()],
            [ReferenceMaster.StockAdjustment] = [new DocumentTable<StockAdjustment>()],
            [ReferenceMaster.StockTransfer] = [new DocumentTable<StockTransfer>()],
        };

        /// <summary>SourceDocType／SourceType 的值 → 單據種類。只列有程式會照著去查來源單的值；
        /// 其餘（Manual、自由輸入的文字）只是備註。</summary>
        public static readonly IReadOnlyDictionary<string, ReferenceMaster> SourceDocumentTypes = new Dictionary<string, ReferenceMaster>(StringComparer.Ordinal)
        {
            ["WorkOrder"] = ReferenceMaster.WorkOrder,
            ["OutsourcePurchaseOrder"] = ReferenceMaster.OutsourcePurchaseOrder,
            ["OPO"] = ReferenceMaster.OutsourcePurchaseOrder,          // 進貨單的寫法
            ["SalesOrder"] = ReferenceMaster.SalesOrder,
            ["Dispatch"] = ReferenceMaster.Dispatch,
            ["ProductionBatch"] = ReferenceMaster.ProductionBatch,
            ["ProductionReport"] = ReferenceMaster.ProductionReport,
            ["InspectionOrder"] = ReferenceMaster.InspectionOrder,
            ["GoodsReceipt"] = ReferenceMaster.AnyReceipt,
        };

        /// <summary>異動類別的 TypeCategory → 單據種類，與 InventoryPostingService.UpdateSourceClearedQtyAsync 的分支一致。</summary>
        public static readonly IReadOnlyDictionary<string, ReferenceMaster> InventorySourceDocuments = new Dictionary<string, ReferenceMaster>(StringComparer.Ordinal)
        {
            ["Loan"] = ReferenceMaster.LoanDoc,
            ["Sample"] = ReferenceMaster.SampleDoc,
            ["Scrap"] = ReferenceMaster.ScrapDoc,
            ["Adjustment"] = ReferenceMaster.StockAdjustment,
            ["Outsource"] = ReferenceMaster.OutsourceMaterialDoc,
            ["Rework"] = ReferenceMaster.ReworkMaterialDoc,
            ["Transfer"] = ReferenceMaster.StockTransfer,
            ["Purchase"] = ReferenceMaster.GoodsReceipt,
        };

        /// <summary>引用來源單的規則（含種類要另外查的兩種）。</summary>
        public static bool IsDocument(ReferenceMaster m) =>
            m is ReferenceMaster.SourceDocument or ReferenceMaster.InventorySource || Documents.ContainsKey(m);

        /// <summary>異動類別代碼 → 它的來源類別對應的單據種類。</summary>
        private static async Task<Dictionary<string, ReferenceMaster>> InventorySourcesAsync(ApplicationDbContext db, CancellationToken ct)
        {
            var types = await db.Set<InventoryTransactionType>().AsNoTracking()
                .Where(t => t.SourceType != null)
                .Select(t => new { t.TypeCode, Category = t.SourceType!.TypeCategory }).ToListAsync(ct);
            return types.Where(t => InventorySourceDocuments.ContainsKey(t.Category ?? ""))
                .ToDictionary(t => t.TypeCode, t => InventorySourceDocuments[t.Category!]);
        }

        /// <summary>明細列指向單頭的外鍵：對方有廠別、且把這一列收在集合裡。被檢查的欄位自己不算
        /// （付款核銷同時掛在付款單與發票下，單頭是付款單）。</summary>
        private static IForeignKey? HeaderKey(IEntityType line, string property) =>
            line.GetForeignKeys().FirstOrDefault(k => k.Properties.Count == 1 && k.Properties[0].Name != property
                && k.PrincipalToDependent?.IsCollection == true
                && typeof(IPlantEntity).IsAssignableFrom(k.PrincipalEntityType.ClrType));

        private static EntityEntry? HeaderOf(List<EntityEntry> entries, EntityEntry line, string property)
        {
            if (HeaderKey(line.Metadata, property) is not { } k) return null;
            var id = Current(line, k.Properties[0].Name);
            var pk = k.PrincipalKey.Properties[0].Name;
            return entries.FirstOrDefault(e => e.Metadata == k.PrincipalEntityType && Current(e, pk) == id);
        }

        private abstract class DocumentTable
        {
            public abstract Task<List<MasterRow>> LoadAsync(ApplicationDbContext db, List<string> ids, CancellationToken ct);
            public abstract IEnumerable<MasterRow> Added(ApplicationDbContext db);
        }

        private sealed class DocumentTable<T> : DocumentTable where T : class, IPlantEntity
        {
            private static string Key(ApplicationDbContext db) =>
                db.Model.FindEntityType(typeof(T))!.FindPrimaryKey()!.Properties.Single().Name;

            // 資料權限（組織路徑、建立角色）也一併略過：看不看得到那張單是另一回事，這裡只核對廠別
            public override async Task<List<MasterRow>> LoadAsync(ApplicationDbContext db, List<string> ids, CancellationToken ct)
            {
                var key = Key(db);
                var rows = await db.Set<T>().IgnoreQueryFilters(BothFilters).AsNoTracking()
                    .Where(x => ids.Contains(EF.Property<string>(x, key)))
                    .Select(x => new { Id = EF.Property<string>(x, key), Plant = EF.Property<string?>(x, nameof(IPlantEntity.PlantId)) })
                    .ToListAsync(ct);
                return rows.Select(r => new MasterRow(r.Id, r.Plant, true)).ToList();
            }

            public override IEnumerable<MasterRow> Added(ApplicationDbContext db)
            {
                var key = Key(db);
                return db.ChangeTracker.Entries<T>().Where(e => e.State == EntityState.Added)
                    .Select(e => new MasterRow(Current(e, key) ?? "", e.Entity.PlantId ?? db.CurrentPlantId, true));
            }
        }

        private static string? Current(EntityEntry entry, string property) =>
            entry.Property(property).CurrentValue as string;

        private static bool Changed(EntityEntry entry, string property)
        {
            var p = entry.Property(property);
            return !string.Equals(p.OriginalValue as string, p.CurrentValue as string, StringComparison.Ordinal);
        }

        // ── 主檔查詢：一次存檔每種主檔最多一次查詢；IgnoreQueryFilters，廠別由 Evaluate 自己比 ──

        private static async Task<List<MasterRow>> LoadAsync(
            ApplicationDbContext db, ReferenceMaster master, List<string> keys, CancellationToken ct)
        {
            if (Documents.TryGetValue(master, out var tables))
            {
                var found = new List<MasterRow>();
                foreach (var table in tables) found.AddRange(await table.LoadAsync(db, keys, ct));
                return found;
            }
            switch (master)
            {
                case ReferenceMaster.Product:
                    return await db.Set<Product>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.ProductCode))
                        .Select(x => new MasterRow(x.ProductCode, null, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Company:
                    return await db.Set<Company>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.CompanyCode))
                        .Select(x => new MasterRow(x.CompanyCode, null, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Uom:
                    return await db.Set<Uom>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.UomCode))
                        .Select(x => new MasterRow(x.UomCode, null, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Currency:
                    return await db.Set<Currency>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.CurrencyCode))
                        .Select(x => new MasterRow(x.CurrencyCode, null, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Tax:
                    return await db.Set<Tax>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.TaxCode))
                        .Select(x => new MasterRow(x.TaxCode, null, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Container:
                    return await db.Set<Container>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.ContainerCode))
                        .Select(x => new MasterRow(x.ContainerCode, null, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Instrument:
                    return await db.Set<Instrument>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.InstrumentCode))
                        .Select(x => new MasterRow(x.InstrumentCode, null, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Warehouse:
                    return await db.Set<Warehouse>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.WhCode))
                        .Select(x => new MasterRow(x.WhCode, x.PlantId, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.WorkCenter:
                    return await db.Set<WorkCenter>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.WorkCenterCode))
                        .Select(x => new MasterRow(x.WorkCenterCode, x.PlantId, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Tooling:
                    return await db.Set<Tooling>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.ToolingCode))
                        .Select(x => new MasterRow(x.ToolingCode, x.PlantId, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Routing:
                    return await db.Set<Routing>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.RoutingId))
                        .Select(x => new MasterRow(x.RoutingId, x.PlantId, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.ShiftGroup:
                    return await db.Set<ShiftGroup>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.GroupCode))
                        .Select(x => new MasterRow(x.GroupCode, x.PlantId, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.User:
                    // 使用者主檔沒有停用欄位（鎖定是暫時性的登入保護，不代表離職）：只驗存在
                    return await db.Users.AsNoTracking().Where(x => keys.Contains(x.Id))
                        .Select(x => new MasterRow(x.Id, null, true)).ToListAsync(ct);
                case ReferenceMaster.ChartOfAccount:
                    return await db.Set<ChartOfAccount>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.AccountCode))
                        .Select(x => new MasterRow(x.AccountCode, null, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.BankAccount:
                    return await db.Set<BankAccount>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.AccountId))
                        .Select(x => new MasterRow(x.AccountId, x.PlantId, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Plant:
                    // 廠別主檔沒有啟用欄位：只驗存在
                    return await db.Set<Plant>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.Id))
                        .Select(x => new MasterRow(x.Id, null, true)).ToListAsync(ct);
                case ReferenceMaster.DefectCode:
                    return await db.Set<DefectCode>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.Code))
                        .Select(x => new MasterRow(x.Code, null, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Shift:
                    return await db.Set<Shift>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.ShiftCode))
                        .Select(x => new MasterRow(x.ShiftCode, x.PlantId, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.ProductCategory:
                    return await db.Set<ProductCategory>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.CategoryCode))
                        .Select(x => new MasterRow(x.CategoryCode, null, x.IsActive)).ToListAsync(ct);
                case ReferenceMaster.Organization:
                {
                    // 組織單位的廠別可為空、沿上層繼承（同 InternalOrderController.GetEffectivePlantId）；
                    // 表很小，整表載入後在記憶體走上層。繼承到最上層仍為空＝全公司共用單位，任何廠都可用。
                    var units = await db.Set<OrganizationUnit>().IgnoreQueryFilters().AsNoTracking()
                        .Select(x => new { x.Id, x.ParentId, x.PlantId }).ToListAsync(ct);
                    var byId = units.ToDictionary(u => u.Id);
                    string? Effective(string id)
                    {
                        for (var depth = 0; depth < 32 && byId.TryGetValue(id, out var u); depth++)
                        {
                            if (!string.IsNullOrEmpty(u.PlantId)) return u.PlantId;
                            if (string.IsNullOrEmpty(u.ParentId)) return null;
                            id = u.ParentId;
                        }
                        return null;
                    }
                    return keys.Where(byId.ContainsKey).Select(k => new MasterRow(k, Effective(k), true)).ToList();
                }
                case ReferenceMaster.AccountingPeriod:
                    // 主鍵 (PeriodId, PlantId)：同一期間各廠一列，由 Evaluate 依廠別挑
                    return await db.Set<AccountingPeriod>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.PeriodId))
                        .Select(x => new MasterRow(x.PeriodId, x.PlantId, true)).ToListAsync(ct);
                case ReferenceMaster.Machine:
                    // WorkCenterMachine 不是 IPlantEntity，廠別經由工作中心；同代碼可能掛在多個工作中心
                    return await db.Set<WorkCenterMachine>().IgnoreQueryFilters().AsNoTracking().Where(x => keys.Contains(x.MachineCode))
                        .Select(x => new MasterRow(x.MachineCode, x.WorkCenter!.PlantId, x.MachineStatus != MachineStatus.Retired))
                        .ToListAsync(ct);
                case ReferenceMaster.MachineOrLine:
                {
                    var machines = await LoadAsync(db, ReferenceMaster.Machine, keys, ct);
                    var lines = await db.Set<WorkCenter>().IgnoreQueryFilters().AsNoTracking()
                        .Where(x => x.IsProductionLine && keys.Contains(x.WorkCenterCode))
                        .Select(x => new MasterRow(x.WorkCenterCode, x.PlantId, x.IsActive)).ToListAsync(ct);
                    return machines.Concat(lines).ToList();
                }
                case ReferenceMaster.StorageLocation:
                {
                    // 主鍵 (WhCode, LocationCode)，沒有 PlantId（見 R30）：廠別取所屬倉庫
                    var locs = keys.Select(k => k.Split('|', 2)[1]).Distinct().ToList();
                    var rows = await db.Set<StorageLocation>().IgnoreQueryFilters().AsNoTracking()
                        .Where(x => locs.Contains(x.LocationCode))
                        .Select(x => new { x.WhCode, x.LocationCode, x.Warehouse!.PlantId, x.IsActive })
                        .ToListAsync(ct);
                    return rows.Select(x => new MasterRow($"{x.WhCode}|{x.LocationCode}", x.PlantId, x.IsActive))
                        .Where(r => keys.Contains(r.Key)).ToList();
                }
                case ReferenceMaster.CodeEntry:
                {
                    var codes = keys.Select(k => k.Split('|', 2)[1]).Distinct().ToList();
                    var rows = await db.Set<CodeEntry>().IgnoreQueryFilters().AsNoTracking()
                        .Where(x => codes.Contains(x.Code))
                        .Select(x => new { x.Category, x.Code, x.IsActive })
                        .ToListAsync(ct);
                    return rows.Select(x => new MasterRow($"{x.Category}|{x.Code}", null, x.IsActive))
                        .Where(r => keys.Contains(r.Key)).ToList();
                }
                default:
                    throw new NotSupportedException($"Unsupported reference master: {master}");
            }
        }

        /// <summary>同一次存檔中新增、尚未寫入 DB 的主檔。</summary>
        private static IEnumerable<MasterRow> AddedInThisSave(ApplicationDbContext db, ReferenceMaster master)
        {
            IEnumerable<T> Added<T>() where T : class =>
                db.ChangeTracker.Entries<T>().Where(e => e.State == EntityState.Added).Select(e => e.Entity);

            if (Documents.TryGetValue(master, out var tables)) return tables.SelectMany(t => t.Added(db)).ToList();

            return master switch
            {
                ReferenceMaster.Product => Added<Product>().Select(x => new MasterRow(x.ProductCode, null, x.IsActive)),
                ReferenceMaster.Company => Added<Company>().Select(x => new MasterRow(x.CompanyCode, null, x.IsActive)),
                ReferenceMaster.Uom => Added<Uom>().Select(x => new MasterRow(x.UomCode, null, x.IsActive)),
                ReferenceMaster.Currency => Added<Currency>().Select(x => new MasterRow(x.CurrencyCode, null, x.IsActive)),
                ReferenceMaster.Tax => Added<Tax>().Select(x => new MasterRow(x.TaxCode, null, x.IsActive)),
                ReferenceMaster.Container => Added<Container>().Select(x => new MasterRow(x.ContainerCode, null, x.IsActive)),
                ReferenceMaster.Instrument => Added<Instrument>().Select(x => new MasterRow(x.InstrumentCode, null, x.IsActive)),
                ReferenceMaster.Warehouse => Added<Warehouse>().Select(x => new MasterRow(x.WhCode, x.PlantId ?? db.CurrentPlantId, x.IsActive)),
                ReferenceMaster.WorkCenter => Added<WorkCenter>().Select(x => new MasterRow(x.WorkCenterCode, x.PlantId ?? db.CurrentPlantId, x.IsActive)),
                ReferenceMaster.Tooling => Added<Tooling>().Select(x => new MasterRow(x.ToolingCode, x.PlantId ?? db.CurrentPlantId, x.IsActive)),
                ReferenceMaster.Routing => Added<Routing>().Select(x => new MasterRow(x.RoutingId, x.PlantId ?? db.CurrentPlantId, x.IsActive)),
                ReferenceMaster.ShiftGroup => Added<ShiftGroup>().Select(x => new MasterRow(x.GroupCode, x.PlantId ?? db.CurrentPlantId, x.IsActive)),
                ReferenceMaster.User => Added<ApplicationUser>().Select(x => new MasterRow(x.Id, null, true)),
                ReferenceMaster.ChartOfAccount => Added<ChartOfAccount>().Select(x => new MasterRow(x.AccountCode, null, x.IsActive)),
                ReferenceMaster.BankAccount => Added<BankAccount>().Select(x => new MasterRow(x.AccountId, x.PlantId ?? db.CurrentPlantId, x.IsActive)),
                ReferenceMaster.Plant => Added<Plant>().Select(x => new MasterRow(x.Id, null, true)),
                ReferenceMaster.DefectCode => Added<DefectCode>().Select(x => new MasterRow(x.Code, null, x.IsActive)),
                ReferenceMaster.Shift => Added<Shift>().Select(x => new MasterRow(x.ShiftCode, x.PlantId ?? db.CurrentPlantId, x.IsActive)),
                ReferenceMaster.ProductCategory => Added<ProductCategory>().Select(x => new MasterRow(x.CategoryCode, null, x.IsActive)),
                ReferenceMaster.Organization => Added<OrganizationUnit>().Select(x => new MasterRow(x.Id, x.PlantId, true)),
                ReferenceMaster.AccountingPeriod => Added<AccountingPeriod>().Select(x => new MasterRow(x.PeriodId, x.PlantId ?? db.CurrentPlantId, true)),
                ReferenceMaster.Machine or ReferenceMaster.MachineOrLine =>
                    Added<WorkCenterMachine>().Select(x => new MasterRow(x.MachineCode, null, x.MachineStatus != MachineStatus.Retired)),
                ReferenceMaster.StorageLocation => Added<StorageLocation>().Select(x => new MasterRow($"{x.WhCode}|{x.LocationCode}", null, x.IsActive)),
                ReferenceMaster.CodeEntry => Added<CodeEntry>().Select(x => new MasterRow($"{x.Category}|{x.Code}", null, x.IsActive)),
                _ => Enumerable.Empty<MasterRow>(),
            };
        }
    }
}
