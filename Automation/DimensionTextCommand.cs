using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Windows;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;

// WPF Aliases
using WpfGrid = System.Windows.Controls.Grid;
using WpfStackPanel = System.Windows.Controls.StackPanel;
using WpfComboBox = System.Windows.Controls.ComboBox;
using WpfTextBlock = System.Windows.Controls.TextBlock;
using WpfScrollViewer = System.Windows.Controls.ScrollViewer;
using WpfButton = System.Windows.Controls.Button;
using WpfDockPanel = System.Windows.Controls.DockPanel;
using WpfOrientation = System.Windows.Controls.Orientation;
using WpfHorizontalAlignment = System.Windows.HorizontalAlignment;
using WpfThickness = System.Windows.Thickness;
using WpfVerticalAlignment = System.Windows.VerticalAlignment;

namespace App
{
    [Transaction(TransactionMode.Manual)]
    internal class DimensionTextCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            UIDocument uidoc = commandData.Application.ActiveUIDocument;
            Document doc = uidoc.Document;

            // Collect all dimensions in the active view
            View activeView = doc.ActiveView;
            var dims = new FilteredElementCollector(doc, activeView.Id)
                .OfClass(typeof(Dimension))
                .Cast<Dimension>()
                // ✅ FILTER: exclude dimension strings
                .Where(d => d.Segments == null || d.Segments.Size == 0)
                .ToList();

            if (dims.Count == 0)
            {
                TaskDialog.Show("Info", "No standalone dimensions found in the active view.");
                return Result.Cancelled;
            }

            // Dropdown options
            List<string> belowOptions = new List<string>
            {
                "CEILING HEIGHT",
                "SERVICE AREA CEILING HEIGHT",
                "U/S OF HEADERWALL",
                "U/S OF MENU PANELS",
                "RESTROOM CEILING HEIGHT",
                "MIRROR",
                "NONE"
            };

            // Create WPF window
            Window window = new Window
            {
                Title = "Set Below Text for Dimensions",
                Width = 600,
                Height = 500,
                WindowStartupLocation = WindowStartupLocation.CenterScreen
            };

            WpfGrid grid = new WpfGrid { Margin = new WpfThickness(10) };
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) });
            grid.RowDefinitions.Add(new System.Windows.Controls.RowDefinition { Height = System.Windows.GridLength.Auto });

            // Scrollable stackpanel for dimensions
            WpfScrollViewer scrollViewer = new WpfScrollViewer { VerticalScrollBarVisibility = System.Windows.Controls.ScrollBarVisibility.Auto };
            WpfStackPanel stackPanel = new WpfStackPanel { Orientation = WpfOrientation.Vertical, Margin = new WpfThickness(5) };
            scrollViewer.Content = stackPanel;

            Dictionary<Dimension, WpfComboBox> dimDropdowns = new Dictionary<Dimension, WpfComboBox>();

            foreach (Dimension d in dims)
            {
                string dimValue = d.ValueString ?? "(no value)";
                WpfDockPanel row = new WpfDockPanel { Margin = new WpfThickness(0, 5, 0, 5) };

                WpfTextBlock textBlock = new WpfTextBlock
                {
                    Text = dimValue,
                    Width = 250,
                    VerticalAlignment = WpfVerticalAlignment.Center
                };

                WpfComboBox comboBox = new WpfComboBox
                {
                    Width = 250,
                    ItemsSource = belowOptions,
                    SelectedIndex = belowOptions.IndexOf("NONE")
                };

                System.Windows.Controls.DockPanel.SetDock(textBlock, System.Windows.Controls.Dock.Left);
                row.Children.Add(textBlock);
                row.Children.Add(comboBox);

                stackPanel.Children.Add(row);
                dimDropdowns[d] = comboBox;
            }

            // Buttons
            WpfStackPanel buttonPanel = new WpfStackPanel
            {
                Orientation = WpfOrientation.Horizontal,
                HorizontalAlignment = WpfHorizontalAlignment.Right,
                Margin = new WpfThickness(0, 10, 0, 0)
            };

            WpfButton applyButton = new WpfButton { Content = "Apply", Width = 100, Margin = new WpfThickness(5) };
            WpfButton cancelButton = new WpfButton { Content = "Cancel", Width = 100, Margin = new WpfThickness(5) };
            buttonPanel.Children.Add(applyButton);
            buttonPanel.Children.Add(cancelButton);

            grid.Children.Add(scrollViewer);
            System.Windows.Controls.Grid.SetRow(scrollViewer, 0);
            grid.Children.Add(buttonPanel);
            System.Windows.Controls.Grid.SetRow(buttonPanel, 1);
            window.Content = grid;

            // Handle button clicks
            bool applyClicked = false;
            applyButton.Click += (s, e) => { applyClicked = true; window.Close(); };
            cancelButton.Click += (s, e) => { window.Close(); };

            window.ShowDialog();

            if (!applyClicked) return Result.Cancelled;

            // Apply changes to Revit dimensions
            using (Transaction t = new Transaction(doc, "Set Below Values"))
            {
                t.Start();

                PropertyInfo belowProp = typeof(Dimension).GetProperty(
                    "Below",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

                foreach (var pair in dimDropdowns)
                {
                    Dimension dim = pair.Key;
                    WpfComboBox cb = pair.Value;
                    string selected = cb.SelectedItem as string;

                    if (selected == null || belowProp == null) continue;

                    string valueToSet = selected == "NONE" ? "" : selected;
                    belowProp.SetValue(dim, valueToSet, null);
                }

                t.Commit();
            }

            return Result.Succeeded;
        }
    }
}
