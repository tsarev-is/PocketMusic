using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Networking;
using PocketMusic.Core.Platform;

namespace PocketMusic.Core.Analysis.Sound;

/// <summary>
/// What the page «Анализ звучания» says about the model.
/// </summary>
public enum SoundModelState
{
    /// <summary>
    /// «Модель не установлена».
    /// </summary>
    Missing,

    /// <summary>
    /// The download runs.
    /// </summary>
    Downloading,

    /// <summary>
    /// «Модель установлена».
    /// </summary>
    Installed,

    /// <summary>
    /// «Доступна новая модель»: the files on the phone are of a version this app no longer uses.
    /// </summary>
    Outdated,

    /// <summary>
    /// «Файл модели повреждён»: a hash does not match; the file is deleted.
    /// </summary>
    Damaged,

    /// <summary>
    /// «Нет сети».
    /// </summary>
    NoNetwork,

    /// <summary>
    /// «Сервер недоступен».
    /// </summary>
    ServerUnavailable,

    /// <summary>
    /// «Мало места».
    /// </summary>
    NoSpace,

    /// <summary>
    /// «Скачивание прервано»: a part is on the phone, and the download goes on from it.
    /// </summary>
    Interrupted,
}

/// <summary>
/// Downloads the pinned files of the sound models by a press of the owner, checks them and deletes them. Nothing else in the app asks for them:
/// without the press no address of a model is contacted.
/// </summary>
/// <remarks>
/// A file is written as <c>name.part</c>, compared with its pinned hash and only then renamed. The set counts as installed only with the mark
/// <c>installed</c>, written after every file of it was compared in the same download; files without the mark are an unfinished download. They are
/// compared again before every portion of the analysis (<see cref="VerifyAsync"/>).
/// </remarks>
public sealed class SoundModelInstaller : IDisposable
{
    /// <summary>
    /// The free space kept besides the files themselves.
    /// </summary>
    internal const long SpaceReserve = 50_000_000;

    private const string DamagedMark = "damaged", InstalledMark = "installed";
    private static readonly TimeSpan Silence = TimeSpan.FromSeconds(30);

    private readonly SoundModelSpec _spec;
    private readonly string _root;
    private readonly HttpClient _http;
    private readonly Func<string, long> _freeSpace;
    private readonly INetworkStatus _network;
    private readonly TimeProvider _time;
    private readonly ILogger<SoundModelInstaller> _logger;
    private readonly Lock _lock = new();
    private readonly SemaphoreSlim _files = new(1, 1);
    private readonly SemaphoreSlim _use = new(1, 1);
    private CancellationTokenSource? _download;
    private CancellationTokenSource _life = new();
    private SoundModelState _state;
    private long _received;
    private bool _streaming;

    /// <summary>
    /// Looks at what is on the phone.
    /// </summary>
    /// <param name="spec">
    /// The models this app pins.
    /// </param>
    /// <param name="root">
    /// The folder of the versions, outside every backup.
    /// </param>
    /// <param name="http">
    /// A client of the outbound factory.
    /// </param>
    /// <param name="freeSpace">
    /// The free bytes on the volume of a folder.
    /// </param>
    /// <param name="network">
    /// Tells «Нет сети» from «Сервер недоступен».
    /// </param>
    /// <param name="time">
    /// The clock of the timeouts.
    /// </param>
    /// <param name="logger">
    /// The diagnostic log.
    /// </param>
    /// <param name="mayDownload">
    /// Whether this build offers the download.
    /// </param>
    public SoundModelInstaller(SoundModelSpec spec, string root, HttpClient http, Func<string, long> freeSpace, INetworkStatus network, TimeProvider time,
        ILogger<SoundModelInstaller> logger, bool mayDownload)
    {
        _spec = spec;
        _root = root;
        _http = http;
        _freeSpace = freeSpace;
        _network = network;
        _time = time;
        _logger = logger;
        MayDownload = mayDownload;
        _state = Look();
    }

    /// <summary>
    /// Raised on any thread when the state or the received size changed.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Whether this build offers the download. It stays off until the licence of the models is confirmed and the checks on a phone pass.
    /// </summary>
    public bool MayDownload { get; }

    /// <summary>
    /// Whether the app shows the sound analysis at all: the download is offered, or a model is on the phone.
    /// </summary>
    public bool IsOffered => MayDownload || State == SoundModelState.Installed;

    /// <summary>
    /// The state of the model.
    /// </summary>
    public SoundModelState State
    {
        get { lock (_lock) return _state; }
    }

    /// <summary>
    /// Whether the models can be used.
    /// </summary>
    public bool IsInstalled => State == SoundModelState.Installed;

    /// <summary>
    /// Whether a model is on the phone: the pinned one, or one of an earlier version that waits for its update.
    /// </summary>
    public bool HasModel
    {
        get
        {
            try
            {
                return IsInstalled || OtherVersions().Any();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                return false;
            }
        }
    }

    /// <summary>
    /// The received bytes of the whole set.
    /// </summary>
    public long Received => Interlocked.Read(ref _received);

    /// <summary>
    /// The size of the whole set.
    /// </summary>
    public long Size => _spec.Size;

    /// <summary>
    /// Whether the volume has room for what is still missing.
    /// </summary>
    public bool HasSpace => _freeSpace(_root) >= Needed() + SpaceReserve;

    /// <summary>
    /// Cancelled when the model is deleted: the work that uses it ends.
    /// </summary>
    internal CancellationToken Life
    {
        get { lock (_lock) return _life.Token; }
    }

    /// <summary>
    /// Waits for a turn to load or run the models. <see cref="DeleteAsync"/> completes only after the turn that runs has ended.
    /// </summary>
    /// <param name="token">
    /// Stops the wait.
    /// </param>
    /// <returns>
    /// The turn; dispose it to end it. Look at <see cref="Life"/> after the wait: the model may have been deleted.
    /// </returns>
    internal async Task<IDisposable> UseAsync(CancellationToken token)
    {
        await _use.WaitAsync(token).ConfigureAwait(false);
        return new Turn(_use);
    }

    private sealed class Turn(SemaphoreSlim use) : IDisposable
    {
        private SemaphoreSlim? _use = use;
        public void Dispose() => Interlocked.Exchange(ref _use, null)?.Release();
    }

    private string Folder => Path.Combine(_root, _spec.Id);

    private string PathOf(SoundModelFile file) => Path.Combine(Folder, file.Name);

    private static long Length(string path) => File.Exists(path) ? new FileInfo(path).Length : 0;

    private bool IsWhole(SoundModelFile file) => Length(PathOf(file)) == file.Size;

    private long Have(SoundModelFile file) => IsWhole(file) ? file.Size : Math.Min(file.Size, Length(PathOf(file) + ".part"));

    private SoundModelState Look()
    {
        try
        {
            if (File.Exists(Path.Combine(Folder, InstalledMark)))
            {
                if (_spec.Files.All(IsWhole)) return SoundModelState.Installed;
                // It was complete once, so this is no interrupted download: a file was cut or replaced while the app was closed.
                _logger.LogWarning("The files of the sound model changed after the installation.");
                foreach (var file in _spec.Files.Where(file => !IsWhole(file))) File.Delete(PathOf(file));
                return MarkDamaged();
            }
            if (File.Exists(Path.Combine(Folder, DamagedMark))) return SoundModelState.Damaged;
            if (Directory.Exists(Folder) && Directory.EnumerateFiles(Folder).Any()) return SoundModelState.Interrupted;
            return OtherVersions().Any() ? SoundModelState.Outdated : SoundModelState.Missing;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The folder of the sound models could not be read ({ErrorType}).", exception.GetType().Name);
            return SoundModelState.Missing;
        }
    }

    private IEnumerable<string> OtherVersions() => Directory.Exists(_root)
        ? Directory.EnumerateDirectories(_root).Where(d => Path.GetFileName(d) != _spec.Id) : [];

    private void Set(SoundModelState state)
    {
        lock (_lock) _state = state;
        Changed?.Invoke();
    }

    /// <summary>
    /// «Скачать модель», «Продолжить», «Повторить» and «Скачать снова»: takes what is missing and installs it.
    /// </summary>
    /// <returns>
    /// A task that completes with the outcome in <see cref="State"/>.
    /// </returns>
    public async Task DownloadAsync()
    {
        CancellationTokenSource cancellation;
        lock (_lock)
        {
            if (!MayDownload || _state is SoundModelState.Installed || _download is not null) return;
            _download = cancellation = new();
        }

        SoundModelState? outcome = null;
        await _files.WaitAsync().ConfigureAwait(false);
        try
        {
            Interlocked.Exchange(ref _received, _spec.Files.Sum(Have));
            _streaming = false;
            Set(SoundModelState.Downloading);
            outcome = await Task.Run(() => TakeAsync(cancellation.Token)).ConfigureAwait(false);
        }
        catch (Exception) when (cancellation.IsCancellationRequested)
        {
            // Whatever the broken connection threw, it was «Отменить».
            Remove(Folder);
            outcome = Look();
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            // The address is public, the message may still name a folder of the phone.
            _logger.LogWarning("The sound model was not downloaded ({ErrorType}, {Status}).", exception.GetType().Name, (exception as HttpRequestException)?.StatusCode);
            outcome = Explain(exception);
        }
        finally
        {
            lock (_lock) _download = null;
            Set(outcome ?? Look());
            _files.Release();
            cancellation.Dispose();
        }
    }

    private async Task<SoundModelState> TakeAsync(CancellationToken token)
    {
        // What an earlier attempt left may have changed since: a file of the right size is compared as well.
        foreach (var file in _spec.Files.Where(IsWhole))
        {
            if (await HashAsync(PathOf(file), token).ConfigureAwait(false) == file.Sha256) continue;
            _logger.LogWarning("The sound model file {File} changed since it was downloaded; it is taken again.", file.Name);
            File.Delete(PathOf(file));
            Interlocked.Exchange(ref _received, _spec.Files.Sum(Have));
        }
        if (_spec.Files.Any(file => !IsWhole(file)))
        {
            if (!HasSpace) return SoundModelState.NoSpace;
            if (!_network.IsConnected) return SoundModelState.NoNetwork;
        }
        Directory.CreateDirectory(Folder);
        File.Delete(Path.Combine(Folder, DamagedMark));
        var intent = OutboundIntent.SoundModel();
        long before = 0;
        foreach (var file in _spec.Files)
        {
            if (!IsWhole(file))
            {
                await TakeAsync(file, before, intent, token).ConfigureAwait(false);
                var hash = await HashAsync(PathOf(file) + ".part", token).ConfigureAwait(false);
                if (hash != file.Sha256)
                {
                    _logger.LogWarning("The sound model file {File} has another hash than the pinned one.", file.Name);
                    File.Delete(PathOf(file) + ".part");
                    return MarkDamaged();
                }
                File.Move(PathOf(file) + ".part", PathOf(file), overwrite: true);
            }
            before += file.Size;
            Receive(before);
        }

        await File.WriteAllTextAsync(Path.Combine(Folder, InstalledMark), _spec.Id, token).ConfigureAwait(false);
        foreach (var other in OtherVersions().ToList()) Remove(other);
        _logger.LogInformation("The sound model {Model} is installed.", _spec.Id);
        return SoundModelState.Installed;
    }

    private long Needed() => _spec.Files.Sum(file => file.Size - Have(file));

    private async Task TakeAsync(SoundModelFile file, long before, OutboundIntent intent, CancellationToken token)
    {
        var path = PathOf(file) + ".part";
        var have = Length(path);
        if (have > file.Size)
        {
            File.Delete(path);
            have = 0;
        }
        if (have == file.Size) return;

        using var request = new HttpRequestMessage(HttpMethod.Get, file.Source);
        request.Options.Set(OutboundHttpClientFactory.Operation, intent);
        request.Options.Set(OutboundHttpClientFactory.OwnerCancellation, token);
        if (have > 0) request.Headers.Range = new RangeHeaderValue(have, null);
        // A connection that went silent ends the attempt; each block starts the wait anew.
        using var silence = new CancellationTokenSource(Silence, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, silence.Token);
        request.Options.Set(OutboundHttpClientFactory.ReadBody, (response, _) => WriteAsync(response, linked.Token));
        try
        {
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable) File.Delete(path);
            response.EnsureSuccessStatusCode();
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new IOException("The server stopped answering.");
        }

        async Task WriteAsync(HttpResponseMessage response, CancellationToken stop)
        {
            // A server may answer a request for the rest with the whole file.
            var rest = response.StatusCode == HttpStatusCode.PartialContent && response.Content.Headers.ContentRange?.From == have;
            if (response.StatusCode == HttpStatusCode.PartialContent && !rest) throw new InvalidDataException("The server sent another part of the file.");
            var position = rest ? have : 0;
            _streaming = true;
            await using var input = await response.Content.ReadAsStreamAsync(stop).ConfigureAwait(false);
            await using var output = new FileStream(path, rest ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.None);
            var buffer = new byte[64 * 1024];
            int count;
            while ((count = await input.ReadAsync(buffer, stop).ConfigureAwait(false)) != 0)
            {
                silence.CancelAfter(Silence);
                position += count;
                // More than was pinned can only be another file; its hash will not match, so it is not worth the space.
                if (position > file.Size) throw new InvalidDataException("The server sent more than the pinned file.");
                await output.WriteAsync(buffer.AsMemory(0, count), stop).ConfigureAwait(false);
                Receive(before + position);
            }
            output.Flush(flushToDisk: true);
            if (position != file.Size) throw new IOException("The file of the sound model was cut short.");
            _streaming = false;
        }
    }

    private void Receive(long bytes)
    {
        var previous = Interlocked.Exchange(ref _received, bytes);
        // A hundred steps are enough for the bar.
        if (bytes * 100 / _spec.Size != previous * 100 / _spec.Size) Changed?.Invoke();
    }

    private SoundModelState Explain(Exception exception)
    {
        try
        {
            if (_freeSpace(_root) < Needed()) return SoundModelState.NoSpace;
            // What came stays and is used only after its hash was checked.
            if (exception is InvalidDataException)
            {
                foreach (var part in Directory.EnumerateFiles(Folder, "*.part").ToList()) File.Delete(part);
                return MarkDamaged();
            }
            // Only a transfer that ran can be interrupted. A server that refused a later file sent nothing of it, whatever the files before it are.
            if (_streaming && Received > 0) return SoundModelState.Interrupted;
        }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The folder of the sound models could not be read ({ErrorType}).", failure.GetType().Name);
        }
        return _network.IsConnected ? SoundModelState.ServerUnavailable : SoundModelState.NoNetwork;
    }

    private SoundModelState MarkDamaged()
    {
        File.Delete(Path.Combine(Folder, InstalledMark));
        File.WriteAllText(Path.Combine(Folder, DamagedMark), string.Empty);
        return SoundModelState.Damaged;
    }

    /// <summary>
    /// «Отменить»: stops the download and deletes what came.
    /// </summary>
    public void Cancel()
    {
        lock (_lock) _download?.Cancel();
    }

    /// <summary>
    /// «Удалить модель»: the analysis stops and the files go; what was found out about the tracks stays.
    /// </summary>
    /// <returns>
    /// A task that completes when no model runs any more and the space is free.
    /// </returns>
    public async Task DeleteAsync()
    {
        Cancel();
        await _files.WaitAsync().ConfigureAwait(false);
        try
        {
            CancellationTokenSource life;
            lock (_lock)
            {
                life = _life;
                _life = new();
                _state = SoundModelState.Missing;
            }
            await life.CancelAsync().ConfigureAwait(false);
            Changed?.Invoke();
            using var use = await UseAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.Run(() => Remove(_root)).ConfigureAwait(false);
            Interlocked.Exchange(ref _received, 0);
        }
        finally
        {
            Set(Look());
            _files.Release();
        }
    }

    private void Remove(string folder)
    {
        try
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The files of a sound model could not be deleted ({ErrorType}).", exception.GetType().Name);
        }
    }

    /// <summary>
    /// Compares every file with its pinned hash right before the models are loaded. A file that changed on the disk is deleted and never used.
    /// </summary>
    /// <param name="token">
    /// Stops the check.
    /// </param>
    /// <returns>
    /// The folder of the files, or <see langword="null"/> when there is nothing to use.
    /// </returns>
    internal async Task<string?> VerifyAsync(CancellationToken token)
    {
        if (!IsInstalled) return null;
        await _files.WaitAsync(token).ConfigureAwait(false);
        try
        {
            if (!IsInstalled) return null;
            foreach (var file in _spec.Files)
            {
                if (IsWhole(file) && await HashAsync(PathOf(file), token).ConfigureAwait(false) == file.Sha256) continue;
                _logger.LogWarning("The sound model file {File} changed after the installation.", file.Name);
                File.Delete(PathOf(file));
                Set(MarkDamaged());
                return null;
            }
            return Folder;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning("The sound model could not be checked ({ErrorType}).", exception.GetType().Name);
            Set(Look());
            return null;
        }
        finally
        {
            _files.Release();
        }
    }

    private static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token).ConfigureAwait(false));
    }

    /// <inheritdoc />
    public void Dispose()
    {
        Cancel();
        _http.Dispose();
        _life.Dispose();
    }
}
