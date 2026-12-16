namespace Cozmo.Room;

/// <summary>A planar pose: millimetres and radians. <c>a.Compose(b)</c> is b expressed in a's parent frame.</summary>
public readonly record struct Pose2(double X, double Y, double Theta)
{
    public static Pose2 Identity => new(0, 0, 0);

    public Pose2 Compose(Pose2 b)
    {
        double c = Math.Cos(Theta), s = Math.Sin(Theta);
        return new(X + c * b.X - s * b.Y, Y + s * b.X + c * b.Y, Wrap(Theta + b.Theta));
    }

    public Pose2 Inverse()
    {
        double c = Math.Cos(Theta), s = Math.Sin(Theta);
        return new(-(c * X + s * Y), -(-s * X + c * Y), Wrap(-Theta));
    }

    public double DistanceTo(Pose2 other) => Math.Sqrt((X - other.X) * (X - other.X) + (Y - other.Y) * (Y - other.Y));

    /// <summary>Unsigned heading difference in radians, 0..pi.</summary>
    public double HeadingTo(Pose2 other) => Math.Abs(Wrap(other.Theta - Theta));

    public static double Wrap(double a) => Math.IEEERemainder(a, Math.Tau);
}
