using Microsoft.Extensions.Logging;
using PocketMusic.Core.Library;
using PocketMusic.Core.Library.Data;
using PocketMusic.Core.Library.Health;
using PocketMusic.Core.Platform;
using PocketMusic.Core.Text;
using PocketMusic.Health;
using PocketMusic.Resources;
using PocketMusic.Settings;
using PocketMusic.Shell;
using PocketMusic.Texts;
using PocketMusic.ViewModels;

namespace PocketMusic.Home;

/// <summary>
/// What the app did not dare to tidy in the library by itself, asked on Home. «Позже» puts the card away until there is something new to decide.
/// </summary>
/// <param name="queries">
/// Reads the questions.
/// </param>
/// <param name="writer">
/// Knows when the database is ready.
/// </param>
/// <param name="signals">
/// Tells that the work in the background found something.
/// </param>
/// <param name="library">
/// Tells that the library changed.
/// </param>
/// <param name="settings">
/// Keeps what was put off.
/// </param>
/// <param name="navigator">
/// Opens the lists where the owner decides.
/// </param>
/// <param name="clock">
/// Waits for a burst of changes to settle.
/// </param>
/// <param name="logger">
/// Log.
/// </param>
public sealed class LibraryQuestionsViewModel(HealthQueries queries, LibraryDbWriter writer, HealthSignals signals, LibraryEvents library, IAppSettings settings, INavigator navigator,
    TimeProvider clock, ILogger<LibraryQuestionsViewModel> logger)
{
    /// <summary>
    /// The setting with the questions that were put off.
    /// </summary>
    public const string LaterKey = "home.questions.later";

    private static readonly HealthCategory[] Order = [HealthCategory.Duplicates, HealthCategory.ScatteredAlbums, HealthCategory.UntidyNames];
    private readonly SettingsRefreshDelay _refresh = new(clock);
    private IReadOnlyList<HealthQuestion> _questions = [];
    private int _request;

    /// <summary>
    /// Raised on the UI thread when the card says something else.
    /// </summary>
    public event Action? Changed;

    /// <summary>
    /// Whether there is something new to decide.
    /// </summary>
    public bool IsOffered { get; private set; }

    /// <summary>
    /// The heading.
    /// </summary>
    public string Title => _questions is [{ Category: HealthCategory.Duplicates }] ? Strings.HomeQuestions_CopiesTitle : Strings.HomeQuestions_Title;

    /// <summary>
    /// What it is about: the one question itself, or how many there are of each kind.
    /// </summary>
    public string Detail => _questions is [var one]
        ? Loc.Format(one.Category switch
        {
            HealthCategory.Duplicates => Strings.HomeQuestions_Copies,
            HealthCategory.ScatteredAlbums => Strings.HomeQuestions_Album,
            _ => Strings.HomeQuestions_Name,
        }, one.Title)
        : string.Join(" · ", _questions.GroupBy(question => question.Category).OrderBy(group => Array.IndexOf(Order, group.Key))
            .Select(group => Loc.Format(Strings.HomeQuestions_Part, HealthTexts.Name(group.Key), TextFormat.Number(group.Count()))));

    /// <summary>
    /// Opens the list of the questions, or the report when they are of several kinds.
    /// </summary>
    public void Open()
    {
        if (_questions.Count > 0)
            navigator.Open(_questions.All(question => question.Category == _questions[0].Category) ? new HealthCategoryRef(_questions[0].Category) : new HealthReportRef());
    }

    /// <summary>
    /// «Позже»: these questions do not bring the card back.
    /// </summary>
    public void Later()
    {
        settings.Set(LaterKey, string.Join('\n', _questions.Select(question => question.Key)));
        Show(_questions);
    }

    /// <summary>
    /// Follows the library while Home is shown.
    /// </summary>
    public void StartObserving()
    {
        signals.Changed += Schedule;
        library.Changed += LibraryChanged;
        _ = ReadAsync();
    }

    /// <summary>
    /// Stops following it.
    /// </summary>
    public void StopObserving()
    {
        signals.Changed -= Schedule;
        library.Changed -= LibraryChanged;
        _refresh.Cancel();
    }

    internal async Task ReadAsync()
    {
        var request = Interlocked.Increment(ref _request);
        try
        {
            // Home may open before the start has brought the database up to date.
            await writer.Ready.ConfigureAwait(false);
            var questions = await queries.ReadQuestionsAsync().ConfigureAwait(false);
            UiThread.Run(() =>
            {
                if (request == Volatile.Read(ref _request))
                    Show(questions);
            });
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            logger.LogWarning(exception, "What waits for a decision could not be read.");
        }
    }

    private void Show(IReadOnlyList<HealthQuestion> questions)
    {
        var later = settings.Get(LaterKey)?.Split('\n') ?? [];
        _questions = questions;
        IsOffered = questions.Any(question => !later.Contains(question.Key, StringComparer.Ordinal));
        Changed?.Invoke();
    }

    private void LibraryChanged(object? sender, LibraryChange change) => Schedule();

    private void Schedule() => UiThread.Run(() => _refresh.Schedule(() => _ = ReadAsync()));
}
