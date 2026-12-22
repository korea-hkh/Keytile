using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Keytile.App.Services;
using Microsoft.Win32;

namespace Keytile.App.Views;

public partial class AppPickerDialog : Window
{
    private readonly InstalledAppSearchService _searchService;
    private readonly HashSet<string> _alreadyExcluded;
    private readonly List<AppPickerItem> _allItems = [];

    public List<string> SelectedProcessNames { get; } = [];

    public AppPickerDialog(
        InstalledAppSearchService searchService,
        IEnumerable<string> alreadyExcludedProcesses)
    {
        InitializeComponent();
        _searchService = searchService;
        _alreadyExcluded = alreadyExcludedProcesses
            .Select(ConfigValidator.NormalizeProcessName)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        Loaded += (_, _) =>
        {
            LoadApps(forceRefresh: false);
            SearchBox.Focus();
        };
    }

    private void LoadApps(bool forceRefresh)
    {
        _allItems.Clear();
        var apps = _searchService.GetAllApps(forceRefresh);

        foreach (var app in apps)
        {
            bool excluded = _alreadyExcluded.Contains(app.ProcessName);
            _allItems.Add(new AppPickerItem(app, excluded));
        }

        AppCountText.Text = $"총 {_allItems.Count}개";
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        string query = SearchBox.Text.Trim();
        SearchPlaceholder.Visibility = string.IsNullOrEmpty(query) ? Visibility.Visible : Visibility.Collapsed;
        ClearSearchButton.Visibility = string.IsNullOrEmpty(query) ? Visibility.Collapsed : Visibility.Visible;

        List<AppPickerItem> filtered = string.IsNullOrEmpty(query)
            ? _allItems
            : _allItems.Where(item => InstalledAppSearchService.MatchesQuery(item.Entry, query)).ToList();

        AppsListBox.ItemsSource = filtered;
        EmptyStateText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateAddButton();
    }

    private void UpdateAddButton()
    {
        int count = _allItems.Count(i => i.CanSelect && i.IsSelected);
        AddSelectedButton.IsEnabled = count > 0;
        AddSelectedButton.Content = count > 0 ? $"선택 추가 ({count})" : "선택 추가";
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e) => ApplyFilter();

    private void OnClearSearchClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = string.Empty;
        SearchBox.Focus();
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e) => LoadApps(forceRefresh: true);

    private void OnItemRowClicked(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject dep && FindParentCheckBox(dep) is not null)
            return;

        if (sender is FrameworkElement fe && fe.DataContext is AppPickerItem item && item.CanSelect)
        {
            item.IsSelected = !item.IsSelected;
            UpdateAddButton();
        }
    }

    private void OnItemCheckClick(object sender, RoutedEventArgs e) => UpdateAddButton();

    private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (AppsListBox.SelectedItem is AppPickerItem item && item.CanSelect)
        {
            SelectedProcessNames.Clear();
            SelectedProcessNames.Add(item.Entry.ProcessName);
            DialogResult = true;
            Close();
        }
    }

    private void OnBrowseExeClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "제외할 프로그램 실행 파일(.exe) 선택",
            Filter = "실행 파일 (*.exe)|*.exe"
        };
        if (dlg.ShowDialog(this) != true)
            return;

        string proc = InstalledAppSearchService.ExtractExeProcessName(dlg.FileName);
        if (!string.IsNullOrEmpty(proc))
        {
            SelectedProcessNames.Clear();
            SelectedProcessNames.Add(proc);
            DialogResult = true;
            Close();
        }
    }

    private void OnAddSelectedClick(object sender, RoutedEventArgs e)
    {
        SelectedProcessNames.Clear();
        SelectedProcessNames.AddRange(
            _allItems
                .Where(i => i.CanSelect && i.IsSelected)
                .Select(i => i.Entry.ProcessName));

        if (SelectedProcessNames.Count > 0)
        {
            DialogResult = true;
            Close();
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            DialogResult = false;
            Close();
        }
    }

    private static CheckBox? FindParentCheckBox(DependencyObject? current)
    {
        while (current is not null)
        {
            if (current is CheckBox cb) return cb;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    private sealed class AppPickerItem : INotifyPropertyChanged
    {
        private bool _isSelected;
        private ImageSource? _icon;
        private bool _iconLoaded;

        public AppSearchEntry Entry { get; }
        public bool AlreadyExcluded { get; }
        public bool CanSelect => !AlreadyExcluded;
        public string DisplayName => Entry.DisplayName;

        public bool IsSelected
        {
            get => _isSelected;
            set
            {
                if (_isSelected == value) return;
                _isSelected = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IsSelected)));
            }
        }

        // Lazily extracts native Windows app icon only when virtualized item enters viewport!
        public ImageSource? Icon
        {
            get
            {
                if (!_iconLoaded)
                {
                    _iconLoaded = true;
                    _icon = InstalledAppSearchService.TryExtractAppIcon(Entry.ExecutablePath);
                }
                return _icon;
            }
        }

        public Visibility StatusBadgeVisibility =>
            AlreadyExcluded || Entry.IsRunning ? Visibility.Visible : Visibility.Collapsed;

        public string StatusBadgeText =>
            AlreadyExcluded ? "제외됨" : (Entry.IsRunning ? "실행 중" : string.Empty);

        public event PropertyChangedEventHandler? PropertyChanged;

        public AppPickerItem(AppSearchEntry entry, bool alreadyExcluded)
        {
            Entry = entry;
            AlreadyExcluded = alreadyExcluded;
            _isSelected = alreadyExcluded;
        }
    }
}
