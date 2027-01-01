using SessyCommon.Extensions;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SessyData.Model
{
    /// <summary>An energy supplier. Its terms per start date live in SupplierTerms.</summary>
    public class EnergySupplier : IUpdatable<EnergySupplier>
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public int Id { get; set; }

        public string Name { get; set; } = string.Empty;

        public override string ToString() => Name;

        public void Update(EnergySupplier updateInfo) => Name = updateInfo.Name;
    }

    /// <summary>
    /// What one supplier charges and pays, valid from Time until its next terms. Everything
    /// supplier-specific is data here, so the price and planner code stays generic (e.g. Frank
    /// Energie's Slim Terugleveren is a terms row from the day it is switched on). All amounts excl. VAT.
    /// </summary>
    public class SupplierTerms : IUpdatable<SupplierTerms>
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public int Id { get; set; }

        public int EnergySupplierId { get; set; }

        [ForeignKey(nameof(EnergySupplierId))]
        public EnergySupplier? EnergySupplier { get; set; }

        /// <summary>From when these terms are valid.</summary>
        public DateTime? Time { get; set; }

        /// <summary>What I pay the supplier for purchasing per kWh.</summary>
        public double PurchaseCompensation { get; set; }

        /// <summary>What I pay the supplier for return delivery per kWh: positive = cost, negative = compensation.</summary>
        public double ReturnDeliveryCompensation { get; set; }

        /// <summary>Bonus percentage for return delivery in daylight; its base and condition follow BonusIncludesCompensation. 0 = none.</summary>
        public double SolarBonusPercentage { get; set; }

        /// <summary>Bonus over market price + return compensation, paid when that sum is positive (Zonneplan); off = over the market price alone, paid when it is positive (Frank).</summary>
        public bool BonusIncludesCompensation { get; set; } = true;

        /// <summary>The return compensation is only paid in daylight, as part of the solar bonus (Zonneplan from 2027).</summary>
        public bool ReturnCompensationDaylightOnly { get; set; }

        /// <summary>Whether the solar bonus also applies to energy the home battery returns.</summary>
        public bool SolarBonusOnBatteryExport { get; set; }

        /// <summary>The supplier switches the inverter off or down itself at a negative return price (e.g. Slim Terugleveren).</summary>
        public bool SupplierCurtails { get; set; }

        /// <summary>The supplier refunds the energy tax on grid electricity stored in the home battery and returned to the grid.</summary>
        public bool BatteryTaxCorrection { get; set; }

        /// <summary>Return delivery costs as added to the selling price: a cost lowers it, a compensation raises it.</summary>
        [NotMapped]
        public double SignedReturnDeliveryCompensation => -ReturnDeliveryCompensation;

        public override string ToString() =>
            $"Supplier {EnergySupplierId} from {Time}: PurchaseCompensation {PurchaseCompensation}, ReturnDeliveryCompensation {ReturnDeliveryCompensation}, " +
            $"SolarBonusPercentage {SolarBonusPercentage}, BonusIncludesCompensation {BonusIncludesCompensation}, ReturnCompensationDaylightOnly {ReturnCompensationDaylightOnly}, " +
            $"SolarBonusOnBatteryExport {SolarBonusOnBatteryExport}, SupplierCurtails {SupplierCurtails}, BatteryTaxCorrection {BatteryTaxCorrection}";

        /// <summary>Copies the values, not the identity or the navigation.</summary>
        public void Update(SupplierTerms updateInfo)
        {
            EnergySupplierId = updateInfo.EnergySupplierId;
            Time = updateInfo.Time;
            PurchaseCompensation = updateInfo.PurchaseCompensation;
            ReturnDeliveryCompensation = updateInfo.ReturnDeliveryCompensation;
            SolarBonusPercentage = updateInfo.SolarBonusPercentage;
            BonusIncludesCompensation = updateInfo.BonusIncludesCompensation;
            ReturnCompensationDaylightOnly = updateInfo.ReturnCompensationDaylightOnly;
            SolarBonusOnBatteryExport = updateInfo.SolarBonusOnBatteryExport;
            SupplierCurtails = updateInfo.SupplierCurtails;
            BatteryTaxCorrection = updateInfo.BatteryTaxCorrection;
        }
    }
}
