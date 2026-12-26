using NAudio.Wave;
using NAudio.Wave.SampleProviders;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace TarkovMonitor
{
    internal static class Sound
    {
        private static Properties.Settings Settings => Properties.Settings.Default;
        private static string CustomSoundsPath => Path.GetFullPath(Path.Join(Application.UserAppDataPath, "..", "sounds"));
        public static string RadioSoundsPath => Path.Join(CustomSoundsPath, "radio");
        private static string CustomSoundPath(SoundType type) => Path.Join(CustomSoundsPath, $"{type}.mp3");
        private static readonly object ModeLock = new();

        public static bool HasCustomSound(SoundType type) => File.Exists(CustomSoundPath(type));

        public static void ImportCustomSound(SoundType type, string path)
        {
            using (var stream = File.OpenRead(path))
            using (var source = new Mp3FileReader(stream))
            {
                if (source.Length == 0)
                    throw new InvalidDataException("The selected MP3 contains no audio.");
            }

            var destination = CustomSoundPath(type);
            if (string.Equals(Path.GetFullPath(path), destination, StringComparison.OrdinalIgnoreCase))
                return;

            Directory.CreateDirectory(CustomSoundsPath);
            var temporaryPath = destination + $".{Guid.NewGuid():N}.tmp";
            try
            {
                File.Copy(path, temporaryPath);
                File.Move(temporaryPath, destination, overwrite: true);
            }
            finally
            {
                File.Delete(temporaryPath);
            }
        }

        public static void RemoveCustomSound(SoundType type)
        {
            File.Delete(CustomSoundPath(type));
            if (GetMode(type) == SoundMode.Custom)
                SetMode(type, SoundMode.Tone);
        }

        public static SoundMode GetMode(SoundType type) => ResolveMode(type, ReadModes());

        public static void SetMode(SoundType type, SoundMode mode)
        {
            lock (ModeLock)
            {
                var modes = ReadModes();
                if (type is SoundType.air_filter_on or SoundType.air_filter_off)
                {
                    // Legacy profiles have one alert switch for both filter sounds.
                    modes[SoundType.air_filter_on] = ResolveMode(SoundType.air_filter_on, modes);
                    modes[SoundType.air_filter_off] = ResolveMode(SoundType.air_filter_off, modes);
                }

                modes[type] = mode;
                Settings.notificationSoundModes = JsonSerializer.Serialize(modes);

                // Keep the existing watcher gates in sync with the per-event controls.
                var enabled = mode != SoundMode.Off;
                switch (type)
                {
                    case SoundType.raid_starting: Settings.raidStartAlert = enabled; break;
                    case SoundType.match_found: Settings.matchFoundAlert = enabled; break;
                    case SoundType.restart_failed_tasks: Settings.restartTaskAlert = enabled; break;
                    case SoundType.runthrough_over: Settings.runthroughAlert = enabled; break;
                    case SoundType.scav_available: Settings.scavCooldownAlert = enabled; break;
                    case SoundType.quest_items: Settings.questItemsAlert = enabled; break;
                    case SoundType.air_filter_on:
                    case SoundType.air_filter_off:
                        Settings.airFilterAlert = modes[SoundType.air_filter_on] != SoundMode.Off
                            || modes[SoundType.air_filter_off] != SoundMode.Off;
                        break;
                }

                Settings.Save();
            }
        }

        private static Dictionary<SoundType, SoundMode> ReadModes()
        {
            try
            {
                return JsonSerializer.Deserialize<Dictionary<SoundType, SoundMode>>(Settings.notificationSoundModes) ?? new();
            }
            catch (JsonException)
            {
                return new();
            }
        }

        private static SoundMode ResolveMode(SoundType type, Dictionary<SoundType, SoundMode> modes)
        {
            if (modes.TryGetValue(type, out var mode) && Enum.IsDefined(mode))
                return mode;

            var enabled = type switch
            {
                SoundType.raid_starting => Settings.raidStartAlert,
                SoundType.match_found => Settings.matchFoundAlert,
                SoundType.restart_failed_tasks => Settings.restartTaskAlert,
                SoundType.runthrough_over => Settings.runthroughAlert,
                SoundType.scav_available => Settings.scavCooldownAlert,
                SoundType.quest_items => Settings.questItemsAlert,
                SoundType.air_filter_on or SoundType.air_filter_off => Settings.airFilterAlert,
                _ => false
            };
            if (!enabled)
                return SoundMode.Off;
            return HasCustomSound(type) ? SoundMode.Custom : SoundMode.Tone;
        }

        public static Task Play(string key)
        {
            if (!Enum.TryParse<SoundType>(key, out var type) || !Enum.IsDefined(type))
                return Task.FromException(new ArgumentException("Unknown sound cue.", nameof(key)));
            return Play(type, GetMode(type));
        }

        public static Task Preview(SoundType type)
        {
            var mode = GetMode(type);
            return Play(type, mode == SoundMode.Off ? SoundMode.Tone : mode);
        }

        private static Task Play(SoundType type, SoundMode mode)
        {
            var volume = Math.Clamp(Settings.notificationVolume, 0, 100);
            if (mode == SoundMode.Off || volume == 0)
                return Task.CompletedTask;

            var device = Settings.notificationsDevice;
            var varyRadio = Settings.varyRadioCues;
            return Task.Run(async () =>
            {
                using var reader = OpenCue(type, mode, varyRadio);
                var samples = new SampleChannel(reader) { Volume = volume / 100f };
                using var output = new WaveOutEvent
                {
                    DeviceNumber = device >= 0 && device < WaveOut.DeviceCount ? device : -1
                };
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                output.PlaybackStopped += (_, e) =>
                {
                    if (e.Exception is { } exception)
                        stopped.TrySetException(exception);
                    else
                        stopped.TrySetResult();
                };
                output.Init(new SampleToWaveProvider16(samples));
                output.Play();
                await stopped.Task;
            });
        }

        private static WaveStream OpenCue(SoundType type, SoundMode mode, bool varyRadio)
        {
            if (mode == SoundMode.Custom && TryOpenMp3(CustomSoundPath(type)) is { } custom)
                return custom;

            if (mode is SoundMode.RadioEnglish or SoundMode.RadioRussian)
            {
                var language = mode == SoundMode.RadioEnglish ? "en" : "ru";
                var folder = Path.Join(RadioSoundsPath, language);
                var primary = Path.Join(folder, $"{type}.mp3");
                string[] clips = [primary];
                if (varyRadio)
                {
                    try
                    {
                        clips = Directory.GetFiles(folder, $"{type}-*.mp3").Append(primary).ToArray();
                        Random.Shared.Shuffle(clips.AsSpan());
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                    {
                        // The default clip can still be tried when alternates are inaccessible.
                    }
                }
                foreach (var path in clips)
                {
                    if (TryOpenMp3(path) is { } voice)
                        return voice;
                }

                // The built-in radio cues are placeholders for the eventual voice pack.
                return SoundCueWave.Create(type, mode, varyRadio ? Random.Shared.Next(3) : 0);
            }

            return SoundCueWave.Create(type, SoundMode.Tone, variation: 0);
        }

        private static Mp3FileReader? TryOpenMp3(string path)
        {
            if (!File.Exists(path))
                return null;

            try
            {
                var reader = new Mp3FileReader(new MemoryStream(File.ReadAllBytes(path), writable: false));
                if (reader.Length > 0)
                    return reader;
                reader.Dispose();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or FormatException or ArgumentException or InvalidOperationException)
            {
                // A missing or unreadable override falls back to the built-in cue.
            }
            return null;
        }

        public static Dictionary<int, string> GetPlaybackDevices()
        {
            Dictionary<int, string> devices = new()
            {
                { -1, LocalizationService.T("DefaultDevice") }
            };

            // WaveOutCapabilities.ProductName is backed by the fixed-size
            // WAVEOUTCAPS product-name field, so Windows truncates longer
            // endpoint names before the UI ever receives them. Keep the
            // WaveOut indexes for playback, but use the full Core Audio
            // friendly names for display after matching each endpoint by
            // its original (possibly truncated) WaveOut name.
            List<string> endpointNames = new();
            try
            {
                using var enumerator = new NAudio.CoreAudioApi.MMDeviceEnumerator();
                var endpoints = enumerator.EnumerateAudioEndPoints(
                    NAudio.CoreAudioApi.DataFlow.Render,
                    NAudio.CoreAudioApi.DeviceState.Active);
                foreach (var endpoint in endpoints)
                {
                    using (endpoint)
                    {
                        endpointNames.Add(endpoint.FriendlyName);
                    }
                }
            }
            catch
            {
                // The WaveOut names below remain a usable fallback if Core
                // Audio enumeration is unavailable during startup.
            }

            HashSet<int> matchedEndpointIndexes = new();
            for (var deviceNum = 0; deviceNum < WaveOut.DeviceCount; deviceNum++)
            {
                WaveOutCapabilities deviceInfo = WaveOut.GetCapabilities(deviceNum);
                var displayName = deviceInfo.ProductName;
                for (var endpointIndex = 0; endpointIndex < endpointNames.Count; endpointIndex++)
                {
                    if (matchedEndpointIndexes.Contains(endpointIndex))
                    {
                        continue;
                    }

                    var endpointName = endpointNames[endpointIndex];
                    if (!string.Equals(endpointName, deviceInfo.ProductName, StringComparison.OrdinalIgnoreCase)
                        && !endpointName.StartsWith(deviceInfo.ProductName, StringComparison.OrdinalIgnoreCase)
                        && !deviceInfo.ProductName.StartsWith(endpointName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    displayName = endpointName;
                    matchedEndpointIndexes.Add(endpointIndex);
                    break;
                }

                devices.Add(deviceNum, string.IsNullOrWhiteSpace(displayName)
                    ? deviceInfo.ProductName
                    : displayName);
            }
            return devices;
        }
        public enum SoundType
        {
            air_filter_off,
            air_filter_on,
            match_found,
            raid_starting,
            restart_failed_tasks,
            runthrough_over,
            scav_available,
            quest_items,
        }

        [JsonConverter(typeof(JsonStringEnumConverter<SoundMode>))]
        internal enum SoundMode
        {
            Off,
            Tone,
            RadioEnglish,
            RadioRussian,
            Custom
        }
    }
}
