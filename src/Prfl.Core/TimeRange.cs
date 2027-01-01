namespace Prfl.Core;

/// <summary>A part of a recording, in milliseconds since its first sample. The end is exclusive.</summary>
public readonly record struct TimeRange(double FromMs, double ToMs)
{
    public static TimeRange All => new(double.NegativeInfinity, double.PositiveInfinity);

    public double LengthMs => ToMs - FromMs;
    public bool Contains(double ms) => ms >= FromMs && ms < ToMs;

    /// <summary>How much of the time between two moments is in the range.</summary>
    public double Overlap(double startMs, double endMs) => Math.Max(0, Math.Min(endMs, ToMs) - Math.Max(startMs, FromMs));
    public double Overlap(Call call) => Overlap(call.StartMs, call.StartMs + call.DurationMs);

    /// <summary>Whether the call ran in the range. Calls next to each other can overlap a little because of rounding.</summary>
    public bool Includes(Call call) => Overlap(call) is var overlap && (overlap > 1e-6 || overlap >= call.DurationMs && Contains(call.StartMs));
}
