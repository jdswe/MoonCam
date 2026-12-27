using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MoonCam.Core.Diagnostics;
using MoonCam.Core.Network;

namespace MoonCam.Platform.Windows.Network;

/// <summary>
/// Lists the networks the computer is on through Windows' Network List Manager. Each saved network has a stable
/// GUID (the profile Windows calls public or private): that is what a trusted network refers to, like
/// NetworkManager's UUIDs on Linux. If the list cannot be read it stays empty, so Wi-Fi stays off and USB works.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WindowsNetworkMonitor(IEventLog log) : INetworkMonitor, IDisposable
{
    private const int ConnectedNetworks = 1;
    private static readonly Guid NetworkListManager = new("DCB00C01-570F-4A9B-8D69-199FDBA5723B");
    private static readonly TimeSpan SettleDelay = TimeSpan.FromSeconds(1);
    private readonly Lock _lock = new();
    private IReadOnlyList<NetworkConnection> _current = [];
    private int _refreshQueued;
    private volatile bool _disposed;

    public IReadOnlyList<NetworkConnection> Current => Volatile.Read(ref _current);

    public event Action? Changed;

    public void Start()
    {
        NetworkChange.NetworkAddressChanged += OnAddressChanged;
        Task.Run(Refresh); // COM: away from the UI thread
    }

    /// <summary>One change raises several events; refresh once after they settle.</summary>
    private void OnAddressChanged(object? sender, EventArgs e)
    {
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 1)
            return;
        _ = Task.Delay(SettleDelay).ContinueWith(_ =>
        {
            Volatile.Write(ref _refreshQueued, 0);
            Refresh();
        }, TaskScheduler.Default);
    }

    internal void Refresh()
    {
        if (_disposed)
            return;
        lock (_lock)
        {
            IReadOnlyList<NetworkConnection> next;
            try
            {
                next = Choose(Read());
            }
            catch (Exception e) when (e is COMException or InvalidCastException or ArgumentException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException)
            {
                log.Warn("Windows did not say which network this is; Wi-Fi stays off", e);
                next = [];
            }
            if (next.SequenceEqual(Current))
                return;
            Volatile.Write(ref _current, next);
            log.Info($"Networks: {(next.Count == 0 ? "none" : string.Join(", ", next.Select(n => n.Name)))}");
        }
        Changed?.Invoke();
    }

    /// <summary>
    /// Virtual switches (WSL, Hyper-V) also count as networks for Windows but no phone is on them, so when any
    /// network reaches the internet only those matter.
    /// </summary>
    internal static IReadOnlyList<NetworkConnection> Choose(IReadOnlyList<(NetworkConnection Network, bool Internet)> networks)
    {
        var online = networks.Where(n => n.Internet).ToList();
        return [.. (online.Count > 0 ? online : networks).Select(n => n.Network).OrderBy(n => n.Id, StringComparer.Ordinal)];
    }

    /// <summary>The start of Windows' INetwork, in its order. Late binding cannot return the network's GUID.</summary>
    [ComImport, Guid("DCB00002-570F-4A9B-8D69-199FDBA5723B"), InterfaceType(ComInterfaceType.InterfaceIsDual)]
    private interface INetwork
    {
        [return: MarshalAs(UnmanagedType.BStr)]
        string GetName();
        void SetName([MarshalAs(UnmanagedType.BStr)] string name);
        [return: MarshalAs(UnmanagedType.BStr)]
        string GetDescription();
        void SetDescription([MarshalAs(UnmanagedType.BStr)] string description);
        Guid GetNetworkId();
        int GetDomainType();
        [return: MarshalAs(UnmanagedType.IUnknown)]
        object GetNetworkConnections();
        void GetTimeCreatedAndConnected(out uint lowCreated, out uint highCreated, out uint lowConnected, out uint highConnected);
        bool IsConnectedToInternet { [return: MarshalAs(UnmanagedType.VariantBool)] get; }
    }

    internal static List<(NetworkConnection, bool)> Read()
    {
        var found = new List<(NetworkConnection, bool)>();
        dynamic manager = Activator.CreateInstance(Type.GetTypeFromCLSID(NetworkListManager, throwOnError: true)!)!;
        foreach (object item in manager.GetNetworks(ConnectedNetworks))
        {
            var network = (INetwork)item;
            found.Add((new NetworkConnection(network.GetNetworkId().ToString(), network.GetName()), network.IsConnectedToInternet));
        }
        return found;
    }

    public void Dispose()
    {
        _disposed = true;
        NetworkChange.NetworkAddressChanged -= OnAddressChanged;
    }
}
