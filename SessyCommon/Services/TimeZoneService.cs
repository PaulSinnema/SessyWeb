using NodaTime;
using NodaTime.Extensions;
using SolCalc;
using SolCalc.Data;
using System.Collections.Concurrent;

namespace SessyCommon.Services
{
    public class TimeZoneService
    {
        /// <summary>
        /// Used until the Settings row has been read. The timezone lives in the database — this is
        /// only what the first moments of startup run on, and what a database without a Settings
        /// row is seeded with.
        /// </summary>
        public const string DefaultTimeZone = "Europe/Amsterdam";

        private string _currentTimezone;
        private static TimeZoneInfo? _timeZone;

        public TimeZoneInfo TimeZone => _timeZone!;

        public TimeZoneService()
        {
            _currentTimezone = DefaultTimeZone;
            _timeZone = TimeZoneInfo.FindSystemTimeZoneById(_currentTimezone);
        }

        /// <summary>
        /// Updates the active timezone at runtime when settings change.
        /// Called via the SettingsChanged event subscription in Program.cs.
        /// </summary>
        public void UpdateTimezone(string? timezone)
        {
            if (string.IsNullOrWhiteSpace(timezone) || timezone == _currentTimezone)
                return;

            _timeZone = TimeZoneInfo.FindSystemTimeZoneById(timezone);
            _currentTimezone = timezone;
        }

        /// <summary>
        /// Gets the local time using the configured timezone.
        /// Virtual so it can be overridden in unit tests via Moq.
        /// </summary>
#if DEBUG
        public virtual DateTime Now => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _timeZone!); //.AddHours(14).AddMinutes(28);
#else
        public virtual DateTime Now => TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _timeZone!);
#endif

        /// <summary>Gets the sunlight level for the given coordinates.</summary>
        // Virtual for the same reason as Now: tests need to place the sun where they want it.
        public virtual SunlightLevel GetSunlightLevel(double latitude, double longitude)
        {
            DateTimeZone zone = DateTimeZoneProviders.Tzdb[_currentTimezone];
            ZonedDateTime now = SystemClock.Instance.InZone(zone).GetCurrentZonedDateTime();
            return SunlightCalculator.GetSunlightAt(now, latitude, longitude);
        }

        /// <summary>Gets the sunlight level for the given coordinates at an arbitrary (past or future) local time.</summary>
        // Virtual for the same reason as Now: tests need to place the sun where they want it.
        public virtual SunlightLevel GetSunlightLevel(DateTime time, double latitude, double longitude)
        {
            DateTimeZone zone = DateTimeZoneProviders.Tzdb[_currentTimezone];
            ZonedDateTime zoned = time.ToLocalDateTime().InZoneLeniently(zone);
            return SunlightCalculator.GetSunlightAt(zoned, latitude, longitude);
        }

        private readonly ConcurrentDictionary<(DateTime Time, double Latitude, double Longitude, string Timezone), bool> _daylightCache = new();

        /// <summary>True between sunrise and sunset. The sun position is costly and never changes for a quarter, so it is cached.</summary>
        public bool IsDaylight(DateTime time, double latitude, double longitude)
            => _daylightCache.GetOrAdd((time, latitude, longitude, _currentTimezone),
                key => GetSunlightLevel(key.Time, key.Latitude, key.Longitude) == SunlightLevel.Daylight);

        /// <summary>True when the sun is up right now.</summary>
        public bool IsDaylight(double latitude, double longitude) => GetSunlightLevel(latitude, longitude) == SunlightLevel.Daylight;

        public static DateTime FromUnixTime(long unixTime)
        {
            return TimeZoneInfo.ConvertTimeFromUtc(DateTimeOffset.FromUnixTimeSeconds(unixTime).UtcDateTime, _timeZone!);
        }

        public static DateTime FromUnixTime(long? unixTime)
        {
            return unixTime.HasValue ? FromUnixTime(unixTime.Value) : DateTime.MinValue;
        }
    }
}