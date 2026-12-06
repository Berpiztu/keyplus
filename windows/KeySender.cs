using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Android.Views;

namespace Berpiztu.KeyPlus;

/// <summary>
/// Keys and text sent to the window in the foreground, as Windows' own
/// (SendInput): text as the keys that type it in the foreground window's
/// layout, as a physical keyboard's, for virtual machines, remote desktops and
/// emulators read keys alone, and what no key types as Unicode characters;
/// a key by its virtual key code, with Ctrl, Alt, ⊞ and Shift held around it;
/// a character in a shortcut by the key of the keyboard language's layout.
/// </summary>
public static class KeySender
{
    [Flags]
    public enum Held
    {
        None = 0,
        Ctrl = 1,
        Alt = 2,
        Meta = 4,
        Shift = 8,
    }

    private const uint KeyboardInput = 1;
    private const uint ExtendedKey = 0x0001;
    private const uint KeyUp = 0x0002;
    private const uint Unicode = 0x0004;

    private const ushort ControlKey = 0x11;
    private const ushort MenuKey = 0x12;
    private const ushort LeftWindowsKey = 0x5B;
    private const ushort RightWindowsKey = 0x5C;
    private const ushort ShiftKey = 0x10;
    private const ushort CapsLockKey = 0x14;
    private const ushort SpaceKey = 0x20;
    private const ushort LeftControlKey = 0xA2;
    private const ushort RightMenuKey = 0xA5;

    /// <summary>Right Alt's scan code (0x38, extended), as a physical keyboard's Alt Gr sends it.</summary>
    private const ushort RightAltScan = 0x38;

    /// <summary>MapVirtualKeyEx's MAPVK_VK_TO_VSC.</summary>
    private const uint VirtualToScan = 0;

    /// <summary>MapVirtualKeyEx's MAPVK_VK_TO_VSC_EX: an extended key's scan code with 0xE0 or 0xE1 before it.</summary>
    private const uint VirtualToScanExtended = 4;

    /// <summary>ToUnicodeEx's flag that leaves the keyboard's state, a dead key waiting, as it is (Windows 10 1607 on).</summary>
    private const uint KeepState = 4;

    /// <summary>VkKeyScanEx's high byte: Shift, and Ctrl and Alt together (Alt Gr).</summary>
    private const short ShiftBit = 0x100;
    private const short AltGrBits = 0x600;

    /// <summary>
    /// Text typed, each of its characters as the key that types it in the
    /// foreground window's layout, Shift and Alt Gr around it where the layout
    /// needs them, an accented letter as its accent's dead key and the letter;
    /// as a Unicode character where none does, or while a key of the computer's
    /// own that would change it is held.
    /// </summary>
    public static void Type(string text)
    {
        List<Input> inputs = [];
        var layout = ForegroundLayout();
        var keyed = !ModifierDown() && !ComposesKeys(layout);
        var capsLock = (GetKeyState(CapsLockKey) & 1) != 0;
        if (keyed)
        {
            LetDeadKeyGo(layout);
        }

        foreach (var character in text)
        {
            if (keyed && KeyOf(character, layout, capsLock) is { } key)
            {
                AddKey(inputs, key, layout);
            }
            else if (keyed && AccentedOf(character, layout, capsLock) is { } accented)
            {
                // An accented letter as a physical keyboard types it: its accent's dead key, then
                // the letter (´ then a for á), which macOS's own layout joins as Windows' does.
                AddKey(inputs, accented.Accent, layout);
                AddKey(inputs, accented.Letter, layout);
            }
            else
            {
                inputs.Add(Keyboard(0, character, Unicode));
                inputs.Add(Keyboard(0, character, Unicode | KeyUp));
            }
        }

        Send(inputs);
    }

    /// <summary>
    /// A dead key left waiting in this thread's keyboard state let go: with one waiting every key
    /// checked here types its accented letter (a as à), none matches and the text went out as
    /// Unicode characters, which WSM drops. Seen after Spanish's Alt Gr+[ in macOS's window: [ is
    /// Alt Gr and the dead key ` there. The waiting state is this process's alone; Space takes it.
    /// </summary>
    private static void LetDeadKeyGo(IntPtr layout)
    {
        var space = ScanOf(SpaceKey, layout);
        for (var tries = 0; tries < 2 && Typed(SpaceKey, space, false, false, false, layout) is not (1, ' '); tries++)
        {
            Log.Write("Keys: a dead key left waiting in the keyboard's own state, let go");
            ToUnicodeEx(SpaceKey, space, new byte[256], new char[8], 8, 0, layout);
        }
    }

    /// <summary>A key pressed and let go, with Shift and Alt Gr around it where it needs them.</summary>
    private static void AddKey(List<Input> inputs, (ushort Virtual, ushort Scan, bool Shift, bool AltGr) key, IntPtr layout)
    {
        // Alt Gr as a physical keyboard's: Right Alt alone, which Windows itself pairs with the
        // Left Ctrl an Alt Gr layout needs (scan code 0x21D, which virtual machines know to leave
        // out: WSM gives macOS Option, its Alt Gr).
        if (key.AltGr)
        {
            inputs.Add(Keyboard(RightMenuKey, RightAltScan, ExtendedKey));
        }

        if (key.Shift)
        {
            inputs.Add(Keyboard(ShiftKey, ScanOf(ShiftKey, layout), 0));
        }

        inputs.Add(Keyboard(key.Virtual, key.Scan, 0));
        inputs.Add(Keyboard(key.Virtual, key.Scan, KeyUp));
        if (key.Shift)
        {
            inputs.Add(Keyboard(ShiftKey, ScanOf(ShiftKey, layout), KeyUp));
        }

        if (key.AltGr)
        {
            inputs.Add(Keyboard(RightMenuKey, RightAltScan, ExtendedKey | KeyUp));
        }
    }

    /// <summary>
    /// The key, and whether with Shift and with Alt Gr, that types exactly the
    /// character in the layout (Spanish's @ is Alt Gr and 2); none for a control
    /// character, or a dead key, which would join the next letter (´ on a
    /// Spanish keyboard).
    /// </summary>
    internal static (ushort Virtual, ushort Scan, bool Shift, bool AltGr)? KeyOf(char character, IntPtr layout, bool capsLock)
    {
        var found = char.IsControl(character) ? (short)-1 : VkKeyScanEx(character, layout);
        var altGr = (found & AltGrBits) == AltGrBits;
        if (found == -1 || (found & ~(ShiftBit | AltGrBits | 0xFF)) != 0 || (found & AltGrBits) is not (0 or AltGrBits))
        {
            return null;
        }

        var key = (ushort)(found & 0xFF);
        var scan = ScanOf(key, layout);
        var shift = (found & ShiftBit) != 0;
        return Typed(key, scan, shift, altGr, capsLock, layout) is (1, var one) && one == character ? (key, scan, shift, altGr)
            : Typed(key, scan, !shift, altGr, capsLock, layout) is (1, var other) && other == character ? (key, scan, !shift, altGr)
            : null;
    }

    /// <summary>The spacing accent each combining one is typed with on a dead key: ´ ` ^ ¨ ~.</summary>
    private static readonly Dictionary<char, char> Accents = new()
    {
        ['́'] = '´', ['̀'] = '`', ['̂'] = '^', ['̈'] = '¨', ['̃'] = '~',
    };

    /// <summary>
    /// The dead key of an accented letter's accent and the letter's key (á: ´ and a; Ü: Shift+´ and
    /// Shift+u in Spanish); none for a character that is not a letter and one accent, or where the
    /// layout has no dead key for that accent.
    /// </summary>
    private static ((ushort Virtual, ushort Scan, bool Shift, bool AltGr) Accent, (ushort Virtual, ushort Scan, bool Shift, bool AltGr) Letter)? AccentedOf(char character, IntPtr layout, bool capsLock)
    {
        var parts = character.ToString().Normalize(NormalizationForm.FormD);
        if (parts.Length != 2 || !char.IsLetter(parts[0]) || !Accents.TryGetValue(parts[1], out var accent)
            || DeadKeyOf(accent, layout, capsLock) is not { } dead || KeyOf(parts[0], layout, capsLock) is not { } letter)
        {
            return null;
        }

        return (dead, letter);
    }

    /// <summary>
    /// The dead key that puts the accent on the next letter, searched among the keys that have one
    /// (digits for Alt Gr's, the sign keys) with and without Shift and Alt Gr: VkKeyScanEx does not
    /// tell a dead key.
    /// </summary>
    private static (ushort Virtual, ushort Scan, bool Shift, bool AltGr)? DeadKeyOf(char accent, IntPtr layout, bool capsLock)
    {
        var keys = Enumerable.Range(0x30, 10).Concat(Enumerable.Range(0xBA, 7)).Concat(Enumerable.Range(0xDB, 5)).Append(0xE2);
        foreach (var key in keys.Select(key => (ushort)key))
        {
            var scan = ScanOf(key, layout);
            foreach (var (shift, altGr) in new[] { (false, false), (true, false), (false, true), (true, true) })
            {
                if (Typed(key, scan, shift, altGr, capsLock, layout) is ( < 0, var typed) && typed == accent)
                {
                    return (key, scan, shift, altGr);
                }
            }
        }

        return null;
    }

    /// <summary>
    /// What a key types with Shift and Alt Gr as said, the keyboard's own state left as it is:
    /// ToUnicodeEx's count (1 a character, -1 a dead key) and its first character.
    /// </summary>
    private static (int Count, char First) Typed(ushort key, ushort scan, bool shift, bool altGr, bool capsLock, IntPtr layout)
    {
        var state = new byte[256];
        state[ShiftKey] = (byte)(shift ? 0x80 : 0);
        state[CapsLockKey] = (byte)(capsLock ? 1 : 0);
        if (altGr)
        {
            state[ControlKey] = state[LeftControlKey] = state[MenuKey] = state[RightMenuKey] = 0x80;
        }

        var typed = new char[8];
        var count = ToUnicodeEx(key, scan, state, typed, typed.Length, KeepState, layout);
        return (count, typed[0]);
    }

    private static ushort ScanOf(ushort key, IntPtr layout) => (ushort)(MapVirtualKeyEx(key, VirtualToScan, layout) & 0xFF);

    private static IntPtr ForegroundLayout() => GetKeyboardLayout(GetWindowThreadProcessId(GetForegroundWindow(), IntPtr.Zero));

    /// <summary>
    /// Whether the layout's language is written through an input method, which
    /// would take the keys for its own: Chinese, Japanese or Korean (ImmIsIME
    /// says yes to every layout, English's and Spanish's too).
    /// </summary>
    private static bool ComposesKeys(IntPtr layout) => (layout.ToInt64() & 0x3FF) is 0x04 or 0x11 or 0x12;

    /// <summary>Whether Shift, Ctrl, Alt or ⊞ is held on any keyboard, which a key would be taken with.</summary>
    private static bool ModifierDown() =>
        new int[] { ShiftKey, ControlKey, MenuKey, LeftWindowsKey, RightWindowsKey }.Any(key => (GetAsyncKeyState(key) & 0x8000) != 0);

    /// <summary>A key pressed and let go, the modifiers held around it.</summary>
    public static void Press(Keycode code, Held held)
    {
        // macOS's Home and End scroll and leave the caret. In WSM's app windows, where Ctrl is
        // Command, the line's start and end are Command+← and →, the text's Command+↑ and ↓ (Ctrl+Home
        // and Ctrl+End in Windows). In the Mac's whole desktop Command is ⊞, and Windows takes ⊞ and an
        // arrow for itself (Snap): there the line's are Control+A and Control+E, macOS's own.
        if (code is Keycode.MoveHome or Keycode.MoveEnd)
        {
            var home = code == Keycode.MoveHome;
            switch (FrontMac())
            {
                case Mac.Apps when held.HasFlag(Held.Ctrl):
                    code = home ? Keycode.DpadUp : Keycode.DpadDown;
                    break;
                case Mac.Apps:
                    code = home ? Keycode.DpadLeft : Keycode.DpadRight;
                    held |= Held.Ctrl;
                    break;
                case Mac.Desktop when !held.HasFlag(Held.Ctrl):
                    code = Keycode.A + (home ? 0 : 'e' - 'a');
                    held |= Held.Ctrl;
                    break;
            }
        }

        if (VirtualKey(code) is { } key)
        {
            Press(key, held, IsExtended(code) ? ExtendedKey : 0);
        }
    }

    /// <summary>Which Mac's window is in front: none, a WSM app's or the whole desktop's.</summary>
    private enum Mac
    {
        None,

        /// <summary>A Mac app in a window of its own (WSM's): Ctrl is Command there, as a Windows user's shortcuts are.</summary>
        Apps,

        /// <summary>The Mac's whole desktop in QEMU's window: Ctrl is Control, ⊞ Command.</summary>
        Desktop,
    }

    private static Mac FrontMac()
    {
        var window = GetForegroundWindow();
        var name = new char[64];
        var length = GetClassName(window, name, name.Length);
        if (new string(name, 0, length) == "WsmRootlessWindowClass")
        {
            return Mac.Apps;
        }

        GetWindowThreadProcessId(window, out var process);
        try
        {
            using var running = System.Diagnostics.Process.GetProcessById((int)process);
            return running.ProcessName.StartsWith("qemu-system-", StringComparison.OrdinalIgnoreCase) ? Mac.Desktop : Mac.None;
        }
        catch (ArgumentException)
        {
            return Mac.None;
        }
    }

    /// <summary>
    /// A character pressed as the key that types it in the Windows layout of
    /// the keyboard's language, the modifiers held around it, as a physical
    /// keyboard of that language sends it (Spanish's ç is VK_OEM_2, so Ctrl+ç
    /// is VS Code's Ctrl+/); false when that layout has no key for it, or only
    /// with Alt Gr.
    /// </summary>
    public static bool PressCharacter(char character, string locale, Held held)
    {
        var scan = VkKeyScanEx(character, LayoutOf(locale));
        if (scan == -1 || (scan & AltGrBits) != 0)
        {
            return false;
        }

        Press((ushort)(scan & 0xFF), (scan & ShiftBit) != 0 ? held | Held.Shift : held, 0);
        return true;
    }

    /// <summary>
    /// The language's layout among those Windows has installed, never one
    /// loaded here (Windows may add it to the user's list); without it, the
    /// foreground window's.
    /// </summary>
    private static IntPtr LayoutOf(string locale)
    {
        var language = CultureInfo.GetCultureInfo(locale).LCID;
        var layouts = new IntPtr[GetKeyboardLayoutList(0, null)];
        GetKeyboardLayoutList(layouts.Length, layouts);
        return layouts.FirstOrDefault(layout => (layout.ToInt64() & 0xFFFF) == language) is var found && found != IntPtr.Zero
            ? found
            : ForegroundLayout();
    }

    private static void Press(ushort key, Held held, uint extended)
    {
        List<Input> inputs = [];
        var layout = ForegroundLayout();
        foreach (var modifier in Modifiers(held))
        {
            inputs.Add(Placed(modifier, 0, layout));
        }

        inputs.Add(Placed(key, extended, layout));
        inputs.Add(Placed(key, extended | KeyUp, layout));
        foreach (var modifier in Modifiers(held).Reverse())
        {
            inputs.Add(Placed(modifier, KeyUp, layout));
        }

        Send(inputs);
    }

    /// <summary>
    /// A key by its virtual key with its scan code, as a physical keyboard sends it, extended where
    /// the layout says (MAPVK_VK_TO_VSC_EX: 0xE0 before it). Virtual machines read the scan code:
    /// without one, QEMU's window took the arrows, Home and End for the numeric pad's keys, and
    /// macOS typed digits.
    /// </summary>
    private static Input Placed(ushort key, uint flags, IntPtr layout)
    {
        var scan = MapVirtualKeyEx(key, VirtualToScanExtended, layout);
        var extended = (scan & 0xFF00) is 0xE000 or 0xE100 ? ExtendedKey : 0;
        return Keyboard(key, (ushort)(scan & 0xFF), flags | extended);
    }

    private static IEnumerable<ushort> Modifiers(Held held)
    {
        if (held.HasFlag(Held.Ctrl))
        {
            yield return ControlKey;
        }

        if (held.HasFlag(Held.Alt))
        {
            yield return MenuKey;
        }

        if (held.HasFlag(Held.Meta))
        {
            yield return LeftWindowsKey;
        }

        if (held.HasFlag(Held.Shift))
        {
            yield return ShiftKey;
        }
    }

    /// <summary>Android's key code as Windows' virtual key.</summary>
    private static ushort? VirtualKey(Keycode code) => code switch
    {
        >= Keycode.A and <= Keycode.A + 25 => (ushort)(0x41 + (code - Keycode.A)),
        >= Keycode.Num0 and <= Keycode.Num0 + 9 => (ushort)(0x30 + (code - Keycode.Num0)),
        >= Keycode.F1 and <= Keycode.F1 + 11 => (ushort)(0x70 + (code - Keycode.F1)),
        Keycode.Escape => 0x1B,
        Keycode.Tab => 0x09,
        Keycode.Del => 0x08,
        Keycode.ForwardDel => 0x2E,
        Keycode.Enter => 0x0D,
        Keycode.Space => 0x20,
        Keycode.DpadLeft => 0x25,
        Keycode.DpadUp => 0x26,
        Keycode.DpadRight => 0x27,
        Keycode.DpadDown => 0x28,
        Keycode.MoveHome => 0x24,
        Keycode.MoveEnd => 0x23,
        Keycode.PageUp => 0x21,
        Keycode.PageDown => 0x22,
        Keycode.Insert => 0x2D,
        Keycode.Sysrq => 0x2C,
        Keycode.Comma => 0xBC,
        Keycode.Period => 0xBE,
        Keycode.Minus => 0xBD,
        Keycode.Plus or Keycode.Equals => 0xBB,
        Keycode.Slash => 0xBF,
        _ => null,
    };

    /// <summary>The keys Windows calls extended: the arrows and the six over them, so a numeric pad's are not taken for them.</summary>
    private static bool IsExtended(Keycode code) => code is Keycode.DpadLeft or Keycode.DpadUp or Keycode.DpadRight or Keycode.DpadDown
        or Keycode.MoveHome or Keycode.MoveEnd or Keycode.PageUp or Keycode.PageDown or Keycode.Insert or Keycode.ForwardDel;

    private static Input Keyboard(ushort key, ushort character, uint flags) => new()
    {
        Type = KeyboardInput,
        Data = new InputData { Keyboard = new KeyboardInputData { VirtualKey = key, ScanCode = character, Flags = flags } },
    };

    private static void Send(List<Input> inputs)
    {
        if (inputs.Count > 0)
        {
            SendInput((uint)inputs.Count, [.. inputs], Marshal.SizeOf<Input>());
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint count, Input[] inputs, int size);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern short VkKeyScanEx(char character, IntPtr layout);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(uint key, uint scan, byte[] state, [Out] char[] typed, int size, uint flags, IntPtr layout);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint MapVirtualKeyEx(uint code, uint kind, IntPtr layout);

    [DllImport("user32.dll")]
    private static extern short GetAsyncKeyState(int key);

    [DllImport("user32.dll")]
    private static extern short GetKeyState(int key);

    [DllImport("user32.dll")]
    private static extern int GetKeyboardLayoutList(int count, IntPtr[]? layouts);

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint thread);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr window, [Out] char[] name, int size);

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputData Data;
    }

    /// <summary>INPUT's union, as large as its largest member (the mouse's), so SendInput takes its size.</summary>
    [StructLayout(LayoutKind.Explicit)]
    private struct InputData
    {
        [FieldOffset(0)]
        public KeyboardInputData Keyboard;

        [FieldOffset(0)]
        public MouseInputData Mouse;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInputData
    {
        public ushort VirtualKey;
        public ushort ScanCode;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInputData
    {
        public int X;
        public int Y;
        public uint Data;
        public uint Flags;
        public uint Time;
        public IntPtr ExtraInfo;
    }
}
