// ============================================================================
// Shared helpers for the wall tools (Create, Duplicate Stack, Duplicate Basic)
// and a few small WinForms building blocks used by their dialogs.
// ============================================================================

using System;
using System.Collections.Generic;
using System.Globalization;
using Autodesk.Revit.DB;
using WinForms = System.Windows.Forms;
using Drawing = System.Drawing;

namespace App
{
    internal static class WallTypeTools
    {
        // Type name from SYMBOL_NAME_PARAM, falling back to Element.Name
        public static string TypeName(Element e)
        {
            try
            {
                Parameter p = e.get_Parameter(BuiltInParameter.SYMBOL_NAME_PARAM);
                string s = p != null ? p.AsString() : null;
                if (!string.IsNullOrEmpty(s)) return s;
            }
            catch { }
            return e.Name;
        }

        // "5, 6,8.5" -> [5, 6, 8.5]
        // strict = true  -> returns null if any entry is not a number
        // strict = false -> invalid entries are skipped
        public static List<double> ParseNumbers(string text, bool strict)
        {
            List<double> list = new List<double>();
            foreach (string part in (text ?? "").Split(','))
            {
                string t = part.Trim();
                if (t.Length == 0) continue;
                double v;
                if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out v)) list.Add(v);
                else if (strict) return null;
            }
            return list;
        }

        // Fixed decimals, always with a dot (e.g. F(0.41667, 4) -> "0.4167")
        public static string F(double v, int decimals)
        {
            return v.ToString("F" + decimals, CultureInfo.InvariantCulture);
        }

        // Same text the old Python produced with str(round(v, 4)), e.g. 0.4167 / 0.5 / 1.0
        public static string Round4Text(double v)
        {
            string s = Math.Round(v, 4).ToString("R", CultureInfo.InvariantCulture);
            if (s.IndexOf('.') < 0 && s.IndexOf('E') < 0) s += ".0";
            return s;
        }

        // "Name", "Name (1)", "Name (2)" ... - first one not in 'existing'
        public static string UniqueName(string name, ICollection<string> existing)
        {
            string final = name;
            int counter = 1;
            while (existing.Contains(final))
            {
                final = name + " (" + counter + ")";
                counter++;
            }
            return final;
        }

        // Duplicates a wall type and scales every layer so the total width = widthFt.
        // MODIFIES THE MODEL - call inside a transaction.
        public static WallType DuplicateScaled(WallType baseType, string newName, double widthFt, List<string> existing)
        {
            string final = UniqueName(newName, existing);
            WallType nt = (WallType)baseType.Duplicate(final);

            CompoundStructure cs = nt.GetCompoundStructure();
            if (cs != null)
            {
                double oldWidth = cs.GetWidth();
                if (oldWidth > 0)
                {
                    double scale = widthFt / oldWidth;
                    for (int i = 0; i < cs.LayerCount; i++)
                        cs.SetLayerWidth(i, cs.GetLayerWidth(i) * scale);
                    nt.SetCompoundStructure(cs);
                }
            }
            existing.Add(final);
            return nt;
        }
    }

    // ------------------------------------------------------------------
    // Tiny WinForms helpers (dialogs are built in code, like the old scripts)
    // ------------------------------------------------------------------
    internal static class FormKit
    {
        public static WinForms.Form NewForm(string title, int width, int height)
        {
            return new WinForms.Form
            {
                Text = title,
                Width = width,
                Height = height,
                StartPosition = WinForms.FormStartPosition.CenterScreen,
                FormBorderStyle = WinForms.FormBorderStyle.FixedDialog,
                MaximizeBox = false,
                MinimizeBox = false
            };
        }

        public static WinForms.Label AddLabel(WinForms.Form f, string text, int left, int top, int width)
        {
            WinForms.Label l = new WinForms.Label { Text = text, Left = left, Top = top, Width = width };
            f.Controls.Add(l);
            return l;
        }

        public static WinForms.TextBox AddTextBox(WinForms.Form f, string text, int left, int top, int width)
        {
            WinForms.TextBox t = new WinForms.TextBox { Text = text, Left = left, Top = top, Width = width };
            f.Controls.Add(t);
            return t;
        }

        public static WinForms.Button AddButton(WinForms.Form f, string text, int left, int top, WinForms.DialogResult result)
        {
            WinForms.Button b = new WinForms.Button { Text = text, Left = left, Top = top, DialogResult = result };
            f.Controls.Add(b);
            if (result == WinForms.DialogResult.OK) f.AcceptButton = b;
            if (result == WinForms.DialogResult.Cancel) f.CancelButton = b;
            return b;
        }

        public static WinForms.ComboBox AddCombo(WinForms.Form f, IEnumerable<string> items, int left, int top, int width)
        {
            WinForms.ComboBox c = new WinForms.ComboBox
            {
                Left = left, Top = top, Width = width,
                DropDownStyle = WinForms.ComboBoxStyle.DropDownList
            };
            foreach (string s in items) c.Items.Add(s);
            if (c.Items.Count > 0) c.SelectedIndex = 0;
            f.Controls.Add(c);
            return c;
        }

        public static Drawing.Point P(int x, int y) { return new Drawing.Point(x, y); }
    }
}
