// ============================================================================
// DUPLICATE BASIC  (Walls panel -> "Duplicate Basic")
// ----------------------------------------------------------------------------
// C# version of the old Basic.py (no IronPython needed).
//
//   1. You pick a basic wall type and enter thicknesses in inches ("5, 6, 8").
//   2. The type is duplicated once per thickness as "<type>_<thickness>in",
//      with every layer scaled so the total width matches.
//
// MODIFIES THE MODEL: creates wall types only.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using WinForms = System.Windows.Forms;

namespace App
{
    [Transaction(TransactionMode.Manual)]
    public class BasicCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                Document doc = commandData.Application.ActiveUIDocument.Document;

                List<WallType> allTypes = new FilteredElementCollector(doc).OfClass(typeof(WallType)).Cast<WallType>().ToList();
                List<WallType> basicTypes = allTypes.Where(wt => wt.Kind == WallKind.Basic).ToList();
                if (basicTypes.Count == 0)
                {
                    TaskDialog.Show("Duplicate Basic", "No basic wall types found in this project.");
                    return Result.Cancelled;
                }

                // ---- Dialog -----------------------------------------------
                WallType selected;
                List<double> thkIn;
                if (!Ask(basicTypes, out selected, out thkIn))
                {
                    WinForms.MessageBox.Show("Operation cancelled.");
                    return Result.Cancelled;
                }
                if (thkIn.Count == 0)
                {
                    WinForms.MessageBox.Show("Invalid thickness input. Using default [8].");
                    thkIn.Add(8.0);
                }

                // ---- Duplicate --------------------------------------------
                List<string> existing = allTypes.Select(WallTypeTools.TypeName).ToList();
                List<string> created = new List<string>();
                using (Transaction t = new Transaction(doc, "Duplicate Basic Wall Types"))
                {
                    t.Start();
                    foreach (double tIn in thkIn)
                    {
                        double tFt = tIn / 12.0;
                        WallType nt = WallTypeTools.DuplicateScaled(selected,
                            WallTypeTools.TypeName(selected) + "_" + WallTypeTools.F(tFt * 12, 2) + "in", tFt, existing);
                        created.Add(WallTypeTools.TypeName(nt));
                    }
                    t.Commit();
                }

                TaskDialog.Show("Success", "Walls Duplicated Successfully.\n\n" + string.Join("\n", created));
                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Error", ex.ToString());
                message = ex.Message;
                return Result.Failed;
            }
        }

        private static bool Ask(List<WallType> types, out WallType selected, out List<double> thicknessesIn)
        {
            selected = null;
            thicknessesIn = null;
            using (WinForms.Form f = FormKit.NewForm("Duplicate Basic Wall", 360, 200))
            {
                FormKit.AddLabel(f, "Select Basic Wall Type:", 10, 10, 320);
                WinForms.ComboBox combo = FormKit.AddCombo(f, types.Select(WallTypeTools.TypeName), 10, 34, 320);
                FormKit.AddLabel(f, "Enter thicknesses (comma-separated, in inches):", 10, 65, 320);
                WinForms.TextBox tb = FormKit.AddTextBox(f, "", 10, 88, 320);
                FormKit.AddButton(f, "OK", 90, 120, WinForms.DialogResult.OK);
                FormKit.AddButton(f, "Cancel", 180, 120, WinForms.DialogResult.Cancel);

                if (f.ShowDialog() != WinForms.DialogResult.OK || combo.SelectedIndex < 0) return false;
                selected = types[combo.SelectedIndex];
                thicknessesIn = WallTypeTools.ParseNumbers(tb.Text, false);
                return true;
            }
        }
    }
}
