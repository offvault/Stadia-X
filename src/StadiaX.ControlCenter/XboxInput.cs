using System.Runtime.InteropServices;

namespace StadiaX.ControlCenter;

internal static class XboxInput
{
    public const int SlotCount = 4;

    public static bool TryRead(int slot, out VirtualGamepadReport report)
    {
        var result = XInputGetState((uint)slot, out var state);
        report = state.Gamepad;
        return result == 0;
    }

    internal static int RunTwoPadSelfTest(AppPaths paths)
    {
        try
        {
            var freeSlots = Enumerable.Range(0, SlotCount).Where(slot => !TryRead(slot, out _)).ToArray();
            if (freeSlots.Length < 2 || WindowsNativeRuntime.TryGetActiveReceiver(paths, out _, out _))
            {
                throw new InvalidOperationException("Stop the bridge and leave two XInput slots free before testing.");
            }

            using var bus = new ViiperVirtualGamepadBus(paths, 2);
            var expected = new[] { XboxButtonBits.A, XboxButtonBits.B };
            var deadline = Environment.TickCount64 + 8000;
            var observed = new Dictionary<int, ushort>();
            do
            {
                for (var pad = 0; pad < expected.Length; pad++)
                {
                    if (!bus.TryUpdate(pad, new VirtualGamepadReport { Buttons = expected[pad] }, out var error))
                    {
                        throw new InvalidOperationException($"P{pad + 1} submission failed: {error}");
                    }
                }
                observed.Clear();
                foreach (var slot in freeSlots)
                {
                    if (TryRead(slot, out var state))
                    {
                        observed[slot] = state.Buttons;
                    }
                }
                if (observed.Values.Order().SequenceEqual(expected))
                {
                    AppDiagnosticsLogger.Record("XBOX_OUTPUT_SELF_TEST_OK", ("slots", DescribeSlots(observed)));
                    return 0;
                }
                Thread.Sleep(20);
            }
            while (Environment.TickCount64 < deadline);

            throw new InvalidOperationException($"XInput did not report A and B on two distinct slots. Observed: {DescribeSlots(observed)}");
        }
        catch (Exception ex)
        {
            AppDiagnosticsLogger.Record("XBOX_OUTPUT_SELF_TEST_FAILED", ("error", ex.ToString()));
            return 1;
        }
    }

    private static string DescribeSlots(Dictionary<int, ushort> slots) => slots.Count == 0 ? "none" :
        string.Join(", ", slots.Select(pair => $"{pair.Key}=0x{pair.Value:X4}"));

    [DllImport("xinput1_4.dll", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern uint XInputGetState(uint slot, out XInputState state);

    [StructLayout(LayoutKind.Sequential)]
    private struct XInputState
    {
        public uint Packet;
        public VirtualGamepadReport Gamepad;
    }
}
