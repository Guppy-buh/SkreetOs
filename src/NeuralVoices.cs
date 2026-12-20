using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using SherpaOnnx;

namespace SkreetOs
{
    // Gain: how much the voice is raised to a normal speech level (about -14 dBFS), so they all sound equally loud.
    public sealed record NeuralVoice(string Id, string Name, int Speaker, float Gain);

    // SkreetOs's own voices: the Kokoro speech model, run on this PC's processor (sherpa-onnx). Nothing goes online.
    // get-voices.ps1 (run by build.ps1) downloads the model once. It is loaded when first needed (about 600 MB of
    // memory) and unloaded after a few quiet minutes.
    public static class NeuralVoices
    {
        // Speaker: the voice's number in the model (af_ and am_: American). The first is the default.
        public static readonly IReadOnlyList<NeuralVoice> All = new[]
        {
            new NeuralVoice("kokoro:heart", "Heart (female)", 3, 3f),
            new NeuralVoice("kokoro:bella", "Bella (female)", 2, 2.6f),
            new NeuralVoice("kokoro:sarah", "Sarah (female)", 9, 2.35f),
            new NeuralVoice("kokoro:michael", "Michael (male)", 16, 3f),
            new NeuralVoice("kokoro:fenrir", "Fenrir (male)", 14, 2f),
            new NeuralVoice("kokoro:puck", "Puck (male)", 18, 1.85f),
        };

        public static readonly string Dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkreetOs", "voices", "kokoro-multi-lang-v1_0");

        static readonly TimeSpan IdleUnload = TimeSpan.FromMinutes(5);
        static readonly SemaphoreSlim gate = new(1, 1);   // one message at a time uses the engine
        static readonly Timer idle = new(_ => Unload());
        static OfflineTts engine;

        // Every file the engine opens; get-voices.ps1 moves the folder into place only once it is complete.
        public static bool Installed =>
            new[] { "model.onnx", "voices.bin", "tokens.txt", "lexicon-us-en.txt" }.All(f => File.Exists(Path.Combine(Dir, f))) &&
            Directory.Exists(Path.Combine(Dir, "espeak-ng-data"));

        // No voice picked, or one SkreetOs no longer has: the default.
        public static NeuralVoice Find(string id) => All.FirstOrDefault(v => v.Id == id) ?? All[0];

        // Speaks the text and ends when it has been heard, or soon after the token is cancelled (the sound stops at once).
        // rate: -10 (half speed) to 10 (double); volume: 0 to 100.
        public static Task SpeakAsync(string text, NeuralVoice voice, int rate, int volume, CancellationToken cancel) => Task.Run(async () =>
        {
            await gate.WaitAsync(cancel);
            try
            {
                idle.Change(Timeout.Infinite, Timeout.Infinite);
                using var speaker = new WaveSpeaker(Load().SampleRate);
                // The next sentences are prepared while one plays, so there are no gaps.
                using var ready = new BlockingCollection<float[]>(2);
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
                var prepare = Task.Run(() =>
                {
                    try { foreach (var part in Split(text)) ready.Add(Generate(part, voice, rate), stop.Token); }
                    finally { ready.CompleteAdding(); }
                });
                try
                {
                    foreach (var samples in ready.GetConsumingEnumerable(cancel)) speaker.Play(samples, voice.Gain, volume / 100f, cancel);
                }
                finally
                {
                    stop.Cancel();
                    // The engine must be idle before the next message (or Unload) gets it.
                    try { await prepare; } catch (OperationCanceledException) { }
                }
            }
            finally
            {
                idle.Change(IdleUnload, Timeout.InfiniteTimeSpan);
                gate.Release();
            }
        });

        static OfflineTts Load()
        {
            if (engine != null) return engine;
            if (!Installed) throw new InvalidOperationException("The voice files are missing. Run build.ps1 to download them.");
            string At(string name) => Path.Combine(Dir, name);
            var c = new OfflineTtsConfig();
            c.Model.Kokoro.Model = At("model.onnx");
            c.Model.Kokoro.Voices = At("voices.bin");
            c.Model.Kokoro.Tokens = At("tokens.txt");
            c.Model.Kokoro.DataDir = At("espeak-ng-data");   // sounds out words the lexicon doesn't know
            c.Model.Kokoro.Lexicon = At("lexicon-us-en.txt");
            c.Model.NumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4);   // more isn't faster
            c.Model.Provider = "cpu";
            return engine = new OfflineTts(c);
        }

        // Only while holding the gate.
        static float[] Generate(string text, NeuralVoice voice, int rate)
        {
            if (!text.Any(char.IsLetterOrDigit)) return Array.Empty<float>();
            var audio = Load().Generate(text, (float)Math.Pow(2, Math.Clamp(rate, -10, 10) / 10.0), voice.Speaker);
            if (audio.Handle == IntPtr.Zero) return Array.Empty<float>();   // nothing speakable in it
            try { return audio.Samples ?? Array.Empty<float>(); }
            finally { audio.Dispose(); }
        }

        internal static float[] GenerateForTest(string text, NeuralVoice voice)
        {
            gate.Wait();
            try { return Generate(text, voice, 0); }
            finally { gate.Release(); }
        }

        internal static void Unload()
        {
            if (!gate.Wait(0)) return;   // speaking: the timer starts again when that ends
            try { engine?.Dispose(); engine = null; }
            finally { gate.Release(); }
        }

        static readonly Regex Breaks = new(@"\n+|(?<=[.!?…])\s+(?=[\p{Lu}\d""'(])");
        const int Short = 40, Long = 300;

        // Sentences, so the first is heard quickly. Very short ones join the next; very long ones are cut at a space.
        internal static List<string> Split(string text)
        {
            var parts = new List<string>();
            var held = "";
            foreach (var piece in Breaks.Split(text ?? ""))
            {
                var s = (held + " " + piece).Trim();
                held = "";
                while (s.Length > Long)
                {
                    int cut = s.LastIndexOfAny(new[] { ',', ';', ':' }, Long - 1);
                    if (cut < Long / 2) cut = s.LastIndexOf(' ', Long - 1);
                    if (cut < Long / 2) cut = Long - (char.IsHighSurrogate(s[Long - 1]) ? 2 : 1);
                    parts.Add(s.Substring(0, cut + 1).Trim());
                    s = s.Substring(cut + 1).Trim();
                }
                if (s.Length < Short) held = s; else parts.Add(s);
            }
            if (held != "") parts.Add(held);
            return parts;
        }
    }

    // Plays mono samples on the default audio device and waits for them. (SoundPlayer can't be used: it plays one sound
    // per app, so an alert chime would cut the voice off.) One thread at a time.
    sealed class WaveSpeaker : IDisposable
    {
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct Format { public short Tag, Channels; public int Rate, BytesPerSecond; public short Align, Bits, Extra; }

        [StructLayout(LayoutKind.Sequential)]
        struct Header { public IntPtr Data; public int Length, Recorded; public IntPtr User; public int Flags, Loops; public IntPtr Next, Reserved; }

        [DllImport("winmm.dll")] static extern int waveOutOpen(out IntPtr device, int id, ref Format format, IntPtr callback, IntPtr instance, int flags);
        [DllImport("winmm.dll")] static extern int waveOutPrepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveOutUnprepareHeader(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveOutWrite(IntPtr device, IntPtr header, int size);
        [DllImport("winmm.dll")] static extern int waveOutReset(IntPtr device);
        [DllImport("winmm.dll")] static extern int waveOutClose(IntPtr device);

        const int DefaultDevice = -1, CallbackEvent = 0x50000, Done = 1;
        static readonly int HeaderSize = Marshal.SizeOf<Header>();
        static readonly int FlagsAt = (int)Marshal.OffsetOf<Header>(nameof(Header.Flags));

        readonly AutoResetEvent played = new(false);
        readonly int rate;
        readonly IntPtr device;

        public WaveSpeaker(int rate)
        {
            this.rate = rate;
            var f = new Format { Tag = 1, Channels = 1, Rate = rate, BytesPerSecond = rate * 2, Align = 2, Bits = 16 };
            int error = waveOutOpen(out device, DefaultDevice, ref f, played.SafeWaitHandle.DangerousGetHandle(), IntPtr.Zero, CallbackEvent);
            if (error != 0) { played.Dispose(); throw new InvalidOperationException($"No audio device is available (error {error})."); }
        }

        public void Play(float[] samples, float gain, float volume, CancellationToken cancel)
        {
            cancel.ThrowIfCancellationRequested();
            if (samples.Length == 0) return;
            var pcm = new short[samples.Length];
            for (int i = 0; i < pcm.Length; i++) pcm[i] = (short)(Louder(samples[i], gain) * volume * short.MaxValue);
            IntPtr data = Marshal.AllocHGlobal(pcm.Length * 2), header = Marshal.AllocHGlobal(HeaderSize);
            try
            {
                Marshal.Copy(pcm, 0, data, pcm.Length);
                Marshal.StructureToPtr(new Header { Data = data, Length = pcm.Length * 2 }, header, false);
                Check(waveOutPrepareHeader(device, header, HeaderSize));
                try
                {
                    Check(waveOutWrite(device, header, HeaderSize));
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    var limit = TimeSpan.FromSeconds((double)pcm.Length / rate + 5);   // a device unplugged mid-sentence may never finish
                    var waits = new[] { played, cancel.WaitHandle };
                    while ((Marshal.ReadInt32(header, FlagsAt) & Done) == 0)
                    {
                        WaitHandle.WaitAny(waits, 250);
                        cancel.ThrowIfCancellationRequested();
                        if (clock.Elapsed > limit) throw new InvalidOperationException("The audio device stopped responding.");
                    }
                }
                finally
                {
                    waveOutReset(device);   // gives the buffer back, so it can be freed
                    waveOutUnprepareHeader(device, header, HeaderSize);
                }
            }
            finally { Marshal.FreeHGlobal(header); Marshal.FreeHGlobal(data); }
        }

        // The model speaks quietly (-19 to -24 dBFS, depending on the voice): raise it by the voice's gain. The few peaks
        // above Knee are rounded off below full scale, so they don't crackle.
        const float Knee = 0.7f;
        internal static float Louder(float sample, float gain)
        {
            float x = sample * gain, size = Math.Abs(x);
            return size <= Knee ? x : Math.Sign(x) * (Knee + (1 - Knee) * MathF.Tanh((size - Knee) / (1 - Knee)));
        }

        static void Check(int error)
        {
            if (error != 0) throw new InvalidOperationException($"The audio device reported error {error}.");
        }

        public void Dispose()
        {
            waveOutReset(device);
            waveOutClose(device);
            played.Dispose();
        }
    }
}
