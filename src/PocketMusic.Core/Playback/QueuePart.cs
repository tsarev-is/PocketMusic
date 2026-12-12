namespace PocketMusic.Core.Playback;

/// <summary>
/// Whether an entry was added manually, belongs to the source, or was put after the end of the queue by the app. Upcoming entries stand in
/// this order.
/// </summary>
public enum QueuePart { Manual, Source, Autoplay }
