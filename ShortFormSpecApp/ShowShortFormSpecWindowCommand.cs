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

        // SINGLE
        private static ShortFormSpecExternalEventHandler _singleHandler;
        private static ExternalEvent _singleEvent;

        // MULTI
        private static MultiSpecExternalEventHandler _multiHandler;
        private static ExternalEvent _multiEvent;

        public Result Execute(ExternalCommandData commandData, ref string message, ElementSet elements)
        {
            try
            {
                var uiapp = commandData.Application;
                var uidoc = uiapp.ActiveUIDocument;

                if (_window == null || !_window.IsLoaded)
                {
                    _singleHandler = new ShortFormSpecExternalEventHandler();
                    _singleEvent = ExternalEvent.Create(_singleHandler);

                    _multiHandler = new MultiSpecExternalEventHandler();
                    _multiEvent = ExternalEvent.Create(_multiHandler);

                    var vm = new MainViewModel(uidoc, _singleEvent, _singleHandler, _multiEvent, _multiHandler);

                    _window = new MainWindow
                    {
                        DataContext = vm,
                        WindowStartupLocation = System.Windows.WindowStartupLocation.CenterScreen
                    };

                    _window.Closed += (s, e) =>
                    {
                        _window = null;

                        _singleEvent = null;
                        _singleHandler = null;

                        _multiEvent = null;
                        _multiHandler = null;
                    };

                    _window.Show(); // MODELESS ✅
                }
                else
                {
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
