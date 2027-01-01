namespace SessyController.Services
{
    /// <summary>Buying and selling price for a quarter.</summary>
    /// <remarks>
    /// Selling is the price of returned solar energy. BatterySelling is the price of energy the
    /// battery returns, StorageTaxRefund the energy tax refunded per kWh of grid electricity that
    /// was stored and returned (0 when not applicable).
    /// </remarks>
    public record EnergyPrice(double Buying, double Selling, double BatterySelling, double StorageTaxRefund)
    {
        /// <summary>Battery energy priced like solar energy, no refund.</summary>
        public EnergyPrice(double buying, double selling) : this(buying, selling, selling, 0.0) { }
    }

    /// <summary>
    /// Provides energy price calculation methods.
    /// Abstracted as an interface to enable unit testing without a database.
    /// </summary>
    public interface ICalculationService
    {
        Task<double?> CalculateGasPriceAsync(double marketPriceEurPerM3);

        /// <summary>
        /// Batch-calculates buying and selling prices for a list of timestamps.
        /// More efficient than calling CalculateEnergyPrice per item.
        /// </summary>
        Task<Dictionary<DateTime, EnergyPrice>> CalculateEnergyPricesBatchAsync(
            IEnumerable<DateTime> times);

        /// <summary>Prices of past quarters at the taxes and supplier terms in force at tariffAt: what they would be worth now.</summary>
        Task<Dictionary<DateTime, EnergyPrice>> CalculateEnergyPricesAtTariffAsync(IEnumerable<DateTime> times, DateTime tariffAt);

        /// <summary>Buying prices only: skips the selling side and its daylight calculation.</summary>
        Task<Dictionary<DateTime, double>> CalculateBuyingPricesBatchAsync(IEnumerable<DateTime> times);
    }
}