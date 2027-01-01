using Avalonia;
using OpenQCY_Desktop.Bluetooth.Linux;
using OpenQCY_Desktop.Device;
using OpenQCY_Desktop.Linux.Services;
using OpenQCY_Desktop.Protocol;

namespace OpenQCY_Desktop.Linux;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains("--probe", StringComparer.OrdinalIgnoreCase))
        {
            return RunProbeAsync(args).GetAwaiter().GetResult();
        }

        var isSmokeTest = args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase);
        var isStartup = LinuxStartupService.IsStartupLaunch(Environment.GetCommandLineArgs());

        SingleInstanceGuard? guard = null;
        if (!isSmokeTest)
        {
            guard = SingleInstanceGuard.TryAcquire(notifyExistingIfPresent: !isStartup);
            if (guard is null)
            {
                return 0;
            }
        }

        App.IsSmokeTest = isSmokeTest;
        App.IsStartupLaunch = isStartup;
        App.InstanceGuard = guard;

        AppDomain.CurrentDomain.UnhandledException += (_, eventArgs) =>
        {
            if (eventArgs.ExceptionObject is Exception ex)
            {
                WriteCrashLog(ex);
            }
        };

        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            WriteCrashLog(ex);
            Console.Error.WriteLine(ex);
            return 1;
        }
        finally
        {
            guard?.Dispose();
        }
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static async Task<int> RunProbeAsync(string[] args)
    {
        bool? requestedGameMode = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--game-mode", StringComparison.OrdinalIgnoreCase))
            {
                if (string.Equals(args[i + 1], "on", StringComparison.OrdinalIgnoreCase))
                {
                    requestedGameMode = true;
                }
                else if (string.Equals(args[i + 1], "off", StringComparison.OrdinalIgnoreCase))
                {
                    requestedGameMode = false;
                }
            }
        }

        Console.WriteLine(requestedGameMode.HasValue
            ? $"OpenQCY Linux Probe · diagnostics and game mode {(requestedGameMode.Value ? "on" : "off")}"
            : "OpenQCY Linux Probe · read-only local BlueZ diagnostics");

        var bluezConfig = BluezConfigDiagnostics.InspectSystemConfig();
        Console.WriteLine(
            $"BlueZ LE supervision timeout: {bluezConfig.EffectiveTimeoutMs} ms " +
            $"(config: {(bluezConfig.SupervisionTimeoutUnits is { } units ? $"{units} x 10ms" : "kernel default 420 ms")})");
        if (bluezConfig.IsLowSupervisionTimeout)
        {
            Console.WriteLine(
                "Tip: If BLE drops with Connection Timeout (0x08), add ConnectionSupervisionTimeout=400 under [LE] in /etc/bluetooth/main.conf and run: sudo systemctl restart bluetooth");
        }

        Console.WriteLine("Open the case and keep both earbuds near the computer.");

        await using var transport = new BluezBluetoothTransport();
        var devices = await transport.ScanForQcyDevicesAsync(TimeSpan.FromSeconds(10));
        if (devices.Count == 0)
        {
            Console.Error.WriteLine("No QCY BLE advertisement (0x521C) was found via BlueZ.");
            return 2;
        }

        foreach (var device in devices)
        {
            Console.WriteLine(
                $"Found: {device.Name} · vendor {device.VendorId} · RSSI {device.SignalStrength} dBm · " +
                $"L {device.LeftBattery}% / R {device.RightBattery}% / case {device.CaseBattery}%");
        }

        var target = devices.FirstOrDefault(d => QcyUuids.IsSupported(d.VendorId)) ?? devices[0];
        Console.WriteLine($"Connecting to {target.Name} via BlueZ GATT…");

        await using var connection = await transport.ConnectAsync(target);
        await using var client = await QcyDeviceClient.CreateAsync(connection);
        client.ProtocolTrace += (_, line) => Console.WriteLine($"  {line}");
        await client.RefreshAsync();

        var state = client.State;
        Console.WriteLine($"Connected: {state.DeviceName}");
        Console.WriteLine($"Firmware: {state.FirmwareVersion ?? "not reported"}");
        Console.WriteLine($"Battery: L {Percent(state.Battery.Left)} · R {Percent(state.Battery.Right)} · case {Percent(state.Battery.Case)}");
        Console.WriteLine($"ANC: {state.NoiseMode?.ToString() ?? "not reported"}");
        Console.WriteLine($"Game mode: {BoolText(state.GameModeEnabled)}");
        Console.WriteLine($"LDAC: {BoolText(state.LdacEnabled)} · Protocol: {state.ProtocolVariant}");
        Console.WriteLine($"Dynamic EQ: {BoolText(state.DynamicEqualizerEnabled)} · Balance: {state.ChannelBalance?.ToString() ?? "not reported"}");

        if (requestedGameMode.HasValue)
        {
            Console.WriteLine($"Setting game mode {(requestedGameMode.Value ? "on" : "off")}…");
            await client.SetGameModeAsync(requestedGameMode.Value);
            Console.WriteLine("Game mode command acknowledged.");
        }

        return 0;
    }

    private static string Percent(byte? value) => value.HasValue ? $"{value}%" : "—";
    private static string BoolText(bool? value) => value switch
    {
        true => "enabled",
        false => "disabled",
        null => "not reported",
    };

    private static void WriteCrashLog(Exception exception)
    {
        try
        {
            var configHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            var baseDir = string.IsNullOrWhiteSpace(configHome)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config")
                : configHome;
            var dir = Path.Combine(baseDir, "openqcy-desktop");
            Directory.CreateDirectory(dir);
            File.WriteAllText(
                Path.Combine(dir, "last-error.log"),
                $"[{DateTime.Now:O}] {exception}");
        }
        catch
        {
        }
    }
}
