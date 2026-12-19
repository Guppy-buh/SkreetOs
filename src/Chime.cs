using System;
using System.IO;
using System.Media;
using System.Text;

namespace SkreetOs
{
    // The dashboard's own alert sounds: soft bell-like chimes built in code (no Windows sounds, no files).
    public static class Chime
    {
        const int Rate = 44100;
        static byte[] done, attention, soft;

        // Single soft note: something new or informational (a chat started, an ECC command finished).
        public static void Soft() => Play(soft ??= Build((1174.66, 0.00)));                          // D6

        // Rising two-note chime: something finished.
        public static void Done() => Play(done ??= Build((880.00, 0.00), (1318.51, 0.11)));          // A5 → E6
        // Falling, slightly lower pair: something needs you (error, permission, waiting).
        public static void Attention() => Play(attention ??= Build((987.77, 0.00), (739.99, 0.14), (987.77, 0.28))); // B5 → F#5 → B5

        static void Play(byte[] wav)
        {
            try
            {
                var player = new SoundPlayer(new MemoryStream(wav, false));
                player.Play(); // asynchronous; returns immediately
            }
            catch { }
        }

        // Each note: a sine with a soft overtone, quick attack and exponential decay.
        static byte[] Build(params (double Freq, double Start)[] notes)
        {
            const double noteLen = 0.65, volume = 0.38;
            double total = 0;
            foreach (var n in notes) total = Math.Max(total, n.Start + noteLen);
            int samples = (int)(total * Rate);
            var mix = new double[samples];
            foreach (var (freq, start) in notes)
            {
                int s0 = (int)(start * Rate), len = (int)(noteLen * Rate);
                for (int i = 0; i < len && s0 + i < samples; i++)
                {
                    double t = (double)i / Rate;
                    double env = Math.Min(1, t / 0.006) * Math.Exp(-t * 6.5);
                    double wave = Math.Sin(2 * Math.PI * freq * t) + 0.25 * Math.Sin(2 * Math.PI * freq * 2 * t) * Math.Exp(-t * 10);
                    mix[s0 + i] += wave * env * volume;
                }
            }

            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms, Encoding.ASCII);
            int dataBytes = samples * 2;
            w.Write(Encoding.ASCII.GetBytes("RIFF")); w.Write(36 + dataBytes);
            w.Write(Encoding.ASCII.GetBytes("WAVE"));
            w.Write(Encoding.ASCII.GetBytes("fmt ")); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(Rate); w.Write(Rate * 2); w.Write((short)2); w.Write((short)16);
            w.Write(Encoding.ASCII.GetBytes("data")); w.Write(dataBytes);
            foreach (var v in mix) w.Write((short)(Math.Clamp(v, -1, 1) * short.MaxValue));
            w.Flush();
            return ms.ToArray();
        }
    }
}
