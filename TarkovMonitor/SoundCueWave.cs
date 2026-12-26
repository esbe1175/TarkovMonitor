using NAudio.Wave;
using System.Buffers.Binary;
using static TarkovMonitor.Sound;

namespace TarkovMonitor
{
    internal static class SoundCueWave
    {
        private const int SampleRate = 24_000;

        public static WaveStream Create(SoundType type, SoundMode mode, int variation)
        {
            double[] notes = type switch
            {
                SoundType.scav_available => [523.25, 659.25, 783.99],
                SoundType.match_found => [659.25, 987.77],
                SoundType.raid_starting => [392.00, 523.25, 659.25],
                SoundType.runthrough_over => [523.25, 783.99],
                SoundType.restart_failed_tasks => [493.88, 392.00, 493.88],
                SoundType.quest_items => [587.33, 659.25],
                SoundType.air_filter_on => [440.00, 587.33],
                SoundType.air_filter_off => [587.33, 440.00],
                _ => [523.25]
            };

            var radio = mode is SoundMode.RadioEnglish or SoundMode.RadioRussian;
            var leadIn = radio ? Samples(80) : 0;
            var tail = radio ? Samples(55) : 0;
            var gap = Samples(30);
            var noteLength = Samples(mode == SoundMode.RadioRussian ? 145 : 115);
            var bodyEnd = leadIn + notes.Length * (noteLength + gap) - gap;
            var pcm = new byte[(bodyEnd + tail) * sizeof(short)];

            if (radio)
            {
                var noise = new Random((int)type * 31 + (int)mode * 7 + variation);
                RenderStatic(pcm, 0, leadIn, noise, 0.30);
                RenderStatic(pcm, bodyEnd, tail, noise, 0.20);
            }

            for (var i = 0; i < notes.Length; i++)
            {
                var offset = leadIn + i * (noteLength + gap);
                var frequency = radio ? notes[i] * (0.73 + variation * 0.035) : notes[i];
                for (var sample = 0; sample < noteLength; sample++)
                {
                    var position = radio ? sample / 6 * 6 : sample;
                    var phase = Math.Tau * frequency * position / SampleRate;
                    var tone = Math.Sin(phase) + 0.23 * Math.Sin(phase * 2);
                    if (radio)
                        tone = Math.Round(tone * 7) / 7;

                    var envelope = Math.Min(1, sample / (double)Samples(9));
                    envelope *= Math.Pow(1 - sample / (double)noteLength, 1.6);
                    WriteSample(pcm, offset + sample, 0.43 * tone * envelope);
                }
            }

            return new RawSourceWaveStream(new MemoryStream(pcm, writable: false), new WaveFormat(SampleRate, 16, 1));
        }

        private static int Samples(int milliseconds) => SampleRate * milliseconds / 1000;

        private static void RenderStatic(byte[] pcm, int offset, int length, Random noise, double level)
        {
            var low = 0.0;
            var high = 0.0;
            for (var sample = 0; sample < length; sample++)
            {
                var input = noise.NextDouble() * 2 - 1;
                low += 0.10 * (input - low);
                high += 0.56 * (input - high);
                var envelope = Math.Sin(Math.PI * sample / length);
                WriteSample(pcm, offset + sample, (high - low) * envelope * level);
            }
        }

        private static void WriteSample(byte[] pcm, int sample, double value) =>
            BinaryPrimitives.WriteInt16LittleEndian(pcm.AsSpan(sample * sizeof(short), sizeof(short)), (short)(short.MaxValue * value));
    }
}
