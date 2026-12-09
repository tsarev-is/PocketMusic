using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Automation;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.VisualTree;
using PocketMusic.Core.Platform;
using PocketMusic.DesignSystem;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Views;

public partial class MainView : UserControl
{
    private AccessGateViewModel? _gate;
    private SafetyOverlaysViewModel? _safety;
    private readonly SheetHost _sheets = new();
    private ImportSheetViewModel? _importSheet;
    private BottomSheet? _importBottomSheet;
    private FolderStepViewModel? _folders;
    private SnackbarHost? _snackbarHost;
    private TopLevel? _topLevel;

    public MainView()
    {
        InitializeComponent();
        MenuButton.Click += (_, _) => ShowMenu();

        // The sheet host keeps the page under the modal layer and gives focus back to the button that opened a sheet.
        Content = null;
        _sheets.Page = Page;
        Content = _sheets;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        Disconnect();
        if (this.IsAttachedToVisualTree())
        {
            Connect();
        }
        else
        {
            ConnectImport();
        }
    }

    /// <summary>
    /// Listens to the view models while the screen is in the tree. They are singletons that outlive the screen, so a subscription
    /// that stayed would keep a screen that is gone alive and keep it reacting.
    /// </summary>
    private void Connect()
    {
        var model = DataContext as MainViewModel;
        _gate = model?.AccessGate;
        if (_gate is not null)
        {
            _gate.PropertyChanged += OnGateChanged;
        }

        _safety = model?.Safety;
        if (_safety is not null)
        {
            _safety.DatabaseProblem.PropertyChanged += OnGateChanged;
            _safety.RestoreOffer.PropertyChanged += OnGateChanged;
            _safety.Restore.PropertyChanged += OnGateChanged;
        }

        _folders = model?.FolderStep;
        if (_folders is not null)
        {
            _folders.PropertyChanged += OnGateChanged;
        }

        ConnectImport();
        _sheets.Closed += OnSheetClosed;
        UpdateCovered();
    }

    private void Disconnect()
    {
        if (_gate is not null)
        {
            _gate.PropertyChanged -= OnGateChanged;
            _gate = null;
        }

        if (_safety is not null)
        {
            _safety.DatabaseProblem.PropertyChanged -= OnGateChanged;
            _safety.RestoreOffer.PropertyChanged -= OnGateChanged;
            _safety.Restore.PropertyChanged -= OnGateChanged;
            _safety = null;
        }

        if (_folders is not null)
        {
            _folders.PropertyChanged -= OnGateChanged;
            _folders = null;
        }

        if (_importSheet is not null)
        {
            _importSheet.PropertyChanged -= OnImportSheetChanged;
            _importSheet = null;
        }

        _sheets.Closed -= OnSheetClosed;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);

        // The system back gesture reaches the top level first: a restore layer that is open closes, one layer per gesture.
        _topLevel = TopLevel.GetTopLevel(this);
        if (_topLevel is not null)
        {
            _topLevel.BackRequested += OnBackRequested;
        }

        (Ui.Service<IImportPicker>() as AvaloniaImportPicker)?.Attach(_topLevel);
        Connect();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Disconnect();
        if (_topLevel is not null)
        {
            _topLevel.BackRequested -= OnBackRequested;
            (Ui.Service<IImportPicker>() as AvaloniaImportPicker)?.Attach(null);
            _topLevel = null;
        }

        base.OnDetachedFromVisualTree(e);
    }

    /// <summary>
    /// Closes exactly one layer of the restore screen (its password sheet first).
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the back gesture was used.
    /// </returns>
    public bool HandleBack()
    {
        if (_safety?.HandleBack() == true)
        {
            return true;
        }

        if (_folders?.HandleBack() == true)
        {
            return true;
        }

        if (_importSheet?.HandleBack() == true)
        {
            return true;
        }

        return _sheets.TryCloseTop();
    }

    private void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (HandleBack())
        {
            e.Handled = true;
        }
    }

    private void OnGateChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(AccessGateViewModel.IsVisible) or nameof(RestoreViewModel.IsOpen))
        {
            UpdateCovered();
        }
    }

    /// <summary>
    /// While the access screen or a data safety screen is shown, the content under it is out of reach for touch, keyboard and the screen reader.
    /// </summary>
    /// <remarks>
    /// Hidden, not only disabled: a raw accessibility view on a container still exposes its children to TalkBack.
    /// </remarks>
    private void UpdateCovered()
    {
        var covered = _gate?.IsVisible == true || _safety?.IsAnyVisible == true || _folders?.IsVisible == true;
        foreach (Control control in new Control[] { ScanStatus, ImportStatus, Below })
        {
            control.IsVisible = !covered;
        }
    }

    /// <summary>
    /// Connects what belongs to the import: the entry points, the sheet and the snackbars.
    /// </summary>
    private void ConnectImport()
    {
        var model = DataContext as MainViewModel;
        if (_importSheet is null && model?.ImportStatus?.Sheet is { } importSheet && this.IsAttachedToVisualTree())
        {
            _importSheet = importSheet;
            _importSheet.PropertyChanged += OnImportSheetChanged;
        }

        MenuButton.IsVisible = model?.ImportEntry is not null;
        AutomationProperties.SetName(MenuButton, ImportTexts.More);
        if (model?.ImportEntry is { } entry)
        {
            Overview.SetEmptyAction(ImportTexts.AddFiles, entry.AddFilesCommand, ImportTexts.FindMusic, entry.FindMusicCommand);
        }

        if (_snackbarHost is not null)
        {
            Page.Children.Remove(_snackbarHost);
            _snackbarHost = null;
        }

        if (model?.Snackbars is { } snackbars)
        {
            _snackbarHost = new SnackbarHost(snackbars);
            Grid.SetRowSpan(_snackbarHost, 3);
            Page.Children.Add(_snackbarHost);
        }
    }

    private void ShowMenu()
    {
        if (DataContext is not MainViewModel { ImportEntry: { } entry })
        {
            return;
        }

        var header = new TextBlock { Text = ImportTexts.MenuTitle };
        header.Classes.Add("TextTitle2");
        AutomationProperties.SetHeadingLevel(header, 1);
        var items = new StackPanel();
        foreach (var (label, command) in new (string, System.Windows.Input.ICommand)[]
        {
            (ImportTexts.AddFiles, entry.AddFilesCommand),
            (ImportTexts.FindMusic, entry.FindMusicCommand),
        })
        {
            var row = Ui.Button(label, () =>
            {
                if (_sheets.TryCloseTop())
                {
                    command.Execute(null);
                }
            });
            row.MinHeight = 56;
            row.HorizontalAlignment = HorizontalAlignment.Stretch;
            row.HorizontalContentAlignment = HorizontalAlignment.Left;

            // A text button pads its label by 12; the row cancels that so its label lines up with the sheet title.
            row.Margin = new Thickness(-12, 0);
            row.Name = command == entry.AddFilesCommand ? "AddFilesRow" : "FindMusicRow";
            AutomationProperties.SetName(row, label);
            items.Children.Add(row);
        }

        _sheets.Show(new BottomSheet(header, items), MenuButton);
    }

    private void OnImportSheetChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(ImportSheetViewModel.IsOpen) || _importSheet is not { } sheet)
        {
            return;
        }

        if (!sheet.IsOpen)
        {
            // Only the sheet of the import is closed here, not whatever sheet happens to be on top.
            if (_importBottomSheet is not null)
            {
                _importBottomSheet = null;
                _sheets.TryCloseTop();
            }

            return;
        }

        var header = new TextBlock { Text = sheet.Title };
        header.Classes.Add("TextTitle2");
        AutomationProperties.SetHeadingLevel(header, 1);
        var clear = new Button { Name = "ClearButton", Content = sheet.ClearText, Command = sheet.ClearCommand, HorizontalAlignment = HorizontalAlignment.Stretch };
        clear.Classes.Add("secondary");
        AutomationProperties.SetName(clear, sheet.ClearText);
        var body = new ImportSheetView { DataContext = sheet };
        var view = new BottomSheet(header, body, clear);
        view.DismissRequested += sheet.Close;
        _importBottomSheet = view;
        _sheets.Show(view, ImportStatus);
    }

    /// <summary>
    /// The sheet was closed by a touch on the shade or by the swipe: the view model must not go on believing it is open, or the
    /// next touch on the strip would open nothing.
    /// </summary>
    private void OnSheetClosed(BottomSheet closed)
    {
        if (ReferenceEquals(closed, _importBottomSheet))
        {
            _importBottomSheet = null;
            _importSheet?.Close();
        }
    }
}
