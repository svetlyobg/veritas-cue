using FluentAssertions;
using VeritasCue.App.ViewModels;
using Xunit;

namespace VeritasCue.App.Tests;

public sealed class TimelineViewModelTests
{
    [Fact]
    public void PanByWheel_AtFitZoom_IsNoOpAndShowsHint()
    {
        var vm = new TimelineViewModel
        {
            DurationSec = 120.0,
            Zoom = 1.0,
            ViewStartSec = 0.0,
            FollowPlayhead = true,
        };

        bool panned = vm.PanByWheel(120, invertDirection: false);

        panned.Should().BeFalse("panning at Fit zoom (1x) has no scrollable range");
        vm.ViewStartSec.Should().Be(0.0);
        vm.FollowPlayhead.Should().BeTrue("a no-op pan at Fit must not suspend follow-playhead");
        vm.PanHint.Should().NotBeNullOrWhiteSpace();

        // Zooming in clears the Fit hint.
        vm.ZoomIn();
        vm.PanHint.Should().BeEmpty();
    }

    [Fact]
    public void PanByWheel_HorizontalWheelAndShiftWheel_PanExpectedAmountAndClamp()
    {
        // Duration = 120 s, Zoom = 4x -> visible window = 30 s, 1 notch (120) = 15% of 30 s = 4.5 s.
        var vm = new TimelineViewModel
        {
            DurationSec = 120.0,
            Zoom = 4.0,
            ViewStartSec = 20.0,
        };

        // WM_MOUSEHWHEEL positive delta (+120) pans right (+4.5 s).
        vm.PanByWheel(120, invertDirection: false).Should().BeTrue();
        vm.ViewStartSec.Should().BeApproximately(24.5, 1e-6);

        // WM_MOUSEHWHEEL negative delta (-60, half-notch touchpad) pans left (-2.25 s).
        vm.PanByWheel(-60, invertDirection: false).Should().BeTrue();
        vm.ViewStartSec.Should().BeApproximately(22.25, 1e-6);

        // Shift + WM_MOUSEWHEEL up (+120, invertDirection: true) pans left (-4.5 s).
        vm.PanByWheel(120, invertDirection: true).Should().BeTrue();
        vm.ViewStartSec.Should().BeApproximately(17.75, 1e-6);

        // Shift + WM_MOUSEWHEEL down (-120, invertDirection: true) pans right (+4.5 s).
        vm.PanByWheel(-120, invertDirection: true).Should().BeTrue();
        vm.ViewStartSec.Should().BeApproximately(22.25, 1e-6);

        // Clamps to [0, DurationSec - visible] = [0, 90].
        vm.PanByFraction(-10.0).Should().BeTrue();
        vm.ViewStartSec.Should().Be(0.0);

        vm.PanByFraction(10.0).Should().BeTrue();
        vm.ViewStartSec.Should().BeApproximately(90.0, 1e-6);
    }

    [Fact]
    public void ManualPan_SuspendsAutoFollowDuringPlayback_UntilSeekPlayOrToggle()
    {
        var vm = new TimelineViewModel
        {
            DurationSec = 120.0,
            Zoom = 4.0, // 30 s visible window
            ViewStartSec = 0.0,
            PositionSec = 10.0,
            FollowPlayhead = true,
        };

        // Manual pan moves view to [60, 90], far from playhead at 10 s.
        vm.PanByFraction(2.0).Should().BeTrue();
        vm.ViewStartSec.Should().BeApproximately(60.0, 1e-6);
        vm.FollowPlayhead.Should().BeFalse();

        // Subsequent playback position ticks must NOT snap the viewport back to the playhead.
        vm.PositionSec = 10.5;
        vm.PositionSec = 11.0;
        vm.PositionSec = 12.0;
        vm.ViewStartSec.Should().BeApproximately(60.0, 1e-6);

        // Resuming follow (via seek or Play) re-enables auto-follow and brings playhead into view.
        vm.ResumeFollowPlayhead();
        vm.FollowPlayhead.Should().BeTrue();
        vm.ViewStartSec.Should().BeApproximately(6.0, 1e-6); // 12.0 - 0.2 * 30.0 = 6.0

        // Now auto-paging works again when playhead advances past [6, 36].
        vm.PositionSec = 40.0;
        vm.ViewStartSec.Should().BeApproximately(34.0, 1e-6); // 40.0 - 6.0 = 34.0

        // Pan away again, then re-enable via the FollowPlayhead toggle property.
        vm.PanByFraction(1.0).Should().BeTrue();
        vm.FollowPlayhead.Should().BeFalse();
        vm.ViewStartSec.Should().BeApproximately(64.0, 1e-6);

        vm.PositionSec = 41.0;
        vm.ViewStartSec.Should().BeApproximately(64.0, 1e-6);

        vm.FollowPlayhead = true;
        vm.ViewStartSec.Should().BeApproximately(35.0, 1e-6); // 41.0 - 6.0 = 35.0
    }

    [Fact]
    public void ZoomAtAnchor_PreservesAnchorTimeAndSuspendsFollowPlayhead()
    {
        var vm = new TimelineViewModel
        {
            DurationSec = 100.0,
            Zoom = 1.0,
            ViewStartSec = 0.0,
            PositionSec = 5.0,
            FollowPlayhead = true,
        };

        // Zoom 2x anchored at 50% (t = 50 s): new window is 50 s, so ViewStartSec should be 25 s.
        vm.ZoomAtAnchor(2.0, anchorFraction: 0.5);

        vm.Zoom.Should().BeApproximately(2.0, 1e-6);
        vm.ViewStartSec.Should().BeApproximately(25.0, 1e-6);
        vm.FollowPlayhead.Should().BeFalse("manual zoom should suspend auto-follow");

        // Playback ticks at t = 6 s must not pull the viewport away from [25, 75].
        vm.PositionSec = 6.0;
        vm.ViewStartSec.Should().BeApproximately(25.0, 1e-6);
    }
}
