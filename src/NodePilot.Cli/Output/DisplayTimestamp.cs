using System.Globalization;

namespace NodePilot.Cli.Output;

/// <summary>
/// Formats API UTC instants for terminal output in the operator's local zone with a numeric offset.
/// </summary>
public static class DisplayTimestamp
{
    private const string LocalInstantPattern = "yyyy-MM-dd HH:mm:ss zzz";
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    public static string FormatUtcInstant(DateTime value) => FormatUtcInstant(value, TimeZoneInfo.Local);

    public static string FormatUtcInstant(DateTimeOffset value) => FormatUtcInstant(value, TimeZoneInfo.Local);

    internal static string FormatUtcInstant(DateTime value, TimeZoneInfo displayZone)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
        };
        var offset = displayZone.GetUtcOffset(utc);
        var localClock = TimeZoneInfo.ConvertTimeFromUtc(utc, displayZone);
        return new DateTimeOffset(localClock, offset).ToString(LocalInstantPattern, Invariant);
    }

    internal static string FormatUtcInstant(DateTimeOffset value, TimeZoneInfo displayZone)
    {
        var utc = value.UtcDateTime;
        var offset = displayZone.GetUtcOffset(utc);
        var localClock = TimeZoneInfo.ConvertTimeFromUtc(utc, displayZone);
        return new DateTimeOffset(localClock, offset).ToString(LocalInstantPattern, Invariant);
    }
}