using System;
using System.Globalization;
using System.Linq;
using GoPray.Models;

namespace GoPray.Services
{
    /// <summary>
    /// Moves a provider's wall-clock times into this PC's time zone. Both providers publish times
    /// in the <i>place's</i> zone, and the countdown runs against <see cref="DateTime.Now"/>, which
    /// is the PC's. They agree for almost everyone — but a laptop still on its home zone while
    /// travelling, or a mosque picked across a border, counted down to the wrong hour.
    /// </summary>
    public static class TimeZones
    {
        /// <summary>
        /// The zone for an IANA id ("Africa/Tunis"), or null when it is unknown or behaves exactly
        /// like the local zone — the common case, where there is nothing to convert.
        /// </summary>
        public static TimeZoneInfo? ForeignZone(string ianaId)
        {
            if (string.IsNullOrWhiteSpace(ianaId)) return null;

            TimeZoneInfo? zone = null;
            try { zone = TimeZoneInfo.FindSystemTimeZoneById(ianaId); }
            catch
            {
                // Without ICU, Windows only knows its own ids.
                if (TimeZoneInfo.TryConvertIanaIdToWindowsId(ianaId, out var windowsId))
                {
                    try { zone = TimeZoneInfo.FindSystemTimeZoneById(windowsId); }
                    catch { }
                }
            }

            if (zone == null) return null;
            return zone.Id == TimeZoneInfo.Local.Id || zone.HasSameRules(TimeZoneInfo.Local) ? null : zone;
        }

        /// <summary>
        /// Rewrites every time on the day — prayers, Jumu'ah and iqamah — from
        /// <paramref name="source"/> into local time. A time that crosses midnight in the move
        /// keeps its clock reading on the same day; that only happens across a gap of many hours,
        /// where the alternative is dropping the prayer altogether.
        /// </summary>
        public static void ShiftDay(GoPrayData day, TimeZoneInfo source)
        {
            day.Fajr = Shift(day.Fajr, day.Day, source);
            day.Sunrise = Shift(day.Sunrise, day.Day, source);
            day.Dhuhr = Shift(day.Dhuhr, day.Day, source);
            day.Asr = Shift(day.Asr, day.Day, source);
            day.Maghrib = Shift(day.Maghrib, day.Day, source);
            day.Isha = Shift(day.Isha, day.Day, source);
            if (day.Jumaa.Length > 0) day.Jumaa = Shift(day.Jumaa, day.Day, source);

            foreach (var key in day.Iqamah.Keys.ToList())
                day.Iqamah[key] = Shift(day.Iqamah[key], day.Day, source);
        }

        private static string Shift(string time, DateTime day, TimeZoneInfo source)
        {
            if (!TimeSpan.TryParse(time.Trim(), CultureInfo.InvariantCulture, out var ts)) return time;

            try
            {
                var there = DateTime.SpecifyKind(day.Date + ts, DateTimeKind.Unspecified);
                var here = TimeZoneInfo.ConvertTime(there, source, TimeZoneInfo.Local);
                return $"{here.Hour:D2}:{here.Minute:D2}";
            }
            catch (ArgumentException)
            {
                // A wall-clock time that does not exist in the source zone (inside a DST jump).
                return time;
            }
        }
    }
}
