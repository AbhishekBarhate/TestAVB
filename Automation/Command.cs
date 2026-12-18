// ============================================================================
// CREATE WALLS FROM CAD  (Walls panel -> "Create")
// ----------------------------------------------------------------------------
//   1. Reads every line / polyline of the CAD imports (blocks such as
//      furniture, equipment and doors are only counted, not read as walls).
//   2. Dialog: which layers to use (annotation layers are unticked for you),
//      how to find the furniture plan, and wall thicknesses ("Auto" = found
//      from the drawing).
//   3. Walls are found layer-independently by WallFinder.cs: two parallel
//      lines 3.5"-14" apart become a wall, even if each line is on a
//      different layer (wall layer + layer 0, header layer, ...).
//   4. Furniture plan:
//        Auto  -> the sheet's drawings are separated, and the one with the
//                 most furniture / equipment blocks inside is used.
//        Pick  -> you drag a box around the plan in the view.
//   5. You pick a base wall type; it is duplicated once per thickness
//      ("<type>_ 0.4167ft") with its layers scaled to that thickness.
//   6. Walls are created on the view's level (up to the next level, or 10 ft)
//      with their ends meeting at corners / T-junctions so Revit joins them.
//
// MODIFIES THE MODEL: new wall types + walls. One undo step ("Create Walls").
// ============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Selection;
using WinForms = System.Windows.Forms;

namespace App
{
    [Transaction(TransactionMode.Manual)]
    public class Command : IExternalCommand
    {
        private const double MinSegment = 0.003;   // ft - shortest polyline segment read

        // Layers containing these words are unticked by default (text, dims, furniture, ceiling ...)
        private static readonly string[] NonWallLayerWords =
        {
            "TEXT", "DIM", "SCHED", "TITLE", "CEIL", "LIGHT", "FURN", "HATCH", "GRID", "DEFPOINT", "ANNO", "NOTE",
            "SYMB", "OUTLET", "ELEC", "EQUIP", "ONEPAGE", "COUNTER", "HIDDEN", "NOT VISIBLE", "BORDER", "TAG",
            "DOOR", "CASEWORK", "PLUMB", "FIXTURE", "VIEWPORT", "VPORT"
        };

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                UIDocument uidoc = commandData.Application.ActiveUIDocument;
                Document doc = uidoc.Document;
                View view = doc.ActiveView;

                // ---- 1. CAD lines + block positions -------------------------
                List<CadSeg> cad = new List<CadSeg>();
                List<double[]> blockPts = new List<double[]>();
                ReadCad(doc, view, cad, blockPts);
                List<string> layers = cad.Select(c => c.Layer).Distinct().OrderBy(s => s, StringComparer.OrdinalIgnoreCase).ToList();
                if (layers.Count == 0)
                {
                    TaskDialog.Show("Create Walls", "No CAD lines found in this project.\nImport or link the DWG first.");
                    return Result.Cancelled;
                }

                // ---- 2. Dialog ---------------------------------------------
                List<string> selectedLayers;
                List<double> thkIn;
                bool pickArea;
                if (!AskOptions(layers, out selectedLayers, out thkIn, out pickArea)) return Result.Cancelled;

                HashSet<string> layerSet = new HashSet<string>(selectedLayers);
                List<CadSeg> segs = cad.Where(c => layerSet.Contains(c.Layer)).ToList();

                // ---- 3. Plan area (optional) ------------------------------
                double[] region = null;
                if (pickArea)
                {
                    PickedBox box = uidoc.Selection.PickBox(PickBoxStyle.Enclosing, "Drag a box around the FURNITURE plan");
                    region = new[]
                    {
                        Math.Min(box.Min.X, box.Max.X), Math.Min(box.Min.Y, box.Max.Y),
                        Math.Max(box.Min.X, box.Max.X), Math.Max(box.Min.Y, box.Max.Y)
                    };
                }

                // ---- 4. Find walls (feet: 1 inch = 1/12 ft) ------------------
                WallFinderResult found = new WallFinder(1.0 / 12.0).Find(segs, blockPts, region, thkIn);
                if (found.Walls.Count == 0)
                {
                    TaskDialog.Show("Create Walls", "No walls were found." +
                        (region != null ? "\nMake sure the box covers the whole plan." : "\nTry ticking more layers or entering the thicknesses."));
                    return Result.Cancelled;
                }

                List<double> uniqueWidths = found.Walls.Select(w => Math.Round(w.Thickness, 4)).Distinct().OrderBy(w => w).ToList();

                // ---- 5. Base wall type dialog -----------------------------
                List<WallType> wallTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>()
                    .Where(wt => wt.Kind == WallKind.Basic).ToList();
                if (wallTypes.Count == 0)
                {
                    TaskDialog.Show("Create Walls", "No basic wall types found in this project.");
                    return Result.Cancelled;
                }
                List<string> wallTypeNames = wallTypes.Select(WallTypeTools.TypeName).ToList();
                string selectedName = AskWallType(wallTypeNames, found);
                if (selectedName == null) return Result.Cancelled;
                WallType selectedWt = wallTypes.First(wt => WallTypeTools.TypeName(wt) == selectedName);

                List<ElementId> createdIds = new List<ElementId>();
                int failed = 0;
                using (TransactionGroup tg = new TransactionGroup(doc, "Create Walls"))
                {
                    tg.Start();

                    // ---- 5b. Duplicate wall types per thickness ------------
                    Dictionary<double, WallType> typeForWidth = new Dictionary<double, WallType>();
                    using (Transaction t = new Transaction(doc, "Duplicate Wall Types"))
                    {
                        t.Start();
                        List<WallType> allTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().ToList();
                        List<string> existingNames = allTypes.Select(WallTypeTools.TypeName).ToList();
                        foreach (double w in uniqueWidths)
                        {
                            // reuse "<selected type>_ 0.4167ft" (or any basic type of that exact width + name tag)
                            string tag = WallTypeTools.F(w, 4) + "ft";
                            WallType match = allTypes.FirstOrDefault(wt => wt.Kind == WallKind.Basic &&
                                                                           WallTypeTools.TypeName(wt) == selectedName + "_ " + tag)
                                          ?? allTypes.FirstOrDefault(wt => wt.Kind == WallKind.Basic &&
                                                                           WallTypeTools.TypeName(wt).Contains(WallTypeTools.Round4Text(w)) &&
                                                                           Math.Abs(wt.Width - w) < 0.001);
                            if (match == null)
                                match = WallTypeTools.DuplicateScaled(selectedWt, selectedName + "_ " + tag, w, existingNames);
                            typeForWidth[w] = match;
                        }
                        t.Commit();
                    }

                    // ---- 6. Create walls ----------------------------------
                    Level level = view.GenLevel ?? new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                                                       .OrderBy(l => l.Elevation).FirstOrDefault();
                    if (level == null) throw new InvalidOperationException("No level found in this project.");
                    Level topLevel = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>()
                        .Where(l => l.Elevation > level.Elevation + 1e-6).OrderBy(l => l.Elevation).FirstOrDefault();

                    using (Transaction t = new Transaction(doc, "Create Walls"))
                    {
                        t.Start();
                        // join warnings are expected while hundreds of walls go in - don't stop for them
                        FailureHandlingOptions fho = t.GetFailureHandlingOptions();
                        fho.SetFailuresPreprocessor(new QuietWarnings());
                        t.SetFailureHandlingOptions(fho);

                        foreach (FoundWall fw in found.Walls)
                        {
                            try
                            {
                                XYZ a = new XYZ(fw.X0, fw.Y0, level.Elevation);
                                XYZ b = new XYZ(fw.X1, fw.Y1, level.Elevation);
                                if (a.DistanceTo(b) < doc.Application.ShortCurveTolerance * 2) { failed++; continue; }
                                WallType wt = typeForWidth[Math.Round(fw.Thickness, 4)];
                                Wall wall = Wall.Create(doc, Line.CreateBound(a, b), wt.Id, level.Id,
                                                        topLevel != null ? 0.1 : 10.0, 0.0, false, false);
                                if (topLevel != null)
                                    wall.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE).Set(topLevel.Id);
                                createdIds.Add(wall.Id);
                            }
                            catch { failed++; }
                        }
                        t.Commit();
                    }

                    tg.Assimilate();
                }

                if (createdIds.Count > 0) uidoc.Selection.SetElementIds(createdIds);

                string planText;
                if (region != null) planText = "Plan: the area you picked";
                else
                {
                    planText = "Plan used: " + (found.Chosen != null ? found.Chosen.Index.ToString() : "?") + " of " + found.Plans.Count +
                               " drawings on the sheet (most furniture / equipment: " + (found.Chosen != null ? found.Chosen.Blocks : 0) + " blocks)";
                    if (found.Plans.Count > 1)
                        planText += "\nWrong plan? Run again and choose \"Pick the plan area\".";
                }
                TaskDialog.Show("Create Walls",
                    "Walls created: " + createdIds.Count + (failed > 0 ? "   (skipped: " + failed + ")" : "") +
                    "\nThicknesses: " + string.Join(", ", found.ThicknessesIn.Select(x => WallTypeTools.F(x, 2).TrimEnd('0').TrimEnd('.') + "\"")) +
                    "\n" + planText +
                    "\n\nThe new walls are selected - check them against the CAD.");
                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Error", ex.ToString());
                message = ex.Message;
                return Result.Failed;
            }
        }

        // ==================================================================
        // CAD reading
        //   top-level lines / polylines -> segs (with their layer)
        //   nested instances (= AutoCAD blocks: furniture, equipment, doors)
        //   -> one point each, used to recognise the furniture plan
        // ==================================================================
        private static void ReadCad(Document doc, View activeView, List<CadSeg> segs, List<double[]> blockPts)
        {
            List<ImportInstance> imports = new FilteredElementCollector(doc).OfClass(typeof(ImportInstance)).Cast<ImportInstance>().ToList();
            // prefer the CAD visible in the active view when there is one
            List<ImportInstance> inView = new FilteredElementCollector(doc, activeView.Id).OfClass(typeof(ImportInstance)).Cast<ImportInstance>().ToList();
            if (inView.Count > 0) imports = inView;

            foreach (ImportInstance imp in imports)
            {
                Options opt = new Options();
                if (imp.ViewSpecific)
                {
                    View owner = doc.GetElement(imp.OwnerViewId) as View;
                    if (owner != null) opt.View = owner;
                }
                GeometryElement ge = imp.get_Geometry(opt);
                if (ge == null) continue;
                foreach (GeometryObject g in ge)
                {
                    GeometryInstance gi = g as GeometryInstance;
                    if (gi == null) continue;
                    foreach (GeometryObject obj in gi.GetInstanceGeometry())
                    {
                        Line ln = obj as Line;
                        if (ln != null)
                        {
                            XYZ p0 = ln.GetEndPoint(0), p1 = ln.GetEndPoint(1);
                            segs.Add(new CadSeg(p0.X, p0.Y, p1.X, p1.Y, LayerName(doc, obj)));
                            continue;
                        }
                        PolyLine pl = obj as PolyLine;
                        if (pl != null)
                        {
                            IList<XYZ> pts = pl.GetCoordinates();
                            string layer = LayerName(doc, obj);
                            for (int k = 0; k < pts.Count - 1; k++)
                                if (pts[k].DistanceTo(pts[k + 1]) > MinSegment)
                                    segs.Add(new CadSeg(pts[k].X, pts[k].Y, pts[k + 1].X, pts[k + 1].Y, layer));
                            continue;
                        }
                        GeometryInstance block = obj as GeometryInstance;
                        if (block != null)
                        {
                            XYZ p = BlockPoint(block);
                            if (p != null) blockPts.Add(new[] { p.X, p.Y });
                        }
                    }
                }
            }
        }

        // a point on the block's own geometry (model coordinates)
        private static XYZ BlockPoint(GeometryInstance block)
        {
            try
            {
                foreach (GeometryObject o in block.GetInstanceGeometry())
                {
                    Curve c = o as Curve;
                    if (c != null && c.IsBound) return c.Evaluate(0.5, true);
                    PolyLine pl = o as PolyLine;
                    if (pl != null && pl.NumberOfCoordinates > 0) return pl.GetCoordinate(0);
                    GeometryInstance inner = o as GeometryInstance;
                    if (inner != null) { XYZ p = BlockPoint(inner); if (p != null) return p; }
                }
            }
            catch { }
            return null;
        }

        private static string LayerName(Document doc, GeometryObject obj)
        {
            GraphicsStyle gs = doc.GetElement(obj.GraphicsStyleId) as GraphicsStyle;
            return gs != null && gs.GraphicsStyleCategory != null ? gs.GraphicsStyleCategory.Name : "Unknown";
        }

        private static bool LooksLikeWallLayer(string layer)
        {
            string u = (layer ?? "").ToUpperInvariant();
            if (u.Contains("WALL")) return true;            // WALL-*, HEADERWALL, WALL-LOW ...
            return !NonWallLayerWords.Any(k => u.Contains(k));
        }

        // ==================================================================
        // Dialogs
        // ==================================================================
        private static bool AskOptions(List<string> layers, out List<string> selected, out List<double> thicknessesIn, out bool pickArea)
        {
            selected = null;
            thicknessesIn = null;
            pickArea = false;
            using (WinForms.Form f = FormKit.NewForm("Create Walls from CAD", 430, 470))
            {
                FormKit.AddLabel(f, "Furniture plan:", 10, 10, 380);
                WinForms.RadioButton rbAuto = new WinForms.RadioButton
                {
                    Text = "Find it automatically (plan with the most furniture / equipment)",
                    Left = 20, Top = 32, Width = 390, Checked = true
                };
                WinForms.RadioButton rbPick = new WinForms.RadioButton
                {
                    Text = "Pick the plan area (drag a box around it in the view)",
                    Left = 20, Top = 56, Width = 390
                };
                f.Controls.Add(rbAuto);
                f.Controls.Add(rbPick);

                FormKit.AddLabel(f, "CAD layers to search for walls (text, furniture, ceiling ... are unticked):", 10, 90, 400);
                WinForms.CheckedListBox clb = new WinForms.CheckedListBox
                {
                    Left = 10, Top = 112, Width = 395, Height = 190, CheckOnClick = true
                };
                foreach (string l in layers) clb.Items.Add(l, LooksLikeWallLayer(l));
                f.Controls.Add(clb);

                WinForms.Button all = FormKit.AddButton(f, "All", 10, 306, WinForms.DialogResult.None);
                all.Click += (s, e) => { for (int i = 0; i < clb.Items.Count; i++) clb.SetItemChecked(i, true); };
                WinForms.Button none = FormKit.AddButton(f, "None", 100, 306, WinForms.DialogResult.None);
                none.Click += (s, e) => { for (int i = 0; i < clb.Items.Count; i++) clb.SetItemChecked(i, false); };

                FormKit.AddLabel(f, "Wall thicknesses in inches (\"Auto\", or e.g. 5, 6):", 10, 345, 280);
                WinForms.TextBox tb = FormKit.AddTextBox(f, "Auto", 290, 342, 115);

                FormKit.AddButton(f, "OK", 120, 385, WinForms.DialogResult.OK);
                FormKit.AddButton(f, "Cancel", 220, 385, WinForms.DialogResult.Cancel);

                if (f.ShowDialog() != WinForms.DialogResult.OK) return false;
                List<string> sel = clb.CheckedItems.Cast<object>().Select(o => o.ToString()).ToList();
                if (sel.Count == 0)
                {
                    TaskDialog.Show("Create Walls", "Tick at least one layer.");
                    return false;
                }
                string text = (tb.Text ?? "").Trim();
                List<double> thk = new List<double>();
                if (text.Length > 0 && !text.Equals("auto", StringComparison.OrdinalIgnoreCase))
                {
                    thk = WallTypeTools.ParseNumbers(text, true);
                    if (thk == null || thk.Count == 0 || thk.Any(v => v <= 0))
                    {
                        TaskDialog.Show("Create Walls", "Thicknesses must be numbers in inches, e.g. 5, 6  - or Auto.");
                        return false;
                    }
                }
                selected = sel;
                thicknessesIn = thk;
                pickArea = rbPick.Checked;
                return true;
            }
        }

        private static string AskWallType(List<string> names, WallFinderResult found)
        {
            using (WinForms.Form f = FormKit.NewForm("Select Base Wall Type", 360, 170))
            {
                FormKit.AddLabel(f, "Walls found: " + found.Walls.Count + "   thicknesses: " +
                                    string.Join(", ", found.ThicknessesIn.Select(x => WallTypeTools.F(x, 2).TrimEnd('0').TrimEnd('.') + "\"")),
                                 10, 10, 330);
                FormKit.AddLabel(f, "Base wall type (duplicated per thickness):", 10, 35, 330);
                WinForms.ComboBox cb = FormKit.AddCombo(f, names, 10, 58, 320);
                FormKit.AddButton(f, "OK", 90, 95, WinForms.DialogResult.OK);
                FormKit.AddButton(f, "Cancel", 180, 95, WinForms.DialogResult.Cancel);
                if (f.ShowDialog() != WinForms.DialogResult.OK || cb.SelectedItem == null) return null;
                return cb.SelectedItem.ToString();
            }
        }

        // Deletes warnings (e.g. "walls overlap", "highlighted walls are attached") so the
        // transaction is not interrupted; real errors are still reported by Revit.
        private class QuietWarnings : IFailuresPreprocessor
        {
            public FailureProcessingResult PreprocessFailures(FailuresAccessor fa)
            {
                foreach (FailureMessageAccessor m in fa.GetFailureMessages())
                    if (m.GetSeverity() == FailureSeverity.Warning) fa.DeleteWarning(m);
                return FailureProcessingResult.Continue;
            }
        }
    }
}
