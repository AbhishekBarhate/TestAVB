// ============================================================================
// AUTO WALL DIMENSION
// ----------------------------------------------------------------------------
// One click on an open floor plan -> places wall dimensions automatically:
//
//   1. EXTERIOR (all 4 sides, outside the building)
//      - Chain string : every segment along the exterior wall line -
//                       wall pieces, door/window jambs, curtain wall edges,
//                       gaps, and clear spaces between walls that meet it.
//                       Wall thicknesses are skipped (in-to-in).
//      - Overall string: further out, inside face to inside face.
//   2. INTERIOR WALLS FACING AN OPEN AREA
//      - Walls with a small room on one side and an open area (dining)
//        on the other: in-to-in, across corridor gaps, on the open side.
//        Skipped when the same sizes are already given elsewhere.
//      - Walls that only butt end-to-end (change of wall type / finish)
//        are treated as one wall - no dimension at that joint.
//      - Exterior doors: door Width (family reference planes) is part
//        of the chain, e.g. ... | 1'-1" | 3'-0" | 1'-1" | ...
//   3. INTERIOR DOORS / WINDOWS
//      - Far wall -> far jamb -> near jamb (locating dim + door width).
//        The short stub to the near wall is not dimensioned. Several
//        openings in one wall get the full string.
//   4. INTERIOR ROOMS
//      - In-to-in width and depth of small enclosed rooms (temporary rooms
//        are created to find them and then rolled back).
//
// No repeats: a string is skipped when every segment of it is already
// shown by an earlier dimension between the same walls.
//
// Re-running deletes this tool's previous dimensions (tagged with
// Extensible Storage) and re-creates them. Manual dimensions are untouched.
//
// MODIFIES THE MODEL: creates Dimension elements in the active view only.
// Limitations: straight walls parallel to the view's X/Y only.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.ExtensibleStorage;
using Autodesk.Revit.UI;

namespace App
{
    [Transaction(TransactionMode.Manual)]
    public class AutoWallDimensionCommand : IExternalCommand
    {
        // ------------------------------------------------------------------
        // SETTINGS - tweak here
        // Offsets are PAPER distances (mm on the printed sheet), multiplied
        // by the view scale, so they look the same at any scale.
        // ------------------------------------------------------------------
        private const double ChainOffsetMm = 10.0;         // chain string, from wall face
        private const double OverallOffsetMm = 18.0;       // overall string, from outer wall face
        private const double OpeningOffsetMm = 6.0;        // interior door/window string, from wall face
        private const double MaxInteriorRoomAreaM2 = 37.0; // bigger rooms (~400 sf) = "open area"

        // Geometry tolerances (Revit internal units = decimal feet)
        private const double Tol = 0.005;            // ~1.5 mm  same coordinate
        private const double TouchTol = 0.25;        // ~76 mm   wall "touches" another wall
        private const double MinSpan = 0.02;         // ~6 mm    merge references closer than this
        private const double MinWallLength = 0.3;    // ~90 mm   ignore smaller wall stubs
        private const double ExposedRatio = 0.5;     // exterior if >= 50% of its length has nothing beyond it
        private const double MaxRunGap = 20.0;       // ~6 m     exterior walls on one line merge across gaps (doors)
        private const double InteriorRunGap = 8.0;   // ~2.4 m   interior walls on one line merge across gaps (corridors)
        private const double MinOpenWallLength = 3.0;// ~900 mm  shortest interior wall that gets an open-side string
        private const double DoorGapTol = 4.5;       // ~1.4 m   wall pieces this close on one line = same wall line
        private const double MinStub = 0.5;         // ~150 mm  door-to-wall-end stubs shorter than this are ignored
        private const double CurtainEndTol = 0.5;    // ~150 mm  mullion/panel face counts as curtain wall end
        private const double OpenSideProbe = 2.0;    // ~600 mm  probe distance to test "open side"
        private const double ParallelTol = 0.999;    // cos(~2.5 deg)
        private const double SqFtPerSqM = 10.7639104;

        private static readonly Guid SchemaGuid = new Guid("6C1E9A52-3B7D-4F0E-9A21-5D8C7B4E2F11");
        private const string MarkerValue = "AutoWallDim";

        // Job kinds (for the report)
        private const int KChain = 0, KOverall = 1, KOpenSide = 2, KOpening = 3, KRoom = 4;
        private static readonly string[] KindNames =
        {
            "Exterior chain dimensions:   ",
            "Exterior overall dimensions: ",
            "Interior wall chains:        ",
            "Interior door/window dims:   ",
            "Interior room dimensions:    "
        };

        // ------------------------------------------------------------------
        // State
        // ------------------------------------------------------------------
        private Document _doc;
        private View _view;
        private XYZ _right, _up;     // view axes ("U" = right, "V" = up)
        private double _z;           // level elevation
        private double _cutZ;        // view cut plane elevation
        private DimensionType _dimType;
        private Schema _schema;
        private readonly HashSet<string> _done = new HashSet<string>();
        private readonly List<Seg> _segs = new List<Seg>();
        private Dictionary<ElementId, WallInfo> _wallById = new Dictionary<ElementId, WallInfo>();
        private readonly int[] _count = new int[5];
        private int _failed;

        // ------------------------------------------------------------------
        // Data holders
        // ------------------------------------------------------------------
        private class FaceRef
        {
            public Reference Ref;
            public double Coord;
            public ElementId WallId;
            public string Key;
            public bool CurtainEnd;
        }

        private class WallInfo
        {
            public Wall Wall;
            public ElementId Id;
            public bool AlongU;
            public bool IsCurtain;
            public double MinU = double.MaxValue, MaxU = double.MinValue;
            public double MinV = double.MaxValue, MaxV = double.MinValue;
            public List<FaceRef> Faces = new List<FaceRef>();     // long side faces (coord across the wall)
            public List<FaceRef> EndFaces = new List<FaceRef>();  // ends + jambs (coord along the wall)
        }

        private class OpeningInfo
        {
            public ElementId HostId;
            public XYZ Facing;
            public FamilyInstance Inst;
            public bool IsDoor;
        }

        private class Pt   // one reference on a dimension string
        {
            public double Coord;
            public Reference Ref;
            public string Key;
            public HashSet<ElementId> Owners = new HashSet<ElementId>(); // perpendicular wall it belongs to
            public HashSet<ElementId> Src = new HashSet<ElementId>();    // wall(s) whose face this is
        }

        private class Seg  // one dimensioned segment, to stop repeats
        {
            public bool A;
            public double C1, C2;
            public HashSet<ElementId> S1, S2;
        }

        private class Run  // collinear walls treated as one line
        {
            public List<WallInfo> Walls = new List<WallInfo>();
            public double Min, Max;        // along the run
            public double LoN, HiN;        // across the run
            public double Outer, Inner;    // exterior runs only
        }

        private class Job
        {
            public List<Pt> Pts;
            public Line Line;
            public int Kind;
            public bool A;       // string runs along the view's U axis
            public bool Force;   // create even if same refs already dimensioned
        }

        // ==================================================================
        // ENTRY POINT
        // ==================================================================
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                UIDocument uidoc = commandData.Application.ActiveUIDocument;
                _doc = uidoc.Document;
                _view = _doc.ActiveView;

                ViewPlan plan = _view as ViewPlan;
                if (plan == null || (_view.ViewType != ViewType.FloorPlan && _view.ViewType != ViewType.EngineeringPlan))
                {
                    TaskDialog.Show("Auto Dimension", "Please open a floor plan view and run the tool again.");
                    return Result.Cancelled;
                }

                _right = _view.RightDirection.Normalize();
                _up = _view.UpDirection.Normalize();
                Level level = plan.GenLevel;
                _z = level != null ? level.ProjectElevation : 0.0;
                _cutZ = GetCutPlaneZ(plan, level);

                Phase phase = null;
                Parameter phaseParam = _view.get_Parameter(BuiltInParameter.VIEW_PHASE);
                if (phaseParam != null) phase = _doc.GetElement(phaseParam.AsElementId()) as Phase;

                _dimType = GetLinearDimType();
                if (_dimType == null)
                {
                    TaskDialog.Show("Auto Dimension", "No linear dimension type found in this project.");
                    return Result.Failed;
                }

                // ---- Walls in this view -----------------------------------
                List<WallInfo> walls = new List<WallInfo>();
                int skippedWalls = 0;
                foreach (Wall w in new FilteredElementCollector(_doc, _view.Id).OfClass(typeof(Wall)).Cast<Wall>())
                {
                    WallInfo wi = BuildWallInfo(w);
                    if (wi == null) { skippedWalls++; continue; }
                    walls.Add(wi);
                }
                if (walls.Count == 0)
                {
                    TaskDialog.Show("Auto Dimension", "No straight, orthogonal walls found in this view.");
                    return Result.Cancelled;
                }
                Dictionary<ElementId, WallInfo> wallById = walls.ToDictionary(w => w.Id, w => w);
                _wallById = wallById;

                // ---- Doors / windows (only to know host wall + facing side)
                List<OpeningInfo> openings = new List<OpeningInfo>();
                ElementMulticategoryFilter doorWin = new ElementMulticategoryFilter(
                    new List<BuiltInCategory> { BuiltInCategory.OST_Doors, BuiltInCategory.OST_Windows });
                foreach (FamilyInstance fi in new FilteredElementCollector(_doc, _view.Id)
                             .OfClass(typeof(FamilyInstance)).WherePasses(doorWin).Cast<FamilyInstance>())
                {
                    Wall host = fi.Host as Wall;
                    if (host == null || !wallById.ContainsKey(host.Id)) continue;
                    openings.Add(new OpeningInfo
                    {
                        HostId = host.Id, Facing = fi.FacingOrientation, Inst = fi,
                        IsDoor = fi.Category != null && fi.Category.Id.Value == (long)BuiltInCategory.OST_Doors
                    });
                }
                // Curtain wall door panels (storefront doors) are panels, not hosted instances
                HashSet<ElementId> seen = new HashSet<ElementId>(openings.Select(o => o.Inst.Id));
                foreach (WallInfo cw in walls.Where(w => w.IsCurtain && w.Wall.CurtainGrid != null))
                {
                    foreach (ElementId pid in cw.Wall.CurtainGrid.GetPanelIds())
                    {
                        FamilyInstance pf = _doc.GetElement(pid) as FamilyInstance;
                        if (pf == null || seen.Contains(pf.Id) || pf.Category == null ||
                            pf.Category.Id.Value != (long)BuiltInCategory.OST_Doors) continue;
                        seen.Add(pf.Id);
                        openings.Add(new OpeningInfo { HostId = cw.Id, Facing = pf.FacingOrientation, Inst = pf, IsDoor = true });
                    }
                }

                // ---- Plan + create -----------------------------------------
                int deleted;
                using (Transaction t = new Transaction(_doc, "Auto Wall Dimensions"))
                {
                    t.Start();
                    FailureHandlingOptions fho = t.GetFailureHandlingOptions();
                    fho.SetFailuresPreprocessor(new WarningSwallower());
                    t.SetFailureHandlingOptions(fho);

                    _schema = GetOrCreateSchema();
                    deleted = DeleteOldDimensions();

                    List<Job> jobs = new List<Job>();
                    HashSet<ElementId> exteriorIds = new HashSet<ElementId>();
                    HashSet<ElementId> handledIds = new HashSet<ElementId>();

                    // Exterior: top, bottom, left, right
                    PlanExteriorSide(true, +1, walls, openings, jobs, exteriorIds);
                    PlanExteriorSide(true, -1, walls, openings, jobs, exteriorIds);
                    PlanExteriorSide(false, -1, walls, openings, jobs, exteriorIds);
                    PlanExteriorSide(false, +1, walls, openings, jobs, exteriorIds);

                    // Room-dependent planning: temporary rooms, then roll back
                    using (SubTransaction st = new SubTransaction(_doc))
                    {
                        st.Start();
                        if (level != null)
                        {
                            try
                            {
                                if (phase != null) _doc.Create.NewRooms2(level, phase);
                                else _doc.Create.NewRooms2(level);
                                _doc.Regenerate();
                            }
                            catch { /* no enclosed loops */ }
                        }

                        // Walls with a door/window are dimensioned by the door rule, not the open-area rule
                        HashSet<ElementId> openingHosts = new HashSet<ElementId>(openings.Select(o => o.HostId));
                        PlanOpenSideChains(walls, exteriorIds, openingHosts, handledIds, phase, jobs);
                        PlanOpeningStrings(walls, wallById, openings, exteriorIds, handledIds, jobs);
                        PlanRoomStrings(level, phase, walls, jobs);

                        st.RollBack();
                    }

                    // Create in priority order (exterior first, rooms last)
                    foreach (Job j in jobs.OrderBy(x => x.Kind)) CreateJob(j);

                    t.Commit();
                }

                // ---- Report ----------------------------------------------
                string report = "";
                for (int k = 0; k < KindNames.Length; k++) report += KindNames[k] + _count[k] + "\n";
                report += "Old auto-dimensions removed: " + deleted;
                if (skippedWalls > 0) report += "\n\nWalls skipped (curved / angled / too short): " + skippedWalls;
                if (_failed > 0) report += "\nDimensions Revit refused to create: " + _failed;
                TaskDialog.Show("Auto Dimension", report);
                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Auto Dimension - Error", ex.ToString());
                message = ex.Message;
                return Result.Failed;
            }
        }

        // ==================================================================
        // WALL READING
        // ==================================================================
        private WallInfo BuildWallInfo(Wall w)
        {
            LocationCurve lc = w.Location as LocationCurve;
            if (lc == null) return null;
            Line line = lc.Curve as Line;
            if (line == null || line.Length < MinWallLength) return null;

            XYZ d = line.Direction;
            bool alongU;
            if (Math.Abs(d.DotProduct(_right)) >= ParallelTol) alongU = true;
            else if (Math.Abs(d.DotProduct(_up)) >= ParallelTol) alongU = false;
            else return null;

            WallInfo wi = new WallInfo
            {
                Wall = w,
                Id = w.Id,
                AlongU = alongU,
                IsCurtain = w.WallType != null && w.WallType.Kind == WallKind.Curtain
            };

            XYZ alongAxis = alongU ? _right : _up;
            XYZ acrossAxis = alongU ? _up : _right;

            // ---- Extents ---------------------------------------------------
            bool gotExtents = false;
            if (!wi.IsCurtain)
            {
                GeometryElement ge = w.get_Geometry(new Options { DetailLevel = ViewDetailLevel.Coarse });
                if (ge != null) AccumulateExtents(ge, wi, ref gotExtents);
            }
            if (!gotExtents)
            {
                // Location line +/- half thickness (curtain walls always use this)
                double half = Math.Max(w.Width, 0.05) / 2.0;
                XYZ p0 = line.GetEndPoint(0), p1 = line.GetEndPoint(1);
                double a0 = p0.DotProduct(alongAxis), a1 = p1.DotProduct(alongAxis);
                double c = (p0.DotProduct(acrossAxis) + p1.DotProduct(acrossAxis)) / 2;
                SetRange(wi, alongU, Math.Min(a0, a1), Math.Max(a0, a1));
                SetRange(wi, !alongU, c - half, c + half);
            }

            // ---- Long side faces (for strings crossing this wall) ----------
            if (!wi.IsCurtain)
            {
                foreach (ShellLayerType side in new[] { ShellLayerType.Exterior, ShellLayerType.Interior })
                {
                    IList<Reference> refs;
                    try { refs = HostObjectUtils.GetSideFaces(w, side); }
                    catch { continue; }
                    foreach (Reference r in refs)
                    {
                        PlanarFace pf = w.GetGeometryObjectFromReference(r) as PlanarFace;
                        if (pf == null) continue;
                        if (Math.Abs(pf.FaceNormal.DotProduct(acrossAxis)) < ParallelTol) continue;
                        wi.Faces.Add(new FaceRef
                        {
                            Ref = r,
                            Coord = pf.Origin.DotProduct(acrossAxis),
                            WallId = w.Id,
                            Key = StableKey(r, w.Id, 0)
                        });
                    }
                }
            }

            // ---- End faces + door/window jambs (for strings along this wall)
            Options refOpt = new Options { ComputeReferences = true, DetailLevel = ViewDetailLevel.Fine };
            if (!wi.IsCurtain)
            {
                CollectAxisFaces(w.get_Geometry(refOpt), alongAxis, Transform.Identity, w.Id, wi.EndFaces);
            }
            else
            {
                // Curtain wall: its two ends, taken from border mullion / panel faces
                CurtainGrid cg = w.CurtainGrid;
                if (cg != null)
                {
                    double lo = Lo(wi, alongU), hi = Hi(wi, alongU);
                    List<FaceRef> cand = new List<FaceRef>();
                    foreach (ElementId id in cg.GetMullionIds().Concat(cg.GetPanelIds()))
                    {
                        Element e = _doc.GetElement(id);
                        if (e == null) continue;
                        CollectAxisFaces(e.get_Geometry(refOpt), alongAxis, Transform.Identity, w.Id, cand);
                    }
                    FaceRef loF = cand.Where(f => Math.Abs(f.Coord - lo) < CurtainEndTol)
                                      .OrderBy(f => Math.Abs(f.Coord - lo)).FirstOrDefault();
                    FaceRef hiF = cand.Where(f => Math.Abs(f.Coord - hi) < CurtainEndTol)
                                      .OrderBy(f => Math.Abs(f.Coord - hi)).FirstOrDefault();
                    if (loF != null) { loF.CurtainEnd = true; wi.EndFaces.Add(loF); }
                    if (hiF != null && hiF != loF) { hiF.CurtainEnd = true; wi.EndFaces.Add(hiF); }
                }
            }
            return wi;
        }

        // Planar faces whose normal is parallel to 'axis' and which are cut by the view's cut plane
        private void CollectAxisFaces(GeometryElement ge, XYZ axis, Transform tf, ElementId owner, List<FaceRef> outList)
        {
            if (ge == null) return;
            foreach (GeometryObject go in ge)
            {
                Solid s = go as Solid;
                if (s != null && s.Faces.Size > 0)
                {
                    foreach (Face f in s.Faces)
                    {
                        PlanarFace pf = f as PlanarFace;
                        if (pf == null || pf.Reference == null) continue;
                        XYZ nrm = tf.OfVector(pf.FaceNormal);
                        if (Math.Abs(nrm.DotProduct(axis)) < ParallelTol) continue;

                        double zMin = double.MaxValue, zMax = double.MinValue;
                        foreach (EdgeArray loop in pf.EdgeLoops)
                            foreach (Edge e in loop)
                                foreach (XYZ p in e.Tessellate())
                                {
                                    double z = tf.OfPoint(p).Z;
                                    zMin = Math.Min(zMin, z); zMax = Math.Max(zMax, z);
                                }
                        if (_cutZ < zMin - Tol || _cutZ > zMax + Tol) continue;   // not visible in plan

                        double coord = tf.OfPoint(pf.Origin).DotProduct(axis);
                        outList.Add(new FaceRef
                        {
                            Ref = pf.Reference,
                            Coord = coord,
                            WallId = owner,
                            Key = StableKey(pf.Reference, owner, coord)
                        });
                    }
                    continue;
                }
                GeometryInstance gi = go as GeometryInstance;
                if (gi != null)
                    CollectAxisFaces(gi.GetSymbolGeometry(), axis, tf.Multiply(gi.Transform), owner, outList);
            }
        }

        private void AccumulateExtents(GeometryElement ge, WallInfo wi, ref bool any)
        {
            foreach (GeometryObject go in ge)
            {
                Solid s = go as Solid;
                if (s != null && s.Edges.Size > 0)
                {
                    foreach (Edge edge in s.Edges)
                        foreach (XYZ p in edge.Tessellate())
                        {
                            double u = p.DotProduct(_right), v = p.DotProduct(_up);
                            wi.MinU = Math.Min(wi.MinU, u); wi.MaxU = Math.Max(wi.MaxU, u);
                            wi.MinV = Math.Min(wi.MinV, v); wi.MaxV = Math.Max(wi.MaxV, v);
                            any = true;
                        }
                    continue;
                }
                GeometryInstance gi = go as GeometryInstance;
                if (gi != null) AccumulateExtents(gi.GetInstanceGeometry(), wi, ref any);
            }
        }

        private static void SetRange(WallInfo w, bool axisU, double lo, double hi)
        {
            if (axisU) { w.MinU = lo; w.MaxU = hi; } else { w.MinV = lo; w.MaxV = hi; }
        }
        private static double Lo(WallInfo w, bool axisU) { return axisU ? w.MinU : w.MinV; }
        private static double Hi(WallInfo w, bool axisU) { return axisU ? w.MaxU : w.MaxV; }

        // ==================================================================
        // 1. EXTERIOR
        // runAlongU = true -> top (+1) / bottom (-1); false -> right (+1) / left (-1)
        // ==================================================================
        private void PlanExteriorSide(bool runAlongU, int sign, List<WallInfo> walls, List<OpeningInfo> openings,
                                      List<Job> jobs, HashSet<ElementId> exteriorIds)
        {
            bool a = runAlongU, n = !runAlongU;
            List<WallInfo> cands = walls.Where(w => w.AlongU == runAlongU).ToList();

            // A wall is exterior on this side if most of its length has nothing beyond it
            List<WallInfo> ext = new List<WallInfo>();
            foreach (WallInfo w in cands)
            {
                List<double[]> covers = new List<double[]>();
                foreach (WallInfo c in cands)
                {
                    if (c == w) continue;
                    bool beyond = sign > 0 ? Lo(c, n) >= Hi(w, n) - Tol : Hi(c, n) <= Lo(w, n) + Tol;
                    if (!beyond) continue;
                    double s = Math.Max(Lo(c, a), Lo(w, a)), e = Math.Min(Hi(c, a), Hi(w, a));
                    if (e > s) covers.Add(new[] { s, e });
                }
                double len = Hi(w, a) - Lo(w, a);
                if (len - UnionLength(covers) >= ExposedRatio * len) ext.Add(w);
            }

            // Merge exterior walls on the same line (also across door gaps)
            List<Run> runs = new List<Run>();
            foreach (WallInfo w in ext.OrderBy(x => Lo(x, a)))
            {
                double outer = sign > 0 ? Hi(w, n) : Lo(w, n);
                double inner = sign > 0 ? Lo(w, n) : Hi(w, n);
                Run run = runs.FirstOrDefault(r =>
                    Lo(w, n) <= r.HiN + CurtainEndTol && Hi(w, n) >= r.LoN - CurtainEndTol &&
                    Lo(w, a) <= r.Max + MaxRunGap);
                if (run == null)
                {
                    run = new Run { Min = Lo(w, a), Max = Hi(w, a), LoN = Lo(w, n), HiN = Hi(w, n), Outer = outer, Inner = inner };
                    runs.Add(run);
                }
                else
                {
                    run.Min = Math.Min(run.Min, Lo(w, a)); run.Max = Math.Max(run.Max, Hi(w, a));
                    run.LoN = Math.Min(run.LoN, Lo(w, n)); run.HiN = Math.Max(run.HiN, Hi(w, n));
                    run.Outer = sign > 0 ? Math.Max(run.Outer, outer) : Math.Min(run.Outer, outer);
                    run.Inner = sign > 0 ? Math.Min(run.Inner, inner) : Math.Max(run.Inner, inner);
                }
                run.Walls.Add(w);
            }

            foreach (Run run in runs)
            {
                foreach (WallInfo w in run.Walls) exteriorIds.Add(w.Id);

                List<Pt> pts = RunEndPoints(run, a);

                // Walls meeting this exterior wall from the inside
                foreach (WallInfo p in walls)
                {
                    if (p.AlongU == runAlongU || p.Faces.Count == 0) continue;
                    if (Hi(p, a) <= run.Min - Tol || Lo(p, a) >= run.Max + Tol) continue;
                    bool touches = sign > 0
                        ? Hi(p, n) >= run.Inner - TouchTol && Lo(p, n) < run.Inner - TouchTol
                        : Lo(p, n) <= run.Inner + TouchTol && Hi(p, n) > run.Inner + TouchTol;
                    if (touches) AddFacePts(pts, p);
                }
                CapRunEnds(pts, run, a, walls);

                List<List<Pt>> groups = BuildGroups(pts);
                if (groups.Count == 0) continue;

                // Exterior doors (basic walls and storefronts): put the door WIDTH into the chain.
                // The opening edges just beside the door leaf are replaced by the family's
                // Width reference planes:  10 1/2" | 3'-5" | 10 1/2"  ->  1'-1" | 3'-0" | 1'-1"
                Pt origin = groups[0][0];
                bool changed = false;
                foreach (OpeningInfo o in openings.Where(x => x.IsDoor && run.Walls.Any(w => w.Id == x.HostId)))
                {
                    Pt dLo, dHi;
                    if (!DoorWidthPts(o.Inst, a, origin, run.Inner, out dLo, out dHi)) continue;
                    pts.RemoveAll(p => p.Coord > dLo.Coord - MinStub && p.Coord < dHi.Coord + MinStub);
                    pts.Add(dLo);
                    pts.Add(dHi);
                    changed = true;
                }
                if (changed) groups = BuildGroups(pts);
                if (groups.Count == 0) continue;

                double chainLine = run.Outer + sign * Paper(ChainOffsetMm);
                foreach (List<Pt> g in groups) jobs.Add(MakeJob(g, a, chainLine, KChain, false));

                int segments = groups.Sum(g => g.Count - 1);
                if (segments >= 2)
                {
                    List<Pt> ov = new List<Pt> { groups[0][0], groups[groups.Count - 1].Last() };
                    jobs.Add(MakeJob(ov, a, run.Outer + sign * Paper(OverallOffsetMm), KOverall, true));
                }
            }
        }

        // Position of a door along axis a (bounding box centre - works for curtain panel doors too)
        private double InstCoord(FamilyInstance fi, bool a)
        {
            XYZ axis = a ? _right : _up;
            BoundingBoxXYZ bb = fi.get_BoundingBox(null);
            if (bb != null) return ((bb.Min + bb.Max) / 2).DotProduct(axis);
            LocationPoint lp = fi.Location as LocationPoint;
            return lp != null ? lp.Point.DotProduct(axis) : double.NaN;
        }

        // The two family reference planes that bound the door's WIDTH parameter
        // (e.g. Width = 48", not Rough Width = 52").
        //  1. Read the Width parameter (instance first, then type).
        //  2. Collect every dimensionable reference plane of the family
        //     (Left, Right, Center, Strong, Weak ...).
        //  3. Measure each plane's position with a temporary dimension from a known
        //     reference (rolled back afterwards).
        //  4. Take the pair exactly 'Width' apart, closest to the door centre.
        // Falls back to the Left / Right planes when no Width parameter / pair is found.
        private bool DoorWidthPts(FamilyInstance fi, bool a, Pt origin, double across, out Pt lo, out Pt hi)
        {
            lo = hi = null;

            // ---- candidate references (unique) -----------------------------
            FamilyInstanceReferenceType[] types =
            {
                FamilyInstanceReferenceType.Left, FamilyInstanceReferenceType.Right,
                FamilyInstanceReferenceType.CenterLeftRight,
                FamilyInstanceReferenceType.StrongReference, FamilyInstanceReferenceType.WeakReference
            };
            List<Reference> refs = new List<Reference>();
            HashSet<string> seenRefs = new HashSet<string>();
            Reference leftRef = null, rightRef = null;
            foreach (FamilyInstanceReferenceType t in types)
            {
                IList<Reference> list;
                try { list = fi.GetReferences(t); } catch { continue; }
                if (list == null) continue;
                foreach (Reference r in list)
                {
                    if (t == FamilyInstanceReferenceType.Left && leftRef == null) leftRef = r;
                    if (t == FamilyInstanceReferenceType.Right && rightRef == null) rightRef = r;
                    if (seenRefs.Add(StableKey(r, fi.Id, refs.Count))) refs.Add(r);
                }
            }
            if (refs.Count < 2) return false;

            // ---- position of each reference along the wall -----------------
            // (planes not parallel to the wall direction fail and are dropped)
            List<KeyValuePair<Reference, double>> placed = new List<KeyValuePair<Reference, double>>();
            using (SubTransaction st = new SubTransaction(_doc))
            {
                st.Start();
                foreach (Reference r in refs)
                {
                    double v = TempDimValue(a, origin, r, across);
                    if (v >= 0) placed.Add(new KeyValuePair<Reference, double>(r, origin.Coord + v));
                }
                st.RollBack();
            }
            if (placed.Count < 2) return false;

            // ---- pick the pair that matches the Width parameter ------------
            double width = GetWidthParam(fi);
            double centre = InstCoord(fi, a);
            KeyValuePair<Reference, double>? bestA = null, bestB = null;
            double bestScore = double.MaxValue;
            if (width > MinSpan)
            {
                for (int i = 0; i < placed.Count; i++)
                    for (int k = i + 1; k < placed.Count; k++)
                    {
                        double gap = Math.Abs(placed[i].Value - placed[k].Value);
                        if (Math.Abs(gap - width) > 0.003) continue;   // ~1 mm
                        double mid = (placed[i].Value + placed[k].Value) / 2;
                        double score = double.IsNaN(centre) ? 0 : Math.Abs(mid - centre);
                        if (score < bestScore) { bestScore = score; bestA = placed[i]; bestB = placed[k]; }
                    }
            }

            // Fallback: the Left / Right planes
            if (bestA == null && leftRef != null && rightRef != null)
            {
                foreach (KeyValuePair<Reference, double> p in placed)
                {
                    if (p.Key == leftRef) bestA = p;
                    if (p.Key == rightRef) bestB = p;
                }
            }
            if (bestA == null || bestB == null) return false;
            if (Math.Abs(bestA.Value.Value - bestB.Value.Value) < MinSpan) return false;

            Pt pa = MakeRefPt(bestA.Value.Key, bestA.Value.Value, fi.Id);
            Pt pb = MakeRefPt(bestB.Value.Key, bestB.Value.Value, fi.Id);
            lo = pa.Coord < pb.Coord ? pa : pb;
            hi = pa.Coord < pb.Coord ? pb : pa;
            return true;
        }

        private Pt MakeRefPt(Reference r, double coord, ElementId owner)
        {
            Pt p = new Pt { Coord = coord, Ref = r, Key = StableKey(r, owner, coord) };
            p.Src.Add(owner);
            return p;
        }

        // Door / window "Width" (instance parameter first, then type). 0 if not found.
        private static double GetWidthParam(FamilyInstance fi)
        {
            BuiltInParameter[] bips = { BuiltInParameter.DOOR_WIDTH, BuiltInParameter.FAMILY_WIDTH_PARAM, BuiltInParameter.WINDOW_WIDTH };
            foreach (Element e in new Element[] { fi, fi.Symbol })
            {
                if (e == null) continue;
                foreach (BuiltInParameter b in bips)
                {
                    Parameter p = e.get_Parameter(b);
                    if (p != null && p.StorageType == StorageType.Double && p.AsDouble() > 0) return p.AsDouble();
                }
                Parameter named = e.LookupParameter("Width");
                if (named != null && named.StorageType == StorageType.Double && named.AsDouble() > 0) return named.AsDouble();
            }
            return 0;
        }

        private double TempDimValue(bool a, Pt origin, Reference r, double across)
        {
            try
            {
                ReferenceArray arr = new ReferenceArray();
                arr.Append(origin.Ref);
                arr.Append(r);
                Dimension d = _doc.Create.NewDimension(_view, MakeLine(a, origin.Coord, origin.Coord + 100, across), arr, _dimType);
                if (d == null) return -1;
                _doc.Regenerate();
                double? v = d.Value;
                return v.HasValue ? v.Value : -1;
            }
            catch { return -1; }
        }

        // ==================================================================
        // 2. INTERIOR WALLS FACING AN OPEN AREA (e.g. toilet block -> dining)
        // ==================================================================
        private void PlanOpenSideChains(List<WallInfo> walls, HashSet<ElementId> exteriorIds, HashSet<ElementId> openingHosts,
                                        HashSet<ElementId> handledIds, Phase phase, List<Job> jobs)
        {
            foreach (bool a in new[] { true, false })
            {
                bool n = !a;

                // Middle of the plan across this axis (to choose a side when both are open)
                double centreN = (walls.Min(x => Lo(x, n)) + walls.Max(x => Hi(x, n))) / 2;

                // Which side of each interior wall is "open" (big room / no room)?  0 = neither.
                // Open one side, small room the other -> string on the open side.
                // Open both sides (e.g. kitchen | back-of-house) -> side with fewer walls
                // meeting it in the middle, else the side facing the middle of the plan.
                List<KeyValuePair<WallInfo, int>> facing = new List<KeyValuePair<WallInfo, int>>();
                foreach (WallInfo w in walls.Where(x => x.AlongU == a && !x.IsCurtain && !exteriorIds.Contains(x.Id) &&
                                                        !openingHosts.Contains(x.Id)))
                {
                    int pPlus = ProbeSide(w, a, +1, phase), pMinus = ProbeSide(w, a, -1, phase);
                    int open = 0;
                    if (pPlus == 1 && pMinus != 1) open = +1;
                    else if (pMinus == 1 && pPlus != 1) open = -1;
                    else if (pPlus == 1 && pMinus == 1)
                    {
                        Run single = new Run { Min = Lo(w, a), Max = Hi(w, a), LoN = Lo(w, n), HiN = Hi(w, n) };
                        single.Walls.Add(w);
                        int midPlus = MidPerps(walls, single, a, +1).Count, midMinus = MidPerps(walls, single, a, -1).Count;
                        if (midPlus != midMinus) open = midPlus < midMinus ? +1 : -1;
                        else open = centreN > (Lo(w, n) + Hi(w, n)) / 2 ? +1 : -1;
                    }
                    if (open != 0) facing.Add(new KeyValuePair<WallInfo, int>(w, open));
                }

                // Walls on one line facing the same open side join into one string,
                // also across corridor gaps (toilet block: 5'-11" | 5'-7" | 5'-11")
                foreach (int side in new[] { +1, -1 })
                {
                    List<Run> runs = new List<Run>();
                    foreach (WallInfo w in facing.Where(kv => kv.Value == side).Select(kv => kv.Key).OrderBy(x => Lo(x, a)))
                    {
                        Run run = runs.FirstOrDefault(r =>
                            Lo(w, n) <= r.HiN + Tol && Hi(w, n) >= r.LoN - Tol &&
                            Lo(w, a) <= r.Max + InteriorRunGap);
                        if (run == null)
                        {
                            run = new Run { Min = Lo(w, a), Max = Hi(w, a), LoN = Lo(w, n), HiN = Hi(w, n) };
                            runs.Add(run);
                        }
                        else
                        {
                            run.Min = Math.Min(run.Min, Lo(w, a)); run.Max = Math.Max(run.Max, Hi(w, a));
                            run.LoN = Math.Min(run.LoN, Lo(w, n)); run.HiN = Math.Max(run.HiN, Hi(w, n));
                        }
                        run.Walls.Add(w);
                    }

                    foreach (Run run in runs)
                    {
                        if (run.Max - run.Min < MinOpenWallLength) continue;

                        // Wall ends + gaps, split IN-TO-IN by every wall meeting it from the
                        // room side (toilets: 5'-6" | 5'-7" | 5'-6", wall thicknesses skipped),
                        // plus walls meeting the open side somewhere in the middle.
                        List<Pt> pts = RunEndPoints(run, a);
                        foreach (WallInfo p in PerpsTouching(walls, run, a, -side).Concat(MidPerps(walls, run, a, side)))
                            AddFacePts(pts, p);
                        CapRunEnds(pts, run, a, walls);
                        List<List<Pt>> groups = BuildGroups(pts);
                        if (groups.Count == 0) continue;

                        double line = (side > 0 ? run.HiN : run.LoN) + side * Paper(ChainOffsetMm);
                        foreach (List<Pt> g in groups) jobs.Add(MakeJob(g, a, line, KOpenSide, false));
                        foreach (WallInfo w in run.Walls) handledIds.Add(w.Id);
                    }
                }
            }
        }

        // Looks just beyond one face of a wall at 25/50/75% of its length.
        // Returns 1 = open (outside or a big room everywhere), 2 = a small room somewhere, 0 = other.
        private int ProbeSide(WallInfo w, bool a, int side, Phase phase)
        {
            bool n = !a;
            double maxArea = MaxInteriorRoomAreaM2 * SqFtPerSqM;
            double nn = side > 0 ? Hi(w, n) + OpenSideProbe : Lo(w, n) - OpenSideProbe;
            bool allOpen = true, anySmall = false;
            foreach (double t in new[] { 0.25, 0.5, 0.75 })
            {
                double along = Lo(w, a) + t * (Hi(w, a) - Lo(w, a));
                XYZ p = a ? FromUV(along, nn, _z + 1.0) : FromUV(nn, along, _z + 1.0);
                Room r = phase != null ? _doc.GetRoomAtPoint(p, phase) : _doc.GetRoomAtPoint(p);
                if (r != null && r.Area <= maxArea) { allOpen = false; anySmall = true; }
            }
            return allOpen ? 1 : (anySmall ? 2 : 0);
        }

        // Walls meeting one of the run's walls on 'side', away from that wall's ends
        private List<WallInfo> MidPerps(List<WallInfo> walls, Run run, bool a, int side)
        {
            return PerpsTouching(walls, run, a, side)
                .Where(p => run.Walls.Any(w => Lo(p, a) > Lo(w, a) + TouchTol && Hi(p, a) < Hi(w, a) - TouchTol))
                .ToList();
        }

        private List<WallInfo> PerpsTouching(List<WallInfo> walls, Run run, bool a, int side)
        {
            bool n = !a;
            return walls.Where(p =>
                p.AlongU != a && p.Faces.Count > 0 &&
                Hi(p, a) > run.Min - Tol && Lo(p, a) < run.Max + Tol &&
                (side > 0
                    ? Lo(p, n) <= run.HiN + TouchTol && Hi(p, n) > run.HiN + TouchTol
                    : Hi(p, n) >= run.LoN - TouchTol && Lo(p, n) < run.LoN - TouchTol)).ToList();
        }

        // ==================================================================
        // 3. INTERIOR DOORS / WINDOWS - locating dimension along the host wall
        // ==================================================================
        private void PlanOpeningStrings(List<WallInfo> walls, Dictionary<ElementId, WallInfo> wallById,
                                        List<OpeningInfo> openings, HashSet<ElementId> exteriorIds,
                                        HashSet<ElementId> handledIds, List<Job> jobs)
        {
            foreach (IGrouping<ElementId, OpeningInfo> grp in openings
                         .Where(o => !exteriorIds.Contains(o.HostId) && !handledIds.Contains(o.HostId))
                         .GroupBy(o => o.HostId))
            {
                WallInfo host = wallById[grp.Key];
                if (host.IsCurtain) continue;
                bool a = host.AlongU, n = !a;
                XYZ across = a ? _up : _right;
                int side = grp.First().Facing.DotProduct(across) >= 0 ? 1 : -1;

                // Host wall's own end faces + jambs only (sorted, coincident ones merged)
                List<Pt> raw = new List<Pt>();
                foreach (FaceRef f in host.EndFaces) raw.Add(ToPt(f, null));
                List<List<Pt>> groups = BuildGroups(raw);
                if (groups.Count == 0) continue;
                List<Pt> P = groups[0];
                if (P.Count < 4) continue;   // need 2 wall ends + 2 jambs
                double line = side > 0 ? Hi(host, n) + Paper(OpeningOffsetMm) : Lo(host, n) - Paper(OpeningOffsetMm);

                // Door / window width from the FAMILY's own Left / Right reference planes
                // (true in-to-in of the door, e.g. 3'-0"), not the wall opening cut (3'-4").
                // The wall jambs next to each door are replaced by those references.
                Pt endLo = P[0], endHi = P[P.Count - 1];
                bool replaced = false;
                foreach (OpeningInfo o in grp)
                {
                    Pt dLo, dHi;
                    if (o.Inst == null || !DoorWidthPts(o.Inst, a, endLo, line, out dLo, out dHi)) continue;
                    P.RemoveAll(p => p != endLo && p != endHi &&
                                     p.Coord > dLo.Coord - MinStub && p.Coord < dHi.Coord + MinStub);
                    P.Add(dLo);
                    P.Add(dHi);
                    replaced = true;
                }
                if (replaced) P = P.OrderBy(p => p.Coord).ToList();
                if (P.Count < 4) continue;

                // Several openings in one wall: full string so every position is located
                if (grp.Count() > 1)
                {
                    jobs.Add(MakeJob(P, a, line, KOpening, false));
                    continue;
                }

                // One opening: FAR wall -> far door edge -> near door edge  (e.g. 3'-5" | 3'-0").
                // The short stub to the near wall is not dimensioned.
                int last = P.Count - 1;
                Pt jLo = P[1], jHi = P[last - 1];
                double lenLo = jLo.Coord - P[0].Coord, lenHi = P[last].Coord - jHi.Coord;
                bool farIsLo = lenLo >= lenHi;
                List<Pt> str = new List<Pt>();
                if (Math.Max(lenLo, lenHi) >= MinStub)
                {
                    Pt far = FarWallPt(walls, host, a, farIsLo ? P[0] : P[last], farIsLo ? jLo.Coord : jHi.Coord, farIsLo);
                    if (farIsLo) { str.Add(far); str.Add(jLo); str.Add(jHi); }
                    else { str.Add(jLo); str.Add(jHi); str.Add(far); }
                }
                else
                {
                    str.Add(jLo); str.Add(jHi);   // opening fills the wall: width only
                }
                jobs.Add(MakeJob(str, a, line, KOpening, false));
            }
        }

        // Reference at the far end of a door's host wall: the face of the wall it runs into
        // (in-to-in), or the host's own end face when nothing meets it there.
        private Pt FarWallPt(List<WallInfo> walls, WallInfo host, bool a, Pt hostEnd, double jamb, bool loSide)
        {
            bool n = !a;
            FaceRef best = null;
            foreach (WallInfo p in walls)
            {
                if (p.AlongU == a || p.Faces.Count == 0) continue;
                if (Lo(p, n) > Hi(host, n) + TouchTol || Hi(p, n) < Lo(host, n) - TouchTol) continue;
                foreach (FaceRef f in p.Faces)
                {
                    bool between = loSide
                        ? f.Coord >= hostEnd.Coord - TouchTol && f.Coord <= jamb - MinStub
                        : f.Coord <= hostEnd.Coord + TouchTol && f.Coord >= jamb + MinStub;
                    if (!between) continue;
                    // nearest to the door = the face looking into the room
                    if (best == null || (loSide ? f.Coord > best.Coord : f.Coord < best.Coord)) best = f;
                }
            }
            return best != null ? ToPt(best, best.WallId) : hostEnd;
        }

        // ==================================================================
        // 4. INTERIOR ROOMS - in-to-in width and depth of small rooms
        // (runs while the temporary rooms exist)
        // ==================================================================
        private void PlanRoomStrings(Level level, Phase phase, List<WallInfo> walls, List<Job> jobs)
        {
            if (level == null) return;
            double maxArea = MaxInteriorRoomAreaM2 * SqFtPerSqM;
            SpatialElementBoundaryOptions opts = new SpatialElementBoundaryOptions
            {
                SpatialElementBoundaryLocation = SpatialElementBoundaryLocation.Finish
            };

            foreach (Room rm in new FilteredElementCollector(_doc).OfCategory(BuiltInCategory.OST_Rooms)
                         .WhereElementIsNotElementType().OfType<Room>())
            {
                if (rm.LevelId != level.Id || rm.Area <= 0 || rm.Area > maxArea) continue;
                if (phase != null)
                {
                    Parameter pp = rm.get_Parameter(BuiltInParameter.ROOM_PHASE);
                    if (pp != null && pp.AsElementId() != phase.Id) continue;
                }

                IList<IList<BoundarySegment>> loops = rm.GetBoundarySegments(opts);
                if (loops == null || loops.Count == 0) continue;
                HashSet<ElementId> boundaryWalls = new HashSet<ElementId>();
                double minU = double.MaxValue, maxU = double.MinValue, minV = double.MaxValue, maxV = double.MinValue;
                foreach (IList<BoundarySegment> loop in loops)
                    foreach (BoundarySegment seg in loop)
                    {
                        boundaryWalls.Add(seg.ElementId);
                        foreach (XYZ p in seg.GetCurve().Tessellate())
                        {
                            double u = p.DotProduct(_right), v = p.DotProduct(_up);
                            minU = Math.Min(minU, u); maxU = Math.Max(maxU, u);
                            minV = Math.Min(minV, v); maxV = Math.Max(maxV, v);
                        }
                    }

                double pu = (minU + maxU) / 2, pv = (minV + maxV) / 2;
                if (!rm.IsPointInRoom(FromUV(pu, pv, _z + 1.0)))
                {
                    LocationPoint lp = rm.Location as LocationPoint;
                    if (lp == null) continue;
                    pu = lp.Point.DotProduct(_right);
                    pv = lp.Point.DotProduct(_up);
                }

                foreach (bool a in new[] { true, false })
                {
                    bool n = !a;
                    double c = a ? pu : pv, line = a ? pv : pu;
                    FaceRef left = null, right = null;
                    foreach (WallInfo w in walls)
                    {
                        if (w.AlongU == a || w.Faces.Count == 0) continue;
                        if (line < Lo(w, n) - Tol || line > Hi(w, n) + Tol) continue;
                        foreach (FaceRef f in w.Faces)
                        {
                            if (f.Coord < c - Tol && (left == null || f.Coord > left.Coord)) left = f;
                            if (f.Coord > c + Tol && (right == null || f.Coord < right.Coord)) right = f;
                        }
                    }
                    if (left == null || right == null || left.WallId == right.WallId) continue;

                    // Both walls must bound THIS room, and the whole string must stay inside it
                    if (!boundaryWalls.Contains(left.WallId) || !boundaryWalls.Contains(right.WallId)) continue;
                    bool inside = true;
                    foreach (double t in new[] { 0.1, 0.5, 0.9 })
                    {
                        double s = left.Coord + t * (right.Coord - left.Coord);
                        XYZ p = a ? FromUV(s, line, _z + 1.0) : FromUV(line, s, _z + 1.0);
                        if (!rm.IsPointInRoom(p)) { inside = false; break; }
                    }
                    if (!inside) continue;

                    jobs.Add(MakeJob(new List<Pt> { ToPt(left, left.WallId), ToPt(right, right.WallId) },
                                     a, line, KRoom, false));
                }
            }
        }

        // ==================================================================
        // STRING BUILDING
        // ==================================================================

        // Ends/jambs of all walls in a run; curtain wall ends only where no basic wall end is nearby.
        // Where two basic walls simply butt end-to-end (a change of wall type / finish),
        // that joint is NOT dimensioned - the line reads as one wall.
        private List<Pt> RunEndPoints(Run run, bool a)
        {
            List<Pt> pts = new List<Pt>();
            foreach (WallInfo w in run.Walls)
                foreach (FaceRef f in w.EndFaces)
                {
                    if (f.CurtainEnd) continue;
                    if (!w.IsCurtain && IsButtJoint(run, w, f.Coord, a)) continue;
                    pts.Add(ToPt(f, null));
                }
            foreach (WallInfo w in run.Walls)
                foreach (FaceRef f in w.EndFaces)
                    if (f.CurtainEnd && !pts.Any(p => Math.Abs(p.Coord - f.Coord) < CurtainEndTol))
                        pts.Add(ToPt(f, null));
            return pts;
        }

        // IN-TO-IN at wall ends: where a run wall ends inside (or at the far face of) a wall
        // crossing its line, drop that end and use the crossing wall's faces instead, so the
        // string stops at the inner face (11'-6 1/2", not 12'-4 1/2").
        private void CapRunEnds(List<Pt> pts, Run run, bool a, List<WallInfo> walls)
        {
            bool n = !a;
            HashSet<ElementId> runIds = new HashSet<ElementId>(run.Walls.Select(w => w.Id));
            foreach (Pt e in pts.Where(x => x.Owners.Count == 0 && x.Src.Overlaps(runIds)).ToList())
            {
                foreach (WallInfo p in walls)
                {
                    if (p.AlongU == a || p.Faces.Count == 0 || runIds.Contains(p.Id)) continue;
                    if (Lo(p, n) > run.HiN + TouchTol || Hi(p, n) < run.LoN - TouchTol) continue;
                    if (e.Coord < Lo(p, a) - Tol || e.Coord > Hi(p, a) + Tol) continue;
                    pts.Remove(e);
                    if (!pts.Any(x => x.Owners.Contains(p.Id))) AddFacePts(pts, p);
                    break;
                }
            }
        }

        // True if 'coord' is an end of basic wall w and another basic wall of the run starts right there
        private static bool IsButtJoint(Run run, WallInfo w, double coord, bool a)
        {
            const double endTol = 0.05;   // ~15 mm
            bool atLo = Math.Abs(coord - Lo(w, a)) < endTol, atHi = Math.Abs(coord - Hi(w, a)) < endTol;
            if (!atLo && !atHi) return false;   // a jamb, not an end
            return run.Walls.Any(o => o != w && !o.IsCurtain &&
                ((atLo && Math.Abs(Hi(o, a) - Lo(w, a)) < TouchTol) ||
                 (atHi && Math.Abs(Lo(o, a) - Hi(w, a)) < TouchTol)));
        }

        private void AddFacePts(List<Pt> pts, WallInfo perp)
        {
            foreach (FaceRef f in perp.Faces) pts.Add(ToPt(f, perp.Id));
        }

        private static Pt ToPt(FaceRef f, ElementId owner)
        {
            Pt p = new Pt { Coord = f.Coord, Ref = f.Ref, Key = f.Key };
            if (owner != null) p.Owners.Add(owner);
            if (f.WallId != null) p.Src.Add(f.WallId);
            return p;
        }

        // Sort references, merge coincident ones, and split the string wherever
        // two neighbours are the two faces of the same wall (= wall thickness).
        private static List<List<Pt>> BuildGroups(List<Pt> pts)
        {
            List<Pt> merged = new List<Pt>();
            foreach (Pt p in pts.OrderBy(x => x.Coord))
            {
                if (merged.Count > 0 && p.Coord - merged[merged.Count - 1].Coord < MinSpan)
                {
                    merged[merged.Count - 1].Owners.UnionWith(p.Owners);
                    merged[merged.Count - 1].Src.UnionWith(p.Src);
                    continue;
                }
                merged.Add(p);
            }

            List<List<Pt>> groups = new List<List<Pt>>();
            List<Pt> cur = new List<Pt>();
            foreach (Pt p in merged)
            {
                if (cur.Count > 0 && cur[cur.Count - 1].Owners.Overlaps(p.Owners))
                {
                    if (cur.Count >= 2) groups.Add(cur);
                    cur = new List<Pt>();
                }
                cur.Add(p);
            }
            if (cur.Count >= 2) groups.Add(cur);
            return groups;
        }

        private Job MakeJob(List<Pt> pts, bool a, double lineCoord, int kind, bool force)
        {
            return new Job
            {
                Pts = pts,
                Line = MakeLine(a, pts[0].Coord, pts[pts.Count - 1].Coord, lineCoord),
                Kind = kind,
                A = a,
                Force = force
            };
        }

        // True if every segment of this string is already shown by an earlier dimension
        // at the same positions (same faces lines), e.g. the toilet widths that the
        // exterior chain already gives - even when measured on different wall pieces.
        private bool IsRepeat(Job j)
        {
            for (int i = 0; i < j.Pts.Count - 1; i++)
                if (!SegExists(j.A, j.Pts[i], j.Pts[i + 1])) return false;
            return true;
        }

        private bool SegExists(bool a, Pt p, Pt q)
        {
            return _segs.Any(s => s.A == a &&
                                  Math.Abs(s.C1 - p.Coord) < MinSpan && Math.Abs(s.C2 - q.Coord) < MinSpan &&
                                  Connected(s.S1, p.Src, a) && Connected(s.S2, q.Src, a));
        }

        // Same face line (coords already match) AND the walls are the same wall or pieces of one
        // continuous wall line (split by a door gap at most). Walls separated by a corridor are not.
        private bool Connected(HashSet<ElementId> s1, HashSet<ElementId> s2, bool a)
        {
            if (s1.Overlaps(s2)) return true;
            bool n = !a;
            foreach (ElementId i1 in s1)
            {
                WallInfo w1;
                if (!_wallById.TryGetValue(i1, out w1)) continue;
                foreach (ElementId i2 in s2)
                {
                    WallInfo w2;
                    if (!_wallById.TryGetValue(i2, out w2)) continue;
                    if (Lo(w1, n) <= Hi(w2, n) + DoorGapTol && Lo(w2, n) <= Hi(w1, n) + DoorGapTol) return true;
                }
            }
            return false;
        }

        private void RememberSegs(Job j)
        {
            for (int i = 0; i < j.Pts.Count - 1; i++) AddSeg(j.A, j.Pts[i], j.Pts[i + 1]);
            if (j.Pts.Count > 2) AddSeg(j.A, j.Pts[0], j.Pts[j.Pts.Count - 1]);
        }

        private void AddSeg(bool a, Pt p, Pt q)
        {
            _segs.Add(new Seg { A = a, C1 = p.Coord, C2 = q.Coord, S1 = p.Src, S2 = q.Src });
        }

        // ==================================================================
        // DIMENSION CREATION
        // ==================================================================
        private void CreateJob(Job j)
        {
            if (j.Pts.Count < 2) return;
            string key = KeyOf(j.Pts);
            if (!j.Force && (_done.Contains(key) || IsRepeat(j))) return;

            try
            {
                ReferenceArray arr = new ReferenceArray();
                foreach (Pt p in j.Pts) arr.Append(p.Ref);
                Dimension dim = _doc.Create.NewDimension(_view, j.Line, arr, _dimType);
                if (dim == null) { _failed++; return; }

                Entity ent = new Entity(_schema);
                ent.Set<string>("Source", MarkerValue);
                dim.SetEntity(ent);

                _count[j.Kind]++;
                // Remember full string, each segment and first-last, so later strings don't repeat them
                _done.Add(key);
                _done.Add(KeyOf(new List<Pt> { j.Pts[0], j.Pts[j.Pts.Count - 1] }));
                for (int i = 0; i < j.Pts.Count - 1; i++)
                    _done.Add(KeyOf(new List<Pt> { j.Pts[i], j.Pts[i + 1] }));
                RememberSegs(j);
            }
            catch
            {
                _failed++;
            }
        }

        private static string KeyOf(List<Pt> pts)
        {
            return string.Join("|", pts.Select(p => p.Key).OrderBy(s => s));
        }

        private string StableKey(Reference r, ElementId owner, double coord)
        {
            try { return r.ConvertToStableRepresentation(_doc); }
            catch { return owner.ToString() + "@" + coord.ToString("F4"); }
        }

        private Line MakeLine(bool a, double from, double to, double lineCoord)
        {
            if (to - from < 0.01) to = from + 0.01;
            XYZ p0 = a ? FromUV(from, lineCoord, _z) : FromUV(lineCoord, from, _z);
            XYZ p1 = a ? FromUV(to, lineCoord, _z) : FromUV(lineCoord, to, _z);
            return Line.CreateBound(p0, p1);
        }

        private XYZ FromUV(double u, double v, double z)
        {
            return _right.Multiply(u) + _up.Multiply(v) + XYZ.BasisZ.Multiply(z);
        }

        private double Paper(double mm)
        {
            return mm / 304.8 * _view.Scale;
        }

        private static double UnionLength(List<double[]> iv)
        {
            double total = 0, curS = 0, curE = 0;
            bool open = false;
            foreach (double[] x in iv.OrderBy(v => v[0]))
            {
                if (!open) { curS = x[0]; curE = x[1]; open = true; continue; }
                if (x[0] <= curE) curE = Math.Max(curE, x[1]);
                else { total += curE - curS; curS = x[0]; curE = x[1]; }
            }
            if (open) total += curE - curS;
            return total;
        }

        private double GetCutPlaneZ(ViewPlan plan, Level level)
        {
            try
            {
                PlanViewRange vr = plan.GetViewRange();
                Level cutLevel = _doc.GetElement(vr.GetLevelId(PlanViewPlane.CutPlane)) as Level ?? level;
                double baseZ = cutLevel != null ? cutLevel.ProjectElevation : _z;
                return baseZ + vr.GetOffset(PlanViewPlane.CutPlane);
            }
            catch
            {
                return _z + 4.0;   // Revit default cut height (4'-0")
            }
        }

        private DimensionType GetLinearDimType()
        {
            ElementId id = _doc.GetDefaultElementTypeId(ElementTypeGroup.LinearDimensionType);
            DimensionType dt = (id != null && id != ElementId.InvalidElementId)
                ? _doc.GetElement(id) as DimensionType : null;
            if (dt != null) return dt;
            return new FilteredElementCollector(_doc).OfClass(typeof(DimensionType))
                .Cast<DimensionType>()
                .FirstOrDefault(x => x.StyleType == DimensionStyleType.Linear);
        }

        // ==================================================================
        // MARKER (Extensible Storage) - lets re-runs delete only our dims
        // ==================================================================
        private Schema GetOrCreateSchema()
        {
            Schema s = Schema.Lookup(SchemaGuid);
            if (s != null) return s;
            SchemaBuilder sb = new SchemaBuilder(SchemaGuid);
            sb.SetSchemaName("AutoWallDimMarker");
            sb.SetReadAccessLevel(AccessLevel.Public);
            sb.SetWriteAccessLevel(AccessLevel.Public);
            sb.AddSimpleField("Source", typeof(string));
            return sb.Finish();
        }

        private int DeleteOldDimensions()
        {
            List<ElementId> ids = new List<ElementId>();
            foreach (Element d in new FilteredElementCollector(_doc, _view.Id).OfClass(typeof(Dimension)))
            {
                try
                {
                    Entity e = d.GetEntity(_schema);
                    if (e != null && e.IsValid()) ids.Add(d.Id);
                }
                catch { }
            }
            if (ids.Count > 0) _doc.Delete(ids);
            return ids.Count;
        }

        private class WarningSwallower : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor fa)
            {
                foreach (FailureMessageAccessor f in fa.GetFailureMessages())
                    if (f.GetSeverity() == FailureSeverity.Warning) fa.DeleteWarning(f);
                return FailureProcessingResult.Continue;
            }
        }
    }
}
