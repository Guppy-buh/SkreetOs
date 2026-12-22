// The hub and other PCs in the Windows app, without a window: what it says, how it sorts, and what it keeps (OthersText, OthersModel, OthersList).
// The window itself is in OthersLive.cs.   dotnet run --project tests -- --others
using SkreetOs;

static class OthersTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Other computers: " + message);
        Console.WriteLine("  ok  " + message);
    }

    public static void Run()
    {
        Words();
        Sorted();
        Listed();
        Console.WriteLine("Other computers: checks without a window passed.");
    }

    static void Words()
    {
        var hub = new FakeOthers().Computers.Single(c => c.Hub);
        var pc = hub with { Hub = false, Control = "phone" };
        Check(OthersText.Usable(hub) && OthersText.Problem(hub) == null, "the hub can be used when it's online and allows this PC");
        foreach (var c in new[] { hub with { Online = false }, hub with { Control = "off" }, hub with { Control = "update" }, hub with { Control = null }, hub with { Control = "phone" }, pc, pc with { Control = "on" }, null })
            Check(!OthersText.Usable(c) && !string.IsNullOrWhiteSpace(OthersText.Problem(c)), "not usable, with a reason: " + OthersText.Problem(c));
        Check(OthersText.Problem(pc with { Control = "on" }) == OthersText.OnlyLook, "another PC never, whatever it says about itself");

        var now = new DateTime(2026, 3, 4, 12, 0, 0, DateTimeKind.Utc);
        foreach (var (ago, says) in new[] { (5, "just now"), (180, "3 min ago"), (7300, "2 h ago"), (100000, "yesterday"), (260000, "3 days ago"), (-90, "just now") })
            Check(OthersText.Ago(now.AddSeconds(-ago), now) == says, $"{ago} s is {says}");
        Check(OthersText.Left(now.AddSeconds(125), now) == "2:05 left" && OthersText.Left(now.AddSeconds(-1), now) == "ended", "a request counts down");
        Check(OthersText.Doing(0, 0) == null && OthersText.Doing(1, 0) == "1 chat working" && OthersText.Doing(2, 1) == "2 chats working · 1 thing waits for you", "what goes on, in one line");

        const string old = "SkreetOs on this PC is older. Update it there.";
        Check(OthersText.Note(pc with { Notice = old }) == OthersText.OnlyLook + " " + old && OthersText.Note(pc) == OthersText.OnlyLook, "a computer's own notice is added to why it's only to look at");
        Check(OthersText.Note(hub with { Notice = old }) == old && OthersText.Note(hub) == null, "also on a hub that can be used");
        Check(OthersText.Note(hub with { Control = "update", Notice = old }) == old, "and isn't said twice");
        Check(OthersText.Note(hub with { Online = false }) == OthersText.HubAway, "a hub that's away takes nothing, also when it allows this PC");

        RemoteCommand C(string state, string message = null, string command = "task.move") => new("1", hub.Uid, command, null, state, message, null, now, state is "Waiting" or "Delivered" ? null : now, now);
        var lost = C("Unknown") with { EndedUtc = null };
        Check(OthersText.Lost(lost) && !OthersText.Bad(lost) && !OthersText.Taken(lost) && !OthersText.OnItsWay(lost) && !OthersText.Lost(C("Unknown")), "an order whose answer got lost is neither done nor failed");
        Check(OthersText.Said(lost, "Hub") == "Not known yet if Hub did this. SkreetOs asks what became of it." && OthersText.Said(lost with { Message = "The line broke." }, "Hub") == "Not known yet: The line broke.", "and says so");
        Check(OthersText.Said(C("Waiting"), "Hub") == "On its way to Hub." && OthersText.Said(C("Refused", "not now"), "Hub") == "Refused: not now" && OthersText.Said(C("Expired"), "Hub") == "Too late." && OthersText.Said(C("Done", "Moved"), "Hub") == "Moved", "how far an order is, in words");
        foreach (var (state, bad) in new[] { ("Waiting", false), ("Delivered", false), ("Done", false), ("Refused", true), ("NotSent", true), ("Expired", true), ("Unknown", true), ("Cancelled", false) })
            Check(OthersText.Bad(C(state)) == bad, $"{state} is {(bad ? "" : "not ")}a problem");
    }

    static void Sorted()
    {
        var fake = new FakeOthers();
        var m = OthersModel.Build(fake.State(), null);
        Check(m.Sides.Select(s => s.Computer.Name).SequenceEqual(new[] { "Steam Machine", "Travel laptop", "Workshop desktop with a rather long name" }), "the hub first, then by name, and not this PC");
        var hub = m.Hub;
        Check(hub.Open.Count == 2 && hub.Closed.Count == 1 && hub.Chats.Count == 3 && hub.Working == 1 && hub.Waiting == 3, "each computer has its own things");
        // The same things again, but all new objects: nothing counts as changed.
        fake.Tasks = fake.Tasks.Select(t => t with { Agents = t.Agents.ToArray(), Moves = t.Moves?.ToArray() }).ToList();
        fake.Computers = fake.Computers.Select(c => c with { Projects = c.Projects?.ToArray() }).ToList();
        fake.Build();
        var again = OthersModel.Build(fake.State(), m);
        Check(again.Sides.Zip(m.Sides).All(x => ReferenceEquals(x.First.Open, x.Second.Open) && ReferenceEquals(x.First.Chats, x.Second.Chats) && ReferenceEquals(x.First.Computer, x.Second.Computer)), "the same again is the same");
        fake.Tasks[0] = fake.Tasks[0] with { Agents = new RemoteOtherAgent[] { new("Claude Code · Done", "Review", null) } };
        fake.Build();
        var news = OthersModel.Build(fake.State(), again);
        Check(!ReferenceEquals(news.Hub.Open, again.Hub.Open) && ReferenceEquals(news.Hub.Open[1], again.Hub.Open[1]) && ReferenceEquals(news.Sides[2].Open, again.Sides[2].Open), "only what changed is new, also when it's an agent's line");
        Check(OthersModel.Build(null, news).Sides.Count == 0, "nothing at all is fine too");
    }

    // The list on the page is changed in place. Whatever happens it ends up as asked, and a row that stays is the same row.
    static void Listed()
    {
        var random = new Random(38);
        var list = new OthersList();
        RemoteOtherTask T(int n, int v) => new(FakeOthers.Id(n), "o", "K-" + n, "v" + v, "Backlog", "low", false, null, null, null, null);
        var have = new Dictionary<string, OthersRow>();
        for (int round = 0; round < 600; round++)
        {
            int size = round % 7 == 0 ? random.Next(0, 200) : random.Next(0, 14);
            var want = Enumerable.Range(1, 220).OrderBy(_ => random.Next()).Take(size).OrderBy(n => round % 3 == 0 ? random.Next() : n).Select(n => (FakeOthers.Id(n), typeof(OthersTask), (object)T(n, random.Next(3)))).ToList();
            if (round % 5 == 0) want.Insert(want.Count / 2, ("closed", typeof(OthersHead), "Closed lately"));
            int told = 0;
            void Count(object s, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) => told++;
            list.CollectionChanged += Count;
            bool swapped = list.Show(want);
            list.CollectionChanged -= Count;
            if (list.Count != want.Count || list.Where((r, i) => r.Uid != want[i].Item1 || !Equals(r.Data, want[i].Item3)).Any()) throw new InvalidOperationException($"Other computers: the list is wrong in round {round}");
            if (swapped && told != 1) throw new InvalidOperationException("Other computers: a swapped list says so once");
            foreach (var r in list) if (have.TryGetValue(r.Uid, out var old) && !ReferenceEquals(old, r)) throw new InvalidOperationException("Other computers: a row that stays is another row");
            have = list.ToDictionary(r => r.Uid);
        }
        Check(true, "600 made-up changes of the list end up right, with the same rows");
    }
}
