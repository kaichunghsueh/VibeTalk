using System.Diagnostics;
using System.Runtime.InteropServices;

namespace VoiceInput;

public static class Native
{
    public const int WmHotkey = 0x0312;

    private const uint ModControl = 0x0002, ModShift = 0x0004, ModNoRepeat = 0x4000;
    private const ushort VkControl = 0x11, VkSpace = 0x20, VkV = 0x56;
    private const uint InputKeyboard = 1, KeyUp = 0x0002;

    public static bool RegisterRecordHotkey(nint window, int id) =>
        RegisterHotKey(window, id, ModControl | ModShift | ModNoRepeat, VkSpace);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterHotKey(nint window, int id);

    [DllImport("user32.dll")]
    public static extern nint GetForegroundWindow();

    public static void LetOtherProcessesTakeFocus() => AllowSetForegroundWindow(uint.MaxValue);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AllowSetForegroundWindow(uint process);

    /// <summary>Keys still held from the hotkey would turn Ctrl+V into a different shortcut.</summary>
    public static async Task WaitForModifiersReleasedAsync()
    {
        ReadOnlyMemory<int> modifiers = new[] { 0x10, 0x11, 0x12, 0x5B, 0x5C };
        for (var tries = 0; tries < 60 && AnyDown(modifiers.Span); tries++)
            await Task.Delay(25);

        static bool AnyDown(ReadOnlySpan<int> keys)
        {
            foreach (var key in keys)
                if (GetAsyncKeyState(key) < 0) return true;
            return false;
        }
    }

    public static string DescribeWindow(nint window)
    {
        _ = GetWindowThreadProcessId(window, out var id);
        try
        {
            using var process = Process.GetProcessById((int)id);
            return process.ProcessName;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        {
            return "未知程式";
        }
    }

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    public static bool SendPaste()
    {
        Input[] keys = [Key(VkControl, 0), Key(VkV, 0), Key(VkV, KeyUp), Key(VkControl, KeyUp)];
        return SendInput((uint)keys.Length, keys, Marshal.SizeOf<Input>()) == keys.Length;
    }

    private static Input Key(ushort key, uint flags) =>
        new() { Type = InputKeyboard, Keyboard = new KeyboardInput { VirtualKey = key, Flags = flags } };

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    // Windows rejects the call unless the size matches its INPUT union, whose largest member is MOUSEINPUT.
    [StructLayout(LayoutKind.Explicit, Size = 40)]
    private struct Input
    {
        [FieldOffset(0)] public uint Type;
        [FieldOffset(8)] public KeyboardInput Keyboard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public nint ExtraInfo;
    }
}
