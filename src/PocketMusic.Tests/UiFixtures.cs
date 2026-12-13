using System.Reflection;
using Avalonia.Headless.NUnit;
using NUnit.Framework.Interfaces;
using NUnit.Framework.Internal;

[assembly: Parallelizable(ParallelScope.Fixtures)]
[assembly: PocketMusic.Tests.UiFixtures]

namespace PocketMusic.Tests;

/// <summary>
/// Keeps the fixtures with Avalonia headless tests apart from the parallel run: category «UI», one shard category each,
/// and no other fixture runs beside them.
/// </summary>
/// <remarks>
/// The headless application, its dispatcher and <c>App.Services</c> are process-wide, and view models post their updates to
/// <c>Application.Current</c>: a fixture that ran beside a UI test would see that test's application. One process has one
/// headless UI thread, so a sharded run takes the UI fixtures in <see cref="ShardsVariable" /> processes
/// of their own (category <c>UI0</c>, <c>UI1</c>, ...) and everything else in one parallel process.
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly)]
public sealed class UiFixturesAttribute : NUnitAttribute, IApplyToTest
{
    /// <summary>
    /// The category of every UI fixture.
    /// </summary>
    public const string Category = "UI";

    /// <summary>
    /// The environment variable with the number of UI shards; without it all UI fixtures are in shard <c>UI0</c>.
    /// </summary>
    public const string ShardsVariable = "PM_UI_SHARDS";

    /// <summary>
    /// Marks the UI fixtures of the assembly, after NUnit has built its fixtures.
    /// </summary>
    /// <param name="test">
    /// The assembly suite.
    /// </param>
    public void ApplyToTest(Test test)
    {
        var shards = Shards(test.TypeInfo?.Assembly ?? typeof(UiFixturesAttribute).Assembly);
        Mark(test, shards);
    }

    /// <summary>
    /// Assigns the UI fixture types to shards: heaviest first, each to the lightest shard so far.
    /// </summary>
    /// <param name="assembly">
    /// The test assembly.
    /// </param>
    /// <returns>
    /// The shard of each UI fixture type.
    /// </returns>
    internal static Dictionary<Type, int> Shards(Assembly assembly)
    {
        var count = int.TryParse(Environment.GetEnvironmentVariable(ShardsVariable), out var parsed) && parsed > 0 ? parsed : 1;
        var load = new long[count];
        var result = new Dictionary<Type, int>();
        var fixtures = assembly.GetTypes()
            .Where(type => !type.IsAbstract)
            .Select(type => (Type: type, Weight: Weight(type)))
            .Where(f => f.Weight > 0)
            .OrderByDescending(f => f.Weight)
            .ThenBy(f => f.Type.FullName, StringComparer.Ordinal);
        foreach (var (type, weight) in fixtures)
        {
            var shard = Array.IndexOf(load, load.Min());
            load[shard] += weight;
            result[type] = shard;
        }

        return result;
    }

    /// <summary>
    /// Estimates the run time of a fixture by its headless test cases; zero when it has none.
    /// </summary>
    /// <param name="type">
    /// The fixture type.
    /// </param>
    /// <returns>
    /// The number of headless test cases.
    /// </returns>
    private static int Weight(Type type)
    {
        const BindingFlags all = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        return type.GetMethods(all)
            .Where(m => m.IsDefined(typeof(AvaloniaTestAttribute), true) || m.IsDefined(typeof(AvaloniaTheoryAttribute), true))
            .Sum(m => Math.Max(1, m.GetCustomAttributes<TestCaseAttribute>(true).Count()));
    }

    private static void Mark(ITest test, Dictionary<Type, int> shards)
    {
        if (test is TestSuite suite && suite.TypeInfo?.Type is { } type && shards.TryGetValue(type, out var shard))
        {
            suite.Properties.Add(PropertyNames.Category, Category);
            suite.Properties.Add(PropertyNames.Category, Category + shard);
            suite.Properties.Set(PropertyNames.ParallelScope, ParallelScope.None);
        }

        foreach (var child in test.Tests)
        {
            Mark(child, shards);
        }
    }
}
