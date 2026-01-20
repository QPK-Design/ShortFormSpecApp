using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Microsoft.Win32;
using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Windows.Data;
using System.Windows.Input;

namespace ShortFormSpecApp
{
    public class MainViewModel : INotifyPropertyChanged
    {
        private readonly UIDocument _uidoc;
        private readonly ExternalEvent _externalEvent;
        private readonly ShortFormSpecExternalEventHandler _handler;

        public ObservableCollection<ViewSheet> Sheets { get; } = new();
        public ICollectionView FilteredSheetsView { get; }

        private string _wordFilePath = "";
        public string WordFilePath
        {
            get => _wordFilePath;
            set { _wordFilePath = value; OnPropertyChanged(); RaiseButtons(); }
        }

        private string _sheetSearchText = "";
        public string SheetSearchText
        {
            get => _sheetSearchText;
            set
            {
                _sheetSearchText = value;
                OnPropertyChanged();
                FilteredSheetsView.Refresh();
            }
        }

        private ViewSheet _selectedSheet;
        public ViewSheet SelectedSheet
        {
            get => _selectedSheet;
            set { _selectedSheet = value; OnPropertyChanged(); RaiseButtons(); }
        }

        public RelayCommand BrowseWordCommand { get; }
        public RelayCommand PlaceCommand { get; }

        public MainViewModel(UIDocument uidoc, ExternalEvent externalEvent, ShortFormSpecExternalEventHandler handler)
        {
            _uidoc = uidoc;
            _externalEvent = externalEvent;
            _handler = handler;

            LoadSheets();

            FilteredSheetsView = CollectionViewSource.GetDefaultView(Sheets);
            FilteredSheetsView.Filter = FilterSheet;

            BrowseWordCommand = new RelayCommand(_ => BrowseWordFile());
            PlaceCommand = new RelayCommand(_ => RaisePlaceRequest(), _ => CanPlace());
        }

        private bool CanPlace()
            => !string.IsNullOrWhiteSpace(WordFilePath) && SelectedSheet != null;

        private void RaiseButtons()
        {
            PlaceCommand?.RaiseCanExecuteChanged();
        }

        private void RaisePlaceRequest()
        {
            // Populate handler request
            _handler.WordPath = WordFilePath;
            _handler.TargetSheetId = SelectedSheet.Id;

            // Invoke Revit-safe action
            _externalEvent.Raise();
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

        public event PropertyChangedEventHandler PropertyChanged;
        private void OnPropertyChanged([CallerMemberName] string name = null)
            => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
