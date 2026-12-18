using System;
using System.Collections.Generic;
using Autodesk.Revit.UI;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI.Selection;

namespace App
{
    [Autodesk.Revit.Attributes.Transaction(Autodesk.Revit.Attributes.TransactionMode.Manual)]
    public class EQTextCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;

            try
            {
                // Prompt user to select dimensions
                IList<Reference> selectedRefs = uidoc.Selection.PickObjects(ObjectType.Element, new DimensionSelectionFilter(), "Select dimensions to replace with EQ");

                using (Transaction t = new Transaction(doc, "Replace Dimension Text with EQ"))
                {
                    t.Start();

                    foreach (Reference r in selectedRefs)
                    {
                        Dimension dim = doc.GetElement(r) as Dimension;
                        if (dim == null) continue;

                        // Replace value text with "EQ"
                        dim.ValueOverride = "EQ";
                    }

                    t.Commit();
                }

                return Result.Succeeded;
            }
            catch (Autodesk.Revit.Exceptions.OperationCanceledException)
            {
                // User cancelled selection
                return Result.Cancelled;
            }
            catch (Exception ex)
            {
                message = ex.Message;
                return Result.Failed;
            }
        }

        // Custom selection filter that only allows Dimension elements
        public class DimensionSelectionFilter : ISelectionFilter
        {
            public bool AllowElement(Element elem)
            {
                return elem is Dimension;
            }

            public bool AllowReference(Reference reference, XYZ position)
            {
                return true;
            }
        }
    }
}
