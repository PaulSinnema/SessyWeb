using SessyCommon.Extensions;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace SessyData.Model
{
    /// <summary>
    /// Which energy supplier is in force from Time until the next contract. Kept apart from Taxes
    /// on purpose: taxes change per calendar year, a contract on any date.
    /// </summary>
    public class SupplierContract : IUpdatable<SupplierContract>
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public int Id { get; set; }

        /// <summary>From when this contract is valid.</summary>
        public DateTime? Time { get; set; }

        public int EnergySupplierId { get; set; }

        [ForeignKey(nameof(EnergySupplierId))]
        public EnergySupplier? EnergySupplier { get; set; }

        public override string ToString() => $"Time: {Time}, EnergySupplierId: {EnergySupplierId}";

        public void Update(SupplierContract updateInfo)
        {
            Time = updateInfo.Time;
            EnergySupplierId = updateInfo.EnergySupplierId;
        }
    }
}
