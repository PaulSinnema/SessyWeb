using SessyCommon.Extensions;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SessyData.Model
{
    /// <summary>
    /// What the government and the grid operator charge. What the supplier charges and pays lives
    /// in SupplierContract, which has its own validity date.
    /// </summary>
    public class Taxes : IUpdatable<Taxes>
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)] // Auto-increment
        public int Id { get; set; }
        /// <summary>
        /// From when are these tariffs valid
        /// </summary>
        public DateTime? Time { get; set; }
        /// <summary>
        /// Energy taxes are inclusive ODE.
        /// </summary>
        public double EnergyTax { get; set; }
        public double ValueAddedTax { get; set; }

        /// <summary>1 + VAT as a fraction (e.g. 1.21).</summary>
        [NotMapped]
        public double VatFactor => 1.0 + ValueAddedTax / 100.0;

        /// <summary>The seed row written when the table is empty, excl. VAT.</summary>
        public static Taxes CreateDefault() => new Taxes
        {
            Time = new DateTime(2025, 1, 1, 0, 0, 0),
            EnergyTax = 0.10154,
            ValueAddedTax = 21.0,
            TaxReduction = 524.95,
            NetManagementCost = 376.6435,
            FixedTransportFee = 17.9945,
            CapacityTransportFee = 69.48
        };
        /// <summary>
        /// Yearly tax reduction from the government.
        /// </summary>
        public double TaxReduction { get; set; }
        /// <summary>
        /// Grid operator's all-in yearly costs as on the bill (capacity, standing charge, metering, connection).
        /// </summary>
        public double NetManagementCost { get; set; }
        /// <summary>
        /// Other yearly grid operator costs not in NetManagementCost; normally 0.
        /// </summary>
        public double FixedTransportFee { get; set; }
        /// <summary>
        /// Supplier's fixed yearly fee (vaste vergoeding).
        /// </summary>
        public double CapacityTransportFee { get; set; }
        /// <summary>
        /// Is Netting (Saldering) enabled?
        /// </summary>
        public bool Netting { get; set; } = true;

        /// <summary>
        /// Energy tax on natural gas (Energiebelasting aardgas) in EUR per m³.
        /// In 2025: €0.3449/m³ (incl. ODE, excl. BTW).
        /// </summary>
        public double GasEnergyTaxEurPerM3 { get; set; } = 0.3449;

        /// <summary>
        /// Value added tax percentage on gas (BTW). In the Netherlands: 21%.
        /// Applied on top of market price + GasEnergyTaxEurPerM3.
        /// </summary>
        public double GasValueAddedTaxPct { get; set; } = 21.0;

        /// <summary>
        /// Supplier markup on gas in EUR per m³ (leveranciersopslag).
        /// This is the margin the energy supplier charges on top of the TTF market price.
        /// Typical value: €0.05 – €0.15/m³ depending on supplier and contract.
        /// </summary>
        public double GasSupplierMarkupEurPerM3 { get; set; } = 0.0;

        public override string ToString()
        {
            return $"Time: {Time}, Energy tax: {EnergyTax}, Netting: {Netting}, Value added tax: {ValueAddedTax}, TaxReduction: {TaxReduction}, NetManagementCost: {NetManagementCost}, FixedTransportFee: {FixedTransportFee}, CapacityTransportFee: {CapacityTransportFee}";
        }

        public void Update(Taxes updateInfo)
        {
            this.Copy(updateInfo);
        }
    }
}
