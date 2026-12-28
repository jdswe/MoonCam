using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using MoonCam.Core.Diagnostics;

namespace MoonCam.Infrastructure.Discovery;

/// <summary>Announces MoonCam through Windows' built-in DNS-SD (dnsapi.dll, Windows 10 1903 or newer).</summary>
[SupportedOSPlatform("windows10.0.18362")]
public sealed unsafe partial class WindowsAdvertiser(IEventLog log) : IServiceAdvertiser
{
    private const uint RequestPending = 9506; // DNS_REQUEST_PENDING
    private const uint QueryRequestVersion1 = 1;

    [StructLayout(LayoutKind.Sequential)]
    private struct RegisterRequest
    {
        public uint Version;
        public uint InterfaceIndex;
        public IntPtr Instance;
        public delegate* unmanaged<uint, IntPtr, IntPtr, void> Callback;
        public IntPtr Context;
        public IntPtr Credentials;
        public int Unicast;
    }

    private IntPtr _instance;
    private RegisterRequest* _request; // Windows keeps using it until the registration ends

    public void Start(string name, int port, string fingerprintHex)
    {
        // Dots separate labels in DNS names; computer names cannot have them, but be safe.
        var service = $"{name.Replace('.', '-')}.{AvahiAdvertiser.ServiceType}.local";
        string[] keys = ["v", "fp"], values = ["1", fingerprintHex[..16]];
        IntPtr* keyPointers = stackalloc IntPtr[2], valuePointers = stackalloc IntPtr[2];
        for (var i = 0; i < 2; i++)
        {
            keyPointers[i] = Marshal.StringToHGlobalUni(keys[i]);
            valuePointers[i] = Marshal.StringToHGlobalUni(values[i]);
        }
        try
        {
            _instance = DnsServiceConstructInstance(service, $"{Environment.MachineName}.local", IntPtr.Zero, IntPtr.Zero,
                (ushort)port, 0, 0, 2, keyPointers, valuePointers);
        }
        finally
        {
            for (var i = 0; i < 2; i++)
            {
                Marshal.FreeHGlobal(keyPointers[i]);
                Marshal.FreeHGlobal(valuePointers[i]);
            }
        }
        if (_instance == IntPtr.Zero)
        {
            log.Warn("Windows could not describe this computer to phones; they must be pointed at it by address");
            return;
        }
        _request = (RegisterRequest*)NativeMemory.AllocZeroed((nuint)sizeof(RegisterRequest));
        _request->Version = QueryRequestVersion1;
        _request->Instance = _instance;
        _request->Callback = &OnCompleted;
        var status = DnsServiceRegister(_request, IntPtr.Zero);
        if (status == RequestPending)
        {
            log.Info($"Announcing \"{name}\" on the local network ({AvahiAdvertiser.ServiceType}, port {port})");
            return;
        }
        log.Warn($"Windows could not announce MoonCam on the network (error {status}); phones must be pointed at this computer by address");
        Free();
    }

    /// <summary>Windows hands over a copy of the instance, which must be freed.</summary>
    [UnmanagedCallersOnly]
    private static void OnCompleted(uint status, IntPtr context, IntPtr instance)
    {
        if (instance != IntPtr.Zero)
            DnsServiceFreeInstance(instance);
        if (context != IntPtr.Zero && GCHandle.FromIntPtr(context).Target is ManualResetEventSlim done)
            done.Set();
    }

    public void Dispose()
    {
        if (_request is null)
            return;
        // The request must outlive the deregistration, so wait for its callback.
        var done = new ManualResetEventSlim();
        var handle = GCHandle.Alloc(done);
        _request->Context = GCHandle.ToIntPtr(handle);
        var pending = DnsServiceDeRegister(_request, IntPtr.Zero) == RequestPending;
        if (pending && !done.Wait(TimeSpan.FromSeconds(3)))
        {
            _request = null; // still in use by Windows: leaking a few bytes at exit is the safe choice
            return;
        }
        handle.Free();
        done.Dispose();
        Free();
    }

    private void Free()
    {
        NativeMemory.Free(_request);
        _request = null;
        DnsServiceFreeInstance(_instance);
        _instance = IntPtr.Zero;
    }

    [LibraryImport("dnsapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial IntPtr DnsServiceConstructInstance(string serviceName, string hostName, IntPtr ip4, IntPtr ip6,
        ushort port, ushort priority, ushort weight, uint propertyCount, IntPtr* keys, IntPtr* values);

    [LibraryImport("dnsapi.dll")]
    private static partial void DnsServiceFreeInstance(IntPtr instance);

    [LibraryImport("dnsapi.dll")]
    private static partial uint DnsServiceRegister(RegisterRequest* request, IntPtr cancel);

    [LibraryImport("dnsapi.dll")]
    private static partial uint DnsServiceDeRegister(RegisterRequest* request, IntPtr cancel);
}
