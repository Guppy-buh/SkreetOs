using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace SkreetOs
{
    // A paired phone. Only the hash of its token is kept, so config.json can't be used to sign in.
    public sealed class RemoteDevice
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public string TokenHash { get; set; }     // SHA-256, hex
        public DateTime PairedUtc { get; set; }
        public DateTime LastSeenUtc { get; set; }
    }

    // Who may use the web app. Settings shows a pairing code (typed or scanned as a QR code); a browser trades it once
    // for a random 256-bit token of its own. Codes last 10 minutes and die after 5 wrong tries. Secrets are compared in
    // constant time and never logged. Thread-safe.
    public sealed class RemoteAuth
    {
        public const int MaxTries = 5, MaxDevices = 20;
        public static readonly TimeSpan CodeLife = TimeSpan.FromMinutes(10), IdleLife = TimeSpan.FromDays(90);
        const string Alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";   // no 0/O, 1/I/L

        readonly object gate = new();
        readonly Func<DateTime> now;
        readonly List<RemoteDevice> devices;
        byte[] codeHash;
        DateTime codeExpires;
        int tries;

        // The device list changed (paired, removed, seen): copies, safe to save. Raised on the caller's thread.
        public event Action<List<RemoteDevice>> Changed;
        public event Action<RemoteDevice> Paired;

        public RemoteAuth(IEnumerable<RemoteDevice> saved = null, Func<DateTime> now = null)
        {
            this.now = now ?? (() => DateTime.UtcNow);
            devices = (saved ?? Enumerable.Empty<RemoteDevice>()).Where(d => d?.Id != null && HashBytes(d.TokenHash) != null).Select(Copy).ToList();
        }

        public List<RemoteDevice> Devices { get { lock (gate) return devices.Select(Copy).ToList(); } }
        public DateTime? CodeExpiresUtc { get { lock (gate) return codeHash != null && now() < codeExpires ? codeExpires : null; } }

        // A new pairing code ("K7QM-2XRT"); any earlier one stops working.
        public string NewCode()
        {
            var code = RandomNumberGenerator.GetString(Alphabet, 8);
            lock (gate) { codeHash = Hash(code); codeExpires = now() + CodeLife; tries = 0; }
            return code.Substring(0, 4) + "-" + code.Substring(4);
        }

        public void CancelCode() { lock (gate) codeHash = null; }

        // Trades the code for a device token, or null when it's wrong, used, expired or had too many wrong tries.
        public string Pair(string code, string name)
        {
            var given = Hash(new string((code ?? "").Where(char.IsAsciiLetterOrDigit).Take(64).ToArray()).ToUpperInvariant());
            string token;
            RemoteDevice device;
            List<RemoteDevice> copy;
            lock (gate)
            {
                if (codeHash == null || now() >= codeExpires) { codeHash = null; return null; }
                if (!CryptographicOperations.FixedTimeEquals(given, codeHash))
                {
                    if (++tries >= MaxTries) codeHash = null;
                    return null;
                }
                codeHash = null;   // one use
                token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
                name = Util.OneLine(name, 40);
                device = new RemoteDevice
                {
                    Id = Guid.NewGuid().ToString("N"), Name = name == "" ? "Phone" : name, TokenHash = Convert.ToHexString(Hash(token)),
                    PairedUtc = now(), LastSeenUtc = now()
                };
                if (devices.Count >= MaxDevices) devices.Remove(devices.OrderBy(d => d.LastSeenUtc).First());
                devices.Add(device);
                copy = devices.Select(Copy).ToList();
                device = Copy(device);
            }
            Changed?.Invoke(copy);
            Paired?.Invoke(device);
            return token;
        }

        // The device id a token belongs to, or null. Every device is compared, so timing says nothing about a match.
        public string Check(string token)
        {
            if (string.IsNullOrEmpty(token) || token.Length > 200) return null;
            var given = Hash(token);
            string id = null;
            List<RemoteDevice> copy;
            lock (gate)
            {
                RemoteDevice match = null;
                foreach (var d in devices)
                    if (CryptographicOperations.FixedTimeEquals(given, HashBytes(d.TokenHash))) match = d;
                if (match == null) return null;
                if (now() - match.LastSeenUtc > IdleLife) devices.Remove(match);   // unused for 90 days: pair again
                else
                {
                    id = match.Id;
                    if (now() - match.LastSeenUtc < TimeSpan.FromHours(1)) return id;   // saved at most hourly
                    match.LastSeenUtc = now();
                }
                copy = devices.Select(Copy).ToList();
            }
            Changed?.Invoke(copy);
            return id;
        }

        // Still paired? Open streams ask this, so removing a phone cuts it off at once.
        public bool IsPaired(string deviceId) { lock (gate) return devices.Any(d => d.Id == deviceId); }

        public bool Remove(string deviceId)
        {
            List<RemoteDevice> copy;
            lock (gate)
            {
                if (devices.RemoveAll(d => d.Id == deviceId) == 0) return false;
                copy = devices.Select(Copy).ToList();
            }
            Changed?.Invoke(copy);
            return true;
        }

        static byte[] Hash(string s) => SHA256.HashData(Encoding.UTF8.GetBytes(s));

        // A saved hash's bytes, or null when config.json holds something else.
        static byte[] HashBytes(string hex)
        {
            try { return hex?.Length == 64 ? Convert.FromHexString(hex) : null; }
            catch (FormatException) { return null; }
        }

        static RemoteDevice Copy(RemoteDevice d) =>
            new() { Id = d.Id, Name = d.Name, TokenHash = d.TokenHash, PairedUtc = d.PairedUtc, LastSeenUtc = d.LastSeenUtc };
    }
}
