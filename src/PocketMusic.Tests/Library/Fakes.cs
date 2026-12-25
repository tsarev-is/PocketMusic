using PocketMusic.Core.Library;
using PocketMusic.Core.Platform;

namespace PocketMusic.Tests.Library;

/// <summary>
/// Storage access whose state the test sets.
/// </summary>
internal sealed class FakeStorageAccess : IStorageAccess
{
    public FakeStorageAccess(string collectionRoot)
    {
        CollectionRoot = collectionRoot;
    }

    public bool HasCollectionAccess { get; set; } = true;

    public bool AwaitingUpgradeGrant { get; set; }

    public bool WrongFolderSelected { get; set; }

    public bool HasAudioPermission { get; set; }

    public bool IsMounted { get; set; } = true;

    public string CollectionRoot { get; }

    /// <summary>
    /// A folder of the owner used instead of the one inside the collection.
    /// </summary>
    public string? ChosenFolder { get; set; }

    public string LibraryRoot => ChosenFolder ?? CollectionPaths.Library(CollectionRoot);

    public bool FolderIsAway { get; set; }

    public int RequestCount { get; private set; }

    public event EventHandler? Changed;

    public void RequestAccess()
    {
        RequestCount++;
    }

    public void RaiseChanged()
    {
        Changed?.Invoke(this, EventArgs.Empty);
    }
}

/// <summary>
/// Renderer that copies the source bytes, or fails for images the probe rejects.
/// </summary>
internal sealed class FakeThumbnailRenderer : IThumbnailRenderer
{
    public int Calls;

    /// <summary>
    /// Images to fail on even though their header reads (a corrupt body behind valid dimensions).
    /// </summary>
    public Func<byte[], bool>? Reject { get; set; }

    public bool TryRender(byte[] image, int longSide, string targetPath)
    {
        Interlocked.Increment(ref Calls);
        if (PocketMusic.Core.Library.Tags.ImageProbe.TryRead(image) is null || Reject?.Invoke(image) == true)
        {
            return false;
        }

        File.WriteAllBytes(targetPath, image);
        return true;
    }
}

/// <summary>
/// Media index notifier that records the paths.
/// </summary>
internal sealed class FakeMediaIndexNotifier : IAcknowledgedMediaIndexNotifier
{
    public List<string> Paths { get; } = [];

    public bool Confirm { get; set; } = true;

    public Task<bool> NotifyChangedAsync(IReadOnlyList<string> paths)
    {
        NotifyChanged(paths);
        return Task.FromResult(Confirm);
    }

    public void NotifyChanged(IReadOnlyList<string> paths)
    {
        lock (Paths)
        {
            Paths.AddRange(paths);
        }
    }
}

/// <summary>
/// Path reservations the test controls.
/// </summary>
internal sealed class FakePathReservations : IPathReservations
{
    public HashSet<string> Reserved { get; } = new(StringComparer.Ordinal);

    public bool IsReserved(string path)
    {
        return Reserved.Contains(path);
    }
}

/// <summary>
/// Reconciliation whose completion the test controls.
/// </summary>
internal sealed class FakeReconciliation : IStartupReconciliation
{
    public bool IsComplete { get; set; } = true;

    public Task ReconcileAsync(CancellationToken cancellationToken)
    {
        return Task.CompletedTask;
    }
}
