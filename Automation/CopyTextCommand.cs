using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using Autodesk.Revit.UI;
using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;

namespace App
{
    [Transaction(TransactionMode.Manual)]
    public class CopyTextCommand : IExternalCommand
    {
        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                // The list of predefined text options
                List<string> options = new List<string>
                {
                    "DECOR PANEL",
                    "CEILING HEIGHT",
                    "SERVICE AREA CEILING HEIGHT",
                    "U/S OF HEADERWALL",
                    "U/S OF MENU PANELS",
                    "RESTROOM CEILING HEIGHT",
                    "MIRROR"
                };

                // Create a simple WPF window
                Window window = new Window
                {
                    Title = "Select Text to Copy",
                    Width = 350,
                    Height = 300,
                    WindowStartupLocation = WindowStartupLocation.CenterScreen,
                    ResizeMode = ResizeMode.NoResize,
                    Topmost = true
                };

                // Create a ListBox for selection
                System.Windows.Controls.ListBox listBox = new System.Windows.Controls.ListBox
                {
                    Margin = new Thickness(10),
                    ItemsSource = options,
                    FontSize = 14
                };

                // Handle selection change — copy text and close immediately
                listBox.SelectionChanged += (s, e) =>
                {
                    if (listBox.SelectedItem != null)
                    {
                        string selectedText = listBox.SelectedItem.ToString();
                        System.Windows.Clipboard.SetText(selectedText); // Copy to clipboard
                        window.Close();
                    }
                };

                // Set window content
                window.Content = listBox;

                // Show dialog
                window.ShowDialog();

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Error", ex.Message);
                return Result.Failed;
            }
        }
    }
}
