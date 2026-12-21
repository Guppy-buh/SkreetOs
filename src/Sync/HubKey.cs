using System;
using System.IO;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SkreetOs
{
    // The key that proves which hub this is (docs/SYNC.md 7.1, D8). It stays the same across restarts, in a file only this Linux
    // user can read: an always-on service has no unlocked keyring. PCs keep its fingerprint and accept nothing else.
    internal sealed class HubKey : IDisposable
    {
        public X509Certificate2 Certificate { get; }
        public string Fingerprint { get; }

        HubKey(X509Certificate2 certificate) { Certificate = certificate; Fingerprint = FingerprintOf(certificate); }

        // SHA-256 of the public key itself (SubjectPublicKeyInfo), not of the certificate around it.
        public static string FingerprintOf(X509Certificate2 c) => Convert.ToHexString(SHA256.HashData(c.PublicKey.ExportSubjectPublicKeyInfo()));

        public static HubKey Load(string file)
        {
            const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(file) & others) != 0)
                throw new IOException($"Other users can open the hub's key ({file}), so SkreetOs doesn't use it. Only its owner may read it (mode 600).");
            try
            {
                // Through PKCS#12 even when it was just made: on Windows Kestrel can't use a key that wasn't.
                var c = X509CertificateLoader.LoadPkcs12FromFile(file, null);
                if (c.HasPrivateKey) return new HubKey(c);
                c.Dispose();
                throw new IOException($"The hub's key ({file}) is damaged.");
            }
            catch (CryptographicException ex) { throw new IOException($"The hub's key ({file}) is damaged.", ex); }
        }

        // Never replaces a key that's there.
        public static HubKey Create(string file)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file));
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=SkreetOs hub", key, HashAlgorithmName.SHA256);
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(50));
            var tmp = file + "." + SkreetStore.NewUid() + ".tmp";
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            try
            {
                using (var f = new FileStream(tmp, options)) { f.Write(made.Export(X509ContentType.Pkcs12)); f.Flush(flushToDisk: true); }
                File.Move(tmp, file, overwrite: false);
            }
            finally { File.Delete(tmp); }
            return Load(file);
        }

        public void Dispose() => Certificate.Dispose();
    }
}
