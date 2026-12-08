using AiUsage.Stats;

namespace AiUsage.Tests;

/// <summary>
/// Lifecycle coverage for <see cref="StatsIndexerService"/>: only one walk running at a time, a
/// finished walk can be started again so usage made while the app keeps running still reaches the
/// statistics, and a clean abort on dispose. Driven through the internal delegate seam so no real
/// session history is ever touched and no test has to guess at timing with a sleep.
/// </summary>
[Trait("Layer", "Logic")]
public class StatsIndexerServiceTests
{
    [Fact]
    public void StartInBackground_ignores_a_second_call_while_the_first_walk_is_still_running()
    {
        var runCount = 0;
        var started = new ManualResetEventSlim(initialState: false);
        var release = new ManualResetEventSlim(initialState: false);

        using var service = new StatsIndexerService(token =>
        {
            Interlocked.Increment(ref runCount);
            started.Set();
            release.Wait();
        });

        service.StartInBackground();
        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));

        // The walk is still running at this point - a second call must not start an overlapping one.
        service.StartInBackground();
        release.Set();

        Assert.Equal(1, runCount);
    }

    [Fact]
    public void A_walk_that_throws_neither_escapes_the_thread_nor_blocks_the_next_walk()
    {
        var runCount = 0;
        var completed = new ManualResetEventSlim(initialState: false);
        using var service = new StatsIndexerService(token =>
        {
            if (Interlocked.Increment(ref runCount) == 1)
                throw new InvalidOperationException("broken index");
        });
        service.IndexCompleted += (_, _) => completed.Set();

        service.StartInBackground();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(30)));
        completed.Reset();
        service.WaitIdle();
        service.StartInBackground();

        Assert.True(completed.Wait(TimeSpan.FromSeconds(30)));
        Assert.Equal(2, runCount);
    }

    [Fact]
    public void A_throwing_IndexCompleted_subscriber_does_not_skip_the_others()
    {
        var reached = new ManualResetEventSlim(initialState: false);
        using var service = new StatsIndexerService(token => { });
        service.IndexCompleted += (_, _) => throw new InvalidOperationException("bad handler");
        service.IndexCompleted += (_, _) => reached.Set();

        service.StartInBackground();

        Assert.True(reached.Wait(TimeSpan.FromSeconds(30)));
    }

    [Fact]
    public void StartInBackground_after_a_finished_walk_starts_a_new_one()
    {
        var runCount = 0;
        var completed = new ManualResetEventSlim(initialState: false);

        using var service = new StatsIndexerService(token => Interlocked.Increment(ref runCount));
        // Waited on through IndexCompleted rather than a signal set inside the delegate itself, then
        // until the thread has marked the walk finished: the event fires just before that.
        service.IndexCompleted += (_, _) => completed.Set();

        service.StartInBackground();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(30)));
        completed.Reset();
        service.WaitIdle();

        // The first walk already finished by now, so this call is a fresh walk, not a no op -
        // usage made while the app keeps running must still reach the statistics.
        service.StartInBackground();
        Assert.True(completed.Wait(TimeSpan.FromSeconds(30)));

        Assert.Equal(2, runCount);
    }

    [Fact]
    public void IndexCompleted_fires_once_after_each_walk_finishes()
    {
        var completedCount = 0;
        var finished = new ManualResetEventSlim(initialState: false);

        using var service = new StatsIndexerService(token => { });
        service.IndexCompleted += (_, _) =>
        {
            Interlocked.Increment(ref completedCount);
            finished.Set();
        };

        service.StartInBackground();
        Assert.True(finished.Wait(TimeSpan.FromSeconds(30)));
        finished.Reset();
        service.WaitIdle();

        service.StartInBackground();
        Assert.True(finished.Wait(TimeSpan.FromSeconds(30)));

        Assert.Equal(2, completedCount);
    }

    private static StatsIndexResult Walk(int claudeRead, int codexRead) =>
        new(new StatsIndexCounters(10, claudeRead, 0, 0, 0), new StatsIndexCounters(10, codexRead, 0, 0, 0));

    private static StatsDataSnapshot EmptySnapshot() => new([], []);

    [Fact]
    public void A_start_while_the_snapshot_loads_is_ignored()
    {
        var walks = 0;
        using var loading = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var service = StatsIndexerService.ForTest(_ =>
        {
            Interlocked.Increment(ref walks);
            return Walk(1, 0);
        }, loadSnapshot: () =>
        {
            loading.Set();
            release.Wait(TimeSpan.FromSeconds(5));
            return EmptySnapshot();
        });

        service.StartInBackground();
        Assert.True(loading.Wait(TimeSpan.FromSeconds(30)));
        service.StartInBackground(); // the first thread is still busy with its snapshot
        release.Set();
        service.WaitIdle();

        Assert.Equal(1, walks);
    }

    /// <summary>Starts a walk and returns once its IndexCompleted handlers have run.</summary>
    private static void RunWalkAndWaitForRaise(StatsIndexerService service)
    {
        using var raised = new ManualResetEventSlim();
        void OnRaised(object? sender, EventArgs e) => raised.Set();
        service.IndexCompleted += OnRaised;
        service.StartInBackground();
        Assert.True(raised.Wait(TimeSpan.FromSeconds(30)));
        service.IndexCompleted -= OnRaised;
        service.WaitIdle();
    }

    [Fact]
    public void A_raising_walk_sets_Latest_and_a_walk_that_read_nothing_keeps_the_old_one()
    {
        var results = new Queue<StatsIndexResult>([Walk(1, 0), Walk(0, 0), Walk(1, 0)]);
        var loads = 0;
        using var service = StatsIndexerService.ForTest(_ => results.Dequeue(), loadSnapshot: () =>
        {
            Interlocked.Increment(ref loads);
            return EmptySnapshot();
        });
        Assert.Null(service.Latest);

        RunWalkAndWaitForRaise(service);
        var first = service.Latest;
        Assert.NotNull(first);

        service.StartInBackground();
        service.WaitIdle();
        Thread.Sleep(150); // a quiet walk has nothing to load; give a wrongly started load time to show
        Assert.Same(first, service.Latest);
        Assert.Equal(1, loads);

        RunWalkAndWaitForRaise(service);
        Assert.NotSame(first, service.Latest);
        Assert.Equal(2, loads);
    }

    [Fact]
    public void The_snapshot_is_ready_before_IndexCompleted_is_raised()
    {
        using var service = StatsIndexerService.ForTest(_ => Walk(1, 0), loadSnapshot: EmptySnapshot);
        StatsDataSnapshot? seenByHandler = null;
        using var raised = new ManualResetEventSlim();
        service.IndexCompleted += (_, _) =>
        {
            seenByHandler = service.Latest;
            raised.Set();
        };

        service.StartInBackground();

        Assert.True(raised.Wait(TimeSpan.FromSeconds(30)));
        Assert.NotNull(seenByHandler);
    }

    [Fact]
    public void RefreshSnapshotInBackground_clears_Latest_at_once_and_sets_the_new_snapshot_after()
    {
        using var release = new ManualResetEventSlim();
        var loads = 0;
        var fresh = EmptySnapshot();
        using var service = StatsIndexerService.ForTest(_ => Walk(1, 0), loadSnapshot: () =>
        {
            if (Interlocked.Increment(ref loads) == 1)
                return EmptySnapshot();
            release.Wait(TimeSpan.FromSeconds(5));
            return fresh;
        });
        RunWalkAndWaitForRaise(service);
        Assert.NotNull(service.Latest);

        service.RefreshSnapshotInBackground();

        Assert.Null(service.Latest);
        release.Set();
        Assert.True(SpinWait.SpinUntil(() => service.Latest is not null, TimeSpan.FromSeconds(5)));
        Assert.Same(fresh, service.Latest);
    }

    [Fact]
    public void RefreshSnapshotInBackground_raises_IndexCompleted_once_with_the_new_snapshot_in_place()
    {
        var loads = 0;
        var fresh = EmptySnapshot();
        using var service = StatsIndexerService.ForTest(_ => Walk(1, 0), loadSnapshot: () =>
            Interlocked.Increment(ref loads) == 1 ? EmptySnapshot() : fresh);
        RunWalkAndWaitForRaise(service);

        var raised = 0;
        StatsDataSnapshot? seenByHandler = null;
        using var signal = new ManualResetEventSlim();
        service.IndexCompleted += (_, _) =>
        {
            seenByHandler = service.Latest;
            Interlocked.Increment(ref raised);
            signal.Set();
        };

        service.RefreshSnapshotInBackground();

        Assert.True(signal.Wait(TimeSpan.FromSeconds(30)));
        Thread.Sleep(150); // a second, wrongly raised event would land by now
        Assert.Equal(1, raised);
        Assert.Same(fresh, seenByHandler);
    }

    [Fact]
    public void RefreshSnapshotInBackground_raises_IndexCompleted_also_when_the_load_failed()
    {
        var loads = 0;
        using var service = StatsIndexerService.ForTest(_ => Walk(1, 0), loadSnapshot: () =>
            Interlocked.Increment(ref loads) == 1 ? EmptySnapshot() : throw new InvalidOperationException("broken index"));
        RunWalkAndWaitForRaise(service);

        var raised = 0;
        using var signal = new ManualResetEventSlim();
        service.IndexCompleted += (_, _) =>
        {
            Interlocked.Increment(ref raised);
            signal.Set();
        };

        service.RefreshSnapshotInBackground();

        Assert.True(signal.Wait(TimeSpan.FromSeconds(30)));
        Thread.Sleep(150);
        Assert.Equal(1, raised);
        Assert.Null(service.Latest); // the window reads the store itself
    }

    [Fact]
    public void A_failing_snapshot_load_keeps_the_old_snapshot_and_logs_once()
    {
        using var directory = TestPaths.CreateDisposableDirectory("stats-indexer-snapshot-log");
        var log = new AiUsage.Services.LogService(directory);
        var loads = 0;
        using var service = StatsIndexerService.ForTest(_ => Walk(1, 0), loadSnapshot: () =>
        {
            if (Interlocked.Increment(ref loads) == 1)
                return EmptySnapshot();
            throw new InvalidOperationException("broken index");
        }, logService: log);
        RunWalkAndWaitForRaise(service);
        var first = service.Latest;
        Assert.NotNull(first);

        RunWalkAndWaitForRaise(service);

        Assert.Same(first, service.Latest);
        var logged = File.ReadAllLines(log.CurrentFile).Count(line => line.Contains("Statistics snapshot failed"));
        Assert.Equal(1, logged);
    }

    [Fact]
    public void ShouldRaise_needs_a_file_read_the_first_completed_walk_or_a_new_day()
    {
        Assert.True(StatsIndexerService.ShouldRaise(Walk(0, 0), firstWalkDone: false, dateChanged: false));
        Assert.False(StatsIndexerService.ShouldRaise(Walk(0, 0), firstWalkDone: true, dateChanged: false));
        Assert.True(StatsIndexerService.ShouldRaise(Walk(1, 0), firstWalkDone: true, dateChanged: false));
        Assert.True(StatsIndexerService.ShouldRaise(Walk(0, 3), firstWalkDone: true, dateChanged: false));
        // Midnight passed: the day grid and an open statistics window must move their "today".
        Assert.True(StatsIndexerService.ShouldRaise(Walk(0, 0), firstWalkDone: true, dateChanged: true));
        // No result (a cancelled or failed walk) may have read files: subscribers are told.
        Assert.True(StatsIndexerService.ShouldRaise(null, firstWalkDone: true, dateChanged: false));
    }

    [Fact]
    public async Task A_walk_that_read_nothing_is_not_announced_after_the_first_one()
    {
        var results = new Queue<StatsIndexResult>([Walk(0, 0), Walk(0, 0), Walk(0, 0), Walk(2, 0)]);
        var raised = 0;
        var day = new DateOnly(2026, 10, 7);
        using var service = StatsIndexerService.ForTest(_ => results.Dequeue(), () => day);
        service.IndexCompleted += (_, _) => Interlocked.Increment(ref raised);

        // The handler runs just after the walk is marked finished, so a walk that must raise is waited for.
        async Task WalkRaising(int total)
        {
            service.RunWalk();
            await TestWait.UntilAsync(() => Volatile.Read(ref raised) == total);
        }

        await WalkRaising(1); // the first completed walk always signals
        service.RunWalk();
        // Negative proof: nothing may happen, so a fixed window is all there is to wait on.
        await Task.Delay(150);
        Assert.Equal(1, Volatile.Read(ref raised)); // nothing read, nothing to reload
        day = day.AddDays(1);
        await WalkRaising(2); // nothing read, but midnight passed
        await WalkRaising(3); // a file was read
    }

    [Fact]
    public void Dispose_cancels_a_walk_that_is_still_running()
    {
        var started = new ManualResetEventSlim(initialState: false);
        var observedCancellation = new ManualResetEventSlim(initialState: false);

        var service = new StatsIndexerService(token =>
        {
            started.Set();
            while (!token.IsCancellationRequested)
                Thread.Sleep(5);
            observedCancellation.Set();
            token.ThrowIfCancellationRequested();
        });

        service.StartInBackground();
        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));

        service.Dispose();

        Assert.True(observedCancellation.Wait(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public void Dispose_releases_the_cancellation_source_of_a_walk_that_has_stopped()
    {
        var started = new ManualResetEventSlim(initialState: false);
        CancellationToken seen = default;
        var service = new StatsIndexerService(token =>
        {
            seen = token;
            started.Set();
            while (!token.IsCancellationRequested)
                Thread.Sleep(5);
        });

        service.StartInBackground();
        Assert.True(started.Wait(TimeSpan.FromSeconds(30)));

        service.Dispose();

        // A token whose source is disposed refuses to hand out its wait handle.
        Assert.Throws<ObjectDisposedException>(() => seen.WaitHandle);
    }

    [Fact]
    [Trait("Speed", "Slow")]
    public async Task Dispose_returns_within_the_bound_when_the_walk_ignores_cancellation()
    {
        var started = new ManualResetEventSlim(initialState: false);
        var stuck = new ManualResetEventSlim(initialState: false);
        var service = new StatsIndexerService(token =>
        {
            started.Set();
            stuck.Wait(); // an enumeration blocked in the file system, deaf to the token
        });

        try
        {
            service.StartInBackground();
            Assert.True(started.Wait(TimeSpan.FromSeconds(30)));

            var dispose = Task.Run(service.Dispose);

            await dispose.WaitAsync(TimeSpan.FromSeconds(6));
        }
        finally
        {
            stuck.Set();
        }
    }

    [Fact]
    public void The_directory_walk_stops_when_the_token_is_cancelled()
    {
        using var root = TestPaths.CreateDisposableDirectory("walk-cancel");
        File.WriteAllText(Path.Combine(root, "a.jsonl"), "x");
        using var cancelled = new CancellationTokenSource();
        cancelled.Cancel();

        Assert.Throws<OperationCanceledException>(
            () => StatsIndexer.EnumerateNewestFirst(root, "*.jsonl", out _, cancelled.Token));
    }

    [Fact]
    public void A_finished_walk_writes_the_weekly_copy_while_it_is_enabled()
    {
        var copies = 0;
        using var service = StatsIndexerService.ForTest(
            _ => Walk(1, 0), loadSnapshot: EmptySnapshot, weeklyCopy: _ => Interlocked.Increment(ref copies));

        service.StartInBackground();
        service.WaitIdle();

        Assert.Equal(1, copies);
    }

    [Fact]
    public void No_weekly_copy_is_written_while_it_is_switched_off()
    {
        var copies = 0;
        using var service = StatsIndexerService.ForTest(
            _ => Walk(1, 0), loadSnapshot: EmptySnapshot, weeklyCopy: _ => Interlocked.Increment(ref copies));
        service.WeeklyCopyEnabled = false;

        service.StartInBackground();
        service.WaitIdle();

        Assert.Equal(0, copies);
    }

    [Fact]
    public void No_weekly_copy_is_written_after_a_cancelled_walk()
    {
        var copies = 0;
        StatsIndexerService? holder = null;
        using var service = StatsIndexerService.ForTest(_ =>
        {
            holder!.Cancel();
            return Walk(1, 0);
        }, loadSnapshot: EmptySnapshot, weeklyCopy: _ => Interlocked.Increment(ref copies));
        holder = service;

        service.StartInBackground();
        service.WaitIdle();

        Assert.Equal(0, copies);
    }

    [Fact]
    public void A_failing_weekly_copy_neither_ends_the_thread_nor_blocks_the_next_walk()
    {
        var walks = 0;
        using var service = StatsIndexerService.ForTest(_ =>
        {
            Interlocked.Increment(ref walks);
            return Walk(1, 0);
        }, loadSnapshot: EmptySnapshot, weeklyCopy: _ => throw new InvalidOperationException("disk"));

        service.StartInBackground();
        service.WaitIdle();
        service.StartInBackground();
        service.WaitIdle();

        Assert.Equal(2, walks);
    }

    [Fact]
    public void Progress_is_throttled_and_cleared_when_the_walk_ends()
    {
        var events = new List<(int Done, int Total)?>();
        (int Done, int Total)? during = null;
        StatsIndexerService? holder = null;
        using var service = StatsIndexerService.ForTest((token, progress) =>
        {
            for (var done = 1; done <= 100; done++)
                progress(done, 100);
            during = holder!.Progress;
            return Walk(1, 0);
        }, loadSnapshot: EmptySnapshot);
        holder = service;
        service.ProgressChanged += (_, _) => events.Add(holder.Progress);

        service.StartInBackground();
        service.WaitIdle();

        // At most every 25th file while the walk ran (a slow machine may add a step when 250 ms pass),
        // always the last file, then one more event when the value was cleared.
        Assert.Equal((100, 100), during);
        Assert.Null(service.Progress);
        Assert.Null(events[^1]);
        var steps = events.Take(events.Count - 1).Select(e => e!.Value.Done).ToArray();
        Assert.All(events.Take(events.Count - 1), e => Assert.Equal(100, e!.Value.Total));
        Assert.Equal(100, steps[^1]);
        Assert.True(steps.Zip(steps.Skip(1)).All(p => p.Second > p.First), "steps rise: " + string.Join(",", steps));
        Assert.True(steps.Prepend(0).Zip(steps).All(p => p.Second - p.First <= 25), "no gap above 25: " + string.Join(",", steps));
        if (steps.Length == 4)
            Assert.Equal([25, 50, 75, 100], steps);
    }

    [Fact]
    public void A_walk_without_progress_raises_no_progress_event_and_a_failing_handler_does_not_stop_it()
    {
        var raised = 0;
        using var service = StatsIndexerService.ForTest(_ => Walk(1, 0), loadSnapshot: EmptySnapshot);
        service.ProgressChanged += (_, _) => raised++;
        service.StartInBackground();
        service.WaitIdle();
        Assert.Equal(0, raised);
        Assert.Null(service.Progress);

        using var failing = StatsIndexerService.ForTest((_, progress) =>
        {
            progress(30, 30);
            return Walk(1, 0);
        }, loadSnapshot: EmptySnapshot);
        failing.ProgressChanged += (_, _) => throw new InvalidOperationException("handler");
        failing.StartInBackground();
        failing.WaitIdle();
        Assert.Null(failing.Progress);
    }
}
