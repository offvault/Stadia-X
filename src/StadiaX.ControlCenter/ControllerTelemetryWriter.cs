using System.Text.Json;

namespace StadiaX.ControlCenter;

internal sealed class ControllerTelemetryWriter
{
    private const int MaxControllers = 4;
    private static readonly TimeSpan WriteInterval = TimeSpan.FromMilliseconds(33);

    private readonly AppPaths _paths;
    private readonly object _lock = new();
    private readonly object _fileWriteLock = new();
    private readonly ControllerTelemetryState[] _telemetry = new ControllerTelemetryState[MaxControllers];

    private DateTimeOffset _lastWrite = DateTimeOffset.MinValue;
    private long _snapshotVersion;
    private long _publishedVersion;

    public ControllerTelemetryWriter(AppPaths paths)
    {
        _paths = paths;
    }

    public void Write(int controllerIndex, ControllerState state, ushort? submittedButtons)
    {
        WriteCore(controllerIndex, state, submittedButtons, connected: true);
    }

    public void Deactivate(int controllerIndex)
    {
        WriteCore(controllerIndex, default, null, connected: false);
    }

    public void RecordSentButtons(int controllerIndex, ushort buttons)
    {
        if (controllerIndex < 0 || controllerIndex >= MaxControllers)
        {
            return;
        }
        ControllerTelemetryState[] snapshot;
        long version;
        long tickMs;
        lock (_lock)
        {
            ref var telemetry = ref _telemetry[controllerIndex];
            if ((buttons & ~(telemetry.SentButtons ?? 0)) != 0)
            {
                telemetry.LastSentPress = buttons;
            }
            telemetry.SentButtons = buttons;
            tickMs = Environment.TickCount64;
            version = ++_snapshotVersion;
            snapshot = (ControllerTelemetryState[])_telemetry.Clone();
        }
        Publish(controllerIndex, snapshot, tickMs, version);
    }

    private void WriteCore(int controllerIndex, ControllerState state, ushort? submittedButtons, bool connected)
    {
        if (controllerIndex < 0 || controllerIndex >= MaxControllers)
        {
            return;
        }

        long tickMs;
        long version;
        ControllerTelemetryState[] snapshot;

        lock (_lock)
        {
            var now = DateTimeOffset.UtcNow;
            tickMs = Environment.TickCount64;
            ref var telemetry = ref _telemetry[controllerIndex];
            var changed = state.Buttons != telemetry.State.Buttons || submittedButtons != telemetry.SubmittedButtons;
            var newPress = (state.Buttons & ~telemetry.State.Buttons) != 0 ||
                           ((submittedButtons ?? 0) & ~(telemetry.SubmittedButtons ?? 0)) != 0;
            if (!connected)
            {
                telemetry.LastPress = null;
                telemetry.SentButtons = null;
                telemetry.LastSentPress = null;
            }
            else if (newPress)
            {
                telemetry.LastPress = new ControllerButtonTrace(state.Buttons, submittedButtons);
            }

            telemetry.State = state;
            telemetry.SubmittedButtons = submittedButtons;
            telemetry.Connected = connected;
            if (connected)
            {
                telemetry.Packets++;
                if (telemetry.FirstSeenMs == 0)
                {
                    telemetry.FirstSeenMs = tickMs;
                }

                telemetry.LastSeenMs = tickMs;
            }

            if (connected && !changed && now - _lastWrite < WriteInterval)
            {
                return;
            }

            _lastWrite = now;
            version = ++_snapshotVersion;
            snapshot = (ControllerTelemetryState[])_telemetry.Clone();
        }
        Publish(controllerIndex, snapshot, tickMs, version);
    }

    private void Publish(int controllerIndex, ControllerTelemetryState[] snapshot, long tickMs, long version)
    {
        lock (_fileWriteLock)
        {
            if (version <= _publishedVersion)
            {
                return;
            }

            Directory.CreateDirectory(_paths.LogDirectory);
            var tempPath = _paths.ControllerState + ".tmp";
            using (var stream = File.Create(tempPath))
            using (var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true }))
            {
                writer.WriteStartObject();
                writer.WriteNumber("timestamp", tickMs);
                writer.WriteNumber("active_controller", controllerIndex);
                var state = snapshot[controllerIndex].State;
                WriteButtonsJson(writer, state);
                WriteAxesJson(writer, state);
                writer.WriteStartArray("controllers");
                for (var i = 0; i < snapshot.Length; i++)
                {
                    WriteControllerJson(writer, i, snapshot[i], tickMs);
                }

                writer.WriteEndArray();
                writer.WriteEndObject();
            }

            File.Move(tempPath, _paths.ControllerState, overwrite: true);
            _publishedVersion = version;
        }
    }

    private static void WriteControllerJson(Utf8JsonWriter writer, int index, ControllerTelemetryState telemetry, long tickMs)
    {
        var ageMs = telemetry.LastSeenMs > 0 ? tickMs - telemetry.LastSeenMs : 0;
        var active = telemetry.Connected && telemetry.LastSeenMs > 0 && ageMs < 5000;
        var elapsed = telemetry.FirstSeenMs > 0 && telemetry.LastSeenMs >= telemetry.FirstSeenMs
            ? (telemetry.LastSeenMs - telemetry.FirstSeenMs) / 1000d
            : 0d;
        var pps = active && elapsed > 0 ? telemetry.Packets / elapsed : 0d;

        writer.WriteStartObject();
        writer.WriteNumber("index", index);
        writer.WriteBoolean("active", active);
        writer.WriteNumber("last_seen_ms", telemetry.LastSeenMs);
        writer.WriteNumber("last_seen_age_ms", ageMs);
        writer.WriteNumber("packets", telemetry.Packets);
        writer.WriteNumber("pps", Math.Round(pps, 2));
        WriteButtonsJson(writer, telemetry.State);
        WriteAxesJson(writer, telemetry.State);
        WriteButtonTrace(writer, new ControllerButtonTrace(telemetry.State.Buttons, telemetry.SubmittedButtons));
        if (telemetry.SentButtons is { } sent)
        {
            writer.WriteNumber("sent_buttons", sent);
        }
        if (telemetry.LastSentPress is { } sentPress)
        {
            writer.WriteNumber("last_sent_press", sentPress);
        }
        if (telemetry.LastPress is { } press)
        {
            writer.WriteStartObject("last_press");
            WriteButtonTrace(writer, press);
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static void WriteButtonTrace(Utf8JsonWriter writer, ControllerButtonTrace trace)
    {
        writer.WriteNumber("physical_buttons", trace.PhysicalButtons);
        if (trace.SubmittedButtons is { } submitted)
        {
            writer.WriteNumber("submitted_buttons", submitted);
        }
    }

    private static void WriteButtonsJson(Utf8JsonWriter writer, ControllerState state)
    {
        writer.WriteStartObject("buttons");
        foreach (var input in ControllerButtonCatalog.Inputs)
        {
            writer.WriteBoolean(input.TelemetryKey, state.Has(input.Bit));
        }
        writer.WriteEndObject();
    }

    private static void WriteAxesJson(Utf8JsonWriter writer, ControllerState state)
    {
        writer.WriteStartObject("axes");
        writer.WriteNumber("trigger_left", state.TriggerLeft);
        writer.WriteNumber("trigger_right", state.TriggerRight);
        writer.WriteNumber("stick_lx", state.StickLeftX);
        writer.WriteNumber("stick_ly", state.StickLeftY);
        writer.WriteNumber("stick_rx", state.StickRightX);
        writer.WriteNumber("stick_ry", state.StickRightY);
        writer.WriteEndObject();
    }

    internal static void RunSelfTest()
    {
        var root = Path.Combine(Path.GetTempPath(), "StadiaX-Telemetry-" + Guid.NewGuid().ToString("N"));
        var paths = new AppPaths(root);
        try
        {
            var telemetry = new ControllerTelemetryWriter(paths);
            telemetry.Write(0, default(ControllerState) with { Buttons = ButtonBits.A }, XboxButtonBits.X);
            telemetry.RecordSentButtons(0, XboxButtonBits.X);
            telemetry.Write(1, default(ControllerState) with { Buttons = ButtonBits.B }, XboxButtonBits.A);
            telemetry.Write(0, default, 0);
            telemetry.RecordSentButtons(0, 0);

            var reader = new NativeControlServices(paths, new ProcessRunner());
            var snapshot = reader.ReadControllerTelemetry();
            var first = snapshot.Controllers.Single(row => row.Index == 1);
            var second = snapshot.Controllers.Single(row => row.Index == 2);
            if (!first.Active || !second.Active || first.Packets != 2 || second.Packets != 1 ||
                !second.Buttons["b"] || second.Buttons["a"] || first.Buttons["a"] ||
                first.CurrentTrace != new ControllerButtonTrace(0, 0) ||
                first.LastPress != new ControllerButtonTrace(ButtonBits.A, XboxButtonBits.X) ||
                first.SentButtons != 0 || first.LastSentPress != XboxButtonBits.X ||
                second.SentButtons is not null ||
                second.CurrentTrace != new ControllerButtonTrace(ButtonBits.B, XboxButtonBits.A))
            {
                throw new InvalidOperationException("Two-pad Xbox telemetry did not preserve physical and submitted buttons.");
            }

            telemetry.Write(1, default(ControllerState) with { Buttons = ButtonBits.Y }, null);
            var failed = reader.ReadControllerTelemetry().Controllers.Single(row => row.Index == 2);
            if (failed.LastPress != new ControllerButtonTrace(ButtonBits.Y, null))
            {
                throw new InvalidOperationException("Failed Xbox submissions must remain distinguishable from neutral input.");
            }
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    private struct ControllerTelemetryState
    {
        public bool Connected { get; set; }
        public ControllerState State { get; set; }
        public ushort? SubmittedButtons { get; set; }
        public ControllerButtonTrace? LastPress { get; set; }
        public ushort? SentButtons { get; set; }
        public ushort? LastSentPress { get; set; }
        public ulong Packets { get; set; }
        public long FirstSeenMs { get; set; }
        public long LastSeenMs { get; set; }
    }
}
