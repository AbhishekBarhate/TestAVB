using System;
using System.IO;
using System.Reflection;
using System.Windows.Media.Imaging;
using Autodesk.Revit.UI;

namespace App
{
    public class App : IExternalApplication
    {
        public Result OnStartup(UIControlledApplication application)
        {
            try
            {
                string tabName = "Automation";
                string panelName = "Walls";

                // Create ribbon tab if it doesn't exist
                try { application.CreateRibbonTab(tabName); } catch { }

                // Create ribbon panel or get existing
                RibbonPanel panel = null;
                try
                {
                    panel = application.CreateRibbonPanel(tabName, panelName);
                }
                catch
                {
                    foreach (var p in application.GetRibbonPanels(tabName))
                        if (p.Name == panelName) { panel = p; break; }
                }

                string assemblyPath = Assembly.GetExecutingAssembly().Location;

                // Create push button to run Python script
                PushButtonData runButton = new PushButtonData(
                    "RunCreate",
                    "Create",
                    assemblyPath,
                    "App.Command"
                );

                // Load icon if exists
                string iconPath = Path.Combine(Path.GetDirectoryName(assemblyPath), "icon.png");
                if (File.Exists(iconPath))
                    runButton.LargeImage = new BitmapImage(new Uri(iconPath));

                panel.AddItem(runButton);

                // Create push button for Duplicate Stack
                PushButtonData duplicateStackButton = new PushButtonData(
                    "DuplicateStack",
                    "Duplicate\nStack",
                    assemblyPath,
                    "App.StackCommand" // Make sure you have this class implemented
                );

                // Load icon if exists
                string stackIconPath = Path.Combine(Path.GetDirectoryName(assemblyPath), "stack.png");
                if (File.Exists(stackIconPath))
                    duplicateStackButton.LargeImage = new BitmapImage(new Uri(stackIconPath));

                panel.AddItem(duplicateStackButton);

                // Create push button for Duplicate Basic
                PushButtonData duplicateBasicButton = new PushButtonData(
                    "DuplicateBasic",
                    "Duplicate\nBasic",
                    assemblyPath,
                    "App.BasicCommand" // Make sure you have this class implemented
                );

                // Load icon if exists
                string basicIconPath = Path.Combine(Path.GetDirectoryName(assemblyPath), "basic.png");
                if (File.Exists(basicIconPath))
                    duplicateBasicButton.LargeImage = new BitmapImage(new Uri(basicIconPath));

                panel.AddItem(duplicateBasicButton);

                // Create new ribbon panel "Dimension and Annotation"
                string dimPanelName = "Dimension and Annotation";
                RibbonPanel dimPanel = null;
                try
                {
                    dimPanel = application.CreateRibbonPanel(tabName, dimPanelName);
                }
                catch
                {
                    foreach (var p in application.GetRibbonPanels(tabName))
                        if (p.Name == dimPanelName) { dimPanel = p; break; }
                }

                // Create push button for Auto Dimension (whole floor plan, one click)
                PushButtonData autoDimButton = new PushButtonData(
                    "AutoDimension",
                    "Auto\nDimension",
                    assemblyPath,
                    "App.AutoWallDimensionCommand"
                );
                autoDimButton.ToolTip = "Automatically dimensions all walls in the active floor plan: " +
                                        "exterior in-to-in chains + overall, door/window openings, " +
                                        "and in-to-in strings inside rooms. Re-running replaces the previous auto-dimensions.";

                // Uses autodimension.png if present, otherwise the shared dimension icon
                string autoDimIconPath = Path.Combine(Path.GetDirectoryName(assemblyPath), "autodimension.png");
                if (!File.Exists(autoDimIconPath))
                    autoDimIconPath = Path.Combine(Path.GetDirectoryName(assemblyPath), "dimension.png");
                if (File.Exists(autoDimIconPath))
                    autoDimButton.LargeImage = new BitmapImage(new Uri(autoDimIconPath));

                dimPanel.AddItem(autoDimButton);

                // Create push button for EQ Text
                PushButtonData EQTextButton = new PushButtonData(
                    "EQText",
                    "EQ\nText",
                    assemblyPath,
                    "App.EQTextCommand" // Make sure you have this class implemented
                );

                // Load icon if exists
                string EQTextIconPath = Path.Combine(Path.GetDirectoryName(assemblyPath), "EQText.png");
                if (File.Exists(EQTextIconPath))
                    EQTextButton.LargeImage = new BitmapImage(new Uri(EQTextIconPath));

                dimPanel.AddItem(EQTextButton);

                // Create push button for Elevation Tags
                PushButtonData ElevationTagsButton = new PushButtonData(
                    "ElevationTags",
                    "Elevation\nTags",
                    assemblyPath,
                    "App.ElevationTagsCommand" // Make sure you have this class implemented
                );

                // Load icon if exists
                string ElevationTagsIconPath = Path.Combine(Path.GetDirectoryName(assemblyPath), "elevationtags.png");
                if (File.Exists(ElevationTagsIconPath))
                    ElevationTagsButton.LargeImage = new BitmapImage(new Uri(ElevationTagsIconPath));

                dimPanel.AddItem(ElevationTagsButton);

                // --- Create SplitButton for Dimension Text and Copy Text ---
                SplitButtonData dimTextSplitData = new SplitButtonData("DimensionTextSplit", "Dimension\nText");
                SplitButton dimTextSplitButton = dimPanel.AddItem(dimTextSplitData) as SplitButton;

                // Create sub-buttons
                PushButtonData dimensionTextButtonData = new PushButtonData(
                    "DimensionText",
                    "Dimension\nText",
                    assemblyPath,
                    "App.DimensionTextCommand"
                );

                PushButtonData copyTextButtonData = new PushButtonData(
                    "CopyText",
                    "Copy\nText",
                    assemblyPath,
                    "App.CopyTextCommand" // <-- implement this class
                );

                // Load shared icon for both buttons (dimension.png)
                string sharedIconPath = Path.Combine(Path.GetDirectoryName(assemblyPath), "dimensiontext.png");
                if (File.Exists(sharedIconPath))
                {
                    Uri uri = new Uri(sharedIconPath, UriKind.Absolute);
                    BitmapImage image = new BitmapImage();
                    image.BeginInit();
                    image.UriSource = uri;
                    image.CacheOption = BitmapCacheOption.OnLoad;
                    image.EndInit();

                    // Assign same image to both buttons
                    dimensionTextButtonData.LargeImage = image;
                    copyTextButtonData.LargeImage = image;
                }

                // Add both sub-buttons to the split button
                PushButton dimTextBtn = dimTextSplitButton.AddPushButton(dimensionTextButtonData);
                PushButton copyTextBtn = dimTextSplitButton.AddPushButton(copyTextButtonData);

                // Optional: set split button’s default icon (will use the first one’s)
                if (File.Exists(sharedIconPath))
                {
                    dimTextBtn.LargeImage = new BitmapImage(new Uri(sharedIconPath, UriKind.Absolute));
                }

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Error", ex.ToString());
                return Result.Failed;
            }
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            return Result.Succeeded;
        }
    }
}
