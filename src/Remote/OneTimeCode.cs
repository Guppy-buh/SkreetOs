using System;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SkreetOs
{
    // A pairing code ("K7QM-2XRT") for a phone (RemoteAuth.cs) or a PC (Sync/SyncHub.cs): it works once, for 10 minutes, and
    // ends after 5 wrong tries. Only its hash is held, in memory. Thread-safe.
    internal sealed class OneTimeCode(Func<DateTime> now)
    {
        public const int MaxTries = 5;
        public static readonly TimeSpan Life = TimeSpan.FromMinutes(10);
        const string Alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";   // no 0/O, 1/I/L

        readonly object gate = new();
        byte[] hash;
        DateTime expires;
        int tries;

        public DateTime? ExpiresUtc { get { lock (gate) return hash != null && now() < expires ? expires : null; } }

        // Any earlier code stops working.
        public string New()
        {
            var code = RandomNumberGenerator.GetString(Alphabet, 8);
            lock (gate) { hash = Hash(code); expires = now() + Life; tries = 0; }
            return code.Substring(0, 4) + "-" + code.Substring(4);
        }

        public void Cancel() { lock (gate) hash = null; }

        // True once for the right code. False when it's wrong, used, expired or had too many wrong tries.
        public bool Use(string code)
        {
            var given = Hash(new string((code ?? "").Where(char.IsAsciiLetterOrDigit).Take(64).ToArray()).ToUpperInvariant());
            lock (gate)
            {
                if (hash == null || now() >= expires) { hash = null; return false; }
                if (!CryptographicOperations.FixedTimeEquals(given, hash))
                {
                    if (++tries >= MaxTries) hash = null;
                    return false;
                }
                hash = null;
                return true;
            }
        }

        static byte[] Hash(string s) => SHA256.HashData(Encoding.UTF8.GetBytes(s));
    }
}
