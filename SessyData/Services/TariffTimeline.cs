using SessyData.Model;

namespace SessyData.Services
{
    /// <summary>
    /// Taxes, supplier contracts and supplier terms, each with its own validity date, resolved per
    /// moment. The one place that answers "which taxes and which supplier terms apply at time t":
    /// the contract in force names the supplier, that supplier's newest terms on or before t apply.
    /// </summary>
    public sealed class TariffTimeline
    {
        /// <summary>Used without a contract or terms: no compensation, no bonus, no correction.</summary>
        public static readonly SupplierTerms NoTerms = new();

        private readonly DateTime[] _taxStarts;
        private readonly Taxes[] _taxes;
        private readonly DateTime[] _contractStarts;
        private readonly int[] _contractSuppliers;
        private readonly Dictionary<int, EnergySupplier> _suppliers;
        private readonly Dictionary<int, (DateTime[] Starts, SupplierTerms[] Terms)> _terms;

        public TariffTimeline(IEnumerable<Taxes> taxes, IEnumerable<EnergySupplier> suppliers,
                              IEnumerable<SupplierTerms> terms, IEnumerable<SupplierContract> contracts)
        {
            _taxes = taxes.Where(t => t.Time.HasValue).OrderBy(t => t.Time).ToArray();
            _taxStarts = _taxes.Select(t => t.Time!.Value).ToArray();

            var orderedContracts = contracts.Where(c => c.Time.HasValue).OrderBy(c => c.Time).ToArray();
            _contractStarts = orderedContracts.Select(c => c.Time!.Value).ToArray();
            _contractSuppliers = orderedContracts.Select(c => c.EnergySupplierId).ToArray();

            _suppliers = suppliers.ToDictionary(s => s.Id);

            _terms = terms.Where(t => t.Time.HasValue)
                .GroupBy(t => t.EnergySupplierId)
                .ToDictionary(g => g.Key, g =>
                {
                    var ordered = g.OrderBy(t => t.Time).ToArray();
                    return (ordered.Select(t => t.Time!.Value).ToArray(), ordered);
                });
        }

        public bool HasTaxes => _taxes.Length > 0;

        /// <summary>The tax record in force at the given time; null before the first one.</summary>
        public Taxes? TaxesAt(DateTime time)
        {
            int i = IndexAt(_taxStarts, time);
            return i < 0 ? null : _taxes[i];
        }

        /// <summary>The supplier the contract in force names; null before the first contract.</summary>
        public EnergySupplier? SupplierAt(DateTime time)
        {
            int i = IndexAt(_contractStarts, time);
            return i >= 0 && _suppliers.TryGetValue(_contractSuppliers[i], out var supplier) ? supplier : null;
        }

        /// <summary>The terms of the contracted supplier in force at the given time; NoTerms without contract or terms.</summary>
        public SupplierTerms TermsAt(DateTime time)
        {
            int c = IndexAt(_contractStarts, time);
            if (c < 0 || !_terms.TryGetValue(_contractSuppliers[c], out var terms)) return NoTerms;

            int t = IndexAt(terms.Starts, time);
            return t < 0 ? NoTerms : terms.Terms[t];
        }

        /// <summary>Index of the last start on or before time; -1 before the first.</summary>
        private static int IndexAt(DateTime[] starts, DateTime time)
        {
            var index = Array.BinarySearch(starts, time);
            return index >= 0 ? index : ~index - 1;
        }
    }
}
