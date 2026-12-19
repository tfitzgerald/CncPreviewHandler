using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Windows.Forms;
using CncPreviewHandler.Diagnostics;
using CncPreviewHandler.Parser;

namespace CncPreviewHandler.Shell
{
    /// <summary>
    /// Interactive 3D toolpath viewer.
    ///
    /// Performance design:
    ///  * The toolpath is rendered into a cached bitmap; mouse-move / cursor-readout repaints just blit it.
    ///  * Consecutive segments with the same pen are drawn as ONE polyline (far fewer GDI+ calls).
    ///  * While dragging, a thinned-out subset is drawn without anti-aliasing; a full-quality frame follows on release.
    ///  * Big files appear progressively (first 8,000 moves immediately, then doubling).
    /// </summary>
    sealed class ToolpathViewport : Control
    {
        // ── Data ────────────────────────────────────────────────────────────
        private readonly List<ToolpathSegment> _segs;
        private readonly int[] _shade;                        // per-segment Z-height shade level
        private readonly string _fileName, _dialect;
        private readonly bool _truncated;
        private readonly double _totalTravelMm, _cutTravelMm, _estTimeMin;
        private readonly int _layerCount;

        // Work envelope (bounding box of cutting/printing moves; rapids/parking moves are ignored)
        private float _x0, _x1, _y0, _y1, _z0, _z1;
        private float _cx, _cy, _cz, _minZ, _bbSize, _fitSize;
        private double _rangeX, _rangeY, _rangeZ;
        private bool _fitCutsOnly = true;

        // ── View state ──────────────────────────────────────────────────────
        private float _yaw = -45f, _pitch = 30f, _zoom = 1f, _panX, _panY;
        private double _pCosY, _pSinY, _pCosP, _pSinP; private float _pScale;

        private Point _lastMouse, _cursorPos;
        private bool _cursorVisible, _leftDown, _rightDown, _midDown, _panDrag;

        private bool _showRapid = true, _showAxes = true, _showBox = true, _showHelp;
        private int  _colorMode;                              // 0 = move type + height, 1 = layer, 2 = feed rate
        private byte[] _modeIdx;                              // palette index per segment (modes 1 and 2)
        private double _feedLo, _feedHi;

        // ── UI ──────────────────────────────────────────────────────────────
        private TrackBar _layerSlider; private int _layerSliderHeight;
        private int _renderBudget; private System.Windows.Forms.Timer _progressiveTimer;
        private const int InitialBudget = 8000;

        private const int ShadeLevels = 16;
        private const int PaletteSize = 32;
        private Pen[] _rapidPens, _cutPens, _arcPens, _palPens;

        private readonly Font _uiFont    = new Font("Segoe UI", 8.25f);
        private readonly Font _titleFont = new Font("Segoe UI", 9f, FontStyle.Bold);
        private readonly Font _hintFont  = new Font("Segoe UI", 10f);
        private readonly StringFormat _rightAlign =
            new StringFormat { Alignment = StringAlignment.Far, FormatFlags = StringFormatFlags.NoWrap, Trimming = StringTrimming.None };

        // ── Render cache + polyline batching ────────────────────────────────
        private Bitmap _cache; private string _cacheKey;
        private readonly PointF[] _poly = new PointF[1024]; private int _polyN; private Pen _polyPen;

        public ToolpathViewport(List<ToolpathSegment> segs, string filePath, string dialect, bool truncated)
        {
            _segs = segs;
            _fileName = string.IsNullOrEmpty(filePath) ? "" : Path.GetFileName(filePath);
            _dialect = dialect;
            _truncated = truncated;
            DoubleBuffered = true; BackColor = Color.FromArgb(20, 20, 20);
            SetStyle(ControlStyles.Selectable, true); TabStop = true;

            double tot = 0, cut = 0, mins = 0; int maxLayer = 0;
            foreach (var s in segs)
            {
                double d = (s.To - s.From).Length; tot += d;
                if (s.MoveType != MoveType.Rapid) cut += d;
                double f = s.FeedrateMmPerMin; if (f <= 0) f = (s.MoveType == MoveType.Rapid) ? 6000 : 1500;
                mins += d / f;
                if (s.LayerIndex > maxLayer) maxLayer = s.LayerIndex;
            }
            _totalTravelMm = tot; _cutTravelMm = cut; _estTimeMin = mins; _layerCount = maxLayer + 1;

            _shade = new int[segs.Count];
            ComputeEnvelope(_fitCutsOnly);
            BuildPens();

            if (_layerCount > 3 && _layerCount < 2000)
            {
                _layerSlider = new TrackBar
                {
                    Dock = DockStyle.Bottom, Minimum = 0, Maximum = _layerCount - 1,
                    Value = _layerCount - 1, Height = 32, BackColor = Color.FromArgb(35, 35, 35),
                    TickStyle = TickStyle.None, AutoSize = false,
                    LargeChange = Math.Max(1, _layerCount / 20), SmallChange = 1
                };
                _layerSlider.ValueChanged += (s, e) => Invalidate();
                _layerSliderHeight = _layerSlider.Height;
                Controls.Add(_layerSlider);
            }

            if (_segs.Count > InitialBudget)
            {
                _renderBudget = InitialBudget;
                _progressiveTimer = new System.Windows.Forms.Timer { Interval = 60 };
                _progressiveTimer.Tick += OnProgressiveTick; _progressiveTimer.Start();
            }
            else _renderBudget = _segs.Count;
        }

        // ── Setup helpers ───────────────────────────────────────────────────

        static void Exp(ref float lo, ref float hi, float a, float b)
        { if (a < lo) lo = a; if (a > hi) hi = a; if (b < lo) lo = b; if (b > hi) hi = b; }

        /// <summary>Bounding box used for framing. cutOnly ignores rapid/travel moves (printer parking, CNC safe-Z).</summary>
        void ComputeEnvelope(bool cutOnly)
        {
            float x0 = float.MaxValue, x1 = float.MinValue, y0 = float.MaxValue, y1 = float.MinValue,
                  z0 = float.MaxValue, z1 = float.MinValue;
            bool any = false;
            for (int i = 0; i < _segs.Count; i++)
            {
                var s = _segs[i];
                if (cutOnly && s.MoveType == MoveType.Rapid) continue;
                any = true;
                Exp(ref x0, ref x1, (float)s.From.X, (float)s.To.X);
                Exp(ref y0, ref y1, (float)s.From.Y, (float)s.To.Y);
                Exp(ref z0, ref z1, (float)s.From.Z, (float)s.To.Z);
            }
            if (!any && cutOnly) { ComputeEnvelope(false); return; }
            if (!any) { x0 = x1 = y0 = y1 = z0 = z1 = 0; }

            // Frame the BULK of the work: trim tiny outliers (printer priming line, a stray engraving mark)
            // by ignoring the outer 1% of path length on each side of each axis.
            if (cutOnly) TrimOutliers(0.01, ref x0, ref x1, ref y0, ref y1, ref z0, ref z1);

            _x0 = x0; _x1 = x1; _y0 = y0; _y1 = y1; _z0 = z0; _z1 = z1;
            _cx = (x0 + x1) / 2f; _cy = (y0 + y1) / 2f; _cz = (z0 + z1) / 2f; _minZ = z0;
            _rangeX = x1 - x0; _rangeY = y1 - y0; _rangeZ = z1 - z0;
            _bbSize = Math.Max((float)_rangeX, Math.Max((float)_rangeY, (float)_rangeZ));
            if (_bbSize < 0.001f) _bbSize = 1f;
            // Fit by the bounding-sphere diameter so the part stays inside the pane at ANY orbit angle.
            _fitSize = (float)Math.Sqrt(_rangeX * _rangeX + _rangeY * _rangeY + _rangeZ * _rangeZ);
            if (_fitSize < 0.001f) _fitSize = _bbSize;
            ComputeShades();
        }

        void TrimOutliers(double frac, ref float x0, ref float x1, ref float y0, ref float y1, ref float z0, ref float z1)
        {
            int n = 0;
            for (int i = 0; i < _segs.Count; i++) if (_segs[i].MoveType != MoveType.Rapid) n++;
            if (n < 50) return;

            var kx = new double[n]; var ky = new double[n]; var kz = new double[n];
            var wx = new double[n]; var wy = new double[n]; var wz = new double[n];
            double total = 0; int k = 0;
            for (int i = 0; i < _segs.Count; i++)
            {
                var s = _segs[i];
                if (s.MoveType == MoveType.Rapid) continue;
                double len = (s.To - s.From).Length + 1e-9;
                kx[k] = (s.From.X + s.To.X) * 0.5; ky[k] = (s.From.Y + s.To.Y) * 0.5; kz[k] = (s.From.Z + s.To.Z) * 0.5;
                wx[k] = wy[k] = wz[k] = len; total += len; k++;
            }
            TrimAxis(kx, wx, total, frac, ref x0, ref x1);
            TrimAxis(ky, wy, total, frac, ref y0, ref y1);
            TrimAxis(kz, wz, total, frac, ref z0, ref z1);
        }

        /// <summary>Length-weighted quantile bounds along one axis.</summary>
        static void TrimAxis(double[] key, double[] wt, double total, double frac, ref float lo, ref float hi)
        {
            Array.Sort(key, wt);
            double target = total * frac, acc = 0;
            int i = 0;
            for (; i < key.Length; i++) { acc += wt[i]; if (acc >= target) break; }
            int j = key.Length - 1; acc = 0;
            for (; j >= 0; j--) { acc += wt[j]; if (acc >= target) break; }
            if (i < key.Length && j >= 0 && i <= j) { lo = (float)key[i]; hi = (float)key[j]; }
        }

        void ComputeShades()
        {
            float rz = _rangeZ > 0.001 ? (float)_rangeZ : 1f;
            for (int i = 0; i < _segs.Count; i++)
            {
                float mz = (float)((_segs[i].From.Z + _segs[i].To.Z) * 0.5 - _minZ);
                int lvl = (int)(mz / rz * (ShadeLevels - 1));
                _shade[i] = lvl < 0 ? 0 : (lvl >= ShadeLevels ? ShadeLevels - 1 : lvl);
            }
        }

        void BuildPens()
        {
            _rapidPens = MakeShades(Color.FromArgb(70, 130, 220), 0.30f, 0.55f); // travels: dim
            _cutPens   = MakeShades(Color.FromArgb(225, 95, 40),  0.45f, 1.00f); // material: height-lit
            _arcPens   = MakeShades(Color.FromArgb(60, 185, 85),  0.45f, 1.00f);

            _palPens = new Pen[PaletteSize];                                       // blue -> red gradient
            for (int i = 0; i < PaletteSize; i++)
                _palPens[i] = new Pen(FromHsv(240.0 * (1.0 - i / (double)(PaletteSize - 1)), 0.85, 0.95), 1f);
        }

        Pen[] MakeShades(Color c, float bMin, float bMax)
        {
            var pens = new Pen[ShadeLevels];
            for (int i = 0; i < ShadeLevels; i++)
            {
                float b = bMin + (bMax - bMin) * i / (ShadeLevels - 1);
                pens[i] = new Pen(Color.FromArgb(C(c.R * b), C(c.G * b), C(c.B * b)), 1f);
            }
            return pens;
        }
        static int C(float v) { int n = (int)v; return n < 0 ? 0 : (n > 255 ? 255 : n); }

        static Color FromHsv(double h, double s, double v)
        {
            double c = v * s, hp = h / 60.0, x = c * (1 - Math.Abs(hp % 2 - 1)), m = v - c;
            double r = 0, g = 0, b = 0;
            if      (hp < 1) { r = c; g = x; }
            else if (hp < 2) { r = x; g = c; }
            else if (hp < 3) { g = c; b = x; }
            else if (hp < 4) { g = x; b = c; }
            else if (hp < 5) { r = x; b = c; }
            else             { r = c; b = x; }
            return Color.FromArgb(C((float)((r + m) * 255)), C((float)((g + m) * 255)), C((float)((b + m) * 255)));
        }

        /// <summary>Palette index per segment for the "layer" and "feed rate" colour modes.</summary>
        void BuildModeIndex()
        {
            if (_colorMode == 0) { _modeIdx = null; return; }
            if (_modeIdx == null || _modeIdx.Length != _segs.Count) _modeIdx = new byte[_segs.Count];
            int pm = PaletteSize - 1;

            if (_colorMode == 1)
            {
                int maxL = Math.Max(1, _layerCount - 1);
                for (int i = 0; i < _segs.Count; i++)
                {
                    int idx = _segs[i].LayerIndex * pm / maxL;
                    _modeIdx[i] = (byte)(idx < 0 ? 0 : (idx > pm ? pm : idx));
                }
                return;
            }

            double lo = double.MaxValue, hi = double.MinValue;
            foreach (var s in _segs)
                if (s.MoveType != MoveType.Rapid && s.FeedrateMmPerMin > 0)
                { if (s.FeedrateMmPerMin < lo) lo = s.FeedrateMmPerMin; if (s.FeedrateMmPerMin > hi) hi = s.FeedrateMmPerMin; }
            if (hi <= lo) { lo = hi = 0; }
            _feedLo = lo; _feedHi = hi;
            for (int i = 0; i < _segs.Count; i++)
            {
                double f = _segs[i].FeedrateMmPerMin;
                int idx = (hi > lo && f > 0) ? (int)((f - lo) / (hi - lo) * pm) : 0;
                _modeIdx[i] = (byte)(idx < 0 ? 0 : (idx > pm ? pm : idx));
            }
        }

        private void OnProgressiveTick(object sender, EventArgs e)
        {
            _renderBudget = Math.Min(_segs.Count, _renderBudget * 2);
            if (_renderBudget >= _segs.Count) { _progressiveTimer.Stop(); _progressiveTimer.Dispose(); _progressiveTimer = null; }
            Invalidate();
        }

        // ── Projection ──────────────────────────────────────────────────────

        int DrawHeight { get { return Math.Max(1, Height - _layerSliderHeight); } }

        void UpdateProjection(float w, float h)
        {
            double yr = _yaw * Math.PI / 180.0, pr = _pitch * Math.PI / 180.0;
            _pCosY = Math.Cos(yr); _pSinY = Math.Sin(yr);
            _pCosP = Math.Cos(pr); _pSinP = Math.Sin(pr);
            _pScale = _zoom * Math.Min(w, h) * 0.92f / _fitSize;
        }

        PointF ProjF(Vec3 p)
        {
            double x = p.X - _cx, y = p.Y - _cy, z = p.Z - _cz;
            double x1 = x * _pCosY - y * _pSinY;
            double y1 = x * _pSinY + y * _pCosY;
            double y2 = y1 * _pCosP - z * _pSinP;
            return new PointF(Width / 2f + _panX + (float)(x1 * _pScale),
                              DrawHeight / 2f + _panY - (float)(y2 * _pScale));
        }

        bool TryUnproj(PointF screen, out double wx, out double wy, out double wz)
        {
            wx = wy = wz = 0;
            try
            {
                int h = DrawHeight;
                float sc = _zoom * Math.Min(Width, h) * 0.92f / _fitSize;
                if (sc < 1e-6f) return false;
                double x2 = (screen.X - Width / 2.0 - _panX) / sc;
                double y2 = -(screen.Y - h / 2.0 - _panY) / sc;
                double pr = _pitch * Math.PI / 180.0, cp = Math.Cos(pr);
                if (Math.Abs(cp) < 1e-6) return false;
                double y1 = y2 / cp, x1 = x2;
                double yr = _yaw * Math.PI / 180.0, cyy = Math.Cos(yr), syy = Math.Sin(yr);
                wx = x1 * cyy + y1 * syy + _cx; wy = -x1 * syy + y1 * cyy + _cy; wz = _cz;
                return true;
            }
            catch { return false; }
        }

        // ── Painting ────────────────────────────────────────────────────────

        protected override void OnPaintBackground(PaintEventArgs e) { /* the cached bitmap covers the view */ }

        protected override void OnPaint(PaintEventArgs e)
        {
            try
            {
                var g = e.Graphics;
                int w = Width, h = DrawHeight;
                if (w < 2 || h < 2) return;
                UpdateProjection(w, h);

                int currentLayer = _layerSlider != null ? _layerSlider.Value : int.MaxValue;
                bool dragging = _leftDown || _rightDown || _midDown;
                int budget = dragging ? _segs.Count : _renderBudget;
                int stride = dragging ? Math.Max(1, _segs.Count / 30000) : 1;
                bool aa = !dragging && _segs.Count <= 200000;

                string key = string.Join("|", new[] {
                    w.ToString(), h.ToString(), _yaw.ToString("F2"), _pitch.ToString("F2"), _zoom.ToString("F4"),
                    _panX.ToString("F1"), _panY.ToString("F1"), currentLayer.ToString(), budget.ToString(),
                    stride.ToString(), aa ? "1" : "0", _showRapid ? "1" : "0", _showBox ? "1" : "0",
                    _colorMode.ToString(), _fitCutsOnly ? "1" : "0" });

                if (_cache == null || _cache.Width != w || _cache.Height != h || key != _cacheKey)
                {
                    if (_cache == null || _cache.Width != w || _cache.Height != h)
                    {
                        if (_cache != null) _cache.Dispose();
                        _cache = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
                    }
                    using (var cg = Graphics.FromImage(_cache))
                    {
                        cg.Clear(BackColor);
                        RenderToolpath(cg, w, h, budget, stride, currentLayer, aa);
                    }
                    _cacheKey = key;
                }
                g.DrawImageUnscaled(_cache, 0, 0);

                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;
                DrawInfoPanel(g, currentLayer);
                DrawLegend(g);
                DrawHints(g);
                if (_showAxes) DrawAxes(g);
                DrawCursorReadout(g);
                DrawProgressiveBadge(g, budget);
                if (_showHelp) DrawHelp(g);
            }
            catch (Exception ex) { Diag.Error("OnPaint failed", ex); }
        }

        /// <summary>Draws the toolpath (and bounding box) into g. Called only when the view actually changed.</summary>
        void RenderToolpath(Graphics g, int w, int h, int budget, int stride, int currentLayer, bool aa)
        {
            g.SmoothingMode = aa ? SmoothingMode.AntiAlias : SmoothingMode.None;
            if (_colorMode != 0 && (_modeIdx == null || _modeIdx.Length != _segs.Count)) BuildModeIndex();

            if (_showBox) DrawBox(g);

            int drawn = 0;
            _polyN = 0; _polyPen = null;
            PointF lastTo = new PointF(); double lx = double.NaN, ly = 0, lz = 0;

            for (int i = 0; i < _segs.Count; i++)
            {
                if (drawn >= budget) break;
                if (stride > 1 && (i % stride) != 0) continue;
                var s = _segs[i];
                if (s.LayerIndex > currentLayer) continue;
                if (!_showRapid && s.MoveType == MoveType.Rapid) continue;

                // Reuse the previous end point's projection when the path is continuous.
                PointF p1;
                if (s.From.X == lx && s.From.Y == ly && s.From.Z == lz) p1 = lastTo; else p1 = ProjF(s.From);
                PointF p2 = ProjF(s.To);
                lastTo = p2; lx = s.To.X; ly = s.To.Y; lz = s.To.Z;

                drawn++;
                if (p1.X < -50 && p2.X < -50) continue;
                if (p1.X > w + 50 && p2.X > w + 50) continue;
                if (p1.Y < -50 && p2.Y < -50) continue;
                if (p1.Y > h + 50 && p2.Y > h + 50) continue;

                Pen pen;
                if (s.MoveType == MoveType.Rapid) pen = _rapidPens[_shade[i]];
                else if (_colorMode != 0 && _modeIdx != null) pen = _palPens[_modeIdx[i]];
                else pen = s.MoveType == MoveType.Arc ? _arcPens[_shade[i]] : _cutPens[_shade[i]];

                AddLine(g, pen, p1, p2);
            }
            FlushPoly(g);
        }

        /// <summary>Appends a line to the current polyline if it continues it with the same pen; otherwise flushes and starts anew.</summary>
        void AddLine(Graphics g, Pen pen, PointF a, PointF b)
        {
            if (_polyN > 0 && ReferenceEquals(pen, _polyPen) && _polyN < _poly.Length &&
                Math.Abs(_poly[_polyN - 1].X - a.X) < 0.01f && Math.Abs(_poly[_polyN - 1].Y - a.Y) < 0.01f)
            {
                _poly[_polyN++] = b;
                return;
            }
            FlushPoly(g);
            _polyPen = pen; _poly[0] = a; _poly[1] = b; _polyN = 2;
        }

        void FlushPoly(Graphics g)
        {
            if (_polyN >= 2)
            {
                try
                {
                    var pts = new PointF[_polyN];
                    Array.Copy(_poly, pts, _polyN);
                    g.DrawLines(_polyPen, pts);
                }
                catch { /* absurd coordinates at extreme zoom: skip this run */ }
            }
            _polyN = 0;
        }

        void DrawBox(Graphics g)
        {
            var c = new Vec3[8];
            for (int i = 0; i < 8; i++)
                c[i] = new Vec3((i & 1) != 0 ? _x1 : _x0, (i & 2) != 0 ? _y1 : _y0, (i & 4) != 0 ? _z1 : _z0);
            try
            {
                using (var pen = new Pen(Color.FromArgb(70, 150, 150, 150), 1f))
                    for (int i = 0; i < 8; i++)
                        for (int bit = 1; bit <= 4; bit <<= 1)
                            if ((i & bit) == 0) g.DrawLine(pen, ProjF(c[i]), ProjF(c[i | bit]));
            }
            catch { }
        }

        void DrawAxes(Graphics g)
        {
            int ox = Width - 58, oy = DrawHeight - 78;
            const float len = 28f;
            var dirs = new[] {
                new Vec3(1, 0, 0), new Vec3(0, 1, 0), new Vec3(0, 0, 1) };
            var cols = new[] { Color.FromArgb(235, 90, 90), Color.FromArgb(110, 215, 110), Color.FromArgb(100, 150, 255) };
            var names = new[] { "X", "Y", "Z" };
            for (int i = 0; i < 3; i++)
            {
                double x1 = dirs[i].X * _pCosY - dirs[i].Y * _pSinY;
                double y1 = dirs[i].X * _pSinY + dirs[i].Y * _pCosY;
                double y2 = y1 * _pCosP - dirs[i].Z * _pSinP;
                float ex = ox + (float)(x1 * len), ey = oy - (float)(y2 * len);
                using (var pen = new Pen(cols[i], 2f)) g.DrawLine(pen, ox, oy, ex, ey);
                using (var br = new SolidBrush(cols[i])) g.DrawString(names[i], _uiFont, br, ex + 2, ey - 7);
            }
        }

        void DrawInfoPanel(Graphics g, int currentLayer)
        {
            int x = 10, y = 10;
            using (var pri = new SolidBrush(Color.FromArgb(235, 235, 235)))
            using (var sec = new SolidBrush(Color.FromArgb(160, 160, 160)))
            {
                if (!string.IsNullOrEmpty(_fileName)) { g.DrawString(_fileName, _titleFont, pri, x, y); y += 18; }
                if (!string.IsNullOrEmpty(_dialect))  { g.DrawString(_dialect, _uiFont, sec, x, y); y += 14; }
                g.DrawString("Size: " + _rangeX.ToString("F1") + " × " + _rangeY.ToString("F1") + " × " +
                             _rangeZ.ToString("F1") + " mm", _uiFont, sec, x, y); y += 14;
                g.DrawString(_segs.Count.ToString("N0") + " moves · " + (_totalTravelMm / 1000).ToString("F2") +
                             " m total · " + (_cutTravelMm / 1000).ToString("F2") + " m cut", _uiFont, sec, x, y); y += 14;
                g.DrawString("Est time: " + FormatTime(_estTimeMin), _uiFont, sec, x, y); y += 14;
                if (_truncated)
                    using (var warn = new SolidBrush(Color.FromArgb(255, 160, 60)))
                    { g.DrawString("Large file: showing the first " + _segs.Count.ToString("N0") + " moves", _uiFont, warn, x, y); y += 14; }
                if (_layerSlider != null && currentLayer < _layerCount - 1)
                    using (var hi = new SolidBrush(Color.FromArgb(255, 200, 0)))
                        g.DrawString("Showing layer " + (currentLayer + 1) + " / " + _layerCount, _titleFont, hi, x, y);
            }
        }

        static string FormatTime(double m)
        {
            if (m < 1) return ((int)(m * 60)) + " s";
            if (m < 60) return ((int)m) + " m " + ((int)((m - (int)m) * 60)).ToString("D2") + " s";
            int h = (int)(m / 60), mm = (int)(m - h * 60); return h + " h " + mm.ToString("D2") + " m";
        }

        void DrawLegend(Graphics g)
        {
            int x = 10, y = DrawHeight - 66;
            if (_colorMode == 0)
            {
                Sw(g, x, y,      Color.FromArgb(70, 130, 220), "Rapid / travel");
                Sw(g, x, y + 22, Color.FromArgb(225, 95, 40),  "Cut / print – shaded by height");
                Sw(g, x, y + 44, Color.FromArgb(60, 185, 85),  "Arc (G2/G3)");
                return;
            }

            string title, lo, hi;
            if (_colorMode == 1) { title = "Colour: layer"; lo = "1"; hi = _layerCount.ToString(); }
            else { title = "Colour: feed rate (mm/min)"; lo = _feedLo.ToString("F0"); hi = _feedHi.ToString("F0"); }
            g.DrawString(title, _uiFont, Brushes.Silver, x, y);
            for (int i = 0; i < PaletteSize; i++)
                using (var b = new SolidBrush(_palPens[i].Color)) g.FillRectangle(b, x + i * 5, y + 20, 5, 10);
            g.DrawString(lo, _uiFont, Brushes.Silver, x, y + 32);
            var sz = g.MeasureString(hi, _uiFont);
            g.DrawString(hi, _uiFont, Brushes.Silver, x + PaletteSize * 5 - sz.Width + 4, y + 32);
        }

        void Sw(Graphics g, int x, int y, Color c, string t)
        {
            using (var b = new SolidBrush(c)) g.FillRectangle(b, x, y + 6, 14, 3);
            g.DrawString(t, _uiFont, Brushes.Silver, x + 20, y);
        }

        void DrawHints(Graphics g)
        {
            string l1 = "drag=orbit  R-drag=pan  scroll=zoom  2×click=reset";
            string l2 = "[1–6] views  [F] fit  [C] colour  [R] rapids  [H] help";
            g.DrawString(l1, _hintFont, Brushes.DimGray, new RectangleF(0, 8, Width - 14, 26), _rightAlign);
            g.DrawString(l2, _hintFont, Brushes.DimGray, new RectangleF(0, 34, Width - 14, 26), _rightAlign);
        }

        void DrawHelp(Graphics g)
        {
            string[] lines = {
                "Keyboard & mouse",
                "",
                "Mouse    drag = orbit    right / middle drag, or Shift+drag = pan",
                "         wheel = zoom to cursor    double-click = reset view",
                "Views    1 top   2 front   3 right   4 left   5 iso   6 reset   F fit",
                "Show     R rapids/travel   C colour mode   G box   X axes   B fit cuts / all",
                "Layers   PageUp / PageDown = ±1 (Ctrl = ±10)   End = all layers",
                "Move     arrows = orbit   Shift+arrows = pan   + / − = zoom",
                "         H = close this help"
            };
            float width = 0, height = 0;
            foreach (var l in lines) { var s = g.MeasureString(l, _uiFont); width = Math.Max(width, s.Width); height += 15; }
            float x = (Width - width) / 2f - 12, y = (DrawHeight - height) / 2f - 10;
            using (var bg = new SolidBrush(Color.FromArgb(225, 12, 12, 12)))
            using (var border = new Pen(Color.FromArgb(120, 140, 140, 140)))
            {
                g.FillRectangle(bg, x, y, width + 24, height + 20);
                g.DrawRectangle(border, x, y, width + 24, height + 20);
            }
            float ty = y + 10;
            for (int i = 0; i < lines.Length; i++)
            {
                g.DrawString(lines[i], i == 0 ? _titleFont : _uiFont, Brushes.Gainsboro, x + 12, ty);
                ty += 15;
            }
        }

        void DrawCursorReadout(Graphics g)
        {
            if (!_cursorVisible) return;
            if (_cursorPos.Y >= DrawHeight) return;
            double wx, wy, wz;
            if (!TryUnproj(_cursorPos, out wx, out wy, out wz)) return;
            string txt = "X " + wx.ToString("F2").PadLeft(8) + "   Y " + wy.ToString("F2").PadLeft(8) +
                         "   Z " + wz.ToString("F2").PadLeft(8);
            var sz = g.MeasureString(txt, _uiFont);
            using (var bg = new SolidBrush(Color.FromArgb(180, 0, 0, 0)))
                g.FillRectangle(bg, Width - sz.Width - 14, DrawHeight - sz.Height - 12, sz.Width + 8, sz.Height + 4);
            g.DrawString(txt, _uiFont, Brushes.Silver, Width - sz.Width - 10, DrawHeight - sz.Height - 10);
        }

        void DrawProgressiveBadge(Graphics g, int budget)
        {
            if (_progressiveTimer == null) return;
            string txt = "Refining… " + (budget * 100L / Math.Max(1, _segs.Count)) + "%";
            var sz = g.MeasureString(txt, _uiFont);
            g.DrawString(txt, _uiFont, Brushes.DarkGray, Width - sz.Width - 10, DrawHeight - sz.Height - 32);
        }

        // ── Mouse ───────────────────────────────────────────────────────────

        protected override void OnMouseEnter(EventArgs e) { Focus(); _cursorVisible = true; base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { _cursorVisible = false; Invalidate(); base.OnMouseLeave(e); }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            _lastMouse = e.Location;
            _leftDown  = e.Button == MouseButtons.Left;
            _rightDown = e.Button == MouseButtons.Right;
            _midDown   = e.Button == MouseButtons.Middle;
            _panDrag   = _rightDown || _midDown || (_leftDown && (ModifierKeys & Keys.Shift) != 0);
            Capture = true; Focus();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            _cursorPos = e.Location; _cursorVisible = true;
            if (_leftDown || _rightDown || _midDown)
            {
                int dx = e.X - _lastMouse.X, dy = e.Y - _lastMouse.Y; _lastMouse = e.Location;
                if (_panDrag) { _panX += dx; _panY += dy; }
                else { _yaw += dx * 0.5f; _pitch = Cl(_pitch + dy * 0.5f, -89f, 89f); }
            }
            Invalidate();
        }

        protected override void OnMouseUp(MouseEventArgs e)
        { _leftDown = _rightDown = _midDown = _panDrag = false; Capture = false; Invalidate(); }

        protected override void OnMouseDoubleClick(MouseEventArgs e) { ResetView(); }

        protected override void WndProc(ref Message m)
        {
            const int WM_MOUSEWHEEL = 0x020A;
            if (m.Msg == WM_MOUSEWHEEL)
            {
                int delta = (short)((m.WParam.ToInt64() >> 16) & 0xFFFF);
                long lp = m.LParam.ToInt64();
                var client = PointToClient(new Point((short)(lp & 0xFFFF), (short)((lp >> 16) & 0xFFFF)));
                ZoomAt(client, (float)Math.Pow(1.15, delta / 120.0));
                return;
            }
            base.WndProc(ref m);
        }

        /// <summary>Zooms by factor while keeping the point under the cursor fixed on screen.</summary>
        void ZoomAt(Point cursor, float factor)
        {
            float newZoom = Cl(_zoom * factor, 0.01f, 500f);
            float ratio = newZoom / _zoom;
            float px = cursor.X - Width / 2f, py = cursor.Y - DrawHeight / 2f;
            _panX = px - (px - _panX) * ratio;
            _panY = py - (py - _panY) * ratio;
            _zoom = newZoom;
            Invalidate();
        }

        // ── Keyboard ────────────────────────────────────────────────────────

        protected override bool IsInputKey(Keys k)
        {
            switch (k & Keys.KeyCode)
            {
                case Keys.D1: case Keys.D2: case Keys.D3: case Keys.D4: case Keys.D5: case Keys.D6:
                case Keys.NumPad1: case Keys.NumPad2: case Keys.NumPad3:
                case Keys.NumPad4: case Keys.NumPad5: case Keys.NumPad6:
                case Keys.Left: case Keys.Right: case Keys.Up: case Keys.Down:
                case Keys.PageUp: case Keys.PageDown: case Keys.Home: case Keys.End:
                case Keys.Add: case Keys.Subtract: case Keys.Oemplus: case Keys.OemMinus:
                case Keys.F: case Keys.R: case Keys.C: case Keys.G: case Keys.X: case Keys.H: case Keys.B:
                    return true;
            }
            return base.IsInputKey(k);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            base.OnKeyDown(e);
            switch (e.KeyCode)
            {
                case Keys.D1: case Keys.NumPad1: SetView(0, 0); break;
                case Keys.D2: case Keys.NumPad2: SetView(0, -89); break;
                case Keys.D3: case Keys.NumPad3: SetView(-90, -89); break;
                case Keys.D4: case Keys.NumPad4: SetView(90, -89); break;
                case Keys.D5: case Keys.NumPad5: SetView(-45, 30); break;
                case Keys.D6: case Keys.NumPad6: ResetView(); break;

                case Keys.F: case Keys.Home: _zoom = 1f; _panX = 0f; _panY = 0f; Invalidate(); break;

                case Keys.R: _showRapid = !_showRapid; Invalidate(); break;
                case Keys.G: _showBox   = !_showBox;   Invalidate(); break;
                case Keys.X: _showAxes  = !_showAxes;  Invalidate(); break;
                case Keys.H: _showHelp  = !_showHelp;  Invalidate(); break;
                case Keys.C: _colorMode = (_colorMode + 1) % 3; BuildModeIndex(); Invalidate(); break;
                case Keys.B:
                    _fitCutsOnly = !_fitCutsOnly; ComputeEnvelope(_fitCutsOnly);
                    _zoom = 1f; _panX = 0f; _panY = 0f; Invalidate(); break;

                case Keys.Left:  if (e.Shift) _panX += 40; else _yaw -= 5f; Invalidate(); break;
                case Keys.Right: if (e.Shift) _panX -= 40; else _yaw += 5f; Invalidate(); break;
                case Keys.Up:    if (e.Shift) _panY += 40; else _pitch = Cl(_pitch - 5f, -89f, 89f); Invalidate(); break;
                case Keys.Down:  if (e.Shift) _panY -= 40; else _pitch = Cl(_pitch + 5f, -89f, 89f); Invalidate(); break;

                case Keys.Add: case Keys.Oemplus:      ZoomAt(new Point(Width / 2, DrawHeight / 2), 1.15f); break;
                case Keys.Subtract: case Keys.OemMinus: ZoomAt(new Point(Width / 2, DrawHeight / 2), 1f / 1.15f); break;

                case Keys.PageUp:   StepLayer(e.Control ? 10 : 1); break;
                case Keys.PageDown: StepLayer(e.Control ? -10 : -1); break;
                case Keys.End:
                    if (_layerSlider != null) _layerSlider.Value = _layerSlider.Maximum;
                    break;

                default: return;
            }
            e.Handled = true;
        }

        void StepLayer(int delta)
        {
            if (_layerSlider == null) return;
            int v = _layerSlider.Value + delta;
            _layerSlider.Value = v < _layerSlider.Minimum ? _layerSlider.Minimum
                               : (v > _layerSlider.Maximum ? _layerSlider.Maximum : v);
        }

        void SetView(float yaw, float pitch) { _yaw = yaw; _pitch = pitch; Invalidate(); }
        void ResetView() { _yaw = -45f; _pitch = 30f; _zoom = 1f; _panX = 0f; _panY = 0f; Invalidate(); }
        static float Cl(float v, float lo, float hi) { return v < lo ? lo : v > hi ? hi : v; }

        protected override void Dispose(bool d)
        {
            if (d)
            {
                DisposePens(_rapidPens); DisposePens(_cutPens); DisposePens(_arcPens); DisposePens(_palPens);
                _uiFont.Dispose(); _titleFont.Dispose(); _hintFont.Dispose(); _rightAlign.Dispose();
                if (_cache != null) { _cache.Dispose(); _cache = null; }
                if (_progressiveTimer != null) { _progressiveTimer.Dispose(); _progressiveTimer = null; }
            }
            base.Dispose(d);
        }

        static void DisposePens(Pen[] pens)
        { if (pens != null) foreach (var p in pens) if (p != null) p.Dispose(); }
    }
}
