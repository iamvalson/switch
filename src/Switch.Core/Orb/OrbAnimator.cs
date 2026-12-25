namespace Switch.Core.Orb;

/// <summary>Moves the glass towards where it should be with springs, so changes of mind stay smooth.</summary>
public sealed class OrbAnimator
{
    public const int MaxSlices = 6;
    private const double RippleSeconds = 1.5;
    public const double PullReach = 2.6;
    private const float MaxStep = 1 / 30f;

    private readonly float[] _lift = new float[MaxSlices];
    private float _openSpeed;
    private float _radiusSpeed;
    private double _ripple = 1;
    private float _pullGoalX;
    private float _pullGoalY;

    /// <summary>When true, everything jumps to its final state. Follows the Windows animation setting.</summary>
    public bool ReducedMotion { get; set; }

    public int Slices { get; private set; } = 5;
    public float Open { get; private set; }
    public float Radius { get; private set; } = RingGeometry.OrbResting;
    public float Liquid { get; private set; } = 1;
    public float PullX { get; private set; }
    public float PullY { get; private set; }
    public float Ripple => (float)_ripple;
    public double Time { get; private set; }
    public ReadOnlySpan<float> Lift => _lift;

    /// <summary>True once nothing but the liquid is moving, so frames can be drawn less often.</summary>
    public bool Settled { get; private set; } = true;

    /// <summary>The entrance: the orb grows from nothing while rings ripple outwards.</summary>
    public void Appear()
    {
        if (ReducedMotion) return;
        Radius = 0.02f;
        _radiusSpeed = 0;
        _ripple = 0;
        Settled = false;
    }

    /// <summary>A small squash for "no", used when a file can't be converted.</summary>
    public void Refuse()
    {
        if (ReducedMotion) return;
        _radiusSpeed = -4;
        Settled = false;
    }

    public void Step(double seconds, OrbStage stage, int slices, int hovered)
    {
        var dt = (float)Math.Clamp(seconds, 0, MaxStep);
        var choosing = stage == OrbStage.Choosing;
        if (choosing && slices is > 0 and <= MaxSlices) Slices = slices;
        var open = choosing ? 1f : 0f;
        var radius = stage == OrbStage.Resting ? RingGeometry.OrbResting : RingGeometry.OrbActive;
        var liquid = stage == OrbStage.Resting ? 1f : 0f;

        if (ReducedMotion)
        {
            Open = open;
            Radius = radius;
            Liquid = liquid;
            PullX = PullY = 0;
            _ripple = 1;
            for (var i = 0; i < MaxSlices; i++) _lift[i] = i == hovered ? 1 : 0;
            Settled = true;
            return;
        }

        Time += dt;
        _ripple = Math.Min(1, _ripple + dt / RippleSeconds);

        _openSpeed += ((open - Open) * 190 - _openSpeed * (choosing ? 17 : 26)) * dt;
        Open = Math.Clamp(Open + _openSpeed * dt, 0, 1.2f);
        _radiusSpeed += ((radius - Radius) * 200 - _radiusSpeed * 17) * dt;
        Radius = Math.Clamp(Radius + _radiusSpeed * dt, 0.02f, 1);

        var ease = 1 - MathF.Exp(-dt * 12);
        Liquid += (liquid - Liquid) * ease;
        PullX += (_pullGoalX - PullX) * ease;
        PullY += (_pullGoalY - PullY) * ease;
        var lifting = false;
        for (var i = 0; i < MaxSlices; i++)
        {
            var goal = i == hovered ? 1f : 0f;
            _lift[i] += (goal - _lift[i]) * ease;
            lifting |= Math.Abs(goal - _lift[i]) > 0.01f;
        }

        Settled = !lifting && _ripple >= 1 &&
                  Near(Open, open) && Near(_openSpeed, 0) &&
                  Near(Radius, radius) && Near(_radiusSpeed, 0) && Near(Liquid, liquid) &&
                  Near(PullX, _pullGoalX) && Near(PullY, _pullGoalY);
        if (!Settled) return;
        Open = open;
        Radius = radius;
        Liquid = liquid;
        _openSpeed = _radiusSpeed = 0;
    }

    /// <summary>
    /// Stretches the orb towards a pointer at this position, in ring units. Strongest at the orb's edge
    /// and gone by <see cref="PullReach"/>; call <see cref="Relax"/> when nothing is being dragged.
    /// </summary>
    public void PullTowards(double x, double y)
    {
        var distance = Math.Sqrt(x * x + y * y);
        if (distance is < 0.01 or > PullReach)
        {
            Relax();
            return;
        }

        var strength = Math.Min(1, 1 - (distance - 1) / (PullReach - 1)) * 0.45 / distance;
        _pullGoalX = (float)(x * strength);
        _pullGoalY = (float)(y * strength);
    }

    public void Relax() => _pullGoalX = _pullGoalY = 0;

    private static bool Near(float a, float b) => Math.Abs(a - b) < 0.01f;
}
