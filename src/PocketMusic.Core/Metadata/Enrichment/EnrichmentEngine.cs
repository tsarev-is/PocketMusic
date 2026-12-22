using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Tags;
using PocketMusic.Core.Metadata.CoverArt;
using PocketMusic.Core.Metadata.Credits;
using PocketMusic.Core.Metadata.Lrclib;
using PocketMusic.Core.Metadata.Outbound;

namespace PocketMusic.Core.Metadata.Enrichment;

/// <summary>
/// Identifies one imported file and puts the result into the library, the file and the album cover; then looks for its lyrics and
/// loads the credits of its recording. The failure of a service is an outcome of the file («сервис недоступен»), never an error of
/// the import.
/// </summary>
public sealed class EnrichmentEngine
{
    private readonly EnrichmentStore _store;
    private readonly Identifier _identifier;
    private readonly FileRewriter _rewriter;
    private readonly CoverPolicy _covers;
    private readonly LibraryDbWriter _writer;
    private readonly ExternalServices _services;
    private readonly TagReader _reader;
    private readonly MetadataTuning _tuning;
    private readonly TimeProvider _time;
    private readonly ILogger<EnrichmentEngine> _logger;
    private readonly LyricsFinder? _lyrics;
    private readonly TrackCredits? _credits;
    private readonly IPlayingTracks? _playing;

    /// <summary>
    /// Creates the engine.
    /// </summary>
    /// <param name="store">
    /// The state of the enrichment.
    /// </param>
    /// <param name="identifier">
    /// Finds the recording and the edition.
    /// </param>
    /// <param name="rewriter">
    /// Writes the tags into the file.
    /// </param>
    /// <param name="covers">
    /// Refreshes the album's cover.
    /// </param>
    /// <param name="writer">
    /// Reads the fingerprint identification of the file.
    /// </param>
    /// <param name="services">
    /// The switches of the external services.
    /// </param>
    /// <param name="reader">
    /// Reads the tags.
    /// </param>
    /// <param name="tuning">
    /// The tuning constants.
    /// </param>
    /// <param name="time">
    /// The clock.
    /// </param>
    /// <param name="logger">
    /// Log.
    /// </param>
    /// <param name="lyrics">
    /// Finds the lyrics of a file; without it the lyrics step is left out.
    /// </param>
    /// <param name="credits">
    /// Loads the credits of a recording; without it the credits step is left out.
    /// </param>
    /// <param name="playing">
    /// Tells whether music plays: the lyrics and credits steps wait meanwhile.
    /// </param>
    public EnrichmentEngine(EnrichmentStore store, Identifier identifier, FileRewriter rewriter, CoverPolicy covers, LibraryDbWriter writer,
        ExternalServices services, TagReader reader, MetadataTuning tuning, TimeProvider time, ILogger<EnrichmentEngine> logger,
        LyricsFinder? lyrics = null, TrackCredits? credits = null, IPlayingTracks? playing = null)
    {
        _lyrics = lyrics;
        _credits = credits;
        _playing = playing;
        _store = store;
        _identifier = identifier;
        _rewriter = rewriter;
        _covers = covers;
        _writer = writer;
        _services = services;
        _reader = reader;
        _tuning = tuning;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Raised when the state of a file changes (the sheet of the track shows it).
    /// </summary>
    public event EventHandler? Changed;

    /// <summary>
    /// Raised when files were queued again and a portion has to be scheduled.
    /// </summary>
    public event EventHandler? Requeued;

    /// <summary>
    /// Raised with the time when MusicBrainz is asked again after it did not answer.
    /// </summary>
    public event EventHandler<DateTimeOffset>? RetryScheduled;

    /// <summary>
    /// Enriches a file that waits for it.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="cancellationToken">
    /// Stops the work (the system stopped the job).
    /// </param>
    /// <returns>
    /// A task that completes when the file has an outcome.
    /// </returns>
    public async Task EnrichAsync(long fileId, CancellationToken cancellationToken)
    {
        var subject = await _store.LoadAsync(fileId, cancellationToken).ConfigureAwait(false);
        if (subject is null)
        {
            return;
        }

        if (subject is { IsIdentified: true, Outcome: EnrichmentOutcome.Pending } && MayAsk())
        {
            try
            {
                await IdentifyAsync(subject, cancellationToken).ConfigureAwait(false);
            }
            catch (PlaybackDeferredException)
            {
                // A request waited for its turn while playback began. Leave it queued.
                return;
            }
        }

        if (_playing is { IsPlaying: true } && (subject.LyricsStep == EnrichmentStep.Pending || subject.CreditsStep == EnrichmentStep.Pending))
        {
            // Music plays: nothing is asked about lyrics and credits on its own until it stops, so that the time of a request
            // never tells what is being listened to. The steps stay queued as they are (a run does not take an item twice, so
            // it ends), and the coordinator schedules a portion when playback pauses or ends.
            return;
        }

        // The lyrics and the credits come after the identification: it may give the track its real recording, and both belong to it.
        // Each step ends on its own: a service that does not answer leaves the other step and the next files alone. Music may start
        // at any moment: every request of the steps asks MayAsk again right before it leaves, and a step that may not ask stays queued.
        if (subject.LyricsStep == EnrichmentStep.Pending && MayAsk())
        {
            await LyricsStepAsync(fileId, cancellationToken).ConfigureAwait(false);
        }

        if (subject.CreditsStep == EnrichmentStep.Pending && MayAsk())
        {
            await CreditsStepAsync(fileId, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Tells whether the steps may ask a service on their own now: not while music plays.
    /// </summary>
    private bool MayAsk() => _playing is not { IsPlaying: true };

    /// <summary>
    /// Queues the steps that have become due since the last run: «текста нет» past its recheck period, «сервис недоступен» past
    /// its pause, a recording that has no outcome yet, credits older than their time. A step that waits for a service that is
    /// switched off, or for MusicBrainz during its pause, stays where it is.
    /// </summary>
    /// <returns>
    /// A task that completes when the steps are queued.
    /// </returns>
    public async Task QueueDueAsync()
    {
        if (_lyrics is not null && _services.IsEnabled(OutboundProvider.Lrclib))
        {
            await QueueLyricsAsync().ConfigureAwait(false);
        }

        if (_credits is not null)
        {
            var reachable = _services.IsEnabled(OutboundProvider.MusicBrainz) && _time.GetUtcNow() >= await _store.GetRetryAfterAsync().ConfigureAwait(false);
            await _store.RequeueCreditsAsync(waiting: reachable).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Queues the lyrics step of the files whose time has come, of those that never had one, and of those YouTube Music was not asked about.
    /// </summary>
    /// <param name="all">
    /// <see langword="true"/> to queue every file that waits (a service was switched on).
    /// </param>
    /// <returns>
    /// How many files were queued.
    /// </returns>
    public Task<int> QueueLyricsAsync(bool all = false)
    {
        if (!all && _lyrics?.PausedUntil is { } until)
        {
            // While LRCLIB does not answer the files stay where they are, and are queued when its pause is over.
            RetryScheduled?.Invoke(this, until);
            return Task.FromResult(0);
        }

        return _store.RequeueLyricsAsync(all, _lyrics?.AsksYouTube == true);
    }

    /// <summary>
    /// Queues the lyrics step of the tracks whose tags changed so that LRCLIB would be asked another question than the one it
    /// answered with «текста нет».
    /// </summary>
    /// <param name="trackIds">
    /// The tracks that changed.
    /// </param>
    /// <returns>
    /// How many files were queued.
    /// </returns>
    public async Task<int> QueueChangedLyricsAsync(IReadOnlyList<long> trackIds)
    {
        if (_lyrics is null || trackIds.Count == 0)
        {
            return 0;
        }

        return await _store.RequeueLyricsOfTracksAsync(await _lyrics.ChangedQueriesAsync(trackIds).ConfigureAwait(false)).ConfigureAwait(false);
    }

    /// <summary>
    /// The lyrics step of a file: the tags first, then the services. The file waits when LRCLIB is switched off or a service did not answer.
    /// </summary>
    private async Task LyricsStepAsync(long fileId, CancellationToken cancellationToken)
    {
        if (_lyrics is null)
        {
            // Nothing can run the step: the file leaves the queue instead of being offered to every portion again.
            await _store.SetLyricsStepAsync(fileId, EnrichmentStep.Waiting).ConfigureAwait(false);
            return;
        }

        try
        {
            var result = await _lyrics.RunStepAsync(fileId, OutboundIntent.AfterImport, cancellationToken, MayAsk).ConfigureAwait(false);
            if (result.IsDeferred)
            {
                // Music started: nothing was asked, and the step stays queued for the portion after playback stops.
                return;
            }

            await _store.SetLyricsStepAsync(fileId, result.IsDone ? EnrichmentStep.Done : EnrichmentStep.Waiting).ConfigureAwait(false);
            if (result.RetryAt is { } at)
            {
                RetryScheduled?.Invoke(this, at);
            }
            else if (!result.IsDone && _services.IsEnabled(OutboundProvider.Lrclib) && await QueueLyricsAsync(all: true).ConfigureAwait(false) > 0)
            {
                // LRCLIB was switched on while the step ran and the queueing after the switch has passed already.
                Requeued?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            _logger.LogWarning(exception, "{Code} The lyrics step of file {File} failed.", "MD-005", fileId);
            await _store.SetLyricsStepAsync(fileId, EnrichmentStep.Waiting).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// The credits step of a file: a recording with an MBID gets its credits through the one queue of MusicBrainz; a recording
    /// without one has nothing to ask. The file waits when MusicBrainz is switched off or did not answer.
    /// </summary>
    private async Task CreditsStepAsync(long fileId, CancellationToken cancellationToken)
    {
        if (_credits is null)
        {
            await _store.SetCreditsStepAsync(fileId, EnrichmentStep.Waiting).ConfigureAwait(false);
            return;
        }

        try
        {
            if (await _credits.MbidOfFileAsync(fileId, cancellationToken).ConfigureAwait(false) is not { } mbid
                || await _credits.IsCurrentAsync(mbid, cancellationToken).ConfigureAwait(false))
            {
                await _store.SetCreditsStepAsync(fileId, EnrichmentStep.Done).ConfigureAwait(false);
                return;
            }

            if (!_services.IsEnabled(OutboundProvider.MusicBrainz) || _time.GetUtcNow() < await _store.GetRetryAfterAsync().ConfigureAwait(false))
            {
                await _store.SetCreditsStepAsync(fileId, EnrichmentStep.Waiting).ConfigureAwait(false);
                return;
            }

            await _credits.RefreshAsync(mbid, OutboundIntent.AfterImport, cancellationToken, MayAsk).ConfigureAwait(false);
            await _store.SetCreditsStepAsync(fileId, EnrichmentStep.Done).ConfigureAwait(false);
            RaiseChanged();
        }
        catch (PlaybackDeferredException)
        {
            // Music started while the request waited for its turn: nothing was sent, and the step stays queued.
        }
        catch (OutboundServiceDisabledException)
        {
            await _store.SetCreditsStepAsync(fileId, EnrichmentStep.Waiting).ConfigureAwait(false);
        }
        catch (MetadataUnavailableException exception)
        {
            _logger.LogInformation("MusicBrainz is not available ({Reason}); the credits wait for a later portion.", exception.Message);
            var at = _time.GetUtcNow() + _tuning.UnavailableBackoff;
            await _store.SetRetryAfterAsync(at).ConfigureAwait(false);
            await _store.SetCreditsStepAsync(fileId, EnrichmentStep.Waiting).ConfigureAwait(false);
            RetryScheduled?.Invoke(this, at);
        }
        catch (Exception exception) when (exception is not (OperationCanceledException or OutOfMemoryException))
        {
            _logger.LogWarning(exception, "{Code} The credits step of file {File} failed.", "MD-005", fileId);
            await _store.SetCreditsStepAsync(fileId, EnrichmentStep.Waiting).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Identifies a file that waits for it in MusicBrainz.
    /// </summary>
    private async Task IdentifyAsync(EnrichmentSubject subject, CancellationToken cancellationToken)
    {
        var fileId = subject.FileId;
        if (subject is { CoverPending: true, KnownReleaseMbid: not null })
        {
            // An identified file that has only its cover left gets the cover of the edition it was downloaded from.
            await CompleteKnownEditionCoverAsync(subject, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!_services.IsEnabled(OutboundProvider.MusicBrainz))
        {
            await RecordDisabledAsync(fileId).ConfigureAwait(false);
            return;
        }

        if (_time.GetUtcNow() < await _store.GetRetryAfterAsync().ConfigureAwait(false))
        {
            // The service did not answer a moment ago: the rest of the portion does not wait for it again.
            await _store.PutOffAsync(fileId).ConfigureAwait(false);
            RaiseChanged();
            return;
        }

        TagSnapshot tags;
        string source;
        try
        {
            if (await _rewriter.ReadSourceAsync(fileId, cancellationToken).ConfigureAwait(false) is not { } read)
            {
                throw new IOException("The file is not the one the library knows.");
            }

            (tags, source) = read;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // The file leaves the queue (a file that stayed would be offered to every portion again), and a later trigger queues it again.
            _logger.LogInformation("The file of a track waiting for enrichment could not be read ({ErrorType}).", exception.GetType().Name);
            await _store.SetOutcomeAsync(fileId, EnrichmentOutcome.Unavailable).ConfigureAwait(false);
            RaiseChanged();
            return;
        }

        var fingerprintMbid = await _writer.Database.ReadAsync(c => c.Scalar<string>(
            "SELECT acoustid_recording_mbid FROM file_analysis WHERE file_id=@id AND identity_by_fingerprint=1 AND acoustid_state='confirmed'",
            ("@id", fileId)), cancellationToken).ConfigureAwait(false);
        if (fingerprintMbid != null && tags.RecordingMbid == null) tags = tags with { RecordingMbid = fingerprintMbid };
        var intent = OutboundIntent.AutomaticEnrichment(MayAsk);
        try
        {
            var result = await _identifier.IdentifyAsync(tags, subject.KnownReleaseMbid, intent, cancellationToken).ConfigureAwait(false);
            switch (result)
            {
                case IdentifyResult.Found found:
                    await ApplyAsync(subject, tags, source, found.Identification, intent, cancellationToken, automatic: true, holdOnCoverFailure: true).ConfigureAwait(false);
                    break;
                case IdentifyResult.NeedsReview review:
                    await _store.SaveCandidatesAsync(fileId, review.Candidates).ConfigureAwait(false);
                    await _store.SetOutcomeAsync(fileId, EnrichmentOutcome.NeedsReview).ConfigureAwait(false);
                    break;
                default:
                    await _store.SetOutcomeAsync(fileId, EnrichmentOutcome.NotFound).ConfigureAwait(false);
                    break;
            }
        }
        catch (OutboundServiceDisabledException)
        {
            await RecordDisabledAsync(fileId).ConfigureAwait(false);
            return;
        }
        catch (MetadataUnavailableException exception)
        {
            _logger.LogInformation("MusicBrainz is not available ({Reason}); the file waits for a later portion.", exception.Message);
            await RecordUnavailableAsync(fileId).ConfigureAwait(false);
            return;
        }

        RaiseChanged();
    }

    /// <summary>
    /// Forgets the remembered searches of a file, so that its next identification asks MusicBrainz again.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <returns>
    /// A task that completes when the searches are forgotten.
    /// </returns>
    public async Task ForgetSearchAsync(long fileId)
    {
        if (await _store.LoadAsync(fileId).ConfigureAwait(false) is not { } subject)
        {
            return;
        }

        try
        {
            await _identifier.ForgetSearchesAsync(_reader.Read(subject.Path, _reader.Sniff(subject.Path))).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation("The tags of a file could not be read to forget its searches ({ErrorType}).", exception.GetType().Name);
        }
    }

    /// <summary>
    /// Records that the service did not answer and sets the pause before it is asked again; the pause is stored, so a reconnect or a
    /// restart does not end it early.
    /// </summary>
    private async Task RecordUnavailableAsync(long fileId, bool coverPending = false)
    {
        var at = _time.GetUtcNow() + _tuning.UnavailableBackoff;
        await _store.SetRetryAfterAsync(at).ConfigureAwait(false);
        await _store.SetOutcomeAsync(fileId, EnrichmentOutcome.Unavailable, coverPending: coverPending).ConfigureAwait(false);
        RetryScheduled?.Invoke(this, at);
        RaiseChanged();
    }

    /// <summary>
    /// Records that a service is switched off. The owner may have switched it on while the request was running and the queueing after
    /// the switch has passed already: the switch is read again after the outcome is stored.
    /// </summary>
    private async Task RecordDisabledAsync(long fileId)
    {
        await _store.SetOutcomeAsync(fileId, EnrichmentOutcome.Disabled).ConfigureAwait(false);
        if (_services.IsEnabled(OutboundProvider.MusicBrainz) && await _store.RequeueAsync(EnrichmentOutcome.Disabled).ConfigureAwait(false) > 0)
        {
            Requeued?.Invoke(this, EventArgs.Empty);
        }

        RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);

    /// <summary>
    /// Applies the candidate the owner chose.
    /// </summary>
    /// <param name="fileId">
    /// The file.
    /// </param>
    /// <param name="candidate">
    /// The chosen candidate.
    /// </param>
    /// <param name="cancellationToken">
    /// Gives up.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the candidate was applied; <see langword="false"/> when the service could not be reached or no longer
    /// knows the candidate, or the file changed meanwhile (the file stays «нужна проверка»).
    /// </returns>
    public async Task<bool> ChooseAsync(long fileId, EnrichmentCandidate candidate, CancellationToken cancellationToken)
    {
        var subject = await _store.LoadAsync(fileId, cancellationToken).ConfigureAwait(false);
        if (subject is null)
        {
            return false;
        }

        var intent = OutboundIntent.AfterImport;
        try
        {
            if (await _rewriter.ReadSourceAsync(fileId, cancellationToken).ConfigureAwait(false) is not var (tags, source))
            {
                return false;
            }

            if (await _identifier.IdentifyCandidateAsync(candidate, tags, intent, cancellationToken).ConfigureAwait(false) is not { } identification)
            {
                return false;
            }

            if (!await ApplyAsync(subject, tags, source, identification, intent, cancellationToken, automatic: false, holdOnCoverFailure: false).ConfigureAwait(false))
            {
                return false;
            }

            // The recording has its MBID now: a file whose credits are loaded on their own gets them in the next portion.
            if (subject.CreditsStep != EnrichmentStep.Off)
            {
                await _store.RequeueCreditsOfFileAsync(subject.FileId).ConfigureAwait(false);
                Requeued?.Invoke(this, EventArgs.Empty);
            }

            return true;
        }
        catch (Exception exception) when (exception is MetadataUnavailableException or OutboundServiceDisabledException or IOException or UnauthorizedAccessException)
        {
            _logger.LogInformation("The chosen candidate could not be applied ({ErrorType}).", exception.GetType().Name);
            return false;
        }
    }

    // MusicBrainz names the song; which version of it the file is, its own title says: «(Live)» and «(Remastered 2011)» stay, and a title whose version the
    // service does not know, or has another one for, stays whole.
    private static TagEdit KeepVersion(TagEdit edit, string path, TagSnapshot tags)
    {
        if (edit.Title is not { } provided)
        {
            return edit;
        }

        var (title, sure) = TitleQualifiers.Merge(TitleQualifiers.LocalTitle(path, tags), provided);
        return edit with { Title = sure ? title : string.IsNullOrWhiteSpace(tags.Title) ? provided : null };
    }

    // False when nothing was applied: the file or what is known of it changed while the edition was looked up.
    private async Task<bool> ApplyAsync(EnrichmentSubject subject, TagSnapshot tags, string source, Identification identification, OutboundIntent intent,
        CancellationToken cancellationToken, bool automatic, bool holdOnCoverFailure)
    {
        var edit = KeepVersion(identification.ToTagEdit(), subject.Path, tags);
        var summary = EnrichmentStore.Summary(identification.Release?.Title, identification.Release?.Date);

        // The cover is fetched before the tags change: when Cover Art Archive does not answer, the file and the library stay as they were
        // and the whole step is tried again, instead of an album that has new tags and no cover and an outcome «недоступен».
        if (edit.ReleaseMbid is { } mbid && subject.TrackId is { } track &&
            await _covers.ReleaseOfAsync(track, cancellationToken).ConfigureAwait(false) is { } release)
        {
            if (automatic && await _rewriter.RejectSupersededAsync(subject.FileId, edit, cancellationToken).ConfigureAwait(false))
                return false;
            try
            {
                await _covers.PrefetchEditionAsync(release, mbid, intent, cancellationToken).ConfigureAwait(false);
            }
            catch (OutboundServiceDisabledException)
            {
                // The policy checks the current settings when applying the cover.
            }
            catch (MetadataUnavailableException)
            {
                if (holdOnCoverFailure)
                {
                    await RecordUnavailableAsync(subject.FileId).ConfigureAwait(false);
                    return false;
                }
            }
        }

        var result = await _rewriter.PlanAsync(subject.FileId, edit, summary, cancellationToken, automatic, source).ConfigureAwait(false);
        if (result == FileRewriter.ApplyResult.Superseded) return false;
        if (result == FileRewriter.ApplyResult.Write)
        {
            await _rewriter.RunAsync(subject.FileId, cancellationToken).ConfigureAwait(false);
        }

        if (subject.TrackId is not { } trackId)
            return true;

        CoverRefreshResult cover;
        try
        {
            cover = await RefreshCoverAsync(trackId, intent, cancellationToken).ConfigureAwait(false);
        }
        catch (PlaybackDeferredException)
        {
            await _store.SetOutcomeAsync(subject.FileId, EnrichmentOutcome.Pending, summary, coverPending: edit.ReleaseMbid is not null).ConfigureAwait(false);
            return true;
        }
        switch (cover)
        {
            case CoverRefreshResult.Disabled:
                await _store.SetOutcomeAsync(subject.FileId, EnrichmentOutcome.Found, summary, coverPending: true).ConfigureAwait(false);

                // Cover Art Archive may have been switched on while the request ran: the switch is read again after the outcome is stored.
                if (_services.IsEnabled(OutboundProvider.CoverArtArchive) && await _store.RequeueCoversAsync().ConfigureAwait(false) > 0)
                {
                    Requeued?.Invoke(this, EventArgs.Empty);
                }

                break;
            case CoverRefreshResult.Unavailable:
                await RecordUnavailableAsync(subject.FileId).ConfigureAwait(false);
                break;
        }

        return true;
    }

    private async Task CompleteKnownEditionCoverAsync(EnrichmentSubject subject, CancellationToken token)
    {
        if (_time.GetUtcNow() < await _store.GetRetryAfterAsync().ConfigureAwait(false))
        {
            await _store.PutOffAsync(subject.FileId, coverPending: true).ConfigureAwait(false);
            RaiseChanged();
            return;
        }
        var step = subject.TrackId is { } track
            ? await RefreshCoverAsync(track, OutboundIntent.AutomaticEnrichment(MayAsk), token).ConfigureAwait(false)
            : CoverRefreshResult.Done;
        if (step == CoverRefreshResult.Unavailable)
        {
            await RecordUnavailableAsync(subject.FileId, coverPending: true).ConfigureAwait(false);
            return;
        }
        await _store.SetOutcomeAsync(subject.FileId, EnrichmentOutcome.Found, coverPending: step == CoverRefreshResult.Disabled).ConfigureAwait(false);
        if (step == CoverRefreshResult.Disabled && _services.IsEnabled(OutboundProvider.CoverArtArchive) &&
            await _store.RequeueCoversAsync().ConfigureAwait(false) > 0)
            Requeued?.Invoke(this, EventArgs.Empty);
        RaiseChanged();
    }

    private async Task<CoverRefreshResult> RefreshCoverAsync(long track, OutboundIntent intent, CancellationToken token) =>
        await _covers.ReleaseOfAsync(track, token).ConfigureAwait(false) is { } release
            ? await _covers.RefreshOneAsync(release, intent, token, wifiOnly: true).ConfigureAwait(false)
            : CoverRefreshResult.Done;
}
