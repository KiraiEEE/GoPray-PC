using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace GoPray.Services
{
    public sealed record SurahInfo(int Number, string Name, string EnglishName, string Meaning,
        int AyahCount, string Revelation);

    /// <param name="Global">Ayah number across the whole Quran; recitation files are keyed by it.</param>
    /// <param name="Page">Page in the Madinah mushaf.</param>
    public sealed record Ayah(int Number, string Text, string Translation, bool Sajda, int Global = 0, int Page = 0);

    /// <summary>
    /// Quran text from api.alquran.cloud (Uthmani script plus Sahih International), fetched one
    /// surah at a time on first open and kept on disk, so a surah read once reads offline after.
    /// </summary>
    public static class QuranService
    {
        private const string Base = "https://api.alquran.cloud/v1";

        /// <summary>The Basmala that opens every surah's first ayah but at-Tawbah's, as the
        /// Uthmani edition writes it. Shown as a heading rather than as part of ayah 1.</summary>
        public const string Basmala =
            "بِسْمِ ٱللَّهِ " +
            "ٱلرَّحْمَٰنِ " +
            "ٱلرَّحِيمِ";

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
        private static readonly SemaphoreSlim Gate = new(1, 1);

        private static readonly string Dir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GoPray", "quran");

        private static List<SurahInfo>? _surahs;

        /// <summary>The surah's name in the interface language: "Al-Baqara", or "البَقَرَةِ"
        /// without the "سُورَةُ" every Arabic name starts with.</summary>
        public static string DisplayName(SurahInfo s)
        {
            if (Localization.Current != "ar") return s.EnglishName;
            int space = s.Name.IndexOf(' ');
            return s.Name.StartsWith("سُ") && space > 0 ? s.Name[(space + 1)..] : s.Name;
        }

        public static async Task<List<SurahInfo>> GetSurahsAsync(CancellationToken token = default)
        {
            if (_surahs != null) return _surahs;

            var path = Path.Combine(Dir, "surahs.json");
            var cached = Read<List<SurahInfo>>(path);
            if (cached is { Count: 114 }) return _surahs = cached;

            using var doc = await GetJsonAsync($"{Base}/surah", token);
            var list = new List<SurahInfo>(114);
            foreach (var s in doc.RootElement.GetProperty("data").EnumerateArray())
            {
                list.Add(new SurahInfo(
                    s.GetProperty("number").GetInt32(),
                    s.GetProperty("name").GetString() ?? "",
                    s.GetProperty("englishName").GetString() ?? "",
                    s.GetProperty("englishNameTranslation").GetString() ?? "",
                    s.GetProperty("numberOfAyahs").GetInt32(),
                    s.GetProperty("revelationType").GetString() ?? ""));
            }

            Write(path, list);
            return _surahs = list;
        }

        public static async Task<List<Ayah>> GetSurahAsync(int number, CancellationToken token = default)
        {
            var path = Path.Combine(Dir, $"{number}.json");
            var cached = Read<List<Ayah>>(path);
            // Files from before page/global numbers were stored are refetched once.
            if (cached is { Count: > 0 } && cached[0].Global > 0) return cached;

            await Gate.WaitAsync(token);
            try
            {
                using var doc = await GetJsonAsync($"{Base}/surah/{number}/editions/quran-uthmani,en.sahih", token);
                var editions = doc.RootElement.GetProperty("data");
                var arabic = editions[0].GetProperty("ayahs");
                var english = editions.GetArrayLength() > 1 ? editions[1].GetProperty("ayahs") : default;

                var ayahs = new List<Ayah>(arabic.GetArrayLength());
                int i = 0;
                foreach (var a in arabic.EnumerateArray())
                {
                    var text = (a.GetProperty("text").GetString() ?? "").Trim('﻿', ' ');
                    if (i == 0 && number is not 1 and not 9 && text.StartsWith(Basmala, StringComparison.Ordinal))
                        text = text[Basmala.Length..].Trim();

                    var translation = english.ValueKind == JsonValueKind.Array && i < english.GetArrayLength()
                        ? english[i].GetProperty("text").GetString() ?? ""
                        : "";

                    // "sajda" is false, or an object describing the prostration.
                    bool sajda = a.TryGetProperty("sajda", out var s) && s.ValueKind == JsonValueKind.Object;

                    ayahs.Add(new Ayah(a.GetProperty("numberInSurah").GetInt32(), text, translation, sajda,
                        a.GetProperty("number").GetInt32(), a.GetProperty("page").GetInt32()));
                    i++;
                }

                Write(path, ayahs);
                return ayahs;
            }
            finally { Gate.Release(); }
        }

        private static async Task<JsonDocument> GetJsonAsync(string url, CancellationToken token)
        {
            using var response = await Http.GetAsync(url, token);
            response.EnsureSuccessStatusCode();
            await using var stream = await response.Content.ReadAsStreamAsync(token);
            return await JsonDocument.ParseAsync(stream, cancellationToken: token);
        }

        private static T? Read<T>(string path) where T : class
        {
            try
            {
                return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path)) : null;
            }
            catch { return null; }
        }

        private static void Write<T>(string path, T value)
        {
            if (SettingsService.Suspended) return;
            try
            {
                Directory.CreateDirectory(Dir);
                var tmp = path + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(value));
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception ex) { App.LogError(ex); }
        }
    }
}
