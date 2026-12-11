using AiUsage.Models;
using AiUsage.Services;

namespace AiUsage.Tests;

[Trait("Layer", "Logic")]
public class WidgetVisibilityServiceTests
{
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(2);

    private sealed class Rig : IDisposable
    {
        public Rig()
        {
            Clock = new ManualClock();
            Service = new WidgetVisibilityService(Clock);
            Service.Changed += visible => Published.Add(visible);
            Service.Pending += raw => Raw.Add(raw);
        }

        public ManualClock Clock { get; }
        public WidgetVisibilityService Service { get; }
        public List<bool> Published { get; } = [];
        public List<bool> Raw { get; } = [];

        public void Dispose() => Service.Dispose();
    }

    [Fact]
    public void It_starts_visible()
    {
        using var rig = new Rig();

        Assert.True(rig.Service.IsVisible);
        Assert.True(rig.Service.RawVisible);
    }

    [Fact]
    public void The_default_hold_is_two_seconds() =>
        Assert.Equal(TimeSpan.FromSeconds(2), WidgetVisibilityService.DefaultHold);

    [Theory]
    [InlineData(true, true, false, true, false, false)]
    [InlineData(true, false, true, true, false, false)]
    [InlineData(true, false, false, false, false, false)]
    [InlineData(true, false, false, true, true, false)]
    [InlineData(false, false, false, true, false, false)]
    [InlineData(true, false, false, true, false, true)]
    public void The_widget_is_seen_only_when_nothing_hides_it(
        bool windowShown, bool collapsed, bool sessionLocked, bool displayOn, bool covered, bool expected) =>
        Assert.Equal(expected, WidgetVisibilityService.Evaluate(windowShown, collapsed, sessionLocked, displayOn, covered));

    [Fact]
    public void A_change_is_published_only_after_the_hold()
    {
        using var rig = new Rig();

        rig.Service.WindowShown = false;
        rig.Clock.Advance(Hold - TimeSpan.FromMilliseconds(1));
        Assert.True(rig.Service.IsVisible);
        Assert.Empty(rig.Published);

        rig.Clock.Advance(TimeSpan.FromMilliseconds(1));
        Assert.False(rig.Service.IsVisible);
        Assert.Equal([false], rig.Published);
    }

    [Fact]
    public void The_raw_answer_follows_at_once_and_is_reported_as_pending()
    {
        using var rig = new Rig();

        rig.Service.SessionLocked = true;

        Assert.False(rig.Service.RawVisible);
        Assert.Equal([false], rig.Raw);
    }

    [Fact]
    public void A_flip_back_within_the_hold_publishes_nothing()
    {
        using var rig = new Rig();

        rig.Service.Covered = true;
        rig.Clock.Advance(TimeSpan.FromMilliseconds(1500));
        rig.Service.Covered = false;
        rig.Clock.Advance(TimeSpan.FromSeconds(10));

        Assert.True(rig.Service.IsVisible);
        Assert.Empty(rig.Published);
        Assert.Equal([false, true], rig.Raw);
    }

    [Fact]
    public void Flapping_keeps_restarting_nothing_and_ends_on_the_last_state()
    {
        using var rig = new Rig();

        for (var i = 0; i < 5; i++)
        {
            rig.Service.Covered = true;
            rig.Clock.Advance(TimeSpan.FromMilliseconds(900));
            rig.Service.Covered = false;
            rig.Clock.Advance(TimeSpan.FromMilliseconds(900));
        }

        Assert.Empty(rig.Published);

        rig.Service.Covered = true;
        rig.Clock.Advance(Hold);
        Assert.Equal([false], rig.Published);
    }

    [Fact]
    public void Becoming_visible_again_is_held_back_too()
    {
        using var rig = new Rig();
        rig.Service.DisplayOn = false;
        rig.Clock.Advance(Hold);

        rig.Service.DisplayOn = true;
        Assert.False(rig.Service.IsVisible);
        rig.Clock.Advance(Hold);

        Assert.True(rig.Service.IsVisible);
        Assert.Equal([false, true], rig.Published);
    }

    [Fact]
    public void A_second_reason_while_hidden_changes_nothing_until_all_are_gone()
    {
        using var rig = new Rig();
        rig.Service.WindowShown = false;
        rig.Clock.Advance(Hold);

        rig.Service.SessionLocked = true;
        rig.Service.WindowShown = true;
        rig.Clock.Advance(Hold);

        Assert.False(rig.Service.IsVisible);
        Assert.Equal([false], rig.Published);

        rig.Service.SessionLocked = false;
        rig.Clock.Advance(Hold);
        Assert.True(rig.Service.IsVisible);
    }

    [Fact]
    public void Setting_the_same_value_again_does_nothing()
    {
        using var rig = new Rig();

        rig.Service.WindowShown = true;
        rig.Service.Collapsed = false;

        Assert.Empty(rig.Raw);
    }

    [Fact]
    public void Each_input_alone_hides_the_widget()
    {
        foreach (var hide in new Action<WidgetVisibilityService>[]
                 {
                     s => s.WindowShown = false, s => s.Collapsed = true, s => s.SessionLocked = true,
                     s => s.DisplayOn = false, s => s.Covered = true,
                 })
        {
            using var rig = new Rig();
            hide(rig.Service);
            rig.Clock.Advance(Hold);
            Assert.False(rig.Service.IsVisible);
        }
    }

    [Fact]
    public void A_disposed_service_stops_reporting()
    {
        var rig = new Rig();
        rig.Service.Dispose();

        rig.Service.Covered = true;
        rig.Clock.Advance(Hold);

        Assert.Empty(rig.Published);
        Assert.Empty(rig.Raw);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(255, true)]
    public void The_display_state_byte_zero_means_off(byte state, bool expected) =>
        Assert.Equal(expected, DisplayStateWatcher.IsOn(state));

    [Fact]
    public void An_unrelated_window_message_is_not_a_display_change() =>
        Assert.False(DisplayStateWatcher.TryHandle(0x0001, IntPtr.Zero, IntPtr.Zero, out _));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(5, 5)]
    [InlineData(10, 10)]
    [InlineData(15, 15)]
    [InlineData(30, 30)]
    [InlineData(7, 10)]
    [InlineData(-1, 10)]
    [InlineData(600, 10)]
    public void An_unknown_stored_value_falls_back_to_the_default(int stored, int expected)
    {
        Assert.Equal(expected, HiddenRefresh.Normalize(stored));
        Assert.Equal(TimeSpan.FromMinutes(expected), HiddenRefresh.FloorOf(stored));
    }

    [Fact]
    public void Zero_is_a_choice_of_its_own_and_means_no_floor()
    {
        Assert.Contains(HiddenRefresh.SameAsVisible, HiddenRefresh.AllowedMinutes);
        Assert.Equal(TimeSpan.Zero, HiddenRefresh.FloorOf(0));
        Assert.Equal(10, HiddenRefresh.DefaultMinutes);
    }

    /// <summary>A clock whose timers fire only when the test advances it.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private readonly List<ManualTimer> _timers = [];
        private DateTimeOffset _now = DateTimeOffset.Parse("2026-10-09T12:00:00Z");

        public override DateTimeOffset GetUtcNow() => _now;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = new ManualTimer(this, callback, state, dueTime);
            _timers.Add(timer);
            return timer;
        }

        public void Advance(TimeSpan by)
        {
            _now += by;
            foreach (var timer in _timers.Where(t => t.IsDue(_now)).ToList())
                timer.Fire();
        }

        private sealed class ManualTimer(ManualClock owner, TimerCallback callback, object? state, TimeSpan dueTime) : ITimer
        {
            private DateTimeOffset? _dueAt = dueTime == Timeout.InfiniteTimeSpan ? null : owner._now + dueTime;

            public bool IsDue(DateTimeOffset now) => _dueAt is { } due && now >= due;

            public void Fire()
            {
                _dueAt = null;
                callback(state);
            }

            public bool Change(TimeSpan newDueTime, TimeSpan period)
            {
                _dueAt = newDueTime == Timeout.InfiniteTimeSpan ? null : owner._now + newDueTime;
                return true;
            }

            public void Dispose() => owner._timers.Remove(this);

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
