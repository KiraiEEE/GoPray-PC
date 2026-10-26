using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using GoPray.Models;

namespace GoPray.Services
{
    /// <summary>
    /// Mosque lookup and timetable retrieval from mawaqit.net.
    ///
    /// <para>Mawaqit's JSON search API (<c>/api/2.0/mosque/search</c>) now answers 401 to anything
    /// without an app token, which silently broke every mosque source: the fetch threw, the app
    /// fell back to Aladhan, and calculated times were shown under the mosque's name. Two public
    /// surfaces still work and are what this uses instead:</para>
    /// <list type="bullet">
    /// <item><c>/api/2.0/mosque/map/{CC}</c> — every mosque in a country with name, slug, address
    /// and coordinates, no times. This is what the website's own map loads.</item>
    /// <item><c>/{lang}/{slug}</c> — the mosque's page, which embeds its configuration as
    /// <c>confData</c>: the full twelve-month calendar, the iqamah calendar, and Jumu'ah.</item>
    /// </list>
    /// </summary>
    public static class MawaqitService
    {
        private static readonly HttpClient Http = CreateClient();

        private static HttpClient CreateClient()
        {
            var client = new HttpClient(new HttpClientHandler
            {
                AutomaticDecompression = System.Net.DecompressionMethods.All
            })
            { Timeout = TimeSpan.FromSeconds(15) };

            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("GoPray", AppInfo.Version));
            client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue($"(+{AppInfo.ProjectUrl})"));
            return client;
        }

        /// <summary>
        /// How far ahead a fetched timetable reaches. The page carries the whole year, but a month
        /// matches Aladhan, keeps cache.json small, and is refreshed long before it runs out.
        /// </summary>
        private const int DaysAhead = 31;

        public sealed class MawaqitMosque
        {
            /// <summary>Only known when the map record's image URL carries it; the slug is the identity.</summary>
            public string Uuid { get; set; } = "";
            public string Name { get; set; } = "";
            public string Slug { get; set; } = "";
            public string City { get; set; } = "";
            public string Address { get; set; } = "";
            public double? Latitude { get; set; }
            public double? Longitude { get; set; }
            /// <summary>"address, postcode city, Country" — the postal shape LocationResult.SplitLocality expects.</summary>
            public string Localisation { get; set; } = "";

            /// <summary>Everything a query can match against, folded once rather than on every keystroke.</summary>
            internal string SearchText { get; set; } = "";

            public override string ToString() =>
                string.IsNullOrWhiteSpace(Localisation) ? Name : $"{Name} — {Localisation}";
        }

        // ── Search ─────────────────────────────────────────────────────────────

        /// <summary>
        /// One download per country per session. Tunisia is ~2,500 mosques and 1.3MB uncompressed,
        /// so re-fetching it on every keystroke is out of the question; holding the task (not the
        /// result) also lets concurrent searches share a single in-flight download.
        /// </summary>
        private static readonly ConcurrentDictionary<string, Lazy<Task<List<MawaqitMosque>>>> Countries = new();

        /// <summary>Words that say "mosque" rather than which one, as <see cref="TextMatching.Tokenize"/> folds them.</summary>
        private static readonly HashSet<string> GenericWords = new(StringComparer.Ordinal)
        {
            "mosque", "mosquee", "masjid", "masjed", "mesjid", "musalla", "jamii", "jami", "jamia",
            "mescit", "cami", "camii", "moschee", "mezquita", "moskee", "جامع", "مسجد", "مصلي"
        };

        /// <summary>
        /// Mosques matching every word of the query, by name, town, address or postcode. The map
        /// endpoint is per country, so the countries searched are: any named in the query, the one
        /// the user's current source is in, and the one Windows says they are in — and, when none of
        /// those has a match, whatever country the query geocodes to (someone in Tunis typing
        /// "Paris").
        /// </summary>
        public static async Task<List<MawaqitMosque>> SearchMosquesAsync(
            string query, CancellationToken token = default)
        {
            var terms = TextMatching.Tokenize(query);
            if (terms.Count == 0) return new List<MawaqitMosque>();

            var tried = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            var results = await SearchCountriesAsync(LikelyCountries(query), terms, tried, token);
            if (results.Count > 0) return results;

            var geocoded = await GeocodedCountriesAsync(query, token);
            return await SearchCountriesAsync(geocoded, terms, tried, token);
        }

        private static async Task<List<MawaqitMosque>> SearchCountriesAsync(
            IEnumerable<string> codes, List<string> terms, HashSet<string> tried, CancellationToken token)
        {
            var results = new List<MawaqitMosque>();

            foreach (var code in codes)
            {
                if (!tried.Add(code)) continue;
                token.ThrowIfCancellationRequested();

                List<MawaqitMosque> mosques;
                try { mosques = await CountryAsync(code).WaitAsync(token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { App.LogError(ex); continue; }

                // A country name typed into the query ("tunisia sousse") is how it was found, not
                // something the mosque's own text has to contain.
                // Nor are the generic words: "masjid nour" has to find "Mosquée An-Nour".
                var country = CountryWords(code);
                var wanted = terms.Where(t => !country.Contains(t) && !GenericWords.Contains(t)).ToList();
                if (wanted.Count == 0) wanted = terms;

                results.AddRange(mosques.Where(m => wanted.All(t => m.SearchText.Contains(t, StringComparison.Ordinal))));
            }

            return results;
        }

        private static Task<List<MawaqitMosque>> CountryAsync(string code)
        {
            var entry = Countries.GetOrAdd(code, c =>
                new Lazy<Task<List<MawaqitMosque>>>(() => FetchCountryAsync(c)));

            // A failed download must not be remembered for the rest of the session.
            if (entry.Value.IsFaulted || entry.Value.IsCanceled) Countries.TryRemove(code, out _);
            return entry.Value;
        }

        private static async Task<List<MawaqitMosque>> FetchCountryAsync(string code)
        {
            var url = $"https://mawaqit.net/api/2.0/mosque/map/{Uri.EscapeDataString(code)}";
            using var response = await Http.GetAsync(url);
            response.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(await response.Content.ReadAsStreamAsync());
            var results = new List<MawaqitMosque>();
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return results;

            foreach (var element in doc.RootElement.EnumerateArray())
            {
                var slug = ReadString(element, "slug");
                var name = ReadString(element, "name");
                if (slug.Length == 0 || name.Length == 0) continue;

                var address = ReadString(element, "address");
                var city = ReadString(element, "city");
                var zip = ReadString(element, "zipcode");
                var country = ReadString(element, "countryFullName");

                var locality = string.Join(' ', new[] { zip, city }.Where(s => s.Length > 0));
                var localisation = string.Join(", ",
                    new[] { address, locality, country }.Where(s => s.Length > 0));

                results.Add(new MawaqitMosque
                {
                    Uuid = UuidFromImage(ReadString(element, "image1")),
                    Name = name,
                    Slug = slug,
                    City = city,
                    Address = address,
                    Latitude = ReadNumber(element, "lat"),
                    Longitude = ReadNumber(element, "lng"),
                    Localisation = localisation,
                    SearchText = TextMatching.Normalize($"{name} {city} {address} {zip} {slug.Replace('-', ' ')}")
                });
            }
            return results;
        }

        /// <summary>"…/backend/mosque/{uuid}/mosque/…jpg" — the only place the map record carries it.</summary>
        private static string UuidFromImage(string url)
        {
            const string marker = "/mosque/";
            int start = url.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) return "";
            start += marker.Length;
            int end = url.IndexOf('/', start);
            var candidate = end > start ? url[start..end] : "";
            return Guid.TryParse(candidate, out _) ? candidate : "";
        }

        /// <summary>Countries named in the query first, then the current source's, then Windows' region.</summary>
        private static IEnumerable<string> LikelyCountries(string query)
        {
            var codes = new List<string>();

            // Whole words only, so "mali" is not found inside "somalia".
            var padded = $" {string.Join(' ', TextMatching.Tokenize(query))} ";

            foreach (var (code, names) in CountryNames.Value)
                if (names.Any(n => padded.Contains($" {n} ", StringComparison.Ordinal)))
                    codes.Add(code);

            if (CountryCode(PrayerService.Instance.Settings.Country) is { } current) codes.Add(current);

            try
            {
                var region = RegionInfo.CurrentRegion.TwoLetterISORegionName;
                if (region.Length == 2) codes.Add(region.ToUpperInvariant());
            }
            catch { }

            return codes.Distinct();
        }

        /// <summary>Where the map thinks the query is, for a place outside every likely country.</summary>
        private static async Task<IEnumerable<string>> GeocodedCountriesAsync(string query, CancellationToken token)
        {
            // Nominatim answers "nour paris" with Paris and "masjid nour paris" with nothing at all.
            var distinctive = query
                .Split(' ', StringSplitOptions.RemoveEmptyEntries)
                .Where(w => !TextMatching.Tokenize(w).All(GenericWords.Contains))
                .ToList();
            if (distinctive.Count > 0) query = string.Join(' ', distinctive);

            try
            {
                var places = await GeocodingService.SearchPlacesAsync(query, token);
                return places
                    .Select(p => CountryCode(p.Country))
                    .OfType<string>()
                    .Distinct()
                    .Take(2)
                    .ToList();
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch { return Array.Empty<string>(); }
        }

        /// <summary>
        /// ISO code → every name .NET knows the country by (English, native, current UI language),
        /// folded. Built from the installed cultures, so "Tunisia", "Tunisie" and "تونس" all resolve.
        /// </summary>
        private static readonly Lazy<Dictionary<string, HashSet<string>>> CountryNames = new(() =>
        {
            var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);

            foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
            {
                try
                {
                    var region = new RegionInfo(culture.Name);
                    var code = region.TwoLetterISORegionName.ToUpperInvariant();
                    if (code.Length != 2 || !code.All(char.IsLetter)) continue;

                    if (!map.TryGetValue(code, out var names)) map[code] = names = new HashSet<string>();
                    // Tokenized the same way as the query, so the article-stripped Arabic forms
                    // line up. The two-letter code is deliberately not a name: "de" and "la"
                    // would turn every French query into a search of Germany and Laos.
                    foreach (var name in new[] { region.EnglishName, region.NativeName, region.DisplayName })
                        if (!string.IsNullOrWhiteSpace(name)) names.Add(string.Join(' ', TextMatching.Tokenize(name)));
                }
                catch { }
            }

            return map;
        });

        private static string? CountryCode(string country)
        {
            var folded = string.Join(' ', TextMatching.Tokenize(country));
            if (folded.Length == 0) return null;

            foreach (var (code, names) in CountryNames.Value)
                if (names.Contains(folded)) return code;
            return null;
        }

        private static HashSet<string> CountryWords(string code)
            => CountryNames.Value.TryGetValue(code, out var names)
                ? names.SelectMany(n => n.Split(' ')).ToHashSet()
                : new HashSet<string>();

        // ── Timetable ──────────────────────────────────────────────────────────

        /// <summary>
        /// The mosque's own timetable for the next month, read from its public page. The page holds
        /// the whole year's calendar, so unlike the old one-day search payload this survives
        /// midnight and weeks offline exactly like an Aladhan month does.
        /// </summary>
        public static async Task<GoPrayTimetable> FetchTimetableAsync(string slug, string name)
        {
            if (string.IsNullOrWhiteSpace(slug))
                throw new InvalidOperationException($"No Mawaqit page known for {name}");

            using var conf = await FetchConfDataAsync(slug)
                ?? throw new InvalidOperationException($"Mawaqit page for {name} carries no timetable");

            var root = conf.RootElement;
            if (!root.TryGetProperty("calendar", out var calendar) || calendar.ValueKind != JsonValueKind.Array
                || calendar.GetArrayLength() < 12)
                throw new InvalidOperationException($"Mawaqit returned no calendar for {name}");

            root.TryGetProperty("iqamaCalendar", out var iqamaCalendar);
            bool iqamaEnabled = root.TryGetProperty("iqamaEnabled", out var ie) && ie.ValueKind == JsonValueKind.True;
            bool jumuaAsDuhr = root.TryGetProperty("jumuaAsDuhr", out var jd) && jd.ValueKind == JsonValueKind.True;
            var jumua = ReadString(root, "jumua");
            var zone = TimeZones.ForeignZone(ReadString(root, "timezone"));

            var timetable = new GoPrayTimetable { Source = $"Mawaqit · {name}" };

            for (int offset = 0; offset < DaysAhead; offset++)
            {
                var date = DateTime.Today.AddDays(offset);
                var times = DayEntry(calendar, date);
                if (times.Count < 6) continue;

                var day = new GoPrayData
                {
                    Day = date,
                    Fajr = TimeCleaning.Clean(times[0]),
                    Sunrise = TimeCleaning.Clean(times[1]),
                    Dhuhr = TimeCleaning.Clean(times[2]),
                    Asr = TimeCleaning.Clean(times[3]),
                    Maghrib = TimeCleaning.Clean(times[4]),
                    Isha = TimeCleaning.Clean(times[5]),
                    Date = date.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)
                };

                // jumua2/jumua3 are additional sessions, not the Friday time itself.
                day.Jumaa = jumuaAsDuhr ? day.Dhuhr
                    : jumua.Length > 0 ? TimeCleaning.Clean(jumua)
                    : "";

                if (!day.IsUsable()) continue;

                if (iqamaEnabled && iqamaCalendar.ValueKind == JsonValueKind.Array)
                    ApplyIqamah(day, DayEntry(iqamaCalendar, date));

                // After iqamah: an absolute iqamah ("12:45") is in the mosque's zone too, and
                // offsets were resolved against the adhan in that same zone.
                if (zone != null) TimeZones.ShiftDay(day, zone);

                timetable.Days.Add(day);
            }

            if (!timetable.CoversToday)
                throw new InvalidOperationException($"Mawaqit returned no usable times for {name}");

            return timetable;
        }

        /// <summary>
        /// The page assigns its configuration as <c>confData = {…};</c> inside a script. Only that
        /// one JSON value is read — the reader stops at its closing brace — so whatever script
        /// follows it on the page does not matter.
        /// </summary>
        /// <summary>
        /// Two templates render the same configuration: the public page and the embeddable widget
        /// page. Neither is a documented API, so if a redesign drops <c>confData</c> from one, the
        /// other is still worth a try before the app gives up on the mosque.
        /// </summary>
        private static async Task<JsonDocument?> FetchConfDataAsync(string slug)
        {
            Exception? last = null;
            var escaped = Uri.EscapeDataString(slug);

            foreach (var url in new[] { $"https://mawaqit.net/en/{escaped}", $"https://mawaqit.net/en/w/{escaped}" })
            {
                try
                {
                    using var response = await Http.GetAsync(url);
                    response.EnsureSuccessStatusCode();

                    var conf = ReadConfData(await response.Content.ReadAsStringAsync());
                    if (conf != null) return conf;
                }
                catch (Exception ex) { last = ex; }
            }

            if (last != null) throw last;
            return null;
        }

        private static JsonDocument? ReadConfData(string html)
        {
            const string marker = "confData = ";
            int start = html.IndexOf(marker, StringComparison.Ordinal);
            if (start < 0) return null;

            var bytes = Encoding.UTF8.GetBytes(html, start + marker.Length, html.Length - start - marker.Length);
            var reader = new Utf8JsonReader(bytes);
            try { return JsonDocument.ParseValue(ref reader); }
            catch (JsonException) { return null; }
        }

        /// <summary>calendar[month-1]["day"] → the list of times. A year template, so it ignores the year.</summary>
        private static List<string> DayEntry(JsonElement calendar, DateTime date)
        {
            var result = new List<string>();
            if (calendar.GetArrayLength() < date.Month) return result;

            var month = calendar[date.Month - 1];
            if (month.ValueKind != JsonValueKind.Object) return result;
            if (!month.TryGetProperty(date.Day.ToString(CultureInfo.InvariantCulture), out var entry)
                || entry.ValueKind != JsonValueKind.Array) return result;

            foreach (var v in entry.EnumerateArray())
                result.Add(v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "");
            return result;
        }

        /// <summary>
        /// Resolves the mosque's iqamah column onto the day. The array skips Sunrise, so it is
        /// walked against the five prayers, and each entry is either an offset from the adhan
        /// ("+20") or an absolute time ("12:45"). Jumu'ah takes Dhuhr's entry, which is what a
        /// mosque publishing one Friday time means.
        /// </summary>
        private static void ApplyIqamah(GoPrayData day, List<string> iqama)
        {
            if (iqama.Count < 5) return;

            var prayers = new[] { "Fajr", "Dhuhr", "Asr", "Maghrib", "Isha" };
            var adhan = new[] { day.Fajr, day.Dhuhr, day.Asr, day.Maghrib, day.Isha };

            for (int i = 0; i < prayers.Length; i++)
            {
                var resolved = ResolveIqamah(iqama[i], adhan[i]);
                if (resolved.Length > 0) day.Iqamah[prayers[i]] = resolved;
            }

            if (day.Jumaa.Length > 0 && day.Jumaa != "--:--")
            {
                var resolved = ResolveIqamah(iqama[1], day.Jumaa);
                if (resolved.Length > 0) day.Iqamah["Jumaa"] = resolved;
            }
        }

        /// <summary>
        /// Longest gap between adhan and iqamah that is believable. Mosques hand-enter this column
        /// and sometimes get it wrong — one publishes "14:45" for a Dhuhr whose adhan is 12:08. A
        /// wrong congregation time printed beside a correct adhan is worse than no congregation
        /// time, so anything outside the window is dropped rather than shown.
        /// </summary>
        private static readonly TimeSpan MaxIqamahDelay = TimeSpan.FromHours(2);

        /// <summary>"+20" against "12:29" becomes "12:49"; "12:45" is already the answer.</summary>
        private static string ResolveIqamah(string entry, string adhanTime)
        {
            entry = (entry ?? "").Trim();
            if (entry.Length == 0) return "";
            if (!TimeSpan.TryParse(adhanTime.Trim(), CultureInfo.InvariantCulture, out var adhan)) return "";

            TimeSpan at;

            if (entry.StartsWith('+') || entry.StartsWith('-'))
            {
                if (!int.TryParse(entry, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var minutes))
                    return "";
                at = adhan + TimeSpan.FromMinutes(minutes);
            }
            else if (!TimeSpan.TryParse(entry, CultureInfo.InvariantCulture, out at))
            {
                return "";
            }

            // Wrapped, so an Isha iqamah that crosses midnight reads as a time rather than a
            // negative — and so the delay below is measured the short way round.
            at = TimeSpan.FromTicks((at + TimeSpan.FromDays(1)).Ticks % TimeSpan.TicksPerDay);

            var delay = TimeSpan.FromTicks((at - adhan + TimeSpan.FromDays(1)).Ticks % TimeSpan.TicksPerDay);
            if (delay > MaxIqamahDelay) return "";

            return $"{at.Hours:D2}:{at.Minutes:D2}";
        }

        private static string ReadString(JsonElement element, string property)
            => element.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString() ?? ""
                : "";

        /// <summary>Mawaqit sends coordinates as JSON numbers on some records and strings on others.</summary>
        private static double? ReadNumber(JsonElement element, string property)
        {
            if (!element.TryGetProperty(property, out var v)) return null;
            return v.ValueKind switch
            {
                JsonValueKind.Number => v.TryGetDouble(out var d) ? d : null,
                JsonValueKind.String => double.TryParse(v.GetString(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var s) ? s : null,
                _ => null
            };
        }
    }
}
