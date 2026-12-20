using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;

namespace SkreetOs
{
    enum CatState { Away, Sit, Watch, Groom, Yawn, Stretch, Nap, Walk, Sneak, Run, Pause, Jump, Sniff, Bat, Petted }

    // Something in the window the cat can visit. Bounds are in the cat layer's coordinates; CatLayer keeps them current.
    sealed class CatSpot
    {
        public CatSpotKind Kind;
        public Rect Bounds;
        public bool Gone;   // hidden, scrolled away or on another page
        public WeakReference<FrameworkElement> Element;
    }

    // What the cat does and where it is: a small state machine on random timers, mostly sitting. It knows nothing about
    // the screen beyond the numbers CatLayer gives it, and never touches a control.
    // X is the middle of the cat and Y the line its feet are on.
    sealed class CatBrain
    {
        public const double Wide = 72, Tall = 53, Half = Wide / 2;
        const double JumpReach = 220;

        readonly Random random;
        public CatBrain(Random random = null) => this.random = random ?? new Random();

        // The world, set by CatLayer before each tick.
        public double Width = 800, Floor = 600;
        public IReadOnlyList<CatSpot> Spots = Array.Empty<CatSpot>();
        public Point? Pointer;
        public bool Still;          // Windows' animations are off: no walking, only an occasional blink
        public string Activity = "normal";

        public CatState State { get; private set; } = CatState.Away;
        public double X { get; private set; } = -100;
        public double Y { get; private set; }
        public int Facing { get; private set; } = 1;
        public CatSpot Host { get; private set; }   // what it stands on; null is the floor (the status bar's top edge)
        public CatSpot Heading => goalSpot;         // what it's on its way to, or busy with
        public CatSpot Landing => landing;          // what it's jumping onto
        public bool Visible => State != CatState.Away;
        public bool Animating => State is not (CatState.Away or CatState.Sit or CatState.Watch or CatState.Nap) || flick > 0 || blink > 0;

        // The cat swiped at this. CatLayer knocks a drawn copy about; the real element isn't touched.
        public event Action<CatSpot> Batted;

        double left = 0.5, age, blink, nextBlink = 3, flick, nextFlick = 6, hover, sincePet = 99;

        // Where it's going, and what it does there.
        enum Goal { None, Place, Visit, Leave }
        Goal goal;
        CatSpot goalSpot;
        double goalX, walkTo;
        int side = 1;
        bool crossing;   // walking in or out over the window's edge
        CatState gait = CatState.Walk, then = CatState.Sit;

        double jumpX, jumpY, jumpTime;   // where the jump began, and how long it takes
        CatSpot landing;
        double landX, landY;

        double Between(double a, double b) => a + random.NextDouble() * (b - a);
        double ByLevel(double calm, double normal, double playful) => Activity == "calm" ? calm : Activity == "playful" ? playful : normal;

        // ---------- places ----------

        static bool IsLedge(CatSpot s) => s is { Gone: false, Kind: CatSpotKind.ChatBar } && s.Bounds.Top >= Tall && s.Bounds.Width > Wide;

        double ClampTo(CatSpot host, double x)
        {
            double lo = Half, hi = Width - Half;
            if (IsLedge(host)) { lo = Math.Max(lo, host.Bounds.Left + Half); hi = Math.Min(hi, host.Bounds.Right - Half); }
            return hi < lo ? (lo + hi) / 2 : Math.Clamp(x, lo, hi);
        }

        // Where the cat stands to visit a spot: on the chat bar's edge for anything inside the bar, on the floor for the
        // status bar, otherwise on top of it, or when there's no room above, beside it on the side nearer the page's middle
        // (away from the buttons in the corner).
        internal (CatSpot Host, double X, double Y) Place(CatSpot s)
        {
            var b = s.Bounds;
            double cx = b.Left + b.Width / 2, cy = b.Top + b.Height / 2;
            if (IsLedge(s)) return (s, ClampTo(s, cx), b.Top);
            var bar = Spots.FirstOrDefault(o => o != s && IsLedge(o) && o.Bounds.Contains(new Point(cx, cy)));
            if (bar != null) return (bar, ClampTo(bar, cx), bar.Bounds.Top);
            if (cy >= Floor) return (null, ClampTo(null, cx), Floor);
            if (b.Top >= Tall) return (s, ClampTo(null, cx), b.Top);
            return (s, ClampTo(null, cx < Width / 2 ? b.Right + Half : b.Left - Half), Math.Max(Tall, b.Bottom));
        }

        double FootOf(CatSpot host) => host == null ? Floor : IsLedge(host) ? host.Bounds.Top : Place(host).Y;

        // ---------- from outside ----------

        // The page changed. Wherever the cat was, it's soon in view on the new one.
        public void SceneChanged()
        {
            if (State == CatState.Away) left = Math.Min(left, Between(0.8, 2));
            else if (goal == Goal.Leave) Head(Goal.Place, null, side < 0 ? Between(60, 200) : Width - Between(60, 200), CatState.Walk);
        }

        // scoot: it was over a control, so it moves off once it's been petted.
        public void Pet(bool scoot)
        {
            if (State is CatState.Away or CatState.Jump) return;
            sincePet = 0;
            goal = scoot ? Goal.Place : Goal.None;
            goalSpot = null;
            crossing = false;
            Begin(CatState.Petted, 1.8);
        }

        public void PutAway()
        {
            Host = goalSpot = landing = null;
            goal = Goal.None;
            crossing = false;
            X = -100;
            Begin(CatState.Away, 0.5);
        }

        // For checks: do this now instead of waiting for the timers.
        internal void Visit(CatSpot spot, CatState action) => Head(Goal.Visit, spot, 0, CatState.Walk, action);
        internal void Leave(int toSide) { side = toSide; Head(Goal.Leave, null, 0, CatState.Walk); }
        internal void Do(CatState state, double seconds) { goal = Goal.None; goalSpot = null; Begin(state, seconds); }

        // ---------- the clock ----------

        public void Tick(double dt)
        {
            dt = Math.Clamp(dt, 0, 1);
            age += dt; left -= dt; sincePet += dt;
            Fidget(dt);
            if (Still) { SitStill(); return; }
            if (State == CatState.Away) { if (left <= 0) Enter(); return; }
            if (State == CatState.Jump) { Fly(); return; }
            if (!Settle()) return;

            switch (State)
            {
                case CatState.Walk: case CatState.Sneak: case CatState.Run:
                    Step(dt);
                    return;
                case CatState.Pause:
                    if (left <= 0) Begin(gait, 0);
                    return;
                case CatState.Sniff:
                    if (left > 0) return;
                    if (then == CatState.Bat) Begin(CatState.Bat, 1.6); else Rest();
                    return;
                case CatState.Bat:
                    if (goalSpot != null && left <= 0.8) { var s = goalSpot; goalSpot = null; if (!s.Gone) Batted?.Invoke(s); }
                    if (left <= 0) Rest();
                    return;
                case CatState.Petted:
                    if (left > 0) return;
                    if (goal == Goal.Place) StepAside(); else Rest();
                    return;
                case CatState.Sit: case CatState.Watch: case CatState.Nap:
                    if (Pestered(dt) || left > 0) return;
                    if (State == CatState.Sit) Next(); else if (State == CatState.Nap) Begin(CatState.Yawn, 1.4); else Rest();
                    return;
                default:   // groom, yawn, stretch
                    if (left > 0) return;
                    if (State == CatState.Yawn && random.Next(2) == 0) Begin(CatState.Stretch, 1.6); else Rest();
                    return;
            }
        }

        void Begin(CatState state, double seconds) { State = state; left = seconds; age = 0; hover = 0; }

        void Rest()
        {
            goal = Goal.None; goalSpot = null; crossing = false;
            // Long sits are for edges; on or beside someone's button it's only passing through.
            Begin(CatState.Sit, Host != null && !IsLedge(Host) ? Between(2, 5) : ByLevel(Between(25, 70), Between(12, 35), Between(5, 14)));
        }

        void Fidget(double dt)
        {
            if (blink > 0) blink -= dt;
            else if ((nextBlink -= dt) <= 0) { blink = 0.18; nextBlink = Between(2.5, 7); }
            if (Still) { flick = 0; return; }
            if (flick > 0) flick -= dt;
            else if ((nextFlick -= dt) <= 0) { flick = 0.8; nextFlick = Between(4, 12); }
        }

        // What it stands on may have moved, or be gone. False when that started a jump.
        bool Settle()
        {
            if (Host != null && (Host.Gone || Host.Kind == CatSpotKind.ChatBar && !IsLedge(Host)))
            {
                crossing = false;
                if (goal != Goal.Leave) { goal = Goal.None; goalSpot = null; }
                JumpTo(null, ClampTo(null, X), Floor);
                return false;
            }
            Stand();
            if (State is CatState.Walk or CatState.Sneak or CatState.Run or CatState.Pause) return true;
            // Not for long across the bottom of a chat bar: its buttons are there. Hop up onto it.
            if (Host == null && goal == Goal.None && State is not (CatState.Sniff or CatState.Bat or CatState.Petted)
                && Spots.FirstOrDefault(s => IsLedge(s) && s.Bounds.Bottom > Floor - Tall && X >= s.Bounds.Left && X <= s.Bounds.Right) is CatSpot over)
            {
                JumpTo(over, ClampTo(over, X), over.Bounds.Top);
                return false;
            }
            return true;
        }

        // Feet on whatever it stands on, wherever that is now.
        void Stand()
        {
            Y = FootOf(Host);
            if (State is CatState.Walk or CatState.Sneak or CatState.Run or CatState.Pause) return;
            X = Host != null && !IsLedge(Host) ? Place(Host).X : ClampTo(Host, X);
        }

        // The window was laid out again between ticks (the title bar sliding, the chat bar growing): stay with what it
        // stands on at once. pushed: how far down the layer itself moved, which a cat in mid-air shouldn't move with.
        public void Reflow(double pushed)
        {
            if (State == CatState.Away) return;
            if (State == CatState.Jump)
            {
                Y -= pushed; jumpY -= pushed;
                if (landing is not { Gone: true }) landY = FootOf(landing);
            }
            else if (Host is not { Gone: true }) Stand();   // gone: the next tick sees to it
        }

        // ---------- moving ----------

        void Head(Goal where, CatSpot spot, double x, CatState how, CatState after = CatState.Sit)
        {
            goal = where; goalSpot = spot; goalX = x; gait = how; then = after; crossing = false;
            if (State != CatState.Jump) Advance();   // in mid-air: once it lands
        }

        void WalkTo(double x)
        {
            walkTo = x;
            if (Math.Abs(x - X) > 0.5) Facing = x > X ? 1 : -1;
            if (State != gait) Begin(gait, 0);
        }

        // The next leg of the trip: a walk along what it stands on, or a jump to something else.
        void Advance()
        {
            if (goal == Goal.None) { Rest(); return; }
            if (goal == Goal.Leave) { WalkOut(); return; }
            CatSpot to;
            double x, y;
            if (goalSpot is { Gone: true }) { Rest(); return; }
            if (goal == Goal.Visit) (to, x, y) = Place(goalSpot);
            else { to = IsLedge(goalSpot) ? goalSpot : null; x = ClampTo(to, goalX); y = FootOf(to); }

            double gap = Math.Abs(X - x);
            if (to == Host)
            {
                if (gap > 2 && (Host == null || IsLedge(Host))) WalkTo(x); else Arrive();
            }
            else if (gap <= JumpReach) JumpTo(to, x, y);
            else if (Host == null) WalkTo(x - Math.Sign(x - X) * JumpReach / 2);
            else
            {
                // Too far to jump: to the end of the ledge, down to the floor, and on from there.
                double end = IsLedge(Host) ? ClampTo(Host, x) : X;
                if (Math.Abs(X - end) > 2) WalkTo(end);
                else JumpTo(null, ClampTo(null, X + Math.Sign(x - X) * Wide), Floor);
            }
        }

        double Outside => side < 0 ? -Half - 8 : Width + Half + 8;
        bool ReachesEdge(CatSpot s) => IsLedge(s) && (side < 0 ? s.Bounds.Left < 24 : s.Bounds.Right > Width - 24);

        void WalkOut()
        {
            if (side < 0 ? X <= Outside + 2 : X >= Outside - 2)
            {
                Host = null; goal = Goal.None; crossing = false;
                Begin(CatState.Away, ByLevel(Between(20, 60), Between(10, 30), Between(5, 15)));
                return;
            }
            if (Host == null || ReachesEdge(Host)) { crossing = true; WalkTo(Outside); return; }
            double end = IsLedge(Host) ? ClampTo(Host, Outside) : X;
            if (Math.Abs(X - end) > 2) WalkTo(end);
            else JumpTo(null, ClampTo(null, X + side * Wide), Floor);
        }

        // Back from outside, over either edge: along a chat bar that reaches the edge, otherwise along the floor.
        void Enter()
        {
            side = random.Next(2) == 0 ? -1 : 1;
            Host = Spots.FirstOrDefault(ReachesEdge);
            X = Outside;
            Y = FootOf(Host);
            goal = Goal.Place; goalSpot = Host; gait = CatState.Walk;
            double inward = Math.Min(Width / 2, Between(90, 260));
            goalX = ClampTo(Host, side < 0 ? inward : Width - inward);
            crossing = true;
            WalkTo(goalX);
        }

        void Arrive()
        {
            if (goal != Goal.Visit) { Rest(); return; }
            double middle = goalSpot.Bounds.Left + goalSpot.Bounds.Width / 2;
            if (Math.Abs(middle - X) > 4) Facing = middle > X ? 1 : -1;
            goal = Goal.None;
            Begin(CatState.Sniff, Between(1.2, 2.4));   // then what it came to do (goalSpot is kept for a swipe)
        }

        void Step(double dt)
        {
            if (gait == CatState.Run && Pointer is Point p && Chase(p)) return;
            if (goal == Goal.Leave && crossing) walkTo = Outside;   // the window may have been resized
            else if (!crossing) walkTo = ClampTo(Host, walkTo);
            if (gait == CatState.Walk && !crossing && random.NextDouble() < 0.12 * dt)
            {
                Begin(CatState.Pause, Between(0.8, 2.6));   // hm, what was I doing?
                return;
            }
            double speed = State switch { CatState.Sneak => 18, CatState.Run => 95, _ => 42 }, gap = walkTo - X, move = speed * dt;
            if (Math.Abs(gap) > move) { X += Math.Sign(gap) * move; return; }
            X = walkTo;
            if (goal != Goal.Leave) crossing = false;
            Advance();
        }

        // After the mouse, stopping short of it. True when the chase is over.
        bool Chase(Point p)
        {
            walkTo = ClampTo(Host, p.X - Math.Sign(p.X - X) * (Half + 14));
            if (age > 5) { Rest(); return true; }
            if (Math.Abs(X - walkTo) >= 10) { goalX = walkTo; Facing = walkTo > X ? 1 : -1; return false; }
            Facing = p.X > X ? 1 : -1;
            goal = Goal.None; goalSpot = null;
            bool near = Math.Abs(p.X - X) < Wide && Math.Abs(p.Y - (Y - Tall / 2)) < 70;
            Begin(near ? CatState.Bat : CatState.Watch, 2.2);
            return true;
        }

        void JumpTo(CatSpot host, double x, double y)
        {
            landing = host; landX = x; landY = y; jumpX = X; jumpY = Y;
            double far = Math.Sqrt((x - X) * (x - X) + (y - Y) * (y - Y));
            jumpTime = Math.Clamp(0.35 + far / 600, 0.4, 1.1);
            if (Math.Abs(x - X) > 2) Facing = x > X ? 1 : -1;
            Host = null;
            Begin(CatState.Jump, jumpTime);
        }

        void Fly()
        {
            double t = Math.Min(1, age / jumpTime);
            X = jumpX + (landX - jumpX) * t;
            Y = jumpY + (landY - jumpY) * t - (22 + Math.Abs(landY - jumpY) * 0.12) * 4 * t * (1 - t);
            if (t < 1) return;
            var on = landing;
            landing = null;
            if (on is { Gone: true })   // it went away in mid-air
            {
                if (goal != Goal.Leave) { goal = Goal.None; goalSpot = null; }
                JumpTo(null, ClampTo(null, X), Floor);
                return;
            }
            Host = on;
            Advance();
        }

        // ---------- deciding ----------

        void Next()
        {
            // Off someone's button or chart, back to an edge it can sit on for a while.
            if (Host != null && !IsLedge(Host)) { GoHome(); return; }
            var visits = Spots.Where(s => !s.Gone && s != Host && (s.Kind != CatSpotKind.ChatBar || IsLedge(s))).ToList();
            double rest = ByLevel(70, 50, 28), stroll = ByLevel(14, 18, 22), visit = visits.Count == 0 ? 0 : ByLevel(8, 18, 28),
                   chase = Pointer == null ? 0 : ByLevel(2, 5, 12), leave = ByLevel(6, 9, 10);
            double r = random.NextDouble() * (rest + stroll + visit + chase + leave);
            if ((r -= rest) < 0) Idle();
            else if ((r -= stroll) < 0)
                Head(Goal.Place, Host, X + Between(60, 320) * (random.Next(2) * 2 - 1), random.Next(4) == 0 ? CatState.Sneak : CatState.Walk);
            else if ((r -= visit) < 0)
            {
                // A kind first, then one of that kind: a page full of buttons shouldn't hide its one chart.
                var kinds = visits.Select(v => v.Kind).Distinct().ToList();
                var kind = kinds[random.Next(kinds.Count)];
                var some = visits.Where(v => v.Kind == kind).ToList();
                Head(Goal.Visit, some[random.Next(some.Count)], 0, random.Next(5) == 0 ? CatState.Sneak : CatState.Walk,
                     kind == CatSpotKind.ChatBar || random.Next(3) == 0 ? CatState.Sit : CatState.Bat);
            }
            else if ((r -= chase) < 0) Head(Goal.Place, Host, Pointer.Value.X, CatState.Run);
            else { side = X < Width / 2 ? -1 : 1; Head(Goal.Leave, null, 0, CatState.Walk); }
        }

        void Idle()
        {
            switch (random.Next(6))
            {
                case 0: case 1: Begin(CatState.Groom, Between(3, 7)); break;
                case 2: Begin(CatState.Yawn, 1.4); break;
                case 3: Begin(CatState.Stretch, 1.6); break;
                case 4: Begin(CatState.Nap, ByLevel(Between(40, 120), Between(20, 60), Between(10, 25))); break;
                default:
                    if (Pointer is Point p && Math.Abs(p.X - X) > 20) Facing = p.X > X ? 1 : -1;
                    Begin(CatState.Watch, Between(4, 10));
                    break;
            }
        }

        void GoHome()
        {
            var ledge = Spots.Where(IsLedge).OrderBy(s => Math.Abs(s.Bounds.Left + s.Bounds.Width / 2 - X)).FirstOrDefault();
            Head(Goal.Place, ledge, X + Between(-160, 160), CatState.Walk);
        }

        // The mouse has been resting on the cat: whatever is under it is wanted, so move over.
        bool Pestered(double dt)
        {
            bool over = Pointer is Point p && Math.Abs(p.X - X) < Half && p.Y < Y && p.Y > Y - Tall;
            hover = over && sincePet > 2 ? hover + dt : 0;
            if (hover < 1.2) return false;
            StepAside();
            return true;
        }

        void StepAside()
        {
            if (Host != null && !IsLedge(Host)) { GoHome(); return; }
            int way = Facing;
            if (Math.Abs(ClampTo(Host, X + way * 110) - X) < 70) way = -way;
            Head(Goal.Place, Host, X + way * 110, CatState.Walk);
        }

        // With animations off it just sits somewhere sensible, and is simply elsewhere if that goes away.
        void SitStill()
        {
            if (State != CatState.Sit || Host is { Gone: true } || !IsLedge(Host) && Spots.Any(IsLedge))
            {
                Host = Spots.FirstOrDefault(IsLedge);
                X = (Host?.Bounds.Right ?? Width) - 90;
                goal = Goal.None; goalSpot = landing = null; crossing = false;
                Begin(CatState.Sit, 0);
            }
            if (!IsLedge(Host)) Host = null;
            X = ClampTo(Host, X);
            Y = FootOf(Host);
        }

        // ---------- what that looks like ----------

        public CatFrame Frame
        {
            get
            {
                int At(double perSecond) => (int)(age * perSecond) & 3;
                var (pose, step) = State switch
                {
                    CatState.Walk => (CatPose.Walk, At(7)),
                    CatState.Run => (CatPose.Walk, At(10)),
                    CatState.Sneak => (CatPose.Sneak, At(4)),
                    CatState.Pause => (CatPose.Stand, 0),
                    CatState.Jump => (CatPose.Jump, 0),
                    CatState.Sniff => (CatPose.Sniff, At(4)),
                    CatState.Groom => (CatPose.Groom, At(3)),
                    CatState.Nap => (CatPose.Nap, At(0.8)),
                    CatState.Bat => (CatPose.Bat, At(6)),
                    CatState.Yawn => (CatPose.Yawn, age < 0.25 || left < 0.25 ? 0 : age < 0.45 ? 1 : 2),
                    CatState.Stretch => (CatPose.Stretch, age < 0.3 || left < 0.3 ? 0 : 1),
                    CatState.Petted => (CatPose.Sit, At(3)),
                    _ => (CatPose.Sit, 0)
                };
                bool shut = blink > 0 || State is CatState.Nap or CatState.Groom || State is CatState.Yawn or CatState.Stretch && step > 0;
                var eyes = State == CatState.Petted ? CatEyes.Happy : shut ? CatEyes.Closed : CatEyes.Open;
                int look = 0;
                if (!Still && State is CatState.Sit or CatState.Watch or CatState.Pause && Pointer is Point p && Math.Abs(p.X - X) > Half)
                    look = p.X > X ? Facing : -Facing;   // the drawing is mirrored with Facing
                int tail = flick <= 0 ? State == CatState.Watch && At(1) == 3 ? 1 : 0 : flick is > 0.6 or < 0.2 ? 1 : 2;
                return new CatFrame(pose, step, eyes, look, tail, Facing);
            }
        }
    }
}
