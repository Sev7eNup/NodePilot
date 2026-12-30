using System.Globalization;
using FluentAssertions;
using NodePilot.Cli.Output;
using Xunit;

namespace NodePilot.Cli.Tests.Output;

public class DisplayTimestampTests
{
    [Fact]
    public void FormatUtcInstant_InNonUtcZone_ShowsLocalClockWithNumericOffset()
    {
        var previousTz = Environment.GetEnvironmentVariable("TZ");
        try
        {
            Environment.SetEnvironmentVariable("TZ", "Europe/Berlin");
            TimeZoneInfo.ClearCachedData();

            var utc = new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);
            var text = DisplayTimestamp.FormatUtcInstant(utc);

            text.Should().Be("2026-06-15 14:30:00 +02:00");
            text.Should().NotEndWith("Z");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", previousTz);
            TimeZoneInfo.ClearCachedData();
        }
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
        var previousTz = Environment.GetEnvironmentVariable("TZ");
        try
        {
            Environment.SetEnvironmentVariable("TZ", "UTC");
            TimeZoneInfo.ClearCachedData();

            var utc = new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);
            DisplayTimestamp.FormatUtcInstant(utc).Should().Be("2026-06-15 12:30:00 +00:00");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", previousTz);
            TimeZoneInfo.ClearCachedData();
        }
    }

    [Fact]
    public void LegacyToLocalUniversalFormat_WasMisleadingOutsideUtc()
    {
        var previousTz = Environment.GetEnvironmentVariable("TZ");
        try
        {
            Environment.SetEnvironmentVariable("TZ", "Europe/Berlin");
            TimeZoneInfo.ClearCachedData();

            var utc = new DateTime(2026, 6, 15, 12, 30, 0, DateTimeKind.Utc);
            var legacy = utc.ToLocalTime().ToString("u", CultureInfo.InvariantCulture);

            legacy.Should().EndWith("Z", "documents the regression the fix removes");
            legacy.Should().Be("2026-06-15 14:30:00Z");
        }
        finally
        {
            Environment.SetEnvironmentVariable("TZ", previousTz);
            TimeZoneInfo.ClearCachedData();
        }
    }
}