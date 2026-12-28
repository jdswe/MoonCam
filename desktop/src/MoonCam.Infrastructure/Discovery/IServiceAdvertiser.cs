using MoonCam.Core.Diagnostics;

namespace MoonCam.Infrastructure.Discovery;

/// <summary>
/// Announces the desktop on the local network as "_mooncam._tcp" (mDNS / DNS-SD) so phones find it without typing
/// an IP address. The announcement lives exactly as long as the object.
/// </summary>
public interface IServiceAdvertiser : IDisposable
{
    void Start(string name, int port, string fingerprintHex);
}

public static class ServiceAdvertiser
{
    /// <summary>Avahi on Linux, Windows' own DNS-SD service on Windows.</summary>
    public static IServiceAdvertiser Create(IEventLog log)
        => OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362) ? new WindowsAdvertiser(log) : new AvahiAdvertiser(log);
}
