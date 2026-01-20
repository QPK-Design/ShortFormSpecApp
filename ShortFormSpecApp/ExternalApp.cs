using Autodesk.Revit.UI;
using System;
using System.Reflection;

namespace ShortFormSpecApp
{
    public class ExternalApp : IExternalApplication
    {
        public Result OnStartup(UIControlledApplication app)
        {
            const string tabName = "JPS";
            const string panelName = "Tools";

            try
            {
                // Create tab (will throw if it already exists)
                try { app.CreateRibbonTab(tabName); } catch { }

                // Create/get panel
                RibbonPanel panel = null;
                foreach (var p in app.GetRibbonPanels(tabName))
                {
                    if (p.Name == panelName) { panel = p; break; }
                }
                panel ??= app.CreateRibbonPanel(tabName, panelName);

                // Add button
                string assemblyPath = Assembly.GetExecutingAssembly().Location;

                var btnData = new PushButtonData(
                    "JPS_ShortFormSpec",
                    "Short Form Spec\nto Revit",
                    assemblyPath,
                    "ShortFormSpecApp.ShowShortFormSpecWindowCommand" // full class name
                );

                panel.AddItem(btnData);

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("JPS Add-in Startup Error", ex.ToString());
                return Result.Failed;
            }
        }

        public Result OnShutdown(UIControlledApplication app) => Result.Succeeded;
    }
}
