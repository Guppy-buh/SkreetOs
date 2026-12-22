using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs
{
    // Photos, videos and files a phone adds to a chat message. Each is streamed to %LOCALAPPDATA%\SkreetOs\phone\<agent>\
    // and gets a random ID; the message that follows names IDs, never paths. An ID works only for the phone and the agent it
    // was uploaded for, and once. Every agent has its own folder, because the CLI is given the whole folder to read. An agent
    // that hasn't started yet goes by an ID the phone made up (IsDraft), and gets that folder when it does.
    // Files that were never sent go after a day, sent ones (and unsent ones from before a restart) after 30 days.
    public sealed class RemoteUploads
    {
        public const long MaxFile = 2L * 1024 * 1024 * 1024;   // app.js has the same limit
        public const int MaxPerMessage = 20;
        const long SpareDisk = 1024L * 1024 * 1024;            // always left free on the drive
        static readonly TimeSpan UnsentLife = TimeSpan.FromDays(1), SentLife = TimeSpan.FromDays(30);

        public sealed record Upload(string Id, string Device, string Agent, string Path, DateTime AtUtc, long Size = 0, string Sha256 = null);

        readonly string root;
        readonly Dictionary<string, Upload> unsent = new();

        public RemoteUploads(string root = null) =>
            this.root = root ?? Path.Combine(Platform.LocalDir, "phone");

        public static bool IsDraft(string agent) => agent?.Length == 36 && agent.StartsWith("new-", StringComparison.Ordinal) && agent.Skip(4).All(char.IsAsciiHexDigitLower);

        public bool HasRoom(long size)
        {
            try { return new DriveInfo(MeasureAt(root, OperatingSystem.IsWindows())).AvailableFreeSpace - size > SpareDisk; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return true; }   // can't tell: let the write decide
        }

        // Where to ask for the free space. Windows: the drive. On Linux every path starts at "/", which needn't be the disk the
        // files go to: SteamOS keeps "/" small and nearly full, and your files on /home. So ask at the folder itself, or
        // the nearest one above it that exists yet.
        internal static string MeasureAt(string folder, bool windows)
        {
            folder = Path.GetFullPath(folder);
            if (windows) return Path.GetPathRoot(folder);
            while (!Directory.Exists(folder) && Path.GetDirectoryName(folder) is string above) folder = above;
            return folder;
        }

        // Saves the body under a safe version of the phone's name. Null when fewer or more bytes arrived than announced.
        // TimeoutException when nothing arrives for `quiet`.
        public async Task<Upload> Save(string device, string agent, string name, Stream body, long size, TimeSpan quiet, CancellationToken stop)
        {
            CleanUp();
            var id = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
            var dir = Path.Combine(root, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(agent))).Substring(0, 16).ToLowerInvariant());
            Directory.CreateDirectory(dir);
            var part = Path.Combine(dir, id + ".part");   // the real name only once all of it is here
            try
            {
                long got = 0;
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var file = new FileStream(part, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous))
                {
                    var buffer = new byte[128 * 1024];
                    using var silence = CancellationTokenSource.CreateLinkedTokenSource(stop);
                    while (true)
                    {
                        int n;
                        silence.CancelAfter(quiet);
                        try { n = await body.ReadAsync(buffer, silence.Token); }
                        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { throw new TimeoutException(); }
                        silence.CancelAfter(Timeout.Infinite);   // the disk may take its time
                        if (n == 0 || (got += n) > size) break;   // more than was announced: not read to its end
                        hash.AppendData(buffer, 0, n);
                        await file.WriteAsync(buffer.AsMemory(0, n), stop);
                    }
                }
                if (got != size) return null;
                var upload = new Upload(id, device, agent, MoveToFreeName(part, dir, SafeName(name)), DateTime.UtcNow, size, Convert.ToHexString(hash.GetHashAndReset()));
                lock (unsent) unsent[id] = upload;
                return upload;
            }
            finally { Delete(part); }
        }

        // The files a message names, or null when one isn't there (any more). They're the message's from now on: Return gives
        // them back if it couldn't be sent.
        public IReadOnlyList<Upload> Take(string device, string agent, IReadOnlyList<string> ids)
        {
            lock (unsent)
            {
                var found = ids.Distinct().Select(id => unsent.TryGetValue(id, out var u) && u.Device == device && u.Agent == agent && File.Exists(u.Path) ? u : null).ToList();
                if (found.Contains(null)) return null;
                foreach (var u in found) unsent.Remove(u.Id);
                return found;
            }
        }

        public void Return(IEnumerable<Upload> files) { lock (unsent) foreach (var u in files) unsent[u.Id] = u; }

        // Taken off the message before it was sent.
        public void Discard(string device, string agent, string id)
        {
            if (id != null && Take(device, agent, new[] { id }) is { } files) foreach (var u in files) Delete(u.Path);
        }

        // Whoever uploaded these may not send them any more.
        internal void Forget(string device)
        {
            List<Upload> gone;
            lock (unsent)
            {
                gone = unsent.Values.Where(u => u.Device == device).ToList();
                foreach (var u in gone) unsent.Remove(u.Id);
            }
            foreach (var u in gone) Delete(u.Path);
        }

        // A file name that is safe on Windows and on one line of a prompt; the extension stays.
        public static string SafeName(string name)
        {
            name = (name ?? "").Split('/', '\\').Last();
            const string bad = "\"<>|:*?\\/";   // Windows' list, on Linux too (control characters go below)
            var clean = new StringBuilder();
            foreach (var r in name.EnumerateRunes())
                if (Rune.GetUnicodeCategory(r) is not (UnicodeCategory.Control or UnicodeCategory.Format or UnicodeCategory.LineSeparator
                                                       or UnicodeCategory.ParagraphSeparator or UnicodeCategory.PrivateUse) && r != Rune.ReplacementChar)
                    clean.Append(r.IsBmp && bad.Contains((char)r.Value) ? "_" : r.ToString());
            name = clean.ToString().Trim().TrimEnd('.', ' ');
            var ext = Path.GetExtension(name);
            if (ext.Length > 16) ext = "";
            var stem = name.Substring(0, name.Length - ext.Length).Trim('.', ' ');
            if (stem.Length > 80) stem = stem.Substring(0, char.IsHighSurrogate(stem[79]) ? 79 : 80).TrimEnd('.', ' ');
            if (stem == "") stem = "file";
            var device = stem.Split('.')[0].TrimEnd().ToUpperInvariant();   // CON, COM1…: Windows keeps those names
            if (device is "CON" or "PRN" or "AUX" or "NUL" || device.Length == 4 && (device.StartsWith("COM") || device.StartsWith("LPT"))) stem = "_" + stem;
            return stem + ext;
        }

        // iPhones call every new photo image.jpg: the second one becomes "image (2).jpg".
        static string MoveToFreeName(string part, string dir, string name)
        {
            for (int n = 1; ; n++)
            {
                var path = Path.Combine(dir, n == 1 ? name : $"{Path.GetFileNameWithoutExtension(name)} ({n}){Path.GetExtension(name)}");
                if (File.Exists(path)) continue;
                try { File.Move(part, path); return path; }
                catch (IOException) when (File.Exists(path)) { }   // another upload took it just now
            }
        }

        // For a folder whose files are written down elsewhere: whatever isn't on that list goes. Only while nothing is being uploaded.
        internal void KeepOnly(IEnumerable<string> paths)
        {
            var keep = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
            try { foreach (var f in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories)) if (!keep.Contains(f.FullName)) Delete(f.FullName); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        internal void CleanUp()
        {
            var now = DateTime.UtcNow;
            lock (unsent)
                foreach (var u in unsent.Values.Where(u => now - u.AtUtc > UnsentLife).ToList()) { unsent.Remove(u.Id); Delete(u.Path); }
            try
            {
                foreach (var dir in new DirectoryInfo(root).EnumerateDirectories())
                    foreach (var f in dir.EnumerateFiles())
                        if (now - f.LastWriteTimeUtc > SentLife) Delete(f.FullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // nothing uploaded yet, or in use: next time
        }

        internal static void Delete(string path)
        {
            try { File.Delete(path); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }   // in use: CleanUp gets it later
        }
    }
}
