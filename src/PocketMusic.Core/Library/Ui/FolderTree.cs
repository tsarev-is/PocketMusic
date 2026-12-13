using Microsoft.Data.Sqlite;
using PocketMusic.Core.Text;

namespace PocketMusic.Core.Library.Ui;

// Encode directory segments before the leaf. At each level folders precede files, just as on its screen.
internal static class FolderTree
{
    internal static string OrderKey(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0) return "";
        return string.Join('\u001f', segments.Select((segment, index) =>
            (index == segments.Length - 1 ? "1" : "0") + SortName.Compute(segment)));
    }

    internal static void Register(SqliteConnection connection)
    {
        connection.CreateFunction("pm_tree_order", (string path) => OrderKey(path), isDeterministic: true);
        connection.CreateFunction("pm_sort_name", (string name) => SortName.Compute(name), isDeterministic: true);
        connection.CreateFunction("pm_normal_name", (string name) => NameNormalizer.Normalize(name), isDeterministic: true);
    }
}
