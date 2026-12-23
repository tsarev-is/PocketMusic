using System.Globalization;
using PocketMusic.Core.Podcasts;
using PocketMusic.Resources;

namespace PocketMusic.Texts;

/// <summary>
/// The texts of the channels and playlists of YouTube among the podcasts.
/// </summary>
internal static class VideoTexts
{
    // The feed of a channel shows so many of its last videos: there may be more of them.
    private const int FeedSize = 15;

    /// <summary>
    /// Tells how many videos have appeared since the owner last looked.
    /// </summary>
    /// <param name="count">
    /// The number, at least one.
    /// </param>
    /// <returns>
    /// «3 новых видео».
    /// </returns>
    internal static string New(int count) =>
        count < FeedSize ? Loc.Count("Podcasts.NewVideos", count) : Loc.Format(Strings.Podcasts_NewVideosMore, count);

    /// <summary>
    /// Tells why YouTube does not give the audio of a video.
    /// </summary>
    /// <param name="failure">
    /// The reason.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    internal static string Failure(VideoFailure failure) => failure switch
    {
        VideoFailure.Gone => Strings.Podcasts_VideoGone,
        VideoFailure.Private => Strings.Podcasts_VideoPrivate,
        VideoFailure.AgeRestricted => Strings.Podcasts_VideoAge,
        VideoFailure.RegionRestricted => Strings.Podcasts_VideoRegion,
        VideoFailure.MembersOnly => Strings.Podcasts_VideoMembers,
        VideoFailure.NotOver => Strings.Podcasts_VideoNotOver,
        VideoFailure.Refused => Strings.Podcasts_VideoRefused,
        VideoFailure.NoVideos => Strings.Podcasts_NoVideos,
        _ => Strings.Podcasts_VideoUnclear,
    };

    /// <summary>
    /// Tells why a channel or a playlist cannot be added.
    /// </summary>
    /// <param name="failure">
    /// The reason.
    /// </param>
    /// <returns>
    /// The text.
    /// </returns>
    internal static string ChannelFailure(VideoFailure failure) =>
        failure is VideoFailure.Gone or VideoFailure.Private ? Strings.Podcasts_ChannelGone : Failure(failure);

    /// <summary>
    /// Writes a date YouTube tells only roughly: the month within a year, the year after that.
    /// </summary>
    /// <param name="date">
    /// The date.
    /// </param>
    /// <param name="now">
    /// The time now.
    /// </param>
    /// <returns>
    /// «примерно 2022».
    /// </returns>
    internal static string RoughDate(DateTimeOffset date, DateTimeOffset now) => Loc.Format(Strings.Podcasts_RoughDate,
        date.ToString(now - date < TimeSpan.FromDays(364) ? "MMMM yyyy" : "yyyy", CultureInfo.CurrentUICulture));
}
