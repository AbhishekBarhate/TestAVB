// ============================================================================
// DUPLICATE STACK  (Walls panel -> "Duplicate Stack")
// ----------------------------------------------------------------------------
// C# version of the old Stack.py (no IronPython needed).
//
//   1. You enter one or more thicknesses in inches ("5, 6, 8").
//   2. You pick a stacked wall in the model.
//   3. For every thickness:
//        - each basic wall type used in the stack is duplicated as
//          "<type>_<thickness>in" with its layers scaled to that thickness
//        - the stacked wall type is duplicated as "<stacked type>_<thickness>in"
//
// MODIFIES THE MODEL: creates wall types only (no walls are changed).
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
    public class StackCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                UIDocument uidoc = commandData.Application.ActiveUIDocument;
                Document doc = uidoc.Document;

                // ---- 1. Thicknesses (inches) ------------------------------
                List<double> thkIn = AskThicknesses();
                if (thkIn == null) return Result.Cancelled;

                // ---- 2. Pick the stacked wall ------------------------------
                Reference picked = uidoc.Selection.PickObject(ObjectType.Element, "Select a stacked wall instance");
                Wall wallInst = doc.GetElement(picked.ElementId) as Wall;
                if (wallInst == null || wallInst.WallType.Kind != WallKind.Stacked)
                {
                    TaskDialog.Show("Duplicate Stack", "Please select a stacked wall.");
                    return Result.Cancelled;
                }

                // Basic wall types of the stack members (bottom to top, as Revit returns them)
                List<WallType> memberTypes = new List<WallType>();
                foreach (ElementId id in wallInst.GetStackedWallMemberIds())
                {
                    Wall seg = doc.GetElement(id) as Wall;
                    if (seg != null) memberTypes.Add(seg.WallType);
                }

                // ---- 3. Duplicate -----------------------------------------
                List<string> existing = new FilteredElementCollector(doc).OfClass(typeof(WallType))
                    .Select(WallTypeTools.TypeName).ToList();
                List<string> report = new List<string>();

                using (Transaction t = new Transaction(doc, "Duplicate Stacked Walls"))
                {
                    t.Start();
                    foreach (double tIn in thkIn)
                    {
                        double tFt = tIn / 12.0;
                        foreach (WallType mt in memberTypes)
                        {
                            WallType dup = WallTypeTools.DuplicateScaled(mt,
                                WallTypeTools.TypeName(mt) + "_" + WallTypeTools.F(tFt * 12, 2) + "in", tFt, existing);
                            report.Add("   " + WallTypeTools.TypeName(dup));
                        }

                        WallType stacked = wallInst.WallType;
                        string stackedName = WallTypeTools.UniqueName(
                            WallTypeTools.TypeName(stacked) + "_" + WallTypeTools.F(tIn, 2) + "in", existing);
                        stacked.Duplicate(stackedName);
                        existing.Add(stackedName);
                        report.Add(stackedName);
                    }
                    t.Commit();
                }

                TaskDialog.Show("Success", "Stackwalls Duplicated Successfully.\n\n" + string.Join("\n", report));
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

        // Comma-separated inches. Empty / invalid input -> 8" (as before). Closing the window -> cancel.
        private static List<double> AskThicknesses()
        {
            using (WinForms.Form f = FormKit.NewForm("Enter Wall Thicknesses (inches)", 300, 150))
            {
                FormKit.AddLabel(f, "Enter comma-separated thicknesses (inches):", 10, 10, 280);
                WinForms.TextBox tb = FormKit.AddTextBox(f, "", 10, 34, 260);
                FormKit.AddButton(f, "OK", 110, 70, WinForms.DialogResult.OK);
                if (f.ShowDialog() != WinForms.DialogResult.OK) return null;

                List<double> vals = WallTypeTools.ParseNumbers(tb.Text, false);
                if (vals.Count == 0)
                {
                    WinForms.MessageBox.Show("Invalid input. Using default [8] inches.");
                    vals.Add(8.0);
                }
                return vals;
            }
        }
    }
}
