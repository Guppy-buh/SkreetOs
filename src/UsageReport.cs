using System;
using System.Collections.Generic;
using System.Linq;

namespace SkreetOs
{
    // What SkreetOs measures about usage: plan limits (PlanUsage.cs) and the tokens in the history files the last scan read.
    // Settings → Usage draws it (MainWindow.Usage.cs) and GET /api/usage sends it to the phone, so both show the same numbers.
    // A history file only has a total for its session, so all of a session's tokens count on the day it was last active.
    // No WPF: the Linux app builds this file too.
    internal sealed class UsageReport
    {
        internal const int Days = 14, TopModels = 8;
        internal static readonly string[] Periods = { "Today", "7 days", "30 days", "All time" };

        internal record Count(long Tokens, int Sessions);
        internal record PlanTool(string Tool, string Name, PlanUsage.Window[] Windows);
        internal record Tool(string Id, string Name, Count[] Periods);   // one count per period, in the order of Periods
        internal record Day(DateTime Date, long Tokens);                 // a local date
        internal record ModelUse(string Model, string ToolName, long Tokens, int Sessions, double Share);   // Share: of every model's tokens in the last 30 days

        internal PlanTool[] Plan { get; }
        internal Tool[] Tools { get; }     // most tokens first
        internal Count[] Total { get; }
        internal Day[] Daily { get; }      // oldest first, today last
        internal ModelUse[] Models { get; }
        internal DateTime? UpdatedUtc { get; }

        // now: local time. plan: a tool's current windows.
        internal UsageReport(ScanResult scan, DateTime now, Func<string, PlanUsage.Window[]> plan = null)
        {
            plan ??= PlanUsage.Current;
            Plan = new[] { ("claude", "Claude"), ("codex", "Codex (ChatGPT)") }.Select(t => new PlanTool(t.Item1, t.Item2,
                plan(t.Item1).OrderBy(w => w.Label.StartsWith("Weekly") ? 1 : 0).ThenBy(w => w.Label).ToArray())).ToArray();

            var sessions = scan.Sessions.Where(s => s.Tokens > 0).Select(s => (Info: s, At: s.Updated.Kind == DateTimeKind.Local ? s.Updated : s.Updated.ToLocalTime())).ToList();
            DateTime today = now.Date, week = today.AddDays(-6), month = today.AddDays(-29);
            Count[] ByPeriod(IEnumerable<(SessionInfo Info, DateTime At)> of)
            {
                var all = of.ToList();
                Count Of(Func<DateTime, bool> within)
                {
                    var list = all.Where(s => within(s.At)).ToList();
                    return new Count(list.Sum(s => s.Info.Tokens), list.Count);
                }
                return new[] { Of(at => at.Date == today), Of(at => at >= week), Of(at => at >= month), Of(_ => true) };
            }
            Tools = sessions.GroupBy(s => s.Info.Source).OrderByDescending(g => g.Sum(s => s.Info.Tokens))
                            .Select(g => new Tool(g.Key, g.First().Info.SourceName ?? g.Key, ByPeriod(g))).ToArray();
            Total = ByPeriod(sessions);

            Daily = Enumerable.Range(0, Days).Select(i => today.AddDays(i - Days + 1))
                              .Select(d => new Day(d, sessions.Where(s => s.At.Date == d).Sum(s => s.Info.Tokens))).ToArray();

            var recent = sessions.Where(s => s.At >= month && !string.IsNullOrWhiteSpace(s.Info.Model)).ToList();
            var sum = Math.Max(1, recent.Sum(s => s.Info.Tokens));
            Models = recent.GroupBy(s => s.Info.Model).Select(g => (Model: g.Key, Tool: g.First().Info.SourceName, Tokens: g.Sum(s => s.Info.Tokens), Sessions: g.Count()))
                           .OrderByDescending(m => m.Tokens).Take(TopModels)
                           .Select(m => new ModelUse(m.Model, m.Tool, m.Tokens, m.Sessions, (double)m.Tokens / sum)).ToArray();

            // When the history files were read, or when a limit was reported if that's later.
            var times = Plan.SelectMany(p => p.Windows).Select(w => Utc(w.Seen)).ToList();
            if (sessions.Count > 0 && scan.At != default) times.Add(Utc(scan.At));
            UpdatedUtc = times.Count > 0 ? times.Max() : null;
        }

        static DateTime Utc(DateTime t) => t.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(t, DateTimeKind.Utc) : t.ToUniversalTime();

        internal RemoteUsage ForPhone()
        {
            var plan = Plan.SelectMany(p => p.Windows.Select(w => new RemotePlanUsage(p.Tool, w.Label, Math.Round(w.Fraction * 100, 1), Utc(w.Reset)))).ToList();
            if (plan.Count == 0 && Tools.Length == 0) return RemoteUsage.None("No usage reported yet");
            return new RemoteUsage(true, null, UpdatedUtc, plan,
                Tools.SelectMany(t => t.Periods.Select((c, i) => new RemoteTokenUsage(t.Id, Periods[i], c.Tokens))).ToList(),
                Daily.Select(d => new RemoteDayUsage(DateOnly.FromDateTime(d.Date), d.Tokens)).ToList(),
                Models.Select(m => new RemoteModelUsage(m.Model, m.Tokens)).ToList());
        }
    }
}
