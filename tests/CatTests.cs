// Checks for the pixel cat: its colours and patterns, its settings, and its state machine (Cat\). No window needed.
// CatLive.cs checks the real window.
using System.Text.Json;
using System.Windows;
using SkreetOs;

static class CatTests
{
    static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException("Cat: " + message);
    }

    public static void Run()
    {
        Settings();
        Palette();
        InAndOut();
        Visits();
        VanishingSpots();
        Petting();
        Pushed();
        ReducedMotion();
        MostlyIdle();
        Wanders();
    }

    static void Settings()
    {
        var bad = new CatSettings { Pattern = "plaid", Activity = null, Base = "red", Eyes = "00ff00" }.Normalized();
        Check(bad is { Pattern: "tabby", Activity: "normal", Base: "#F2A65A", Eyes: "#00FF00" }, "bad values fall back, good ones are tidied");
        var cfg = new AppConfig { Cat = new CatSettings { Enabled = false, Pattern = "calico", Activity = "calm", Base = "#112233" } };
        var back = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(cfg)).Cat;
        Check(back is { Enabled: false, Pattern: "calico", Activity: "calm", Base: "#112233" }, "settings round-trip");
        Check(JsonSerializer.Deserialize<AppConfig>("{}").Cat is { Enabled: true, Pattern: "tabby" }, "older settings files get the default cat");
    }

    static uint[] Draw(CatSettings s, CatFrame f)
    {
        var px = new uint[CatSprite.Width * CatSprite.Height];
        CatSprite.Paint(px, f, new CatCoat(s));
        return px;
    }

    static void Palette()
    {
        var sit = new CatFrame(CatPose.Sit, 0, CatEyes.Open, 0, 0, 1);
        const uint fur = 0xFF102030, mark = 0xFFA0B0C0, eye = 0xFF00FF00, nose = 0xFFFF00FF;
        CatSettings Coat(string pattern) => new() { Pattern = pattern, Base = "#102030", Markings = "#A0B0C0", Eyes = "#00FF00", Nose = "#FF00FF" };
        var solid = Draw(Coat("solid"), sit);
        Check(solid.Contains(fur) && solid.Contains(eye) && solid.Contains(nose) && !solid.Contains(mark), "solid uses the base, eye and nose colours only");
        var looks = new HashSet<string>();
        foreach (var pattern in CatSettings.Patterns)
        {
            var px = Draw(Coat(pattern), sit);
            Check(pattern == "solid" || px.Contains(mark) && px.Contains(fur), pattern + " shows both furs");
            Check(looks.Add(string.Join(",", px)), pattern + " looks different from the others");
            Check(px.Select(c => c == 0).SequenceEqual(solid.Select(c => c == 0)), pattern + " keeps the cat's shape");
        }
        foreach (var pose in Enum.GetValues<CatPose>())
            for (int step = 0; step < 4; step++)
            {
                var right = Draw(Coat("tabby"), new CatFrame(pose, step, CatEyes.Open, 0, 0, 1));
                var left = Draw(Coat("tabby"), new CatFrame(pose, step, CatEyes.Open, 0, 0, -1));
                Check(right.Count(c => c != 0) > 150, $"{pose} {step} is drawn");
                Check(Enumerable.Range(0, CatSprite.Height).All(y => Enumerable.Range(0, CatSprite.Width).All(x =>
                    right[y * CatSprite.Width + x] == left[y * CatSprite.Width + CatSprite.Width - 1 - x])), $"{pose} {step} mirrors");
            }
    }

    static CatSpot Spot(CatSpotKind kind, double x, double y, double w, double h) => new() { Kind = kind, Bounds = new Rect(x, y, w, h) };

    static bool Until(CatBrain b, Func<bool> done, double seconds)
    {
        for (double t = 0; t < seconds; t += 0.1) { if (done()) return true; b.Tick(0.1); }
        return done();
    }

    static CatBrain Brain(int seed, params CatSpot[] spots) => new(new Random(seed)) { Width = 1200, Floor = 700, Spots = spots };

    static void InAndOut()
    {
        foreach (int side in new[] { -1, 1 })
            for (int seed = 0; seed < 20; seed++)
            {
                var b = Brain(seed);
                Check(!b.Visible, "starts out of sight");
                Check(Until(b, () => b.State == CatState.Sit, 60) && b.X is > 0 and < 1200 && b.Y == 700, "walks in and sits on the floor");
                b.Leave(side);
                Check(Until(b, () => !b.Visible, 90), "walks off");
                Check(side < 0 ? b.X < -CatBrain.Half : b.X > 1200 + CatBrain.Half, "all the way off, on the side it meant to");
                b.SceneChanged();
                Check(Until(b, () => b.Visible && b.X is > 0 and < 1200, 6), "a page change brings it back within seconds");
                b.Leave(side);
                b.Tick(0.1);
                b.SceneChanged();
                Check(Until(b, () => b.State == CatState.Sit, 60) && b.X is > 0 and < 1200, "a page change turns it round when it was leaving");
            }
    }

    static void Visits()
    {
        var bar = Spot(CatSpotKind.ChatBar, 100, 600, 900, 80);
        var send = Spot(CatSpotKind.Button, 950, 650, 30, 24);      // inside the chat bar
        var chart = Spot(CatSpotKind.Chart, 600, 300, 26, 90);
        var pill = Spot(CatSpotKind.Character, 40, 8, 60, 18);      // no room above it
        var status = Spot(CatSpotKind.Button, 300, 702, 60, 20);    // in the status bar
        var corner = Spot(CatSpotKind.Button, 1000, 10, 80, 28);    // beside it, towards the middle of the page
        Check(Brain(1, corner).Place(corner) is { X: < 1000 } && Brain(1, pill).Place(pill) is { X: > 100 }, "stands on the inner side");
        for (int seed = 0; seed < 20; seed++)
            foreach (var (spot, host, y) in new[] { (bar, bar, 600.0), (send, bar, 600), (chart, chart, 300), (pill, pill, CatBrain.Tall), (status, null, 700) })
            {
                var b = Brain(seed, bar, send, chart, pill, status);
                CatSpot hit = null;
                b.Batted += s => hit = s;
                Until(b, () => b.State == CatState.Sit, 60);
                var before = spot.Bounds;
                b.Visit(spot, CatState.Bat);
                Check(Until(b, () => b.State == CatState.Bat, 120), "reaches the " + spot.Kind);
                Check(b.Host == host && Math.Abs(b.Y - y) < 0.01, $"stands in the right place for the {spot.Kind} ({b.Y})");
                Check(Until(b, () => hit == spot, 3) && spot.Bounds == before, "swipes at it, which moves nothing");
                if (host == spot && spot != bar) Check(Until(b, () => b.Host != spot, 10), "and doesn't stay on it for long");
            }
    }

    static void VanishingSpots()
    {
        for (int seed = 0; seed < 20; seed++)
        {
            var bar = Spot(CatSpotKind.ChatBar, 0, 600, 1200, 80);
            var chart = Spot(CatSpotKind.Chart, 600, 300, 26, 90);
            var b = Brain(seed, bar, chart);
            Until(b, () => b.State == CatState.Sit, 60);
            Check(b.Host == bar && b.Y == 600, "comes in along the chat bar");
            bar.Bounds = new Rect(0, 500, 1200, 180);
            b.Tick(0.1);
            Check(b.Y == 500, "follows the chat bar as it grows");
            b.Visit(chart, CatState.Sit);
            b.Tick(0.1);
            chart.Gone = true;
            Check(Until(b, () => b.State == CatState.Sit, 60) && b.Host == bar, "gives up on a chart that went away");
            bar.Gone = true;
            b.Tick(0.1);
            Check(b.State == CatState.Jump && Until(b, () => b.State == CatState.Sit, 5) && b.Host == null && b.Y == 700, "drops to the floor when the chat bar goes");
            b.Width = 400;
            b.Tick(0.1);
            Check(b.X <= 400 - CatBrain.Half, "stays inside a smaller window");
        }
    }

    static void Petting()
    {
        var b = Brain(1);
        Until(b, () => b.State == CatState.Sit, 60);
        b.Pet(scoot: false);
        Check(b.State == CatState.Petted && b.Frame.Eyes == CatEyes.Happy, "likes being petted");
        Until(b, () => b.State == CatState.Sit, 5);
        double x = b.X;
        b.Pet(scoot: true);
        Check(Until(b, () => b.State == CatState.Walk, 3) && Until(b, () => b.State == CatState.Sit, 30) && Math.Abs(b.X - x) >= 70, "moves off a control after being petted");
        b.Do(CatState.Sit, 60);
        b.Pointer = new Point(b.X, b.Y - 10);
        Check(Until(b, () => b.State == CatState.Walk, 6), "moves over when the mouse rests on it");
    }

    // The title bar slides in: the layer starts 32 lower and is 32 shorter, so in the window nothing at the bottom moved.
    static void Pushed()
    {
        var bar = Spot(CatSpotKind.ChatBar, 100, 600, 900, 80);
        var b = Brain(2, bar);
        void Slide(double by) { b.Floor -= by; bar.Bounds = new Rect(100, bar.Bounds.Y - by, 900, 80); b.Reflow(by); }
        Until(b, () => b.State == CatState.Sit, 60);
        b.Visit(bar, CatState.Sit);
        Until(b, () => b.State == CatState.Sit, 60);
        Slide(32);
        Check(b.Y == 568, "stays on the chat bar without waiting for a tick");
        Slide(-32);
        bar.Gone = true;
        b.Tick(0.1); b.Tick(0.1);
        Check(b.State == CatState.Jump, "is in the air");
        double y = b.Y;
        Slide(32);
        Check(Math.Abs(b.Y - (y - 32)) < 0.001, "isn't pushed in mid-air either");
        Until(b, () => b.State != CatState.Jump, 5);
        Check(b.Y == 668, "and lands on the floor where it is now");
    }

    static void ReducedMotion()
    {
        var bar = Spot(CatSpotKind.ChatBar, 100, 600, 900, 80);
        var b = Brain(3, bar);
        b.Still = true;
        b.Tick(0.1);
        Check(b.State == CatState.Sit && b.Host == bar, "is simply there when animations are off");
        double x = b.X;
        for (int i = 0; i < 6000; i++) { b.Tick(0.1); Check(b.X == x && b.State == CatState.Sit && b.Frame.Tail == 0, "and stays put"); }
        bar.Gone = true;
        b.Tick(0.1);
        Check(b.Host == null && b.Y == 700, "without a jump when the chat bar goes");
    }

    static void MostlyIdle()
    {
        double Idle(string level)
        {
            var b = Brain(5, Spot(CatSpotKind.ChatBar, 0, 600, 1200, 80), Spot(CatSpotKind.Button, 500, 200, 60, 24));
            b.Activity = level;
            int idle = 0, all = 360000;   // ten hours
            for (int i = 0; i < all; i++) { b.Tick(0.1); if (b.State is CatState.Sit or CatState.Nap or CatState.Watch or CatState.Groom or CatState.Yawn or CatState.Stretch or CatState.Away) idle++; }
            return (double)idle / all;
        }
        double calm = Idle("calm"), normal = Idle("normal"), playful = Idle("playful");
        Check(calm > normal && normal > playful && calm > 0.85 && playful > 0.4, $"mostly idle, less so when playful ({calm:P0}, {normal:P0}, {playful:P0})");
    }

    // Hours of random life among spots that move, come and go: it never gets lost or stuck, and does a bit of everything.
    static void Wanders()
    {
        var seen = new HashSet<CatState>();
        for (int seed = 0; seed < 12; seed++)
        {
            var world = new Random(seed);
            var spots = Enumerable.Range(0, 12).Select(i => Spot((CatSpotKind)(1 + i % 4), world.Next(1000), world.Next(660), i % 4 == 0 ? 400 : 40, 60)).ToArray();
            var b = Brain(seed, spots);
            b.Activity = CatSettings.Activities[seed % 3];
            double moving = 0;
            for (int i = 0; i < 36000; i++)
            {
                if (i % 300 == 0)
                {
                    var s = spots[world.Next(spots.Length)];
                    s.Gone = world.Next(3) == 0;
                    s.Bounds = new Rect(world.Next(1000), world.Next(660), s.Bounds.Width, 60);
                    if (world.Next(4) == 0) b.SceneChanged();
                    if (world.Next(4) == 0) b.Width = world.Next(500, 1600);
                    b.Pointer = world.Next(2) == 0 ? null : new Point(world.Next(1200), world.Next(700));
                }
                b.Tick(0.1);
                seen.Add(b.State);
                Check(double.IsFinite(b.X) && double.IsFinite(b.Y) && b.Y <= 720.01 && b.X > -200 && b.X < 1900, $"never gets lost ({b.State} at {b.X}, {b.Y})");
                moving = b.State is CatState.Walk or CatState.Sneak or CatState.Run or CatState.Jump or CatState.Pause ? moving + 0.1 : 0;
                Check(moving < 240, "never walks forever");
                _ = b.Frame;
            }
        }
        var missing = Enum.GetValues<CatState>().Where(s => s != CatState.Petted).Except(seen).ToList();
        Check(missing.Count == 0, "does everything it can: missing " + string.Join(", ", missing));
    }
}
