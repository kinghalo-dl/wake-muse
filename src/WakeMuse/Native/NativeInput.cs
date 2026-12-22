using System.Runtime.InteropServices;

namespace WakeMuse.Native;

/// <summary>
/// user32 SendInput の薄いラッパ。kind=input（Muse からの遠隔入力）専用。
/// 座標は仮想デスクトップ全体の絶対物理ピクセルで受け取り、SendInput の絶対座標
/// （0..65535 正規化）へ変換する。キャプチャ（target=all）の画像座標と一致する。
/// </summary>
internal static class NativeInput
{
    const uint InputMouse = 0;
    const uint InputKeyboard = 1;

    const uint MouseEventMove = 0x0001;
    const uint MouseEventLeftDown = 0x0002;
    const uint MouseEventLeftUp = 0x0004;
    const uint MouseEventRightDown = 0x0008;
    const uint MouseEventRightUp = 0x0010;
    const uint MouseEventMiddleDown = 0x0020;
    const uint MouseEventMiddleUp = 0x0040;
    const uint MouseEventWheel = 0x0800;
    const uint MouseEventVirtualDesk = 0x4000;
    const uint MouseEventAbsolute = 0x8000;

    const uint KeyEventExtendedKey = 0x0001;
    const uint KeyEventKeyUp = 0x0002;
    const uint KeyEventUnicode = 0x0004;

    const int WheelDelta = 120;

    const int SmXVirtualScreen = 76;
    const int SmYVirtualScreen = 77;
    const int SmCxVirtualScreen = 78;
    const int SmCyVirtualScreen = 79;

    [StructLayout(LayoutKind.Sequential)]
    struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct KeybdInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HardwareInput
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }

    [StructLayout(LayoutKind.Explicit)]
    struct InputUnion
    {
        [FieldOffset(0)] public MouseInput Mouse;
        [FieldOffset(0)] public KeybdInput Keyboard;
        [FieldOffset(0)] public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Input
    {
        public uint Type;
        public InputUnion Union;
    }

    [DllImport("user32.dll", SetLastError = true)]
    static extern uint SendInput(uint nInputs, Input[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    static extern int GetSystemMetrics(int nIndex);

    static void Send(params Input[] inputs)
    {
        if (inputs.Length == 0) return;
        var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
        if (sent != (uint)inputs.Length)
            throw new InvalidOperationException($"SendInput に失敗しました（{sent}/{inputs.Length} 件送信）");
    }

    static (int X, int Y) NormalizeAbsolute(int x, int y)
    {
        var left = GetSystemMetrics(SmXVirtualScreen);
        var top = GetSystemMetrics(SmYVirtualScreen);
        var width = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        var height = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));
        var nx = (x - left) * 65535 / Math.Max(1, width - 1);
        var ny = (y - top) * 65535 / Math.Max(1, height - 1);
        return (Math.Clamp(nx, 0, 65535), Math.Clamp(ny, 0, 65535));
    }

    static Input Mouse(int x, int y, uint flags, uint data = 0)
    {
        var (nx, ny) = NormalizeAbsolute(x, y);
        return new Input
        {
            Type = InputMouse,
            Union = new InputUnion
            {
                Mouse = new MouseInput
                {
                    Dx = nx,
                    Dy = ny,
                    MouseData = data,
                    Flags = flags | MouseEventAbsolute | MouseEventVirtualDesk,
                },
            },
        };
    }

    public static void MoveTo(int x, int y) => Send(Mouse(x, y, MouseEventMove));

    public static void Click(int x, int y, string button, bool doubleClick)
    {
        var (down, up) = button switch
        {
            "right" => (MouseEventRightDown, MouseEventRightUp),
            "middle" => (MouseEventMiddleDown, MouseEventMiddleUp),
            _ => (MouseEventLeftDown, MouseEventLeftUp),
        };
        MoveTo(x, y);
        Send(Mouse(x, y, down));
        Send(Mouse(x, y, up));
        if (!doubleClick) return;
        Send(Mouse(x, y, down));
        Send(Mouse(x, y, up));
    }

    /// <summary>ホイール。dy はノッチ数で、正で上方向、負で下方向へスクロールする。</summary>
    public static void Scroll(int x, int y, int dy)
    {
        if (dy == 0) return;
        Send(Mouse(x, y, MouseEventWheel, unchecked((uint)(dy * WheelDelta))));
    }

    static Input KeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        Type = InputKeyboard,
        Union = new InputUnion
        {
            Keyboard = new KeybdInput { Vk = vk, Scan = scan, Flags = flags },
        },
    };

    /// <summary>拡張キー（矢印・Home 系・Win 等）は KEYEVENTF_EXTENDEDKEY が要る。</summary>
    static bool IsExtended(ushort vk) => vk is
        0x21 or 0x22 or 0x23 or 0x24 or 0x25 or 0x26 or 0x27 or 0x28 // PageUp/PageDown/End/Home/矢印
        or 0x2D or 0x2E // Insert/Delete
        or 0x5B or 0x5C // Win
        or 0xA3 or 0xA5; // 右 Ctrl / 右 Alt

    public static void KeyDown(ushort vk)
        => Send(KeyInput(vk, 0, IsExtended(vk) ? KeyEventExtendedKey : 0));

    public static void KeyUp(ushort vk)
        => Send(KeyInput(vk, 0, (IsExtended(vk) ? KeyEventExtendedKey : 0) | KeyEventKeyUp));

    public static void PressKey(ushort vk)
    {
        KeyDown(vk);
        KeyUp(vk);
    }

    /// <summary>修飾キーを押しながらキーを1回押す。</summary>
    public static void Chord(IReadOnlyList<ushort> modifiers, ushort key)
    {
        foreach (var modifier in modifiers) KeyDown(modifier);
        PressKey(key);
        for (var i = modifiers.Count - 1; i >= 0; i--) KeyUp(modifiers[i]);
    }

    /// <summary>文字列を Unicode 入力でそのまま送る（IME を経由しない）。</summary>
    public static void TypeUnicode(string text)
    {
        foreach (var ch in text)
        {
            Send(KeyInput(0, ch, KeyEventUnicode));
            Send(KeyInput(0, ch, KeyEventUnicode | KeyEventKeyUp));
        }
    }
}
