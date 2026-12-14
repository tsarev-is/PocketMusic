using Avalonia;
using Avalonia.Controls;
using PocketMusic.Core.Library.Ui;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Presentation;
using PocketMusic.Core.Text;
using PocketMusic.DesignSystem.Controls;
using PocketMusic.Player;
using PocketMusic.Resources;
using PocketMusic.Shell;
using PocketMusic.Texts;

namespace PocketMusic.Library;

public sealed partial class LibraryScreen
{
    internal Control Realize(ListSlot slot, ref LibraryTrackCell? reusable)
    {
#if DEBUG
        preparedSlots++;
#endif
        if (slot.Spec?.Section != Section.Tracks || model.Editing || (model.Selecting && slot.Source == main))
            return Realize(slot);

        reusable ??= new LibraryTrackCell(this);
        reusable.Bind(slot);
        return reusable;
    }

    // One gesture surface and one control tree per realized track, including on cold page reads.
    internal sealed class LibraryTrackCell : DockPanel
    {
        private readonly LibraryScreen screen;
        private readonly TrackRow track = new();
        private ListSpec? spec;
        private ListRow? row;
        private TextBlock? discHeading;
        private Skeleton? placeholder;
        private string? cover;
        private CoverImage? image;
        private int binding, imageRequest;
        private bool attached;

        public LibraryTrackCell(LibraryScreen screen)
        {
            this.screen = screen;
            this.Role(MinHeightProperty, "Size.TrackRow");
            Children.Add(track);
            if (Ui.Service<ISystemGestureInsets>() is { } insets)
                track.Exclusion = new SystemGestureExclusion(insets, () => (screen.Bounds.Width, screen.Bounds.Height));
            var actions = screen.actions;
            track.PlayRequested += () =>
            {
                if (row != null && spec != null)
                    actions.Run(() => actions.PlayAsync(spec, screen.owner?.Title ?? LibraryLabels.Section(spec.Section), row.Id, startEntry: row.PlaylistEntryId));
            };
            track.HoldRequested += () =>
            {
                if (row == null) return;
                if (!screen.model.Editing && spec == screen.model.MakeSpec() && (row.Status != "not_in_library" || screen.model.EditablePlaylist))
                    screen.SelectRows(screen.model.SelectionId(row));
                else Menu();
            };
            track.MenuRequested += Menu;
            track.QueueAtEndRequested += () =>
            {
                if (row != null) actions.Run(() => actions.AppendFromSwipeAsync(row.Id));
            };
            AttachedToVisualTree += (_, _) =>
            {
                attached = true;
                if (row?.Status == "missing")
                {
                    UpdateModel();
                    actions.FindingChanged += UpdateModel;
                }
                LoadCover();
            };
            DetachedFromVisualTree += (_, _) =>
            {
                attached = false;
                actions.FindingChanged -= UpdateModel;
                ClearImage();
            };
        }

        public void Bind(ListSlot slot)
        {
            int version = ++binding;
            var source = slot.Source!;
            var offset = slot.Index / LibraryListSource.PageSize * LibraryListSource.PageSize;
            var page = source.GetPageAsync(offset);
            if (!page.IsCompletedSuccessfully) ClearRow();
            screen.actions.Run(async () =>
            {
                var rows = await page;
                if (version != binding) return;
                if (slot.Index - offset >= rows.Count) { ClearRow(); return; }
                var next = rows[slot.Index - offset];
                bool showDisc = false;
                if (slot.Spec!.Album != null && screen.discs > 1)
                {
                    int? previousDisc = slot.Index > offset ? rows[slot.Index - offset - 1].Disc : null;
                    if (slot.Index == offset && offset > 0)
                    {
                        var previous = source.GetPageAsync(offset - LibraryListSource.PageSize);
                        if (!previous.IsCompletedSuccessfully) ClearRow();
                        previousDisc = (await previous).LastOrDefault()?.Disc;
                        if (version != binding) return;
                    }
                    showDisc = previousDisc != next.Disc;
                }
                Show(next, slot.Spec);
                if (showDisc)
                {
                    if (discHeading == null)
                    {
                        discHeading = Ui.Text("", "Headline");
                        SetDock(discHeading, Dock.Top);
                        Children.Insert(0, discHeading);
                    }
                    discHeading.Text = string.Format(Strings.LibDiscNumber, TextFormat.Number(next.Disc));
                }
                if (discHeading != null) discHeading.IsVisible = showDisc;
            });
        }

        public void Show(ListRow next, ListSpec listSpec)
        {
            screen.actions.FindingChanged -= UpdateModel;
            row = next;
            track.Tag = next;
            spec = listSpec;
            if (!track.IsVisible)
            {
                Children.Remove(placeholder!);
                track.IsVisible = true;
            }
            UpdateModel();
            screen.ShowReason(track, next);
            OfferVisibility(next);
            if (attached && next.Status == "missing") screen.actions.FindingChanged += UpdateModel;
            track.ArtworkFallback = Fallback(next);
            // Album tracks display the track number in place of a cover.
            var hash = spec.Album == null ? next.Cover : null;
            if (cover == hash) return;
            ClearImage();
            cover = hash;
            LoadCover();
        }

        // On the page of an album a swipe to the left hides the track, and on a hidden one brings it back, as its button does.
        private void OfferVisibility(ListRow next)
        {
            LibraryAction? action = screen.model.Target is not AlbumRef ? null : next.Status switch
            {
                "visible" => LibraryAction.Hide,
                "hidden" => LibraryAction.Unhide,
                _ => null,
            };
            if (action is not { } offered)
            {
                track.SetLeftSwipe(null);
                return;
            }

            void Run() => screen.actions.Run(async () =>
            {
                await screen.actions.ExecuteAsync(offered, next, screen.model);
                screen.RefreshCatalogue();
            });
            var label = LibraryLabels.Action(offered);
            track.SetLeftSwipe(label, offered == LibraryAction.Hide ? Icons.VisibilityOff : Icons.Undo, Run);
            if (offered == LibraryAction.Unhide) track.SetInlineAction(label, Run, bright: true);
        }

        private void ClearRow()
        {
            screen.actions.FindingChanged -= UpdateModel;
            row = null;
            track.Tag = null;
            if (track.IsVisible)
            {
                track.IsVisible = false;
                Children.Add(placeholder ??= new Skeleton());
            }
            if (discHeading != null) discHeading.IsVisible = false;
            cover = null;
            ClearImage();
        }

        private void Menu()
        {
            if (row is not { } current) return;
            if (current.Status == "not_in_library") screen.ShowImportedTrackMenu(current);
            else screen.actions.Run(() => screen.actions.MenuAsync(current, screen.model));
        }

        private void UpdateModel()
        {
            if (row == null) return;
            var reason = row.Status switch
            {
                "missing" => screen.actions.SearchingFile == row.Id ? Strings.LibFindingFile : Strings.FileMissing,
                "not_in_library" => HistoryImportTexts.NotInCollection,
                "trashed" => Strings.LibInTrash,
                "hidden" => Strings.LibHiddenTrack,
                _ => null,
            };
            // «Вернуть» stands in the place of the length.
            var returns = row.Status == "hidden" && screen.model.Target is AlbumRef;
            track.Model = new(row.Title, row.Subtitle, row.Album, returns ? TimeSpan.Zero : TimeSpan.FromMilliseconds(row.Duration),
                spec?.Album != null ? RowVariant.Album : RowVariant.Library, UnavailableReason: reason,
                AlbumArtist: row.AlbumArtist, Number: row.Number);
        }

        private void LoadCover()
        {
            if (!attached || cover == null) return;
            int request = ++imageRequest;
            screen.actions.Run(async () =>
            {
                var bitmap = await screen.ReadCover(cover, 160);
                if (request != imageRequest) { bitmap?.Dispose(); return; }
                image = bitmap == null ? null : new CoverImage(bitmap);
                track.ArtworkSource = image;
            });
        }

        private void ClearImage()
        {
            imageRequest++;
            track.ArtworkSource = null;
            image?.Dispose();
            image = null;
        }
    }
}
