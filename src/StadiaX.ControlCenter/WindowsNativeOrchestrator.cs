using System.Diagnostics;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace StadiaX.ControlCenter;

internal sealed class WindowsNativeOrchestrator
{
    private const int MaxControllers = 4;
    private const int StartPhaseCount = 5;
    private static readonly TimeSpan CloakGuardInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan StartLockMaxAge = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan StopSignalMaxAge = TimeSpan.FromMinutes(10);

    private readonly AppPaths _paths;
    private readonly ProcessRunner _runner;

    public WindowsNativeOrchestrator(AppPaths paths, ProcessRunner runner)
    {
        _paths = paths;
        _runner = runner;
    }

    public async Task<int> StartAsync()
    {
        var startRequestedAt = DateTimeOffset.UtcNow;
        var status = new StatusWriter(_paths, "windows-native.log");
        status.Reset("WINDOWS_NATIVE_START_REQUESTED", $"Windows Native start requested pid={Environment.ProcessId}");
        status.WritePhase("Windows Native", 1, StartPhaseCount, "Prerequisites", "START", "Checking HidHide, VIIPER, and usbip-win2");
        var hidHide = new HidHideManager(_paths, _runner);
        var activePid = 0;
        var activeControllers = 0;
        if (WindowsNativeRuntime.TryGetActiveReceiver(_paths, out activePid, out activeControllers))
        {
            IReadOnlyList<WindowsNativeHidDevice> inventory;
            try
            {
                inventory = await new WindowsNativeHidScanner(hidHide)
                    .FindStadiaControllerInventoryAsync()
                    .ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                status.Write("WINDOWS_NATIVE_ACTIVE_INVENTORY_WARN", "Could not inspect controllers while receiver is active: " + ex.Message);
                ReportAlreadyRunning(status, activePid, activeControllers);
                return 0;
            }

            var visibleControllers = Math.Min(MaxControllers, inventory.Count);
            status.Write(
                "WINDOWS_NATIVE_ACTIVE_CAPACITY",
                $"Receiver pid={activePid} slots={activeControllers}; present Stadia controllers={visibleControllers}");
            if (visibleControllers <= activeControllers)
            {
                await EnsureActiveCloakAsync(hidHide, status, CancellationToken.None).ConfigureAwait(false);
                ReportAlreadyRunning(status, activePid, activeControllers);
                return 0;
            }

            if (!await StopActiveReceiverForCapacityChangeAsync(
                    status,
                    activePid,
                    activeControllers,
                    visibleControllers).ConfigureAwait(false))
            {
                status.WritePhase("Windows Native", 1, StartPhaseCount, "Controller capacity", "FAIL", "Could not restart the receiver for the additional controller");
                return 1;
            }

            startRequestedAt = DateTimeOffset.UtcNow;
            status.WritePhase(
                "Windows Native",
                1,
                StartPhaseCount,
                "Controller capacity",
                "OK",
                $"Restarting receiver with {visibleControllers} controller slot(s)");
        }

        using var startLock = TryAcquireStartLock(status);
        if (startLock is null)
        {
            status.Write("WINDOWS_NATIVE_START_BUSY", "Another Windows Native start request is already in progress");
            status.WritePhase("Windows Native", 1, StartPhaseCount, "Prerequisites", "WAIT", "Another start request is already in progress");
            return 2;
        }

        if (!ClearStopSignal(status, startRequestedAt))
        {
            status.WritePhase("Windows Native", 1, StartPhaseCount, "Prerequisites", "FAIL", "Could not clear the previous receiver stop signal");
            return 1;
        }
        using var cancellation = new CancellationTokenSource();
        await using var stopWatcher = StartStopWatcher(cancellation);
        ClearControllerState(status, "START");

        if (!await EnsureHidHideAsync(hidHide, status, cancellation.Token).ConfigureAwait(false))
        {
            if (ReportStartCancelled(cancellation.Token, status, 1, "Prerequisites")) return 0;
            status.WritePhase("Windows Native", 1, StartPhaseCount, "Prerequisites", "FAIL", "HidHide is not ready");
            return 2;
        }
        if (ReportStartCancelled(cancellation.Token, status, 1, "Prerequisites")) return 0;

        if (!await EnsureViiperAsync(status, cancellation.Token).ConfigureAwait(false))
        {
            if (ReportStartCancelled(cancellation.Token, status, 1, "Prerequisites")) return 0;
            status.WritePhase("Windows Native", 1, StartPhaseCount, "Prerequisites", "FAIL", "VIIPER is not ready");
            return 2;
        }
        if (ReportStartCancelled(cancellation.Token, status, 1, "Prerequisites")) return 0;
        status.WritePhase("Windows Native", 1, StartPhaseCount, "Prerequisites", "OK", "Required Windows drivers are ready");

        var scanner = new WindowsNativeHidScanner(hidHide);
        status.WritePhase("Windows Native", 2, StartPhaseCount, "Device discovery", "START", "Scanning Windows HID for Stadia controllers");
        status.Write("WINDOWS_NATIVE_SCAN_START", "Scanning Windows HID devices for Stadia controllers");
        WindowsNativeHidScanResult scan;
        try
        {
            scan = await scanner.ScanStadiaControllersAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            status.Write("WINDOWS_NATIVE_SCAN_FAILED", "Windows HID scan failed: " + ex.Message);
            status.WritePhase("Windows Native", 2, StartPhaseCount, "Device discovery", "FAIL", "Windows could not enumerate Stadia HID devices");
            AppDiagnosticsLogger.Record("WINDOWS_NATIVE_SCAN_FAILED", ("error", ex.ToString()));
            return 1;
        }

        if (ReportStartCancelled(cancellation.Token, status, 2, "Device discovery")) return 0;

        var devices = scan.Devices.Take(MaxControllers).ToArray();
        status.Write(
            "WINDOWS_NATIVE_SCAN_RESULT",
            $"Detected {devices.Length} Stadia HID candidate(s); raw={scan.RawCandidateCount} duplicateIgnored={scan.DuplicateCandidateCount}");
        if (scan.DuplicateCandidateCount > 0)
        {
            status.Write("WINDOWS_NATIVE_SCAN_DEDUP", $"Ignored {scan.DuplicateCandidateCount} duplicate HID candidate(s) before assigning virtual pads");
        }
        if (devices.Length == 0)
        {
            try
            {
                scan = await TryAutomaticBluetoothPairingAsync(scanner, status, cancellation.Token).ConfigureAwait(false);
                devices = scan.Devices.Take(MaxControllers).ToArray();
            }
            catch (OperationCanceledException)
            {
                ReportStartCancelled(cancellation.Token, status, 2, "Bluetooth pairing");
                return 0;
            }
            catch (Exception ex)
            {
                status.Write("WINDOWS_NATIVE_BLUETOOTH_PAIRING_FAILED", "Automatic Bluetooth pairing failed unexpectedly: " + ex.Message);
                AppDiagnosticsLogger.Record("WINDOWS_NATIVE_BLUETOOTH_PAIRING_EXCEPTION", ("error", ex.ToString()));
            }

            if (devices.Length == 0)
            {
                status.Write("WINDOWS_NATIVE_NOT_READY", "No Stadia HID controller became visible after automatic Bluetooth discovery and pairing");
                status.WritePhase(
                    "Windows Native",
                    2,
                    StartPhaseCount,
                    "Bluetooth pairing",
                    "WAIT",
                    "No Stadia controller found; put it in Bluetooth pairing mode and press Start again");
                await WriteProbeAsync(scanner).ConfigureAwait(false);
                return 2;
            }
        }
        var controllerProfiles = new NativeControlServices(_paths, _runner).GetProfiles();
        devices = NativeControlServices
            .OrderWindowsNativeDevices(devices, controllerProfiles)
            .ToArray();
        if (controllerProfiles.Any(profile => profile.AutoConnect))
        {
            status.Write(
                "WINDOWS_NATIVE_PROFILE_ORDER",
                $"Applied {controllerProfiles.Count(profile => profile.AutoConnect)} preferred controller profile(s) to P1-P4 ordering");
        }
        status.WritePhase("Windows Native", 2, StartPhaseCount, "Device discovery", "OK", $"Detected {devices.Length} Stadia HID candidate(s)");

        for (var i = 0; i < devices.Length; i++)
        {
            var device = devices[i];
            status.Write(
                "WINDOWS_NATIVE_DEVICE",
                $"P{i + 1} {DeviceName(device)} vidpid={device.VendorId:X4}:{device.ProductId:X4} input={device.MaxInputReportLength} output={device.MaxOutputReportLength} hidhide={(string.IsNullOrWhiteSpace(device.DeviceInstancePath) ? "missing" : "matched")}");
        }

        var missingHidePath = devices.Where(device => string.IsNullOrWhiteSpace(device.DeviceInstancePath)).ToArray();
        if (missingHidePath.Length > 0)
        {
            status.Write("WINDOWS_NATIVE_NOT_READY", "Stadia HID was found, but HidHide did not expose a matching device path");
            status.WritePhase("Windows Native", 3, StartPhaseCount, "Input isolation", "FAIL", "HidHide did not expose the device instance path needed to hide physical input");
            await WriteProbeAsync(scanner).ConfigureAwait(false);
            return 2;
        }

        var appPath = ResolveCurrentAppPath();
        status.WritePhase("Windows Native", 3, StartPhaseCount, "Input isolation", "START", "Registering app and hiding physical Stadia HID input");
        status.Write("WINDOWS_NATIVE_HIDHIDE_START", $"Registering {appPath} and hiding {devices.Length} physical Stadia HID device(s)");
        CommandResult hide;
        try
        {
            hide = await hidHide.ConfigureStadiaDevicesAsync(
                appPath,
                devices.Select(device => device.DeviceInstancePath).ToArray(),
                elevated: !IsAdministrator(),
                cancellationToken: cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            status.Write("WINDOWS_NATIVE_HIDHIDE_FAILED", "HidHide configuration raised an exception: " + ex.Message);
            AppDiagnosticsLogger.Record("WINDOWS_NATIVE_HIDHIDE_EXCEPTION", ("error", ex.ToString()));
            await RollbackPartialHidHideConfigurationAsync(hidHide, status).ConfigureAwait(false);
            status.WritePhase("Windows Native", 3, StartPhaseCount, "Input isolation", "FAIL", "Could not configure HidHide");
            return 1;
        }
        status.Write("WINDOWS_NATIVE_HIDHIDE_RESULT", $"exit={hide.ExitCode} output={Shorten(FirstNonEmpty(hide.Output, hide.Error, "none"), 260)}");

        if (cancellation.IsCancellationRequested)
        {
            await RollbackPartialHidHideConfigurationAsync(hidHide, status).ConfigureAwait(false);
            ReportStartCancelled(cancellation.Token, status, 3, "Input isolation");
            return 0;
        }

        if (hide.ExitCode != 0)
        {
            status.Write("WINDOWS_NATIVE_HIDHIDE_FAILED", FirstNonEmpty(hide.Error, hide.Output, "HidHide configuration failed"));
            await RollbackPartialHidHideConfigurationAsync(hidHide, status).ConfigureAwait(false);
            status.WritePhase("Windows Native", 3, StartPhaseCount, "Input isolation", "FAIL", "Could not configure HidHide");
            return 1;
        }

        status.WritePhase("Windows Native", 3, StartPhaseCount, "Input isolation", "OK", "Physical Stadia input is hidden from games");
        status.Write("WINDOWS_NATIVE_HIDHIDE_OK", "Physical Stadia HID devices are hidden; HidHide cloak remains enabled");
        var exitCode = 1;
        var inputRestored = false;
        using var cloakGuardCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        var cloakGuard = MaintainCloakAsync(hidHide, status, cloakGuardCancellation.Token);
        try
        {
            var receiver = new WindowsNativeReceiver(_paths, status, scanner, devices);
            status.WritePhase("Windows Native", 4, StartPhaseCount, "Virtual pads", "START", $"Creating {devices.Length} virtual Xbox 360 controller slot(s)");
            status.Write("WINDOWS_NATIVE_RECEIVER_START", $"Starting receiver for {devices.Length} controller slot(s)");
            exitCode = await receiver.RunAsync(cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            status.Write("WINDOWS_NATIVE_RECEIVER_CRASHED", ex.Message);
            AppDiagnosticsLogger.Record("WINDOWS_NATIVE_RECEIVER_CRASHED", ("error", ex.ToString()));
            exitCode = 1;
        }
        finally
        {
            cloakGuardCancellation.Cancel();
            try
            {
                await cloakGuard.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cloakGuardCancellation.IsCancellationRequested)
            {
            }
            inputRestored = await RestorePhysicalInputSafelyAsync(hidHide, status).ConfigureAwait(false);
        }

        var finalExitCode = exitCode == 0 && inputRestored ? 0 : 1;
        status.WritePhase(
            "Windows Native",
            5,
            StartPhaseCount,
            "Shutdown",
            finalExitCode == 0 ? "OK" : "FAIL",
            $"Receiver exit={exitCode}; physical input restored={inputRestored}");
        status.Write(
            "WINDOWS_NATIVE_EXITED",
            $"Windows Native receiver exited with code {finalExitCode}; receiver={exitCode} physicalInputRestored={inputRestored}");
        return finalExitCode;
    }

    private async Task MaintainCloakAsync(
        HidHideManager hidHide,
        StatusWriter status,
        CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(CloakGuardInterval, cancellationToken).ConfigureAwait(false);
            await EnsureActiveCloakAsync(hidHide, status, cancellationToken).ConfigureAwait(false);
        }
    }

    private async Task EnsureActiveCloakAsync(
        HidHideManager hidHide,
        StatusWriter status,
        CancellationToken cancellationToken)
    {
        CommandResult state;
        try
        {
            state = await hidHide.GetCloakStateAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            status.Write("WINDOWS_NATIVE_HIDHIDE_GUARD_WARN", "Could not read HidHide cloak state: " + ex.Message);
            return;
        }

        if (state.ExitCode == 0 && HidHideManager.TryParseCloakState(state.Output, out var enabled) && enabled)
        {
            return;
        }

        status.Write(
            "WINDOWS_NATIVE_HIDHIDE_GUARD_REPAIR",
            $"HidHide cloak was not enabled; restoring physical-controller isolation (stateExit={state.ExitCode})");
        CommandResult repair;
        try
        {
            repair = await hidHide.EnableCloakAsync(
                elevated: !IsAdministrator(),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            status.Write("WINDOWS_NATIVE_HIDHIDE_GUARD_FAILED", "Could not restore HidHide cloak: " + ex.Message);
            return;
        }

        status.Write(
            repair.ExitCode == 0 ? "WINDOWS_NATIVE_HIDHIDE_GUARD_OK" : "WINDOWS_NATIVE_HIDHIDE_GUARD_FAILED",
            repair.ExitCode == 0
                ? "HidHide cloak restored; games can only see the virtual Xbox controller(s)"
                : $"HidHide cloak restore failed exit={repair.ExitCode} output={Shorten(FirstNonEmpty(repair.Output, repair.Error, "none"), 260)}");
    }

    public async Task<int> StopAsync()
    {
        var status = new StatusWriter(_paths, "windows-native.log");
        using var stopLock = TryAcquireNamedMutex(
            @"Local\StadiaX.WindowsNativeStop",
            TimeSpan.Zero,
            status,
            "WINDOWS_NATIVE_STOP_LOCK");
        if (stopLock is null)
        {
            status.Write("WINDOWS_NATIVE_STOP_BUSY", "Another Windows Native stop request is already in progress");
            status.WritePhase("Windows Native", 5, StartPhaseCount, "Shutdown", "WAIT", "Another stop request is already in progress");
            return 2;
        }

        status.WritePhase("Windows Native", 5, StartPhaseCount, "Shutdown", "START", "Stop requested");
        status.Write("WINDOWS_NATIVE_STOP_REQUESTED", "Windows Native stop requested");
        var stopSignaled = SignalStop(status);
        ClearControllerState(status, "STOP");
        status.Write(
            stopSignaled ? "WINDOWS_NATIVE_STOP_SIGNAL" : "WINDOWS_NATIVE_STOP_SIGNAL_FALLBACK",
            stopSignaled ? "Stop signal written; waiting for receiver shutdown" : "Stop signal could not be written; termination fallback may be required");
        var stopped = await WaitForReceiverStopAsync(status).ConfigureAwait(false);
        if (!stopped)
        {
            stopped = await TerminateReceiverIfActiveAsync(status).ConfigureAwait(false);
        }

        ClearControllerState(status, "STOP_FINAL");
        status.Write(
            stopped ? "WINDOWS_NATIVE_STOP_CONFIRMED" : "WINDOWS_NATIVE_STOP_WAIT_TIMEOUT",
            stopped ? "No active Windows Native receiver remains after stop signal" : "Receiver still appears active after termination attempt");
        var inputRestored = await RestorePhysicalInputSafelyAsync(new HidHideManager(_paths, _runner), status).ConfigureAwait(false);
        var stopCompleted = stopped && inputRestored;
        status.WritePhase(
            "Windows Native",
            5,
            StartPhaseCount,
            "Shutdown",
            stopCompleted ? "OK" : "WARN",
            $"Stop signal written={stopSignaled}; receiver stopped={stopped}; physical input restored={inputRestored}");
        return stopCompleted ? 0 : 1;
    }

    public async Task<int> RepairAsync()
    {
        AppDiagnosticsLogger.Record(
            "WINDOWS_NATIVE_REPAIR_STARTED",
            ("pid", Environment.ProcessId.ToString()));

        var stopResult = await StopAsync().ConfigureAwait(false);
        if (stopResult != 0 &&
            WindowsNativeRuntime.TryGetActiveReceiver(_paths, out var activePid, out var activeSlots))
        {
            AppDiagnosticsLogger.Record(
                "WINDOWS_NATIVE_REPAIR_STOP_FAILED",
                ("receiverPid", activePid.ToString()),
                ("activeSlots", activeSlots.ToString()));
            return 1;
        }

        var status = new StatusWriter(_paths, "windows-native.log");
        var service = await _runner.RunAsync(
            "sc.exe",
            new[] { "start", "bthserv" },
            _paths.Root,
            15000).ConfigureAwait(false);
        status.Write(
            "WINDOWS_NATIVE_REPAIR_BLUETOOTH_SERVICE",
            $"Bluetooth Support Service start exit={service.ExitCode} result={Shorten(FirstNonEmpty(service.Output, service.Error, "already running"), 220)}");

        IReadOnlyList<WindowsNativeHidDevice> devices = Array.Empty<WindowsNativeHidDevice>();
        try
        {
            devices = await new WindowsNativeHidScanner(new HidHideManager(_paths, _runner))
                .FindStadiaControllerInventoryAsync()
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            status.Write(
                "WINDOWS_NATIVE_REPAIR_SCAN_WARN",
                "Could not inspect Stadia PnP devices before repair: " + ex.Message);
        }

        var restarted = 0;
        foreach (var instancePath in devices
                     .Select(device => device.DeviceInstancePath)
                     .Where(path => !string.IsNullOrWhiteSpace(path))
                     .Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var result = await _runner.RunAsync(
                "pnputil.exe",
                new[] { "/restart-device", instancePath },
                _paths.Root,
                30000).ConfigureAwait(false);
            if (result.ExitCode == 0)
            {
                restarted++;
            }
            status.Write(
                result.ExitCode == 0
                    ? "WINDOWS_NATIVE_REPAIR_DEVICE_OK"
                    : "WINDOWS_NATIVE_REPAIR_DEVICE_WARN",
                $"PnP restart exit={result.ExitCode} device={instancePath} result={Shorten(FirstNonEmpty(result.Output, result.Error, "none"), 220)}");
        }

        var scan = await _runner.RunAsync(
            "pnputil.exe",
            new[] { "/scan-devices" },
            _paths.Root,
            30000).ConfigureAwait(false);
        status.Write(
            "WINDOWS_NATIVE_REPAIR_RESCAN",
            $"PnP rescan exit={scan.ExitCode} restarted={restarted}/{devices.Count}");
        AppDiagnosticsLogger.Record(
            "WINDOWS_NATIVE_REPAIR_RESTARTING",
            ("devicesFound", devices.Count.ToString()),
            ("devicesRestarted", restarted.ToString()),
            ("pnpScanExit", scan.ExitCode.ToString()));

        await Task.Delay(TimeSpan.FromMilliseconds(900)).ConfigureAwait(false);
        return await StartAsync().ConfigureAwait(false);
    }

    public async Task<int> RestartAsync()
    {
        AppDiagnosticsLogger.Record(
            "WINDOWS_NATIVE_RESTART_STARTED",
            ("pid", Environment.ProcessId.ToString()));
        var stopResult = await StopAsync().ConfigureAwait(false);
        if (stopResult != 0 &&
            WindowsNativeRuntime.TryGetActiveReceiver(_paths, out var activePid, out var activeSlots))
        {
            AppDiagnosticsLogger.Record(
                "WINDOWS_NATIVE_RESTART_STOP_FAILED",
                ("receiverPid", activePid.ToString()),
                ("activeSlots", activeSlots.ToString()));
            return 1;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(350)).ConfigureAwait(false);
        return await StartAsync().ConfigureAwait(false);
    }

    private static bool ReportStartCancelled(
        CancellationToken cancellationToken,
        StatusWriter status,
        int phase,
        string phaseName)
    {
        if (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }

        status.Write("WINDOWS_NATIVE_START_CANCELLED", $"Stop requested during {phaseName}");
        status.WritePhase("Windows Native", phase, StartPhaseCount, phaseName, "WAIT", "Start cancelled by Stop request");
        return true;
    }
    private static void ReportAlreadyRunning(StatusWriter status, int pid, int controllers)
    {
        status.Write("WINDOWS_NATIVE_ALREADY_RUNNING", $"Windows Native receiver is already running pid={pid} controllers={controllers}");
        status.Write("WINDOWS_NATIVE_READY", $"Windows Native input already running for {controllers} controller(s)");
        status.WritePhase("Windows Native", 5, StartPhaseCount, "Input streaming", "OK", $"Receiver already active pid={pid}");
        status.Write("WINDOWS_NATIVE_INPUT_READY", $"Input streaming already active for {controllers} controller(s)");
    }

    private async Task<bool> StopActiveReceiverForCapacityChangeAsync(
        StatusWriter status,
        int pid,
        int activeControllers,
        int requestedControllers)
    {
        status.Write(
            "WINDOWS_NATIVE_CAPACITY_RESTART_REQUESTED",
            $"Additional controller detected; restarting receiver pid={pid} slots={activeControllers}->{requestedControllers}");

        Process? process = null;
        try
        {
            process = Process.GetProcessById(pid);
        }
        catch (Exception ex)
        {
            status.Write("WINDOWS_NATIVE_CAPACITY_PROCESS_WARN", $"Could not open receiver pid={pid}: {ex.Message}");
        }

        if (!SignalStop(status))
        {
            process?.Dispose();
            status.Write("WINDOWS_NATIVE_CAPACITY_RESTART_FAILED", "Could not signal the active receiver to stop");
            return false;
        }

        try
        {
            if (process is not null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            else
            {
                for (var attempt = 0; attempt < 60; attempt++)
                {
                    if (!WindowsNativeRuntime.TryGetActiveReceiver(_paths, out _, out _))
                    {
                        await Task.Delay(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
                        break;
                    }

                    await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            status.Write("WINDOWS_NATIVE_CAPACITY_RESTART_TIMEOUT", $"Receiver pid={pid} did not stop within 15 seconds");
            return false;
        }
        catch (Exception ex)
        {
            status.Write("WINDOWS_NATIVE_CAPACITY_RESTART_FAILED", $"Receiver pid={pid} stop failed: {ex.Message}");
            return false;
        }
        finally
        {
            process?.Dispose();
        }

        if (WindowsNativeRuntime.TryGetActiveReceiver(_paths, out var remainingPid, out var remainingControllers))
        {
            status.Write(
                "WINDOWS_NATIVE_CAPACITY_RESTART_FAILED",
                $"Receiver still active pid={remainingPid} controllers={remainingControllers}");
            return false;
        }

        WindowsNativeRuntime.ClearReadyMarker(_paths);
        ClearControllerState(status, "CAPACITY_RESTART");
        status.Write(
            "WINDOWS_NATIVE_CAPACITY_RESTART_READY",
            $"Previous receiver stopped; preparing {requestedControllers} controller slot(s)");
        return true;
    }

    private async Task<bool> EnsureHidHideAsync(
        HidHideManager hidHide,
        StatusWriter status,
        CancellationToken cancellationToken)
    {
        status.WritePhase("Windows Native", 1, StartPhaseCount, "HidHide", "START", "Checking HidHide CLI");
        if (hidHide.IsInstalled)
        {
            status.Write("WINDOWS_NATIVE_HIDHIDE_OK", "HidHide is installed: " + await hidHide.GetVersionAsync().ConfigureAwait(false));
            status.WritePhase("Windows Native", 1, StartPhaseCount, "HidHide", "OK", "HidHide is installed");
            return true;
        }

        status.Write("WINDOWS_NATIVE_HIDHIDE_INSTALL", "HidHide missing; trying bundled signed setup");
        status.WritePhase("Windows Native", 1, StartPhaseCount, "HidHide", "INSTALL", "Installing bundled HidHide dependency");
        var bundledInstall = await TryInstallBundledDependencyAsync(
            "HidHide_1.5.230_x64.exe",
            "F4BBBCB82E6258641B887C74BC81C4C5F66E4AA811808DFC304347687B7605F6",
            status,
            cancellationToken).ConfigureAwait(false);
        if (bundledInstall is null && await EnsureWingetAsync(status, cancellationToken).ConfigureAwait(false))
        {
            bundledInstall = await _runner.RunAsync(
                "winget",
                new[] { "install", "-e", "--id", "Nefarius.HidHide", "--accept-package-agreements", "--accept-source-agreements" },
                _paths.Root,
                180000,
                createNoWindow: false,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        status.Write("WINDOWS_NATIVE_HIDHIDE_INSTALL_RESULT", bundledInstall is null
            ? "No bundled setup or winget fallback was available"
            : $"exit={bundledInstall.ExitCode} output={Shorten(FirstNonEmpty(bundledInstall.Output, bundledInstall.Error, "none"), 260)}");

        if (hidHide.IsInstalled)
        {
            status.Write("WINDOWS_NATIVE_HIDHIDE_OK", "HidHide installed");
            status.WritePhase("Windows Native", 1, StartPhaseCount, "HidHide", "OK", "HidHide installed");
            return true;
        }

        status.Write("WINDOWS_NATIVE_NOT_READY", "HidHide is required to prevent duplicate physical controller input");
        status.WritePhase("Windows Native", 1, StartPhaseCount, "HidHide", "FAIL", "HidHide is still missing after install attempt");
        return false;
    }

    private async Task<bool> EnsureViiperAsync(
        StatusWriter status,
        CancellationToken cancellationToken)
    {
        status.WritePhase("Windows Native", 1, StartPhaseCount, "VIIPER", "START", "Checking VIIPER runtime and usbip-win2 driver");
        var binaryPath = ViiperRuntime.ResolveBinaryPath(_paths);
        if (!File.Exists(binaryPath))
        {
            status.Write("WINDOWS_NATIVE_VIIPER_MISSING", "VIIPER runtime is missing: " + binaryPath);
            status.WritePhase("Windows Native", 1, StartPhaseCount, "VIIPER", "FAIL", "VIIPER runtime is missing; reinstall or repair Stadia X");
            return false;
        }

        await using (var stream = File.OpenRead(binaryPath))
        {
            const string expectedViiperSha256 = "1868D682F4CC6D62349BBCCBF0727B05D3EB6E22027AC34F0F1D9B1DE56F2DDC";
            var actualHash = Convert.ToHexString(
                await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
            if (!actualHash.Equals(expectedViiperSha256, StringComparison.OrdinalIgnoreCase))
            {
                status.Write("WINDOWS_NATIVE_VIIPER_INVALID", "VIIPER runtime failed SHA-256 verification");
                status.WritePhase("Windows Native", 1, StartPhaseCount, "VIIPER", "FAIL", "VIIPER runtime integrity check failed");
                return false;
            }
        }

        if (IsUsbipDriverReady())
        {
            status.Write(
                "WINDOWS_NATIVE_VIIPER_OK",
                $"VIIPER 0.7.0 runtime verified; usbip-win2 {UsbipDriverVersion()} is installed");
            status.WritePhase("Windows Native", 1, StartPhaseCount, "VIIPER", "OK", "VIIPER and usbip-win2 are ready");
            return true;
        }

        status.Write("WINDOWS_NATIVE_USBIP_INSTALL", "usbip-win2 is missing or outdated; installing the bundled signed driver");
        status.WritePhase("Windows Native", 1, StartPhaseCount, "usbip-win2", "INSTALL", "Installing the virtual USB controller driver");
        var bundledInstall = await TryInstallBundledDependencyAsync(
            "USBip-0.9.7.8-x64.exe",
            "44451FE06F4186125C2A5ECD25B099C5560A61A60B1E56F5A0758E77A60AFA44",
            status,
            cancellationToken,
            new[] { "/S" }).ConfigureAwait(false);
        status.Write(
            "WINDOWS_NATIVE_USBIP_INSTALL_RESULT",
            bundledInstall is null
                ? "The bundled usbip-win2 setup was not found"
                : $"exit={bundledInstall.ExitCode} output={Shorten(FirstNonEmpty(bundledInstall.Output, bundledInstall.Error, "none"), 260)}");

        if (bundledInstall is null || bundledInstall.ExitCode is not (0 or 1641 or 3010))
        {
            status.Write("WINDOWS_NATIVE_NOT_READY", "usbip-win2 could not be installed automatically");
            status.WritePhase("Windows Native", 1, StartPhaseCount, "usbip-win2", "FAIL", "usbip-win2 installation failed");
            return false;
        }

        status.Write(
            "RESTART_REQUIRED",
            "usbip-win2 was installed or updated. Restart Windows once so the virtual USB host controller is fully registered.");
        status.WritePhase("Windows Native", 1, StartPhaseCount, "usbip-win2", "WAIT", "Restart Windows once, then press Start again");
        return false;
    }

    private static bool IsUsbipDriverReady()
    {
        var version = UsbipDriverVersion();
        return ViiperRuntime.IsUsbipDriverInstalled &&
               !string.IsNullOrWhiteSpace(ViiperRuntime.UsbipExecutablePath) &&
               Version.TryParse(version, out var parsed) &&
               parsed >= new Version(0, 9, 7, 8);
    }

    private static string UsbipDriverVersion()
    {
        return ViiperRuntime.UsbipInstalledVersion ?? "unknown";
    }

    private async Task<bool> EnsureWingetAsync(
        StatusWriter status,
        CancellationToken cancellationToken)
    {
        if (await _runner.CommandExistsAsync("winget", _paths.Root, cancellationToken).ConfigureAwait(false))
        {
            return true;
        }

        status.Write("WINDOWS_NATIVE_WINGET_MISSING", "winget was not found; automatic driver installation is unavailable");
        return false;
    }

    private async Task<CommandResult?> TryInstallBundledDependencyAsync(
        string fileName,
        string expectedSha256,
        StatusWriter status,
        CancellationToken cancellationToken,
        IReadOnlyList<string>? arguments = null)
    {
        var setupPath = new[]
            {
                Path.Combine(_paths.Root, "dependencies", fileName),
                Path.Combine(AppContext.BaseDirectory, "dependencies", fileName)
            }
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(File.Exists);
        if (setupPath is null)
        {
            status.Write("WINDOWS_NATIVE_BUNDLED_DEPENDENCY_MISSING", fileName + " was not found; checking fallback installer sources");
            return null;
        }

        await using var stream = File.OpenRead(setupPath);
        var actualHash = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false));
        if (!actualHash.Equals(expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            status.Write("WINDOWS_NATIVE_BUNDLED_DEPENDENCY_INVALID", $"{fileName} failed SHA-256 verification");
            return new CommandResult(-1, "", "Bundled dependency checksum verification failed.");
        }

        status.Write("WINDOWS_NATIVE_BUNDLED_DEPENDENCY_VERIFIED", $"{fileName} passed SHA-256 verification");
        return await _runner.RunAsync(
            setupPath,
            arguments ?? new[] { "/quiet", "/norestart" },
            _paths.Root,
            300000,
            createNoWindow: false,
            cancellationToken: cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteProbeAsync(WindowsNativeHidScanner scanner)
    {
        try
        {
            var report = await scanner.CreateProbeReportAsync(TimeSpan.FromSeconds(3)).ConfigureAwait(false);
            await File.WriteAllTextAsync(Path.Combine(_paths.LogDirectory, "windows-native-probe.txt"), report).ConfigureAwait(false);
        }
        catch
        {
            // Probe output is helpful, but startup status should remain the source of truth.
        }
    }

    private static async Task<WindowsNativeHidScanResult> TryAutomaticBluetoothPairingAsync(
        WindowsNativeHidScanner scanner,
        StatusWriter status,
        CancellationToken cancellationToken)
    {
        status.Write("WINDOWS_NATIVE_BLUETOOTH_SEARCH_START", "No Stadia HID is visible; starting automatic Windows Bluetooth discovery");
        status.WritePhase(
            "Windows Native",
            2,
            StartPhaseCount,
            "Bluetooth discovery",
            "START",
            "Searching for devices whose name starts with Stadia");

        var pairingService = new WindowsStadiaBluetoothPairingService();
        var pairing = await pairingService.DiscoverAndPairAsync(
            MaxControllers,
            progress =>
            {
                status.Write(
                    "WINDOWS_NATIVE_BLUETOOTH_SEARCH_PROGRESS",
                    $"stage={progress.Stage} percent={progress.Percent} detail={progress.Detail}");
                var state = progress.Stage.Equals("Pairing", StringComparison.OrdinalIgnoreCase)
                    ? "INSTALL"
                    : progress.Stage.Equals("Complete", StringComparison.OrdinalIgnoreCase)
                        ? "WAIT"
                        : "START";
                status.WritePhase(
                    "Windows Native",
                    2,
                    StartPhaseCount,
                    progress.Stage.Equals("Pairing", StringComparison.OrdinalIgnoreCase)
                        ? "Bluetooth pairing"
                        : "Bluetooth discovery",
                    state,
                    progress.Detail);
            },
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (!pairing.BluetoothAvailable)
        {
            status.Write(
                "WINDOWS_NATIVE_BLUETOOTH_RADIO_MISSING",
                $"Windows did not expose an available Bluetooth radio; error={pairing.DiscoveryError}");
            return await scanner.ScanStadiaControllersAsync().ConfigureAwait(false);
        }

        if (pairing.Devices.Count == 0)
        {
            status.Write(
                "WINDOWS_NATIVE_BLUETOOTH_NOT_FOUND",
                $"Bluetooth discovery completed without a Stadia-prefixed device; error={pairing.DiscoveryError}");
            return await scanner.ScanStadiaControllersAsync().ConfigureAwait(false);
        }

        status.Write(
            "WINDOWS_NATIVE_BLUETOOTH_FOUND",
            $"Found {pairing.Devices.Count} Stadia Bluetooth candidate(s): " +
            string.Join(", ", pairing.Devices.Select(device => $"{device.Name} {device.Address}")));

        foreach (var attempt in pairing.Attempts)
        {
            var code = attempt.Outcome switch
            {
                StadiaBluetoothPairingOutcome.Paired => "WINDOWS_NATIVE_BLUETOOTH_PAIRING_OK",
                StadiaBluetoothPairingOutcome.AlreadyPaired => "WINDOWS_NATIVE_BLUETOOTH_ALREADY_PAIRED",
                StadiaBluetoothPairingOutcome.Cancelled => "WINDOWS_NATIVE_BLUETOOTH_PAIRING_CANCELLED",
                _ => "WINDOWS_NATIVE_BLUETOOTH_PAIRING_FAILED"
            };
            status.Write(
                code,
                $"{attempt.Device.Name} {attempt.Device.Address}: {attempt.Detail}; error={attempt.ErrorCode}");
        }

        if (!pairing.HasUsableDevice)
        {
            return await scanner.ScanStadiaControllersAsync().ConfigureAwait(false);
        }

        status.Write(
            "WINDOWS_NATIVE_BLUETOOTH_HID_WAIT",
            $"Bluetooth pairing is ready; waiting for Windows to expose up to {pairing.Devices.Count} Stadia HID device(s)");
        status.WritePhase(
            "Windows Native",
            2,
            StartPhaseCount,
            "HID activation",
            "WAIT",
            "Waiting for the paired controller to appear as a Windows HID device");

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        var bestScan = await scanner.ScanStadiaControllersAsync().ConfigureAwait(false);
        var unchangedPasses = 0;
        while (DateTimeOffset.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (bestScan.Devices.Count >= pairing.Devices.Count)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(1500), cancellationToken).ConfigureAwait(false);
            var current = await scanner.ScanStadiaControllersAsync().ConfigureAwait(false);
            if (current.Devices.Count > bestScan.Devices.Count)
            {
                bestScan = current;
                unchangedPasses = 0;
            }
            else if (bestScan.Devices.Count > 0)
            {
                unchangedPasses++;
                if (unchangedPasses >= 2)
                {
                    break;
                }
            }
        }

        status.Write(
            bestScan.Devices.Count > 0
                ? "WINDOWS_NATIVE_BLUETOOTH_HID_READY"
                : "WINDOWS_NATIVE_BLUETOOTH_HID_TIMEOUT",
            bestScan.Devices.Count > 0
                ? $"Windows exposed {bestScan.Devices.Count} Stadia HID device(s) after Bluetooth pairing"
                : "Bluetooth pairing finished, but no Stadia HID device appeared within 15 seconds");
        return bestScan;
    }

    private System.Threading.Timer StartStopWatcher(CancellationTokenSource cancellation)
    {
        return new System.Threading.Timer(_ =>
        {
            try
            {
                if (StopSignalIsActive())
                {
                    TryCancel(cancellation);
                }
            }
            catch (Exception ex)
            {
                AppDiagnosticsLogger.Record("WINDOWS_NATIVE_STOP_WATCHER_WARN", ("error", ex.Message));
                TryCancel(cancellation);
            }
        }, null, TimeSpan.FromMilliseconds(250), TimeSpan.FromMilliseconds(500));
    }

    private static void TryCancel(CancellationTokenSource cancellation)
    {
        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static IDisposable? TryAcquireNamedMutex(
        string name,
        TimeSpan timeout,
        StatusWriter status,
        string eventPrefix)
    {
        Mutex? mutex = null;
        try
        {
            mutex = new Mutex(false, name);
            var acquired = false;
            try
            {
                acquired = mutex.WaitOne(timeout);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                mutex.Dispose();
                status.Write(eventPrefix + "_BUSY", $"Timed out waiting for {name}");
                return null;
            }

            status.Write(eventPrefix + "_ACQUIRED", $"pid={Environment.ProcessId}");
            return new MutexLock(mutex);
        }
        catch (Exception ex)
        {
            mutex?.Dispose();
            status.Write(eventPrefix + "_FAILED", ex.Message);
            AppDiagnosticsLogger.Record(eventPrefix + "_FAILED", ("error", ex.Message));
            return null;
        }
    }
    private bool SignalStop(StatusWriter? status = null)
    {
        try
        {
            Directory.CreateDirectory(_paths.LogDirectory);
            File.WriteAllText(StopSignalPath(), DateTimeOffset.Now.ToString("O") + Environment.NewLine);
            return true;
        }
        catch (Exception ex)
        {
            status?.Write("WINDOWS_NATIVE_STOP_SIGNAL_WARN", "Could not write windows-native.stop: " + ex.Message);
            AppDiagnosticsLogger.Record("WINDOWS_NATIVE_STOP_SIGNAL_WRITE_WARN", ("error", ex.Message));
            return false;
        }
    }

    private bool StopSignalIsActive()
    {
        var path = StopSignalPath();
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            var text = File.ReadLines(path).FirstOrDefault()?.Trim();
            var timestamp = DateTimeOffset.TryParse(text, out var parsed)
                ? parsed
                : new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
            var age = DateTimeOffset.UtcNow - timestamp.ToUniversalTime();
            if (age <= StopSignalMaxAge)
            {
                return true;
            }

            File.Delete(path);
            AppDiagnosticsLogger.Record("WINDOWS_NATIVE_STOP_SIGNAL_STALE", ("ageSeconds", ((int)age.TotalSeconds).ToString()));
            return false;
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Record("WINDOWS_NATIVE_STOP_SIGNAL_READ_WARN", ("error", ex.Message));
            return true;
        }
    }

    private void ClearControllerState(StatusWriter status, string phase)
    {
        var cleanup = WindowsNativeRuntime.ClearControllerStateFiles(_paths);
        foreach (var file in cleanup.Removed)
        {
            status.Write("WINDOWS_NATIVE_CONTROLLER_STATE_CLEARED", $"{phase}: removed {file} from previous session");
        }

        foreach (var warning in cleanup.Warnings)
        {
            status.Write("WINDOWS_NATIVE_CONTROLLER_STATE_CLEAR_WARN", $"{phase}: could not remove {warning}");
        }
    }

    private async Task<bool> WaitForReceiverStopAsync(StatusWriter status)
    {
        var loggedWait = false;
        for (var attempt = 0; attempt < 40; attempt++)
        {
            var receiverActive = WindowsNativeRuntime.TryGetActiveReceiver(_paths, out var pid, out var controllers);
            var startInProgress = File.Exists(StartLockPath());
            if (!receiverActive && !startInProgress)
            {
                return true;
            }

            if (!loggedWait)
            {
                var detail = receiverActive
                    ? $"receiver pid={pid} controllers={controllers}"
                    : "startup process";
                status.Write("WINDOWS_NATIVE_STOP_WAITING", $"Waiting for {detail}");
                loggedWait = true;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250)).ConfigureAwait(false);
        }

        return !WindowsNativeRuntime.TryGetActiveReceiver(_paths, out _, out _) &&
               !File.Exists(StartLockPath());
    }

    private async Task<bool> TerminateReceiverIfActiveAsync(StatusWriter status)
    {
        if (!WindowsNativeRuntime.TryOpenActiveReceiverProcess(_paths, out var process, out var pid, out var controllers) || process is null)
        {
            status.Write("WINDOWS_NATIVE_STOP_TERMINATE_SKIPPED", "No validated active Windows Native receiver process found");
            return !WindowsNativeRuntime.TryGetActiveReceiver(_paths, out _, out _) &&
                   !File.Exists(StartLockPath());
        }

        using (process)
        {
            status.Write("WINDOWS_NATIVE_STOP_TERMINATE_START", $"Terminating hidden receiver pid={pid} controllers={controllers}");
            try
            {
                process.Kill(entireProcessTree: true);
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    status.Write("WINDOWS_NATIVE_STOP_TERMINATE_TIMEOUT", $"Receiver pid={pid} did not exit within timeout");
                    return false;
                }

                WindowsNativeRuntime.ClearReadyMarker(_paths);
                status.Write("WINDOWS_NATIVE_STOP_TERMINATE_OK", $"Hidden receiver pid={pid} was terminated");
                return true;
            }
            catch (Exception ex)
            {
                status.Write("WINDOWS_NATIVE_STOP_TERMINATE_WARN", $"Could not terminate receiver pid={pid}: {ex.Message}");
                return false;
            }
        }
    }

    private async Task<bool> RestorePhysicalInputSafelyAsync(HidHideManager hidHide, StatusWriter status)
    {
        using var restoreLock = TryAcquireNamedMutex(
            @"Local\StadiaX.HidHideRestore",
            TimeSpan.FromSeconds(15),
            status,
            "WINDOWS_NATIVE_HIDHIDE_RESTORE_LOCK");
        if (restoreLock is null)
        {
            status.Write("WINDOWS_NATIVE_HIDHIDE_RESTORE_WARN", "Another physical-input restore did not finish within 15 seconds");
            return false;
        }

        try
        {
            return await RestorePhysicalInputAsync(hidHide, status).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            status.Write("WINDOWS_NATIVE_HIDHIDE_RESTORE_WARN", "Physical input restore failed unexpectedly: " + ex.Message);
            status.WritePhase("Windows Native", 5, StartPhaseCount, "Input restore", "WARN", "Could not confirm HidHide cloak restore");
            return false;
        }
    }

    private async Task RollbackPartialHidHideConfigurationAsync(HidHideManager hidHide, StatusWriter status)
    {
        status.Write("WINDOWS_NATIVE_HIDHIDE_ROLLBACK_START", "Disabling the HidHide cloak after a partial input-isolation failure");
        try
        {
            var rollback = await hidHide.DisableCloakAsync(elevated: !IsAdministrator()).ConfigureAwait(false);
            status.Write(
                rollback.ExitCode == 0 ? "WINDOWS_NATIVE_HIDHIDE_ROLLBACK_OK" : "WINDOWS_NATIVE_HIDHIDE_ROLLBACK_WARN",
                $"exit={rollback.ExitCode} output={Shorten(FirstNonEmpty(rollback.Output, rollback.Error, "none"), 260)}");
        }
        catch (Exception ex)
        {
            status.Write("WINDOWS_NATIVE_HIDHIDE_ROLLBACK_WARN", "Unexpected HidHide rollback failure: " + ex.Message);
            AppDiagnosticsLogger.Record("WINDOWS_NATIVE_HIDHIDE_ROLLBACK_FAILED", ("error", ex.Message));
        }
    }

    private async Task<bool> RestorePhysicalInputAsync(HidHideManager hidHide, StatusWriter status)
    {
        if (!hidHide.IsInstalled)
        {
            status.Write("WINDOWS_NATIVE_HIDHIDE_RESTORE_SKIPPED", "HidHide is not installed; no cloak to disable");
            return true;
        }

        status.WritePhase("Windows Native", 5, StartPhaseCount, "Input restore", "START", "Disabling HidHide cloak without prompting for elevation");
        var restore = await hidHide.DisableCloakAsync(elevated: !IsAdministrator()).ConfigureAwait(false);
        status.Write("WINDOWS_NATIVE_HIDHIDE_RESTORE_RESULT", $"exit={restore.ExitCode} output={Shorten(FirstNonEmpty(restore.Output, restore.Error, "none"), 260)}");
        status.WritePhase(
            "Windows Native",
            5,
            StartPhaseCount,
            "Input restore",
            restore.ExitCode == 0 ? "OK" : "WARN",
            restore.ExitCode == 0 ? "Physical Stadia input restored" : "Could not confirm HidHide cloak restore");
        return restore.ExitCode == 0;
    }

    private bool ClearStopSignal(StatusWriter status, DateTimeOffset startRequestedAt)
    {
        var path = StopSignalPath();
        try
        {
            if (File.Exists(path))
            {
                var text = File.ReadLines(path).FirstOrDefault()?.Trim();
                var timestamp = DateTimeOffset.TryParse(text, out var parsed)
                    ? parsed.ToUniversalTime()
                    : new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero);
                if (timestamp >= startRequestedAt)
                {
                    status.Write("WINDOWS_NATIVE_STOP_SIGNAL_PENDING", "Retained Stop request received during startup");
                    return true;
                }

                File.Delete(path);
                status.Write("WINDOWS_NATIVE_STOP_SIGNAL_CLEARED", "Removed windows-native.stop from a previous session");
            }

            return true;
        }
        catch (Exception ex)
        {
            status.Write("WINDOWS_NATIVE_STOP_SIGNAL_CLEAR_WARN", "Could not remove windows-native.stop: " + ex.Message);
            AppDiagnosticsLogger.Record("WINDOWS_NATIVE_STOP_SIGNAL_CLEAR_FAILED", ("error", ex.Message));
            return false;
        }
    }

    private IDisposable? TryAcquireStartLock(StatusWriter status)
    {
        try
        {
            Directory.CreateDirectory(_paths.LogDirectory);
        }
        catch (Exception ex)
        {
            status.Write("WINDOWS_NATIVE_START_LOCK_FAILED", "Could not prepare the start lock directory: " + ex.Message);
            AppDiagnosticsLogger.Record("WINDOWS_NATIVE_START_LOCK_DIRECTORY_FAILED", ("error", ex.Message));
            return null;
        }

        var path = StartLockPath();
        if (File.Exists(path))
        {
            TimeSpan age;
            try
            {
                age = DateTimeOffset.UtcNow - File.GetLastWriteTimeUtc(path);
            }
            catch (Exception ex)
            {
                status.Write("WINDOWS_NATIVE_START_LOCK_FAILED", "Could not inspect the existing start lock: " + ex.Message);
                AppDiagnosticsLogger.Record("WINDOWS_NATIVE_START_LOCK_INSPECT_FAILED", ("path", path), ("error", ex.Message));
                return null;
            }

            if (age <= StartLockMaxAge)
            {
                status.Write("WINDOWS_NATIVE_START_LOCK_BUSY", $"Existing start lock ageSeconds={(int)age.TotalSeconds}");
                return null;
            }

            try
            {
                File.Delete(path);
                status.Write("WINDOWS_NATIVE_START_LOCK_STALE", $"Removed stale start lock ageSeconds={(int)age.TotalSeconds}");
            }
            catch (Exception ex)
            {
                status.Write("WINDOWS_NATIVE_START_LOCK_FAILED", "Could not remove stale start lock: " + ex.Message);
                return null;
            }
        }

        FileStream? stream = null;
        try
        {
            stream = new FileStream(
                path,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.DeleteOnClose);
            using var writer = new StreamWriter(stream, Encoding.UTF8, 1024, leaveOpen: true);
            writer.WriteLine($"{DateTimeOffset.Now:O}|pid={Environment.ProcessId}");
            writer.Flush();
            stream.Flush();
            status.Write("WINDOWS_NATIVE_START_LOCK_ACQUIRED", $"pid={Environment.ProcessId}");
            return new FileLock(stream);
        }
        catch (Exception ex)
        {
            stream?.Dispose();
            status.Write("WINDOWS_NATIVE_START_LOCK_BUSY", "Could not acquire start lock: " + ex.Message);
            AppDiagnosticsLogger.Record("WINDOWS_NATIVE_START_LOCK_ACQUIRE_FAILED", ("path", path), ("error", ex.Message));
            return null;
        }
    }

    private string StopSignalPath()
    {
        return Path.Combine(_paths.LogDirectory, "windows-native.stop");
    }

    private string StartLockPath()
    {
        return Path.Combine(_paths.LogDirectory, "windows-native.start.lock");
    }

    private string ResolveCurrentAppPath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) && File.Exists(processPath))
        {
            return processPath;
        }

        if (File.Exists(_paths.AppExecutable))
        {
            return _paths.AppExecutable;
        }

        throw new InvalidOperationException("Could not resolve the Stadia X executable path for HidHide.");
    }

    private static bool IsAdministrator()
    {
        using var identity = WindowsIdentity.GetCurrent();
        var principal = new WindowsPrincipal(identity);
        return principal.IsInRole(WindowsBuiltInRole.Administrator);
    }

    private static string FirstNonEmpty(params string[] values)
    {
        return values.FirstOrDefault(value => !string.IsNullOrWhiteSpace(value)) ?? "";
    }

    private static string DeviceName(WindowsNativeHidDevice device)
    {
        return !string.IsNullOrWhiteSpace(device.FriendlyName)
            ? device.FriendlyName
            : !string.IsNullOrWhiteSpace(device.ProductName)
                ? device.ProductName
                : "Stadia Controller";
    }

    private static string Shorten(string value, int maxLength)
    {
        value = value.ReplaceLineEndings(" ").Trim();
        return value.Length <= maxLength ? value : value[..maxLength] + "...";
    }

    private sealed class MutexLock : IDisposable
    {
        private Mutex? _mutex;

        public MutexLock(Mutex mutex)
        {
            _mutex = mutex;
        }

        public void Dispose()
        {
            var mutex = Interlocked.Exchange(ref _mutex, null);
            if (mutex is null)
            {
                return;
            }

            try { mutex.ReleaseMutex(); } catch (ApplicationException) { }
            mutex.Dispose();
        }
    }
    private sealed class FileLock : IDisposable
    {
        private readonly FileStream _stream;

        public FileLock(FileStream stream)
        {
            _stream = stream;
        }

        public void Dispose()
        {
            _stream.Dispose();
        }
    }
}
