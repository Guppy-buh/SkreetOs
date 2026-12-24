#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace SkreetOs;

internal static class MainUpdates
{
    const string Origin = "https://github.com/Guppy-buh/SkreetOs.git";
    const string Main = "refs/heads/main";
    const string Credential = "SKREETOS_GITHUB_TOKEN";
    static string? credential;

    // The systemd credential name (LoadCredential= or LoadCredentialEncrypted=) a Linux hub service can use instead.
    internal const string CredentialFile = "skreetos-github-token";

    // Capture before launching any agents or builds. Only the network Git process needs this.
    public static void TakeCredential()
    {
        credential = ReadCredential(Environment.GetEnvironmentVariable,
            path => File.Exists(path) ? File.ReadAllText(path) : null);
        Environment.SetEnvironmentVariable(Credential, null);
        // Agents started later shouldn't be pointed at the credential files.
        Environment.SetEnvironmentVariable("CREDENTIALS_DIRECTORY", null);
    }

    // The environment variable wins; otherwise the systemd credential file, without the line break an editor adds.
    internal static string? ReadCredential(Func<string, string?> environment, Func<string, string?> readFile)
    {
        var value = environment(Credential);
        if (!string.IsNullOrEmpty(value)) return value;
        var directory = environment("CREDENTIALS_DIRECTORY");
        if (string.IsNullOrEmpty(directory) || !Path.IsPathFullyQualified(directory)) return null;
        try
        {
            value = readFile(Path.Combine(directory, CredentialFile))?.Trim();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
        return string.IsNullOrEmpty(value) || value.Any(char.IsWhiteSpace) ? null : value;
    }

    public static void ForRestart(ProcessStartInfo start)
    {
        if (!string.IsNullOrEmpty(credential)) start.Environment[Credential] = credential;
    }

    public static string? InstalledRevision => typeof(MainUpdates).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[^1];

    // This copy for a person: "1.0.0 (f64ecc3)", or just the version when it was built without Git.
    public static string InstalledVersion => VersionText(typeof(MainUpdates).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion);

    internal static string VersionText(string? informational)
    {
        var parts = (informational ?? "").Split('+');
        var revision = parts[^1];
        return parts.Length > 1 && revision.Length == 40 && revision.All(char.IsAsciiHexDigit) ? $"{parts[0]} ({revision[..7]})"
            : parts[0].Length > 0 ? parts[0] : "unknown";
    }

    public static string? Detect(string lsRemoteOutput, string? current)
    {
        var match = Regex.Match(lsRemoteOutput, @"\A([0-9a-fA-F]{40})\trefs/heads/main(?:\r?\n)?\z");
        if (!match.Success) return null;
        var sha = match.Groups[1].Value.ToLowerInvariant();
        return sha.All(c => c == '0') || sha.Equals(current, StringComparison.OrdinalIgnoreCase) ? null : sha;
    }

    // null: main is what's installed. A rejected main (one that failed here before) throws, saying why: it isn't "up to date".
    public static async Task<string?> FetchAsync(string directory, string? current, CancellationToken token, string? rejected = null,
        UpdateProblem rejectedFor = UpdateProblem.DidNotStart)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        if (Directory.Exists(directory)) throw new IOException("Update directory already exists.");
        // Keep authenticated Git commands outside any enclosing repository's configuration.
        Directory.CreateDirectory(directory);
        await Git(directory, false, "init", "--quiet");
        var listed = await Git(directory, true, "ls-remote", "--refs", Origin, Main);
        if (Detect(listed, null) == null) throw new UpdateException(UpdateProblem.GitHub, "Main wasn't listed.");
        var sha = Detect(listed, current);
        if (sha == null) return null;
        if (sha == rejected) throw new UpdateException(rejectedFor, "Main was rejected before.");
        await Git(directory, true, "fetch", "--no-tags", "--depth=1", Origin, Main);
        // If the branch moved between requests, defer until the next poll.
        if ((await Git(directory, false, "rev-parse", "FETCH_HEAD")).Trim() != sha)
            throw new UpdateException(UpdateProblem.Moved, "Main changed during fetch.");
        await Git(directory, false, "checkout", "--detach", "--quiet", sha);
        return sha;

        Task<string> Git(string cwd, bool network, params string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = cwd };
            foreach (var key in start.Environment.Keys.Where(k => k.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
                start.Environment.Remove(key);
            start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
            start.Environment["GIT_CONFIG_GLOBAL"] = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
            start.Environment["GIT_TERMINAL_PROMPT"] = "0";
            start.Environment["GIT_CEILING_DIRECTORIES"] = Path.GetDirectoryName(cwd);
            start.ArgumentList.Add("-c");
            start.ArgumentList.Add("credential.helper=");
            if (network && !string.IsNullOrEmpty(credential))
            {
                start.Environment["GIT_UPDATE_AUTH"] = "Authorization: Basic " +
                    Convert.ToBase64String(Encoding.UTF8.GetBytes("x-access-token:" + credential));
                start.ArgumentList.Add("--config-env=http.extraHeader=GIT_UPDATE_AUTH");
            }
            foreach (var arg in args) start.ArgumentList.Add(arg);
            return RunAsync(start, timeout.Token);
        }
    }

    public static async Task<string> RunAsync(ProcessStartInfo start, CancellationToken token)
    {
        start.UseShellExecute = false;
        start.CreateNoWindow = true;
        start.RedirectStandardOutput = start.RedirectStandardError = true;
        start.Environment.Remove(Credential);
        token.ThrowIfCancellationRequested();
        using var child = Process.Start(start) ?? throw new IOException("Could not launch update tool.");
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            await child.WaitForExitAsync(token);
            await Task.WhenAll(output, errors).WaitAsync(token);
        }
        catch
        {
            try { child.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        if (child.ExitCode != 0) throw new UpdateException(UpdateProblem.None, "Update tool failed.");
        return await output;
    }
}
