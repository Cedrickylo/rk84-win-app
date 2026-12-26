namespace RK84Lighting.Core.Layout;

public sealed record Rk84KeyDefinition(
    int BufferIndex,
    string KeyId,
    string Label,
    int Row,
    double X,
    double Width,
    string Zone);

/// <summary>
/// Exact 84-key ANSI matrix layout and buffer index (bIndex) mapping for Royal Kludge RK84N RGB (VID 0x258A, PID 0x00C8).
/// Verified against rnayabed/rangoli c8.json and omeryagmurlu/rk84-rgb-control RK84Configuration.ts.
/// Each row spans exactly 16.0 keycap units across 6 rows.
/// </summary>
public static class Rk84KeyMap
{
    public const int TotalRows = 6;
    public const double TotalUnitsWidth = 16.0;
    public const int MaxBufferIndex = 95;

    public static IReadOnlyList<Rk84KeyDefinition> Keys { get; } = new Rk84KeyDefinition[]
    {
        // Row 0 — Function Row (16 keys, 16.0u)
        new(0,  "Key_Escape",       "Esc",   0,  0.00, 1.00, "Function"),
        new(6,  "Key_F1",           "F1",    0,  1.00, 1.00, "Function"),
        new(12, "Key_F2",           "F2",    0,  2.00, 1.00, "Function"),
        new(18, "Key_F3",           "F3",    0,  3.00, 1.00, "Function"),
        new(24, "Key_F4",           "F4",    0,  4.00, 1.00, "Function"),
        new(30, "Key_F5",           "F5",    0,  5.00, 1.00, "Function"),
        new(36, "Key_F6",           "F6",    0,  6.00, 1.00, "Function"),
        new(42, "Key_F7",           "F7",    0,  7.00, 1.00, "Function"),
        new(48, "Key_F8",           "F8",    0,  8.00, 1.00, "Function"),
        new(54, "Key_F9",           "F9",    0,  9.00, 1.00, "Function"),
        new(60, "Key_F10",          "F10",   0, 10.00, 1.00, "Function"),
        new(66, "Key_F11",          "F11",   0, 11.00, 1.00, "Function"),
        new(72, "Key_F12",          "F12",   0, 12.00, 1.00, "Function"),
        new(78, "Key_Print_Screen", "PrtSc", 0, 13.00, 1.00, "Nav"),
        new(84, "Key_Pause",        "Pause", 0, 14.00, 1.00, "Nav"),
        new(90, "Key_Delete",       "Del",   0, 15.00, 1.00, "Nav"),

        // Row 1 — Number Row (15 keys, 16.0u)
        new(1,  "Key_Back_Quote",   "`",     1,  0.00, 1.00, "Numbers"),
        new(7,  "Key_1",            "1",     1,  1.00, 1.00, "Numbers"),
        new(13, "Key_2",            "2",     1,  2.00, 1.00, "Numbers"),
        new(19, "Key_3",            "3",     1,  3.00, 1.00, "Numbers"),
        new(25, "Key_4",            "4",     1,  4.00, 1.00, "Numbers"),
        new(31, "Key_5",            "5",     1,  5.00, 1.00, "Numbers"),
        new(37, "Key_6",            "6",     1,  6.00, 1.00, "Numbers"),
        new(43, "Key_7",            "7",     1,  7.00, 1.00, "Numbers"),
        new(49, "Key_8",            "8",     1,  8.00, 1.00, "Numbers"),
        new(55, "Key_9",            "9",     1,  9.00, 1.00, "Numbers"),
        new(61, "Key_0",            "0",     1, 10.00, 1.00, "Numbers"),
        new(67, "Key_Hyphen",       "-",     1, 11.00, 1.00, "Numbers"),
        new(73, "Key_Equals",       "=",     1, 12.00, 1.00, "Numbers"),
        new(79, "Key_Backspace",    "Bksp",  1, 13.00, 2.00, "Modifiers"),
        new(91, "Key_Home",         "Home",  1, 15.00, 1.00, "Nav"),

        // Row 2 — QWERTY Row (15 keys, 16.0u)
        new(2,  "Key_Tab",           "Tab",  2,  0.00, 1.50, "Modifiers"),
        new(8,  "Key_Q",             "Q",    2,  1.50, 1.00, "Alphas"),
        new(14, "Key_W",             "W",    2,  2.50, 1.00, "Alphas"),
        new(20, "Key_E",             "E",    2,  3.50, 1.00, "Alphas"),
        new(26, "Key_R",             "R",    2,  4.50, 1.00, "Alphas"),
        new(32, "Key_T",             "T",    2,  5.50, 1.00, "Alphas"),
        new(38, "Key_Y",             "Y",    2,  6.50, 1.00, "Alphas"),
        new(44, "Key_U",             "U",    2,  7.50, 1.00, "Alphas"),
        new(50, "Key_I",             "I",    2,  8.50, 1.00, "Alphas"),
        new(56, "Key_O",             "O",    2,  9.50, 1.00, "Alphas"),
        new(62, "Key_P",             "P",    2, 10.50, 1.00, "Alphas"),
        new(68, "Key_Left_Bracket",  "[",    2, 11.50, 1.00, "Alphas"),
        new(74, "Key_Right_Bracket", "]",    2, 12.50, 1.00, "Alphas"),
        new(80, "Key_Back_Slash",    "\\",   2, 13.50, 1.50, "Modifiers"),
        new(92, "Key_End",           "End",  2, 15.00, 1.00, "Nav"),

        // Row 3 — Home Row (14 keys, 16.0u)
        new(3,  "Key_Caps_Lock",  "Caps",    3,  0.00, 1.75, "Modifiers"),
        new(9,  "Key_A",          "A",       3,  1.75, 1.00, "Alphas"),
        new(15, "Key_S",          "S",       3,  2.75, 1.00, "Alphas"),
        new(21, "Key_D",          "D",       3,  3.75, 1.00, "Alphas"),
        new(27, "Key_F",          "F",       3,  4.75, 1.00, "Alphas"),
        new(33, "Key_G",          "G",       3,  5.75, 1.00, "Alphas"),
        new(39, "Key_H",          "H",       3,  6.75, 1.00, "Alphas"),
        new(45, "Key_J",          "J",       3,  7.75, 1.00, "Alphas"),
        new(51, "Key_K",          "K",       3,  8.75, 1.00, "Alphas"),
        new(57, "Key_L",          "L",       3,  9.75, 1.00, "Alphas"),
        new(63, "Key_Semi_Colon", ";",       3, 10.75, 1.00, "Alphas"),
        new(69, "Key_Quote",      "'",       3, 11.75, 1.00, "Alphas"),
        new(81, "Key_Enter",      "Enter",   3, 12.75, 2.25, "Modifiers"),
        new(93, "Key_Page_Up",    "PgUp",    3, 15.00, 1.00, "Nav"),

        // Row 4 — Shift Row (14 keys, 16.0u)
        new(4,  "Key_Left_Shift",  "Shift",  4,  0.00, 2.25, "Modifiers"),
        new(10, "Key_Z",           "Z",      4,  2.25, 1.00, "Alphas"),
        new(16, "Key_X",           "X",      4,  3.25, 1.00, "Alphas"),
        new(22, "Key_C",           "C",      4,  4.25, 1.00, "Alphas"),
        new(28, "Key_V",           "V",      4,  5.25, 1.00, "Alphas"),
        new(34, "Key_B",           "B",      4,  6.25, 1.00, "Alphas"),
        new(40, "Key_N",           "N",      4,  7.25, 1.00, "Alphas"),
        new(46, "Key_M",           "M",      4,  8.25, 1.00, "Alphas"),
        new(52, "Key_Comma",       ",",      4,  9.25, 1.00, "Alphas"),
        new(58, "Key_Dot",         ".",      4, 10.25, 1.00, "Alphas"),
        new(64, "Key_Slash",       "/",      4, 11.25, 1.00, "Alphas"),
        new(70, "Key_Right_Shift", "Shift",  4, 12.25, 1.75, "Modifiers"),
        new(88, "Key_Up",          "↑",      4, 14.00, 1.00, "Arrows"),
        new(94, "Key_Page_Down",   "PgDn",   4, 15.00, 1.00, "Nav"),

        // Row 5 — Bottom Row (10 keys, 16.0u)
        new(5,  "Key_Left_Control",  "Ctrl",  5,  0.00, 1.25, "Modifiers"),
        new(11, "Key_Left_Super",    "Win",   5,  1.25, 1.25, "Modifiers"),
        new(17, "Key_Left_Alt",      "Alt",   5,  2.50, 1.25, "Modifiers"),
        new(35, "Key_Space",         "Space", 5,  3.75, 6.25, "Alphas"),
        new(53, "Key_Right_Alt",     "Alt",   5, 10.00, 1.00, "Modifiers"),
        new(59, "Key_Fn",            "Fn",    5, 11.00, 1.00, "Modifiers"),
        new(65, "Key_Right_Control", "Ctrl",  5, 12.00, 1.00, "Modifiers"),
        new(83, "Key_Left",          "←",     5, 13.00, 1.00, "Arrows"),
        new(89, "Key_Down",          "↓",     5, 14.00, 1.00, "Arrows"),
        new(95, "Key_Right",         "→",     5, 15.00, 1.00, "Arrows"),
    };

    public static IReadOnlySet<int> WasdIndices { get; } = new HashSet<int> { 14, 9, 15, 21 }; // W, A, S, D
    public static IReadOnlySet<int> ArrowIndices { get; } = new HashSet<int> { 88, 83, 89, 95 };

    public static IEnumerable<int> GetIndicesByZone(string zone) =>
        Keys.Where(k => string.Equals(k.Zone, zone, StringComparison.OrdinalIgnoreCase))
            .Select(k => k.BufferIndex);
}
