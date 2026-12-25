using Switch.Core.Conversion;
using Switch.Core.Orb;

namespace Switch.Core.Tests;

public class OrbTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(5)]
    [InlineData(6)]
    public void Every_slice_is_hit_at_its_own_label(int slices)
    {
        for (var i = 0; i < slices; i++)
        {
            var (x, y) = RingGeometry.SliceCentre(i, slices);
            Assert.Equal(i, RingGeometry.HitTest(x, y, slices));
        }
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(0, 1.0)]
    [InlineData(3, 0)]
    [InlineData(double.NaN, 1)]
    public void The_orb_and_outside_are_not_slices(double x, double y) => Assert.Equal(-1, RingGeometry.HitTest(x, y, 5));

    [Fact]
    public void Slices_go_clockwise_from_the_top()
    {
        Assert.Equal(0, RingGeometry.HitTest(0, 1.7, 4));
        Assert.Equal(1, RingGeometry.HitTest(1.7, 0, 4));
        Assert.Equal(2, RingGeometry.HitTest(0, -1.7, 4));
        Assert.Equal(3, RingGeometry.HitTest(-1.7, 0, 4));
    }

    [Fact]
    public void Drag_choose_drop()
    {
        var session = new OrbSession();
        Assert.True(session.DragEnter(["a.png", "notes.txt"]));
        Assert.False(session.DragOver(0, 0));
        Assert.True(session.DragOver(0, 1.7));

        var request = session.Drop();

        Assert.Equal(OutputFormat.Jpg, request!.Format);
        Assert.Equal(["a.png", "notes.txt"], request.Files);
        Assert.Equal(OrbStage.Converting, session.Stage);
        session.Finished();
        Assert.Equal(OrbStage.Resting, session.Stage);
    }

    [Fact]
    public void Dropping_on_the_orb_itself_cancels()
    {
        var session = new OrbSession();
        session.DragEnter(["a.png"]);
        session.DragOver(0, 0);
        Assert.Null(session.Drop());
        Assert.Equal(OrbStage.Resting, session.Stage);
    }

    [Fact]
    public void Leaving_forgets_the_files()
    {
        var session = new OrbSession();
        session.DragEnter(["a.png"]);
        session.DragOver(0, 1.7);
        session.DragLeave();
        Assert.Null(session.HoveredFormat);
        Assert.False(session.DragOver(0, 1.7));
        Assert.Null(session.Drop());
    }

    [Fact]
    public void New_drags_wait_while_converting()
    {
        var session = new OrbSession();
        session.DragEnter(["a.png"]);
        session.DragOver(0, 1.7);
        session.Drop();
        Assert.False(session.DragEnter(["b.png"]));
        session.DragLeave();
        Assert.Null(session.Drop());
        Assert.Equal(OrbStage.Converting, session.Stage);
    }

    [Fact]
    public void Unsupported_files_do_not_open_the_ring()
    {
        var session = new OrbSession();
        Assert.False(session.DragEnter(["a.exe"]));
        Assert.False(session.DragEnter([]));
        Assert.Equal(OrbStage.Resting, session.Stage);
    }

    [Theory]
    [InlineData(1 / 240.0)]
    [InlineData(1 / 60.0)]
    [InlineData(1 / 12.0)]
    [InlineData(10)]
    public void Animation_settles_at_any_frame_rate(double step)
    {
        var animator = new OrbAnimator();
        animator.Appear();
        animator.PullTowards(1.2, 0);
        for (var i = 0; i < 40; i++) animator.Step(step, OrbStage.Choosing, 5, 2);
        Assert.InRange(animator.Open, 0, 1.2f);
        for (var i = 0; i < 1200 && !(animator.Settled && i > 100); i++) animator.Step(step, OrbStage.Choosing, 5, 2);
        Assert.True(animator.Settled);
        Assert.Equal(1, animator.Open);
        Assert.Equal(RingGeometry.OrbActive, animator.Radius);

        animator.Relax();
        for (var i = 0; i < 1200; i++) animator.Step(step, OrbStage.Resting, 0, -1);
        Assert.True(animator.Settled);
        Assert.Equal((0f, RingGeometry.OrbResting), (animator.Open, animator.Radius));
        Assert.Equal(5, animator.Slices);
    }

    [Fact]
    public void Reduced_motion_jumps_straight_there()
    {
        var animator = new OrbAnimator { ReducedMotion = true };
        animator.Appear();
        animator.Step(0.001, OrbStage.Choosing, 6, 1);
        Assert.Equal((1f, 1f, 1f), (animator.Open, animator.Ripple, animator.Lift[1]));
        Assert.True(animator.Settled);
    }

    [Fact]
    public void The_orb_stays_on_its_monitor()
    {
        var left = new PixelRect(-1920, 0, 0, 1040);
        Assert.Equal((-1795, 125), Placement.Clamp(-5000, -5000, left, 125));
        Assert.Equal((-125, 915), Placement.Clamp(5000, 5000, left, 125));
        Assert.Equal((-900, 500), Placement.Clamp(-900, 500, left, 125));
        Assert.Equal((50, 50), Placement.Clamp(7, 7, new PixelRect(0, 0, 100, 100), 125));
        var (x, y) = Placement.Default(left, 125);
        Assert.Equal((x, y), Placement.Clamp(x, y, left, 125));
    }
}
