using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media.Imaging;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Presentation;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Resources;
using PocketMusic.Texts;

namespace PocketMusic.Library;

public sealed partial class LibraryScreen
{
    /// <summary>
    /// What makes the rows of two slots the same controls: only their texts and pictures differ.
    /// </summary>
    /// <param name="Section">
    /// What the rows show.
    /// </param>
    /// <param name="Columns">
    /// The cards side by side, or 0 for a line.
    /// </param>
    /// <param name="Large">
    /// Whether the type is large, which lays a card out as a line.
    /// </param>
    internal sealed record RowKind(Section Section, int Columns, bool Large);

    /// <summary>
    /// The kind of a slot whose row is used again, or <see langword="null"/> for a row built for this slot alone.
    /// </summary>
    /// <param name="slot">
    /// The slot.
    /// </param>
    /// <returns>
    /// The kind.
    /// </returns>
    internal RowKind? KindOf(ListSlot slot)
    {
        if (slot.Spec is not { } spec || model.Selecting && slot.Source == main)
        {
            return null;
        }

        return spec.Section switch
        {
            Section.Tracks => model.Editing ? null : new(Section.Tracks, 0, false),
            Section.Albums when spec.State.Grid && !model.Selecting => new(Section.Albums, slot.Columns, GetValue(FontScaleProperty) >= 1.5),
            Section.Albums or Section.Artists or Section.Playlists or Section.Folders => new(spec.Section, 0, false),
            _ => null,
        };
    }

    /// <summary>
    /// Builds a row of a kind; <see cref="Bind"/> gives it what to show.
    /// </summary>
    /// <param name="kind">
    /// The kind.
    /// </param>
    /// <returns>
    /// The row.
    /// </returns>
    internal Control NewRow(RowKind kind) => kind.Section == Section.Tracks ? new LibraryTrackCell(this) : new LibraryObjectCell(this, kind);

    /// <summary>
    /// Shows a slot in a row of its kind.
    /// </summary>
    /// <param name="row">
    /// The row.
    /// </param>
    /// <param name="slot">
    /// The slot.
    /// </param>
    internal void Bind(Control row, ListSlot slot)
    {
#if DEBUG
        preparedSlots++;
#endif
        if (row is LibraryTrackCell track) track.Bind(slot);
        else if (row is LibraryObjectCell objects) objects.Bind(slot);
    }

    /// <summary>
    /// A line of the library that is used again: the cards of the album grid, or one album, artist, playlist or folder.
    /// </summary>
    internal sealed class LibraryObjectCell : Panel, IRecycledRow
    {
        private readonly LibraryScreen _screen;
        private readonly Grid _line = new() { ColumnSpacing = 16 };
        private readonly List<Face> _faces = [];
        private Skeleton? _waiting;
        private int _binding;

        internal LibraryObjectCell(LibraryScreen screen, RowKind kind)
        {
            _screen = screen;
            var grid = kind.Columns > 0;
            MinHeight = kind switch
            {
                { Section: Section.Artists } => 56,
                { Columns: > 0, Large: false } => 200,
                _ => 64,
            };
            Margin = new(16, 0, 16, grid ? 16 : 0);
            for (var i = 0; i < Math.Max(1, kind.Columns); i++)
            {
                _line.ColumnDefinitions.Add(new ColumnDefinition(1, GridUnitType.Star));
                Face face = grid ? new CardFace(screen, kind.Large) : new LineFace(screen, kind.Section);
                _faces.Add(face);
                _line.Place(face.View, i);
            }

            Children.Add(_line);
            AttachedToVisualTree += (_, _) =>
            {
                foreach (var face in _faces) face.Attach();
            };
            DetachedFromVisualTree += (_, _) =>
            {
                foreach (var face in _faces) face.Detach();
            };
        }

        /// <inheritdoc />
        public void Park()
        {
            _binding++;
            foreach (var face in _faces) face.Clear();
        }

        /// <summary>
        /// Shows the rows of a slot, or a placeholder until their page is read.
        /// </summary>
        /// <param name="slot">
        /// The slot.
        /// </param>
        internal void Bind(ListSlot slot)
        {
            var version = ++_binding;
            var ready = false;
            _screen.actions.Run(async () =>
            {
                var rows = new ListRow[slot.Length];
                for (var i = 0; i < rows.Length; i++)
                {
                    var index = slot.Index + i;
                    var page = await slot.Source!.GetPageAsync(index / LibraryListSource.PageSize * LibraryListSource.PageSize);
                    if (version != _binding || index % LibraryListSource.PageSize >= page.Count) return;
                    rows[i] = page[index % LibraryListSource.PageSize];
                }

                ready = true;
                for (var i = 0; i < _faces.Count; i++)
                {
                    var shown = i < rows.Length;
                    _faces[i].View.IsVisible = shown;
                    if (shown) _faces[i].Show(rows[i]);
                }

                SetWaiting(false);
            });
            if (!ready) SetWaiting(true);
        }

        private void SetWaiting(bool waiting)
        {
            if (waiting && _waiting is null) Children.Add(_waiting = new Skeleton());
            _waiting?.IsVisible = waiting;
            _line.IsVisible = !waiting;
        }
    }

    // One object of the library in a cell that is used again.
    private abstract class Face(LibraryScreen screen)
    {
        private bool _attached;
        private IDisposable? _cover;

        protected LibraryScreen Screen => screen;

        protected ListRow? Row { get; private set; }

        internal abstract Control View { get; }

        internal void Show(ListRow row)
        {
            Clear();
            Row = row;
            View.Tag = row;
            ShowText(row);
            if (_attached) ShowPicture(row);
        }

        internal void Clear()
        {
            DropCover();
            Row = null;
            View.Tag = null;
        }

        internal void Attach()
        {
            _attached = true;
            if (Row is { } row) ShowPicture(row);
        }

        internal void Detach()
        {
            _attached = false;
            DropCover();
        }

        protected abstract void ShowText(ListRow row);

        protected abstract void ShowPicture(ListRow row);

        protected virtual void DropCover()
        {
            _cover?.Dispose();
            _cover = null;
        }

        protected void ShowCover(Artwork target, string? cover, Func<Task<Bitmap?>>? read = null)
        {
            _cover?.Dispose();
            _cover = cover is null ? null : screen.rowCovers.Show(cover, image => target.Source = image, read);
        }

        protected void Open()
        {
            if (Row is { } row) screen.actions.Open(LibraryScreenModel.TargetOf(row));
        }

        protected void Menu()
        {
            // An artist outside of the collection only opens.
            if (Row is { Id: >= 0 } row) screen.actions.Run(() => screen.actions.MenuAsync(row, screen.model));
        }
    }

    private sealed class CardFace : Face
    {
        private readonly AlbumCard _card;

        internal CardFace(LibraryScreen screen, bool large) : base(screen)
        {
            _card = new AlbumCard("", "", DateTimeOffset.MinValue, screen.actions.Time);
            _card.Cover.Fades = false;
            if (large) _card.UseLargeTypeRow();
            else _card.FillGridCell();
            _card.Click += (_, _) => Open();
            _card.MenuRequested += () =>
            {
                if (Row is { } row) screen.SelectRows(row.Id);
            };
        }

        internal override Control View => _card;

        protected override void ShowText(ListRow row)
        {
            _card.Show(row.Title, Screen.SecondLine(row), DateTimeOffset.FromUnixTimeMilliseconds(row.Timestamp), Screen.actions.Time);
            _card.Cover.Fallback = Fallback(row);
        }

        protected override void ShowPicture(ListRow row) => ShowCover(_card.Cover, row.Cover);
    }

    private sealed class LineFace : Face
    {
        private readonly double _size;
        private readonly Artwork _picture;
        private readonly Border _art;
        private readonly TextBlock _title, _subtitle;
        private readonly Button _more;
        private readonly ItemRow _line;
        private Control? _smart;
        private int _asked;

        internal LineFace(LibraryScreen screen, Section section) : base(screen)
        {
            _size = section == Section.Artists ? 56 : 48;
            _picture = new Artwork(_size, section switch { Section.Artists => _size / 2, Section.Playlists => 12, _ => 8 })
            {
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                Fades = false,
            };
            if (section == Section.Folders) _picture.Placeholder.Text = Icons.Folder;
            _art = new Border { Width = _size, Height = _size, HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center, Child = _picture };
            var face = section == Section.Playlists ? PlaylistFace(_art, "", "") : ItemRow.ArtworkAndLabels(_art, "", "");
            if (section != Section.Playlists) face.Margin = new(0, 4);
            var labels = (StackPanel)face.Children[1];
            (_title, _subtitle) = ((TextBlock)labels.Children[0], (TextBlock)labels.Children[1]);
            _more = Ui.IconButton(Icons.MoreVert, "", Menu);
            _line = new ItemRow("", Open, face, _more);
            _line.Surface.MenuRequested += Menu;
        }

        internal override Control View => _line;

        protected override void ShowText(ListRow row)
        {
            var subtitle = Screen.SecondLine(row);
            _title.Text = row.Title;
            _subtitle.Text = subtitle;
            _subtitle.IsVisible = subtitle.Length > 0;
            AutomationProperties.SetName(_line.Surface, row.Title + ", " + subtitle);
            AutomationProperties.SetName(_more, string.Format(Strings.LibMoreFor, row.Title));
            _more.IsVisible = row.Id >= 0;
            _picture.Fallback = Fallback(row);
            _art.Child = row is { Kind: Section.Playlists, Status: "smart" } ? _smart ??= SmartIcon(_size) : _picture;
        }

        protected override void ShowPicture(ListRow row)
        {
            // An artist has no photo: the round picture of the artist stands there.
            if (row.Kind is Section.Artists || row.Status == "smart") return;
            if (row.Kind != Section.Playlists) ShowCover(_picture, row.Cover);
            else Screen.actions.Run(() => ShowPlaylistAsync(row));
        }

        protected override void DropCover()
        {
            _asked++;
            base.DropCover();
            if (_art.Child is UniformGrid) _art.Child = _picture;
        }

        private async Task ShowPlaylistAsync(ListRow row)
        {
            var asked = ++_asked;
            if (row.Cover is { } own && await Task.Run(() => Screen.actions.Files.FileExists(own)))
            {
                if (asked == _asked) ShowCover(_picture, own);
                return;
            }

            var covers = await Screen.PlaylistCoversAsync(row);
            if (asked != _asked) return;
            if (covers.Count < 4) ShowCover(_picture, covers.FirstOrDefault());
            else if (Screen.actions.Mosaics is { } mosaics) ShowCover(_picture, string.Join('|', covers), () => mosaics.LoadAsync(covers));
            else if (await Screen.Mosaic(row, _size) is var mosaic && asked == _asked) _art.Child = mosaic;
        }
    }
}
