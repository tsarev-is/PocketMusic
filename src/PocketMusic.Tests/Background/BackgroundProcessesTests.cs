using Microsoft.Extensions.Time.Testing;
using PocketMusic.Core.Acquisition.WishlistRecheck;
using PocketMusic.Core.Background;
using PocketMusic.Core.Platform;
using PocketMusic.Tests.Acquisition;
using PocketMusic.Tests.Metadata;

namespace PocketMusic.Tests.Background;

/// <summary>
/// The processes the owner starts by hand, and their switches.
/// </summary>
public sealed class BackgroundProcessesTests
{
    [Test]
    public void AProcessStartsOnceUntilItEnds()
    {
        var runner = new Runner();
        var processes = new BackgroundProcesses(runner, new FakeNetwork(), new FakePlaying());
        var ended = new List<(BackgroundProcess, BackgroundResult)>();
        processes.Finished += (process, result) => ended.Add((process, result));

        Assert.That(processes.Start(BackgroundProcess.Editions), Is.EqualTo(BackgroundStart.Started));
        Assert.That(processes.Start(BackgroundProcess.Editions), Is.EqualTo(BackgroundStart.Running));
        Assert.That(processes.Start(BackgroundProcess.NewMusic), Is.EqualTo(BackgroundStart.Started), "another one does not wait");

        processes.End(BackgroundProcess.Editions, BackgroundResult.Done);
        Assert.That(ended, Is.EqualTo(new[] { (BackgroundProcess.Editions, BackgroundResult.Done) }));
        Assert.That(processes.Start(BackgroundProcess.Editions), Is.EqualTo(BackgroundStart.Started));
        Assert.That(runner.Started, Is.EqualTo(new[] { BackgroundProcess.Editions, BackgroundProcess.NewMusic, BackgroundProcess.Editions }));
    }

    [Test]
    public void WhatStandsInTheWayIsNamed()
    {
        var runner = new Runner();
        var (network, playing) = (new FakeNetwork(), new FakePlaying());
        var processes = new BackgroundProcesses(runner, network, playing);

        playing.Play(1);
        Assert.That(processes.Start(BackgroundProcess.NewMusic), Is.EqualTo(BackgroundStart.Music));
        Assert.That(processes.Start(BackgroundProcess.AppUpdate), Is.EqualTo(BackgroundStart.Started), "one request does not disturb the music");
        playing.Pause();
        network.IsUnmetered = false;
        Assert.That(processes.Start(BackgroundProcess.NewMusic), Is.EqualTo(BackgroundStart.NoWifi));
        Assert.That(processes.Start(BackgroundProcess.Editions), Is.EqualTo(BackgroundStart.Started), "made on the phone");

        runner.Agrees = false;
        Assert.That(processes.Start(BackgroundProcess.Analysis), Is.EqualTo(BackgroundStart.Refused));
        runner.Agrees = true;
        Assert.That(processes.Start(BackgroundProcess.Analysis), Is.EqualTo(BackgroundStart.Started), "a refusal leaves nothing running");
    }

    [Test]
    public void TheSwitchesAreOnUntilTheOwnerDecidesOtherwise()
    {
        var settings = new MemorySettings();
        var switches = new BackgroundSwitches(settings);
        var changes = 0;
        switches.Changed += () => changes++;
        Assert.That((switches.Editions, switches.Analysis), Is.EqualTo((true, true)));

        using var watch = switches.Follow(() => switches.Analysis, default);
        switches.Editions = false;
        switches.Editions = false;
        Assert.That(changes, Is.EqualTo(1));
        Assert.That(watch.Token.IsCancellationRequested, Is.False, "another switch");

        switches.Analysis = false;
        Assert.That(() => watch.Token.IsCancellationRequested, Is.True.After(2000, 10));
        var again = new BackgroundSwitches(settings);
        Assert.That((again.Editions, again.Analysis), Is.EqualTo((false, false)));
    }

    [Test]
    public void TheNightOfTheWishlistIsOpenForTheOwnerByDay()
    {
        var night = new RecheckNight(new FakeTimeProvider(new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.Zero)));
        Assert.That((night.IsOpen, night.UntilEnd), Is.EqualTo((false, TimeSpan.Zero)));

        using (OwnerRun.Begin())
        {
            Assert.That(night.IsOpen, Is.True);
            Assert.That(night.UntilEnd, Is.GreaterThan(TimeSpan.Zero));
        }

        Assert.That(night.IsOpen, Is.False);
    }

    [Test]
    public async Task TheMarkOfTheOwnerEndsWithTheRunAlsoForWhatItLeftBehind()
    {
        var ended = new TaskCompletionSource();
        Task<(bool, bool)> left;
        using (OwnerRun.Begin())
        {
            left = LeaveAsync();
            Assert.That(await Task.Run(() => OwnerRun.IsAsked), Is.True, "the whole flow of the run");
        }

        Assert.That(OwnerRun.IsAsked, Is.False);
        ended.SetResult();
        Assert.That(await left, Is.EqualTo((true, false)));

        async Task<(bool, bool)> LeaveAsync()
        {
            var before = OwnerRun.IsAsked;
            await ended.Task;
            return (before, OwnerRun.IsAsked);
        }
    }

    internal sealed class Runner : IBackgroundRunner
    {
        internal List<BackgroundProcess> Started { get; } = [];

        internal bool Agrees { get; set; } = true;

        public bool Run(BackgroundProcess process)
        {
            if (Agrees)
            {
                Started.Add(process);
            }

            return Agrees;
        }
    }
}
