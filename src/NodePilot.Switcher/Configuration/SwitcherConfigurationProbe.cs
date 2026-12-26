namespace NodePilot.Switcher.Configuration;

/// <param name="Error">Why the configuration is unusable for either direction, or null.</param>
/// <param name="NodePilotError">Why only the switch to NodePilot is unavailable, or null.</param>
internal sealed record SwitcherConfigurationStatus(string? Error, string? NodePilotError = null);

internal interface ISwitcherConfigurationProbe
{
    SwitcherConfigurationStatus Probe();
}

/// <summary>
/// Loads the switcher configuration for the system check so an unusable file is reported before a
/// switch is started. Target-specific validation stays in the switch preflight.
/// </summary>
internal sealed class SwitcherConfigurationProbe : ISwitcherConfigurationProbe
{
    private readonly SwitcherConfigurationLoader _loader;

    public SwitcherConfigurationProbe(SwitcherConfigurationLoader loader) => _loader = loader;

    public SwitcherConfigurationStatus Probe()
    {
        try
        {
            return new SwitcherConfigurationStatus(null, _loader.Load().NodePilot.CliError);
        }
        catch (Exception exception)
        {
            // Any failure to read the file is a configuration fault the operator has to see.
            return new SwitcherConfigurationStatus(exception.Message);
        }
    }
}
