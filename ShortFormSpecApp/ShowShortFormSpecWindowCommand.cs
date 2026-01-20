using Autodesk.Revit.Attributes;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using System;

namespace ShortFormSpecApp
{
    [Transaction(TransactionMode.Manual)]
    public class ShowShortFormSpecWindowCommand : IExternalCommand
    {
        private static MainWindow _window;
        private static ShortFormSpecExternalEventHandler _handler;
        private static ExternalEvent _externalEvent;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                var uiapp = commandData.Application;
                var uidoc = uiapp.ActiveUIDocument;

                if (_window == null || !_window.IsLoaded)
                {
                    _handler = new ShortFormSpecExternalEventHandler();
                    _externalEvent = ExternalEvent.Create(_handler);

                    var vm = new MainViewModel(uidoc, _externalEvent, _handler);

                    _window = new MainWindow
                    {
                        DataContext = vm,
                        WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen
                    };

                    _window.Closed += (s, e) =>
                    {
                        // allow reopening cleanly
                        _window = null;
                        _externalEvent = null;
                        _handler = null;
                    };

                    _window.Show(); // MODELSS ✅
                }
                else
                {
                    // If already open, bring it to front
                    _window.Activate();
                }

                return Result.Succeeded;
            }
            catch (Exception ex)
            {
                TaskDialog.Show("Short Form Spec", ex.ToString());
                return Result.Failed;
            }
        }
    }
}
