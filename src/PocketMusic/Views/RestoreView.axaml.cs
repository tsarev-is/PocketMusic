using System.ComponentModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Threading;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Views;

/// <summary>
/// The restore screen with its password sheet.
/// </summary>
public partial class RestoreView : UserControl
{
    private readonly SheetHost _sheets = new();
    private RestoreViewModel? _viewModel;
    private TextBox? _password;
    private TextBlock? _passwordError;
    private TextBlock? _historyWarning;
    private Button? _withoutHistory;

    public RestoreView()
    {
        InitializeComponent();
        TitleText.Text = DataSafetyTexts.RestoreTitle;
        SnapshotsHeading.Text = DataSafetyTexts.SnapshotsHeading;
        RestoreButton.Content = DataSafetyTexts.Restore;
        CloseButton.Content = DataSafetyTexts.Cancel;
        AutomationProperties.SetName(RestoreButton, DataSafetyTexts.Restore);
        AutomationProperties.SetName(CloseButton, DataSafetyTexts.Cancel);

        // The sheet host keeps the page under the modal layer and gives focus back to the invoking button.
        Content = null;
        _sheets.Page = Page;
        Content = _sheets;
    }

    /// <summary>
    /// Closes exactly one layer: the password sheet, otherwise the screen.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the key press was used.
    /// </returns>
    public bool HandleBack()
    {
        return _viewModel?.HandleBack() ?? false;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged -= OnViewModelChanged;
        }

        _viewModel = DataContext as RestoreViewModel;
        if (_viewModel is not null)
        {
            _viewModel.PropertyChanged += OnViewModelChanged;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        // When the screen appears, focus starts on its heading.
        if (change.Property == IsVisibleProperty && change.GetNewValue<bool>())
        {
            Dispatcher.UIThread.Post(() => TitleText.Focus(), DispatcherPriority.Loaded);
        }
    }

    private void OnViewModelChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(RestoreViewModel.IsPasswordSheetOpen):
                if (_viewModel!.IsPasswordSheetOpen)
                {
                    ShowPasswordSheet();
                }
                else
                {
                    _sheets.TryCloseTop();
                }

                break;
            case nameof(RestoreViewModel.PasswordError):
                if (_passwordError is not null)
                {
                    _passwordError.Text = _viewModel!.PasswordError;
                    _passwordError.IsVisible = _viewModel.HasPasswordError;
                    if (_viewModel.HasPasswordError)
                    {
                        // Wrong password: the field stays for another try.
                        _password!.Text = string.Empty;
                        _password.Focus();
                    }
                }

                break;
            case nameof(RestoreViewModel.IsHistoryWarningVisible):
                ApplyHistoryWarning();
                break;
            case nameof(RestoreViewModel.IsOpen) when !_viewModel!.IsOpen:
                _sheets.TryCloseTop();
                break;
        }
    }

    private void ShowPasswordSheet()
    {
        var viewModel = _viewModel!;
        var header = new TextBlock { Text = DataSafetyTexts.PasswordTitle };
        header.Classes.Add("TextTitle2");
        AutomationProperties.SetHeadingLevel(header, 1);
        _password = new TextBox { PasswordChar = '•', PlaceholderText = DataSafetyTexts.PasswordHint };
        AutomationProperties.SetName(_password, DataSafetyTexts.PasswordHint);
        _passwordError = new TextBlock { Text = viewModel.PasswordError, IsVisible = viewModel.HasPasswordError, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        _passwordError.Classes.Add("TextSubhead");
        var body = new StackPanel { Spacing = 8 };
        _historyWarning = new TextBlock { Text = DataSafetyTexts.OpenPartOnly, IsVisible = false, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        _historyWarning.Classes.Add("TextSubhead");
        body.Children.Add(_password);
        body.Children.Add(_passwordError);
        body.Children.Add(_historyWarning);

        var submit = new Button { Content = DataSafetyTexts.Restore, HorizontalAlignment = HorizontalAlignment.Stretch };
        submit.Classes.Add("primary");
        AutomationProperties.SetName(submit, DataSafetyTexts.Restore);
        submit.Click += (_, _) => viewModel.SubmitPasswordCommand.Execute(_password.Text);
        var withoutHistory = new Button { Content = DataSafetyTexts.RestoreWithoutHistory, HorizontalAlignment = HorizontalAlignment.Stretch };
        withoutHistory.Classes.Add("secondary");
        AutomationProperties.SetName(withoutHistory, DataSafetyTexts.RestoreWithoutHistory);
        withoutHistory.Click += (_, _) => viewModel.RestoreWithoutHistoryCommand.Execute(null);
        _withoutHistory = withoutHistory;
        var cancel = new Button { Content = DataSafetyTexts.Cancel, HorizontalAlignment = HorizontalAlignment.Stretch };
        cancel.Classes.Add("text");
        AutomationProperties.SetName(cancel, DataSafetyTexts.Cancel);
        cancel.Click += (_, _) => viewModel.CancelPasswordCommand.Execute(null);
        var footer = new StackPanel { Spacing = 8 };
        footer.Children.Add(submit);
        footer.Children.Add(withoutHistory);
        footer.Children.Add(cancel);

        var sheet = new BottomSheet(header, body, footer);
        sheet.DismissRequested += () => viewModel.CancelPasswordCommand.Execute(null);
        _sheets.Show(sheet, RestoreButton);
        ApplyHistoryWarning();
    }

    private void ApplyHistoryWarning()
    {
        if (_historyWarning is null || _withoutHistory is null || _viewModel is null)
        {
            return;
        }

        // The warning is part of the choice: it is shown before the history is given up.
        var warned = _viewModel.IsHistoryWarningVisible;
        _historyWarning.IsVisible = warned;
        var label = warned ? DataSafetyTexts.ConfirmWithoutHistory : DataSafetyTexts.RestoreWithoutHistory;
        _withoutHistory.Content = label;
        AutomationProperties.SetName(_withoutHistory, label);
    }
}
