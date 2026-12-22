using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
#if !SKREETOS_WEB
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
#endif

namespace SkreetOs
{
    // Something in a message that looks like a key or password. Masked is safe to show: never the secret itself, at most
    // the first four characters of a long one. Index and Length say where it is in the text that was checked.
    public sealed record SecretHit(string Why, string Masked, int Index, int Length)
    {
        public string Message => "This looks like it contains a key or password: " + Why + " (" + Masked + ").";
    }

    // Find is for what you send: chat messages and task prompts, which are full of code, hashes and talk about passwords.
    // Facts use Check (ContextStore.cs), which would rather refuse too much. Here the known key formats are the same, but
    // a value next to "password" or "token" has to look like a real one, and a bare hash or a placeholder is fine.
    public static partial class SecretFilter
    {
        const RegexOptions Loose = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;

        const string KeyName = @"(?:password|passwd|pwd|passphrase|passcode|secret|token|api[_\- ]?key|access[_\- ]?key|secret[_\- ]?key|private[_\- ]?key|auth[_\- ]?key|account[_\- ]?key)";
        // password=…, clientSecret=…, "apiKey": "…", DB_PASSWORD: …, --token=…
        static readonly Regex Assigned = new(
            @"(?<![\w\-.])(?<k>[\w\-.]{0,60}?" + KeyName + @")[""'`*]{0,3}\s{0,4}(?::=|[:=])\s{0,4}" +
            @"(?:(?<q>[""'`])(?<v>[^""'`\r\n]{1,400})\k<q>|(?<v>[^\s""'`,;]{1,400}))", Loose);
        // "the password is hunter2", "password hunter2"
        static readonly Regex Said = new(@"\b(?<k>" + KeyName + @")\s{1,4}(?:(?:is|was)\s{1,4})?[""'`*(]{0,3}(?<v>[^\s,;""'`]{6,400})", Loose);
        static readonly Regex AddressLogin = new(@"\b[a-z][a-z0-9+.\-]{1,30}://[^/\s:@""'`]{0,200}:(?<v>[^/\s@""'`]{1,200})@", Loose);

        static readonly Regex Placeholder = new(
            @"x{4,}|\*{3,}|•|\.{3}|…|[<>]|\$\{|\{\{|your|example|placeholder|change_?me|redacted|dummy|sample|replace|insert|1234567890|0123456789|abcdef", Loose);
        // Values every tutorial and local database uses.
        static readonly HashSet<string> Stock = new(StringComparer.OrdinalIgnoreCase)
            { "password", "passwd", "pass", "pwd", "secret", "token", "user", "username", "admin", "root", "guest", "postgres", "mysql", "test", "dev", "local", "foo", "bar" };
        // Names of algorithms, encodings and versions: "token sha256", "password PBKDF2-SHA256", "api key v2.1.0".
        static readonly Regex Technical = new(
            @"^(?:(?:sha|md|aes|rsa|hs|rs|es|ps|ecdsa|ed|hmac|pbkdf|argon|bcrypt|scrypt|base|utf|oauth|x|http|tls|ssl|ipv|int|uint|float|nvarchar|varchar|char|v)[\-_]?\d+\w{0,3}|gcm|cbc|hmac|rsa|hash|hashed|based|encoded|encrypted|signed|[\d.]+|[\-_/.()])+$", Loose | RegexOptions.NonBacktracking);   // its parts overlap: backtracking would take minutes on a long run of digits
        // "token2", "hookToken", "DB_PASSWORD": a name for a secret, not one. "gray-500", "step-2": a numbered name.
        static readonly Regex Named = new(@"^[A-Za-z_]*(?:pass|password|token|secret|key|pwd)[A-Za-z_]*\d{0,2}$", Loose);
        static readonly Regex Numbered = new(@"^[a-z]+(?:[.\-_][a-z]+)*[.\-_]\d{1,4}$", Loose);
        static readonly Regex VariableName = new(@"^[A-Z_]+$");
        static readonly Regex FileName = new(@"^[\w.\-+@]+\.[a-z][a-z0-9]{0,9}(?:[:#]L?\d+(?:[:\-]L?\d+)*)?$", Loose);
        static readonly Regex Ticket = new(@"^#?[A-Z]{1,10}-\d{1,7}$", Loose);
        static readonly Regex Measure = new(@"^[~<>]?\d[\d.,:_]*[\-–]?[a-z%]{0,12}$|^\d{4}-\d\d(?:-\d\d)?(?:T[\d:.]+Z?)?$", Loose);   // 4096, 30-day, 100k, 2026-12-19
        static readonly Regex Email = new(@"^[\w.+\-]+@[\w\-]+(?:\.[\w\-]+)+$", Loose);

        static readonly Regex KeyBody = new(@"\A[\s\S]{0,300}?[A-Za-z0-9+/]{40,}");
        static readonly Regex KeyNearby = new(@"\b(?:key|token|secret|password|credentials?)\b[^\r\n]{0,30}$", Loose);
        static readonly Regex HashNearby = new(@"\b(?:hash|sha\d*|md5|commit|checksum|digest|fingerprint|etag|revision|rev|public[_\- ]key)\b[^\r\n]{0,40}$", Loose);
        static readonly Regex NotAKeyBefore = new(@"(?:base64,|ssh-(?:rsa|ed25519)\s|ecdsa-\S{1,40}\s|https?://\S{0,2000})$", Loose);

        public const string Advice = "Agents and their providers keep what you send. It's safer to put the key in an environment variable or the tool's own sign-in, and tell the agent its name.";

        // The first thing in the text that looks like a key or password, or null.
        public static SecretHit Find(string text) => Hits(text).FirstOrDefault();

        static IEnumerable<SecretHit> Hits(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) yield break;
            foreach (var (pattern, why) in Formats)
                foreach (Match m in pattern.Matches(text))
                {
                    bool block = m.Value.StartsWith("-----");
                    // The header alone is code or prose about keys: a real one is followed by its body.
                    if (block ? !KeyBody.IsMatch(text.Substring(m.Index + m.Length, Math.Min(2000, text.Length - m.Index - m.Length)))
                              : !m.Value.Any(char.IsDigit) || Placeholder.IsMatch(m.Value)) continue;
                    yield return new SecretHit(why, block ? "-----BEGIN … KEY-----" : Mask(m.Value), m.Index, m.Length);
                }
            foreach (Match m in AddressLogin.Matches(text))
                if (m.Groups["v"] is var v && !Stock.Contains(v.Value) && !Placeholder.IsMatch(v.Value) && !"$%{[(".Contains(v.Value[0]) && !VariableName.IsMatch(v.Value))
                    yield return Hit("it's a web or database address with a password in it", v);
            foreach (Match m in Assigned.Matches(text))
                if (LooksReal(m.Groups["v"].Value, m.Groups["q"].Success, m.Groups["k"].Value)) yield return Hit("a password or key is written in it", m.Groups["v"]);
            foreach (Match m in Said.Matches(text))
                if (LooksReal(m.Groups["v"].Value, false, m.Groups["k"].Value)) yield return Hit("a password or key is written in it", m.Groups["v"]);
            foreach (Match m in LongRun.Matches(text))
            {
                var s = m.Value.Trim('-', '_', '/', '=');
                if (s.Length < 32 || Placeholder.IsMatch(s) || s.StartsWith("sha", StringComparison.OrdinalIgnoreCase)) continue;
                bool hex = Hex.IsMatch(s);
                if (!hex && !Mixed(s)) continue;
                var line = text.Substring(Math.Max(0, m.Index - 2100), Math.Min(m.Index, 2100));
                if (NotAKeyBefore.IsMatch(line) || HashNearby.IsMatch(line)) continue;
                bool named = KeyNearby.IsMatch(line);
                if (named || !hex && Scattered(s))
                    yield return new SecretHit("it has a long random-looking string", Mask(s), m.Index, m.Length);
            }
            yield break;
        }

        static SecretHit Hit(string why, Group v) => new(why, Mask(v.Value), v.Index, v.Length);

        // Never the length, and nothing at all of a short one: four characters of a password are half of it.
        static string Mask(string s) => (s.Length >= 20 ? s.Substring(0, 4) : "") + "••••••••";

        static bool LooksReal(string raw, bool quoted, string key)
        {
            var v = raw.Trim('*', '(', ')', '.', ',', ':', '!', '?', '[', ']', '_');
            if (v.Length < 6 || v.Any(char.IsWhiteSpace) || Stock.Contains(v) || Placeholder.IsMatch(v)) return false;
            if ("$%@/\\~{#&|=-+".Contains(v[0]) || v.Contains("://") || v.Contains(":\\")) return false;   // a variable, a path, an operator
            bool password = key.Contains("pass", StringComparison.OrdinalIgnoreCase) || key.Contains("pwd", StringComparison.OrdinalIgnoreCase);
            if (v.All(char.IsDigit)) return password;
            if (Technical.IsMatch(v) || Ticket.IsMatch(v) || Email.IsMatch(v) || FileName.IsMatch(v.Substring(v.LastIndexOf('/') + 1)) || Named.IsMatch(v)) return false;
            if (Measure.IsMatch(v)) return false;
            if (!password && (Numbered.IsMatch(v) || v.Contains('/') && !Mixed(v))) return false;   // src/Auth2 is a path
            if (!quoted && v.IndexOfAny("()[]{}<>|\\".ToCharArray()) >= 0) return false;   // a call, an index, a type
            return v.Any(char.IsLetter) && (v.Any(char.IsDigit) || password && v.Any("!@#$%^&*".Contains));
        }

        static bool Mixed(string s) => s.Any(char.IsDigit) && s.Any(char.IsUpper) && s.Any(char.IsLower) && Entropy(s) >= 4.0;

        // Random text changes between digits, capitals and small letters all the time. Long names and paths rarely do.
        static bool Scattered(string s)
        {
            int digits = 0, capitals = 0;
            for (int i = 1; i < s.Length; i++)
            {
                if (char.IsLetter(s[i - 1]) && char.IsDigit(s[i]) || char.IsDigit(s[i - 1]) && char.IsLetter(s[i])) digits++;
                if (char.IsUpper(s[i - 1]) && char.IsLower(s[i]) || char.IsLower(s[i - 1]) && char.IsUpper(s[i])) capitals++;
            }
            return digits >= 4 && capitals >= 4;
        }
    }

#if !SKREETOS_WEB
    // Asks before a message or task prompt that looks like it holds a key is sent. Edit is the default, for Enter and Esc too.
    static class SecretWarning
    {
        public const string Advice = SecretFilter.Advice;

        // True when it may be sent: nothing looks like a key, or you chose Send anyway. Otherwise the box gets the
        // keyboard with the suspicious part selected.
        public static bool MaySend(TextBox box)
        {
            if (SecretFilter.Find(box.Text) is not SecretHit hit) return true;
            if (Ask(Window.GetWindow(box), hit)) return true;
            box.Focus();
            box.Select(hit.Index, hit.Length);
            return false;
        }

        // extra: what else there is to know before you send it.
        internal static bool Ask(Window owner, SecretHit hit, string extra = null)
        {
            var dialog = Build(hit, key => (Brush)Application.Current.FindResource(key), extra);
            dialog.Owner = owner;
            return dialog.ShowDialog() == true;
        }

        internal static Window Build(SecretHit hit, Func<string, Brush> Res, string extra = null)
        {
            var dialog = new Window
            {
                Title = "Send this?", Width = 460, SizeToContent = SizeToContent.Height, ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false,
                WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Res("Card"), Foreground = Res("Text")
            };
            var panel = new StackPanel { Margin = new Thickness(18) };
            panel.Children.Add(new TextBlock { Text = hit.Message, TextWrapping = TextWrapping.Wrap, FontWeight = FontWeights.SemiBold });
            panel.Children.Add(new TextBlock { Text = Advice, TextWrapping = TextWrapping.Wrap, Foreground = Res("Muted"), Margin = new Thickness(0, 8, 0, 0) });
            if (extra != null) panel.Children.Add(new TextBlock { Text = extra, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) });
            var actions = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            var send = new Button { Content = "Send anyway", Padding = new Thickness(14, 6, 14, 6) };
            send.Click += (_, _) => dialog.DialogResult = true;
            var edit = new Button { Content = "Edit", IsDefault = true, IsCancel = true, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(14, 6, 14, 6) };
            actions.Children.Add(send);
            actions.Children.Add(edit);
            panel.Children.Add(actions);
            dialog.Content = panel;
            AutomationProperties.SetHelpText(dialog, hit.Message + (extra == null ? "" : " " + extra));
            dialog.Loaded += (_, _) => edit.Focus();
            return dialog;
        }
    }

#endif

    // What every agent SkreetOs starts is told about secrets, whether or not there are facts to send.
    static class AgentRules
    {
        public const string Secrets =
            "Secrets: never ask for passwords, API keys, tokens or other secrets in chat, and never write one into a file, a command, a commit or your replies. " +
            "If a secret is needed, say which one and where the person should set it up themselves (an environment variable, a credential store or the tool's own sign-in), " +
            "then refer to it by name. If one shows up in the chat or in a file, don't repeat it: say it should be replaced.";

        // The instructions for one launch: this rule, then the facts block (which already starts with the same heading).
        public static string With(string facts)
        {
            facts = facts?.Trim() ?? "";
            if (facts.StartsWith(ContextSelection.HeaderText, StringComparison.Ordinal)) facts = facts.Substring(ContextSelection.HeaderText.Length).Trim();
            return ContextSelection.HeaderText + "\n\n" + Secrets + (facts == "" ? "" : "\n\n" + facts);
        }
    }
}
