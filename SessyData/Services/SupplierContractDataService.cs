using Microsoft.Extensions.DependencyInjection;
using SessyData.Model;

namespace SessyData.Services
{
    public class EnergySupplierDataService : ServiceBase<EnergySupplier>
    {
        public EnergySupplierDataService(IServiceScopeFactory serviceScopeFactory) : base(serviceScopeFactory) { }
    }

    public class SupplierTermsDataService : ServiceBase<SupplierTerms>
    {
        public SupplierTermsDataService(IServiceScopeFactory serviceScopeFactory) : base(serviceScopeFactory) { }
    }

    public class SupplierContractDataService : ServiceBase<SupplierContract>
    {
        public SupplierContractDataService(IServiceScopeFactory serviceScopeFactory) : base(serviceScopeFactory) { }
    }

    /// <summary>Loads taxes, suppliers, their terms and the contracts into one TariffTimeline.</summary>
    public class TariffTimelineService
    {
        private readonly TaxesDataService _taxes;
        private readonly EnergySupplierDataService _suppliers;
        private readonly SupplierTermsDataService _terms;
        private readonly SupplierContractDataService _contracts;

        public TariffTimelineService(TaxesDataService taxes, EnergySupplierDataService suppliers,
                                     SupplierTermsDataService terms, SupplierContractDataService contracts)
        {
            _taxes = taxes;
            _suppliers = suppliers;
            _terms = terms;
            _contracts = contracts;
        }

        public async Task<TariffTimeline> LoadAsync()
        {
            var taxes = _taxes.GetList(set => Task.FromResult(set.ToList()));
            var suppliers = _suppliers.GetList(set => Task.FromResult(set.ToList()));
            var terms = _terms.GetList(set => Task.FromResult(set.ToList()));
            var contracts = _contracts.GetList(set => Task.FromResult(set.ToList()));
            await Task.WhenAll(taxes, suppliers, terms, contracts).ConfigureAwait(false);

            return new TariffTimeline(taxes.Result, suppliers.Result, terms.Result, contracts.Result);
        }
    }
}
