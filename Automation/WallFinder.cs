// ============================================================================
// WALL FINDER  (used by the "Create" tool)
// ----------------------------------------------------------------------------
// Pure 2D geometry - no Revit API in here, so it can be tested on its own.
// Works in any length unit: pass how many drawing units make one inch
// (Revit internal feet -> 1/12, a DWG drawn in inches -> 1).
//
//   1. Lines from EVERY layer you allow are pooled, so a wall whose two faces
//      sit on different layers (wall layer + layer 0, etc.) is still found.
//   2. Hatch / tile patterns (4+ equally spaced parallel lines) are ignored.
//   3. Two parallel lines 2.5"-14" apart that overlap become a wall
//      candidate. A single line between them (glazing line, finish line) is
//      allowed, so storefront drawn with 3 lines becomes one wall.
//   4. Candidates are accepted best-first (common thickness, long overlap);
//      a line can only be the face of one wall.
//   5. Walls are grouped into plans (drawings on the sheet are far apart).
//      The plan with the most blocks (furniture / equipment) inside it is the
//      furniture plan - or you give the area yourself.
//   6. Rare thicknesses (equipment, counters) are dropped unless you list the
//      thickness yourself; collinear pieces are merged and wall ends are
//      extended so corners and T-junctions meet on the centre lines.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Linq;

namespace App
{
    public class CadSeg
    {
        public double X0, Y0, X1, Y1;
        public string Layer;
        public CadSeg(double x0, double y0, double x1, double y1, string layer)
        { X0 = x0; Y0 = y0; X1 = x1; Y1 = y1; Layer = layer; }
        public double Len { get { return Math.Sqrt((X1 - X0) * (X1 - X0) + (Y1 - Y0) * (Y1 - Y0)); } }
    }

    public class FoundWall
    {
        public double X0, Y0, X1, Y1;
        public double Thickness;      // drawing units
        public int Plan = -1;
        public FoundWall(double x0, double y0, double x1, double y1, double t)
        { X0 = x0; Y0 = y0; X1 = x1; Y1 = y1; Thickness = t; }
        public double Len { get { return Math.Sqrt((X1 - X0) * (X1 - X0) + (Y1 - Y0) * (Y1 - Y0)); } }
    }

    public class FoundPlan
    {
        public int Index;
        public double MinX, MinY, MaxX, MaxY;
        public int Blocks;            // block instances (furniture, equipment, doors) inside
        public double WallLength;
        public List<FoundWall> Walls = new List<FoundWall>();
    }

    public class WallFinderResult
    {
        public List<FoundPlan> Plans = new List<FoundPlan>();
        public FoundPlan Chosen;
        public List<FoundWall> Walls = new List<FoundWall>();     // final walls of the chosen plan / area
        public List<double> ThicknessesIn = new List<double>();   // thicknesses used (inches)
    }

    public class WallFinder
    {
        // ---- settings (inches; converted with UnitsPerInch) --------------
        public double MinThicknessIn = 3.5;      // thinner pairs are glazing / equipment (unless you list them)
        public double MaxThicknessIn = 14.0;
        public double MinOverlapIn = 2.0;
        public double PlanGapIn = 60.0;          // walls closer than this belong to the same plan
        public double MinPlanWallLengthIn = 240; // smaller clusters are not plans (title block bits, etc.)
        public double MinFreeWallIn = 36;        // free-standing pieces shorter than this are dropped
        public double RareShare = 0.04;         // auto thickness: drop thicknesses under 4% of wall length
        private readonly double u;               // drawing units per inch

        public WallFinder(double unitsPerInch) { u = unitsPerInch; }

        // ---- internal line record ----------------------------------------
        private class L
        {
            public int Id;
            public double X0, Y0, Ux, Uy, Len, Ang;
            public bool Hatch;
            public List<double[]> Used = new List<double[]>();   // consumed [t0,t1] stretches
            public List<P> Partners = new List<P>();
        }
        private class P { public L B; public double Sd, Lo, Hi; }   // signed offset, overlap on A
        private class Cand { public L A, B; public double T, Lo, Hi, Score; public List<L> Between = new List<L>(); }

        // ==================================================================
        // Main entry
        //   region      : null = auto-detect the furniture plan, else {minX,minY,maxX,maxY}
        //   allowedIn   : null/empty = auto thicknesses, else only these (inches)
        // ==================================================================
        public WallFinderResult Find(List<CadSeg> segs, List<double[]> blockPoints, double[] region, List<double> allowedIn)
        {
            WallFinderResult res = new WallFinderResult();
            double minT = MinThicknessIn * u, maxT = MaxThicknessIn * u;
            bool fixedT = allowedIn != null && allowedIn.Count > 0;
            if (fixedT)
            {
                minT = Math.Min(minT, allowedIn.Min() * u - 0.3 * u);
                maxT = Math.Max(maxT, allowedIn.Max() * u + 0.3 * u);
            }

            // ---- 1. Lines (inside the region, if given) ------------------
            List<L> lines = new List<L>();
            foreach (CadSeg s in segs)
            {
                double len = s.Len;
                if (len < 1.0 * u) continue;
                if (region != null && !SegInBox(s, region, maxT)) continue;
                double ux = (s.X1 - s.X0) / len, uy = (s.Y1 - s.Y0) / len;
                if (uy < -1e-9 || (Math.Abs(uy) <= 1e-9 && ux < 0)) { ux = -ux; uy = -uy; }  // direction in [0,180)
                bool fromStart = ux * (s.X1 - s.X0) + uy * (s.Y1 - s.Y0) >= 0;
                double x0 = fromStart ? s.X0 : s.X1;
                double y0 = fromStart ? s.Y0 : s.Y1;
                double ang = Math.Atan2(uy, ux) * 180.0 / Math.PI;
                if (ang < 0) ang = 0;
                if (ang >= 180) ang = 179.999;
                lines.Add(new L { Id = lines.Count, X0 = x0, Y0 = y0, Ux = ux, Uy = uy, Len = len, Ang = ang });
            }

            // ---- 2. Parallel partners within max thickness ---------------
            Dictionary<int, List<L>> bins = new Dictionary<int, List<L>>();
            foreach (L l in lines)
            {
                int b = (int)Math.Floor(l.Ang * 2);        // 0.5 deg bins
                List<L> lst; if (!bins.TryGetValue(b, out lst)) bins[b] = lst = new List<L>();
                lst.Add(l);
            }
            foreach (L a in lines)
            {
                int b = (int)Math.Floor(a.Ang * 2);
                foreach (int nb in new[] { (b + 359) % 360, b, (b + 1) % 360 }.Distinct())
                {
                    List<L> lst; if (!bins.TryGetValue(nb, out lst)) continue;
                    foreach (L c in lst)
                    {
                        if (c == a) continue;
                        if (Math.Abs(a.Ux * c.Uy - a.Uy * c.Ux) > 0.0087) continue;      // 0.5 deg
                        double mx = c.X0 + c.Ux * c.Len / 2 - a.X0, my = c.Y0 + c.Uy * c.Len / 2 - a.Y0;
                        double sd = -mx * a.Uy + my * a.Ux;
                        if (Math.Abs(sd) > maxT + 0.01 * u || Math.Abs(sd) < 0.05 * u) continue;
                        double t0 = (c.X0 - a.X0) * a.Ux + (c.Y0 - a.Y0) * a.Uy;
                        double t1 = t0 + c.Len * (a.Ux * c.Ux + a.Uy * c.Uy);
                        double lo = Math.Max(0, Math.Min(t0, t1)), hi = Math.Min(a.Len, Math.Max(t0, t1));
                        if (hi - lo < 0.01 * u) continue;
                        a.Partners.Add(new P { B = c, Sd = sd, Lo = lo, Hi = hi });
                    }
                }
            }

            // ---- 3. Hatch / tile patterns --------------------------------
            foreach (L a in lines) a.Hatch = IsHatch(a);

            // ---- 4. Wall candidates --------------------------------------
            List<Cand> cands = new List<Cand>();
            foreach (L a in lines)
            {
                if (a.Hatch) continue;
                foreach (P p in a.Partners)
                {
                    if (p.B.Id < a.Id || p.B.Hatch) continue;
                    double t = Math.Abs(p.Sd);
                    if (t < minT - 0.01 * u) continue;
                    if (p.Hi - p.Lo < Math.Min(MinOverlapIn * u, 0.9 * Math.Min(a.Len, p.B.Len))) continue;
                    List<L> between = a.Partners.Where(o => o != p && !o.B.Hatch && Math.Sign(o.Sd) == Math.Sign(p.Sd)
                                                         && Math.Abs(o.Sd) < t - 0.05 * u
                                                         && Math.Min(o.Hi, p.Hi) - Math.Max(o.Lo, p.Lo) > 0.5 * (p.Hi - p.Lo))
                                                .Select(o => o.B).ToList();
                    if (between.Count > 1) continue;
                    cands.Add(new Cand { A = a, B = p.B, T = t, Lo = p.Lo, Hi = p.Hi, Between = between });
                }
            }

            // ---- 5. Best-first acceptance ----------------------------------
            Dictionary<double, double> hist = new Dictionary<double, double>();
            foreach (Cand c in cands)
            {
                double k = RoundIn(c.T);
                double v; hist.TryGetValue(k, out v); hist[k] = v + (c.Hi - c.Lo);
            }
            double histTotal = Math.Max(1e-9, hist.Values.Sum());
            foreach (Cand c in cands)
            {
                double share = hist[RoundIn(c.T)] / histTotal;
                c.Score = (c.Hi - c.Lo) * (0.15 + share) * (c.Between.Count == 0 ? 1.0 : 0.9);
                if (fixedT && !allowedIn.Any(w => Math.Abs(w * u - c.T) <= 0.3 * u)) c.Score *= 0.01;
            }
            List<FoundWall> walls = new List<FoundWall>();
            foreach (Cand c in cands.OrderByDescending(c => c.Score))
            {
                double bLo, bHi; Project(c.A, c.Lo, c.Hi, c.B, out bLo, out bHi);
                if (UsedShare(c.A, c.Lo, c.Hi) > 0.5 || UsedShare(c.B, bLo, bHi) > 0.5) continue;
                c.A.Used.Add(new[] { c.Lo, c.Hi });
                c.B.Used.Add(new[] { bLo, bHi });
                foreach (L m in c.Between) { double mLo, mHi; Project(c.A, c.Lo, c.Hi, m, out mLo, out mHi); m.Used.Add(new[] { mLo, mHi }); }
                double sd = Offset(c.A, c.B) / 2;
                double nx = -c.A.Uy, ny = c.A.Ux;
                walls.Add(new FoundWall(c.A.X0 + c.A.Ux * c.Lo + nx * sd, c.A.Y0 + c.A.Uy * c.Lo + ny * sd,
                                        c.A.X0 + c.A.Ux * c.Hi + nx * sd, c.A.Y0 + c.A.Uy * c.Hi + ny * sd, c.T));
            }
            walls = MergeCollinear(walls, 0.5 * u);

            // ---- 6. Plans ---------------------------------------------------
            if (region == null)
            {
                res.Plans = Cluster(walls, blockPoints);
                res.Chosen = res.Plans.OrderByDescending(p => p.Blocks).ThenByDescending(p => p.WallLength).FirstOrDefault();
                if (res.Chosen == null) return res;
                walls = res.Chosen.Walls;
            }
            else
            {
                walls = walls.Where(w => InBox((w.X0 + w.X1) / 2, (w.Y0 + w.Y1) / 2, region, 0)).ToList();
            }

            // ---- 7. Thickness filter ---------------------------------------
            List<double> keep;
            if (fixedT) keep = allowedIn.Select(w => w * u).ToList();
            else
            {
                double total = Math.Max(1e-9, walls.Sum(w => w.Len));
                keep = walls.GroupBy(w => RoundIn(w.Thickness)).Where(g => g.Sum(w => w.Len) / total >= RareShare)
                            .Select(g => g.Key).ToList();
            }
            walls = walls.Where(w => keep.Any(k => Math.Abs(k - w.Thickness) <= 0.3 * u)).ToList();
            foreach (FoundWall w in walls) w.Thickness = keep.OrderBy(k => Math.Abs(k - w.Thickness)).First();

            // ---- 8. Clean up: inside other walls, T-gaps, corners ----------
            walls = RemoveInsideOthers(walls);
            walls = BridgeJunctionGaps(walls);
            HealEnds(walls);
            walls = MergeCollinear(walls, 0.5 * u);
            walls = RemoveInsideOthers(walls).Where(w => w.Len >= 2.0 * u).ToList();
            // short pieces touching no other wall are equipment / casework outlines
            walls = walls.Where(w => w.Len >= MinFreeWallIn * u || Touches(w, walls)).ToList();

            res.Walls = walls;
            res.ThicknessesIn = walls.Select(w => Math.Round(w.Thickness / u * 8) / 8).Distinct().OrderBy(x => x).ToList();
            return res;
        }

        // ==================================================================
        // Helpers
        // ==================================================================
        private double RoundIn(double t) { return Math.Round(t / u * 4) / 4 * u; }   // nearest 1/4"

        // 4+ equally spaced parallel lines over the same stretch = hatch
        private bool IsHatch(L a)
        {
            // an offset counts when the lines at that offset cover most of this line
            // (a long wall line next to a few short equipment lines is not a hatch)
            List<double> offs = a.Partners.GroupBy(p => Math.Round(p.Sd / (0.0625 * u)))
                                          .Where(g => g.Sum(p => p.Hi - p.Lo) > 0.6 * a.Len)
                                          .Select(g => g.First().Sd).ToList();
            foreach (double s in offs)
            {
                double g = Math.Abs(s);
                if (g < 0.5 * u) continue;
                double tol = 0.1 * u;
                Func<double, bool> has = v => offs.Any(o => Math.Abs(o - v) <= tol);
                double sg = Math.Sign(s);
                if (has(sg * 2 * g) && (has(-sg * g) || has(sg * 3 * g))) return true;
            }
            return false;
        }

        private static double Offset(L a, L b)
        {
            return -(b.X0 - a.X0) * a.Uy + (b.Y0 - a.Y0) * a.Ux;
        }

        private static void Project(L a, double lo, double hi, L b, out double bLo, out double bHi)
        {
            double px0 = a.X0 + a.Ux * lo, py0 = a.Y0 + a.Uy * lo, px1 = a.X0 + a.Ux * hi, py1 = a.Y0 + a.Uy * hi;
            double s0 = (px0 - b.X0) * b.Ux + (py0 - b.Y0) * b.Uy, s1 = (px1 - b.X0) * b.Ux + (py1 - b.Y0) * b.Uy;
            bLo = Math.Max(0, Math.Min(s0, s1)); bHi = Math.Min(b.Len, Math.Max(s0, s1));
        }

        private static double UsedShare(L l, double lo, double hi)
        {
            if (hi - lo <= 1e-9) return 1;
            // union of used stretches clipped to [lo,hi]
            List<double[]> iv = l.Used.Select(r => new[] { Math.Max(lo, r[0]), Math.Min(hi, r[1]) })
                                      .Where(r => r[1] > r[0]).OrderBy(r => r[0]).ToList();
            double covered = 0, cur0 = double.NaN, cur1 = double.NaN;
            foreach (double[] r in iv)
            {
                if (double.IsNaN(cur0)) { cur0 = r[0]; cur1 = r[1]; continue; }
                if (r[0] <= cur1) cur1 = Math.Max(cur1, r[1]);
                else { covered += cur1 - cur0; cur0 = r[0]; cur1 = r[1]; }
            }
            if (!double.IsNaN(cur0)) covered += cur1 - cur0;
            return covered / (hi - lo);
        }

        private static bool InBox(double x, double y, double[] b, double pad)
        {
            return x >= b[0] - pad && x <= b[2] + pad && y >= b[1] - pad && y <= b[3] + pad;
        }

        private static bool SegInBox(CadSeg s, double[] b, double pad)
        {
            return Math.Max(s.X0, s.X1) >= b[0] - pad && Math.Min(s.X0, s.X1) <= b[2] + pad &&
                   Math.Max(s.Y0, s.Y1) >= b[1] - pad && Math.Min(s.Y0, s.Y1) <= b[3] + pad;
        }

        // ---- plans: walls within PlanGap of each other -----------------------
        private List<FoundPlan> Cluster(List<FoundWall> walls, List<double[]> blockPoints)
        {
            int n = walls.Count;
            int[] par = Enumerable.Range(0, n).ToArray();
            Func<int, int> find = null;
            find = k => par[k] == k ? k : (par[k] = find(par[k]));
            double gap = PlanGapIn * u;
            // sort by minX so we can stop early
            int[] order = Enumerable.Range(0, n).OrderBy(k => Math.Min(walls[k].X0, walls[k].X1)).ToArray();
            for (int ii = 0; ii < n; ii++)
            {
                FoundWall a = walls[order[ii]];
                double aMaxX = Math.Max(a.X0, a.X1);
                for (int jj = ii + 1; jj < n; jj++)
                {
                    FoundWall b = walls[order[jj]];
                    if (Math.Min(b.X0, b.X1) > aMaxX + gap) break;
                    if (SegDist(a, b) <= gap) par[find(order[ii])] = find(order[jj]);
                }
            }
            List<FoundPlan> plans = new List<FoundPlan>();
            foreach (IGrouping<int, int> g in Enumerable.Range(0, n).GroupBy(k => find(k)))
            {
                List<FoundWall> ws = g.Select(k => walls[k]).ToList();
                double len = ws.Sum(w => w.Len);
                if (len < MinPlanWallLengthIn * u) continue;
                FoundPlan p = new FoundPlan
                {
                    MinX = ws.Min(w => Math.Min(w.X0, w.X1)), MaxX = ws.Max(w => Math.Max(w.X0, w.X1)),
                    MinY = ws.Min(w => Math.Min(w.Y0, w.Y1)), MaxY = ws.Max(w => Math.Max(w.Y0, w.Y1)),
                    WallLength = len, Walls = ws
                };
                double[] box = { p.MinX, p.MinY, p.MaxX, p.MaxY };
                p.Blocks = blockPoints == null ? 0 : blockPoints.Count(q => InBox(q[0], q[1], box, 0));
                plans.Add(p);
            }
            plans = plans.OrderByDescending(p => p.MaxY).ThenBy(p => p.MinX).ToList();   // top-left first
            for (int i = 0; i < plans.Count; i++) { plans[i].Index = i + 1; foreach (FoundWall w in plans[i].Walls) w.Plan = i + 1; }
            return plans;
        }

        private static double SegDist(FoundWall a, FoundWall b)
        {
            return Math.Min(Math.Min(PtSeg(a.X0, a.Y0, b), PtSeg(a.X1, a.Y1, b)),
                            Math.Min(PtSeg(b.X0, b.Y0, a), PtSeg(b.X1, b.Y1, a)));
        }

        private static double PtSeg(double x, double y, FoundWall w)
        {
            double dx = w.X1 - w.X0, dy = w.Y1 - w.Y0, l2 = dx * dx + dy * dy;
            double t = l2 < 1e-12 ? 0 : Math.Max(0, Math.Min(1, ((x - w.X0) * dx + (y - w.Y0) * dy) / l2));
            double px = w.X0 + t * dx - x, py = w.Y0 + t * dy - y;
            return Math.Sqrt(px * px + py * py);
        }

        // ---- merge collinear pieces of the same thickness ---------------------
        private List<FoundWall> MergeCollinear(List<FoundWall> walls, double maxGap)
        {
            List<FoundWall> ws = new List<FoundWall>(walls);
            bool merged = true;
            while (merged)
            {
                merged = false;
                for (int i = 0; i < ws.Count && !merged; i++)
                    for (int j = i + 1; j < ws.Count && !merged; j++)
                    {
                        FoundWall m = TryMerge(ws[i], ws[j], maxGap);
                        if (m == null) continue;
                        ws[i] = m; ws.RemoveAt(j); merged = true;
                    }
            }
            return ws;
        }

        private FoundWall TryMerge(FoundWall p, FoundWall q, double maxGap)
        {
            if (Math.Abs(p.Thickness - q.Thickness) > 0.3 * u) return null;
            double l = p.Len; if (l < 1e-9) return null;
            double ux = (p.X1 - p.X0) / l, uy = (p.Y1 - p.Y0) / l;
            double tol = 0.25 * u;
            if (Math.Abs(-(q.X0 - p.X0) * uy + (q.Y0 - p.Y0) * ux) > tol) return null;
            if (Math.Abs(-(q.X1 - p.X0) * uy + (q.Y1 - p.Y0) * ux) > tol) return null;
            double s0 = (q.X0 - p.X0) * ux + (q.Y0 - p.Y0) * uy, s1 = (q.X1 - p.X0) * ux + (q.Y1 - p.Y0) * uy;
            double lo = Math.Min(s0, s1), hi = Math.Max(s0, s1);
            if (lo > l + maxGap || hi < -maxGap) return null;
            double a0 = Math.Min(0, lo), a1 = Math.Max(l, hi);
            FoundWall r = new FoundWall(p.X0 + ux * a0, p.Y0 + uy * a0, p.X0 + ux * a1, p.Y0 + uy * a1,
                                        p.Len >= q.Len ? p.Thickness : q.Thickness);
            r.Plan = p.Plan;
            return r;
        }

        // ---- a wall lying completely inside another wall's band is a duplicate -
        private List<FoundWall> RemoveInsideOthers(List<FoundWall> walls)
        {
            List<FoundWall> keep = new List<FoundWall>();
            foreach (FoundWall w in walls)
            {
                bool inside = walls.Any(o => o != w && o.Len >= w.Len && o.Thickness >= w.Thickness - 0.3 * u &&
                                              InBand(o, w.X0, w.Y0, 0.25 * u) && InBand(o, w.X1, w.Y1, 0.25 * u) &&
                                              !(o.Len == w.Len && walls.IndexOf(o) > walls.IndexOf(w)));
                if (!inside) keep.Add(w);
            }
            return keep;
        }

        private bool Touches(FoundWall w, List<FoundWall> walls)
        {
            return walls.Any(o => o != w && (InBand(o, w.X0, w.Y0, 1.0 * u) || InBand(o, w.X1, w.Y1, 1.0 * u) ||
                                             InBand(w, o.X0, o.Y0, 1.0 * u) || InBand(w, o.X1, o.Y1, 1.0 * u)));
        }

        private static bool InBand(FoundWall o, double x, double y, double pad)
        {
            double l = o.Len; if (l < 1e-9) return false;
            double ux = (o.X1 - o.X0) / l, uy = (o.Y1 - o.Y0) / l;
            double s = (x - o.X0) * ux + (y - o.Y0) * uy, d = Math.Abs(-(x - o.X0) * uy + (y - o.Y0) * ux);
            return s >= -pad && s <= l + pad && d <= o.Thickness / 2 + pad;
        }

        // ---- join collinear pieces split by a crossing wall (T / + junction) ----
        private List<FoundWall> BridgeJunctionGaps(List<FoundWall> walls)
        {
            List<FoundWall> ws = new List<FoundWall>(walls);
            bool merged = true;
            while (merged)
            {
                merged = false;
                for (int i = 0; i < ws.Count && !merged; i++)
                    for (int j = i + 1; j < ws.Count && !merged; j++)
                    {
                        FoundWall p = ws[i], q = ws[j];
                        double gx0, gy0, gx1, gy1;
                        if (!GapBetween(p, q, out gx0, out gy0, out gx1, out gy1)) continue;
                        double gap = Math.Sqrt((gx1 - gx0) * (gx1 - gx0) + (gy1 - gy0) * (gy1 - gy0));
                        if (gap > MaxThicknessIn * u + 1.0 * u) continue;
                        double mx = (gx0 + gx1) / 2, my = (gy0 + gy1) / 2;
                        // a non-parallel wall must pass through (or end in) the gap
                        bool crossed = ws.Any(o => o != p && o != q && !Parallel(o, p) && InBand(o, mx, my, 1.0 * u + gap / 2));
                        if (!crossed) continue;
                        FoundWall m = TryMerge(p, q, gap + 0.01 * u);
                        if (m == null) continue;
                        ws[i] = m; ws.RemoveAt(j); merged = true;
                    }
            }
            return ws;
        }

        private bool GapBetween(FoundWall p, FoundWall q, out double gx0, out double gy0, out double gx1, out double gy1)
        {
            gx0 = gy0 = gx1 = gy1 = 0;
            if (Math.Abs(p.Thickness - q.Thickness) > 0.3 * u || !Parallel(p, q)) return false;
            double l = p.Len; double ux = (p.X1 - p.X0) / l, uy = (p.Y1 - p.Y0) / l;
            if (Math.Abs(-(q.X0 - p.X0) * uy + (q.Y0 - p.Y0) * ux) > 0.25 * u) return false;
            double s0 = (q.X0 - p.X0) * ux + (q.Y0 - p.Y0) * uy, s1 = (q.X1 - p.X0) * ux + (q.Y1 - p.Y0) * uy;
            double lo = Math.Min(s0, s1), hi = Math.Max(s0, s1);
            double a, b;
            if (lo > l) { a = l; b = lo; }
            else if (hi < 0) { a = hi; b = 0; }
            else return false;
            gx0 = p.X0 + ux * a; gy0 = p.Y0 + uy * a; gx1 = p.X0 + ux * b; gy1 = p.Y0 + uy * b;
            return true;
        }

        private static bool Parallel(FoundWall a, FoundWall b)
        {
            double la = a.Len, lb = b.Len;
            if (la < 1e-9 || lb < 1e-9) return true;
            double cross = ((a.X1 - a.X0) * (b.Y1 - b.Y0) - (a.Y1 - a.Y0) * (b.X1 - b.X0)) / (la * lb);
            return Math.Abs(cross) < 0.0175;   // 1 deg
        }

        // ---- extend / trim wall ends to the centre line of the wall they meet --
        private void HealEnds(List<FoundWall> walls)
        {
            foreach (FoundWall w in walls)
            {
                for (int end = 0; end < 2; end++)
                {
                    double ex = end == 0 ? w.X0 : w.X1, ey = end == 0 ? w.Y0 : w.Y1;
                    double ox = end == 0 ? w.X1 : w.X0, oy = end == 0 ? w.Y1 : w.Y0;
                    double l = w.Len; if (l < 1e-9) continue;
                    double dx = (ex - ox) / l, dy = (ey - oy) / l;            // pointing out of this end
                    double bestMove = double.MaxValue; double bx = 0, by = 0;
                    foreach (FoundWall o in walls)
                    {
                        if (o == w || Parallel(o, w)) continue;
                        double ol = o.Len; double oux = (o.X1 - o.X0) / ol, ouy = (o.Y1 - o.Y0) / ol;
                        // intersection of the two centre lines
                        double den = dx * ouy - dy * oux;
                        if (Math.Abs(den) < 1e-9) continue;
                        double t = ((o.X0 - ex) * ouy - (o.Y0 - ey) * oux) / den;   // along this wall from the end
                        double ix = ex + dx * t, iy = ey + dy * t;
                        double reach = o.Thickness / 2 + w.Thickness / 2 + 1.0 * u;
                        if (t > reach || t < -(o.Thickness / 2 + 0.5 * u)) continue;     // too far out / too far back
                        if (t < 0 && -t >= l - 1.0 * u) continue;                         // would swallow the wall
                        double s = (ix - o.X0) * oux + (iy - o.Y0) * ouy;
                        double slack = w.Thickness / 2 + 1.0 * u;
                        if (s < -slack || s > ol + slack) continue;                       // misses the other wall
                        if (Math.Abs(t) < Math.Abs(bestMove)) { bestMove = t; bx = ix; by = iy; }
                    }
                    if (bestMove == double.MaxValue) continue;
                    if (end == 0) { w.X0 = bx; w.Y0 = by; } else { w.X1 = bx; w.Y1 = by; }
                }
            }
            // second pass: an L corner where the OTHER wall stopped short also needs that wall extended -
            // handled because every wall runs the same loop above.
        }
    }
}
