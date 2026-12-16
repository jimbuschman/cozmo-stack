using Cozmo.Robot;
using Xunit;

namespace Cozmo.Protocol.Tests;

public class DockSquareUpTests
{
    const double Deg = Math.PI / 180;

    // Hardware 2026-12-16: the line-up left him here twice and the turn onto the ramp was refused.
    [Theory]
    [InlineData(-55.0, 26.0, -26.3)]
    [InlineData(-50.0, -43.0, 40.9)]
    public void Off_the_axis_he_goes_out_onto_it_then_faces_the_charger(double x, double y, double hDeg)
    {
        var moves = CozmoMotion.C2SquareUpMoves(x, y, hDeg * Deg);
        Assert.Equal(2, moves.Count);
        var (tx, ty) = Simulate(x, y, hDeg * Deg, moves, out double h);
        Assert.Equal(CozmoMotion.C2SquareOutX, tx, 1);
        Assert.Equal(0, ty, 1);
        Assert.Equal(0, h, 3);
    }

    [Fact]
    public void On_the_axis_and_facing_it_he_drives_straight_in_to_the_line_up_spot()
    {
        var moves = CozmoMotion.C2SquareUpMoves(-110, 3, 2 * Deg);
        var m = Assert.Single(moves);
        Assert.Null(m.TurnTo);
        Assert.Equal(81, m.DriveMm, 1);
    }

    [Fact]
    public void At_the_spot_but_turned_he_only_turns() =>
        Assert.Equal(new CozmoMotion.C2SquareMove(0, 0), Assert.Single(CozmoMotion.C2SquareUpMoves(-30, 2, 12 * Deg)));

    [Fact]
    public void Where_a_good_line_up_leaves_him_needs_no_move()
    {
        // The line-ups that worked (2026-12-14/15): x -28..-30, y within 7 mm, heading within 2.3 deg.
        Assert.Empty(CozmoMotion.C2SquareUpMoves(-28.3, -6.9, 0.3 * Deg));
        Assert.Empty(CozmoMotion.C2SquareUpMoves(-29.6, 3.3, 2.1 * Deg));
    }

    [Theory]
    [InlineData(-27.6, 12.0, 0.7)]   // hardware 2026-12-16, three times 12-20 mm off at the spot
    [InlineData(-25.4, -20.1, 1.5)]
    [InlineData(-27.2, 12.3, -11.0)]
    public void Close_and_a_little_to_the_side_one_look_plans_back_out_angle_in_and_face(double x, double y, double hd)
    {
        var moves = CozmoMotion.C2SquareUpMoves(x, y, hd * Deg);
        Assert.Equal(3, moves.Count);
        Assert.Null(moves[0].TurnTo); Assert.True(moves[0].DriveMm < 0);
        var (px, py) = Simulate(x, y, hd * Deg, moves, out double h);
        Assert.Empty(CozmoMotion.C2SquareUpMoves(px, py, h));
    }

    [Fact]
    public void Close_in_front_and_off_to_the_side_he_backs_out_rather_than_turning_round()
    {
        var moves = CozmoMotion.C2SquareUpMoves(-40, 60, 0);
        Assert.True(moves[0].DriveMm < 0, "reverses out");
        Assert.True(Math.Abs(moves[0].TurnTo!.Value) < 45 * Deg);
    }

    [Fact]
    public void Lined_up_after_at_most_two_looks_from_anywhere_in_front()
    {
        foreach (var x in new[] { -160.0, -90, -50, -20 })
            foreach (var y in new[] { -60.0, -20, 0, 25, 70 })
                foreach (var hd in new[] { -60.0, -15, 0, 20, 90 })
                {
                    double px = x, py = y, h = hd * Deg;
                    for (int look = 0; look < 3; look++)
                    {
                        var moves = CozmoMotion.C2SquareUpMoves(px, py, h);
                        if (moves.Count == 0) break;
                        (px, py) = Simulate(px, py, h, moves, out h);
                    }
                    Assert.Empty(CozmoMotion.C2SquareUpMoves(px, py, h));
                }
    }

    static (double, double) Simulate(double x, double y, double h, IReadOnlyList<CozmoMotion.C2SquareMove> moves, out double heading)
    {
        foreach (var m in moves)
        {
            if (m.TurnTo is { } t) h = t;
            x += m.DriveMm * Math.Cos(h); y += m.DriveMm * Math.Sin(h);
        }
        heading = Math.IEEERemainder(h, Math.Tau);
        return (x, y);
    }
}

public class DockSquareUpReachTests
{
    [Theory]
    [InlineData(-160, 0, true)]    // where go-home left him on 2026-12-16, 16 cm out
    [InlineData(-400, 150, true)]
    [InlineData(-600, 0, false)]   // further out: the planned drive first
    [InlineData(-200, 400, false)] // well off to the side
    [InlineData(40, 0, false)]     // behind the dock point
    public void Square_up_takes_over_close_in_front(double x, double y, bool reaches) =>
        Assert.Equal(reaches, Cozmo.Robot.CozmoMotion.C2SquareUpReaches(x, y));
}
