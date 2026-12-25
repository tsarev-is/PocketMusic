using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;
using PocketMusic.Core.Analysis.Sound;
using PocketMusic.Core.Background;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Metadata;
using PocketMusic.Core.Metadata.Outbound;
using PocketMusic.Core.Recommendations.Control;
using PocketMusic.Core.Recommendations.Explanations;
using PocketMusic.Core.Recommendations.Fragments;
using PocketMusic.Core.Recommendations.Graph;
using PocketMusic.Core.Recommendations.Ranking;
using PocketMusic.Core.Search.Text;

namespace PocketMusic.Core.Recommendations.Editions;

/// <content>
/// The shelf of M5: up to a hundred candidates by the graph, the styles and the novelty, a copy and a fragment of each, and the ones that sound most
/// like the taste of the last weeks. It works from midnight to four; everything it learns is written down candidate by candidate, so a run that is
/// stopped loses nothing. At four the shelf is made of what is known by then.
/// </content>
public sealed partial class DiscoveryShelf
{
    /// <summary>
    /// The hour the search with fragments ends: «Открытия недели» come out.
    /// </summary>
    internal const int SoundNightEnd = 4;

    /// <summary>
    /// The searches and the fragments of a week.
    /// </summary>
    internal const int SoundBudget = 300, Fragments = 100;

    /// <summary>
    /// How many candidates are listed for a week.
    /// </summary>
    internal const int Listed = 100;

    private const int SoundReleasesPerStyle = 10;
    private const int Nearest = 30;
    private const int PerArtist = 2;

    // A fragment that was asked for twice without an answer has ended the process both times.
    private const int FragmentAttempts = 2;

    private const double SoundShare = 0.7;
    private const double RefusalShare = 0.5;

    // The system stops a job after ten minutes; the rest goes on a little later.
    private static readonly TimeSpan Portion = TimeSpan.FromMinutes(8);

    /// <summary>
    /// Whether the candidates are compared by their sound: a model is on the phone, and it has heard what the owner took to lately. Otherwise the shelf
    /// is the one of the graph.
    /// </summary>
    /// <param name="cancellationToken">
    /// Cancels the reading.
    /// </param>
    /// <returns>
    /// <see langword="true"/> when the search with fragments does the work.
    /// </returns>
    public async Task<bool> HearsAsync(CancellationToken cancellationToken = default)
    {
        if (_sound is not { IsReady: true } sound)
        {
            return false;
        }

        await _writer.Ready.WaitAsync(cancellationToken).ConfigureAwait(false);
        return await _writer.Database.ReadAsync(c => SoundStore.ReadTraits(c) is var (model, traits) && model == sound.Model && SoundTaste.Read(c, traits, Now) is not null, cancellationToken)
            .ConfigureAwait(false);
    }

    private async Task<GraphRefreshOutcome> RunBySoundAsync(string week, int spent, CancellationToken token)
    {
        if (!MayAsk(sound: true))
        {
            return await SettleLateAsync(EditionSchedule.ParseDay(week), token).ConfigureAwait(false) ? GraphRefreshOutcome.Done : GraphRefreshOutcome.Deferred;
        }

        var sound = _sound!;
        if (sound.IsHot)
        {
            return GraphRefreshOutcome.Deferred;
        }

        var run = new Run(this, week, spent, 0, token, sound: true);
        var started = _clock.GetTimestamp();
        sound.Clear();
        var ear = sound.Begin();
        try
        {
            await ListAsync(run, week).ConfigureAwait(false);
            var rows = await _writer.Database.ReadAsync(c => ReadCandidates(c, week), token).ConfigureAwait(false);

            // First as many copies as the shelf holds: a night that ends early still has the shelf of the graph.
            var copies = rows.Count(r => r.Offer.Copy is not null);
            foreach (var row in rows.Where(r => r.State == Waiting))
            {
                if (copies >= Size)
                {
                    break;
                }

                copies += await CopyAsync(run, week, row).ConfigureAwait(false) ? 1 : 0;
            }

            var hears = true;
            foreach (var row in await _writer.Database.ReadAsync(c => ReadCandidates(c, week), token).ConfigureAwait(false))
            {
                if (row.State is not (Waiting or FoundCopy))
                {
                    continue;
                }

                run.Check();
                if (sound.IsHot || _clock.GetElapsedTime(started) >= Portion)
                {
                    return GraphRefreshOutcome.Deferred;
                }

                // Without fragments the candidates that already have a copy fill the shelf.
                if (!hears && copies >= Size)
                {
                    break;
                }

                if (row.State == Waiting)
                {
                    if (!await CopyAsync(run, week, row).ConfigureAwait(false))
                    {
                        continue;
                    }

                    copies++;
                }

                hears = hears && await HearAsync(run, ear, week, row).ConfigureAwait(false);
            }

            // A night on which no source answered is no search.
            if (copies == 0 && run.Failed > 0 && run.Spent < run.Budget)
            {
                return GraphRefreshOutcome.Deferred;
            }
        }
        catch (Exception exception) when (exception is OutboundWifiRequiredException or PlaybackDeferredException)
        {
            return await SettleLateAsync(EditionSchedule.ParseDay(week), token).ConfigureAwait(false) ? GraphRefreshOutcome.Done : GraphRefreshOutcome.Deferred;
        }
        catch (OutboundServiceDisabledException)
        {
            return GraphRefreshOutcome.Disabled;
        }
        finally
        {
            ear.Dispose();
            sound.Clear();
        }

        await SettleAsync(week, token).ConfigureAwait(false);
        _store.NotifyChanged();
        return GraphRefreshOutcome.Done;
    }

    // The releases come with the request for their style and are written with it; the artists of the graph fill the rest of the hundred.
    private async Task ListAsync(Run run, string week)
    {
        if (await _writer.Database.ReadAsync(c => c.Scalar<long>("SELECT EXISTS (SELECT 1 FROM discovery_shelf WHERE week = @week AND listed_at IS NOT NULL)", ("@week", week)) != 0, run.Token)
            .ConfigureAwait(false))
        {
            return;
        }

        var profile = await _affinities.LoadAsync(run.Token).ConfigureAwait(false);
        var graph = await _graph.LoadAsync(run.Token).ConfigureAwait(false);
        var pool = await _writer.Database.ReadAsync(c => Candidates.Read(c, week, profile, graph, _clock.GetUtcNow(), _clock.LocalTimeZone, Listed), run.Token).ConfigureAwait(false);
        await _writer.ExecuteAsync(c => c.Execute("DELETE FROM discovery_search WHERE week < @week; DELETE FROM discovery_candidate WHERE week < @week", ("@week", week)), run.Token).ConfigureAwait(false);
        if (_styles is { IsEnabled: true } styles)
        {
            for (var i = 0; i < Math.Min(Styles, pool.Styles.Count); i++)
            {
                if (await AskStyleAsync(run, pool, styles, pool.Styles[i], SoundReleasesPerStyle).ConfigureAwait(false) is not { } releases)
                {
                    continue;
                }

                // The newest release of the first style stands first, then the newest one of the second style.
                var style = i;
                await _writer.ExecuteAsync(c =>
                {
                    for (var j = 0; j < releases.Count; j++)
                    {
                        Insert(c, releases[j], 1 - (double)(j * Styles + style) / (Styles * SoundReleasesPerStyle), FoundCopy);
                    }
                }, run.Token).ConfigureAwait(false);
                await run.AnsweredAsync().ConfigureAwait(false);
            }
        }

        await _writer.ExecuteAsync(c =>
        {
            var artists = pool.Artists.Take(Listed - c.Scalar<int>("SELECT count(*) FROM discovery_candidate WHERE week = @week", ("@week", week))).ToArray();
            for (var i = 0; i < artists.Length; i++)
            {
                Insert(c, artists[i], 1 - (double)i / artists.Length, Waiting);
            }

            c.Execute("INSERT INTO discovery_shelf (week, listed_at) VALUES (@week, @now) ON CONFLICT (week) DO UPDATE SET listed_at = excluded.listed_at", ("@week", week), ("@now", Now));
        }, run.Token).ConfigureAwait(false);

        void Insert(SqliteConnection connection, ReleaseOffer offer, double prior, string state) => connection.Execute(
            "INSERT OR IGNORE INTO discovery_candidate (week, key, prior, offer_json, state) VALUES (@week, @key, @prior, @offer, @state)",
            ("@week", week), ("@key", offer.Key), ("@prior", prior), ("@offer", Write(offer)), ("@state", state));
    }

    // Whether the candidate has a copy now. One no source answered about waits for the next run.
    private async Task<bool> CopyAsync(Run run, string week, Candidate row)
    {
        var (copy, missing) = await FindCopyAsync(run, row.Offer, original: true).ConfigureAwait(false);
        if (copy is null && !missing)
        {
            return false;
        }

        row.Offer = row.Offer with { Copy = copy };
        await _writer.ExecuteAsync(c => c.Execute("UPDATE discovery_candidate SET state = @state, offer_json = @offer WHERE week = @week AND key = @key",
            ("@state", missing ? "missing" : FoundCopy), ("@offer", Write(row.Offer)), ("@week", week), ("@key", row.Offer.Key)), run.Token).ConfigureAwait(false);
        return copy is not null;
    }

    // Whether the next candidate can be heard too.
    private async Task<bool> HearAsync(Run run, ICandidateEar ear, string week, Candidate row)
    {
        if (row.Attempts >= FragmentAttempts)
        {
            await _writer.ExecuteAsync(c => c.Execute("UPDATE discovery_candidate SET state = 'unheard' WHERE week = @week AND key = @key", ("@week", week), ("@key", row.Offer.Key)), run.Token)
                .ConfigureAwait(false);
            return true;
        }

        var reserved = 0;
        HearOutcome outcome;
        float[]? vector;
        using var leave = new Leave(this);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(run.Token, leave.Token);
        try
        {
            (outcome, vector, _) = await ear.HearAsync(row.Offer.Copy!, run.FragmentIntent, ReserveAsync, stop.Token).ConfigureAwait(false);

            // A source reports everything as its own failure: when the run had to stop, the candidate is not to blame. What is heard after the night has
            // ended comes too late for the shelf: the candidate keeps its place by the graph.
            if (outcome != HearOutcome.Heard || _store.Local.Hour >= SoundNightEnd)
            {
                run.Check();
            }
        }
        catch (Exception exception) when (exception is OutboundWifiRequiredException or PlaybackDeferredException or OutboundServiceDisabledException or OperationCanceledException)
        {
            await ForgetAttemptsAsync().ConfigureAwait(false);
            if (exception is OperationCanceledException && leave.Token.IsCancellationRequested)
            {
                run.Check();
                throw new OutboundWifiRequiredException();
            }

            throw;
        }

        switch (outcome)
        {
            case HearOutcome.Refused:
                return false;
            case HearOutcome.NoModel:
                await ForgetAttemptsAsync().ConfigureAwait(false);
                return false;
        }

        await _writer.ExecuteAsync(c => c.Execute(
            "UPDATE discovery_candidate SET state = @state, model = @model, preview_vec = @vector, analyzed_at = @now WHERE week = @week AND key = @key",
            ("@state", vector is null ? "unheard" : Heard), ("@model", vector is null ? null : _sound!.Model), ("@vector", vector is null ? null : SoundMath.Pack(vector)),
            ("@now", vector is null ? null : Now), ("@week", week), ("@key", row.Offer.Key)), run.Token).ConfigureAwait(false);
        return true;

        // Counted before every request for a fragment, also before the one after an expired address: a process killed in the middle has spent it.
        async Task<bool> ReserveAsync(CancellationToken token)
        {
            run.Check();
            var granted = await _writer.ExecuteAsync(c =>
            {
                if (c.Scalar<int>("SELECT attempts FROM discovery_candidate WHERE week = @week AND key = @key", ("@week", week), ("@key", row.Offer.Key)) >= FragmentAttempts ||
                    c.Execute("UPDATE discovery_shelf SET fragments = fragments + 1 WHERE week = @week AND fragments < @most", ("@week", week), ("@most", Fragments)) == 0)
                {
                    return false;
                }

                c.Execute("UPDATE discovery_candidate SET attempts = attempts + 1 WHERE week = @week AND key = @key", ("@week", week), ("@key", row.Offer.Key));
                return true;
            }, token).ConfigureAwait(false);
            reserved += granted ? 1 : 0;
            return granted;
        }

        // The candidate did not end the process. The fragments of the week stay spent: their bytes may have come.
        Task ForgetAttemptsAsync() => _writer.ExecuteAsync(c => c.Execute("UPDATE discovery_candidate SET attempts = max(0, attempts - @reserved) WHERE week = @week AND key = @key",
            ("@reserved", reserved), ("@week", week), ("@key", row.Offer.Key)));
    }

    /// <summary>
    /// Makes the shelf of what is known when its hour has come and no run works on it any more.
    /// </summary>
    /// <returns>
    /// Whether the shelf is made now; without a single copy the search goes on the next night.
    /// </returns>
    private async Task<bool> SettleLateAsync(DateOnly week, CancellationToken token)
    {
        var local = _store.Local;
        if (local.Hour < SoundNightEnd || local < EditionSchedule.VisibleFrom(EditionCatalog.Discoveries, week))
        {
            return false;
        }

        var key = EditionSchedule.Format(week);
        return await HasCopiesAsync(key, token).ConfigureAwait(false) && await SettleAsync(key, token).ConfigureAwait(false);
    }

    // Whether the shelf of the week is not made yet, and there are candidates to make it of.
    private Task<bool> HasCopiesAsync(string week, CancellationToken token) => _writer.Database.ReadAsync(c => !Search(c, week).Done && c.Scalar<long>(
        "SELECT EXISTS (SELECT 1 FROM discovery_candidate WHERE week = @week AND state IN ('found', 'heard', 'unheard'))", ("@week", week)) != 0, token);

    private async Task<bool> SettleAsync(string week, CancellationToken token)
    {
        var (chosen, heard) = await _writer.Database.ReadAsync(c => Choose(c, week, Now, _sound is { IsReady: true }), token).ConfigureAwait(false);
        var settled = await _writer.ExecuteAsync(c =>
        {
            if (Search(c, week).Done)
            {
                return false;
            }

            for (var i = 0; i < chosen.Count; i++)
            {
                EditionStore.WriteOffer(c, List, chosen[i], week, i, Now);
            }

            c.Execute("INSERT INTO discovery_shelf (week, done_at) VALUES (@week, @now) ON CONFLICT (week) DO UPDATE SET done_at = excluded.done_at", ("@week", week), ("@now", Now));
            return true;
        }, token).ConfigureAwait(false);
        if (settled)
        {
            _logger.LogInformation("The shelf of the week has {Count} candidates, chosen from {Heard} by their sound.", chosen.Count, heard);
        }

        return settled;
    }

    // Heard candidates stand by their sound and the graph together, the others by the graph, the styles and the novelty alone: they come in only when
    // they are above the rest there.
    private static (IReadOnlyList<ReleaseOffer> Chosen, int Heard) Choose(SqliteConnection connection, string week, long now, bool hasModel)
    {
        var (model, traits) = SoundStore.ReadTraits(connection);
        var taste = hasModel ? SoundTaste.Read(connection, traits, now) : null;
        var project = model is null || taste is null ? null : SoundStore.ReadProjection(connection, model);
        var refused = connection.Query("SELECT key FROM release_offer WHERE status IN ('dismissed', 'saved', 'queued')", r => r.GetString(0)).ToHashSet(StringComparer.Ordinal);
        var excluded = ExcludedArtists.Read(connection);
        var rows = ReadCandidates(connection, week).Where(r => r.Offer.Copy is not null && !refused.Contains(r.Offer.Key) && !excluded.Has(r.Offer))
            .Select(r => (r.Offer, r.Prior, Vector: taste is not null && r.Vector is { } whole && r.Model == model ? project!(whole) : null)).ToArray();
        var heard = rows.Where(r => r.Vector is not null).ToArray();
        var places = Ranker.Percentiles(heard.Select(r => taste!.Closeness(r.Vector!) - RefusalShare * taste.Refusal(r.Vector!)).ToArray());
        var ranked = heard.Select((r, i) => r.Offer with { Score = SoundShare * places[i] + (1 - SoundShare) * r.Prior, Reason = taste!.Explain(connection, r.Vector!, r.Offer.Artist) })
            .Concat(rows.Where(r => r.Vector is null).Select(r => r.Offer with { Score = r.Prior }))
            .OrderByDescending(o => o.Score).ThenBy(o => o.Key, StringComparer.Ordinal).Take(Nearest);
        var taken = connection.Scalar<int>("SELECT count(*) FROM release_offer WHERE list = @list AND week = @week AND status <> 'missing'", ("@list", List), ("@week", week));
        var artists = new Dictionary<string, int>(StringComparer.Ordinal);
        var albums = new HashSet<(string, string)>();
        var chosen = new List<ReleaseOffer>();
        foreach (var offer in ranked)
        {
            var artist = TextNormalizer.Normalize(offer.Artist);
            if (chosen.Count + taken >= Size || artists.GetValueOrDefault(artist) >= PerArtist || Albums(offer).Any(albums.Contains))
            {
                continue;
            }

            albums.UnionWith(Albums(offer));
            artists[artist] = artists.GetValueOrDefault(artist) + 1;
            chosen.Add(offer);
        }

        return (chosen, heard.Length);

        // An artist of the graph has no release of its own: its album is the one of the copy. Two sources number one album differently, so its name counts too.
        static IEnumerable<(string, string)> Albums(ReleaseOffer offer)
        {
            var artist = TextNormalizer.Normalize(offer.Artist);
            foreach (var name in new[] { offer.Title, offer.Copy?.Album }.OfType<string>().Select(TextNormalizer.Normalize).Where(name => name.Length > 0))
            {
                yield return (artist, name);
            }

            if (offer.Copy is { AlbumId: { Length: > 0 } id } copy)
            {
                yield return ("id:" + copy.Source, id);
            }
        }
    }

    private const string Waiting = "waiting", FoundCopy = "found", Heard = "heard";

    // Best by the graph, the styles and the novelty first.
    private static List<Candidate> ReadCandidates(SqliteConnection connection, string week) => connection.Query(
        "SELECT offer_json, prior, state, model, preview_vec, attempts FROM discovery_candidate WHERE week = @week ORDER BY prior DESC, key",
        r => new Candidate(JsonSerializer.Deserialize(r.GetString(0), RecommendationJson.Default.ReleaseOffer)!, r.GetDouble(1), r.GetString(2), r.GetStringOrNull(3),
            r.IsDBNull(4) ? null : SoundMath.Unpack((byte[])r[4]), r.GetInt32(5)), ("@week", week));

    private static string Write(ReleaseOffer offer) => JsonSerializer.Serialize(offer, RecommendationJson.Default.ReleaseOffer);

    private sealed record Candidate(ReleaseOffer Offer, double Prior, string State, string? Model, float[]? Vector, int Attempts)
    {
        internal ReleaseOffer Offer { get; set; } = Offer;
    }

    /// <summary>
    /// The leave to get a fragment, which ends with the night, the Wi-Fi and the consent, and when music starts. An extractor that runs at that moment is
    /// stopped by the token; it asks for leave only before it starts.
    /// </summary>
    private sealed class Leave : IDisposable
    {
        private readonly DiscoveryShelf _shelf;
        private readonly CancellationTokenSource _ended = new();
        private readonly ITimer _night;

        // The changes are told from other flows.
        private readonly bool _asked = OwnerRun.IsAsked;

        internal Leave(DiscoveryShelf shelf)
        {
            _shelf = shelf;
            Token = _ended.Token;
            var left = EditionSchedule.ToUtc(shelf._store.Local.Date.AddHours(SoundNightEnd), shelf._clock.LocalTimeZone) - shelf._clock.GetUtcNow();
            _night = shelf._clock.CreateTimer(_ => Look(this, EventArgs.Empty), null, left > TimeSpan.Zero ? left : TimeSpan.Zero, Timeout.InfiniteTimeSpan);
            shelf._network.Changed += Look;
            shelf._services.OperationToggled += Look;
            if (shelf._playing is { } playing)
            {
                playing.Changed += Look;
            }
        }

        internal CancellationToken Token { get; }

        private void Look(object? sender, EventArgs e)
        {
            if (_shelf.MayAsk(sound: true, _asked) && _shelf._services.IsOperationEnabled(OutboundOperation.DiscoveryCandidates))
            {
                return;
            }

            try
            {
                _ended.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The fragment was ready at the same moment.
            }
        }

        public void Dispose()
        {
            _shelf._network.Changed -= Look;
            _shelf._services.OperationToggled -= Look;
            if (_shelf._playing is { } playing)
            {
                playing.Changed -= Look;
            }

            _night.Dispose();
            _ended.Dispose();
        }
    }
}
