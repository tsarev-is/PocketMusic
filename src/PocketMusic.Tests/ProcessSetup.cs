using System.Globalization;
using SQLitePCL;

namespace PocketMusic.Tests;

/// <summary>
/// Settings of the test process made before any test runs.
/// </summary>
[SetUpFixture]
public sealed class ProcessSetup
{
    /// <summary>
    /// Makes Russian the interface language of every thread, the headless UI thread included: the tests were written for
    /// the Russian texts, and the English ones are checked with <see cref="TestLanguage" /> or <c>[SetUICulture("en-US")]</c>.
    /// </summary>
    [OneTimeSetUp]
    public void UseRussianInterface() => CultureInfo.DefaultThreadCurrentUICulture = TestLanguage.Russian;

    /// <summary>
    /// Turns off the memory statistics of SQLite, which must happen before SQLite starts.
    /// </summary>
    /// <remarks>
    /// With the statistics on, every allocation of every connection takes one process-wide mutex. Fixtures run in parallel,
    /// each with its own temporary libraries, and their migrations then spend their time waiting for that mutex: sixteen
    /// threads made eighty libraries in 48 s with it and in 2 s without it. Nothing in the app or the tests reads the statistics.
    /// </remarks>
    [OneTimeSetUp]
    public void TurnOffSqliteMemoryStatistics()
    {
        Batteries_V2.Init();
        var result = raw.sqlite3_config(raw.SQLITE_CONFIG_MEMSTATUS, 0);
        if (result != raw.SQLITE_OK)
        {
            throw new InvalidOperationException($"SQLite was started before the test setup: sqlite3_config returned {result}.");
        }
    }
}
