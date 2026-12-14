using Avalonia.Controls;
using Avalonia.Controls.Templates;
using PocketMusic.ViewModels;

namespace PocketMusic.Views;

public partial class ImportSheetView : UserControl
{
    public ImportSheetView()
    {
        InitializeComponent();
        RowList.ItemTemplate = new FuncDataTemplate<ImportRowViewModel>((row, _) => new ImportRowView(row), supportsRecycling: false);
    }
}
