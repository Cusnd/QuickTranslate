using System;

namespace QuickTranslate.Core;

internal sealed class SpringValue(double stiffness, double damping)
{
    public double Value { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; set; }
    public double Stiffness { get; set; } = stiffness;
    public double Damping { get; set; } = damping;

    public void Snap(double value)
    {
        Value = Target = value;
        Velocity = 0;
    }

    public bool IsSettled(double positionEpsilon = .02, double velocityEpsilon = .25)
    {
        if (Math.Abs(Value - Target) > positionEpsilon || Math.Abs(Velocity) > velocityEpsilon) return false;
        Snap(Target);
        return true;
    }

    public void Step(double dtSeconds, bool monotonic = false)
    {
        double dt = Math.Clamp(dtSeconds, 0, .05);
        if (dt == 0 || (Value == Target && Velocity == 0)) return;
        // Exact unit-mass solution about the current target. A retarget keeps the live velocity.
        double x = Value - Target, v = Velocity, a = Damping * .5;
        if (monotonic && x * v > 0) v = 0;
        double d = a * a - Stiffness;
        double decay = Math.Exp(-a * dt);
        double c, s;
        if (Math.Abs(d) < 1e-8) { c = 1; s = dt; }
        else if (d < 0)
        {
            double w = Math.Sqrt(-d);
            c = Math.Cos(w * dt);
            s = Math.Sin(w * dt) / w;
        }
        else
        {
            double w = Math.Sqrt(d);
            c = Math.Cosh(w * dt);
            s = Math.Sinh(w * dt) / w;
        }
        double offset = decay * (x * c + (v + a * x) * s);
        if (monotonic && x * offset <= 0) { Snap(Target); return; }
        Value = Target + offset;
        Velocity = decay * (v * c - (a * v + Stiffness * x) * s);
        IsSettled();
    }
}

internal static class SpringMotion
{
    public static double EaseOutCubic(double t)
    {
        double remaining = 1 - Math.Clamp(t, 0, 1);
        return 1 - remaining * remaining * remaining;
    }

    public static double Damp(double current, double target, double lambda, double dt) =>
        current + (target - current) * (1 - Math.Exp(-lambda * dt));
}
