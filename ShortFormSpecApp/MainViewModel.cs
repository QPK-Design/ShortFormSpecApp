using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Data;

namespace ShortFormSpecApp
{
    public class MainViewModel : INotifyPropertyChanged
    {
        private readonly UIDocument _uidoc;
        private readonly ExternalEvent _externalEvent;
        private readonly ShortFormSpecExternalEventHandler _handler;

        public ObservableCollection<ViewSheet> Sheets { get; } = new();
        public ICollectionView FilteredSheetsView { get; }

        private SpecMode _currentMode = SpecMode.Single;
        public SpecMode CurrentMode
        {
            get => _currentMode;
            set { _currentMode = value; OnPropertyChanged(); }
        }

        private string _wordFilePath = "";
        public string WordFilePath
        {
            get => _wordFilePath;
            set { _wordFilePath = value; OnPropertyChanged(); RaiseButtons(); }
        }

        private string _folderPath = "";
        public string FolderPath
        {
            get => _folderPath;
            set { _folderPath = value; OnPropertyChanged(); RaiseButtons(); }
        }

        private string _sheetSearchText = "";
        public string SheetSearchText
        {
            get => _sheetSearchText;
            set
            {
                _sheetSearchText = value;
                OnPropertyChanged();
                ApplySheetFilter();
            }
        }

        // -------------------
        // Text box width
        // -------------------

        private string _textBoxWidthIn = "6";
        public string TextBoxWidthIn
        {
            get => _textBoxWidthIn;
            set { _textBoxWidthIn = value; OnPropertyChanged(); RaiseButtons(); }
        }

        // -------------------
        // Page height
        // -------------------

        private string _pageHeightIn = "6";
        public string PageHeightIn
        {
            get => _pageHeightIn;
            set { _pageHeightIn = value; OnPropertyChanged(); RaiseButtons(); }
        }

        private static bool TryParsePositiveDouble(string s, out double v)
        {
            v = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;

            // allow both "2.5" and "2,5" depending on locale
            if (!double.TryParse(s, out v))
            {
                if (!double.TryParse(s.Replace(',', '.'), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out v))
                    return false;
            }

            return v > 0;
        }

        private void ApplySheetFilter()
        {
            FilteredSheetsView?.Refresh();

            // If the selected sheet is filtered out, pick the first visible sheet
            if (FilteredSheetsView == null) return;

            var visible = FilteredSheetsView.Cast<ViewSheet>().ToList();
            if (visible.Count == 0)
            {
                SelectedSheet = null;
                return;
            }

            if (SelectedSheet == null || !visible.Contains(SelectedSheet))
                SelectedSheet = visible[0];
        }


        // Converts the inches-only UI inputs into feet (Revit internal units expectation in your handler)
        private bool TryGetTextBoxWidthFt(out double widthFt)
            => TryParsePositiveDoubleToFeet(TextBoxWidthIn, out widthFt);

        private bool TryGetPageHeightFt(out double heightFt)
            => TryParsePositiveDoubleToFeet(PageHeightIn, out heightFt);

        private static bool TryParsePositiveDoubleToFeet(string inchesStr, out double valueFt)
        {
            valueFt = 0;

            if (!TryParsePositiveDouble(inchesStr, out double inches))
                return false;

            valueFt = inches / 12.0;
            return valueFt > 0;
        }



        private ViewSheet _selectedSheet;
        public ViewSheet SelectedSheet
        {
            get => _selectedSheet;
            set { _selectedSheet = value; OnPropertyChanged(); RaiseButtons(); }
        }

        // Existing single-doc commands
        public RelayCommand BrowseWordCommand { get; }
        public RelayCommand PlaceCommand { get; }

        // New multi-doc commands (step 1 = UI only)
        public RelayCommand BrowseFolderCommand { get; }
        public RelayCommand PlaceAllCommand { get; }

        // Sidebar navigation commands
        public RelayCommand SelectSingleModeCommand { get; }
        public RelayCommand SelectMultiModeCommand { get; }


        public MainViewModel(UIDocument uidoc, ExternalEvent externalEvent, ShortFormSpecExternalEventHandler handler)
        {
            _uidoc = uidoc;
            _externalEvent = externalEvent;
            _handler = handler;

            // Create the view FIRST
            FilteredSheetsView = CollectionViewSource.GetDefaultView(Sheets);
            FilteredSheetsView.Filter = FilterSheet;

            // Now load sheets into the collection
            LoadSheets();

            // Ensure view + selection are consistent on startup
            ApplySheetFilter();

            // Mode switching
            SelectSingleModeCommand = new RelayCommand(_ => CurrentMode = SpecMode.Single);
            SelectMultiModeCommand = new RelayCommand(_ => CurrentMode = SpecMode.Multi);

            // Single-doc
            BrowseWordCommand = new RelayCommand(_ => BrowseWordFile());
            PlaceCommand = new RelayCommand(_ => RaisePlaceRequest(), _ => CanPlaceSingle());

            // Multi-doc
            BrowseFolderCommand = new RelayCommand(_ => BrowseFolder());
            PlaceAllCommand = new RelayCommand(_ => RaisePlaceAllRequest_Placeholder(), _ => CanPlaceMulti());
        }


        private bool CanPlaceSingle()
            => !string.IsNullOrWhiteSpace(WordFilePath)
               && SelectedSheet != null
               && TryGetTextBoxWidthFt(out _)
               && TryGetPageHeightFt(out _);

        private bool CanPlaceMulti()
            => !string.IsNullOrWhiteSpace(FolderPath)
               && SelectedSheet != null
               && TryGetTextBoxWidthFt(out _)
               && TryGetPageHeightFt(out _);



        private void RaiseButtons()
        {
            PlaceCommand?.RaiseCanExecuteChanged();
            PlaceAllCommand?.RaiseCanExecuteChanged();
        }

        private void RaisePlaceRequest()
        {
            _handler.WordPath = WordFilePath;
            _handler.TargetSheetId = SelectedSheet.Id;

            if (TryGetTextBoxWidthFt(out double w))
                _handler.WrapWidthFt = w;

            if (TryGetPageHeightFt(out double h))
                _handler.PageHeightFt = h;

            _externalEvent.Raise();
        }


        /// <summary>
        /// Step 1: UI only. This is a placeholder so the button is wired.
        /// Step 2: we'll add a new handler mode + loop through docx files in FolderPath.
        /// </summary>
        private void RaisePlaceAllRequest_Placeholder()
        {
            Autodesk.Revit.UI.TaskDialog.Show(
                "Multiple Spec to Revit",
                "Step 1 complete: UI is wired.\n\nNext step: implement folder scan (*.docx) + placing on sheet."
            );
        }

        private void LoadSheets()
        {
            Sheets.Clear();

            var doc = _uidoc.Document;
            var allSheets = new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSheet))
                .Cast<ViewSheet>()
                .Where(s => !s.IsPlaceholder)
                .OrderBy(s => s.SheetNumber)
                .ToList();

            foreach (var s in allSheets)
                Sheets.Add(s);

            SelectedSheet = Sheets.FirstOrDefault();
        }

        private bool FilterSheet(object obj)
        {
            if (obj is not ViewSheet s) return false;

            if (string.IsNullOrWhiteSpace(SheetSearchText))
                return true;

            string q = SheetSearchText.Trim().ToLowerInvariant();
            return (s.SheetNumber ?? "").ToLowerInvariant().Contains(q)
                || (s.Name ?? "").ToLowerInvariant().Contains(q);
        }

        private void BrowseWordFile()
        {
            var ofd = new OpenFileDialog
            {
                Title = "Select spec Word document",
                Filter = "Word Documents (*.doc;*.docx)|*.doc;*.docx",
                Multiselect = false
            };

            if (ofd.ShowDialog() == true)
                WordFilePath = ofd.FileName;
        }

        private void BrowseFolder()
        {
            var dlg = new OpenFileDialog
            {
                Title = "Select any file in the spec folder",
                Filter = "Word Documents (*.docx)|*.docx",
                Multiselect = false,
                CheckFileExists = true
            };

            if (dlg.ShowDialog() == true)
            {
                FolderPath = System.IO.Path.GetDirectoryName(dlg.FileName);
            }
        }


        public event PropertyChangedEventHandler PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
