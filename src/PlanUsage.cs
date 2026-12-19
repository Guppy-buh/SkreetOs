using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace SkreetOs
{
    // Plan limits are shared across panes. Session token totals cannot tell us the quota.
    internal static class PlanUsage
    {
        internal record Window(string Label, double Fraction, DateTime Seen, DateTime Reset);
        static readonly Dictionary<(string Tool, string Key), Window> latest = new();

        static void Record(string tool, string key, string label, double fraction, DateTime seen, long reset)
        {
            if (!double.IsFinite(fraction) || fraction < 0 || reset <= 0 || reset > 253402300799) return;
            var end = DateTimeOffset.FromUnixTimeSeconds(reset).UtcDateTime;
            if (end <= DateTime.UtcNow) return;
            lock (latest)
            {
                if (latest.TryGetValue((tool, key), out var old) && old.Seen > seen) return;
                latest[(tool, key)] = new Window(label, Math.Min(1, fraction), seen, end);
            }
        }

        internal static Window[] Current(string tool)
        {
            lock (latest)
                return latest.Where(x => x.Key.Tool == tool && x.Value.Reset > DateTime.UtcNow)
                    .Select(x => x.Value).OrderByDescending(w => w.Fraction).ToArray();
        }

        internal static void Codex(JsonElement limits, DateTime seen)
        {
            if (Util.Str(limits, "limit_id") is string id && id != "codex") return;
            foreach (var key in new[] { "primary", "secondary" })
            {
                if (!Util.Has(limits, key, out var w) || !Util.Has(w, "used_percent", out var value)
                    || value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var percent)) continue;
                var minutes = Util.Num(w, "window_minutes");
                var label = minutes switch {
                    10080 => "Weekly", <= 0 => key, _ when minutes % 60 == 0 => $"{minutes / 60} hours",
                    _ => $"{minutes} minutes"
                };
                Record("codex", key, label, percent / 100, seen, Util.Num(w, "resets_at"));
            }
        }

        // Claude Code's rate-limit events only carry a percentage near a limit, so ask the same usage
        // endpoint Claude Code's /usage uses, signed in with the existing Claude login. At most every 5 minutes.
        static DateTime claudeAsked;
        static readonly System.Net.Http.HttpClient http = new() { Timeout = TimeSpan.FromSeconds(15) };

        internal static async System.Threading.Tasks.Task RefreshClaude()
        {
            if (DateTime.UtcNow - claudeAsked < TimeSpan.FromMinutes(5)) return;
            claudeAsked = DateTime.UtcNow;
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string status;
            try
            {
                var credPath = System.IO.Path.Combine(home, ".claude", ".credentials.json");
                if (!System.IO.File.Exists(credPath)) { Log(home, "no Claude login file"); return; }
                string token; long expires;
                using (var cred = JsonDocument.Parse(Util.ReadShared(credPath)))
                {
                    if (!Util.Has(cred.RootElement, "claudeAiOauth", out var oauth)) { Log(home, "no claudeAiOauth login"); return; }
                    token = Util.Str(oauth, "accessToken");
                    expires = Util.Num(oauth, "expiresAt");
                }
                if (string.IsNullOrEmpty(token)) { Log(home, "no access token"); return; }
                // An expired login is renewed by Claude Code itself the next time it runs.
                if (expires > 0 && DateTimeOffset.FromUnixTimeMilliseconds(expires) < DateTimeOffset.UtcNow)
                { Log(home, "login expired; waiting for Claude Code to renew it"); claudeAsked = DateTime.UtcNow - TimeSpan.FromMinutes(4); return; }

                using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, "https://api.anthropic.com/api/oauth/usage");
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
                req.Headers.Add("anthropic-beta", "oauth-2025-04-20");
                req.Headers.UserAgent.ParseAdd("SkreetOs/1.0");
                using var res = await http.SendAsync(req);
                var body = await res.Content.ReadAsStringAsync();
                status = "HTTP " + (int)res.StatusCode;
                if (!res.IsSuccessStatusCode) { Log(home, status); return; }
                using var doc = JsonDocument.Parse(body);
                var keys = new List<string>();
                var now = DateTime.UtcNow;
                foreach (var p in doc.RootElement.EnumerateObject())
                {
                    keys.Add(p.Name);
                    var label = p.Name switch {
                        "five_hour" => "5 hours", "seven_day" => "Weekly",
                        "seven_day_opus" => "Weekly Opus", "seven_day_sonnet" => "Weekly Sonnet", _ => null
                    };
                    if (label == null || p.Value.ValueKind != JsonValueKind.Object) continue;
                    if (!Util.Has(p.Value, "utilization", out var u) || u.ValueKind != JsonValueKind.Number || !u.TryGetDouble(out var pct)) continue;
                    var reset = Util.Date(Util.Str(p.Value, "resets_at"));
                    // A window with no reset time hasn't started yet; show it as resetting a full window from now.
                    var end = reset ?? now + (p.Name == "five_hour" ? TimeSpan.FromHours(5) : TimeSpan.FromDays(7));
                    Record("claude", p.Name, label, pct / 100, now, new DateTimeOffset(DateTime.SpecifyKind(end, DateTimeKind.Utc)).ToUnixTimeSeconds());
                }
                Log(home, status + " - recorded: " + string.Join(", ", Current("claude").Select(w => $"{w.Label} {w.Fraction:P0}")) + " - fields: " + string.Join(",", keys));
            }
            catch (Exception ex) { Log(home, "error: " + ex.GetType().Name + ": " + ex.Message); }
        }

        static void Log(string home, string line)
        {
            try
            {
                var dir = System.IO.Path.Combine(home, ".agent-dashboard");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "claude-usage.log"), DateTime.Now.ToString("s") + " " + line + Environment.NewLine);
            }
            catch { }
        }

        internal static void Claude(JsonElement info, DateTime seen)
        {
            var key = Util.Str(info, "rateLimitType");
            var label = key switch {
                "five_hour" => "5 hours", "seven_day" => "Weekly",
                "seven_day_opus" => "Weekly Opus", "seven_day_sonnet" => "Weekly Sonnet",
                _ => null
            };
            if (label == null || !Util.Has(info, "utilization", out var usage)
                || usage.ValueKind != JsonValueKind.Number || !usage.TryGetDouble(out var fraction)) return;
            Record("claude", key, label, fraction, seen, Util.Num(info, "resetsAt"));
        }
    }
}
