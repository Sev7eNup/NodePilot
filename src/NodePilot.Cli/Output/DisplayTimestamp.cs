using System.Globalization;

namespace NodePilot.Cli.Output;

/// <summary>
/// Formats API UTC instants for terminal output in the operator's local zone with a numeric offset.
/// </summary>
public static class DisplayTimestamp
{
    private const string LocalInstantPattern = "yyyy-MM-dd HH:mm:ss zzz";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string FormatUtcInstant(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
        return new DateTimeOffset(utc, TimeSpan.Zero).ToLocalTime().ToString(LocalInstantPattern, Invariant);
    }

    public static string FormatUtcInstant(DateTimeOffset value)
        => value.ToLocalTime().ToString(LocalInstantPattern, Invariant);
}