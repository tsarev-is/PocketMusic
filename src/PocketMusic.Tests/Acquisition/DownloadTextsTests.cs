using System.Reflection;
using PocketMusic.Core.Acquisition;
using PocketMusic.Texts;

namespace PocketMusic.Tests.Acquisition;

/// <summary>
/// The table «причина > действие», the sections of the list and the texts of rows, the notification and TalkBack.
/// </summary>
public sealed class DownloadTextsTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 10, 12, 0, 0, TimeSpan.Zero);

    [TestCase(DownloadReason.WifiRequired, DownloadAction.DownloadOverMobile)]
    [TestCase(DownloadReason.NoNetwork, DownloadAction.NetworkSettings)]
    [TestCase(DownloadReason.LowSpace, DownloadAction.FreeSpace)]
    [TestCase(DownloadReason.SignInRequired, DownloadAction.SignIn)]
    [TestCase(DownloadReason.FileAccessRequired, DownloadAction.GrantAccess)]
    [TestCase(DownloadReason.ChoiceRequired, DownloadAction.ChooseVersion)]
    [TestCase(DownloadReason.ScheduleRefused, DownloadAction.StartAgain)]
    [TestCase(DownloadReason.Blocked, DownloadAction.Retry)]
    [TestCase(DownloadReason.Unavailable, DownloadAction.OtherSource)]
    [TestCase(DownloadReason.Protected, DownloadAction.Remove)]
    [TestCase(DownloadReason.ExtractorBroken, DownloadAction.UpdateExtractor)]
    [TestCase(DownloadReason.VerificationFailed, DownloadAction.Retry)]
    [TestCase(DownloadReason.PartialAlbum, DownloadAction.RetryAlbum)]
    [TestCase(DownloadReason.Lost, DownloadAction.DownloadAgain)]
    [TestCase(DownloadReason.NoMatchingCopy, DownloadAction.AddToWishlist)]
    [TestCase(DownloadReason.AlreadyInCollection, DownloadAction.Open)]
    [TestCase(DownloadReason.Other, DownloadAction.Retry)]
    [TestCase(DownloadReason.DrcOnly, DownloadAction.OtherSource)]
    [TestCase(DownloadReason.AlreadyThisCopy, DownloadAction.Open)]
    [TestCase(DownloadReason.TargetChanged, DownloadAction.Open)]
    [TestCase(DownloadReason.TargetRemoved, DownloadAction.Remove)]
    [TestCase(DownloadReason.TargetRevoked, DownloadAction.Remove)]
    [TestCase(DownloadReason.AwaitingReview, DownloadAction.OpenReview)]
    [TestCase(DownloadReason.DifferentRecording, DownloadAction.Open)]
    [TestCase(DownloadReason.ReviewReplaced, DownloadAction.Open)]
    [TestCase(DownloadReason.ReviewKept, DownloadAction.Open)]
    public void EveryReason_HasItsAction(DownloadReason reason, DownloadAction action)
    {
        Assert.Multiple(() =>
        {
            Assert.That(DownloadActions.ForReason(reason), Is.EqualTo(action));
            Assert.That(DownloadTexts.Reason(reason, "YouTube"), Is.Not.Empty);
            Assert.That(DownloadTexts.ActionLabel(action), Is.Not.Empty);
        });
    }

    [Test]
    public void EveryReasonButNone_IsInTheTable()
    {
        foreach (var reason in Enum.GetValues<DownloadReason>().Where(r => r != DownloadReason.None))
        {
            Assert.That(DownloadActions.ForReason(reason), Is.Not.Null, reason.ToString());
        }
    }

    [Test]
    public void WaitingRows_ShowTheActionOfTheirReasonFirst()
    {
        var wifi = new DownloadJob { State = DownloadState.WaitingForNetwork, Reason = DownloadReason.WifiRequired };
        var choice = new DownloadJob { State = DownloadState.WaitingForUser, Reason = DownloadReason.ChoiceRequired };

        Assert.Multiple(() =>
        {
            Assert.That(DownloadActions.For(wifi), Is.EqualTo(new[] { DownloadAction.DownloadOverMobile, DownloadAction.Pause, DownloadAction.Cancel }));
            Assert.That(DownloadActions.For(choice)[0], Is.EqualTo(DownloadAction.ChooseVersion));
            Assert.That(DownloadTexts.Status(wifi), Is.EqualTo("Ждёт Wi-Fi"));
        });
    }

    [Test]
    public void BlockedSource_OffersRetryAndAnotherSourceAndNamesTheSource()
    {
        var job = new DownloadJob { State = DownloadState.Failed, Reason = DownloadReason.Blocked, Source = "YouTube", Kind = DownloadKind.Track };

        Assert.Multiple(() =>
        {
            Assert.That(DownloadActions.For(job).Take(2), Is.EqualTo(new[] { DownloadAction.Retry, DownloadAction.OtherSource }));
            Assert.That(DownloadActions.For(job), Does.Contain(DownloadAction.Details));
            Assert.That(DownloadTexts.Status(job), Does.StartWith("YouTube недоступен из текущей сети"));
        });
    }

    [TestCase(DownloadReason.Blocked, "telegram_unreachable", "Не удалось скачать")]
    [TestCase(DownloadReason.SignInRequired, null, "Не удалось скачать")]
    [TestCase(DownloadReason.Other, "archive_rejected/zip_corrupt", "Архив не импортирован")]
    public void FailedHistoricalDownloadsDoNotSuggestRetrying(DownloadReason reason, string? detail, string status)
    {
        var job = new DownloadJob { Source = "Telegram", State = DownloadState.Failed, Reason = reason, ErrorDetail = detail };

        Assert.That(DownloadTexts.Status(job), Is.EqualTo(status));
        Assert.That(DownloadTexts.Reason(reason, job.Source), Is.EqualTo("Не удалось скачать"));
        Assert.That(DownloadActions.For(job), Does.Not.Contain(DownloadAction.Retry).And.Not.Contain(DownloadAction.SignIn));
    }

    [Test]
    public void Details_ShowTheTechnicalCodeOnlyThere()
    {
        var job = new DownloadJob
        {
            Id = 7, State = DownloadState.Failed, Reason = DownloadReason.Other, ErrorDetail = "http_429", Source = "YouTube", Title = "Кукушка",
            EngineVersion = "2026.11.01", CreatedAt = Now, UpdatedAt = Now,
        };

        var details = string.Join("\n", DownloadTexts.DetailLines(job, TimeZoneInfo.Utc));

        Assert.Multiple(() =>
        {
            Assert.That(details, Does.Contain("http_429"));
            Assert.That(details, Does.Contain("2026.11.01"));
            Assert.That(DownloadTexts.Status(job), Does.Not.Contain("http_429"));
            Assert.That(DownloadTexts.RowName(job), Does.Not.Contain("http_429"));
        });
    }

    [Test]
    public void Sections_AreInTheirOrderAndDoneKeepsSevenDays()
    {
        DownloadJob Root(long id, DownloadState state, DownloadReason reason = DownloadReason.None, int daysAgo = 0) => new()
        {
            Id = id, Kind = DownloadKind.Track, State = state, Reason = reason, Title = "Т" + id,
            CreatedAt = Now.AddDays(-daysAgo), UpdatedAt = Now.AddDays(-daysAgo), FinishedAt = state == DownloadState.Imported ? Now.AddDays(-daysAgo) : null,
        };
        var jobs = new[]
        {
            Root(1, DownloadState.Imported, daysAgo: 1), Root(2, DownloadState.Queued), Root(3, DownloadState.Downloading),
            Root(4, DownloadState.Failed, DownloadReason.Blocked), Root(5, DownloadState.WaitingForUser, DownloadReason.ChoiceRequired),
            Root(6, DownloadState.Imported, daysAgo: 8), Root(7, DownloadState.Cancelled), Root(8, DownloadState.WaitingForUser, DownloadReason.LowSpace),
            Root(9, DownloadState.WaitingForNetwork, DownloadReason.WifiRequired), Root(10, DownloadState.Paused),
            new DownloadJob { Id = 11, ParentId = 3, Kind = DownloadKind.Track, State = DownloadState.Failed },
        };

        var sections = DownloadActions.Group(jobs, Now);

        Assert.Multiple(() =>
        {
            Assert.That(sections.Select(s => s.Section), Is.EqualTo(new[]
            {
                DownloadSection.NeedsAction, DownloadSection.Errors, DownloadSection.Active, DownloadSection.Waiting, DownloadSection.Done,
            }));
            Assert.That(sections[0].Jobs.Select(j => j.Id), Is.EqualTo(new[] { 5L }));
            Assert.That(sections[1].Jobs.Select(j => j.Id), Is.EqualTo(new[] { 4L }));
            Assert.That(sections[2].Jobs.Select(j => j.Id), Is.EqualTo(new[] { 3L }));
            Assert.That(sections[3].Jobs.Select(j => j.Id), Is.EquivalentTo(new[] { 2L, 8L, 9L, 10L }));
            Assert.That(sections[4].Jobs.Select(j => j.Id), Is.EqualTo(new[] { 1L }), "a job older than 7 days leaves «Готово»");
            Assert.That(sections.Select(s => DownloadTexts.SectionTitle(s.Section)),
                Is.EqualTo(new[] { "Нужно ваше действие", "Ошибки", "Активные", "Ожидают", "Готово" }));
        });
    }

    [Test]
    public void Transfer_TellsBytesSpeedAndTimeOrThatTheSizeIsUnknown()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DownloadTexts.Transfer(12_400_000, 31_000_000, 1_200_000), Is.EqualTo("12,4 / 31 МБ · 1,2 МБ/с · ~15 с"));
            Assert.That(DownloadTexts.Transfer(12_400_000, null, 1_200_000), Is.EqualTo("12,4 МБ · 1,2 МБ/с · размер неизвестен"));
            Assert.That(DownloadTexts.Percent(1_000, 4_000), Is.EqualTo("25\u00a0%"));
            Assert.That(DownloadTexts.Percent(1_000, null), Is.Empty, "without a size there is no percent");
        });
    }

    [Test]
    public void WhatWaitsForTheOwnerIsSpokenOnTheButtonAndTheTab()
    {
        Assert.Multiple(() =>
        {
            Assert.That(DownloadTexts.ButtonName(2), Is.EqualTo("Загрузки, требуют внимания 2"));
            Assert.That(DownloadTexts.TabAttention("Библиотека"), Is.EqualTo("Библиотека, есть загрузки, требующие внимания"));
            Assert.That(DownloadTexts.ButtonName(0), Is.EqualTo("Загрузки"));
        });
    }

    [Test]
    public void Announcements_TellDoneAndErrorsWithoutPercent()
    {
        var downloading = new DownloadJob { Title = "Кукушка", State = DownloadState.Downloading, BytesDone = 10, BytesTotal = 40 };

        Assert.Multiple(() =>
        {
            Assert.That(DownloadTexts.Announcement(downloading, downloading with { State = DownloadState.Imported }), Is.EqualTo("„Кукушка“: готово"));
            Assert.That(DownloadTexts.Announcement(downloading, downloading with { State = DownloadState.Failed, Reason = DownloadReason.Unavailable }),
                Is.EqualTo("„Кукушка“: ошибка. Удалено или скрыто владельцем"));
            Assert.That(DownloadTexts.Announcement(downloading with { State = DownloadState.Queued }, downloading), Is.Null, "progress is not spoken");
            Assert.That(DownloadTexts.Announcement(downloading, downloading with { BytesDone = 30 }), Is.Null);
            Assert.That(DownloadTexts.RowName(downloading), Does.Not.Contain("%"));
        });
    }

    [Test]
    public void Notification_TellsTheTrackTheAlbumOrTheDiscography()
    {
        var track = new DownloadJob { Id = 1, Kind = DownloadKind.Track, Title = "Кукушка", State = DownloadState.Downloading, BytesDone = 1, BytesTotal = 2 };
        var album = new DownloadJob { Id = 2, Kind = DownloadKind.Album, Title = "Группа крови", State = DownloadState.Downloading };
        DownloadJob Child(long id, DownloadState state) => new() { Id = id, ParentId = 2, Kind = DownloadKind.Track, State = state, Title = "Т" };

        Assert.Multiple(() =>
        {
            Assert.That(DownloadTexts.Notification([track]), Is.EqualTo("Скачивается „Кукушка“ · 50\u00a0%"));
            Assert.That(DownloadTexts.Notification([album, Child(3, DownloadState.Imported), Child(4, DownloadState.Downloading), Child(5, DownloadState.Queued)]),
                Is.EqualTo("„Группа крови“: 1/3 трека"));
            Assert.That(DownloadTexts.Notification([track, album, Child(3, DownloadState.Imported)]), Does.StartWith("Загрузки: 1/2"));
            Assert.That(DownloadTexts.Notification([track with { State = DownloadState.Imported }]), Is.Null, "nothing to tell when everything is done");
            Assert.That(DownloadTexts.Notification([
                    new DownloadJob { Id = 10, Kind = DownloadKind.Discography, Title = "Кино", Artist = "Кино", State = DownloadState.Downloading },
                    new DownloadJob { Id = 11, ParentId = 10, Kind = DownloadKind.Album, State = DownloadState.Imported },
                    new DownloadJob { Id = 12, ParentId = 10, Kind = DownloadKind.Album, State = DownloadState.Downloading },
                    new DownloadJob { Id = 13, ParentId = 11, Kind = DownloadKind.Track, State = DownloadState.Imported },
                    new DownloadJob { Id = 14, ParentId = 12, Kind = DownloadKind.Track, State = DownloadState.Imported },
                    new DownloadJob { Id = 15, ParentId = 12, Kind = DownloadKind.Track, State = DownloadState.Downloading },
                ]),
                Is.EqualTo("Дискография Кино: 1/2 альбома · 2/3 трека"));
        });
    }

    [Test]
    public void Texts_HaveNoLongDash()
    {
        var constants = typeof(DownloadTexts).GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.IsLiteral)
            .Select(f => (string)f.GetValue(null)!);
        var produced = Enum.GetValues<DownloadReason>().Select(r => DownloadTexts.Reason(r, "YouTube"))
            .Concat(Enum.GetValues<DownloadAction>().Select(DownloadTexts.ActionLabel))
            .Concat(Enum.GetValues<DownloadSection>().Select(DownloadTexts.SectionTitle))
            .Concat(Enum.GetValues<DownloadState>().Select(s => DownloadTexts.Status(new DownloadJob { State = s, Title = "Т" })));

        // The channel message is prescribed verbatim by the link-download spec.
        Assert.That(DownloadTexts.Reason(DownloadReason.Channel), Is.EqualTo("Скачать канал по ссылке нельзя"));
        Assert.That(constants.Concat(produced), Has.None.Contains("—"));
    }
}
