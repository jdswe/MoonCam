namespace MoonCam.Core.Setup;

/// <summary>A piece of the operating system MoonCam relies on.</summary>
public sealed record Component(string Name, string Purpose, bool IsReady);

public enum SetupOutcome
{
    Ready,
    Cancelled,
    SecureBootEnrollmentRequired,
    Failed,
}

public sealed record SetupResult(SetupOutcome Outcome, string Details);

/// <summary>Checks for and installs the platform components MoonCam needs.</summary>
public interface ISystemSetup
{
    IReadOnlyList<Component> Check();

    /// <summary>What the person should expect when pressing Install.</summary>
    string InstallHint => "Ubuntu asks for your password in its own window. MoonCam never sees it.";

    /// <summary>Shown while the installation runs.</summary>
    string InstallingNotice => "Repairing… Ubuntu will ask for your password.";

    /// <summary>Names of the microphones the computer can record from (empty when none are found).</summary>
    IReadOnlyList<string> Microphones();

    Task<SetupResult> InstallAsync(CancellationToken cancellationToken = default);
}
