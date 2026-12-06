using System.Runtime.InteropServices;

namespace SugusManager.Services;

/// <summary>
/// Teclas y clics de TODO Windows para los sonidos de Teclazo.
/// Usa «Raw Input» (no un gancho de teclado): Windows nos manda una copia de cada pulsación sin que la app
/// esté en medio del camino de la entrada, así que no puede añadir retraso a los juegos.
/// Las teclas se entregan con su código físico al estilo KeyboardEvent.code («KeyA», «Space»…).
/// </summary>
public sealed class InputService : IDisposable
{
    /// <summary>(código, "down" | "up")</summary>
    public event Action<string, string>? Key;
    public event Action<string, string>? Mouse;

    /// <summary>Si es false no se emite nada (silenciado y con la ventana escondida).</summary>
    public volatile bool Active = true;

    Thread? _thread;
    ApplicationContext? _ctx;
    Sink? _sink;

    const int WM_INPUT = 0x00FF;
    const uint RID_INPUT = 0x10000003, RIDEV_INPUTSINK = 0x00000100, RIDEV_REMOVE = 0x00000001;
    const uint RIM_TYPEMOUSE = 0, RIM_TYPEKEYBOARD = 1;
    const int HeaderSize = 24;          // RAWINPUTHEADER en 64 bits
    const ushort RI_KEY_BREAK = 1, RI_KEY_E0 = 2, RI_KEY_E1 = 4;

    [StructLayout(LayoutKind.Sequential)]
    struct RAWINPUTDEVICE { public ushort UsagePage, Usage; public uint Flags; public IntPtr Target; }

    [DllImport("user32.dll", SetLastError = true)] static extern bool RegisterRawInputDevices([In] RAWINPUTDEVICE[] devices, uint count, uint size);
    [DllImport("user32.dll")] static extern uint GetRawInputData(IntPtr hRawInput, uint command, [Out] byte[] data, ref uint size, uint headerSize);
    [DllImport("user32.dll")] static extern uint MapVirtualKey(uint code, uint mapType);

    public void Start()
    {
        if (_thread != null) return;
        _thread = new Thread(() =>
        {
            try
            {
                _sink = new Sink(this);
                _ctx = new ApplicationContext();
                Application.Run(_ctx);
            }
            catch { }
            finally { try { _sink?.Close(); } catch { } }
        })
        { IsBackground = true, Name = "entrada", Priority = ThreadPriority.AboveNormal };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
    }

    public void Dispose()
    {
        try { _ctx?.ExitThread(); } catch { }
        try { _ctrlTimer.Dispose(); } catch { }
    }

    /* ───────── Teclas ───────── */

    static readonly Dictionary<int, string> Codes = BuildCodes();

    static Dictionary<int, string> BuildCodes()
    {
        var m = new Dictionary<int, string>
        {
            [0x01] = "Escape", [0x0C] = "Minus", [0x0D] = "Equal", [0x0E] = "Backspace", [0x0F] = "Tab",
            [0x1A] = "BracketLeft", [0x1B] = "BracketRight", [0x1C] = "Enter", [0x1D] = "ControlLeft",
            [0x27] = "Semicolon", [0x28] = "Quote", [0x29] = "Backquote", [0x2A] = "ShiftLeft", [0x2B] = "Backslash",
            [0x33] = "Comma", [0x34] = "Period", [0x35] = "Slash", [0x36] = "ShiftRight", [0x37] = "NumpadMultiply",
            [0x38] = "AltLeft", [0x39] = "Space", [0x3A] = "CapsLock", [0x45] = "NumLock", [0x46] = "ScrollLock",
            [0x47] = "Numpad7", [0x48] = "Numpad8", [0x49] = "Numpad9", [0x4A] = "NumpadSubtract",
            [0x4B] = "Numpad4", [0x4C] = "Numpad5", [0x4D] = "Numpad6", [0x4E] = "NumpadAdd",
            [0x4F] = "Numpad1", [0x50] = "Numpad2", [0x51] = "Numpad3", [0x52] = "Numpad0", [0x53] = "NumpadDecimal",
            [0x56] = "IntlBackslash", [0x57] = "F11", [0x58] = "F12", [0x73] = "IntlRo", [0x7D] = "IntlYen",
            // con prefijo E0
            [0x11C] = "NumpadEnter", [0x11D] = "ControlRight", [0x135] = "NumpadDivide", [0x137] = "PrintScreen",
            [0x138] = "AltRight", [0x147] = "Home", [0x148] = "ArrowUp", [0x149] = "PageUp", [0x14B] = "ArrowLeft",
            [0x14D] = "ArrowRight", [0x14F] = "End", [0x150] = "ArrowDown", [0x151] = "PageDown", [0x152] = "Insert",
            [0x153] = "Delete", [0x15B] = "MetaLeft", [0x15C] = "MetaRight", [0x15D] = "ContextMenu", [0x146] = "Pause",
            [0x120] = "AudioVolumeMute", [0x12E] = "AudioVolumeDown", [0x130] = "AudioVolumeUp",
            [0x122] = "MediaPlayPause", [0x124] = "MediaStop", [0x119] = "MediaTrackNext", [0x110] = "MediaTrackPrevious",
        };
        const string digits = "1234567890", r1 = "QWERTYUIOP", r2 = "ASDFGHJKL", r3 = "ZXCVBNM";
        for (int i = 0; i < digits.Length; i++) m[0x02 + i] = "Digit" + digits[i];
        for (int i = 0; i < r1.Length; i++) m[0x10 + i] = "Key" + r1[i];
        for (int i = 0; i < r2.Length; i++) m[0x1E + i] = "Key" + r2[i];
        for (int i = 0; i < r3.Length; i++) m[0x2C + i] = "Key" + r3[i];
        for (int i = 0; i < 10; i++) m[0x3B + i] = "F" + (i + 1);
        for (int i = 0; i < 12; i++) m[0x64 + i] = "F" + (13 + i);
        return m;
    }

    readonly HashSet<int> _held = new();
    bool _skipPauseTail;

    void OnKeyboard(ushort make, ushort flags, ushort vkey)
    {
        if (vkey == 0xFF) return;                                    // teclas «falsas» que genera el propio teclado
        bool up = (flags & RI_KEY_BREAK) != 0;
        int sc = make & 0x7F;
        if ((flags & RI_KEY_E1) != 0) { sc = 0x146; _skipPauseTail = true; }      // Pausa = E1 1D 45
        else
        {
            if (_skipPauseTail && sc == 0x45) { if (up) _skipPauseTail = false; return; }
            if (sc == 0 && vkey != 0) sc = (int)(MapVirtualKey(vkey, 0) & 0x7F);
            if ((flags & RI_KEY_E0) != 0) { if (sc == 0x2A || sc == 0x36) return; sc |= 0x100; }   // E0 2A: mayúsculas fantasma
        }
        if (sc == 0) return;
        string code = Codes.TryGetValue(sc, out var c) ? c : "Unknown" + sc;
        if (up) { _held.Remove(sc); KeyUp(code); }
        else if (_held.Add(sc)) KeyDown(code);                       // la autorrepetición no suena
    }

    /* En teclados en español, AltGr puede llegar como «Ctrl izquierdo + AltGr» casi a la vez.
       Se retiene el Ctrl unos milisegundos para no sonar dos veces cuando en realidad era AltGr. */
    readonly object _ctrlLock = new();
    readonly System.Threading.Timer _ctrlTimer;
    bool _ctrlPending, _ctrlSwallowed;

    public InputService()
    {
        _ctrlTimer = new System.Threading.Timer(_ =>
        {
            bool fire;
            lock (_ctrlLock) { fire = _ctrlPending; _ctrlPending = false; }
            if (fire) EmitKey("ControlLeft", "down");
        });
    }

    void KeyDown(string code)
    {
        bool flushCtrl = false;
        lock (_ctrlLock)
        {
            if (code == "ControlLeft") { _ctrlPending = true; _ctrlTimer.Change(12, Timeout.Infinite); return; }
            if (_ctrlPending)
            {
                _ctrlPending = false; _ctrlTimer.Change(Timeout.Infinite, Timeout.Infinite);
                if (code == "AltRight") _ctrlSwallowed = true; else flushCtrl = true;
            }
        }
        if (flushCtrl) EmitKey("ControlLeft", "down");
        EmitKey(code, "down");
    }

    void KeyUp(string code)
    {
        if (code == "ControlLeft")
        {
            bool flush = false;
            lock (_ctrlLock)
            {
                if (_ctrlSwallowed) { _ctrlSwallowed = false; return; }
                if (_ctrlPending) { _ctrlPending = false; _ctrlTimer.Change(Timeout.Infinite, Timeout.Infinite); flush = true; }
            }
            if (flush) EmitKey("ControlLeft", "down");
        }
        EmitKey(code, "up");
    }

    void EmitKey(string code, string type) { if (Active) { try { Key?.Invoke(code, type); } catch { } } }

    /* ───────── Ratón ───────── */

    static readonly (ushort Down, ushort Up, string Code)[] Buttons =
    {
        (0x0001, 0x0002, "MouseLeft"), (0x0004, 0x0008, "MouseRight"), (0x0010, 0x0020, "MouseMiddle"),
        (0x0040, 0x0080, "Mouse4"), (0x0100, 0x0200, "Mouse5"),
    };
    long _lastWheel;

    void OnMouse(ushort buttonFlags, short buttonData)
    {
        if (buttonFlags == 0 || !Active) return;
        foreach (var (down, up, code) in Buttons)
        {
            if ((buttonFlags & down) != 0) { try { Mouse?.Invoke(code, "down"); } catch { } }
            if ((buttonFlags & up) != 0) { try { Mouse?.Invoke(code, "up"); } catch { } }
        }
        if ((buttonFlags & 0x0400) != 0)
        {
            long now = Environment.TickCount64;
            if (now - _lastWheel < 45) return;                       // la rueda manda muchos eventos seguidos
            _lastWheel = now;
            try { Mouse?.Invoke(buttonData > 0 ? "MouseWheelUp" : "MouseWheelDown", "down"); } catch { }
        }
    }

    /// <summary>Ventana invisible (solo mensajes) que recibe WM_INPUT.</summary>
    sealed class Sink : NativeWindow
    {
        readonly InputService _owner;
        readonly byte[] _buf = new byte[128];

        public Sink(InputService owner)
        {
            _owner = owner;
            CreateHandle(new CreateParams { Parent = new IntPtr(-3) });          // HWND_MESSAGE
            var devs = new[]
            {
                new RAWINPUTDEVICE { UsagePage = 1, Usage = 6, Flags = RIDEV_INPUTSINK, Target = Handle },   // teclado
                new RAWINPUTDEVICE { UsagePage = 1, Usage = 2, Flags = RIDEV_INPUTSINK, Target = Handle },   // ratón
            };
            RegisterRawInputDevices(devs, (uint)devs.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
        }

        public void Close()
        {
            try
            {
                var devs = new[]
                {
                    new RAWINPUTDEVICE { UsagePage = 1, Usage = 6, Flags = RIDEV_REMOVE, Target = IntPtr.Zero },
                    new RAWINPUTDEVICE { UsagePage = 1, Usage = 2, Flags = RIDEV_REMOVE, Target = IntPtr.Zero },
                };
                RegisterRawInputDevices(devs, (uint)devs.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            }
            catch { }
            try { DestroyHandle(); } catch { }
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WM_INPUT)
            {
                try
                {
                    uint size = (uint)_buf.Length;
                    uint n = GetRawInputData(m.LParam, RID_INPUT, _buf, ref size, HeaderSize);
                    if (n != uint.MaxValue && n >= HeaderSize + 8)
                    {
                        uint type = BitConverter.ToUInt32(_buf, 0);
                        if (type == RIM_TYPEKEYBOARD)
                            _owner.OnKeyboard(BitConverter.ToUInt16(_buf, HeaderSize), BitConverter.ToUInt16(_buf, HeaderSize + 2), BitConverter.ToUInt16(_buf, HeaderSize + 6));
                        else if (type == RIM_TYPEMOUSE)
                            _owner.OnMouse(BitConverter.ToUInt16(_buf, HeaderSize + 4), BitConverter.ToInt16(_buf, HeaderSize + 6));
                    }
                }
                catch { }
            }
            base.WndProc(ref m);
        }
    }
}
