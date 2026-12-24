using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace SkreetOs
{
    public enum SignIn { Unknown, NotInstalled, SignedOut, SignedIn }

    // Detail: SkreetOs's own words, never text from the CLI.
    public sealed record ProviderState(SignIn State, string Detail)
    {
        public string Label => State switch
        {
            SignIn.SignedIn => "Signed in",
            SignIn.SignedOut => "Not signed in",
            SignIn.NotInstalled => "Not installed",
            _ => "Unknown"
        };
    }

    // Whether each agent CLI is signed in, asked through the CLI's own status command:
    //   Claude:  claude auth status --json   {"loggedIn": true, …}
    //   Codex:   codex login status          "Logged in using …" / "Not logged in"
    //   Gemini:  has no such command, so it's Unknown.
    //   OpenCode: opencode auth list         a JSON list of the providers connected in it, by sign-in or by variable
    // These commands can also print an email address, organisation or masked key. Only the yes/no is read: their output is
    // never kept, logged or shown, and SkreetOs never opens the CLIs' credential files.
    public static class ProviderStatus
    {
        internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

        static readonly ProviderState NoAnswer = new(SignIn.Unknown, "Its status command didn't give a clear answer.");

        // Never throws, and never runs on the caller's thread.
        public static Task<ProviderState> Check(string id) => Task.Run(async () =>
        {
            try
            {
                if (ChatRunner.Availability(id) is string missing) return new ProviderState(SignIn.NotInstalled, missing);
                var psi = Command(id);
                if (psi == null) return new ProviderState(SignIn.Unknown, "This CLI has no command that reports sign-in. To sign in or check, run it once in a terminal.");
                return await Ask(id, psi, Timeout);
            }
            catch { return NoAnswer; }
        });

        // The CLI's status command, or null when it has none.
        internal static ProcessStartInfo Command(string id)
        {
            ProcessStartInfo psi;
            switch (id)
            {
                case "claude":
                    psi = HelperModels.Start(ChatRunner.ClaudeExe());
                    foreach (var a in new[] { "auth", "status", "--json" }) psi.ArgumentList.Add(a);
                    return psi;
                case "codex":
                    psi = HelperModels.Start(EccTools.FindNode());
                    foreach (var a in new[] { ChatRunner.CodexScript(), "login", "status" }) psi.ArgumentList.Add(a);
                    return psi;
                case "opencode":
                    return OpenCodeProvider.Command("auth", "list", "--format", "json");
                default:
                    return null;
            }
        }

        internal static async Task<ProviderState> Ask(string id, ProcessStartInfo psi, TimeSpan timeout)
        {
            CliLauncher.Prepare(psi);
            using var p = new Process { StartInfo = psi };
            p.Start();
            try
            {
                var output = p.StandardOutput.ReadToEndAsync();
                var errors = p.StandardError.ReadToEndAsync();
                try { p.StandardInput.Close(); } catch (IOException) { }   // nothing to type: a prompt would end instead of waiting
                // The time limit covers the output too: a child process can hold it open after the CLI exits.
                var all = Task.WhenAll(output, errors, p.WaitForExitAsync());
                await all.WaitAsync(timeout);
                var state = Read(id, p.ExitCode, output.Result, errors.Result);
                return state == SignIn.Unknown ? NoAnswer : new ProviderState(state, id == "opencode" && state == SignIn.SignedOut
                    ? "No provider is connected in it. Only its own free models and ones from its settings file can answer." : null);
            }
            catch (TimeoutException)
            {
                try { p.Kill(true); } catch { }
                return new ProviderState(SignIn.Unknown, $"It didn't answer within {timeout.TotalSeconds:0} seconds.");
            }
        }

        static readonly Regex LoggedOut = new(@"^\s*not logged in\b", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);
        static readonly Regex LoggedIn = new(@"^\s*logged in\b", RegexOptions.IgnoreCase | RegexOptions.Multiline | RegexOptions.Compiled);

        // What a status command's output says. Anything unexpected (an old CLI without the command, a crash) is Unknown.
        internal static SignIn Read(string id, int exitCode, string output, string errors)
        {
            if (id == "claude")
            {
                try
                {
                    using var doc = JsonDocument.Parse(output ?? "");
                    if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("loggedIn", out var v)) return SignIn.Unknown;
                    return v.ValueKind == JsonValueKind.True ? SignIn.SignedIn : v.ValueKind == JsonValueKind.False ? SignIn.SignedOut : SignIn.Unknown;
                }
                catch (JsonException) { return SignIn.Unknown; }
            }
            if (id == "codex")
            {
                var text = output + "\n" + errors;   // Codex has used both
                if (LoggedOut.IsMatch(text)) return SignIn.SignedOut;
                return exitCode == 0 && LoggedIn.IsMatch(text) ? SignIn.SignedIn : SignIn.Unknown;
            }
            if (id == "opencode" && exitCode == 0)
            {
                try
                {
                    using var doc = JsonDocument.Parse(output ?? "");
                    if (doc.RootElement.ValueKind != JsonValueKind.Array) return SignIn.Unknown;
                    if (doc.RootElement.GetArrayLength() == 0) return SignIn.SignedOut;
                    foreach (var one in doc.RootElement.EnumerateArray())
                        if (Util.Has(one, "connections", out var c) && c.ValueKind == JsonValueKind.Array && c.GetArrayLength() > 0) return SignIn.SignedIn;
                }
                catch (JsonException) { }
            }
            return SignIn.Unknown;
        }
    }
}
