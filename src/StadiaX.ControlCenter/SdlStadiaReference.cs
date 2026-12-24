using System.Runtime.InteropServices;

namespace StadiaX.ControlCenter;

// Use SDL's controller API and the same mapping database as Moonlight's PC client.
internal sealed class SdlStadiaReference : IDisposable
{
    private const uint InitGameController = 0x2000;
    private static readonly ushort[] SdlButtons =
    [
        XboxButtonBits.A, XboxButtonBits.B, XboxButtonBits.X, XboxButtonBits.Y,
        XboxButtonBits.Back, XboxButtonBits.Guide, XboxButtonBits.Start,
        XboxButtonBits.LeftThumb, XboxButtonBits.RightThumb,
        XboxButtonBits.LeftShoulder, XboxButtonBits.RightShoulder,
        XboxButtonBits.DpadUp, XboxButtonBits.DpadDown, XboxButtonBits.DpadLeft, XboxButtonBits.DpadRight
    ];

    private static IntPtr _library;
    private readonly Dictionary<int, IntPtr> _controllers = new();
    private long _nextScan;
    private int _detected;

    public string Status => _controllers.Count == 0 && _detected > 0
        ? "Stadia rilevato, profilo SDL non disponibile"
        : $"Stadia riconosciuti da SDL: {_controllers.Count}";

    private SdlStadiaReference() { }

    public static SdlStadiaReference? TryOpen(out string status)
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "dependencies", "SDL2");
        var database = Path.Combine(directory, "gamecontrollerdb.txt");
        if (!File.Exists(database) || !File.Exists(Path.Combine(directory, "SDL2.dll")))
        {
            status = "Riferimento SDL non installato";
            return null;
        }

        var initialized = false;
        try
        {
            if (_library == IntPtr.Zero)
            {
                _library = NativeLibrary.Load(Path.Combine(directory, "SDL2.dll"));
                NativeLibrary.SetDllImportResolver(typeof(SdlStadiaReference).Assembly,
                    (name, _, _) => name == "SDL2" ? _library : IntPtr.Zero);
            }

            SDL_SetHint("SDL_JOYSTICK_ALLOW_BACKGROUND_EVENTS", "1");
            if (SDL_InitSubSystem(InitGameController) != 0)
            {
                throw new InvalidOperationException(GetError());
            }

            initialized = true;
            SDL_GameControllerEventState(0);
            var stream = SDL_RWFromFile(database, "rb");
            var mappings = stream == IntPtr.Zero ? -1 : SDL_GameControllerAddMappingsFromRW(stream, 1);
            if (mappings < 0)
            {
                throw new InvalidOperationException(GetError());
            }

            status = "SDL attivo";
            AppDiagnosticsLogger.Record("SDL_CONTROLLER_REFERENCE_READY", ("newMappings", mappings.ToString()));
            return new SdlStadiaReference();
        }
        catch (Exception ex)
        {
            if (initialized)
            {
                SDL_QuitSubSystem(InitGameController);
            }
            status = $"SDL non disponibile: {ex.Message}";
            AppDiagnosticsLogger.Record("SDL_CONTROLLER_REFERENCE_FAILED", ("error", ex.Message));
            return null;
        }
    }

    public IEnumerable<(int Id, ushort Buttons)> Read()
    {
        SDL_GameControllerUpdate();
        var now = Environment.TickCount64;
        if (now >= _nextScan)
        {
            _nextScan = now + 1000;
            Scan();
        }

        foreach (var (id, controller) in _controllers)
        {
            if (SDL_GameControllerGetAttached(controller) == 0)
            {
                continue;
            }
            ushort buttons = 0;
            for (var i = 0; i < SdlButtons.Length; i++)
            {
                if (SDL_GameControllerGetButton(controller, i) != 0)
                {
                    buttons |= SdlButtons[i];
                }
            }
            yield return (id, buttons);
        }
    }

    private void Scan()
    {
        foreach (var (id, controller) in _controllers.ToArray())
        {
            if (SDL_GameControllerGetAttached(controller) == 0)
            {
                SDL_GameControllerClose(controller);
                _controllers.Remove(id);
            }
        }

        _detected = 0;
        var count = SDL_NumJoysticks();
        for (var index = 0; index < count; index++)
        {
            if (SDL_JoystickGetDeviceVendor(index) != WindowsNativeHidScanner.StadiaVendorId ||
                SDL_JoystickGetDeviceProduct(index) != WindowsNativeHidScanner.StadiaProductId)
            {
                continue;
            }
            _detected++;
            var id = SDL_JoystickGetDeviceInstanceID(index);
            if (id < 0 || _controllers.ContainsKey(id) || SDL_IsGameController(index) == 0)
            {
                continue;
            }
            var controller = SDL_GameControllerOpen(index);
            if (controller != IntPtr.Zero)
            {
                _controllers.Add(id, controller);
            }
        }
    }

    public void Dispose()
    {
        foreach (var controller in _controllers.Values)
        {
            SDL_GameControllerClose(controller);
        }
        _controllers.Clear();
        SDL_QuitSubSystem(InitGameController);
    }

    private static string GetError() => Marshal.PtrToStringUTF8(SDL_GetError()) ?? "Errore SDL";

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern int SDL_InitSubSystem(uint flags);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_QuitSubSystem(uint flags);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr SDL_GetError();
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern int SDL_SetHint(string name, string value);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr SDL_RWFromFile(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string file, [MarshalAs(UnmanagedType.LPStr)] string mode);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern int SDL_GameControllerAddMappingsFromRW(IntPtr stream, int freeStream);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern int SDL_GameControllerEventState(int state);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_GameControllerUpdate();
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern int SDL_NumJoysticks();
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern ushort SDL_JoystickGetDeviceVendor(int index);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern ushort SDL_JoystickGetDeviceProduct(int index);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern int SDL_JoystickGetDeviceInstanceID(int index);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern int SDL_IsGameController(int index);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern IntPtr SDL_GameControllerOpen(int index);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern void SDL_GameControllerClose(IntPtr controller);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern int SDL_GameControllerGetAttached(IntPtr controller);
    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)] private static extern byte SDL_GameControllerGetButton(IntPtr controller, int button);
}
