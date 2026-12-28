using SmartFactory.MES.Modules._Shared;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using SmartFactory.MES.Models;

namespace SmartFactory.MES.Modules.INV.Models
{
    /// <summary>
    /// 庫存異動 Log（不可變：只寫入，絕不修改或刪除。作廢以反向沖銷處理）。
    /// 取代舊版 InventoryMovement。
    /// </summary>
    public class StockMovement : IPlantEntity
    {
        [Key]
        public Guid MovementId { get; set; } = Guid.NewGuid();

        /// <summary>異動類別代號 → FK to InventoryTransactionType</summary>
        [Required, MaxLength(20)]
        public string TypeCode { get; set; } = "";

        /// <summary>異動類別分類（冗餘，提升查詢效率）</summary>
        [MaxLength(20)]
        public string? TypeCategory { get; set; }

        /// <summary>單據編號</summary>
        [Required, MaxLength(30)]
        public string DocNo { get; set; } = "";

        /// <summary>單據行號</summary>
        public int DocLineNo { get; set; }

        /// <summary>來源單號（如採購單號）</summary>
        [MaxLength(30)]
        public string? SourceDocNo { get; set; }

        /// <summary>來源行號</summary>
        public int? SourceDocLineNo { get; set; }

        /// <summary>異動日期（廠別本地業務日期）</summary>
        public DateOnly MovementDate { get; set; }

        [Required, MaxLength(20)]
        public string PlantId { get; set; } = "";

        [Required, MaxLength(50)]
        public string ProductCode { get; set; } = "";

        [Required, MaxLength(20)]
        public string LocationCode { get; set; } = "";

        /// <summary>批號（空字串 = 不追蹤）</summary>
        [MaxLength(50)]
        public string LotNo { get; set; } = "";

        /// <summary>業務單位數量</summary>
        [MaxLength(20)]
        public string UomCode { get; set; } = "";

        [Column(TypeName = "decimal(18,4)")]
        public decimal Qty { get; set; }

        /// <summary>庫存單位</summary>
        [MaxLength(20)]
        public string StockUomCode { get; set; } = "";

        /// <summary>庫存單位數量</summary>
        [Column(TypeName = "decimal(18,4)")]
        public decimal StockQty { get; set; }

        /// <summary>方向 +1=入庫 -1=出庫</summary>
        public int Direction { get; set; }

        /// <summary>異動當下單位成本</summary>
        [Column(TypeName = "decimal(18,6)")]
        public decimal? UnitCost { get; set; }

        /// <summary>= UnitCost × StockQty</summary>
        [Column(TypeName = "decimal(18,4)")]
        public decimal? TotalCost { get; set; }

        [MaxLength(450)]
        public string? CreatedBy { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

        [MaxLength(500)]
        public string? Remark { get; set; }

        // ── 批號追溯鍵（lot-traceability-a1.md D1）──────────────────────────
        // 兩個欄位都**只對追溯起始時間（系統參數 trace_start_utc）之後建立的異動有值**，
        // 舊資料不回填（future-outlook-2027.md §9 #3 裁決）。
        //
        // ⚠️ 不要拿 SourceDocNo 代替：它在各流程填的東西不同（發退料單填自己、出貨填訂單、
        // 銷退填出貨單），而且 VoidDocAsync 靠它回沖來源單據的已沖銷量，不能改語意。

        /// <summary>
        /// 這筆異動是為哪張工單投入、或由哪張工單產出（發料、退料、後沖、完工入庫、委外發料與收回）。
        /// 同一工單的投入與產出由此相連，是追溯圖的「轉換」邊。
        /// </summary>
        [MaxLength(50)]
        public string? WorkOrderId { get; set; }

        /// <summary>
        /// 外部往來對象代碼：採購收貨／退貨與委外填供應商，出貨／銷退填客戶。
        /// 是追溯圖的「交接」邊（從哪家供應商來、往哪個客戶去）。
        /// </summary>
        [MaxLength(50)]
        public string? PartnerCode { get; set; }

        // IPlantEntity
        string? IPlantEntity.PlantId { get => PlantId; set => PlantId = value ?? ""; }
    }
}
