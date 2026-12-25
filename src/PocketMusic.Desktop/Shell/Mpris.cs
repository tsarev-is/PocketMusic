using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Artwork;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Playback;
using PocketMusic.Desktop.Playback;
using PocketMusic.Player;
using Tmds.DBus.Protocol;

namespace PocketMusic.Desktop.Shell;

/// <summary>
/// Shows the player to the desktop (MPRIS): the media keys, the widget of the panel and the lock screen work with it.
/// </summary>
internal sealed class Mpris : IPathMethodHandler, IDisposable
{
    private const string Name = "org.mpris.MediaPlayer2.pocketmusic", Root = "org.mpris.MediaPlayer2", Player = Root + ".Player", ObjectPath = "/org/mpris/MediaPlayer2";
    private const string Properties = "org.freedesktop.DBus.Properties", NoTrack = ObjectPath + "/TrackList/NoTrack";

    private static readonly ReadOnlyMemory<byte> Interfaces = System.Text.Encoding.UTF8.GetBytes($"""
        <interface name="{Root}">
          <method name="Raise"/><method name="Quit"/>
          <property name="CanQuit" type="b" access="read"/><property name="CanRaise" type="b" access="read"/>
          <property name="HasTrackList" type="b" access="read"/><property name="Identity" type="s" access="read"/>
          <property name="DesktopEntry" type="s" access="read"/>
          <property name="SupportedUriSchemes" type="as" access="read"/><property name="SupportedMimeTypes" type="as" access="read"/>
        </interface>
        <interface name="{Player}">
          <method name="Next"/><method name="Previous"/><method name="Pause"/><method name="PlayPause"/><method name="Stop"/><method name="Play"/>
          <method name="Seek"><arg name="Offset" type="x" direction="in"/></method>
          <method name="SetPosition"><arg name="TrackId" type="o" direction="in"/><arg name="Position" type="x" direction="in"/></method>
          <signal name="Seeked"><arg name="Position" type="x"/></signal>
          <property name="PlaybackStatus" type="s" access="read"/><property name="LoopStatus" type="s" access="readwrite"/>
          <property name="Rate" type="d" access="readwrite"/><property name="Shuffle" type="b" access="readwrite"/>
          <property name="Metadata" type="a{"{sv}"}" access="read"/><property name="Volume" type="d" access="readwrite"/>
          <property name="Position" type="x" access="read"/><property name="MinimumRate" type="d" access="read"/><property name="MaximumRate" type="d" access="read"/>
          <property name="CanGoNext" type="b" access="read"/><property name="CanGoPrevious" type="b" access="read"/>
          <property name="CanPlay" type="b" access="read"/><property name="CanPause" type="b" access="read"/>
          <property name="CanSeek" type="b" access="read"/><property name="CanControl" type="b" access="read"/>
        </interface>
        """);

    private readonly ChosenPlayer _playback;
    private readonly PlaybackSession _session;
    private readonly ThumbnailCache _covers;
    private readonly ILogger<Mpris> _logger;
    private DBusConnection? _bus;
    private Action _raise = () => { };
    private Action _quit = () => { };
    private Facts? _told;
    private bool _disposed;

    /// <summary>
    /// Creates the player for the desktop; <see cref="StartAsync" /> shows it.
    /// </summary>
    /// <param name="playback">
    /// The player.
    /// </param>
    /// <param name="session">
    /// What plays, with its names.
    /// </param>
    /// <param name="covers">
    /// The covers.
    /// </param>
    /// <param name="logger">
    /// The log.
    /// </param>
    public Mpris(ChosenPlayer playback, PlaybackSession session, ThumbnailCache covers, ILogger<Mpris> logger)
    {
        _playback = playback;
        _session = session;
        _covers = covers;
        _logger = logger;
    }

    /// <inheritdoc />
    public string Path => ObjectPath;

    /// <inheritdoc />
    public bool HandlesChildPaths => false;

    /// <summary>
    /// Appears on the session bus; without a bus nothing happens.
    /// </summary>
    /// <param name="raise">
    /// Brings the window to the front.
    /// </param>
    /// <param name="quit">
    /// Closes the app.
    /// </param>
    /// <returns>
    /// A task that completes when the player is shown.
    /// </returns>
    public async Task StartAsync(Action raise, Action quit)
    {
        if (DBusAddress.Session is not { Length: > 0 } address)
            return;
        _raise = raise;
        _quit = quit;
        DBusConnection? bus = null;
        try
        {
            bus = new DBusConnection(address);
            await bus.ConnectAsync();
            // The app was closed in the meantime.
            if (_disposed)
            {
                bus.Dispose();
                return;
            }

            // The desktop reads the player the moment its name appears and then hears only of changes: with the facts read later it
            // would remember a player without a next track, and the key for it would do nothing.
            _bus = bus;
            _told = Read();
            _session.PropertyChanged += OnChanged;
            _playback.VolumeChanged += Tell;
            _playback.Sought += OnSought;
            bus.AddMethodHandler(this);
            await bus.RequestNameAsync(Name, RequestNameOptions.None);
        }
        catch (Exception exception) when (exception is DBusExceptionBase or IOException)
        {
            // A connection that is not used is not kept: the bus would go on seeing a player that answers nothing.
            _session.PropertyChanged -= OnChanged;
            _playback.VolumeChanged -= Tell;
            _playback.Sought -= OnSought;
            _bus = null;
            bus?.Dispose();
            _logger.LogInformation($"The media controls of the desktop are not available ({exception.GetType().Name}).");
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        _disposed = true;
        _session.PropertyChanged -= OnChanged;
        _playback.VolumeChanged -= Tell;
        _playback.Sought -= OnSought;
        _bus?.Dispose();
        _bus = null;
    }

    /// <inheritdoc />
    public ValueTask HandleMethodAsync(MethodContext context)
    {
        if (context.IsDBusIntrospectRequest)
        {
            context.ReplyIntrospectXml([Interfaces], ReadOnlySpan<string>.Empty);
            return default;
        }

        var request = context.Request;
        var member = request.MemberAsString;
        switch (request.InterfaceAsString)
        {
            case Properties when member == "Get":
                Get(context);
                break;
            case Properties when member == "GetAll":
                GetAll(context);
                break;
            case Properties when member == "Set":
                Set(context);
                break;
            case Root when member == "Raise":
                Do(context, _raise);
                break;
            case Root when member == "Quit":
                Do(context, _quit);
                break;
            case Player:
                Command(context, member);
                break;
            default:
                context.ReplyUnknownMethodError();
                break;
        }

        return default;
    }

    private void Command(MethodContext context, string? member)
    {
        switch (member)
        {
            case "Next":
                Do(context, () => _session.SkipAsync(next: true));
                break;
            case "Previous":
                Do(context, () => _session.SkipAsync(next: false));
                break;
            case "Pause" or "Stop":
                Do(context, () => _playback.Pause());
                break;
            case "Play":
                Do(context, () => _playback.Play());
                break;
            case "PlayPause":
                Do(context, () => _session.TogglePlaybackAsync());
                break;
            case "Seek":
                var offset = context.Request.GetBodyReader().ReadInt64() / 1000;
                Do(context, () => _playback.SeekTo(Math.Max(0, _playback.PositionMs + offset)));
                break;
            case "SetPosition":
                var reader = context.Request.GetBodyReader();
                var track = reader.ReadObjectPathAsString();
                var position = reader.ReadInt64() / 1000;
                // A position for a track that is no longer the current one comes too late.
                Do(context, () => track == _told?.Track && position >= 0 && position <= _told.LengthMs ? _playback.SeekTo(position) : Task.CompletedTask);
                break;
            default:
                context.ReplyUnknownMethodError();
                break;
        }
    }

    private void Set(MethodContext context)
    {
        var reader = context.Request.GetBodyReader();
        _ = reader.ReadString();
        var name = reader.ReadString();
        var value = reader.ReadVariantValue();
        switch (name)
        {
            case "Volume" when value.Type == VariantValueType.Double:
                var volume = value.GetDouble();
                Do(context, () => _playback.Volume = double.IsFinite(volume) ? Math.Clamp(volume, 0, 1) : _playback.Volume);
                break;
            case "Shuffle" when value.Type == VariantValueType.Bool:
                var shuffle = value.GetBool();
                Do(context, () => _playback.SetShuffle(shuffle));
                break;
            case "LoopStatus" when value.Type == VariantValueType.String:
                var mode = value.GetString() switch { "Track" => RepeatMode.One, "Playlist" => RepeatMode.All, _ => RepeatMode.Off };
                Do(context, () => _playback.SetRepeat(mode));
                break;
            case "Rate":
                Do(context, () => { });
                break;
            default:
                context.ReplyError("org.freedesktop.DBus.Error.PropertyReadOnly", name);
                break;
        }
    }

    private void Get(MethodContext context)
    {
        var reader = context.Request.GetBodyReader();
        var type = reader.ReadString();
        var name = reader.ReadString();
        if (All(type).FirstOrDefault(property => property.Key == name) is not { Key: not null } found)
        {
            context.ReplyError("org.freedesktop.DBus.Error.UnknownProperty", name);
            return;
        }

        using var writer = context.CreateReplyWriter("v");
        writer.WriteVariant(found.Value);
        context.Reply(writer.CreateMessage());
    }

    private void GetAll(MethodContext context)
    {
        var type = context.Request.GetBodyReader().ReadString();
        using var writer = context.CreateReplyWriter("a{sv}");
        writer.WriteDictionary(All(type).ToArray());
        context.Reply(writer.CreateMessage());
    }

    private IEnumerable<KeyValuePair<string, VariantValue>> All(string type) => type switch
    {
        Root =>
        [
            new("CanQuit", true), new("CanRaise", true), new("HasTrackList", false), new("Identity", "Pocket Music"), new("DesktopEntry", "pocket-music"),
            new("SupportedUriSchemes", VariantValue.Array(Array.Empty<string>())), new("SupportedMimeTypes", VariantValue.Array(Array.Empty<string>())),
        ],
        Player => (_told ?? Facts.Nothing).Properties().Append(new("Position", _playback.PositionMs * 1000)),
        _ => [],
    };

    private void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(PlaybackSession.State) or nameof(PlaybackSession.Current))
            Tell();
    }

    private void OnSought(long positionMs) => Send("Seeked", Player, "x", (ref MessageWriter writer) => writer.WriteInt64(positionMs * 1000));

    private void Tell()
    {
        var now = Read();
        var changed = now.Properties().Where(property => _told is null || !_told.Properties().Contains(property)).ToArray();
        if (_told is { } before)
            changed = [.. changed.Where(property => property.Key != "Metadata" || before with { Status = now.Status, Loop = now.Loop, Shuffle = now.Shuffle, Volume = now.Volume, Next = now.Next, Previous = now.Previous } != now)];
        _told = now;
        if (changed.Length == 0)
            return;
        Send("PropertiesChanged", Properties, "sa{sv}as", (ref MessageWriter writer) =>
        {
            writer.WriteString(Player);
            writer.WriteDictionary(changed);
            writer.WriteArray(Array.Empty<string>());
        });
    }

    private delegate void Body(ref MessageWriter writer);

    private void Send(string member, string type, string signature, Body body)
    {
        if (_bus is not { } bus)
            return;
        try
        {
            var writer = bus.GetMessageWriter();
            try
            {
                writer.WriteSignalHeader(destination: null, path: ObjectPath, @interface: type, member: member, signature: signature);
                body(ref writer);
                bus.TrySendMessage(writer.CreateMessage());
            }
            finally
            {
                writer.Dispose();
            }
        }
        catch (Exception exception) when (exception is DBusExceptionBase or ObjectDisposedException)
        {
            _logger.LogInformation($"The desktop no longer hears the player ({exception.GetType().Name}).");
            _bus = null;
            bus.Dispose();
        }
    }

    // Each device numbers its entries by itself: a position for a track of one is not for the track with that number on another.
    private string Output => _playback.Device is { } device ? Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(device)) : "here";

    private Facts Read()
    {
        var state = _session.State;
        var cover = state.IsQueueActive && _session.Current?.ArtworkHash is { } hash ? _covers.GetPath(hash, ThumbnailSizes.Large) : null;
        return new(
            !_session.HasCurrent ? "Stopped" : _session.ShowsPause ? "Playing" : "Paused",
            state.Queue.Repeat switch { RepeatMode.One => "Track", RepeatMode.All => "Playlist", _ => "None" },
            state.Queue.Shuffle, Math.Round(_playback.Volume, 3), _session.CanSkipNext, _session.HasCurrent && _session.CanSkipPrevious,
            _session.HasCurrent ? $"{ObjectPath}/track/{Output}/{state.Queue.Current?.EntryId ?? 0}" : NoTrack,
            _session.Title, _session.Artist, state.IsQueueActive ? _session.Current?.Album : null, _session.DurationMs,
            cover is not null && File.Exists(cover) ? new Uri(cover).AbsoluteUri : null);
    }

    // The messages of the bus come on its own thread, the player lives on the one of the interface.
    private void Do(MethodContext context, Action action) => Do(context, () =>
    {
        action();
        return Task.CompletedTask;
    });

    private void Do(MethodContext context, Func<Task> action)
    {
        Dispatcher.UIThread.Post(async () =>
        {
            try
            {
                await action();
            }
            catch (Exception exception) when (exception is not OutOfMemoryException)
            {
                _logger.LogError(exception, "A command of the desktop failed.");
            }
        });
        if (context.NoReplyExpected)
            return;
        using var writer = context.CreateReplyWriter(null);
        context.Reply(writer.CreateMessage());
    }

    /// <summary>
    /// What the desktop was told about the player.
    /// </summary>
    /// <param name="Status">
    /// Playing, Paused or Stopped.
    /// </param>
    /// <param name="Loop">
    /// None, Track or Playlist.
    /// </param>
    /// <param name="Shuffle">
    /// Whether the order is mixed.
    /// </param>
    /// <param name="Volume">
    /// The volume from 0 to 1.
    /// </param>
    /// <param name="Next">
    /// Whether there is a next track.
    /// </param>
    /// <param name="Previous">
    /// Whether there is a previous track.
    /// </param>
    /// <param name="Track">
    /// The path of the track.
    /// </param>
    /// <param name="Title">
    /// Its title.
    /// </param>
    /// <param name="Artist">
    /// Its artist.
    /// </param>
    /// <param name="Album">
    /// Its album.
    /// </param>
    /// <param name="LengthMs">
    /// Its length.
    /// </param>
    /// <param name="Cover">
    /// The address of its cover.
    /// </param>
    internal sealed record Facts(string Status, string Loop, bool Shuffle, double Volume, bool Next, bool Previous, string Track, string Title, string Artist,
        string? Album, long LengthMs, string? Cover)
    {
        /// <summary>
        /// A player without a track.
        /// </summary>
        public static Facts Nothing { get; } = new("Stopped", "None", false, 1, false, false, NoTrack, "", "", null, 0, null);

        /// <summary>
        /// The properties of the player except the position.
        /// </summary>
        /// <returns>
        /// The names and the values.
        /// </returns>
        public IEnumerable<KeyValuePair<string, VariantValue>> Properties()
        {
            var has = Track != NoTrack;
            yield return new("PlaybackStatus", Status);
            yield return new("LoopStatus", Loop);
            yield return new("Shuffle", Shuffle);
            yield return new("Volume", Volume);
            yield return new("Rate", 1d);
            yield return new("MinimumRate", 1d);
            yield return new("MaximumRate", 1d);
            yield return new("CanGoNext", Next);
            yield return new("CanGoPrevious", Previous);
            yield return new("CanPlay", has);
            yield return new("CanPause", has);
            yield return new("CanSeek", has && LengthMs > 0);
            yield return new("CanControl", true);
            var metadata = new Dict<string, VariantValue> { ["mpris:trackid"] = new ObjectPath(Track) };
            if (has)
            {
                metadata["xesam:title"] = Title;
                if (Artist.Length > 0)
                    metadata["xesam:artist"] = VariantValue.Array(new[] { Artist });
                if (Album is { Length: > 0 })
                    metadata["xesam:album"] = Album;
                if (LengthMs > 0)
                    metadata["mpris:length"] = LengthMs * 1000;
                if (Cover is not null)
                    metadata["mpris:artUrl"] = Cover;
            }

            yield return new("Metadata", metadata.AsVariantValue());
        }
    }
}
