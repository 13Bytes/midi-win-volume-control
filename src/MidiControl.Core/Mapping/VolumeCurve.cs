using MidiControl.Core.Config;
using MidiControl.Core.Midi;

namespace MidiControl.Core.Mapping;

/// <summary>Conversions between fader space (normalized control position) and volume space.</summary>
internal static class VolumeCurve
{
    /// <summary>The binding's exponent, or 1 if it is not a finite positive number.</summary>
    public static double Exponent(Binding binding)
    {
        var e = binding.CurveExponent;
        return double.IsFinite(e) && e > 0 ? e : 1.0;
    }

    /// <summary>Fader position (0..1) → volume (0..1): optional invert, then value ^ exponent.</summary>
    public static float ToVolume(double faderValue, Binding binding)
    {
        var v = Clamp01(faderValue);
        if (binding.Invert)
        {
            v = 1.0 - v;
        }

        return (float)Clamp01(Math.Pow(v, Exponent(binding)));
    }

    /// <summary>Volume (0..1) → fader position (0..1): inverse of <see cref="ToVolume"/>.</summary>
    public static double ToFader(double volume, Binding binding)
    {
        var v = Clamp01(Math.Pow(Clamp01(volume), 1.0 / Exponent(binding)));
        return binding.Invert ? 1.0 - v : v;
    }

    /// <summary>Largest raw value a control of this kind can send/receive.</summary>
    public static int MaxRaw(MidiControlKind kind) => kind == MidiControlKind.PitchBend ? 16383 : 127;

    /// <summary>Scales a normalized 0..1 value to the raw range of the control.</summary>
    public static int ToRaw(double normalized, MidiControlKind kind) =>
        (int)Math.Round(Clamp01(normalized) * MaxRaw(kind), MidpointRounding.AwayFromZero);

    public static double Clamp01(double v) => double.IsNaN(v) ? 0.0 : Math.Clamp(v, 0.0, 1.0);
}
