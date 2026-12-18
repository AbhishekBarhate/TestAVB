// ============================================================================
// ELEVATION TAGS  (Dimension and Annotation panel -> "Elevation Tags")
// ----------------------------------------------------------------------------
// C# version of the old elevationtags.py (no IronPython needed).
// Run in an elevation or section view.
//
//   1. You pick a TOP point and a BOTTOM point (the two tag rows).
//   2. Walls parallel to the view (not "storefront" / "generic" types) get a
//      wall tag (type id 424910) on the nearer row, with a leader.
//   3. Furniture in the view whose type comment starts with "G" gets a
//      furniture tag the same way.
//   4. Doors hosted in those walls whose type comment is not empty get a
//      door tag at their centre and a material tag 1 ft below it.
//   Tags on one row are pushed 1.5 ft apart if they would overlap.
//
// MODIFIES THE MODEL: creates tags in the active view (one undo step).
// ============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

namespace App
{
    [Transaction(TransactionMode.Manual)]
    public class ElevationTagsCommand : IExternalCommand
    {
        private const long WallTagTypeId = 424910;   // wall tag type used by the office template
        private const double MinSpacing = 1.5;       // ft between tags on one row
        private const double ParallelTolDeg = 1.0;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                UIDocument uidoc = commandData.Application.ActiveUIDocument;
                Document doc = uidoc.Document;
                ViewSection view = doc.ActiveView as ViewSection;
                if (view == null)
                {
                    TaskDialog.Show("Elevation Tags", "Active view is not an elevation or section.");
                    return Result.Cancelled;
                }

                FamilySymbol wallTagType = doc.GetElement(new ElementId(WallTagTypeId)) as FamilySymbol;
                if (wallTagType == null)
                {
                    TaskDialog.Show("Elevation Tags", "Wall tag type with ID " + WallTagTypeId + " not found.");
                    return Result.Cancelled;
                }

                XYZ origin = view.Origin;
                XYZ right = view.RightDirection.Normalize();
                XYZ up = view.UpDirection.Normalize();

                // ---- Walls parallel to the view (skip storefront / generic) --
                double cosTol = Math.Cos(ParallelTolDeg * Math.PI / 180.0);
                List<Wall> parallelWalls = new List<Wall>();
                foreach (Wall w in new FilteredElementCollector(doc, view.Id).OfClass(typeof(Wall)).Cast<Wall>())
                {
                    LocationCurve lc = w.Location as LocationCurve;
                    if (lc == null) continue;
                    XYZ dir = (lc.Curve.GetEndPoint(1) - lc.Curve.GetEndPoint(0)).Normalize();
                    if (Math.Abs(dir.DotProduct(right)) >= cosTol) parallelWalls.Add(w);
                }
                HashSet<ElementId> parallelIds = new HashSet<ElementId>(parallelWalls.Select(w => w.Id));
                List<Wall> tagWalls = parallelWalls.Where(w =>
                {
                    string n = (w.Name ?? "").ToLowerInvariant();
                    return !n.Contains("storefront") && !n.Contains("generic");
                }).ToList();

                // ---- Doors hosted in those walls with a type comment -------
                List<FamilyInstance> doors = new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_Doors)
                    .WhereElementIsNotElementType().OfType<FamilyInstance>()
                    .Where(d => d.Host != null && parallelIds.Contains(d.Host.Id))
                    .Where(d => { string c = TypeComment(doc, d); return c != null && c.Trim() != ""; })
                    .ToList();

                // ---- Furniture in view, type comment starting with "G" -----
                List<Element> furniture = new FilteredElementCollector(doc, view.Id).OfCategory(BuiltInCategory.OST_Furniture)
                    .WhereElementIsNotElementType()
                    .Where(f => { string c = TypeComment(doc, f); return c != null && c.StartsWith("G"); })
                    .ToList();

                // ---- Tag types ----------------------------------------------
                List<FamilySymbol> symbols = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>().ToList();
                FamilySymbol furnitureTagType = symbols.FirstOrDefault(s => s.Category != null && s.Category.Name == "Furniture Tags");
                FamilySymbol doorTagType = symbols.LastOrDefault(s => s.Category != null && s.Category.Name == "Door Tags");
                FamilySymbol materialTagType = symbols.LastOrDefault(s => s.Category != null && s.Category.Name == "Material Tags");

                List<string> warnings = new List<string>();
                int tagCount = 0;

                using (TransactionGroup tg = new TransactionGroup(doc, "Elevation Tags"))
                {
                    tg.Start();

                    // A work plane is needed to pick points in the view
                    if (view.SketchPlane == null)
                    {
                        using (Transaction t = new Transaction(doc, "Set Work Plane"))
                        {
                            t.Start();
                            view.SketchPlane = SketchPlane.Create(doc, Plane.CreateByNormalAndOrigin(view.ViewDirection.Normalize(), origin));
                            t.Commit();
                        }
                    }

                    XYZ top = uidoc.Selection.PickPoint("Pick TOP point for tag alignment");
                    XYZ bottom = uidoc.Selection.PickPoint("Pick BOTTOM point for tag alignment");
                    double topH = (top - origin).DotProduct(up);
                    double bottomH = (bottom - origin).DotProduct(up);

                    List<double> placedTop = new List<double>();
                    List<double> placedBottom = new List<double>();

                    using (Transaction t = new Transaction(doc, "Place Tags"))
                    {
                        t.Start();
                        if (!wallTagType.IsActive) wallTagType.Activate();

                        // ---- Wall tags -------------------------------------
                        foreach (Wall w in tagWalls)
                            if (PlaceRowTag(doc, view, w, wallTagType, origin, right, up, topH, bottomH, placedTop, placedBottom))
                                tagCount++;

                        // ---- Furniture tags --------------------------------
                        if (furnitureTagType != null)
                        {
                            if (!furnitureTagType.IsActive) furnitureTagType.Activate();
                            foreach (Element f in furniture)
                                if (PlaceRowTag(doc, view, f, furnitureTagType, origin, right, up, topH, bottomH, placedTop, placedBottom))
                                    tagCount++;
                        }
                        else warnings.Add("No Furniture Tag type found in project.");

                        // ---- Door tags + material tags --------------------
                        if (doorTagType != null && materialTagType != null)
                        {
                            if (!doorTagType.IsActive) doorTagType.Activate();
                            if (!materialTagType.IsActive) materialTagType.Activate();
                            foreach (FamilyInstance d in doors)
                            {
                                try
                                {
                                    if (d.IsHidden(view)) continue;
                                    BoundingBoxXYZ bb = d.get_BoundingBox(view);
                                    if (bb == null) continue;
                                    XYZ mid = (bb.Min + bb.Max) / 2.0;
                                    IndependentTag.Create(doc, doorTagType.Id, view.Id, new Reference(d), false, TagOrientation.Horizontal, mid);
                                    IndependentTag.Create(doc, materialTagType.Id, view.Id, new Reference(d), false, TagOrientation.Horizontal,
                                                          new XYZ(mid.X, mid.Y, mid.Z - 1.0));
                                    tagCount += 2;
                                }
                                catch { /* skip doors Revit can't tag here */ }
                            }
                        }
                        else warnings.Add("Required door tag types not found in project.");

                        t.Commit();
                    }

                    tg.Assimilate();
                }

                string msg = "Please Add Keynotes and Check for\nDoor Frame Material Tags if Any.\n\nTags placed: " + tagCount;
                if (warnings.Count > 0) msg += "\n\n" + string.Join("\n", warnings);
                TaskDialog.Show("Success", msg);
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

        // Tag with leader on the nearer row (top / bottom); shifts right if too close to a previous tag.
        private static bool PlaceRowTag(Document doc, View view, Element e, FamilySymbol tagType,
                                        XYZ origin, XYZ right, XYZ up, double topH, double bottomH,
                                        List<double> placedTop, List<double> placedBottom)
        {
            try
            {
                if (e.IsHidden(view)) return false;
                BoundingBoxXYZ bb = e.get_BoundingBox(view);
                if (bb == null) return false;
                XYZ mid = (bb.Min + bb.Max) / 2.0;

                XYZ rel = mid - origin;
                double x = rel.DotProduct(right);
                double y = rel.DotProduct(up);

                bool useTop = Math.Abs(y - topH) < Math.Abs(y - bottomH);
                double rowY = useTop ? topH : bottomH;
                List<double> placed = useTop ? placedTop : placedBottom;
                foreach (double px in placed)
                    if (Math.Abs(px - x) < MinSpacing) x += MinSpacing;
                placed.Add(x);

                XYZ tagPt = origin + right * x + up * rowY;
                IndependentTag tag = IndependentTag.Create(doc, tagType.Id, view.Id, new Reference(e), true, TagOrientation.Horizontal, tagPt);
                if (tag != null && tag.LeaderEndCondition == LeaderEndCondition.Free)
                    tag.SetLeaderEnd(new Reference(e), mid);
                return tag != null;
            }
            catch
            {
                return false;
            }
        }

        private static string TypeComment(Document doc, Element e)
        {
            Element type = doc.GetElement(e.GetTypeId());
            if (type == null) return null;
            Parameter p = type.LookupParameter("Type Comments") ?? type.get_Parameter(BuiltInParameter.ALL_MODEL_TYPE_COMMENTS);
            return p != null ? p.AsString() : null;
        }
    }
}
