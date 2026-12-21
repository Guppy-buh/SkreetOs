using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace SkreetOs;

// MaskAll is for copies that leave this computer (docs/SYNC.md 4.5). Find warns before you send something, so a false alarm
// costs you a click and its rules are careful. Here a false alarm costs a word in a copy and a miss costs a key, so anything
// written as the value of a password or key goes, whatever it looks like. It only misses what nothing around it gives away.
public static partial class SecretFilter
{
    const string Dots = "••••••••";
    internal const string KeyHidden = "[private key hidden]";

    // A pattern that would take too long throws, and then SyncText withholds the text.
    static Regex Strict(string pattern, RegexOptions more = RegexOptions.IgnoreCase) =>
        new(pattern, more | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(10));

    static readonly Regex[] MoreFormats =
    {
        Strict(@"skreetos-pair:[^\s""'`<>]+"),   // SkreetOs's own pairing link, which holds a one-time code
        Strict(@"(?<![A-Za-z0-9])SG\.[\w\-]{16,}\.[\w\-]{16,}", RegexOptions.None),            // SendGrid
        Strict(@"(?<![A-Za-z0-9])shp(?:at|ca|pa|ss)_[A-Fa-f0-9]{20,}", RegexOptions.None),   // Shopify
    };

    // One value: in quotes, or up to a space. It goes on over , ; and & unless another name=value follows (Server=db;Pwd=x;Encrypt=true).
    const string Quoted = @"(?<q>[""'`])(?<v>(?:\\.|(?!\k<q>)[^\r\n\\]){1,4000})\k<q>";
    const string Bare = @"[""'`]?(?<v>(?:(?![;,&][\w .\-""']{1,40}[:=])(?:[^\s""'`<>]|(?<=\w)'(?=\w))){1,4000})";
    const string Value = "(?:" + Quoted + "|" + Bare + ")";

    // password=…, "apiKey": "…", PASS = …
    static readonly Regex Set = Strict(
        @"(?<![\w\-.])(?<k>[\w\-.]{0,60}?(?:" + KeyName + @"|(?<![a-z])pass|credentials?))[""'`*]{0,3}(?:[ \t]{1,4}(?:is|was))?[ \t]{0,200}(?::=|=>|->|[:=])[ \t]{0,200}" + Value);
    // SENTRY_AUTH=…, SECRET_KEY_BASE=…: names of environment variables
    static readonly Regex SetVariable = Strict(
        @"(?<![\w\-.])(?<k>(?:[A-Z0-9]{1,40}_){0,10}(?:PASSWORD|PASSWD|PASS|PWD|SECRET|TOKEN|AUTH|CREDENTIALS?|KEY|PAT|DSN|COOKIE)(?:_(?!FILE|PATH|URL|DIR|NAME|TYPE|HASH|LENGTH|LIMIT|COUNT|TTL|MIN|MAX|ID\b)[A-Z0-9]{1,40}){0,5})[""']?=" + Value, RegexOptions.None);
    // <password>…</password>, setx NAME …, ConvertTo-SecureString "…"
    static readonly Regex SetTag = Strict(@"<(?<k>[\w:.\-]{0,60}?" + KeyName + @")(?:\s[^<>]{0,200})?>(?<v>[^<>\r\n]{1,4000})</");
    static readonly Regex SetCommand = Strict(@"\b(?:setx[ \t]+(?<k>\w{0,60}?(?:" + KeyName + @"|pass|auth|credentials?)\w{0,60})|ConvertTo-SecureString(?:[ \t]+-String)?)[ \t]+(?!-)" + Value);
    // password: | with the value on the lines below (YAML)
    static readonly Regex SetBelow = Strict(
        @"(?<![\w\-.])[\w\-.]{0,60}?" + KeyName + @"[""']?[ \t]*:[ \t]*[|>][+\-\d]{0,2}[ \t]*\r?\n(?<v>[ \t]+\S[^\r\n]*(?:\r?\n[ \t]+\S[^\r\n]*)*)");
    static readonly Regex SaidPassword = Strict(@"\b(?:password|passwd|pwd|passphrase|passcode)\s{1,4}(?:is|was)\s{1,4}[""'`*(]{0,3}(?<v>[^\s""'`]{3,400})");
    // --password …, curl -u name:…, mysql -p…
    static readonly Regex Option = Strict(@"(?<![\w\-])--?(?:[\w\-]{0,40}-)?(?:password|passwd|passphrase|pass|token|secret|api-?key)[ \t]+(?!-)" + Value);
    static readonly Regex Login = Strict(@"(?<![\w\-])(?:-u|--user|--proxy-user)[ \t=]{0,4}(?:(?<q>[""'])[^\s:""']{1,200}:(?<v>(?:(?!\k<q>)[^\r\n]){1,400})\k<q>|[^\s:""']{1,200}:(?<v>[^\s""']{1,400}))");
    static readonly Regex DatabaseTool = Strict(@"\b(?:mysql\w*|mariadb[\w\-]*|sshpass)\b[^\r\n|;&]{0,200}?[ \t]-p[""']?(?<v>[^\s""'\-][^\s""']{0,400})", RegexOptions.None);

    // Headers. After a known scheme everything on the line is the sign-in.
    static readonly Regex Header = Strict(@"\b(?:proxy-)?authorization[""'`]{0,2}[ \t]{0,20}[:=][ \t]{0,20}[""'`]?(?:(?:basic|bearer|token|apikey|negotiate|ntlm)[ \t]{1,20}(?<v>[^\s""'`,;]{1,8000})|(?:digest|aws4-hmac-sha256)[ \t]{1,20}(?<v>[^\r\n]{1,8000}))");
    static readonly Regex BareHeader = Strict(@"\b(?:proxy-)?authorization[""'`]{0,2}[ \t]{0,20}[:=][ \t]{0,20}[""'`]?(?<v>[^\s""'`,;]{8,8000})");
    static readonly Regex Cookie = Strict(@"\b(?:set-)?cookie[""'`]{0,2}[ \t]{0,20}:[ \t]{0,20}[""'`]?(?<v>[\w.\-]{1,200}=[^\r\n""'`]{1,8000})");
    static readonly Regex Basic = Strict(@"\bbasic[ \t]{1,4}(?<v>[A-Za-z0-9+/]{8,4000}={0,2})(?![\w+/=])");

    // Addresses: name:password@, whatever is in the password, or a token as the name. :8080/ is a port, not a password.
    static readonly Regex AddressPassword = Strict(@"\b[a-z][a-z0-9+.\-]{1,30}://[^/\s:@""'`<>]{0,200}:(?!\d{1,5}(?:[/?#]|$))(?<v>[^\s""'`<>]{1,2000})@");
    static readonly Regex AddressUser = Strict(@"\bhttps?://(?<v>[^/\s:@""'`<>]{1,2000})@");
    static readonly Regex AddressSignature = Strict(@"[?&](?:sig|signature|jwt|auth|session(?:_?id)?|x-(?:amz|goog)-(?:signature|credential|security-token))=(?<v>[^&\s""'`<>#]{6,8000})");

    static readonly Regex KeyBegin = Strict(@"-----BEGIN [A-Z0-9 ]{0,40}PRIVATE KEY(?: BLOCK)?-----");
    static readonly Regex KeyEnd = Strict(@"-----END [A-Z0-9 ]{0,40}PRIVATE KEY(?: BLOCK)?-----");
    // What follows a real header: maybe "Name: value" lines, then a line of nothing but key.
    static readonly Regex KeyStarts = Strict(@"\A[ \t]*(?:\r?\n[ \t]*(?:[\w\-]{1,40}:[^\r\n]{0,200})?){1,8}[A-Za-z0-9+/=]{8,}[ \t]*(?:\r?\n|\z)");

    // Not a value, so nothing to hide: a variable, a placeholder, something masked before.
    static readonly Regex Reference = Strict(@"\A(?:\$\{\{?[^{}]*\}?\}?|\$(?:env:)?[A-Za-z_]\w*|\$\([^)]*\)|%[A-Za-z_]\w*%|\{\{?[\w .\-]*\}?\}|<[^<>]*>?|[*•xX.…\-]{3,}|.{0,4}•{3,}…?)\z", RegexOptions.None);
    static readonly HashSet<string> NoValue = new(Ordinary, StringComparer.OrdinalIgnoreCase)
        { "true", "false", "undefined", "nil", "string", "str", "int", "bool", "boolean", "number", "object", "text", "varchar", "char", "bytes", "await", "new", "function", "async", "const", "var", "let", "password", "token", "secret" };
    // Code, when it's written like code: a call, a member, an index, a lambda. Never for NAME=value.
    static readonly Regex Code = Strict(@"\A(?:[A-Za-z_]\w*(?:\??\.[A-Za-z_]\w*)+[;,)\]]*|[\w.]+(?:<[^>]*)?[(\[].*(?<=[(\[)\];,.])|[\w.]+[(\[]|[A-Za-z_]\w*;|=.*|\(.*|\[.*|\{.*)\z", RegexOptions.None);
    static readonly Regex VariableKey = new(@"\A[A-Z][A-Z0-9_]*\z", RegexOptions.CultureInvariant);

    static IEnumerable<SecretHit> StrictHits(string text)
    {
        foreach (var hit in Hits(text)) if (!hit.Masked.StartsWith("-----", StringComparison.Ordinal)) yield return hit;   // KeyBlocks does those
        foreach (var pattern in MoreFormats)
            foreach (Match m in pattern.Matches(text)) yield return new SecretHit("", Mask(m.Value), m.Index, m.Length);

        foreach (Match m in Set.Matches(text)) if (IsValue(m, code: true)) yield return Trimmed(m);
        foreach (Match m in SetVariable.Matches(text))
            if (IsValue(m, code: false) && (!m.Groups["k"].Value.EndsWith("KEY") || m.Groups["v"].Value.Any(char.IsDigit) || m.Groups["v"].Length >= 16)) yield return Trimmed(m);
        foreach (var pattern in new[] { SaidPassword, SetTag, SetCommand })
            foreach (Match m in pattern.Matches(text)) if (IsValue(m, code: false)) yield return Trimmed(m);
        foreach (var pattern in new[] { Option, Login, DatabaseTool, Header, AddressPassword, AddressSignature })
            foreach (Match m in pattern.Matches(text))
                if (!Reference.IsMatch(m.Groups["v"].Value) && !(pattern == Login && IsUserId(m.Groups["v"].Value))) yield return Hit("", m.Groups["v"]);
        foreach (Match m in SetBelow.Matches(text)) yield return new SecretHit("", Dots, m.Groups["v"].Index, m.Groups["v"].Length);
        foreach (Match m in Cookie.Matches(text)) if (!m.Groups["v"].Value.Contains(Dots)) yield return new SecretHit("", Dots, m.Groups["v"].Index, m.Groups["v"].Length);
        foreach (Match m in BareHeader.Matches(text))
            if (m.Groups["v"] is var v && v.Value.Any(char.IsDigit) && !Reference.IsMatch(v.Value)) yield return Hit("", v);
        foreach (Match m in Basic.Matches(text)) if (IsLogin(m.Groups["v"].Value)) yield return Hit("", m.Groups["v"]);
        foreach (Match m in AddressUser.Matches(text))
            if (m.Groups["v"] is var v && v.Value is not ("git" or "user" or "username") && !Reference.IsMatch(v.Value)) yield return Hit("", v);
        foreach (var hit in KeyBlocks(text)) yield return hit;
    }

    static bool IsUserId(string s) => s.Length <= 6 && s.All(char.IsDigit);   // docker run -u 1000:1000

    // Basic sign-ins are name:password in base64; "basic authentication" isn't.
    static bool IsLogin(string s)
    {
        s = s.TrimEnd('=');
        if (s.Length % 4 == 1) return false;
        var bytes = Convert.FromBase64String(s.PadRight((s.Length + 3) / 4 * 4, '='));
        return bytes.Contains((byte)':') && bytes.All(b => b >= 32 && b != 127);
    }

    static bool IsValue(Match m, bool code)
    {
        var v = m.Groups["v"].Value;
        if (v.Length == 0 || Reference.IsMatch(v)) return false;
        if (m.Groups["q"].Success) return true;
        var word = v.Trim(',', ';', '.', ')', '(', ']', '}', '!', '?', ':', '*');
        if (word.Length < 3 || NoValue.Contains(word) || Reference.IsMatch(word)) return false;
        var key = m.Groups["k"].Value;
        if (code && !VariableKey.IsMatch(key) && Code.IsMatch(v)) return false;
        bool password = !code || key.Contains("pass", StringComparison.OrdinalIgnoreCase) || key.Contains("pwd", StringComparison.OrdinalIgnoreCase) || key.Contains("secret", StringComparison.OrdinalIgnoreCase);
        if (password) return true;
        // "token" and "key" are also words for other things: a colour, a count, a name.
        if (word.All(c => char.IsDigit(c) || c is '.' or ',' or '_')) return word.Length >= 8;
        return LooksReal(v, false, key) || word.Length >= 16 && !word.Contains('/') && !word.Contains('.') || word.Length >= 8 && VariableKey.IsMatch(key);
    }

    // Without the punctuation of the sentence or code around it.
    static SecretHit Trimmed(Match m)
    {
        var v = m.Groups["v"];
        int n = m.Groups["q"].Success ? v.Length : v.Value.TrimEnd(',', ';', '.', ')', ']', '}').Length;
        return new SecretHit("", Mask(v.Value[..n]), v.Index, n);
    }

    // Whole private keys, whatever case; one whose end is missing, to the end of the text; and one whose start is missing.
    static IEnumerable<SecretHit> KeyBlocks(string text)
    {
        int done = 0;
        foreach (Match begin in KeyBegin.Matches(text))
        {
            if (begin.Index < done) continue;
            int body = begin.Index + begin.Length;
            if (!KeyBody.IsMatch(text.Substring(body, Math.Min(2000, text.Length - body))) && !KeyStarts.IsMatch(text.Substring(body, Math.Min(2000, text.Length - body)))) continue;   // only talk about keys
            var end = KeyEnd.Match(text, body);
            done = end.Success ? end.Index + end.Length : text.Length;
            yield return new SecretHit("", KeyHidden, begin.Index, done - begin.Index);
        }
        foreach (Match end in KeyEnd.Matches(text))
        {
            int from = end.Index;
            while (from > 0)
            {
                int stop = from - 1;   // the line break before this line
                if (text[stop] != '\n') break;
                if (stop > 0 && text[stop - 1] == '\r') stop--;
                int start = stop;
                while (start > 0 && (char.IsAsciiLetterOrDigit(text[start - 1]) || text[start - 1] is '+' or '/' or '=' or ' ' or '\t')) start--;
                if (start == stop || text.AsSpan(start, stop - start).Trim().Contains(' ')) break;
                from = start;
            }
            if (from < end.Index) yield return new SecretHit("", KeyHidden, from, end.Index + end.Length - from);
        }
    }

    // ---------------- text inside text ----------------
    // The same text as whoever unpacks it would read it, with where each character came from. Step is one layer of unpacking.
    sealed record View(string Text, int[] At)
    {
        public View Json() => Step((s, i) =>
        {
            if (s[i] != '\\' || i + 1 >= s.Length) return (s[i], 1);
            switch (s[i + 1])
            {
                case 'n': return ('\n', 2);
                case 'r': return ('\r', 2);
                case 't': return ('\t', 2);
                case 'b' or 'f': return (' ', 2);
                case '"' or '\\' or '/' or '\'': return (s[i + 1], 2);
                case 'u' when i + 5 < s.Length && Hex4(s, i + 2, 4) is int c: return ((char)c, 6);
                default: return (s[i], 1);
            }
        });

        public View Url() => Step((s, i) => s[i] == '%' && i + 2 < s.Length && Hex4(s, i + 1, 2) is int c and < 128 ? ((char)c, 3) : (s[i], 1));

        // Invisible characters gone, wide ones (＝) as usual ones.
        public View Plain() => Step((s, i) => s[i] switch
        {
            '\u200B' or '\u200C' or '\u200D' or '\u2060' or '\uFEFF' or '\u00AD' => (null, 1),
            >= '\uFF01' and <= '\uFF5E' => ((char)(s[i] - 0xFEE0), 1),
            _ => (s[i], 1)
        });

        static int? Hex4(string s, int i, int n)
        {
            int value = 0;
            for (int k = 0; k < n; k++)
            {
                if (!char.IsAsciiHexDigit(s[i + k])) return null;
                value = value * 16 + Convert.ToInt32(s[i + k].ToString(), 16);
            }
            return value;
        }

        // This view again when there was nothing to unpack.
        View Step(Func<string, int, (char? Char, int Length)> read)
        {
            StringBuilder text = null;
            List<int> at = null;
            for (int i = 0; i < Text.Length;)
            {
                var (c, n) = read(Text, i);
                if (text == null && (n != 1 || c != Text[i]))
                {
                    text = new StringBuilder(Text, 0, i, Text.Length);
                    at = new List<int>(Text.Length);
                    for (int k = 0; k < i; k++) at.Add(Start(k));
                }
                if (text != null && c is char real) { text.Append(real); at.Add(Start(i)); }
                i += n;
            }
            if (text == null) return this;
            at.Add(Start(Text.Length));
            return new View(text.ToString(), at.ToArray());
        }

        public int Start(int i) => At == null ? i : At[i];
    }

    static IEnumerable<View> Views(string text)
    {
        var all = new List<View> { new(text, null) };
        void Add(View from, Func<View, View> step, int times)
        {
            for (; times > 0; times--)
            {
                var next = step(from);
                if (ReferenceEquals(next, from)) return;
                all.Add(from = next);
            }
        }
        Add(all[0], v => v.Json(), 4);   // JSON in JSON in JSON
        foreach (var v in all.ToList()) { Add(v, x => x.Url(), 2); Add(v, x => x.Plain(), 1); }
        return all;
    }

    // Every match replaced by its masked form. Masking the result again changes nothing.
    internal static string MaskAll(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var found = new List<(int Start, int End, string Masked)>();
        foreach (var view in Views(text))
            foreach (var hit in StrictHits(view.Text))
            {
                if (hit.Length == 0 || view.Text.AsSpan(hit.Index, hit.Length).Contains(Dots, StringComparison.Ordinal) && Masked.IsMatch(view.Text.Substring(hit.Index, hit.Length))) continue;
                // The first characters may be a quote or a backslash, which would break the JSON this can be part of.
                var shown = hit.Masked == KeyHidden || hit.Masked.TakeWhile(c => c != '•').All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ? hit.Masked : Dots;
                found.Add((view.Start(hit.Index), view.Start(hit.Index + hit.Length), shown));
            }
        if (found.Count == 0) return text;
        var result = new StringBuilder();
        int end = 0;
        foreach (var hit in found.OrderBy(h => h.Start).ThenByDescending(h => h.End))
        {
            if (hit.Start >= end) result.Append(text, end, hit.Start - end).Append(hit.Masked);
            end = Math.Max(end, hit.End);
        }
        return result.Append(text, end, text.Length - end).ToString();
    }

    static readonly Regex Masked = Strict(@"\A(?:\w{1,20}\s+)?[\w\-.]{0,4}•{8}\W{0,3}\z", RegexOptions.None);

    // ---------------- text that was cut before it got here ----------------
    static readonly Regex CutKey = Strict(@"(?<![A-Za-z0-9])(?:sk-|gh[pousr]_|github_pat_|xox[abprs]-|AKIA|ASIA|AIza|eyJ|[sr]k_|glpat-|npm_|hf_|SG\.|shp(?:at|ca|pa|ss)_)", RegexOptions.None);
    static readonly Regex CutLogin = Strict(@"://[^/@]*:(?!\d{0,5}(?:[/?#]|\z))");

    // Whether the last word before a cut could be the start of a key that no longer looks like one.
    internal static bool MayBeCutKey(string word, string before)
    {
        if (word.Length == 0 || word.Contains('•')) return false;
        if (CutKey.IsMatch(word) || CutLogin.IsMatch(word) || KeyNearby.IsMatch(before)) return true;
        var last = Regex.Match(word, @"[A-Za-z0-9_\-+/=~!@#$%^&*]*\z").Value;
        return last.Length >= 6 && last.Any(char.IsAsciiDigit) && last.Any(char.IsAsciiLetter) && !Technical.IsMatch(last) && !Ticket.IsMatch(last) && !Measure.IsMatch(last)
            || last.Length >= 24 && !last.Contains('/');
    }
}
