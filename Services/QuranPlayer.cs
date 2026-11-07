using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading.Tasks;
using System.Windows;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace GoPray.Services
{
    /// <summary>Reciters on the free islamic.network audio CDN (the same list as the mobile app).</summary>
    public sealed record Reciter(string Id, string Name, int Bitrate)
    {
        public string Url(int globalAyah) => $"https://cdn.islamic.network/quran/audio/{Bitrate}/{Id}/{globalAyah}.mp3";
        public override string ToString() => Name;
    }

    /// <summary>
    /// Recites a surah ayah by ayah, gaplessly: one audio device stays open for the whole surah
    /// and each ayah is fed into it the moment the previous one ends. Files are downloaded a few
    /// ayahs ahead and kept on disk. Lives outside the window, so it carries on when that closes.
    /// </summary>
    public static class QuranPlayer
    {
        public static readonly Reciter[] Reciters =
        {
            new("ar.alafasy", "Mishary Alafasy", 128),
            new("ar.abdurrahmaansudais", "Abdurrahman As-Sudais", 192),
            new("ar.saoodshuraym", "Saud Ash-Shuraym", 64),
            new("ar.mahermuaiqly", "Maher Al-Muaiqly", 128),
            new("ar.hudhaify", "Ali Al-Hudhaify", 128),
            new("ar.abdulbasitmurattal", "Abdul Basit (Murattal)", 192),
            new("ar.minshawi", "Mohamed Al-Minshawi", 128),
            new("ar.husary", "Mahmoud Al-Husary", 128)
        };

        private const int Prefetch = 2;

        private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };
        private static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "GoPray", "quran", "audio");
        private static readonly HashSet<string> Downloading = new();

        private static WaveOutEvent? _output;
        private static Playlist? _playlist;
        private static int _generation;
        private static List<Ayah> _ayahs = new();

        public static int Surah { get; private set; }
        public static string SurahName { get; private set; } = "";
        /// <summary>Index into the surah's ayahs of the one playing (or paused); -1 when stopped.</summary>
        public static int Index { get; private set; } = -1;
        public static bool IsPlaying { get; private set; }
        /// <summary>Waiting for the current ayah's file to arrive.</summary>
        public static bool IsLoading { get; private set; }
        public static bool IsActive => Index >= 0;
        public static int CurrentAyah => Index >= 0 && Index < _ayahs.Count ? _ayahs[Index].Number : 0;

        /// <summary>Raised on the UI thread whenever the ayah, play state or loading state changes.</summary>
        public static event Action? Changed;

        public static Reciter Current =>
            Reciters.FirstOrDefault(r => r.Id == PrayerService.Instance.Settings.QuranReciter) ?? Reciters[0];

        public static void Play(int surah, string surahName, List<Ayah> ayahs, int index)
        {
            if (ayahs.Count == 0) return;
            Surah = surah;
            SurahName = surahName;
            _ayahs = ayahs;
            Start(Math.Clamp(index, 0, ayahs.Count - 1));
        }

        public static void Toggle()
        {
            if (!IsActive) return;
            if (_output == null) { Start(Index); return; }

            if (IsPlaying) _output.Pause();
            else _output.Play();
            IsPlaying = !IsPlaying;
            Raise();
        }

        public static void Pause()
        {
            if (_output == null || !IsPlaying) return;
            _output.Pause();
            IsPlaying = false;
            Raise();
        }

        public static void Next() { if (IsActive && Index < _ayahs.Count - 1) Start(Index + 1); }
        public static void Previous() { if (IsActive) Start(Math.Max(0, Index - 1)); }

        /// <summary>Switching reciter restarts the current ayah in the new voice.</summary>
        public static void ReciterChanged() { if (IsActive) Start(Index); }

        public static void Stop()
        {
            _generation++;
            Release();
            Index = -1;
            IsPlaying = false;
            IsLoading = false;
            Raise();
        }

        /// <summary>A jump or a fresh start: new playlist and device, cutting off what was queued.</summary>
        private static void Start(int index)
        {
            int generation = ++_generation;
            Release();

            var reciter = Current;
            var dir = Path.Combine(Root, reciter.Id);
            var files = _ayahs.Select(a => Path.Combine(dir, $"{a.Global}.mp3")).ToArray();

            Index = index;
            IsPlaying = true;
            IsLoading = !IsReady(files[index]);
            EnsureDownloads(reciter, index);

            var playlist = new Playlist(files, index);
            playlist.AyahStarted += i => Dispatch(() =>
            {
                if (generation != _generation) return;
                Index = i;
                IsLoading = false;
                EnsureDownloads(reciter, i);
                Raise();
            });
            playlist.Waiting += () => Dispatch(() =>
            {
                if (generation != _generation) return;
                IsLoading = true;
                EnsureDownloads(reciter, Index); // retries a failed or discarded file
                Raise();
            });

            try
            {
                // Short buffers: the highlight follows the voice closely, and a jump cuts in fast.
                var output = new WaveOutEvent { DesiredLatency = 150, NumberOfBuffers = 3 };
                output.PlaybackStopped += (_, e) => Dispatch(() =>
                {
                    if (e.Exception != null) App.LogError(e.Exception);
                    if (generation != _generation) return;

                    // The surah ran to its end: carry straight on into the next one.
                    if (e.Exception == null && playlist.Finished && Surah < 114) _ = ContinueAsync(Surah + 1, generation);
                    else Stop();
                });
                output.Init(playlist);
                output.Play();
                _output = output;
                _playlist = playlist;
            }
            catch (Exception ex)
            {
                App.LogError(ex);
                Release();
                IsPlaying = false;
            }
            Raise();
        }

        private static bool IsReady(string path) => File.Exists(path);

        private static async Task ContinueAsync(int surah, int generation)
        {
            Release();
            IsLoading = true;
            Raise();
            try
            {
                var info = (await QuranService.GetSurahsAsync()).FirstOrDefault(s => s.Number == surah);
                var ayahs = await QuranService.GetSurahAsync(surah);
                if (generation != _generation || info == null) return;
                Play(surah, QuranService.DisplayName(info), ayahs, 0);
            }
            catch (Exception ex)
            {
                App.LogError(ex);
                if (generation == _generation) Stop();
            }
        }

        /// <summary>The current ayah and the next few, fetched in order and never twice at once.</summary>
        private static void EnsureDownloads(Reciter reciter, int from)
        {
            for (int i = from; i < Math.Min(_ayahs.Count, from + 1 + Prefetch); i++)
                _ = FetchAsync(reciter, _ayahs[i].Global);
        }

        private static async Task FetchAsync(Reciter reciter, int global)
        {
            var dir = Path.Combine(Root, reciter.Id);
            var path = Path.Combine(dir, $"{global}.mp3");
            if (File.Exists(path)) return;

            lock (Downloading) { if (!Downloading.Add(path)) return; }
            try
            {
                Directory.CreateDirectory(dir);
                var bytes = await Http.GetByteArrayAsync(reciter.Url(global));
                var part = path + ".part";
                await File.WriteAllBytesAsync(part, bytes);
                File.Move(part, path, overwrite: true);
            }
            catch (Exception ex) { App.LogError(ex); }
            finally { lock (Downloading) Downloading.Remove(path); }
        }

        private static void Release()
        {
            var output = _output;
            var playlist = _playlist;
            _output = null;
            _playlist = null;
            if (output != null)
            {
                try { output.Stop(); } catch { }
                try { output.Dispose(); } catch { }
            }
            playlist?.Dispose();
        }

        private static void Dispatch(Action action)
        {
            var dispatcher = Application.Current?.Dispatcher;
            if (dispatcher == null || dispatcher.CheckAccess()) action();
            else dispatcher.BeginInvoke(action);
        }

        private static void Raise() => Dispatch(() => Changed?.Invoke());

        /// <summary>
        /// The ayah files back to back as one stream, in one fixed format so every reciter and
        /// file plays through the same open device. Read runs on NAudio's playback thread.
        /// </summary>
        private sealed class Playlist : ISampleProvider, IDisposable
        {
            private readonly string[] _files;
            private readonly object _gate = new();
            private int _index;
            private WaveStream? _reader;
            private ISampleProvider? _source;
            private bool _waiting;
            private long _waitingSince;
            private bool _disposed;

            public event Action<int>? AyahStarted;
            public event Action? Waiting;

            public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(44100, 2);

            /// <summary>Every ayah has played through.</summary>
            public bool Finished { get { lock (_gate) return _index >= _files.Length; } }

            public Playlist(string[] files, int start)
            {
                _files = files;
                _index = start;
            }

            public int Read(float[] buffer, int offset, int count)
            {
                lock (_gate)
                {
                    int written = 0;
                    while (written < count && !_disposed)
                    {
                        if (_source == null)
                        {
                            if (_index >= _files.Length) break; // end of surah: let the device stop

                            if (!TryOpen(_files[_index]))
                            {
                                // Not downloaded yet: keep the device running on silence.
                                // Re-asked every few seconds, so a dropped connection recovers.
                                if (!_waiting || Environment.TickCount64 - _waitingSince > 4000)
                                {
                                    _waiting = true;
                                    _waitingSince = Environment.TickCount64;
                                    Waiting?.Invoke();
                                }
                                Array.Clear(buffer, offset + written, count - written);
                                return count;
                            }

                            _waiting = false;
                            AyahStarted?.Invoke(_index);
                        }

                        int read = _source!.Read(buffer, offset + written, count - written);
                        written += read;
                        if (read == 0)
                        {
                            CloseCurrent();
                            _index++;
                        }
                    }
                    return written;
                }
            }

            private bool TryOpen(string path)
            {
                if (!File.Exists(path)) return false;
                try
                {
                    var reader = new Mp3FileReader(path);
                    ISampleProvider source = reader.ToSampleProvider();
                    if (source.WaveFormat.Channels == 1) source = new MonoToStereoSampleProvider(source);
                    if (source.WaveFormat.SampleRate != WaveFormat.SampleRate)
                        source = new WdlResamplingSampleProvider(source, WaveFormat.SampleRate);
                    _reader = reader;
                    _source = source;
                    return true;
                }
                catch (Exception ex)
                {
                    // A broken download: drop it so the next attempt fetches it again.
                    App.LogError(ex);
                    try { File.Delete(path); } catch { }
                    return false;
                }
            }

            private void CloseCurrent()
            {
                try { _reader?.Dispose(); } catch { }
                _reader = null;
                _source = null;
            }

            public void Dispose()
            {
                lock (_gate)
                {
                    _disposed = true;
                    CloseCurrent();
                }
            }
        }
    }
}
