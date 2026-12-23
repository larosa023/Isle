using System;
using System.Windows;
using System.Windows.Media.Animation;

namespace Isle.Controls;

/// <summary>
/// A CSS-style cubic-bezier(x1, y1, x2, y2) easing, so curves from the animation hub
/// (larosa023.github.io/animation-hub) carry over exactly. y values outside 0–1 overshoot.
/// </summary>
public sealed class BezierEase : EasingFunctionBase
{
    readonly double _x1, _y1, _x2, _y2;

    public BezierEase(double x1, double y1, double x2, double y2)
    {
        _x1 = x1; _y1 = y1; _x2 = x2; _y2 = y2;
        EasingMode = EasingMode.EaseIn; // EaseInCore is already the whole curve
    }

    /// <summary>The island closing: eases out of the open state instead of snapping shut, then lands softly (cubic-bezier(.42,0,.15,1)).</summary>
    public static BezierEase Settle() => new(0.42, 0, 0.15, 1);
    /// <summary>Content arriving: quick, then easing in gently.</summary>
    public static BezierEase Arrive() => new(0.22, 1, 0.36, 1);
    /// <summary>Things leaving: picks up speed as it goes.</summary>
    public static BezierEase Leave() => new(0.55, 0, 0.9, 0.45);
    /// <summary>The hub's island morph: a lively overshoot (cubic-bezier(.4,1.35,.4,1)).</summary>
    public static BezierEase Morph() => new(0.4, 1.35, 0.4, 1);
    /// <summary>The hub's pop-in (cubic-bezier(.2,1.2,.3,1)).</summary>
    public static BezierEase Pop() => new(0.2, 1.2, 0.3, 1);

    static double Bez(double t, double p1, double p2)
    {
        double u = 1 - t;
        return 3 * u * u * t * p1 + 3 * u * t * t * p2 + t * t * t;
    }

    static double Slope(double t, double p1, double p2)
    {
        double u = 1 - t;
        return 3 * u * u * p1 + 6 * u * t * (p2 - p1) + 3 * t * t * (1 - p2);
    }

    protected override double EaseInCore(double x)
    {
        if (x <= 0) return 0;
        if (x >= 1) return 1;
        // Solve bezierX(t) = x (Newton, with bisection as a safety net), then return bezierY(t).
        double t = x;
        for (int i = 0; i < 8; i++)
        {
            double err = Bez(t, _x1, _x2) - x;
            if (Math.Abs(err) < 1e-6) return Bez(t, _y1, _y2);
            double d = Slope(t, _x1, _x2);
            if (Math.Abs(d) < 1e-6) break;
            t -= err / d;
        }
        double lo = 0, hi = 1;
        t = x;
        for (int i = 0; i < 30; i++)
        {
            double v = Bez(t, _x1, _x2);
            if (Math.Abs(v - x) < 1e-6) break;
            if (v < x) lo = t; else hi = t;
            t = (lo + hi) / 2;
        }
        return Bez(t, _y1, _y2);
    }

    protected override Freezable CreateInstanceCore() => new BezierEase(_x1, _y1, _x2, _y2);
}
