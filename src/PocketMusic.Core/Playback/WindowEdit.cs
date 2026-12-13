using System.Collections.Immutable;

namespace PocketMusic.Core.Playback;

internal sealed record WindowEdit(int RemoveBefore, int RemoveAfter,
    ImmutableArray<WindowItem> Prepend, ImmutableArray<WindowItem> Append);
