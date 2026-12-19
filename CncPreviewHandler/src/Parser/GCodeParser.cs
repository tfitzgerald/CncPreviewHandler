using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace CncPreviewHandler.Parser
{
    /// <summary>
    /// G-code / NC / .bgcode parser.
    ///
    /// Hot loop is allocation-light (no regex, no per-line dictionaries) so large files parse
    /// quickly. Every line is processed so modal state (G0/G1/G2/G3, units, G90/G91) stays correct.
    /// 3D-printer files: G1 moves that do not extrude are classified as travel (Rapid).
    /// </summary>
    public class GCodeParser
    {
        /// <summary>Default cap on drawable segments (keeps memory and render time bounded).</summary>
        public const int DefaultMaxSegments = 600000;

        private const double LayerStepMm = 0.03;

        /// <summary>Moves shorter than this (mm) are not drawn (position still advances).</summary>
        public double MinMoveMm = 0.01;

        /// <summary>Join consecutive collinear Rapid/Cut moves into one segment (no visual change).</summary>
        public bool MergeCollinear = true;

        /// <summary>True if the last Parse stopped at the segment cap, i.e. the file was only partly parsed.</summary>
        public bool Truncated { get; private set; }

        private static readonly Encoding Cp1252 = Encoding.GetEncoding(1252,
            new EncoderExceptionFallback(),
            new DecoderReplacementFallback("?"));

        private static readonly double[] Pow10 =
        {
            1, 1e1, 1e2, 1e3, 1e4, 1e5, 1e6, 1e7, 1e8, 1e9, 1e10, 1e11, 1e12, 1e13, 1e14, 1e15, 1e16, 1e17, 1e18
        };

        public List<ToolpathSegment> Parse(string filePath)
        {
            return Parse(filePath, DefaultMaxSegments);
        }

        public List<ToolpathSegment> Parse(string filePath, int maxSegments)
        {
            IEnumerable<string> lines = BGCodeReader.IsBGCode(filePath)
                ? BGCodeReader.ReadGCodeLines(filePath)
                : ReadTextLines(filePath);
            return ParseLines(lines, maxSegments);
        }

        public List<ToolpathSegment> ParseLines(IEnumerable<string> lines, int maxSegments)
        {
            var segs  = new List<ToolpathSegment>(16384);
            var state = new MachineState();
            Truncated = false;

            foreach (var raw in lines)
            {
                if (segs.Count >= maxSegments) { Truncated = true; break; }
                if (raw.Length == 0) continue;
                try { ProcessLine(raw, state, segs); }
                catch { }
            }

            AssignLayers(segs);
            return segs;
        }

        /// <summary>Reads text lines, tolerating files that another program (CAM, slicer) still has open.</summary>
        static IEnumerable<string> ReadTextLines(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 1 << 16))
            using (var sr = new StreamReader(fs, Cp1252))
            {
                string line;
                while ((line = sr.ReadLine()) != null) yield return line;
            }
        }

        // ── Line processing ──────────────────────────────────────────────────

        void ProcessLine(string line, MachineState st, List<ToolpathSegment> segs)
        {
            int len = line.Length;
            int p = 0;
            while (p < len && (line[p] == ' ' || line[p] == '\t')) p++;
            if (p >= len) return;

            char first = line[p];
            if (first == '%' || first == ';') return;
            if (StartsWith(line, p, "EXCLUDE_") || StartsWith(line, p, "SET_") ||
                StartsWith(line, p, "TUNING_")  || StartsWith(line, p, "PRINT_")) return;

            bool hasX = false, hasY = false, hasZ = false, hasI = false, hasJ = false, hasK = false;
            bool hasR = false, hasE = false;
            double x = 0, y = 0, z = 0, ii = 0, jj = 0, kk = 0, rr = 0, ee = 0;
            bool drill = false, ignoreMove = false;

            while (p < len)
            {
                char c = line[p];
                if (c == ';') break;
                if (c == '(')
                {
                    int close = line.IndexOf(')', p + 1);
                    p = close < 0 ? p + 1 : close + 1;
                    continue;
                }

                if (c >= 'a' && c <= 'z') c = (char)(c - 32);
                if (c < 'A' || c > 'Z') { p++; continue; }

                int q = p + 1;
                while (q < len && (line[q] == ' ' || line[q] == '\t')) q++;

                double v; int next;
                if (!TryNumber(line, q, out v, out next)) { p++; continue; }
                p = next;

                switch (c)
                {
                    case 'X': x = v; hasX = true; break;
                    case 'Y': y = v; hasY = true; break;
                    case 'Z': z = v; hasZ = true; break;
                    case 'I': ii = v; hasI = true; break;
                    case 'J': jj = v; hasJ = true; break;
                    case 'K': kk = v; hasK = true; break;
                    case 'R': rr = v; hasR = true; break;
                    case 'E': ee = v; hasE = true; break;
                    case 'F': st.Feedrate = v * (st.Units == Units.Inch ? 25.4 : 1.0); break;
                    case 'M':
                        if (v == 82) st.ExtrusionAbsolute = true;
                        else if (v == 83) st.ExtrusionAbsolute = false;
                        break;
                    case 'G':
                        ApplyG(v, st, ref drill, ref ignoreMove);
                        break;
                }
            }

            // G92 E<n> redefines the extruder position (slicers use "G92 E0").
            if (ignoreMove)
            {
                if (hasE && st.ExtrusionAbsolute) st.LastE = ee;
                return;
            }

            double s = st.Units == Units.Inch ? 25.4 : 1.0;

            if (drill)
            {
                if (hasX || hasY || hasZ)
                    Drill(hasX ? (double?)x : null, hasY ? (double?)y : null, hasZ ? (double?)z : null, st, segs);
                return;
            }

            // Extrusion bookkeeping for G0/G1 (3D printer files).
            bool extruding = false;
            if (st.MotionMode <= 1 && hasE)
            {
                if (st.ExtrusionAbsolute) { extruding = ee > st.LastE + 1e-9; st.LastE = ee; }
                else extruding = ee > 1e-9;
                if (extruding) st.SawExtrusion = true;
            }

            if (!hasX && !hasY && !hasZ) return;

            var tgt   = st.ResolveTarget(hasX ? (double?)x : null, hasY ? (double?)y : null, hasZ ? (double?)z : null);
            var from  = st.Position;
            var delta = tgt - from;
            if (delta.Length < MinMoveMm) { st.Position = tgt; return; }

            switch (st.MotionMode)
            {
                case 0:
                    AddSegment(segs, from, tgt, MoveType.Rapid, st.Feedrate);
                    break;

                case 1:
                    // In a file that extrudes, a G1 without positive extrusion is a travel move.
                    AddSegment(segs, from, tgt,
                        (st.SawExtrusion && !extruding) ? MoveType.Rapid : MoveType.Cut, st.Feedrate);
                    break;

                case 2:
                case 3:
                    if (!hasI && !hasJ && !hasK && !hasR)
                    {
                        AddSegment(segs, from, tgt, MoveType.Cut, st.Feedrate);   // malformed arc: draw straight
                        break;
                    }
                    segs.AddRange(ArcInterpolator.Expand(from, tgt,
                        hasI ? (double?)(ii * s) : null,
                        hasJ ? (double?)(jj * s) : null,
                        hasK ? (double?)(kk * s) : null,
                        hasR ? (double?)(rr * s) : null,
                        st.MotionMode == 2, st.Plane, st.Feedrate));
                    break;
            }
            st.Position = tgt;
        }

        static void ApplyG(double v, MachineState st, ref bool drill, ref bool ignoreMove)
        {
            int g = (int)v;
            bool fractional = Math.Abs(v - g) > 1e-6;

            switch (g)
            {
                case 0: case 1: case 2: case 3:
                    if (!fractional) st.MotionMode = g;
                    break;
                case 17: st.Plane = ArcPlane.XY; break;
                case 18: st.Plane = ArcPlane.XZ; break;
                case 19: st.Plane = ArcPlane.YZ; break;
                case 20: st.Units = Units.Inch;   break;
                case 21: st.Units = Units.Metric; break;
                case 90: if (!fractional) st.Absolute = true;  break;   // G90.1 = arc distance mode, ignore
                case 91: if (!fractional) st.Absolute = false; break;   // G91.1 likewise
                case 80: ignoreMove = true; break;                      // cancel canned cycle
                case 81: case 82: case 83: case 84:
                case 85: case 86: case 87: case 88: case 89:
                    drill = true; break;
                // Commands that carry axis words but are not toolpath moves.
                case 4: case 10: case 28: case 30: case 38: case 53: case 92:
                    ignoreMove = true; break;
            }
        }

        static bool StartsWith(string s, int at, string prefix)
        {
            return string.CompareOrdinal(s, at, prefix, 0, prefix.Length) == 0;
        }

        /// <summary>Parses [+-]digits[.digits] starting at i. Fast path avoids double.Parse.</summary>
        static bool TryNumber(string s, int i, out double v, out int next)
        {
            v = 0; next = i;
            int n = s.Length;
            bool neg = false;
            if (i < n && (s[i] == '-' || s[i] == '+')) { neg = s[i] == '-'; i++; }

            long ip = 0; int digits = 0, intDigits = 0;
            while (i < n && s[i] >= '0' && s[i] <= '9')
            {
                if (intDigits < 18) { ip = ip * 10 + (s[i] - '0'); intDigits++; }
                digits++; i++;
            }

            double val = ip;
            if (i < n && s[i] == '.')
            {
                i++;
                long fp = 0; int fd = 0;
                while (i < n && s[i] >= '0' && s[i] <= '9')
                {
                    if (fd < 18) { fp = fp * 10 + (s[i] - '0'); fd++; }
                    digits++; i++;
                }
                if (fd > 0) val += fp / Pow10[fd];
            }

            if (digits == 0) return false;
            v = neg ? -val : val;
            next = i;
            return true;
        }

        // ── Drilling cycles ──────────────────────────────────────────────────

        static void Drill(double? x, double? y, double? z, MachineState st, List<ToolpathSegment> segs)
        {
            var xy = st.ResolveTarget(x, y, st.Position.Z);
            var dz = z.HasValue
                ? new Vec3(xy.X, xy.Y, st.Units == Units.Inch ? z.Value * 25.4 : z.Value) : xy;
            double f = st.Feedrate;
            segs.Add(new ToolpathSegment { From = st.Position, To = xy, MoveType = MoveType.Rapid, FeedrateMmPerMin = f });
            segs.Add(new ToolpathSegment { From = xy,          To = dz, MoveType = MoveType.Cut,   FeedrateMmPerMin = f });
            segs.Add(new ToolpathSegment { From = dz,          To = xy, MoveType = MoveType.Rapid, FeedrateMmPerMin = f });
            st.Position = xy;
        }

        // ── Segment creation (with collinear merging) ────────────────────────

        void AddSegment(List<ToolpathSegment> segs, Vec3 from, Vec3 to, MoveType type, double feed)
        {
            if (MergeCollinear && segs.Count > 0)
            {
                var prev = segs[segs.Count - 1];
                if (prev.MoveType == type && prev.FeedrateMmPerMin == feed && type != MoveType.Arc &&
                    prev.To.X == from.X && prev.To.Y == from.Y && prev.To.Z == from.Z)
                {
                    double ax = prev.To.X - prev.From.X, ay = prev.To.Y - prev.From.Y, az = prev.To.Z - prev.From.Z;
                    double bx = to.X - from.X,           by = to.Y - from.Y,           bz = to.Z - from.Z;
                    double dot = ax * bx + ay * by + az * bz;
                    double cx = ay * bz - az * by, cy = az * bx - ax * bz, cz = ax * by - ay * bx;
                    double cross2 = cx * cx + cy * cy + cz * cz;
                    double lenSq  = (ax * ax + ay * ay + az * az) * (bx * bx + by * by + bz * bz);
                    // Same direction within ~0.01 degrees: extend the previous segment.
                    if (dot > 0 && cross2 <= 4e-8 * lenSq) { prev.To = to; return; }
                }
            }
            segs.Add(new ToolpathSegment { From = from, To = to, MoveType = type, FeedrateMmPerMin = feed });
        }

        // ── Layers ───────────────────────────────────────────────────────────

        /// <summary>
        /// Layers advance when a cutting/printing move rises above the current top Z.
        /// Travel moves (z-hops, safe-height retracts) never create layers; they inherit the current one.
        /// </summary>
        private static void AssignLayers(List<ToolpathSegment> segs)
        {
            if (segs.Count == 0) return;
            int layer = 0;
            bool started = false;
            double topZ = 0;
            for (int i = 0; i < segs.Count; i++)
            {
                var s = segs[i];
                if (s.MoveType != MoveType.Rapid)
                {
                    double z = Math.Max(s.From.Z, s.To.Z);
                    if (!started) { topZ = z; started = true; }
                    else if (z > topZ + LayerStepMm) { layer++; topZ = z; }
                }
                s.LayerIndex = layer;
            }
        }
    }
}
