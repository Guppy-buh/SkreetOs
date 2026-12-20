using System;

namespace SkreetOs
{
    enum CatPose { Sit, Groom, Yawn, Nap, Stand, Walk, Sneak, Stretch, Jump, Sniff, Bat }
    enum CatEyes { Open, Closed, Happy }

    // What to draw: everything that changes a pixel, so an unchanged frame is never redrawn.
    readonly record struct CatFrame(CatPose Pose, int Step, CatEyes Eyes, int Look, int Tail, int Facing);

    // The colours and pattern in use, worked out once from the settings.
    sealed class CatCoat
    {
        public const uint Clear = 0;
        public readonly string Pattern;
        public readonly uint Base, Markings, Eyes, Nose, Outline, Dark;

        public CatCoat(CatSettings s)
        {
            s = s.Normalized();
            Pattern = s.Pattern;
            Base = Parse(s.Base); Markings = Parse(s.Markings); Eyes = Parse(s.Eyes); Nose = Parse(s.Nose);
            // A dark cat gets a lighter outline, so it still shows on a dark page.
            Outline = Luma(Base) < 70 ? Mix(Base, 0xFFFFFFFF, 0.38) : Mix(Base, 0xFF000000, 0.62);
            Dark = Mix(Base, 0xFF241C1C, 0.82);   // calico's third colour
        }

        static uint Parse(string hex) => 0xFF000000 | Convert.ToUInt32(hex.Substring(1), 16);
        static double Luma(uint c) => 0.299 * (c >> 16 & 255) + 0.587 * (c >> 8 & 255) + 0.114 * (c & 255);

        public static uint Mix(uint a, uint b, double t)
        {
            uint Part(int shift) => (uint)Math.Round((a >> shift & 255) * (1 - t) + (b >> shift & 255) * t) << shift;
            return 0xFF000000 | Part(16) | Part(8) | Part(0);
        }

        // The palette swap: a region letter of the pixel maps, at x,y inside its own body part, to a colour. Coordinates
        // are the part's own, so markings move with the body instead of sliding over it.
        public uint Color(char region, int x, int y)
        {
            switch (region)
            {
                case 'O': return Outline;
                case 'e': case 'n': return Nose;
                case 'y': return Eyes;
                case 'k': return 0xFF17130F;   // pupil
                case 'w': return 0xFFFFFFFF;   // glint
            }
            bool head = region is 'H' or 'E' or 'M', body = region is 'B' or 'C', tail = region is 'T' or 't';
            bool marked = Pattern switch
            {
                "tabby" => body && y < 6 && x % 3 == 1 && region == 'B' || region == 'H' && (y < 4 && x % 2 == 1 || y == 6 && x is 1 or 9) || tail && (x + y) % 3 == 0,
                "tuxedo" => region is 'M' or 'C' or 'P' or 't',
                "socks" => region is 'P' or 't',
                "points" => region is 'E' or 'M' or 'P' or 'T' or 't' or 'L' || region == 'H' && y >= 3 && x is >= 2 and <= 8,
                "calico" => head && x <= 4 && y <= 5 || body && x is >= 2 and <= 6 && y <= 4 || region == 'T' && y % 5 < 2,
                _ => false
            };
            if (marked) return Markings;
            if (Pattern == "calico" && (head && x >= 8 && y <= 4 || body && x is >= 9 and <= 11 && y <= 3 || region == 't')) return Dark;
            return Base;
        }
    }

    // The cat's pixel art: a few small maps of region letters, put together into each pose and drawn into one tiny buffer.
    // Everything faces right; facing left mirrors the result. No image files.
    static class CatSprite
    {
        public const int Width = 30, Height = 22;   // feet stand on the bottom row

        static readonly string[] Head =
        {
            ".O.......O.",
            "OEO.....OEO",
            "OeEOOOOOEeO",
            "OHHHHHHHHHO",
            "OHHHHHHHHHO",
            "OHHHHHHHHHO",
            "OHHHMMMHHHO",
            "OHHMMnMMHHO",
            ".OHMMMMMHO.",
            "..OOOOOOO..",
        };
        static readonly string[] SitBody =
        {
            "....OOBBBBCCO.",
            "...OBBBBBBCCO.",
            "..OBBBBBBBCCO.",
            ".OBBBBBBBBCCO.",
            ".OBBBBBBBBCCO.",
            "OBBBBOOBBBCLO.",
            "OBBBOBBOBLOLO.",
            "OBBBBBBOBLOLO.",
            "OBBPPPPOPPOPPO",
            ".OOOOOOOOOOOOO",
        };
        static readonly string[] LongBody =
        {
            ".OOOOOOOOOOOOOO",
            "OBBBBBBBBBBBBBC",
            "OBBBBBBBBBBBBBC",
            "OBBBBBBBBBBBBCC",
            "OBBBBBBBBBBBCCC",
            "OBCCCCCCCCCCCCO",
            ".OOOOOOOOOOOOO.",
        };
        static readonly string[] Loaf =
        {
            ".....OOOOOOOO......",
            "...OOBBBBBBBBOO....",
            "..OBBBBBBBBBBBBO...",
            ".OBBBBBBBBBBBBBBO..",
            ".OBBBBBBBBBBBBBBBO.",
            "OBBBBBBBBBBBBBBBBO.",
            "OBBBBBBBBBBBBBBCCO.",
            "OTTTTTTTTTTTttCCCO.",
            ".OOOOOOOOOOOOOOOO..",
        };
        // Tail shapes: lying, then two lifts of a flick.
        static readonly string[][] SitTails =
        {
            new[] { "........", "........", "........", "OO......", "OtO.....", "OTTO....", ".OTTOOO.", "..OTTTTT", "...OOOOO" },
            new[] { "........", ".OO.....", "OtO.....", "OTO.....", "OTTO....", ".OTO....", ".OTTOOO.", "..OTTTTT", "...OOOOO" },
            new[] { "..OO....", ".OttO...", "..OTO...", "..OTO...", "..OTO...", "..OTTO..", "...OTTO.", "....OTTT", ".....OOO" },
        };
        static readonly string[][] UpTails =
        {
            new[] { ".OO..", "OttO.", ".OTO.", ".OTO.", ".OTO.", ".OTTO", "..OTT", "...OO" },
            new[] { "OO...", "OtO..", "OTO..", "OTTO.", ".OTO.", ".OTTO", "..OTT", "...OO" },
        };
        static readonly string[] LowTail = { "OOO.....", "OttOOOOO", ".OTTTTTT", "..OOOOOO" };
        static readonly string[] Z = { "www", ".w.", "www" };
        static readonly string[] Heart = { ".n.n.", "nnnnn", "nnnnn", ".nnn.", "..n.." };
        // Each leg's step for the four walking frames, and whether the paw is off the ground.
        static readonly int[] Stride = { -1, 0, 1, 0 };

        // Draws a frame into px (Width × Height, 0xAARRGGBB).
        public static void Paint(uint[] px, CatFrame f, CatCoat coat)
        {
            Array.Clear(px);
            int step = f.Step & 3;
            switch (f.Pose)
            {
                case CatPose.Sit: case CatPose.Groom: case CatPose.Yawn: case CatPose.Bat:
                {
                    Stamp(px, coat, SitTails[f.Tail], 1, 13);
                    Stamp(px, coat, SitBody, 7, 12);
                    int hx = 12, hy = 3;
                    if (f.Pose == CatPose.Groom) { hy = 4 + (step & 1); hx = 13; }
                    if (f.Pose == CatPose.Bat) hx = 12 + (step & 1);
                    DrawHead(px, coat, hx, hy, f);
                    if (f.Pose == CatPose.Groom) Paw(px, coat, hx + 5, hy + 8, 3);
                    if (f.Pose == CatPose.Yawn && step > 0) { Put(px, hx + 5, hy + 8, coat.Nose); Put(px, hx + 4, hy + 8, coat.Outline); Put(px, hx + 6, hy + 8, coat.Outline); if (step > 1) Put(px, hx + 5, hy + 9, coat.Nose); }
                    if (f.Pose == CatPose.Bat) Reach(px, coat, step);
                    if (f.Eyes == CatEyes.Happy) Stamp(px, coat, Heart, 24, (step & 1) == 0 ? 1 : 0);
                    break;
                }
                case CatPose.Nap:
                {
                    int breath = step >> 1;   // the back rises a pixel as it breathes
                    Stamp(px, coat, Loaf, 2, 13 - breath, fromRow: 0, rows: 4);
                    Stamp(px, coat, Loaf, 2, 16, fromRow: 3, rows: 6, partY: 3);
                    DrawHead(px, coat, 14, 11, f);
                    for (int i = 0; i <= step && i < 3; i++) Stamp(px, coat, Z, 20 + i * 3, 7 - i * 3);
                    break;
                }
                case CatPose.Stretch:
                {
                    // The play bow: back up, front paws out, chest down.
                    int bow = step == 0 ? 2 : 4;
                    Stamp(px, coat, UpTails[step & 1], 0, 4);
                    Leg(px, coat, 5, 16, 5, false); Leg(px, coat, 8, 16, 5, true);
                    Slope(px, coat, LongBody, 4, 10, bow);
                    if (step == 0) { Leg(px, coat, 18, 17, 5, false); Leg(px, coat, 15, 17, 5, true); }
                    else for (int x = 17; x < 26; x++) { Put(px, x, 19, coat.Outline); Put(px, x, 20, x > 22 ? coat.Color('P', 0, 0) : coat.Color('L', 0, 0)); Put(px, x, 21, coat.Outline); }
                    DrawHead(px, coat, 15, 6 + bow, f);
                    break;
                }
                default:
                {
                    bool low = f.Pose == CatPose.Sneak, air = f.Pose == CatPose.Jump;
                    int drop = low ? 2 : 0, bodyY = 10 + drop;
                    if (low || air) Stamp(px, coat, LowTail, 0, bodyY + 1); else Stamp(px, coat, UpTails[f.Tail == 0 ? 0 : 1], 1, 5);
                    bool moving = f.Pose is CatPose.Walk or CatPose.Sneak;
                    int length = Height - (bodyY + 6);
                    // Far legs first, then the body over them, then near legs.
                    int a = air ? -2 : moving ? Stride[step] : 0, b = air ? 2 : moving ? -Stride[step] : 0;
                    Leg(px, coat, 7 + b, bodyY + 6, length - (moving && step == 3 || air ? 1 : 0), false);
                    Leg(px, coat, 16 + a, bodyY + 6, length - (moving && step == 1 || air ? 1 : 0), false);
                    Stamp(px, coat, LongBody, 4, bodyY);
                    Leg(px, coat, 5 + a, bodyY + 6, length - (moving && step == 1 || air ? 1 : 0), true);
                    Leg(px, coat, 14 + b, bodyY + 6, length - (moving && step == 3 || air ? 1 : 0), true);
                    int nod = f.Pose == CatPose.Sniff ? 5 + (step & 1) : moving ? step & 1 : 0;
                    DrawHead(px, coat, f.Pose == CatPose.Sniff ? 17 : 15, 2 + drop + nod, f);
                    break;
                }
            }
            if (f.Facing < 0)
                for (int y = 0; y < Height; y++) Array.Reverse(px, y * Width, Width);
        }

        static void DrawHead(uint[] px, CatCoat coat, int x, int y, CatFrame f)
        {
            Stamp(px, coat, Head, x, y);
            foreach (int ex in new[] { 2, 7 })
            {
                if (f.Eyes == CatEyes.Open)
                {
                    int pupil = f.Look > 0 ? 1 : f.Look < 0 ? 0 : ex == 2 ? 1 : 0;
                    for (int i = 0; i < 2; i++)
                        for (int j = 0; j < 2; j++) Put(px, x + ex + i, y + 4 + j, coat.Color(i == pupil ? 'k' : 'y', 0, 0));
                }
                else
                {
                    int lift = f.Eyes == CatEyes.Happy ? 1 : 0;
                    Put(px, x + ex, y + 5, coat.Outline);
                    Put(px, x + ex + 1, y + 5 - lift, coat.Outline);
                    if (lift == 1 && ex == 7) { Put(px, x + ex, y + 4, coat.Outline); Put(px, x + ex + 1, y + 4, coat.Color('H', 5, 5)); Put(px, x + ex, y + 5, coat.Color('H', 5, 5)); Put(px, x + ex + 1, y + 5, coat.Outline); }
                }
            }
        }

        static void Leg(uint[] px, CatCoat coat, int x, int y, int length, bool near)
        {
            for (int i = 0; i < length; i++)
            {
                bool sole = i == length - 1, paw = i >= length - 3;
                var fur = sole ? coat.Outline : coat.Color(paw ? 'P' : 'L', 0, 0);
                if (!near && !sole) fur = CatCoat.Mix(fur, 0xFF000000, 0.2);
                Put(px, x, y + i, coat.Outline); Put(px, x + 3, y + i, coat.Outline);
                Put(px, x + 1, y + i, fur); Put(px, x + 2, y + i, fur);
            }
        }

        static void Paw(uint[] px, CatCoat coat, int x, int y, int size)
        {
            for (int i = -1; i <= size; i++)
                for (int j = -1; j <= size; j++)
                {
                    bool edge = i < 0 || j < 0 || i == size || j == size, corner = (i < 0 || i == size) && (j < 0 || j == size);
                    if (!corner) Put(px, x + i, y + j, edge ? coat.Outline : coat.Color('P', 0, 0));
                }
        }

        // The front paw swiping out: back, forward, down.
        static void Reach(uint[] px, CatCoat coat, int step)
        {
            int px0 = step switch { 0 => 21, 1 => 25, 2 => 26, _ => 24 }, py0 = step switch { 0 => 13, 1 => 12, 2 => 15, _ => 18 };
            for (int x = 19; x < px0; x++)
            {
                int y = 16 + (py0 - 16) * (x - 19) / Math.Max(1, px0 - 19);
                Put(px, x, y - 1, coat.Outline); Put(px, x, y, coat.Color('L', 0, 0)); Put(px, x, y + 1, coat.Outline);
            }
            Paw(px, coat, px0, py0 - 1, 2);
        }

        static void Stamp(uint[] px, CatCoat coat, string[] map, int x, int y, int fromRow = 0, int rows = 99, int partY = 0)
        {
            for (int r = 0; r < rows && fromRow + r < map.Length; r++)
                for (int c = 0; c < map[fromRow + r].Length; c++)
                {
                    char region = map[fromRow + r][c];
                    if (region != '.') Put(px, x + c, y + r, coat.Color(region, c, partY == 0 ? fromRow + r : partY + r));
                }
        }

        // The body with its front end lowered.
        static void Slope(uint[] px, CatCoat coat, string[] map, int x, int y, int drop)
        {
            for (int r = 0; r < map.Length; r++)
                for (int c = 0; c < map[r].Length; c++)
                    if (map[r][c] != '.') Put(px, x + c, y + r + c * drop / map[r].Length, coat.Color(map[r][c], c, r));
        }

        static void Put(uint[] px, int x, int y, uint color)
        {
            if (x >= 0 && y >= 0 && x < Width && y < Height) px[y * Width + x] = color;
        }
    }
}
