using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PocketMusic.Core.Library.Import;
using PocketMusic.Texts;

namespace PocketMusic.ViewModels;

/// <summary>
/// A folder of the step «Где музыка» with the owner's choice for it.
/// </summary>
public sealed partial class FolderRowViewModel : ObservableObject
{
    private readonly Action _changed;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMove), nameof(IsCopy), nameof(IsLeave))]
    private FolderAction _action;

    public FolderRowViewModel(FoundFolder folder, Action changed)
    {
        Folder = folder;
        _changed = changed;
    }

    /// <summary>
    /// The folder.
    /// </summary>
    public FoundFolder Folder { get; }

    /// <summary>
    /// «Download/Music: 120 файлов, 1,2 ГБ».
    /// </summary>
    public string Line => ImportTexts.FolderLine(Folder);

    /// <summary>
    /// Whether the folder is to be moved. Set by the radio button of the choice; unchecking is the other button's doing.
    /// </summary>
    public bool IsMove
    {
        get => Action == FolderAction.Move;
        set => Choose(value, FolderAction.Move);
    }

    /// <summary>
    /// Whether the folder is to be copied.
    /// </summary>
    public bool IsCopy
    {
        get => Action == FolderAction.Copy;
        set => Choose(value, FolderAction.Copy);
    }

    /// <summary>
    /// Whether the folder is left as it is.
    /// </summary>
    public bool IsLeave
    {
        get => Action == FolderAction.None;
        set => Choose(value, FolderAction.None);
    }

    /// <summary>
    /// Text of the move button.
    /// </summary>
    public string MoveText => ImportTexts.Move;

    /// <summary>
    /// Text of the copy button.
    /// </summary>
    public string CopyText => ImportTexts.Copy;

    /// <summary>
    /// Text of the «leave» choice.
    /// </summary>
    public string LeaveText => ImportTexts.Leave;

    /// <summary>
    /// What a screen reader says for the move button.
    /// </summary>
    public string MoveAccessibleName => $"{Folder.Name}: {ImportTexts.Move}";

    /// <summary>
    /// What a screen reader says for the copy button.
    /// </summary>
    public string CopyAccessibleName => $"{Folder.Name}: {ImportTexts.Copy}";

    /// <summary>
    /// What a screen reader says for the «leave» choice.
    /// </summary>
    public string LeaveAccessibleName => $"{Folder.Name}: {ImportTexts.Leave}";

    /// <summary>
    /// The choice as the import takes it.
    /// </summary>
    public FolderChoice Choice => new(Folder, Action);

    [RelayCommand]
    private void Move()
    {
        Choose(true, FolderAction.Move);
    }

    [RelayCommand]
    private void Copy()
    {
        Choose(true, FolderAction.Copy);
    }

    [RelayCommand]
    private void Leave()
    {
        Choose(true, FolderAction.None);
    }

    private void Choose(bool chosen, FolderAction action)
    {
        // A radio button reports «unchecked» when another one of its group is checked: only the checked one decides.
        if (!chosen || Action == action)
        {
            return;
        }

        Action = action;
        _changed();
    }
}
