using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using MoonCam.App.ViewModels;
using MoonCam.App.Views;
using MoonCam.Infrastructure.Decoding;
using MoonCam.Core.Network;
using MoonCam.Core.Session;
using MoonCam.Infrastructure.Diagnostics;
using MoonCam.Infrastructure.Security;
using MoonCam.Infrastructure.Streaming;
using MoonCam.Platform.Linux.Network;
using MoonCam.Platform.Linux.Setup;
using MoonCam.Platform.Linux.Video;
using MoonCam.Core.Diagnostics;
using MoonCam.Core.Media;
using MoonCam.Core.Setup;
using MoonCam.Infrastructure.Capture;
using MoonCam.Platform.Windows.Devices;
using MoonCam.Platform.Windows.Network;
using MoonCam.Platform.Windows.Setup;
using MoonCam.Platform.Windows.Video;

namespace MoonCam.App;

/// <summary>Composition root: the only place where concrete implementations are chosen.</summary>
public sealed class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var log = new FileEventLog();
            AppDomain.CurrentDomain.UnhandledException += (_, e) => log.Warn("Unhandled exception", e.ExceptionObject as Exception);
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                log.Warn("Unobserved task exception", e.Exception);
                e.SetObserved();
            };
            log.Info($"MoonCam {typeof(App).Assembly.GetName().Version} starting");
            var platform = OperatingSystem.IsWindows() ? CreateWindows(log) : CreateLinux(log);
            var networkMonitor = platform.Network;
            var networks = new NetworkTrust(networkMonitor, new JsonTrustedNetworkStore(), TimeProvider.System);
            var wifi = new WiFiOptions(DesktopIdentity.LoadOrCreate(), new PairingCoordinator(new JsonPairedPhoneStore(), TimeProvider.System),
                Networks: networks);
            var controller = new StreamController(TimeProvider.System, () => new FfmpegVideoDecoder(),
                fixedToken: DevelopmentToken(desktop.Args), log: log, wifi: wifi);
            var viewModel = new MainViewModel(controller, platform.Cameras, platform.Setup, action => Avalonia.Threading.Dispatcher.UIThread.Post(action));
            if (OperatingSystem.IsWindows())
                _ = FindWindowsDevicesAsync(controller, viewModel);
            else
                viewModel.FindComputerCameras = () => LinuxCaptureCameras.Find().Select(c => (c.Path, c.Name)).ToList();
            viewModel.ShowSources();
            // Apps should find a working "MoonCam" camera without one more switch to turn on. It costs nothing until
            // one opens it: the phone's camera rests while nobody watches.
            viewModel.IsVirtualCameraOn = viewModel.IsVirtualCameraAvailable;
            var window = new MainWindow { DataContext = viewModel };
            controller.AddSink(window.Preview);
            desktop.MainWindow = window;
            if (Program.Instance is { } instance)
            {
                instance.ShowRequested += () => Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (window.WindowState == Avalonia.Controls.WindowState.Minimized)
                        window.WindowState = Avalonia.Controls.WindowState.Normal;
                    window.Activate();
                });
            }
            desktop.ShutdownRequested += async (_, _) =>
            {
                // The program ends as soon as this handler first waits, so a recording is finished before that.
                try
                {
                    Task.Run(controller.StopRecordingAsync).Wait(TimeSpan.FromSeconds(16));
                }
                catch (AggregateException e)
                {
                    log.Warn("The recording could not be saved while closing", e.InnerException);
                }
                (networkMonitor as IDisposable)?.Dispose();
                await controller.DisposeAsync();
            };
            platform.StartNetwork();
            controller.Start();
        }
        base.OnFrameworkInitializationCompleted();
    }

    private sealed record PlatformServices(INetworkMonitor Network, Action StartNetwork, IVirtualCameraProvider Cameras, ISystemSetup Setup);

    private static PlatformServices CreateLinux(IEventLog log)
    {
        var network = new NetworkManagerMonitor(log);
        return new(network, network.Start, new LinuxVirtualCameras(), new LinuxSystemSetup(() => FfmpegVideoDecoder.IsAvailable));
    }

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static PlatformServices CreateWindows(IEventLog log)
    {
        WindowsTools.AddToPath(); // before anything looks for ffmpeg or adb
        var cameras = new WindowsVirtualCameras();
        try
        {
            cameras.Register();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            log.Warn("The MoonCam camera could not be registered", e);
        }
        var network = new WindowsNetworkMonitor(log);
        return new(network, network.Start, cameras, new WindowsSystemSetup(cameras, () => FfmpegVideoDecoder.IsAvailable));
    }

    /// <summary>Listing DirectShow devices takes a moment, so the window opens first and they appear when known.</summary>
    private static async Task FindWindowsDevicesAsync(StreamController controller, MainViewModel viewModel)
    {
        var devices = await Task.Run(DirectShowDevices.FindAsync);
        controller.ComputerMicrophone = () => devices.Microphones.Count > 0 ? new AudioInput("dshow", $"audio={devices.Microphones[0]}") : null;
        viewModel.FindComputerCameras = () => devices.Cameras.Select(name => (name, name)).ToList();
        viewModel.ShowSources();
    }

    /// <summary>
    /// <c>--dev-token X</c> lets the FakePhone tool connect during development. Debug builds only: release
    /// builds always use a fresh random token per launch.
    /// </summary>
    private static string? DevelopmentToken(string[]? args)
    {
#if DEBUG
        var index = Array.IndexOf(args ?? [], "--dev-token");
        return index >= 0 && index + 1 < args!.Length ? args[index + 1] : null;
#else
        return null;
#endif
    }
}
