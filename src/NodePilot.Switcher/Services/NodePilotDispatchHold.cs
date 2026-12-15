namespace NodePilot.Switcher.Services;

/// <summary>
/// The service-level contract for holding NodePilot's execution dispatch during a switch.
/// Mirrors <c>NodePilot.Api.ExecutionDispatch.ExecutionDispatchHold</c>; the Switcher does not
/// reference the API, so a test keeps both sides equal.
/// </summary>
internal static class NodePilotDispatchHold
{
    public const string StartArgument = "--hold-dispatch";
    public const int ExtendCommand = 200;
    public const int ReleaseCommand = 201;

    /// <summary>How long the hold lasts without an extension.</summary>
    public static readonly TimeSpan Lease = TimeSpan.FromSeconds(30);
}
