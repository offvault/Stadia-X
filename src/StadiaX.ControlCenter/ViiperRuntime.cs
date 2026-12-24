using System.Diagnostics;
using Microsoft.Win32;
using Viiper.Client;

namespace StadiaX.ControlCenter;

internal sealed class ViiperServerLease : IDisposable
{
    private bool _disposed;

    internal ViiperServerLease(string version)
    {
        Version = version;
    }

    public string Version { get; }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ViiperRuntime.Release();
    }
}

internal static class ViiperRuntime
{
    public const string Host = "127.0.0.1";
    public const int UsbPort = 32431;
    public const int ApiPort = 32432;
    public const string BinaryRelativePath = @"dependencies\VIIPER\viiper.exe";
    public const string UsbipDriverServiceName = "usbip2_ude";
    public const string ServerVersion = "0.10.1";
    public const string ServerSha256 = "813509C17016934E0ED9349C4FF03AB1AD8BA23503AA8C3A9C1B4120F4ABDD7F";
    public const string UsbipSetupFile = "USBip-0.9.8.0-x64.exe";
    public const string UsbipSetupSha256 = "81F426741F7EE2ED991FEBE24A22DACA8400B6AE2F171054E3FB404897E15D39";
    public static readonly Version MinimumUsbipVersion = new(0, 9, 8, 0);

    private static readonly SemaphoreSlim Gate = new(1, 1);

    private static Process? _ownedProcess;
    private static int _leaseCount;

    public static string UsbipDriverPath => ResolveUsbipDriverPath();

    public static bool IsUsbipDriverInstalled => File.Exists(UsbipDriverPath);
    public static bool IsUsbipDriverReady => IsUsbipDriverInstalled &&
        Version.TryParse(UsbipInstalledVersion, out var version) && version >= MinimumUsbipVersion;

    public static string UsbipExecutablePath => new[]
        {
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                "USBip",
                "usbip.exe"),
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                "USBip",
                "usbip.exe")
        }
        .FirstOrDefault(File.Exists) ?? "";

    public static string? UsbipInstalledVersion
    {
        get
        {
            var executable = UsbipExecutablePath;
            if (string.IsNullOrWhiteSpace(executable))
            {
                return null;
            }

            return FileVersionInfo.GetVersionInfo(executable).FileVersion?.Trim();
        }
    }

    public static string ResolveBinaryPath(AppPaths paths)
    {
        var candidates = new[]
        {
            Path.Combine(paths.Root, BinaryRelativePath),
            Path.Combine(AppContext.BaseDirectory, BinaryRelativePath),
            Path.Combine(paths.Root, "viiper.exe"),
            Path.Combine(AppContext.BaseDirectory, "viiper.exe")
        };

        return candidates
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(File.Exists) ??
            Path.Combine(paths.Root, BinaryRelativePath);
    }

    public static async Task<ViiperServerLease> AcquireAsync(
        AppPaths paths,
        CancellationToken cancellationToken = default)
    {
        await Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var version = await TryPingAsync(cancellationToken).ConfigureAwait(false);
            if (version is null)
            {
                await DetachStaleLocalDevicesAsync(paths, cancellationToken).ConfigureAwait(false);

                var binary = ResolveBinaryPath(paths);
                if (!File.Exists(binary))
                {
                    throw new FileNotFoundException(
                        "VIIPER runtime is missing. Reinstall or repair Stadia X.",
                        binary);
                }

                Directory.CreateDirectory(paths.LogDirectory);
                StopExitedOwnedProcess();
                var logPath = Path.Combine(paths.LogDirectory, "viiper.log");
                var startInfo = new ProcessStartInfo
                {
                    FileName = binary,
                    WorkingDirectory = Path.GetDirectoryName(binary) ?? paths.Root,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden
                };
                startInfo.ArgumentList.Add("server");
                startInfo.ArgumentList.Add($"--usb.addr={Host}:{UsbPort}");
                startInfo.ArgumentList.Add($"--api.addr={Host}:{ApiPort}");
                startInfo.ArgumentList.Add("--api.auto-attach-local-client=true");
                startInfo.ArgumentList.Add("--api.auto-attach-windows-native=false");
                startInfo.ArgumentList.Add("--no-tray");
                startInfo.ArgumentList.Add("--update-notify=none");
                startInfo.ArgumentList.Add("--log.level=warn");
                startInfo.ArgumentList.Add($"--log.file={logPath}");
                var usbipDirectory = Path.GetDirectoryName(UsbipExecutablePath);
                if (!string.IsNullOrWhiteSpace(usbipDirectory))
                {
                    startInfo.Environment["PATH"] =
                        usbipDirectory + Path.PathSeparator +
                        (startInfo.Environment.TryGetValue("PATH", out var currentPath)
                            ? currentPath
                            : Environment.GetEnvironmentVariable("PATH") ?? "");
                }

                _ownedProcess = Process.Start(startInfo) ??
                    throw new InvalidOperationException("VIIPER server process did not start.");
                AppDiagnosticsLogger.Record(
                    "VIIPER_SERVER_STARTED",
                    ("pid", _ownedProcess.Id.ToString()),
                    ("api", $"{Host}:{ApiPort}"),
                    ("usb", $"{Host}:{UsbPort}"));

                version = await WaitUntilReadyAsync(_ownedProcess, cancellationToken).ConfigureAwait(false);
            }

            if (!string.Equals(version.TrimStart('v'), ServerVersion, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"VIIPER {version} is listening on port {ApiPort}; Stadia X requires {ServerVersion}.");
            }

            _leaseCount++;
            return new ViiperServerLease(version);
        }
        finally
        {
            Gate.Release();
        }
    }

    public static async Task<string?> TryPingAsync(CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(800));
        try
        {
            using var client = new ViiperClient(Host, ApiPort);
            var response = await client.PingAsync(timeout.Token).ConfigureAwait(false);
            return response.Server.Equals("VIIPER", StringComparison.OrdinalIgnoreCase)
                ? response.Version
                : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch
        {
            return null;
        }
    }

    internal static void Release()
    {
        Gate.Wait();
        try
        {
            _leaseCount = Math.Max(0, _leaseCount - 1);
            if (_leaseCount != 0 || _ownedProcess is null)
            {
                return;
            }

            try
            {
                if (!_ownedProcess.HasExited)
                {
                    _ownedProcess.Kill(entireProcessTree: true);
                    _ownedProcess.WaitForExit(3000);
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Record(
                    "VIIPER_SERVER_STOP_WARN",
                    ("error", ex.Message));
            }
            finally
            {
                _ownedProcess.Dispose();
                _ownedProcess = null;
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task DetachStaleLocalDevicesAsync(
        AppPaths paths,
        CancellationToken cancellationToken)
    {
        var usbip = UsbipExecutablePath;
        if (string.IsNullOrWhiteSpace(usbip))
        {
            return;
        }

        var runner = new ProcessRunner();
        var report = await runner.RunAsync(
            usbip,
            new[] { "port" },
            paths.Root,
            10000,
            cancellationToken: cancellationToken).ConfigureAwait(false);
        if (report.ExitCode != 0)
        {
            AppDiagnosticsLogger.Record(
                "VIIPER_STALE_PORT_SCAN_WARN",
                ("exitCode", report.ExitCode.ToString()),
                ("error", report.Error.Trim()));
            return;
        }

        var ports = FindLocalViiperPorts(report.Output);
        foreach (var port in ports)
        {
            var detach = await runner.RunAsync(
                usbip,
                new[] { "detach", "--port", port.ToString(System.Globalization.CultureInfo.InvariantCulture) },
                paths.Root,
                10000,
                cancellationToken: cancellationToken).ConfigureAwait(false);
            AppDiagnosticsLogger.Record(
                detach.ExitCode == 0 ? "VIIPER_STALE_PORT_DETACHED" : "VIIPER_STALE_PORT_DETACH_WARN",
                ("port", port.ToString(System.Globalization.CultureInfo.InvariantCulture)),
                ("exitCode", detach.ExitCode.ToString()),
                ("error", detach.Error.Trim()));
        }

        if (ports.Count > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(500), cancellationToken).ConfigureAwait(false);
        }
    }

    internal static IReadOnlyList<int> FindLocalViiperPorts(string output)
    {
        var ports = new List<int>();
        var currentPort = -1;
        foreach (var rawLine in output.ReplaceLineEndings("\n").Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("Port ", StringComparison.OrdinalIgnoreCase))
            {
                var colon = line.IndexOf(':');
                currentPort = colon > 5 && int.TryParse(line[5..colon], out var parsed)
                    ? parsed
                    : -1;
                continue;
            }

            if (currentPort > 0 &&
                (line.Contains($"usbip://{Host}:{UsbPort}/", StringComparison.OrdinalIgnoreCase) ||
                 line.Contains($"usbip://localhost:{UsbPort}/", StringComparison.OrdinalIgnoreCase)))
            {
                ports.Add(currentPort);
                currentPort = -1;
            }
        }

        return ports.Distinct().Order().ToArray();
    }

    internal static void RunSelfTest()
    {
        const string report = """
            Imported USB devices
            Port 01: device in use
              -> usbip://localhost:32431/1-1
            Port 02: unrelated device
              -> usbip://example.test:32431/2-1
            Port 03: device in use
              -> usbip://127.0.0.1:32431/1-2
            """;
        if (!FindLocalViiperPorts(report).SequenceEqual(new[] { 1, 3 }))
        {
            throw new InvalidOperationException("VIIPER stale-port parser self-test failed.");
        }
    }

    private static async Task<string> WaitUntilReadyAsync(
        Process process,
        CancellationToken cancellationToken)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                throw new InvalidOperationException(
                    $"VIIPER server stopped during startup with exit code {process.ExitCode}. See logs\\viiper.log.");
            }

            var version = await TryPingAsync(cancellationToken).ConfigureAwait(false);
            if (version is not null)
            {
                return version;
            }

            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
        }

        throw new TimeoutException("VIIPER did not expose its local API within 10 seconds. See logs\\viiper.log.");
    }

    private static void StopExitedOwnedProcess()
    {
        if (_ownedProcess is null || !_ownedProcess.HasExited)
        {
            return;
        }

        _ownedProcess.Dispose();
        _ownedProcess = null;
    }

    private static string ResolveUsbipDriverPath()
    {
        var fallback = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32",
            "drivers",
            "usbip2_ude.sys");
        try
        {
            var imagePath = Registry.GetValue(
                $@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\{UsbipDriverServiceName}",
                "ImagePath",
                null) as string;
            if (string.IsNullOrWhiteSpace(imagePath))
            {
                return fallback;
            }

            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            imagePath = Environment.ExpandEnvironmentVariables(imagePath.Trim().Trim('"'));
            if (imagePath.StartsWith(@"\SystemRoot\", StringComparison.OrdinalIgnoreCase))
            {
                imagePath = Path.Combine(windows, imagePath[@"\SystemRoot\".Length..]);
            }
            else if (imagePath.StartsWith(@"System32\", StringComparison.OrdinalIgnoreCase))
            {
                imagePath = Path.Combine(windows, imagePath);
            }

            return Path.GetFullPath(imagePath);
        }
        catch
        {
            return fallback;
        }
    }
}
