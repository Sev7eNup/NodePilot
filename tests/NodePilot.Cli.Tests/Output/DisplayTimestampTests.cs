using System.Globalization;
using FluentAssertions;
using NodePilot.Cli.Output;
using Xunit;

namespace NodePilot.Cli.Tests.Output;

public class DisplayTimestampTests
{
    private static readonly TimeZoneInfo UtcZone = TimeZoneInfo.Utc;

    private static readonly TimeZoneInfo FixedPlusTwo = TimeZoneInfo.CreateCustomTimeZone(
        id: "test-fixed-plus-two",
        baseUtcOffset: TimeSpan.FromHours(2),
        displayName: "UTC+02",
        standardDisplayName: "UTC+02");

    [Fact]
    public void FormatUtcInstant_InNonUtcZone_ShowsLocalClockWithNumericOffset()
    {
        var utc = new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);
        var text = DisplayTimestamp.FormatUtcInstant(utc, FixedPlusTwo);

        text.Should().Be("2026-06-15 14:30:00 +02:00");
        text.Should().NotEndWith("Z");
    }

    [Fact]
    public void FormatUtcInstant_DateTimeOffset_UsesNumericOffsetNotBareZ()
    {
        var offsetInstant = new DateTimeOffset(2026, 6, 15, 18, 0, 0, TimeSpan.FromHours(5.5));
        var text = DisplayTimestamp.FormatUtcInstant(offsetInstant);

        text.Should().NotEndWith("Z");
        text.Should().MatchRegex(@"[+-]\d{2}:\d{2}$");
        DisplayTimestamp.FormatUtcInstant(offsetInstant.ToUniversalTime()).Should().Be(text);
    }

    [Fact]
    public void FormatUtcInstant_UtcZone_ShowsZeroOffset()
    {
        var utc = new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);
        DisplayTimestamp.FormatUtcInstant(utc, UtcZone).Should().Be("2026-06-15 12:30:00 +00:00");
    }

    [Fact]
    public void FormatUtcInstant_DefaultOverload_MatchesOperatorLocalZone()
    {
        var utc = new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);
        DisplayTimestamp.FormatUtcInstant(utc).Should().Be(DisplayTimestamp.FormatUtcInstant(utc, TimeZoneInfo.Local));
    }

    [Fact]
    public void LegacyToLocalUniversalFormat_WasMisleadingOutsideUtc()
    {
        var wallClock = new DateTime(2026, 6, 15, 14, 30, 0, DateTimeKind.Local);
        var legacy = wallClock.ToString("u", CultureInfo.InvariantCulture);

        legacy.Should().EndWith("Z", "documents the regression the fix removes");
        legacy.Should().Be("2026-06-15 14:30:00Z");
    }
}