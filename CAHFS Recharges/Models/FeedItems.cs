using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace CAHFS_Recharges.Models
{
    [Table("C_AE_Feed_Items")]
    public class FeedItem
    {
        [Key]
        [Column("recordID")]
        public Guid RecordID { get; set; }

        [Column("orginalDocNumber")]
        public string OrignalDocNumber { get; set; } = null!;

        /// <summary>GP SOP10106.USERDEF1 (Accession No.). Used for Glide UdfString3 when present.</summary>
        [Column("AccessionNumber")]
        public string? AccessionNumber { get; set; }

        [Column("DebitChartString")]
        public string? DebitChartString { get; set; }

        [Column("CreditChartString")]
        public string? CreditChartString { get; set; }

        [Column("transactionDate")]
        public DateTime TransactionDate { get; set; }

        [Column("TestCode")]
        public string? TestCode { get; set; }

        [Column("TestName")]
        public string? TestName { get; set; }

        [Column("quantity")]
        public int? Quantity { get; set; }

        [Column("unitPrice")]
        public decimal? UnitPrice { get; set; }

        [Column("totalCharge")]
        public decimal TotalCharge { get; set; }

        [Column("batchID")]
        public Guid BatchID { get; set; }

        [Column("clientID")]
        public string? ClientID { get; set; }

        [Column("Client_Name")]
        public string? ClientName { get; set; }

        [Column("Organization_Name")]
        public string? OrganizationName { get; set; }

        [Column("systemID")]
        public int SystemID { get; set; }

        [Column("DebitStringValid")]
        public string? DebitStringValid { get; set; }

        [Column("CreditStringValid")]
        public string? CreditStringValid { get; set; }

        /// <summary>GL or PPM — set at load/validate; drives journal glSegmentString vs ppmSegmentString.</summary>
        [Column("DebitSegmentType")]
        [StringLength(10)]
        public string? DebitSegmentType { get; set; }

        /// <summary>GL or PPM — set at load/validate; drives journal glSegmentString vs ppmSegmentString.</summary>
        [Column("CreditSegmentType")]
        [StringLength(10)]
        public string? CreditSegmentType { get; set; }

        [Column("UnprocessedCOAString")]
        public string? UnprocessedCOAString { get; set; }

        [Column("DebitValidationError")]
        public string? DebitValidationError { get; set; }
        [Column("CreditValidationError")]
        public string? CreditValidationError { get; set; }

        /// <summary>When true, item is soft-excluded from validation counts, batch status, and AE payload.</summary>
        [Column("DoNotInclude")]
        public bool DoNotInclude { get; set; }
    }
}
