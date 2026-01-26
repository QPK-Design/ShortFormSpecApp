using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.IO;
using System.Collections.Generic;

namespace ShortFormSpecApp
{
    public class MainViewModel : INotifyPropertyChanged
    {
        private readonly UIDocument _uidoc;

        // SINGLE
        private readonly ExternalEvent _singleEvent;
        private readonly ShortFormSpecExternalEventHandler _singleHandler;

        // MULTI
        private readonly ExternalEvent _multiEvent;
        private readonly MultiSpecExternalEventHandler _multiHandler;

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
            set
            {
                _folderPath = value;
                OnPropertyChanged();
                RaiseButtons();
                ScanSpecFolderFromPath(_folderPath);
            }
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

        private string _textBoxWidthIn = "6";
        public string TextBoxWidthIn
        {
            get => _textBoxWidthIn;
            set { _textBoxWidthIn = value; OnPropertyChanged(); RaiseButtons(); }
        }

        private string _pageHeightIn = "6";
        public string PageHeightIn
        {
            get => _pageHeightIn;
            set { _pageHeightIn = value; OnPropertyChanged(); RaiseButtons(); }
        }

        public ObservableCollection<string> FoundSpecFiles { get; } = new();

        public int FoundSpecCount => FoundSpecFiles.Count;
        public string FoundSpecCountText => $"{FoundSpecCount} specifications to be imported.";

        private ViewSheet _selectedSheet;
        public ViewSheet SelectedSheet
        {
            get => _selectedSheet;
            set { _selectedSheet = value; OnPropertyChanged(); RaiseButtons(); }
        }

        // Commands
        public RelayCommand BrowseWordCommand { get; }
        public RelayCommand PlaceCommand { get; }
        public RelayCommand BrowseFolderCommand { get; }
        public RelayCommand PlaceAllCommand { get; }
        public RelayCommand SelectSingleModeCommand { get; }
        public RelayCommand SelectMultiModeCommand { get; }

        public MainViewModel(
            UIDocument uidoc,
            ExternalEvent singleEvent,
            ShortFormSpecExternalEventHandler singleHandler,
            ExternalEvent multiEvent,
            MultiSpecExternalEventHandler multiHandler)
        {
            _uidoc = uidoc;

            _singleEvent = singleEvent;
            _singleHandler = singleHandler;

            _multiEvent = multiEvent;
            _multiHandler = multiHandler;

            FilteredSheetsView = CollectionViewSource.GetDefaultView(Sheets);
            FilteredSheetsView.Filter = FilterSheet;

            LoadSheets();
            ApplySheetFilter();

            SelectSingleModeCommand = new RelayCommand(_ => CurrentMode = SpecMode.Single);
            SelectMultiModeCommand = new RelayCommand(_ => CurrentMode = SpecMode.Multi);

            BrowseWordCommand = new RelayCommand(_ => BrowseWordFile());
            PlaceCommand = new RelayCommand(_ => RaisePlaceSingleRequest(), _ => CanPlaceSingle());

            BrowseFolderCommand = new RelayCommand(_ => BrowseFolder());
            PlaceAllCommand = new RelayCommand(_ => RaisePlaceAllRequest(), _ => CanPlaceMulti());
        }

        private bool CanPlaceSingle()
            => !string.IsNullOrWhiteSpace(WordFilePath)
               && SelectedSheet != null
               && TryGetTextBoxWidthFt(out _)
               && TryGetPageHeightFt(out _);

        private bool CanPlaceMulti()
            => FoundSpecFiles.Count > 0
               && SelectedSheet != null
               && TryGetTextBoxWidthFt(out _)
               && TryGetPageHeightFt(out _);

        private void RaiseButtons()
        {
            PlaceCommand?.RaiseCanExecuteChanged();
            PlaceAllCommand?.RaiseCanExecuteChanged();
        }

        private void RaisePlaceSingleRequest()
        {
            _singleHandler.WordPath = WordFilePath;
            _singleHandler.TargetSheetId = SelectedSheet.Id;

            if (TryGetTextBoxWidthFt(out double w))
                _singleHandler.WrapWidthFt = w;

            if (TryGetPageHeightFt(out double h))
                _singleHandler.PageHeightFt = h;

            _singleEvent.Raise();
        }

        private void RaisePlaceAllRequest()
        {
            if (SelectedSheet == null) return;

            _multiHandler.TargetSheetId = SelectedSheet.Id;

            if (TryGetTextBoxWidthFt(out double w))
                _multiHandler.WrapWidthFt = w;

            if (TryGetPageHeightFt(out double h))
                _multiHandler.PageHeightFt = h;

            // pass all files to multi handler (independent of single)
            _multiHandler.BatchWordPaths = FoundSpecFiles.ToList();

            _multiEvent.Raise();
        }

        // --- sheets ---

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

        private void ApplySheetFilter()
        {
            FilteredSheetsView?.Refresh();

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

        // --- folder scanning ---

        private void RefreshFoundSpecCount()
        {
            OnPropertyChanged(nameof(FoundSpecCount));
            OnPropertyChanged(nameof(FoundSpecCountText));
            RaiseButtons();
        }

        private void ScanSpecFolderFromPath(string rawPath)
        {
            FoundSpecFiles.Clear();

            string folder = (rawPath ?? "").Trim();

            if (folder.StartsWith("\"") && folder.EndsWith("\"") && folder.Length >= 2)
                folder = folder.Substring(1, folder.Length - 2).Trim();

            if (string.IsNullOrWhiteSpace(folder) || !Directory.Exists(folder))
            {
                RefreshFoundSpecCount();
                return;
            }

            try
            {
                foreach (var file in EnumerateDocxSkippingNotUsed(folder))
                    FoundSpecFiles.Add(file);
            }
            catch { }

            RefreshFoundSpecCount();
        }

        private static IEnumerable<string> EnumerateDocxSkippingNotUsed(string root)
        {
            var stack = new Stack<string>();
            stack.Push(root);

            while (stack.Count > 0)
            {
                string dir = stack.Pop();

                string dirName = new DirectoryInfo(dir).Name;
                if (string.Equals(dirName, "not used", StringComparison.OrdinalIgnoreCase))
                    continue;

                IEnumerable<string> files = Enumerable.Empty<string>();
                try { files = Directory.EnumerateFiles(dir, "*.docx", SearchOption.TopDirectoryOnly); } catch { }

                foreach (var f in files)
                    yield return f;

                IEnumerable<string> subdirs = Enumerable.Empty<string>();
                try { subdirs = Directory.EnumerateDirectories(dir); } catch { }

                foreach (var sd in subdirs)
                    stack.Push(sd);
            }
        }

        // --- unit parsing (inches UI -> feet internal) ---

        private static bool TryParsePositiveDouble(string s, out double v)
        {
            v = 0;
            if (string.IsNullOrWhiteSpace(s)) return false;

            if (!double.TryParse(s, out v))
            {
                if (!double.TryParse(s.Replace(',', '.'), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out v))
                    return false;
            }

            return v > 0;
        }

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

        // --- browse word ---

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

        // You said you removed the browse button for folder path; you can keep this unused or delete it.
        private void BrowseFolder()
        {
            var dlg = new Microsoft.Win32.OpenFileDialog
            {
                Title = "Select specification root folder",
                CheckFileExists = false,
                CheckPathExists = true,
                ValidateNames = false,
                FileName = "Select Folder"
            };

            if (dlg.ShowDialog() == true)
            {
                string folder = System.IO.Path.GetDirectoryName(dlg.FileName);

                if (!string.IsNullOrWhiteSpace(folder) && Directory.Exists(folder))
                {
                    FolderPath = folder; // triggers scan
                }
            }
        }

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
