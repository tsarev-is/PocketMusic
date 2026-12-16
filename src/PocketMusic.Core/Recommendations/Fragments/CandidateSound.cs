using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Preview;
using PocketMusic.Core.Search.Online;
using PocketMusic.Core.Sources;

namespace PocketMusic.Core.Recommendations.Fragments;

/// <summary>
/// What came of hearing a candidate.
/// </summary>
public enum HearOutcome
{
    /// <summary>
    /// Its sound is known.
    /// </summary>
    Heard,

    /// <summary>
    /// No fragment of it could be had or read.
    /// </summary>
    NoFragment,

    /// <summary>
    /// The models cannot be used now: nothing was asked for.
    /// </summary>
    NoModel,

    /// <summary>
    /// No fragment may be asked for any more: nothing was.
    /// </summary>
    Refused,
}

/// <summary>
/// Tells how something outside the collection sounds, from a fragment of it.
/// </summary>
public interface ICandidateSound
{
    /// <summary>
    /// The version of the models the vectors are made with.
    /// </summary>
    string Model { get; }

    /// <summary>
    /// Whether a model is on the phone.
    /// </summary>
    bool IsReady { get; }

    /// <summary>
    /// Whether the phone is too warm for the models.
    /// </summary>
    bool IsHot { get; }

    /// <summary>
    /// Removes the fragments an interrupted run left in the cache.
    /// </summary>
    void Clear();

    /// <summary>
    /// Begins a run. Nothing is loaded before the first candidate.
    /// </summary>
    /// <returns>
    /// The run; dispose it to release the models.
    /// </returns>
    ICandidateEar Begin();
}

/// <summary>
/// One run over candidates.
/// </summary>
public interface ICandidateEar : IDisposable
{
    /// <summary>
    /// Hears the fragment of a copy.
    /// </summary>
    /// <param name="copy">
    /// The copy.
    /// </param>
    /// <param name="intent">
    /// The declared operation of every request.
    /// </param>
    /// <param name="reserve">
    /// Asked before the fragment is sought and once more before an expired address is sought again: whether one more fragment may be had.
    /// </param>
    /// <param name="token">
    /// Stops the work.
    /// </param>
    /// <returns>
    /// What came of it, with the whole vector of a heard candidate and the styles the model heard in it.
    /// </returns>
    /// <exception cref="OutboundWifiRequiredException">
    /// The phone left the Wi-Fi.
    /// </exception>
    /// <exception cref="PlaybackDeferredException">
    /// Music plays.
    /// </exception>
    Task<(HearOutcome Outcome, float[]? Vector, IReadOnlyList<SoundStyle>? Styles)> HearAsync(RawResult copy, OutboundIntent intent, Func<CancellationToken, Task<bool>> reserve,
        CancellationToken token);
}

/// <summary>
/// Hears fragments with the models of the analysis of the collection, never beside it: both take turns at the decoder.
/// </summary>
/// <param name="sound">
/// The models.
/// </param>
/// <param name="analysis">
/// The analysis of the collection, which shares the decoder.
/// </param>
/// <param name="fragments">
/// Loads the audio.
/// </param>
/// <param name="decoder">
/// Decodes it.
/// </param>
/// <param name="resolver">
/// Finds the stream of a copy.
/// </param>
/// <param name="sources">
/// The resolvers of single sources, asked first.
/// </param>
/// <param name="services">
/// The switches of «Внешние сервисы».
/// </param>
/// <param name="device">
/// The temperature of the phone.
/// </param>
/// <param name="clock">
/// The clock.
/// </param>
/// <param name="logger">
/// The log.
/// </param>
public sealed class CandidateSound(SoundAnalysis sound, AnalysisWork analysis, FragmentSource fragments, IFragmentDecoder decoder, IPreviewStreamResolver resolver,
    IEnumerable<ISourcePreviewResolver> sources, ExternalServices services, IAnalysisConditions device, TimeProvider clock, ILogger<CandidateSound> logger) : ICandidateSound
{
    // The turn at the decoder is given back as often as the analysis of the collection does it.
    private static readonly TimeSpan Turn = TimeSpan.FromMinutes(4);

    // Finding the stream, loading and hearing one candidate.
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(90);

    private readonly IReadOnlyList<ISourcePreviewResolver> _sources = [.. sources];

    /// <inheritdoc />
    public string Model => sound.Model;

    /// <inheritdoc />
    public bool IsReady => sound.IsReady;

    /// <inheritdoc />
    public bool IsHot => device.Hot;

    /// <inheritdoc />
    public void Clear()
    {
        try
        {
            fragments.Clear();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("The fragments of candidates could not be removed ({ErrorType}).", exception.GetType().Name);
        }
    }

    /// <inheritdoc />
    public ICandidateEar Begin() => new Ear(this);

    private async Task<SoundPass> LoadAsync(RawResult raw, OutboundIntent intent, Func<CancellationToken, Task<bool>> reserve, CancellationToken token)
    {
        var copy = ResultNormalizer.Normalize(raw);
        var source = _sources.FirstOrDefault(s => s.Handles(copy)) ?? resolver;
        for (var attempt = 0; ; attempt++)
        {
            var stream = await source.ResolveAsync(copy, token).ConfigureAwait(false);
            try
            {
                using var media = await fragments.OpenAsync(stream, intent, token).ConfigureAwait(false);
                SoundPass pass;
                try
                {
                    pass = await Task.Run(() => decoder.Decode(media, sound.Inputs, token), token).ConfigureAwait(false);
                }
                catch (Exception) when (media.Failure is not null)
                {
                    // The decoder only saw the stream end.
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(media.Failure);
                    throw;
                }

                if (media.Failure is { } failure)
                {
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
                }

                media.CheckDecoded(pass.DurationMs);
                return pass;
            }
            catch (FragmentExpiredException) when (attempt == 0)
            {
                // Bytes of the first address may have come already: the second one is a fragment of its own.
                if (!await reserve(token).ConfigureAwait(false))
                {
                    throw;
                }

                logger.LogDebug("The address of a fragment has expired and is resolved again.");
            }
        }
    }

    private sealed class Ear(CandidateSound owner) : ICandidateEar
    {
        private IDisposable? _turn;
        private SoundAnalysis.Portion? _portion;
        private long _since;

        public async Task<(HearOutcome, float[]?, IReadOnlyList<SoundStyle>?)> HearAsync(RawResult copy, OutboundIntent intent, Func<CancellationToken, Task<bool>> reserve,
            CancellationToken token)
        {
            if (!await OpenAsync(token).ConfigureAwait(false))
            {
                return (HearOutcome.NoModel, null, null);
            }

            if (!await reserve(token).ConfigureAwait(false))
            {
                return (HearOutcome.Refused, null, null);
            }

            // Whatever asks for the stream of a copy does it as this operation, not as a preview of the owner.
            using var scope = OutboundIntent.BeginAutomatic(new AutomaticWork(() => owner.Services.IsOperationEnabled(intent.Operation), intent.MayDispatch) { Intent = intent });
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
            limit.CancelAfter(Patience);
            try
            {
                var pass = await owner.LoadAsync(copy, intent, reserve, limit.Token).ConfigureAwait(false);
                return await _portion!.DescribeAsync(pass.Inputs, limit.Token).ConfigureAwait(false) is { } description
                    ? (HearOutcome.Heard, description.Vector, description.Styles) : (HearOutcome.NoFragment, null, null);
            }
            catch (Exception exception) when (exception is not (OutOfMemoryException or OutboundWifiRequiredException or PlaybackDeferredException))
            {
                token.ThrowIfCancellationRequested();
                if (_portion is { IsOver: true })
                {
                    return (HearOutcome.NoModel, null, null);
                }

                owner.Logger.LogInformation("A fragment of {Source} could not be heard ({ErrorType}).", copy.Source, exception.GetType().Name);
                return (HearOutcome.NoFragment, null, null);
            }
        }

        private async Task<bool> OpenAsync(CancellationToken token)
        {
            if (_portion is { IsOver: false } && owner.Clock.GetElapsedTime(_since) < Turn)
            {
                return true;
            }

            Dispose();
            _turn = await owner.Analysis.EnterDecoderAsync(token).ConfigureAwait(false);
            _since = owner.Clock.GetTimestamp();
            _portion = owner.Sound.Begin();
            if (_portion is not null && await _portion.OpenAsync(token).ConfigureAwait(false))
            {
                return true;
            }

            Dispose();
            return false;
        }

        public void Dispose()
        {
            _portion?.Dispose();
            _portion = null;
            _turn?.Dispose();
            _turn = null;
        }
    }

    private SoundAnalysis Sound => sound;

    private AnalysisWork Analysis => analysis;

    private ExternalServices Services => services;

    private TimeProvider Clock => clock;

    private ILogger Logger => logger;
}
