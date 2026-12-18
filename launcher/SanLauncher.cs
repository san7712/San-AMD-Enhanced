using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;

[assembly: System.Reflection.AssemblyTitle("San AMD-Enhanced Launcher")]
[assembly: System.Reflection.AssemblyProduct("San AMD-Enhanced")]
[assembly: System.Reflection.AssemblyVersion("1.5.3.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.5.3.0")]

public sealed class F10Option
{
    public readonly string Section;
    public readonly string Key;
    public readonly string Group;
    public readonly string Label;
    public readonly string[] Choices;

    public F10Option(string section, string key, string group, string label, string[] choices)
    {
        Section = section;
        Key = key;
        Group = group;
        Label = label;
        Choices = choices;
    }
}

public sealed class ComboChoice
{
    public readonly string RawValue;
    public readonly string DisplayText;

    public ComboChoice(string rawValue, string displayText)
    {
        RawValue = rawValue;
        DisplayText = displayText;
    }

    public override string ToString()
    {
        return DisplayText;
    }
}

internal sealed class Win32Owner : System.Windows.Forms.IWin32Window
{
    private readonly IntPtr handle;

    public Win32Owner(IntPtr hwnd)
    {
        handle = hwnd;
    }

    public IntPtr Handle
    {
        get { return handle; }
    }
}

public class SanLauncherWindow : Window
{
    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern bool SetProcessDPIAware();

    [DllImport("user32.dll")]
    private static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    private const int SW_RESTORE = 9;

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLogicalProcessorInformationEx(
        int RelationshipType,
        IntPtr Buffer,
        ref uint ReturnedLength);

    [DllImport("dxgi.dll", PreserveSig = true)]
    private static extern int CreateDXGIFactory1(ref Guid riid, out IntPtr ppFactory);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DXGI_ADAPTER_DESC1
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Description;
        public uint VendorId;
        public uint DeviceId;
        public uint SubSysId;
        public uint Revision;
        public UIntPtr DedicatedVideoMemory;
        public UIntPtr DedicatedSystemMemory;
        public UIntPtr SharedSystemMemory;
        public uint AdapterLuidLow;
        public int AdapterLuidHigh;
        public uint Flags;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiEnumAdapterByGpuPreferenceDelegate(
        IntPtr factory, uint adapter, uint gpuPreference, ref Guid riid, out IntPtr ppvAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiEnumAdapters1Delegate(IntPtr factory, uint adapter, out IntPtr ppAdapter);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int DxgiGetDesc1Delegate(IntPtr adapter, out DXGI_ADAPTER_DESC1 pDesc);

    private sealed class DxgiAdapterInfo
    {
        public string Name;
        public int VendorId;
        public int DeviceId;
        public ulong VramMb;
        public uint LuidLow;
        public int LuidHigh;
        public int EnumOrder;
        public bool IsLikelyIntegrated;

        public string OverrideId
        {
            get
            {
                return VendorId.ToString("x4", CultureInfo.InvariantCulture) + ":" +
                       DeviceId.ToString("x4", CultureInfo.InvariantCulture);
            }
        }
    }

    private const uint DXGI_ADAPTER_FLAG_SOFTWARE = 2u;
    private const uint DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE = 2u;
    private const int ExpectedAgilitySdkVersionFallback = 620;
    private const string ExpectedAgilityPackageVersion = "1.620.2";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private class MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;

        public MEMORYSTATUSEX()
        {
            dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
        }
    }

    private const double MinRecommendedPagefileGb = 16.0;
    private const double MinRecommendedAvailCommitGb = 8.0;
    private const double LowRamPagefileTriggerGb = 18.0;

    private static bool IsLowPagefileOrCommit(double physGb, double availCommitGb, double pagefileGb)
    {
        return availCommitGb < MinRecommendedAvailCommitGb ||
               (physGb <= LowRamPagefileTriggerGb && pagefileGb < MinRecommendedPagefileGb);
    }

    private const string DefaultAppVersion = "1.5.3";

    private readonly string baseDir;
    private readonly string cfgPath;
    private readonly string settingsIniPath;

    // Detected GPU & system memory metadata
    private readonly List<DxgiAdapterInfo> detectedAdapters = new List<DxgiAdapterInfo>();
    private string selectedAdapter = "Auto";
    private string detectedGpuName = "DirectX 12 GPU";
    private int detectedVendorId = 0;
    private int detectedDeviceId = 0;
    private ulong detectedVramMb = 0;
    private ulong detectedRamMb = 0;
    private string detectedReBarStatus = "Tip: Enable Resizable BAR / Above 4G Decoding in BIOS if supported";
    private string detectedReBarState = "tip"; // "on", "off", "tip"

    // Theme & lifecycle state
    private string themeMode = "System"; // "System", "Dark", "Light"
    private bool darkMode = true;
    private bool windowClosing = false;
    private bool isLaunchingGame = false;
    private Process activeGameProcess = null;
    private readonly object activeGameLock = new object();
    private Button btnThemeToggle;
    private UserPreferenceChangedEventHandler sysPrefHandler;

    // Launcher config state
    private string gameDir = "";
    private string gameExe = "";
    private string consoleMode = "series-x";
    private string fpsCap = "60";
    private string displayMode = "borderless";
    private string psoWait = "0";
    private string preloadThreads = "Auto";
    private string streamBudget = "Auto";
    private string promptStyle = "auto";
    private string controlsMode = "auto";
    private string inputMode = "auto"; // "auto", "kbm", "xbox", "playstation"
    private string controlsIniCustomPath = "";
    private string dsTriggers = "0"; // "0"=Off, "1"=Title Dynamic Effects, "2"=Fixed Strong Test, "3"=PlayStation Demo Preset
    private string dsLightbar = "dynamic"; // "dynamic" or 6-hex-digit RGB
    private bool upscalerUltraQuality = false; // Persisted Ultra Quality flag (writes valid "quality" to settings.ini + LARP_UPSCALER_SCALE=0.7692)
    private string fsrVersion = "auto"; // "auto", "3.1", "4"
    private string fsrFgVersion = "auto"; // "auto", "3.1", "4.0"
    private bool antiLag2Fg = false; // opt-in LARP_ANTILAG2_FG (default OFF)
    private string bvhFences = "Auto";
    private bool hwRt = true;
    private bool hdrEnabled = false;
    private bool evenPacing = true;
    private bool asyncCompile = true;
    private bool holdAll = true;
    private bool skipEmpty = true;
    private string dynamicVram = "Auto"; // "Auto", "On", "Off"
    private bool perfOverlay = false;
    private bool dredEnabled = false;
    private bool disableWatchdog = false;
    private bool silentAdvisor = false;
    private bool skipIntro = false;
    private bool viseModMenu = false;
    private bool spotifyRadio = false;
    private bool depthOfField = true;
    private bool ultimatePack = false;
    private bool viceCityPack = false;
    private bool autoCheckUpdates = true;
    private bool hardwareGuardrailWarned = false;
    private bool weatherFixSaveBackedUp = false;

    // Wave 1-6 settings
    private string anisotropyLevel = "Auto"; // "Auto", "2", "4", "8", "16"
    private string sharpenMode = "auto"; // "auto", "cas", "nis", "off"
    private double casSharpness = 0.5; // 0.0-1.0
    private bool lightingFilter = true; // On / Off
    private bool interiorPeakLimiter = true; // On / Off
    private string ultrawideSplit8 = "Auto"; // "Auto", "On", "Off"
    private bool recordLean = true; // On / Off
    private string audioLeadMs = "100"; // "100", "150", "200", "250"
    private string frameSpinMarginUs = "1500"; // "500", "1000", "1500", "2000", "2500", "3000"
    private string gpuUploadHeaps = "Auto"; // "Auto", "On", "Off"
    private string cardGiveBack = "Auto"; // "Auto", "On", "Off"
    private string streamThirdLive = "Auto"; // "Auto", "On", "Off"
    private string directReads = "Auto"; // "Auto", "On", "Off"

    // CPU Core-Count Detection & Developer Settings (v1.5.3)
    private int detectedPhysicalCores = 8;
    private string cpuProfile = "Auto"; // "Auto", "6-Core", "8-Core", "12+ Core"
    private bool optGiveBackRelief = true;  // LARP_OPT_GIVE_BACK_RELIEF (default On)
    private bool optPiecesSizeIndex = true; // LARP_OPT_PIECES_SIZE_INDEX (default On)
    private bool optStageFast = true;       // LARP_OPT_STAGE_FAST (default On)
    private bool optShadowTls = true;       // LARP_OPT_SHADOW_TLS (default On)
    private bool heapMergeGap = false;      // LARP_HEAP_MERGE_GAP (default Off)

    // Two-way synced controls.ini values
    private string mouseSensitivity = "1.0";
    private bool mouseInvertY = false;
    private bool wheelInvert = false;
    private bool vehicleAutoCenter = true;

    private sealed class KeybindDef
    {
        public readonly string IniKey;
        public readonly string AliasKey;
        public readonly string Label;
        public readonly string DefaultPrimary;
        public readonly string DefaultSecondary;
        public string Primary;
        public string Secondary;

        public KeybindDef(string iniKey, string aliasKey, string label, string defPrimary, string defSecondary)
        {
            IniKey = iniKey;
            AliasKey = aliasKey;
            Label = label;
            DefaultPrimary = defPrimary;
            DefaultSecondary = defSecondary;
            Primary = defPrimary;
            Secondary = defSecondary;
        }
    }

    private sealed class KeybindActionRow
    {
        public readonly string ActionLabel;
        public readonly string BindKey;

        public KeybindActionRow(string actionLabel, string bindKey)
        {
            ActionLabel = actionLabel;
            BindKey = bindKey;
        }
    }

    private sealed class KeybindCategoryDef
    {
        public readonly string Name;
        public readonly string ToolTip;
        public readonly KeybindActionRow[] Rows;

        public KeybindCategoryDef(string name, string toolTip, KeybindActionRow[] rows)
        {
            Name = name;
            ToolTip = toolTip;
            Rows = rows;
        }
    }

    private readonly KeybindDef[] keybindDefs = new KeybindDef[]
    {
        new KeybindDef("MoveUp", "move_up", "Move Forward", "W", ""),
        new KeybindDef("MoveDown", "move_down", "Move Backward", "S", ""),
        new KeybindDef("MoveLeft", "move_left", "Move Left", "A", ""),
        new KeybindDef("MoveRight", "move_right", "Move Right", "D", ""),
        new KeybindDef("LS", "crouch", "Run", "LCtrl", ""),
        new KeybindDef("A", "sprint", "Jump / Climb", "LShift", "Enter"),
        new KeybindDef("B", "reload", "Crouch", "R", "Backspace"),
        new KeybindDef("X", "jump", "Melee", "Space", ""),
        new KeybindDef("Y", "enter_vehicle", "Interact", "F", ""),
        new KeybindDef("LT", "aim_key", "Aim / Interact", "Mouse2", "Z"),
        new KeybindDef("RT", "shoot_key", "Shoot", "Mouse1", "X"),
        new KeybindDef("LB", "weapon_wheel", "Holster", "Tab", "Mouse4"),
        new KeybindDef("RB", "cover", "Cover", "Q", "Mouse5"),
        new KeybindDef("RS", "look_behind", "Look Behind", "Mouse3", "C"),
        new KeybindDef("Focus", "focus", "Focus (L3 + R3)", "CapsLock", ""),
        new KeybindDef("DpadUp", "dpad_up", "Cellphone", "Up", ""),
        new KeybindDef("DpadDown", "dpad_down", "Objective / Minimap", "Down", ""),
        new KeybindDef("DpadLeft", "dpad_left", "Radio Controls", "Left", "WheelUp"),
        new KeybindDef("DpadRight", "dpad_right", "Detonate Explosives", "Right", "WheelDown"),
        new KeybindDef("View", "view", "Map", "V", "M"),
        new KeybindDef("Menu", "menu", "Pause", "Esc", "P")
    };

    private readonly KeybindCategoryDef[] keybindCategories = new KeybindCategoryDef[]
    {
        new KeybindCategoryDef(
            "On Foot",
            "On-foot movement, combat, interaction, and gadgets.",
            new KeybindActionRow[]
            {
                new KeybindActionRow("Move Forward", "MoveUp"),
                new KeybindActionRow("Move Backward", "MoveDown"),
                new KeybindActionRow("Move Left", "MoveLeft"),
                new KeybindActionRow("Move Right", "MoveRight"),
                new KeybindActionRow("Run", "LS"),
                new KeybindActionRow("Jump / Climb", "A"),
                new KeybindActionRow("Crouch", "B"),
                new KeybindActionRow("Melee", "X"),
                new KeybindActionRow("Interact", "Y"),
                new KeybindActionRow("Aim / Interact", "LT"),
                new KeybindActionRow("Shoot", "RT"),
                new KeybindActionRow("Holster", "LB"),
                new KeybindActionRow("Cover", "RB"),
                new KeybindActionRow("Look Behind", "RS"),
                new KeybindActionRow("Focus (L3 + R3)", "Focus"),
                new KeybindActionRow("Cellphone", "DpadUp"),
                new KeybindActionRow("Radio Controls", "DpadLeft"),
                new KeybindActionRow("Objective / Minimap", "DpadDown"),
                new KeybindActionRow("Detonate Explosives", "DpadRight"),
                new KeybindActionRow("Map", "View"),
                new KeybindActionRow("Pause", "Menu")
            }),
        new KeybindCategoryDef(
            "Aiming",
            "Weapon aiming, zoom, shoulder switching, and explosives.",
            new KeybindActionRow[]
            {
                new KeybindActionRow("Aim / Interact", "LT"),
                new KeybindActionRow("Shoot", "RT"),
                new KeybindActionRow("Holster", "LB"),
                new KeybindActionRow("Cover", "RB"),
                new KeybindActionRow("Quick Swap Weapon", "Y"),
                new KeybindActionRow("Melee", "X"),
                new KeybindActionRow("Crouch", "B"),
                new KeybindActionRow("Run", "LS"),
                new KeybindActionRow("Zoom / Throw Path", "RS"),
                new KeybindActionRow("Focus (L3 + R3)", "Focus"),
                new KeybindActionRow("Zoom Scope In", "DpadUp"),
                new KeybindActionRow("Switch Shoulder", "DpadLeft"),
                new KeybindActionRow("Zoom Scope Out", "DpadDown"),
                new KeybindActionRow("Detonate Explosives", "DpadRight"),
                new KeybindActionRow("Map", "View"),
                new KeybindActionRow("Pause", "Menu")
            }),
        new KeybindCategoryDef(
            "Melee",
            "Close-quarters combat, lock-on, grapple, and dodging.",
            new KeybindActionRow[]
            {
                new KeybindActionRow("Move Forward", "MoveUp"),
                new KeybindActionRow("Move Backward", "MoveDown"),
                new KeybindActionRow("Move Left", "MoveLeft"),
                new KeybindActionRow("Move Right", "MoveRight"),
                new KeybindActionRow("Lock-On / Strafe", "LT"),
                new KeybindActionRow("Grapple", "RT"),
                new KeybindActionRow("Punch / Kick", "X"),
                new KeybindActionRow("Block / Dodge", "A"),
                new KeybindActionRow("Map", "View"),
                new KeybindActionRow("Pause", "Menu")
            }),
        new KeybindCategoryDef(
            "Vehicles",
            "Land and water vehicles: steering, acceleration, weapons, and lights.",
            new KeybindActionRow[]
            {
                new KeybindActionRow("Turn Left", "MoveLeft"),
                new KeybindActionRow("Turn Right", "MoveRight"),
                new KeybindActionRow("Pitch / Lean Forward", "MoveUp"),
                new KeybindActionRow("Pitch / Lean Back", "MoveDown"),
                new KeybindActionRow("Accelerate", "RT"),
                new KeybindActionRow("Brake / Reverse", "LT"),
                new KeybindActionRow("Handbrake", "A"),
                new KeybindActionRow("Exit Vehicle", "Y"),
                new KeybindActionRow("Shoot", "RB"),
                new KeybindActionRow("Holster", "LB"),
                new KeybindActionRow("Melee", "X"),
                new KeybindActionRow("Headlights", "B"),
                new KeybindActionRow("Horn / Nitrous", "LS"),
                new KeybindActionRow("Look Behind", "RS"),
                new KeybindActionRow("Focus (L3 + R3)", "Focus"),
                new KeybindActionRow("Cellphone", "DpadUp"),
                new KeybindActionRow("Indicate Left", "DpadLeft"),
                new KeybindActionRow("Objective / Minimap", "DpadDown"),
                new KeybindActionRow("Indicate Right", "DpadRight"),
                new KeybindActionRow("Map", "View"),
                new KeybindActionRow("Pause", "Menu")
            }),
        new KeybindCategoryDef(
            "Aircraft",
            "Airplanes and helicopters: pitch, roll, yaw, throttle, and undercarriage.",
            new KeybindActionRow[]
            {
                new KeybindActionRow("Pitch Down", "MoveUp"),
                new KeybindActionRow("Pitch Up", "MoveDown"),
                new KeybindActionRow("Roll Left", "MoveLeft"),
                new KeybindActionRow("Roll Right", "MoveRight"),
                new KeybindActionRow("Throttle Up", "RT"),
                new KeybindActionRow("Throttle Down", "LT"),
                new KeybindActionRow("Yaw Left", "X"),
                new KeybindActionRow("Yaw Right", "B"),
                new KeybindActionRow("Exit Vehicle", "Y"),
                new KeybindActionRow("Shoot", "RB"),
                new KeybindActionRow("Holster", "LB"),
                new KeybindActionRow("Undercarriage", "LS"),
                new KeybindActionRow("Look Behind", "RS"),
                new KeybindActionRow("Focus (L3 + R3)", "Focus"),
                new KeybindActionRow("Cellphone", "DpadUp"),
                new KeybindActionRow("Radio Controls", "DpadLeft"),
                new KeybindActionRow("Objective / Minimap", "DpadDown"),
                new KeybindActionRow("Partner Menu", "DpadRight"),
                new KeybindActionRow("Map", "View"),
                new KeybindActionRow("Pause", "Menu")
            }),
        new KeybindCategoryDef(
            "Bicycle",
            "Bicycles: pedaling, leaning, sprinting, bunnyhop, and bell.",
            new KeybindActionRow[]
            {
                new KeybindActionRow("Lean Forward", "MoveUp"),
                new KeybindActionRow("Lean Back", "MoveDown"),
                new KeybindActionRow("Turn Left", "MoveLeft"),
                new KeybindActionRow("Turn Right", "MoveRight"),
                new KeybindActionRow("Pedal / Move Forward", "RT"),
                new KeybindActionRow("Brake / Reverse", "LT"),
                new KeybindActionRow("Sprint", "A"),
                new KeybindActionRow("Bunnyhop", "B"),
                new KeybindActionRow("Dismount", "Y"),
                new KeybindActionRow("Shoot", "RB"),
                new KeybindActionRow("Holster", "LB"),
                new KeybindActionRow("Melee", "X"),
                new KeybindActionRow("Bell", "LS"),
                new KeybindActionRow("Look Behind", "RS"),
                new KeybindActionRow("Focus (L3 + R3)", "Focus"),
                new KeybindActionRow("Cellphone", "DpadUp"),
                new KeybindActionRow("Objective / Minimap", "DpadDown"),
                new KeybindActionRow("Partner Menu", "DpadRight"),
                new KeybindActionRow("Map", "View"),
                new KeybindActionRow("Pause", "Menu")
            }),
        new KeybindCategoryDef(
            "Swimming",
            "Surface and underwater movement, diving, and swimming combat.",
            new KeybindActionRow[]
            {
                new KeybindActionRow("Swim Forward", "MoveUp"),
                new KeybindActionRow("Swim Backward", "MoveDown"),
                new KeybindActionRow("Swim Left", "MoveLeft"),
                new KeybindActionRow("Swim Right", "MoveRight"),
                new KeybindActionRow("Swim Faster", "LS"),
                new KeybindActionRow("Dive", "RB"),
                new KeybindActionRow("Surface", "A"),
                new KeybindActionRow("Aim / Strafe", "LT"),
                new KeybindActionRow("Shoot", "RT"),
                new KeybindActionRow("Holster", "LB"),
                new KeybindActionRow("Melee", "X"),
                new KeybindActionRow("Look Behind", "RS"),
                new KeybindActionRow("Radio Controls", "DpadLeft"),
                new KeybindActionRow("Objective / Minimap", "DpadDown"),
                new KeybindActionRow("Partner Menu", "DpadRight"),
                new KeybindActionRow("Map", "View"),
                new KeybindActionRow("Pause", "Menu")
            }),
        new KeybindCategoryDef(
            "Parachute",
            "Skydiving and parachute controls, braking, and menus.",
            new KeybindActionRow[]
            {
                new KeybindActionRow("Dive / Pitch Forward", "MoveUp"),
                new KeybindActionRow("Pull Back / Glide", "MoveDown"),
                new KeybindActionRow("Turn Left", "MoveLeft"),
                new KeybindActionRow("Turn Right", "MoveRight"),
                new KeybindActionRow("Open Parachute", "A"),
                new KeybindActionRow("Detach Parachute", "Y"),
                new KeybindActionRow("Brake Left", "LT"),
                new KeybindActionRow("Brake Right", "RT"),
                new KeybindActionRow("Shoot", "RB"),
                new KeybindActionRow("Loadout", "LB"),
                new KeybindActionRow("Look Behind", "RS"),
                new KeybindActionRow("Waink App", "DpadUp"),
                new KeybindActionRow("Radio Menu", "DpadLeft"),
                new KeybindActionRow("Quick Navigation", "DpadDown"),
                new KeybindActionRow("Partner Menu", "DpadRight"),
                new KeybindActionRow("Map", "View"),
                new KeybindActionRow("Pause", "Menu")
            })
    };

    private string selectedKeybindCategory = "On Foot";
    private KeybindDef capturingBindDef = null;
    private int capturingBindSlot = -1; // 0 = primary, 1 = secondary
    private Border keybindCaptureBanner = null;
    private TextBlock lblKeybindCapturePrompt = null;
    private readonly Dictionary<string, Button> keybindCategoryPills = new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, StackPanel> keybindCategoryPanels = new Dictionary<string, StackPanel>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Button>> keybindBadgeButtons = new Dictionary<string, List<Button>>(StringComparer.OrdinalIgnoreCase);

    // Two-way synced F10 settings (data\7952987A\settings.ini)
    private readonly Dictionary<string, string> f10Values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ComboBox> f10Combos = new Dictionary<string, ComboBox>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> unknownIniEntries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private DateTime lastIniWriteUtc = DateTime.MinValue;
    private bool suppressSync = false;

    // Warmup state & smoothed ETA tracking
    private Process warmupProcess = null;
    private bool warmupRunning = false;
    private bool warmupCountingBlobs = false;
    private readonly object warmupLock = new object();
    private DispatcherTimer warmupTimer = null;
    private DateTime warmupStartUtc;
    private DateTime warmupLastSampleUtc;
    private long warmupStartBlobs = 0;
    private long warmupLastBlobs = 0;
    private long warmupCurrentDone = 0;
    private long warmupTotalTarget = 60000;
    private double warmupSmoothedRate = 0.0;

    // Auto-download DLL state
    private bool dllDownloadRunning = false;
    private bool dllDeleteRunning = false;
    private bool d3dAutoRepairAttempted = false;
    private readonly object agilityCacheLock = new object();
    private AgilitySdkCacheEntry agilitySdkCache = null;

    private const string XessSdkArchiveUrl = "https://github.com/intel/xess/archive/refs/tags/v3.0.2.zip";

    private enum ManagedDllGroup
    {
        AgilitySdk,
        Sdl3,
        FidelityFx,
        XeSs
    }

    private sealed class ManagedDllSpec
    {
        public readonly string Id;
        public readonly string FileName;
        public readonly string RoleLabel;
        public readonly string SubDir;
        public readonly ManagedDllGroup Group;
        public readonly bool RequiredForLaunch;

        public ManagedDllSpec(string id, string fileName, string roleLabel, string subDir, ManagedDllGroup group, bool requiredForLaunch)
        {
            Id = id;
            FileName = fileName;
            RoleLabel = roleLabel;
            SubDir = subDir;
            Group = group;
            RequiredForLaunch = requiredForLaunch;
        }
    }

    private sealed class ManagedDllRowUi
    {
        public ManagedDllSpec Spec;
        public Border StatusPill;
        public TextBlock StatusPillText;
        public Button DownloadButton;
        public Button DeleteButton;
    }

    private static readonly ManagedDllSpec[] ManagedDllSpecs = new ManagedDllSpec[]
    {
        new ManagedDllSpec("d3d12core", "D3D12Core.dll", "DirectX 12 Agility SDK 1.620.2 Core", "D3D12", ManagedDllGroup.AgilitySdk, true),
        new ManagedDllSpec("d3d12sdklayers", "d3d12SDKLayers.dll", "DirectX 12 Agility SDK 1.620.2 SDK Layers", "D3D12", ManagedDllGroup.AgilitySdk, true),
        new ManagedDllSpec("sdl3", "SDL3.dll", "SDL3 Controller & DualSense Input Runtime", "", ManagedDllGroup.Sdl3, false),
        new ManagedDllSpec("fsr_loader", "amd_fidelityfx_loader_dx12.dll", "AMD FidelityFX DX12 Loader", "fsr", ManagedDllGroup.FidelityFx, false),
        new ManagedDllSpec("fsr_upscaler", "amd_fidelityfx_upscaler_dx12.dll", "AMD FidelityFX Super Resolution (FSR 3.1 / 4)", "fsr", ManagedDllGroup.FidelityFx, false),
        new ManagedDllSpec("fsr_fg", "amd_fidelityfx_framegeneration_dx12.dll", "AMD FidelityFX Frame Generation", "fsr", ManagedDllGroup.FidelityFx, false),
        new ManagedDllSpec("xess_sr", "libxess.dll", "Intel XeSS 3.0.2 Super Resolution", "xess", ManagedDllGroup.XeSs, false),
        new ManagedDllSpec("xess_fg", "libxess_fg.dll", "Intel XeSS 3.0.2 Frame Generation", "xess", ManagedDllGroup.XeSs, false),
        new ManagedDllSpec("xell", "libxell.dll", "Intel XeLL 1.3.2 Low Latency", "xess", ManagedDllGroup.XeSs, false)
    };

    private sealed class AgilitySdkCacheEntry
    {
        public string Key;
        public int ExpectedSdk;
        public bool Ok;
        public bool Mismatch;
        public bool CoreOk;
        public bool LayersOk;
        public string CheckLabel;
        public string VersionTag;
    }

    // Auto-updater state
    private bool updateCheckRunning = false;
    private bool updateUserInitiated = false;
    private bool updateInstallRunning = false;
    private string pendingUpdateVersion = null;
    private string pendingUpdateUrl = null;
    private string pendingUpdateAssetName = null;
    private string pendingUpdateSha256 = null;
    private string pendingUpdateChecksumsUrl = null;

    // Navigation & pages
    private readonly Dictionary<string, Border> navItems = new Dictionary<string, Border>();
    private readonly Dictionary<string, UIElement> pages = new Dictionary<string, UIElement>();
    private ContentControl pageHost;
    private TextBlock lblSidebarStatus;
    private Border dotSidebarStatus;
    private TextBlock lblSidebarVersion;
    private Border badgeSidebarUpdate;
    private TextBlock lblSidebarUpdateText;
    private string activeTab = "Play";

    // Play page controls
    private Button btnPlayPrimary;
    private TextBlock lblPlaySummary;
    private TextBlock lblPlayFeedback;
    private WrapPanel pnlPlayStatusPills;
    private Border cardPlayUpdateBanner;
    private TextBlock lblPlayUpdateBannerText;
    private Border cardPlayPagefileBanner;
    private TextBlock lblPlayPagefileBannerText;
    private Border cardPlayXessNotice;
    private TextBlock lblPlayXessNoticeText;
    private Button btnPlayDownloadXess;
    private bool xessDownloadRunning = false;
    private bool pagefileBannerDismissed = false;
    private readonly List<Button> playConsoleBtns = new List<Button>();
    private readonly List<Button> playRtBtns = new List<Button>();
    private ComboBox cmbQuickRes;
    private TextBlock lblQuickFsrQuality;
    private ComboBox cmbQuickFsr;
    private TextBlock lblQuickFsrVersion;
    private ComboBox cmbQuickFsrVersion;
    private ComboBox cmbQuickFrameGen;
    private ComboBoxItem cbiQuickFsr4Fg;
    private TextBlock lblQuickFgWarn;
    private ComboBox cmbQuickSharpen;
    private TextBlock lblQuickCasStrength;
    private ComboBox cmbQuickCasStrength;
    private ComboBox cmbQuickFps;
    private TextBox txtSettingsCustomRes;
    private Button btnPlayPreset;
    private Button btnPlayWarmup;
    private Border cardPlayWarmup;
    private ProgressBar pbPlayWarmup;
    private TextBlock lblPlayWarmupStatus;
    private TextBlock lblPlayWarmupEta;
    private CheckBox chkPlayViseMenu;
    private CheckBox chkPlaySpotifyRadio;
    private CheckBox chkPlaySkipIntro;
    private long? cachedCacheMb = null;
    private bool cacheScanRunning = false;
    private bool cacheClearRunning = false;
    private bool startupDiscoveryPending = true;
    private bool agilityScanRunning = false;
    private readonly object cacheStampLock = new object();
    private string cachedLarpStampKey = null;
    private string cachedLarpStampValue = null;

    // Async save status cache
    private bool saveScanRunning = false;
    private bool saveScanCompleted = false;
    private bool saveOpRunning = false;
    private bool cachedHasSaves = false;
    private bool cachedHasStorage = false;
    private DateTime cachedSaveLatestTime = DateTime.MinValue;
    private int cachedBackupCount = 0;
    private string cachedLatestBackupName = "";

    // Setup page controls
    private TextBox txtGameDir;
    private TextBlock lblResolvedExe;
    private ComboBox cmbSetupAdapter;
    private StackPanel pnlChecks;
    private TextBlock lblSetupCacheSize;
    private TextBlock lblSetupFeedback;
    private ComboBox cmbSetupThreads;
    private Button btnSetupWarmup;
    private Button btnSetupRecheck;
    private Button btnSetupClearCache;
    private bool setupRecheckRunning = false;
    private ProgressBar pbSetupWarmup;
    private TextBlock lblSetupWarmupStatus;
    private TextBlock lblSetupWarmupEta;
    private TextBox txtWarmupLog;
    private TextBlock lblManagedDllsHeader;
    private Border barManagedDllSummary;
    private TextBlock lblManagedDllSummary;
    private StackPanel pnlManagedDllExpandBody;
    private bool managedDllsUserExpanded = false;
    private Button btnDownloadDlls;
    private ProgressBar pbDllDownload;
    private TextBlock lblDllDownloadStatus;
    private StackPanel pnlManagedDlls;
    private readonly List<ManagedDllRowUi> managedDllRows = new List<ManagedDllRowUi>();
    private TextBlock lblUpdateCurrentVer;
    private TextBlock lblUpdateStatus;
    private Button btnCheckUpdate;
    private Button btnInstallUpdate;
    private ProgressBar pbAppUpdate;
    private CheckBox chkAutoUpdates;

    // Saves page controls
    private TextBlock lblSaveStatus;
    private TextBlock lblBackupCount;
    private TextBlock lblSaveFeedback;

    // Input page controls
    private readonly Dictionary<string, Button> inputModeBtns = new Dictionary<string, Button>(StringComparer.OrdinalIgnoreCase);
    private StackPanel pnlInputDynamic;

    // Settings page controls
    private readonly Dictionary<string, Button> settingsCatBtns = new Dictionary<string, Button>();
    private readonly Dictionary<string, UIElement> f10Rows = new Dictionary<string, UIElement>(StringComparer.OrdinalIgnoreCase);
    private Button btnSettingsPreset;
    private Button btnResetAdv;
    private StackPanel pnlSettingsContent;
    private TextBox txtSettingsSearch;
    private DispatcherTimer settingsSearchTimer;
    private ComboBox cmbSettingsGraphicsProfile;
    private CheckBox chkSettingsHwRt;
    private UIElement rowSettingsHdrPaperWhite;
    private ComboBox cmbSettingsHdrPaperWhite;
    private UIElement rowSettingsHdrPeakNits;
    private ComboBox cmbSettingsHdrPeakNits;
    private UIElement rowSettingsCasSharpness;
    private Slider sldSettingsCasSharpness;
    private UIElement rowSettingsFsrVersion;
    private ComboBox cmbSettingsFsrVersion;
    private UIElement rowSettingsPsoWait;
    private ComboBox cmbSettingsPsoWait;
    private UIElement rowSettingsAntiLag2Fg;
    private CheckBox chkSettingsAntiLag2Fg;
    private CheckBox chkWeatherFix;
    private CheckBox chkSettingsSkipIntro;
    private ComboBox cmbSettingsTheme;
    private bool advancedExpanderOpen = false;
    private string activeSettingsGroup = "General";

    // PS5 Pro [untested] overrides (written when PS5 Pro is selected; reset to default when switching away)
    private static readonly string[,] Ps5ProUntestedOverrides = new string[,]
    {
        { "global_illumination_quality", "high" },
        { "bvh_quality", "ultra" },
        { "rt_directional_shadows", "high" },
        { "rt_local_shadows", "high" },
        { "rt_lod_light_shadows", "on" },
        { "directional_shadow_quality", "low" },
        { "local_shadow_quality", "low" },
        { "shadow_alpha_shadow_quality", "high" }
    };

    // Choice tables matching crates/larp-game/src/settings.rs (strictly AMD / non-NVIDIA)
    private static readonly string[] Qual4 = new string[] { "default", "low", "medium", "high", "ultra" };
    private static readonly string[] OffOn = new string[] { "default", "off", "on" };
    private static readonly string[] Dist7 = new string[] { "default", "0.25", "0.5", "0.75", "1", "1.5", "2", "4" };
    private static readonly string[] Zero3 = new string[] { "default", "0", "1", "2", "3" };
    private static readonly string[] Zero4 = new string[] { "default", "0", "1", "2", "3", "4" };
    private static readonly string[] Gamma31 = BuildRangeChoices(0, 30);
    private static readonly string[] FpsChoices = new string[] { "Default (F10)", "30", "40", "45", "60", "120", "240" };
    private static readonly string[] PreloadThreadChoices = new string[] { "Auto", "low", "medium", "high", "max" };
    private static readonly string[] ResolutionChoices = new string[]
    {
        "default",
        // 16:9
        "3840x2160", "2560x1440", "1920x1080", "1664x936", "1280x720",
        // 16:10
        "3840x2400", "2560x1600", "1920x1200",
        // 21:9
        "5120x2160", "3840x1600", "3440x1440", "2560x1080",
        // 32:9
        "7680x2160", "5120x1440", "3840x1080"
    };
    private static readonly string[] HudPlacementChoices = new string[] { "default", "centered", "screen edges" };
    private static readonly string[] HudScaleChoices = new string[] { "default", "50%", "75%", "100%", "125%", "150%" };
    private static readonly string[] FsrQualityRawChoices = new string[] { "default", "native", "ultra quality", "quality", "balanced", "performance", "ultra performance" };

    private static string[] BuildRangeChoices(int min, int max)
    {
        string[] arr = new string[(max - min) + 2];
        arr[0] = "default";
        for (int i = min; i <= max; i++)
            arr[(i - min) + 1] = i.ToString(CultureInfo.InvariantCulture);
        return arr;
    }

    // Complete F10 options matching crates/larp-game/src/settings.rs (without NVIDIA/DLSS/Reflex)
    private static readonly F10Option[] AllF10Options = new F10Option[]
    {
        // ==================== [picture] ====================
        new F10Option("picture", "language", "Picture", "Overlay Language", new string[] { "default", "en", "de", "fr", "pl", "tr", "zh-CN", "zh-TW" }),
        new F10Option("picture", "resolution", "Picture", "Output Resolution", ResolutionChoices),
        new F10Option("picture", "hud_placement", "Picture", "HUD Placement", HudPlacementChoices),
        new F10Option("picture", "hud_scale", "Picture", "HUD Scale", HudScaleChoices),
        new F10Option("picture", "frame_rate", "Picture", "Frame-rate Cap (F10)", new string[] { "default", "30", "40", "60" }),
        new F10Option("picture", "upscaler", "Picture", "Upscaler", new string[] { "default", "off", "fsr", "xess" }),
        new F10Option("picture", "upscaler_mode", "Picture", "FSR Quality Mode", FsrQualityRawChoices),
        new F10Option("picture", "upscaler_sharpening", "Picture", "Upscaler Sharpening", new string[] { "default", "off", "0.1", "0.2", "0.3", "0.4", "0.5", "0.6", "0.7", "0.8", "0.9", "1" }),
        new F10Option("picture", "sharpen_mode", "Picture", "Sharpening Mode", new string[] { "default", "auto", "CAS", "NIS", "off" }),
        new F10Option("picture", "cas_sharpness", "Picture", "CAS Sharpness", new string[] { "default", "0.0", "0.1", "0.2", "0.3", "0.4", "0.5", "0.6", "0.7", "0.8", "0.9", "1.0" }),
        new F10Option("picture", "anisotropy", "Picture", "Anisotropic Filtering", new string[] { "default", "auto", "2x", "4x", "8x", "16x" }),
        new F10Option("picture", "lighting_filter", "Picture", "Pre-Upscale Firefly Filter", OffOn),
        new F10Option("picture", "interior_fix", "Picture", "Interior Peak Limiter", OffOn),
        new F10Option("picture", "exposure", "Picture", "Exposure (EV)", new string[] { "default", "-2.0", "-1.5", "-1.0", "-0.75", "-0.5", "-0.25", "0.0", "+0.25", "+0.5", "+0.75", "+1.0", "+1.5", "+2.0" }),
        new F10Option("picture", "borderless", "Picture", "Borderless Fullscreen (F10)", OffOn),
        new F10Option("picture", "hdr", "Picture", "HDR10 Output", OffOn),
        new F10Option("picture", "hdr_paper_white", "Picture", "HDR Paper White (nits)", new string[] { "default", "80", "100", "120", "150", "203", "250", "300", "400", "500" }),
        new F10Option("picture", "hdr_peak_nits", "Picture", "HDR Peak Brightness (nits)", new string[] { "default", "400", "600", "800", "1000", "1500", "2000", "4000" }),
        new F10Option("picture", "first_person", "Picture", "First-Person View (F8)", OffOn),
        new F10Option("picture", "darner_mouse", "Picture", "Mouse & Keyboard (Darner)", OffOn),
        new F10Option("picture", "weather_fix", "Picture", "Dynamic Weather Fix (Experimental)", OffOn),
        new F10Option("picture", "depth_of_field", "Picture", "ScreenFX: Depth of Field", OffOn),
        new F10Option("picture", "vignette", "Picture", "ScreenFX: Vignette", OffOn),
        new F10Option("picture", "film_grain", "Picture", "ScreenFX: Film Grain", OffOn),
        new F10Option("picture", "lens_flares", "Picture", "ScreenFX: Lens Flares", OffOn),
        new F10Option("picture", "scaling_mode", "Picture", "Render Scale (Title's)", new string[] { "default", "1/1", "1/2", "2/3", "3/4", "4/5", "5/6", "7/8", "9/10", "11/12", "14/15", "29/30" }),
        new F10Option("picture", "taa", "Picture", "Temporal Anti-Aliasing (TAA)", new string[] { "default", "0", "1", "2" }),
        new F10Option("picture", "motion_blur", "Picture", "Motion Blur", OffOn),
        new F10Option("picture", "motion_blur_limit", "Picture", "Motion Blur Limit", new string[] { "default", "4", "8", "12", "16", "24", "32" }),
        new F10Option("picture", "motion_blur_scale", "Picture", "Motion Blur Scale", new string[] { "default", "0.25", "0.5", "0.75", "1", "1.5", "2" }),
        new F10Option("picture", "gamma", "Picture", "Gamma (15 = 2.4)", Gamma31),
        new F10Option("picture", "sync_interval", "Picture", "Sync Interval", new string[] { "default", "1", "2", "3", "4" }),

        // Frame Generation & Low Latency ([picture])
        new F10Option("picture", "frame_generation", "Frame Gen", "Frame Generation", new string[] { "default", "off", "2x", "3x", "4x" }),
        new F10Option("picture", "frame_generator", "Frame Gen", "Frame Generator Backend", new string[] { "default", "fsr", "xess" }),
        new F10Option("picture", "antilag2", "Frame Gen", "AMD Anti-Lag 2", OffOn),

        // Textures ([picture])
        new F10Option("picture", "texture_detail", "Textures", "Texture Detail", new string[] { "default", "full", "1 level down", "2 levels down" }),

        // ==================== [untested] ====================
        // Distance & LOD
        new F10Option("untested", "lod_scale", "Distance & LOD", "Object Detail Distance", Dist7),
        new F10Option("untested", "grass_lod", "Distance & LOD", "Grass Detail Distance", Dist7),
        new F10Option("untested", "small_cull_threshold", "Distance & LOD", "Small Object Cull Size", new string[] { "default", "0", "0.5", "1", "2", "4" }),
        new F10Option("untested", "imposter_quality", "Distance & LOD", "Imposter Quality", Qual4),
        new F10Option("untested", "vehicle_lod_bias", "Distance & LOD", "Vehicle Detail Bias", new string[] { "default", "-1", "-0.5", "0", "0.5", "1" }),
        new F10Option("untested", "vehicle_hd_count", "Distance & LOD", "High-Detail Vehicles", new string[] { "default", "0", "1", "2", "3", "4", "6", "8" }),

        // Quality
        new F10Option("untested", "vrs_enabled", "Quality", "Variable-Rate Shading (VRS)", OffOn),
        new F10Option("untested", "graphics_quality_preset", "Quality", "Graphics Quality Preset", Zero3),
        new F10Option("untested", "lighting_quality", "Quality", "Lighting Quality", Qual4),
        new F10Option("untested", "global_illumination_quality", "Quality", "Global Illumination Quality", Qual4),
        new F10Option("untested", "particle_quality", "Quality", "Particle Quality", Qual4),
        new F10Option("untested", "subsurface_scatter_quality", "Quality", "Subsurface Scattering", Qual4),
        new F10Option("untested", "tessellation", "Quality", "Tessellation", Qual4),
        new F10Option("untested", "alpha_transmission", "Quality", "Light Through Thin Surfaces", Qual4),
        new F10Option("untested", "decal_quality", "Quality", "Decal Quality", Qual4),
        new F10Option("untested", "deepsurface_quality", "Quality", "Deep Surface Quality", Qual4),
        new F10Option("untested", "fur_display_quality", "Quality", "Fur Display Quality", Qual4),
        new F10Option("untested", "hair_simulation_quality", "Quality", "Hair Simulation Quality", Qual4),
        new F10Option("untested", "hair_gpu_memory_budget", "Quality", "Hair Memory Budget", Qual4),
        new F10Option("untested", "pom_quality", "Quality", "Parallax Occlusion Quality", Qual4),
        new F10Option("untested", "tree_quality", "Quality", "Tree Quality", Qual4),
        new F10Option("untested", "tree_tessellation_enabled", "Quality", "Tree Tessellation", OffOn),
        new F10Option("untested", "damage_models_enabled", "Quality", "Damage Models", OffOn),
        new F10Option("untested", "timecycle_quality", "Quality", "Time-of-Day Quality", Qual4),
        new F10Option("untested", "lens_flares_screen_res_div_exponent", "Quality", "Lens Flare Resolution Shift", Zero4),
        new F10Option("untested", "ssro_sample_count", "Quality", "Screen-Space Samples", new string[] { "default", "1", "2", "4", "8" }),
        new F10Option("untested", "sharpen_intensity", "Quality", "Sharpening Strength (Adv.)", new string[] { "default", "0", "0.25", "0.5", "0.75", "1", "1.25", "1.5", "2" }),
        new F10Option("untested", "map_msaa", "Quality", "Map Multisampling", OffOn),
        new F10Option("untested", "async_compute_enabled", "Quality", "Asynchronous Compute", OffOn),
        new F10Option("untested", "transfer_queues_enabled", "Quality", "Transfer Queues", OffOn),
        new F10Option("untested", "desired_fps", "Quality", "Desired Frame Rate", new string[] { "default", "30", "40", "60" }),

        // Shadows & RT
        new F10Option("untested", "bvh_quality", "Shadows & RT", "Ray-Tracing Structure Quality", Qual4),
        new F10Option("untested", "rt_directional_shadows", "Shadows & RT", "Ray-Traced Sun Shadows", Qual4),
        new F10Option("untested", "rt_local_shadows", "Shadows & RT", "Ray-Traced Local Shadows", Qual4),
        new F10Option("untested", "rt_dynamic_shadows", "Shadows & RT", "Ray-Traced Moving Shadows", OffOn),
        new F10Option("untested", "rt_lod_light_shadows", "Shadows & RT", "Ray-Traced Distant Lights", OffOn),
        new F10Option("untested", "directional_shadow_quality", "Shadows & RT", "Sun Shadow Quality", Qual4),
        new F10Option("untested", "local_shadow_quality", "Shadows & RT", "Local Shadow Quality", Qual4),
        new F10Option("untested", "directional_screen_space_shadow_quality", "Shadows & RT", "Sun Screen-Space Shadows", Zero3),
        new F10Option("untested", "shadow_soft_shadows", "Shadows & RT", "Soft Shadows", Qual4),
        new F10Option("untested", "shadow_long_shadows", "Shadows & RT", "Long Shadows", OffOn),
        new F10Option("untested", "shadow_particle_shadows", "Shadows & RT", "Particle Shadows", OffOn),
        new F10Option("untested", "shadow_grass_shadows", "Shadows & RT", "Grass Shadows", Qual4),
        new F10Option("untested", "shadow_alpha_shadow_quality", "Shadows & RT", "See-Through Shadow Quality", Qual4),
        new F10Option("untested", "shadow_alpha_tinted_shadows", "Shadows & RT", "Tinted See-Through Shadows", OffOn),
        new F10Option("untested", "world_height_shadow_quality", "Shadows & RT", "Height-Map Shadow Quality", Zero3),

        // Water & Reflections
        new F10Option("untested", "reflection_quality", "Water & Reflections", "Reflection Quality", Qual4),
        new F10Option("untested", "mirror_quality", "Water & Reflections", "Mirror Quality", Qual4),
        new F10Option("untested", "water_reflection_ssr", "Water & Reflections", "Water Screen-Space Reflection", OffOn),
        new F10Option("untested", "water_reflection_res_x", "Water & Reflections", "Water Reflection Width", new string[] { "default", "256", "512", "1024", "2048" }),
        new F10Option("untested", "water_reflection_res_y", "Water & Reflections", "Water Reflection Height", new string[] { "default", "128", "256", "512", "1024" }),
        new F10Option("untested", "water_quality", "Water & Reflections", "Water Quality", Qual4),
        new F10Option("untested", "water_lighting_quality", "Water & Reflections", "Water Lighting Quality", Qual4),
        new F10Option("untested", "water_simulation_quality", "Water & Reflections", "Water Simulation Quality", Qual4),
        new F10Option("untested", "water_surface_wave_sim_quality", "Water & Reflections", "Water Wave Simulation", Qual4),
        new F10Option("untested", "water_tessellation_quality", "Water & Reflections", "Water Tessellation", Qual4),
        new F10Option("untested", "volumetrics_quality", "Water & Reflections", "Volumetrics Quality", Qual4),
        new F10Option("untested", "volumetrics_lighting_quality", "Water & Reflections", "Volumetric Lighting Quality", Qual4),
        new F10Option("untested", "volumetrics_raymarch_resolution_unclamped", "Water & Reflections", "Volumetric Full Resolution", OffOn),

        // Textures
        new F10Option("untested", "texture_quality", "Textures", "Texture Quality", Qual4),
        new F10Option("untested", "texture_streaming_quality", "Textures", "Texture Streaming Quality", Qual4),
        new F10Option("untested", "manual_mip_bias", "Textures", "Texture Level Bias", new string[] { "default", "-2", "-1", "-0.5", "0", "0.5", "1" }),
        new F10Option("untested", "decoration_resolution_shift", "Textures", "Decoration Texture Shift", Zero3),
        new F10Option("untested", "max_tex_upgrades_per_frame", "Textures", "Texture Upgrades a Frame", new string[] { "default", "1", "2", "5", "10", "20", "40" }),
        new F10Option("untested", "ped_max_texture_quality", "Textures", "People Texture Limit", Qual4),
        new F10Option("untested", "ped_prop_max_texture_quality", "Textures", "People Props Texture Limit", Qual4),
        new F10Option("untested", "vehicle_max_texture_quality", "Textures", "Vehicle Texture Limit", Qual4),
        new F10Option("untested", "weapon_max_texture_quality", "Textures", "Weapon Texture Limit", Qual4),
        new F10Option("untested", "tex_lod_scale_global", "Textures", "Texture Distance, All", Dist7),
        new F10Option("untested", "tex_lod_scale_mat_high", "Textures", "Texture Distance, High Mat.", new string[] { "default", "0.0625", "0.125", "0.1875", "0.25", "0.375", "0.5", "1" }),
        new F10Option("untested", "tex_lod_scale_mat_med", "Textures", "Texture Distance, Medium Mat.", new string[] { "default", "0.125", "0.25", "0.375", "0.5", "0.75", "1", "2" }),
        new F10Option("untested", "tex_lod_scale_mat_low", "Textures", "Texture Distance, Low Mat.", Dist7),
        new F10Option("untested", "tex_lod_scale_buildings", "Textures", "Texture Distance, Buildings", Dist7),
        new F10Option("untested", "tex_lod_scale_objects", "Textures", "Texture Distance, Objects", Dist7),
        new F10Option("untested", "tex_lod_scale_hd", "Textures", "Texture Distance, HD Models", Dist7),
        new F10Option("untested", "tex_lod_scale_orphan_hd", "Textures", "Texture Distance, Lone HD", Dist7),
        new F10Option("untested", "tex_lod_scale_lod", "Textures", "Texture Distance, Distant", new string[] { "default", "0.5", "1", "1.5", "2", "3", "4", "8" }),
        new F10Option("untested", "tex_lod_scale_slod1", "Textures", "Texture Distance, Far 1", new string[] { "default", "1", "2", "3", "4", "6", "8", "16" }),
        new F10Option("untested", "tex_lod_scale_slod2", "Textures", "Texture Distance, Far 2", new string[] { "default", "2", "4", "6", "8", "12", "16", "32" }),
        new F10Option("untested", "tex_lod_scale_slod3", "Textures", "Texture Distance, Far 3", new string[] { "default", "4", "8", "12", "16", "24", "32", "64" }),
        new F10Option("untested", "tex_lod_scale_slod4", "Textures", "Texture Distance, Far 4", new string[] { "default", "8", "16", "24", "32", "48", "64", "128" })
    };

    private SanLauncherWindow(bool headlessSync)
    {
        baseDir = AppDomain.CurrentDomain.BaseDirectory;
        cfgPath = System.IO.Path.Combine(baseDir, "launcher.cfg");
        LoadLauncherConfig();
    }

    public SanLauncherWindow()
    {
        baseDir = AppDomain.CurrentDomain.BaseDirectory;
        cfgPath = System.IO.Path.Combine(baseDir, "launcher.cfg");
        settingsIniPath = System.IO.Path.Combine(baseDir, "data", "7952987A", "settings.ini");

        DetectSystemMemory();
        detectedPhysicalCores = DetectPhysicalCoreCount();
        LoadLauncherConfig();
        ApplyViseRuntimeState(System.IO.Path.Combine(baseDir, "bin"), false);
        ApplySpotifyRadioRuntimeState(baseDir, false);
        LoadSettingsIni();
        ApplySilentDefaultsIfUnset();
        LoadControlsIni();

        Title = "San AMD-Enhanced Launcher v" + GetCurrentAppVersion();
        LoadEmbeddedWindowIcon();
        Width = 1020;
        Height = 690;
        MinWidth = 920;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        TextOptions.SetTextFormattingMode(this, TextFormattingMode.Display);
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.HighQuality);

        ApplyThemeResources();
        InstallGlobalControlStyles();
        SetResourceReference(BackgroundProperty, "BgApp");
        SetResourceReference(ForegroundProperty, "FgPrimary");
        SourceInitialized += delegate { ApplyTitleBarTheme(); };
        Loaded += delegate { StartStartupDiscovery(); };
        Activated += delegate { ReloadSettingsIniIfChanged(); };
        PreviewKeyDown += OnWindowPreviewKeyDownForBind;
        PreviewMouseDown += OnWindowPreviewMouseDownForBind;
        PreviewMouseWheel += OnWindowPreviewMouseWheelForBind;
        Closing += delegate { windowClosing = true; StopWarmupIfRunning(); };
        Closed += delegate
        {
            try
            {
                if (sysPrefHandler != null)
                    SystemEvents.UserPreferenceChanged -= sysPrefHandler;
            }
            catch { }
        };

        sysPrefHandler = new UserPreferenceChangedEventHandler(OnSystemUserPreferenceChanged);
        try { SystemEvents.UserPreferenceChanged += sysPrefHandler; } catch { }

        Grid root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(224) });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        root.Children.Add(BuildSidebar());

        pageHost = new ContentControl { Margin = new Thickness(0) };
        Grid.SetColumn(pageHost, 1);
        root.Children.Add(pageHost);

        Content = root;

        pages["Play"] = BuildPlayPage();

        SwitchTab("Play");
        TriggerCacheSizeScan();
        TriggerSaveStatusScan();
        if (autoCheckUpdates)
            CheckForUpdates(false);
    }

    private void LoadEmbeddedWindowIcon()
    {
        try
        {
            string exePath = typeof(SanLauncherWindow).Assembly.Location;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                exePath = Process.GetCurrentProcess().MainModule.FileName;
            if (string.IsNullOrEmpty(exePath) || !File.Exists(exePath))
                return;

            // ExtractAssociatedIcon owns its HICON handle and frees it via Dispose().
            using (System.Drawing.Icon appIcon = System.Drawing.Icon.ExtractAssociatedIcon(exePath))
            {
                if (appIcon == null || appIcon.Handle == IntPtr.Zero) return;
                System.Windows.Media.Imaging.BitmapSource src = Imaging.CreateBitmapSourceFromHIcon(
                    appIcon.Handle,
                    Int32Rect.Empty,
                    System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                Icon = src;
            }
        }
        catch { }
    }

    // ==================== GPU, MEMORY & FSR VERSION DETECTION ====================
    private void DetectSystemMemory()
    {
        try
        {
            MEMORYSTATUSEX st = new MEMORYSTATUSEX();
            if (GlobalMemoryStatusEx(st) && st.ullTotalPhys > 0)
                detectedRamMb = st.ullTotalPhys / (1024UL * 1024UL);
        }
        catch { }
    }

    private static bool TryQuerySystemCommit(out double totalPhysGb, out double totalCommitGb, out double availCommitGb, out double pagefileGb)
    {
        totalPhysGb = 0.0;
        totalCommitGb = 0.0;
        availCommitGb = 0.0;
        pagefileGb = 0.0;
        try
        {
            MEMORYSTATUSEX st = new MEMORYSTATUSEX();
            if (!GlobalMemoryStatusEx(st) || st.ullTotalPhys == 0)
                return false;
            const double GiB = 1073741824.0;
            totalPhysGb = st.ullTotalPhys / GiB;
            totalCommitGb = st.ullTotalPageFile / GiB;
            availCommitGb = st.ullAvailPageFile / GiB;
            pagefileGb = (st.ullTotalPageFile > st.ullTotalPhys)
                ? ((st.ullTotalPageFile - st.ullTotalPhys) / GiB)
                : 0.0;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void OpenWindowsVirtualMemorySettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo
            {
                FileName = "SystemPropertiesPerformance.exe",
                UseShellExecute = true
            });
        }
        catch
        {
            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = "rundll32.exe",
                    Arguments = "shell32.dll,Control_RunDLL sysdm.cpl,,3",
                    UseShellExecute = true
                });
            }
            catch { }
        }
    }

    private static ulong ReadRegistryVramMb(RegistryKey k)
    {
        try
        {
            object qw = k.GetValue("HardwareInformation.qwMemorySize");
            if (qw is byte[])
            {
                byte[] b = (byte[])qw;
                if (b.Length >= 8)
                    return BitConverter.ToUInt64(b, 0) / (1024UL * 1024UL);
                if (b.Length == 4)
                    return BitConverter.ToUInt32(b, 0) / (1024UL * 1024UL);
            }
            else if (qw is long)
            {
                long val = (long)qw;
                if (val > 0) return ((ulong)val) / (1024UL * 1024UL);
            }
            else if (qw is int)
            {
                int val = (int)qw;
                if (val > 0) return ((ulong)(uint)val) / (1024UL * 1024UL);
            }

            object dw = k.GetValue("HardwareInformation.MemorySize");
            if (dw is int)
            {
                uint val = (uint)(int)dw;
                if (val > 0) return val / (1024UL * 1024UL);
            }
            else if (dw is byte[])
            {
                byte[] b = (byte[])dw;
                if (b.Length >= 4)
                    return BitConverter.ToUInt32(b, 0) / (1024UL * 1024UL);
            }
        }
        catch { }
        return 0;
    }

    private static int ReadRegistryDword(RegistryKey k, string name, out uint value)
    {
        value = 0;
        try
        {
            object raw = k.GetValue(name);
            if (raw == null) return 0;
            if (raw is int) { value = (uint)(int)raw; return 1; }
            if (raw is uint) { value = (uint)raw; return 1; }
            if (raw is long) { value = (uint)(long)raw; return 1; }
            if (raw is byte[])
            {
                byte[] b = (byte[])raw;
                if (b.Length >= 4) { value = BitConverter.ToUInt32(b, 0); return 1; }
            }
        }
        catch { }
        return 0;
    }

    private void DetectResizableBarStatus(RegistryKey adapterKey, int ven)
    {
        ReadResizableBarStatus(adapterKey, ven, out detectedReBarState, out detectedReBarStatus);
    }

    private static void ReadResizableBarStatus(RegistryKey adapterKey, int ven, out string state, out string status)
    {
        state = "tip";
        status = "Resizable BAR: Unverified (ensure Above 4G Decoding & ReBAR / SAM is enabled in BIOS)";
        if (adapterKey == null) return;
        try
        {
            uint val;
            if (ReadRegistryDword(adapterKey, "KMD_RebarControlMode", out val) == 1)
            {
                if (val == 1)
                {
                    state = "on";
                    status = (ven == 0x1002 || ven == 0)
                        ? "Resizable BAR (AMD SAM): Enabled"
                        : "Resizable BAR: Enabled";
                    return;
                }
                if (val == 0)
                {
                    state = "off";
                    status = "Resizable BAR: Disabled in driver (enable Above 4G Decoding & ReBAR / SAM in BIOS)";
                    return;
                }
            }
            if (ReadRegistryDword(adapterKey, "RMResizableBar", out val) == 1 ||
                ReadRegistryDword(adapterKey, "EnableLargeBar", out val) == 1)
            {
                if (val != 0)
                {
                    state = "on";
                    status = "Resizable BAR: Enabled";
                }
                else
                {
                    state = "off";
                    status = "Resizable BAR: Disabled (check BIOS Above 4G Decoding & ReBAR)";
                }
            }
        }
        catch { }
    }

    private static bool IsLikelyIntegratedGpuName(string name, int vendorId, ulong vramMb)
    {
        if (string.IsNullOrEmpty(name)) return false;
        string lower = name.ToLowerInvariant();
        if (lower.Contains("microsoft basic") || lower.Contains("llvmpipe") || lower.Contains("warp"))
            return true;

        if (vendorId == 0x1002)
        {
            // Discrete AMD GPUs always carry RX / Pro / Vega / VII / W-series / XT / XTX branding or >= 6 GB dedicated VRAM
            // unless explicitly named as generic APU integrated graphics ("AMD Radeon(TM) Graphics").
            if (lower.Contains("rx ") || lower.Contains("radeon pro") || lower.Contains("radeon vii"))
                return false;
            if (lower == "amd radeon(tm) graphics" || lower == "amd radeon graphics" ||
                lower.Contains("radeon(tm) graphics") || lower.Contains("radeon graphics") ||
                lower.Contains("vega ") || lower.Contains("780m") || lower.Contains("760m") ||
                lower.Contains("740m") || lower.Contains("680m") || lower.Contains("660m") ||
                lower.Contains("890m") || lower.Contains("880m") || lower.Contains("860m"))
                return true;
            if (vramMb > 0 && vramMb < 4096)
                return true;
            return false;
        }

        if (vendorId == 0x8086)
        {
            if (lower.Contains("arc ") || lower.Contains("arc("))
                return false;
            if (lower.Contains("uhd") || lower.Contains("iris") || lower.Contains("hd graphics"))
                return true;
        }

        return vramMb > 0 && vramMb < 2048;
    }

    private static int GetAdapterAutoRankTier(DxgiAdapterInfo a)
    {
        if (!a.IsLikelyIntegrated && a.VendorId == 0x1002 && a.VramMb >= 4096)
            return 3; // Preferred: discrete AMD GPU with >= 4 GB VRAM
        if (!a.IsLikelyIntegrated && a.VramMb >= 4096)
            return 2; // Discrete non-AMD GPU with >= 4 GB VRAM
        if (!a.IsLikelyIntegrated)
            return 1; // Other discrete hardware GPU
        return 0;     // Integrated GPU
    }

    private static int CompareAdaptersForAutoSelect(DxgiAdapterInfo x, DxgiAdapterInfo y)
    {
        int tx = GetAdapterAutoRankTier(x);
        int ty = GetAdapterAutoRankTier(y);
        if (tx != ty) return ty.CompareTo(tx);

        if (x.VramMb != y.VramMb) return y.VramMb.CompareTo(x.VramMb);

        bool xAmd = (x.VendorId == 0x1002);
        bool yAmd = (y.VendorId == 0x1002);
        if (xAmd != yAmd) return yAmd.CompareTo(xAmd);

        return x.EnumOrder.CompareTo(y.EnumOrder);
    }

    private static string ReadNullTerminated(string s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        int nul = s.IndexOf('\0');
        return (nul >= 0 ? s.Substring(0, nul) : s).Trim();
    }

    private static bool TryReadDxgiAdapter(IntPtr adapterPtr, int enumOrder, out DxgiAdapterInfo info)
    {
        info = null;
        try
        {
            IntPtr vtbl = Marshal.ReadIntPtr(adapterPtr);
            IntPtr getDesc1Ptr = Marshal.ReadIntPtr(vtbl, 10 * IntPtr.Size); // IDXGIAdapter1::GetDesc1
            DxgiGetDesc1Delegate getDesc1 = (DxgiGetDesc1Delegate)Marshal.GetDelegateForFunctionPointer(
                getDesc1Ptr, typeof(DxgiGetDesc1Delegate));

            DXGI_ADAPTER_DESC1 desc;
            int hr = getDesc1(adapterPtr, out desc);
            if (hr < 0) return false;

            // Skip software/WARP adapters
            if ((desc.Flags & DXGI_ADAPTER_FLAG_SOFTWARE) != 0)
                return false;

            string name = ReadNullTerminated(desc.Description);
            if (string.IsNullOrEmpty(name))
                name = "DirectX 12 GPU";

            int ven = unchecked((int)desc.VendorId);
            int dev = unchecked((int)desc.DeviceId);
            ulong vramMb = ((ulong)desc.DedicatedVideoMemory) / (1024UL * 1024UL);

            info = new DxgiAdapterInfo
            {
                Name = name,
                VendorId = ven,
                DeviceId = dev,
                VramMb = vramMb,
                LuidLow = desc.AdapterLuidLow,
                LuidHigh = desc.AdapterLuidHigh,
                EnumOrder = enumOrder,
                IsLikelyIntegrated = IsLikelyIntegratedGpuName(name, ven, vramMb)
            };
            return true;
        }
        catch
        {
            return false;
        }
    }

    private sealed class GpuProbeSnapshot
    {
        public readonly List<DxgiAdapterInfo> Adapters = new List<DxgiAdapterInfo>();
        public string GpuName = "DirectX 12 GPU";
        public int VendorId;
        public int DeviceId;
        public ulong VramMb;
        public string ReBarState = "tip";
        public string ReBarStatus = "Resizable BAR: Unverified (ensure Above 4G Decoding & ReBAR / SAM is enabled in BIOS)";
    }

    private static void EnumerateDxgiAdaptersInto(List<DxgiAdapterInfo> target)
    {
        target.Clear();
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        Guid iidFactory6 = new Guid("c1b6694f-ff09-44a9-b03c-77900a0a1d17");
        Guid iidFactory1 = new Guid("770aae78-f26f-4dba-a829-253c83d1b387");
        Guid iidAdapter1 = new Guid("29038f61-3839-4626-91fd-086879011a05");

        IntPtr factory6Ptr = IntPtr.Zero;
        try
        {
            if (CreateDXGIFactory1(ref iidFactory6, out factory6Ptr) >= 0 && factory6Ptr != IntPtr.Zero)
            {
                IntPtr vtbl = Marshal.ReadIntPtr(factory6Ptr);
                IntPtr enumByPrefPtr = Marshal.ReadIntPtr(vtbl, 29 * IntPtr.Size); // IDXGIFactory6::EnumAdapterByGpuPreference
                DxgiEnumAdapterByGpuPreferenceDelegate enumByPref =
                    (DxgiEnumAdapterByGpuPreferenceDelegate)Marshal.GetDelegateForFunctionPointer(
                        enumByPrefPtr, typeof(DxgiEnumAdapterByGpuPreferenceDelegate));

                uint idx = 0;
                while (true)
                {
                    IntPtr adapterPtr = IntPtr.Zero;
                    int hr = enumByPref(factory6Ptr, idx, DXGI_GPU_PREFERENCE_HIGH_PERFORMANCE, ref iidAdapter1, out adapterPtr);
                    if (hr < 0 || adapterPtr == IntPtr.Zero)
                        break;
                    try
                    {
                        DxgiAdapterInfo info;
                        if (TryReadDxgiAdapter(adapterPtr, (int)idx, out info))
                        {
                            string luidKey = info.LuidHigh.ToString("x8", CultureInfo.InvariantCulture) + ":" +
                                             info.LuidLow.ToString("x8", CultureInfo.InvariantCulture);
                            if (seen.Add(luidKey))
                                target.Add(info);
                        }
                    }
                    finally
                    {
                        Marshal.Release(adapterPtr);
                    }
                    idx++;
                }
            }
        }
        catch { }
        finally
        {
            if (factory6Ptr != IntPtr.Zero)
            {
                try { Marshal.Release(factory6Ptr); } catch { }
            }
        }

        // Fallback to IDXGIFactory1::EnumAdapters1 if IDXGIFactory6 yielded no hardware adapters
        if (target.Count == 0)
        {
            IntPtr factory1Ptr = IntPtr.Zero;
            try
            {
                if (CreateDXGIFactory1(ref iidFactory1, out factory1Ptr) >= 0 && factory1Ptr != IntPtr.Zero)
                {
                    IntPtr vtbl = Marshal.ReadIntPtr(factory1Ptr);
                    IntPtr enumAdapters1Ptr = Marshal.ReadIntPtr(vtbl, 12 * IntPtr.Size); // IDXGIFactory1::EnumAdapters1
                    DxgiEnumAdapters1Delegate enumAdapters1 =
                        (DxgiEnumAdapters1Delegate)Marshal.GetDelegateForFunctionPointer(
                            enumAdapters1Ptr, typeof(DxgiEnumAdapters1Delegate));

                    uint idx = 0;
                    while (true)
                    {
                        IntPtr adapterPtr = IntPtr.Zero;
                        int hr = enumAdapters1(factory1Ptr, idx, out adapterPtr);
                        if (hr < 0 || adapterPtr == IntPtr.Zero)
                            break;
                        try
                        {
                            DxgiAdapterInfo info;
                            if (TryReadDxgiAdapter(adapterPtr, (int)idx, out info))
                            {
                                string luidKey = info.LuidHigh.ToString("x8", CultureInfo.InvariantCulture) + ":" +
                                                 info.LuidLow.ToString("x8", CultureInfo.InvariantCulture);
                                if (seen.Add(luidKey))
                                    target.Add(info);
                            }
                        }
                        finally
                        {
                            Marshal.Release(adapterPtr);
                        }
                        idx++;
                    }
                }
            }
            catch { }
            finally
            {
                if (factory1Ptr != IntPtr.Zero)
                {
                    try { Marshal.Release(factory1Ptr); } catch { }
                }
            }
        }
    }

    private static void ReadResizableBarForAdapter(int ven, int dev, out string state, out string status)
    {
        state = "tip";
        status = "Resizable BAR: Unverified (ensure Above 4G Decoding & ReBAR / SAM is enabled in BIOS)";
        try
        {
            using (RegistryKey root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
            {
                if (root == null) return;
                foreach (string sub in root.GetSubKeyNames())
                {
                    if (sub.Length != 4) continue;
                    using (RegistryKey k = root.OpenSubKey(sub))
                    {
                        if (k == null) continue;
                        string matchId = k.GetValue("MatchingDeviceId") as string;
                        if (string.IsNullOrEmpty(matchId)) continue;
                        int rVen, rDev;
                        ParsePciIds(matchId, out rVen, out rDev);
                        if (rVen == ven && rDev == dev)
                        {
                            ReadResizableBarStatus(k, ven, out state, out status);
                            return;
                        }
                    }
                }
            }
        }
        catch { }
    }

    private void DetectResizableBarForAdapter(int ven, int dev)
    {
        ReadResizableBarForAdapter(ven, dev, out detectedReBarState, out detectedReBarStatus);
    }

    private static DxgiAdapterInfo ResolveSelectedAdapter(List<DxgiAdapterInfo> adapters, string adapterPref)
    {
        if (adapters.Count == 0)
            return null;

        if (!string.IsNullOrEmpty(adapterPref) && !string.Equals(adapterPref, "Auto", StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < adapters.Count; i++)
            {
                if (string.Equals(adapters[i].OverrideId, adapterPref, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(adapters[i].Name, adapterPref, StringComparison.OrdinalIgnoreCase))
                    return adapters[i];
            }
        }

        List<DxgiAdapterInfo> ranked = new List<DxgiAdapterInfo>(adapters);
        ranked.Sort(CompareAdaptersForAutoSelect);
        return ranked[0];
    }

    private void ApplySelectedGpuMetadata()
    {
        DxgiAdapterInfo chosen = ResolveSelectedAdapter(detectedAdapters, selectedAdapter);
        if (chosen == null)
            return;

        detectedGpuName = chosen.Name;
        detectedVendorId = chosen.VendorId;
        detectedDeviceId = chosen.DeviceId;
        detectedVramMb = chosen.VramMb;
        DetectResizableBarForAdapter(chosen.VendorId, chosen.DeviceId);
    }

    private ComboChoice[] BuildAdapterChoices()
    {
        List<ComboChoice> list = new List<ComboChoice>();
        list.Add(new ComboChoice("Auto", "Auto (High-Performance Discrete GPU)"));
        for (int i = 0; i < detectedAdapters.Count; i++)
        {
            DxgiAdapterInfo a = detectedAdapters[i];
            string vramTxt = a.VramMb >= 1024
                ? (Math.Round(a.VramMb / 1024.0, 1).ToString("0.#", CultureInfo.InvariantCulture) + " GB VRAM")
                : (a.VramMb.ToString(CultureInfo.InvariantCulture) + " MB VRAM");
            string kindTag = a.IsLikelyIntegrated ? " [iGPU]" : "";
            list.Add(new ComboChoice(a.OverrideId, a.Name + " (" + vramTxt + ")" + kindTag));
        }
        return list.ToArray();
    }

    private static void EnsureWindowsHighPerformanceGpuPreference(string larpExePath)
    {
        try
        {
            if (string.IsNullOrEmpty(larpExePath)) return;
            string fullPath = System.IO.Path.GetFullPath(larpExePath);
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(@"Software\Microsoft\DirectX\UserGpuPreferences"))
            {
                if (key == null) return;
                string existing = key.GetValue(fullPath) as string;
                List<string> preserved = new List<string>();
                if (!string.IsNullOrEmpty(existing))
                {
                    string[] parts = existing.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < parts.Length; i++)
                    {
                        string token = parts[i].Trim();
                        if (token.Length == 0) continue;
                        if (token.StartsWith("GpuPreference=", StringComparison.OrdinalIgnoreCase))
                            continue;
                        preserved.Add(token);
                    }
                }
                preserved.Add("GpuPreference=2");
                string updated = string.Join(";", preserved.ToArray()) + ";";
                key.SetValue(fullPath, updated, RegistryValueKind.String);
            }
        }
        catch { }
    }

    private static GpuProbeSnapshot ProbeGpuHardware(string adapterPref)
    {
        GpuProbeSnapshot snap = new GpuProbeSnapshot();
        EnumerateDxgiAdaptersInto(snap.Adapters);
        if (snap.Adapters.Count > 0)
        {
            DxgiAdapterInfo chosen = ResolveSelectedAdapter(snap.Adapters, adapterPref);
            if (chosen != null)
            {
                snap.GpuName = chosen.Name;
                snap.VendorId = chosen.VendorId;
                snap.DeviceId = chosen.DeviceId;
                snap.VramMb = chosen.VramMb;
                ReadResizableBarForAdapter(chosen.VendorId, chosen.DeviceId, out snap.ReBarState, out snap.ReBarStatus);
            }
            return snap;
        }

        // Last-resort registry fallback only if DXGI returned zero hardware adapters
        try
        {
            using (RegistryKey root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
            {
                if (root == null) return snap;
                string bestName = "DirectX 12 GPU";
                int bestVen = 0, bestDev = 0;
                ulong bestVram = 0;
                int bestScore = -1;
                string bestSub = null;

                foreach (string sub in root.GetSubKeyNames())
                {
                    if (sub.Length != 4) continue;
                    using (RegistryKey k = root.OpenSubKey(sub))
                    {
                        if (k == null) continue;
                        string name = k.GetValue("DriverDesc") as string;
                        if (string.IsNullOrEmpty(name)) continue;

                        int ven = 0, dev = 0;
                        string matchId = k.GetValue("MatchingDeviceId") as string;
                        if (!string.IsNullOrEmpty(matchId))
                            ParsePciIds(matchId, out ven, out dev);
                        if (ven == 0)
                        {
                            string infSec = k.GetValue("InfSection") as string;
                            if (!string.IsNullOrEmpty(infSec) && infSec.IndexOf("AMDGPU", StringComparison.OrdinalIgnoreCase) >= 0)
                                ven = 0x1002;
                        }
                        ulong vram = ReadRegistryVramMb(k);
                        bool igpu = IsLikelyIntegratedGpuName(name, ven, vram);
                        int score = (!igpu && ven == 0x1002 && vram >= 4096) ? 3 : ((!igpu && vram >= 4096) ? 2 : (!igpu ? 1 : 0));
                        if (score > bestScore || (score == bestScore && vram > bestVram))
                        {
                            bestScore = score;
                            bestName = name;
                            bestVen = ven;
                            bestDev = dev;
                            bestVram = vram;
                            bestSub = sub;
                        }
                    }
                }
                snap.GpuName = bestName;
                snap.VendorId = bestVen;
                snap.DeviceId = bestDev;
                snap.VramMb = bestVram;
                if (bestSub != null)
                {
                    using (RegistryKey fk = root.OpenSubKey(bestSub))
                    {
                        ReadResizableBarStatus(fk, bestVen, out snap.ReBarState, out snap.ReBarStatus);
                    }
                }
                else
                {
                    ReadResizableBarStatus(null, bestVen, out snap.ReBarState, out snap.ReBarStatus);
                }
            }
        }
        catch { }
        return snap;
    }

    private void ApplyGpuProbeSnapshot(GpuProbeSnapshot snap)
    {
        if (snap == null) return;
        detectedAdapters.Clear();
        detectedAdapters.AddRange(snap.Adapters);
        detectedGpuName = snap.GpuName;
        detectedVendorId = snap.VendorId;
        detectedDeviceId = snap.DeviceId;
        detectedVramMb = snap.VramMb;
        detectedReBarState = snap.ReBarState;
        detectedReBarStatus = snap.ReBarStatus;
    }

    private void DetectGpuHardware()
    {
        ApplyGpuProbeSnapshot(ProbeGpuHardware(selectedAdapter));
    }

    private void StartStartupDiscovery()
    {
        string curExe = gameExe;
        string curDir = gameDir;
        string appBase = baseDir;
        string curAdapter = selectedAdapter;

        Task.Run(delegate
        {
            GpuProbeSnapshot gpu = ProbeGpuHardware(curAdapter);
            string foundExe, foundDir;
            bool saveNeeded;
            ProbeGameExe(curExe, curDir, appBase, out foundExe, out foundDir, out saveNeeded);
            // Pre-warm Agility SDK PE inspection & larp.exe SHA256 cache stamp off the UI thread
            GetOrComputeAgilitySdkState();
            ComputeLarpCacheStamp();

            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    ApplyGpuProbeSnapshot(gpu);
                    if (string.IsNullOrEmpty(gameExe) || !File.Exists(gameExe))
                    {
                        gameExe = foundExe;
                        gameDir = foundDir;
                        if (saveNeeded)
                            SaveLauncherConfig();
                    }
                    startupDiscoveryPending = false;
                    if (btnPlayPreset != null) btnPlayPreset.IsEnabled = true;
                    if (btnSettingsPreset != null) btnSettingsPreset.IsEnabled = true;
                    if (btnPlayWarmup != null) btnPlayWarmup.IsEnabled = true;
                    if (btnSetupWarmup != null) btnSetupWarmup.IsEnabled = true;
                    if (btnResetAdv != null) btnResetAdv.IsEnabled = true;
                    RefreshAll();
                }));
            }
            catch
            {
                startupDiscoveryPending = false;
            }
        });
    }

    private static void ParsePciIds(string idStr, out int ven, out int dev)
    {
        ven = 0;
        dev = 0;
        try
        {
            Match mv = Regex.Match(idStr, @"VEN_([0-9A-Fa-f]{4})");
            Match md = Regex.Match(idStr, @"DEV_([0-9A-Fa-f]{4})");
            if (mv.Success) int.TryParse(mv.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ven);
            if (md.Success) int.TryParse(md.Groups[1].Value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out dev);
        }
        catch { }
    }

    private bool IsAmdGpu()
    {
        if (detectedVendorId == 0x1002)
            return true;
        if (detectedVendorId == 0 && !string.IsNullOrEmpty(detectedGpuName) &&
            (detectedGpuName.IndexOf("Radeon", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("AMD", StringComparison.OrdinalIgnoreCase) >= 0))
            return true;
        return false;
    }

    private bool IsRdna2Gpu()
    {
        if (IsAmdGpu() &&
            ((detectedDeviceId >= 0x73A0 && detectedDeviceId <= 0x73FF) ||
             (detectedDeviceId >= 0x7420 && detectedDeviceId <= 0x743F)))
            return true;
        if (!string.IsNullOrEmpty(detectedGpuName) && IsAmdGpu())
        {
            string[] tokens = new string[] { "RX 6", "6950", "6900", "6800", "6750", "6700", "6650", "6600", "6500", "6400" };
            for (int i = 0; i < tokens.Length; i++)
            {
                if (detectedGpuName.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
        }
        return false;
    }

    private bool IsRdna3Gpu()
    {
        if (IsAmdGpu() && detectedDeviceId >= 0x7440 && detectedDeviceId <= 0x749F)
            return true;
        if (!string.IsNullOrEmpty(detectedGpuName) && IsAmdGpu())
        {
            string[] tokens = new string[] { "RX 7", "7900", "7800", "7700", "7600", "RDNA 3", "RDNA3", "GFX11" };
            for (int i = 0; i < tokens.Length; i++)
            {
                if (detectedGpuName.IndexOf(tokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
        }
        return false;
    }

    private bool IsRdna4Gpu()
    {
        if (detectedDeviceId >= 0x7500 && detectedDeviceId <= 0x75FF && (detectedVendorId == 0x1002 || detectedVendorId == 0))
            return true;
        if (!string.IsNullOrEmpty(detectedGpuName) &&
            (detectedVendorId == 0x1002 || detectedVendorId == 0 || IsAmdGpu()) &&
            (detectedGpuName.IndexOf("RX 9", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("9070", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("9060", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("RDNA 4", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("RDNA4", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("GFX12", StringComparison.OrdinalIgnoreCase) >= 0))
            return true;
        return false;
    }

    private bool IsGpuIdentityKnown()
    {
        if (detectedVendorId != 0 || detectedDeviceId != 0)
            return true;
        if (string.IsNullOrEmpty(detectedGpuName))
            return false;
        if (string.Equals(detectedGpuName, "DirectX 12 GPU", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(detectedGpuName, "Microsoft Basic Render Driver", StringComparison.OrdinalIgnoreCase))
            return false;
        return true;
    }

    private bool IsWindows11 { get { return IsWindows11OrLater(); } }
    private bool IsRdna4 { get { return IsRdna4Gpu(); } }
    private bool IsRdna3 { get { return IsRdna3Gpu(); } }

    /// <summary>
    /// RDNA 4 + Windows 11 capability check with a safe fallback when the GPU cannot be identified
    /// so RDNA 4 users are never falsely locked out.
    /// </summary>
    private bool IsRdna4FeatureSupported()
    {
        if (!IsWindows11)
            return false;
        if (!IsGpuIdentityKnown())
            return true;
        return IsRdna4;
    }

    private bool IsNonRdna4AmdGpu()
    {
        return IsAmdGpu() && !IsRdna4Gpu();
    }

    private bool IsIntelGpu()
    {
        if (detectedVendorId == 0x8086)
            return true;
        if (detectedVendorId == 0 && !string.IsNullOrEmpty(detectedGpuName) &&
            (detectedGpuName.IndexOf("Intel", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("Arc", StringComparison.OrdinalIgnoreCase) >= 0))
            return true;
        return false;
    }

    private bool IsNvidiaGpu()
    {
        if (detectedVendorId == 0x10DE)
            return true;
        if (detectedVendorId == 0 && !string.IsNullOrEmpty(detectedGpuName) &&
            (detectedGpuName.IndexOf("NVIDIA", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("GeForce", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("RTX", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("GTX", StringComparison.OrdinalIgnoreCase) >= 0))
            return true;
        return false;
    }

    private string GetGpuArchitectureTag()
    {
        if (IsRdna4Gpu()) return "RDNA 4";
        if (IsRdna3Gpu()) return "RDNA 3";
        if (IsRdna2Gpu()) return "RDNA 2";
        if (IsAmdGpu()) return "AMD Radeon";
        if (IsIntelGpu()) return "Intel Arc";
        if (IsNvidiaGpu()) return "NVIDIA";
        return "DirectX 12";
    }

    private string GetShortGpuDisplayName()
    {
        string name = string.IsNullOrEmpty(detectedGpuName) ? "DirectX 12 GPU" : detectedGpuName;
        name = name.Replace("AMD Radeon ", "").Replace("AMD Radeon(TM) ", "").Replace("NVIDIA GeForce ", "").Replace("Intel(R) ", "").Trim();
        if (string.IsNullOrEmpty(name)) name = detectedGpuName;
        return name + " \u2022 " + GetGpuArchitectureTag();
    }

    private void ApplyAmdGpuGuardrails(ProcessStartInfo psi)
    {
        if (psi == null) return;
        if (string.Equals(fsrVersion, "3.1", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_FSR_VERSION"] = "3.1";
        else if (string.Equals(fsrVersion, "4", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_FSR_VERSION"] = "4";
        else if (IsNonRdna4AmdGpu())
            psi.EnvironmentVariables["LARP_FSR_VERSION"] = "3.1";
        else
            psi.EnvironmentVariables.Remove("LARP_FSR_VERSION");

        if (!IsRdna4FeatureSupported())
            psi.EnvironmentVariables["LARP_FSR_FG_VERSION"] = "3.1";
        else if (string.Equals(fsrFgVersion, "3.1", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_FSR_FG_VERSION"] = "3.1";
        else if (string.Equals(fsrFgVersion, "4.0", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_FSR_FG_VERSION"] = "4.0";
        else if (string.Equals(fsrVersion, "3.1", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_FSR_FG_VERSION"] = "3.1";
        else if (string.Equals(fsrVersion, "4", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_FSR_FG_VERSION"] = "4.0";
        else
            psi.EnvironmentVariables.Remove("LARP_FSR_FG_VERSION");

        if (IsRdna2Gpu())
        {
            psi.EnvironmentVariables["LARP_HEAP_FIRST_LANE"] = "1";
            psi.EnvironmentVariables["LARP_COMPILER_GUARD"] = "1";
            psi.EnvironmentVariables["LARP_AMD_GLASS_PREPASS"] = "0";
        }
        else
        {
            psi.EnvironmentVariables.Remove("LARP_HEAP_FIRST_LANE");
            psi.EnvironmentVariables.Remove("LARP_COMPILER_GUARD");
            psi.EnvironmentVariables.Remove("LARP_AMD_GLASS_PREPASS");
        }

        if (IsIntelGpu())
        {
            psi.EnvironmentVariables["LARP_NATIVE_WAVE32"] = "0";
        }
        else
        {
            psi.EnvironmentVariables.Remove("LARP_NATIVE_WAVE32");
        }
    }

    private void ApplyWave1To6EnvVars(ProcessStartInfo psi)
    {
        if (psi == null) return;

        // Live F10-synced controls travel via settings.ini rather than hard child env vars
        // so larp-hle never marks them "fixed by the environment" or blocks live F10 toggling.
        psi.EnvironmentVariables.Remove("LARP_ANISOTROPY");
        psi.EnvironmentVariables.Remove("LARP_SHARPEN_MODE");
        psi.EnvironmentVariables.Remove("LARP_CAS_SHARPNESS");
        psi.EnvironmentVariables.Remove("LARP_LIGHTING_FILTER");
        psi.EnvironmentVariables.Remove("LARP_NORT_INTERIOR_FIX");
        psi.EnvironmentVariables.Remove("LARP_FSR_RAY_REGEN");

        // Preserve parent process $env: overrides whenever a Wave 3/4 dropdown is set to Auto
        // (including LARP_DIRECT_READS, LARP_CARD_GIVE_BACK, LARP_TEXTURE_HEAP_AHEAD).
        if (string.Equals(ultrawideSplit8, "On", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_SPLIT8"] = "1";
        else if (string.Equals(ultrawideSplit8, "Off", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_SPLIT8"] = "0";

        psi.EnvironmentVariables["LARP_RECORD_LEAN"] = recordLean ? "1" : "0";
        psi.EnvironmentVariables["LARP_AUDIO_LEAD_MS"] = audioLeadMs;
        psi.EnvironmentVariables["LARP_FRAME_SPIN_MARGIN"] = frameSpinMarginUs;

        if (!string.Equals(gpuUploadHeaps, "Auto", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_GPU_UPLOAD_HEAPS"] = gpuUploadHeaps.ToLowerInvariant();

        if (!string.Equals(cardGiveBack, "Auto", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_CARD_GIVE_BACK"] = cardGiveBack.ToLowerInvariant();

        if (string.Equals(streamThirdLive, "On", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_STREAM_THIRD_LIVE"] = "1";
        else if (string.Equals(streamThirdLive, "Off", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_STREAM_THIRD_LIVE"] = "0";

        if (!string.Equals(directReads, "Auto", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_DIRECT_READS"] = directReads.ToLowerInvariant();
    }

    private static int DetectPhysicalCoreCount()
    {
        const int RelationProcessorCore = 0;
        const int ErrorInsufficientBuffer = 122;
        try
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref len);
            if (len == 0 || len > int.MaxValue || Marshal.GetLastWin32Error() != ErrorInsufficientBuffer)
                return Math.Max(1, Environment.ProcessorCount / 2);

            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buf, ref len) || len > int.MaxValue)
                    return Math.Max(1, Environment.ProcessorCount / 2);

                int cores = 0;
                int offset = 0;
                while (offset + 8 <= (int)len)
                {
                    int relationship = Marshal.ReadInt32(buf, offset);
                    int size = Marshal.ReadInt32(buf, offset + 4);
                    if (size < 8 || offset + size > (int)len)
                        break;
                    if (relationship == RelationProcessorCore)
                        cores++;
                    offset += size;
                }
                if (cores > 0)
                    return cores;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch { }
        return Math.Max(1, Environment.ProcessorCount / 2);
    }

    private string GetEffectiveCpuTier()
    {
        if (string.Equals(cpuProfile, "6-Core", StringComparison.OrdinalIgnoreCase)) return "6-Core";
        if (string.Equals(cpuProfile, "8-Core", StringComparison.OrdinalIgnoreCase)) return "8-Core";
        if (string.Equals(cpuProfile, "12+ Core", StringComparison.OrdinalIgnoreCase)) return "12+ Core";
        if (detectedPhysicalCores <= 6) return "6-Core";
        if (detectedPhysicalCores >= 12) return "12+ Core";
        return "8-Core";
    }

    private static string GetConsoleProfileDisplayName(string mode)
    {
        if (string.Equals(mode, "ps5-pro", StringComparison.OrdinalIgnoreCase)) return "PS5 Pro";
        if (string.Equals(mode, "series-s", StringComparison.OrdinalIgnoreCase)) return "Series S";
        return "Series X";
    }

    private string GetLaunchConsoleArg()
    {
        if (string.Equals(consoleMode, "series-s", StringComparison.OrdinalIgnoreCase))
            return "series-s";
        // Both "series-x" and "ps5-pro" launch with --console series-x
        return "series-x";
    }

    private void ApplyPs5ProUntestedOverrides()
    {
        for (int i = 0; i < Ps5ProUntestedOverrides.GetLength(0); i++)
            f10Values[Ps5ProUntestedOverrides[i, 0]] = Ps5ProUntestedOverrides[i, 1];
    }

    private void ClearPs5ProUntestedOverrides()
    {
        for (int i = 0; i < Ps5ProUntestedOverrides.GetLength(0); i++)
            f10Values.Remove(Ps5ProUntestedOverrides[i, 0]);
    }

    private void SetGraphicsProfile(string newMode, bool saveAndRefresh)
    {
        if (!string.Equals(newMode, "series-x", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(newMode, "ps5-pro", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(newMode, "series-s", StringComparison.OrdinalIgnoreCase))
            return;

        string normalized = newMode.ToLowerInvariant();
        bool wasPs5Pro = string.Equals(consoleMode, "ps5-pro", StringComparison.OrdinalIgnoreCase);
        bool isPs5Pro = string.Equals(normalized, "ps5-pro", StringComparison.OrdinalIgnoreCase);
        bool iniChanged = false;

        consoleMode = normalized;
        if (isPs5Pro)
        {
            hwRt = true;
            ApplyPs5ProUntestedOverrides();
            iniChanged = true;
        }
        else if (wasPs5Pro)
        {
            ClearPs5ProUntestedOverrides();
            iniChanged = true;
        }

        if (saveAndRefresh)
        {
            SaveLauncherConfig();
            if (iniChanged)
                SaveSettingsIni();
            RefreshAll();
        }
    }

    private void ApplyCpuProfileEnvVars(ProcessStartInfo psi, bool constrainedMem)
    {
        if (psi == null) return;
        string tier = GetEffectiveCpuTier();
        if (tier == "6-Core")
        {
            if (!psi.EnvironmentVariables.ContainsKey("LARP_SUBRENDER_WORKERS"))
                psi.EnvironmentVariables["LARP_SUBRENDER_WORKERS"] = "5";
            if (!psi.EnvironmentVariables.ContainsKey("LARP_OPT_RECORD_PRIORITY"))
                psi.EnvironmentVariables["LARP_OPT_RECORD_PRIORITY"] = "0";
            if (!psi.EnvironmentVariables.ContainsKey("LARP_AUDIO_PRIO"))
                psi.EnvironmentVariables["LARP_AUDIO_PRIO"] = "15";
            if (!psi.EnvironmentVariables.ContainsKey("LARP_XMA_PRIORITY"))
                psi.EnvironmentVariables["LARP_XMA_PRIORITY"] = "2";
            if (string.Equals(preloadThreads, "Auto", StringComparison.OrdinalIgnoreCase))
                psi.EnvironmentVariables["LARP_PRELOAD_THREADS"] = "low";
        }
        else if (tier == "12+ Core")
        {
            if (!psi.EnvironmentVariables.ContainsKey("LARP_SUBRENDER_WORKERS"))
                psi.EnvironmentVariables["LARP_SUBRENDER_WORKERS"] = constrainedMem ? "6" : "8";
            if (!psi.EnvironmentVariables.ContainsKey("LARP_OPT_RECORD_PRIORITY"))
                psi.EnvironmentVariables["LARP_OPT_RECORD_PRIORITY"] = "1";
            if (!psi.EnvironmentVariables.ContainsKey("LARP_AUDIO_PRIO"))
                psi.EnvironmentVariables["LARP_AUDIO_PRIO"] = "2";
            if (!psi.EnvironmentVariables.ContainsKey("LARP_XMA_PRIORITY"))
                psi.EnvironmentVariables["LARP_XMA_PRIORITY"] = "1";
            if (string.Equals(preloadThreads, "Auto", StringComparison.OrdinalIgnoreCase))
                psi.EnvironmentVariables.Remove("LARP_PRELOAD_THREADS");
        }
        else
        {
            if (!psi.EnvironmentVariables.ContainsKey("LARP_SUBRENDER_WORKERS"))
                psi.EnvironmentVariables["LARP_SUBRENDER_WORKERS"] = constrainedMem ? "5" : "6";
            if (!psi.EnvironmentVariables.ContainsKey("LARP_OPT_RECORD_PRIORITY"))
                psi.EnvironmentVariables["LARP_OPT_RECORD_PRIORITY"] = "1";
            if (!psi.EnvironmentVariables.ContainsKey("LARP_AUDIO_PRIO"))
                psi.EnvironmentVariables["LARP_AUDIO_PRIO"] = "2";
            if (!psi.EnvironmentVariables.ContainsKey("LARP_XMA_PRIORITY"))
                psi.EnvironmentVariables["LARP_XMA_PRIORITY"] = "1";
            if (string.Equals(preloadThreads, "Auto", StringComparison.OrdinalIgnoreCase))
                psi.EnvironmentVariables.Remove("LARP_PRELOAD_THREADS");
        }
    }

    private void ApplyDeveloperEnvVars(ProcessStartInfo psi)
    {
        if (psi == null) return;
        psi.EnvironmentVariables["LARP_OPT_GIVE_BACK_RELIEF"] = optGiveBackRelief ? "1" : "0";
        psi.EnvironmentVariables["LARP_OPT_PIECES_SIZE_INDEX"] = optPiecesSizeIndex ? "1" : "0";
        psi.EnvironmentVariables["LARP_OPT_STAGE_FAST"] = optStageFast ? "1" : "0";
        psi.EnvironmentVariables["LARP_OPT_SHADOW_TLS"] = optShadowTls ? "1" : "0";
        if (heapMergeGap)
            psi.EnvironmentVariables["LARP_HEAP_MERGE_GAP"] = "4096";
        else
            psi.EnvironmentVariables.Remove("LARP_HEAP_MERGE_GAP");
        if (dredEnabled)
            psi.EnvironmentVariables["LARP_D3D12_DRED"] = "1";
        else
            psi.EnvironmentVariables.Remove("LARP_D3D12_DRED");
    }

    private string GetDetectedFsrLabel(out bool dllsReady, out string detail)
    {
        string fsrDir = System.IO.Path.Combine(baseDir, "bin", "fsr");
        string loaderDll = System.IO.Path.Combine(fsrDir, "amd_fidelityfx_loader_dx12.dll");
        string upscalerDll = System.IO.Path.Combine(fsrDir, "amd_fidelityfx_upscaler_dx12.dll");
        if (!File.Exists(loaderDll) || !File.Exists(upscalerDll))
        {
            dllsReady = false;
            detail = "bin\\fsr DLLs missing";
            return "FSR (Missing DLL)";
        }

        dllsReady = true;
        int major = 3;
        string dllVerStr = "";
        try
        {
            FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(upscalerDll);
            major = fvi.FileMajorPart;
            dllVerStr = fvi.FileMajorPart + "." + fvi.FileMinorPart + "." + fvi.FileBuildPart;
        }
        catch { }

        if (string.Equals(fsrVersion, "4", StringComparison.OrdinalIgnoreCase))
        {
            detail = "Pinned to FSR 4 (Upscaler DLL " + (string.IsNullOrEmpty(dllVerStr) ? "4.x" : dllVerStr) + ")";
            return "AMD FSR 4 (Pinned)";
        }
        if (string.Equals(fsrVersion, "3.1", StringComparison.OrdinalIgnoreCase))
        {
            detail = "Pinned to FSR 3.1 (Upscaler DLL " + (string.IsNullOrEmpty(dllVerStr) ? "3.1" : dllVerStr) + ")";
            return "AMD FSR 3.1 (Pinned)";
        }
        if (major >= 4 && IsRdna4Gpu())
        {
            detail = "Upscaler DLL " + (string.IsNullOrEmpty(dllVerStr) ? "4.x" : dllVerStr) + " (RDNA 4 - full performance)";
            return "AMD FSR 4";
        }
        if (IsRdna2Gpu())
        {
            detail = "RDNA 2 (RX 6000) guardrail: FSR 3.1 + safe shader compiler mode";
            return "AMD FSR 3.1 (RDNA 2 Safe)";
        }
        if (IsRdna3Gpu())
        {
            detail = "RDNA 3 (RX 7000) guardrail: safe FSR 3.1 default";
            return "AMD FSR 3.1";
        }
        detail = "Upscaler DLL " + (string.IsNullOrEmpty(dllVerStr) ? "3.1" : dllVerStr) + " (FSR 3.1 fallback)";
        return "AMD FSR 3.1";
    }

    // ==================== PE & AGILITY SDK VERSION INSPECTION ====================
    private static int RvaToPeOffset(byte[] b, int numSec, int secOff, uint rva)
    {
        for (int i = 0; i < numSec; i++)
        {
            int s = secOff + (i * 40);
            if (s + 40 > b.Length) break;
            uint va = BitConverter.ToUInt32(b, s + 12);
            uint vs = BitConverter.ToUInt32(b, s + 8);
            uint rawSize = BitConverter.ToUInt32(b, s + 16);
            uint rawAddr = BitConverter.ToUInt32(b, s + 20);
            uint span = Math.Max(vs, rawSize);
            if (rva >= va && rva < va + span)
            {
                long off = (long)rawAddr + (rva - va);
                if (off >= 0 && off < b.Length) return (int)off;
            }
        }
        return -1;
    }

    private static bool TryInspectPeExportUInt32(string path, string exportName, out bool isX64, out uint exportedVal)
    {
        isX64 = false;
        exportedVal = 0;
        try
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return false;
            byte[] b = File.ReadAllBytes(path);
            if (b.Length < 0x100) return false;
            if (b[0] != 0x4D || b[1] != 0x5A) return false; // MZ
            int pe = BitConverter.ToInt32(b, 0x3C);
            if (pe < 0 || pe + 24 > b.Length) return false;
            if (BitConverter.ToUInt32(b, pe) != 0x00004550) return false; // PE\0\0

            ushort machine = BitConverter.ToUInt16(b, pe + 4);
            isX64 = (machine == 0x8664);
            ushort numSec = BitConverter.ToUInt16(b, pe + 6);
            ushort optSize = BitConverter.ToUInt16(b, pe + 20);
            int optOff = pe + 24;
            if (optOff + optSize > b.Length || optSize < 120) return false;

            ushort optMagic = BitConverter.ToUInt16(b, optOff);
            int dataDirOff = (optMagic == 0x020B) ? (optOff + 112) : (optOff + 96);
            if (dataDirOff + 8 > b.Length) return false;
            uint expRva = BitConverter.ToUInt32(b, dataDirOff);
            if (expRva == 0) return false;

            int secOff = optOff + optSize;
            int eo = RvaToPeOffset(b, numSec, secOff, expRva);
            if (eo < 0 || eo + 40 > b.Length) return false;

            uint numNames = BitConverter.ToUInt32(b, eo + 24);
            uint funcsRva = BitConverter.ToUInt32(b, eo + 28);
            uint namesRva = BitConverter.ToUInt32(b, eo + 32);
            uint ordsRva = BitConverter.ToUInt32(b, eo + 36);

            int funcsOff = RvaToPeOffset(b, numSec, secOff, funcsRva);
            int namesOff = RvaToPeOffset(b, numSec, secOff, namesRva);
            int ordsOff = RvaToPeOffset(b, numSec, secOff, ordsRva);
            if (funcsOff < 0 || namesOff < 0 || ordsOff < 0) return false;

            for (uint i = 0; i < numNames; i++)
            {
                int nPos = namesOff + (int)(i * 4);
                int oPos = ordsOff + (int)(i * 2);
                if (nPos + 4 > b.Length || oPos + 2 > b.Length) break;

                uint nrva = BitConverter.ToUInt32(b, nPos);
                int noff = RvaToPeOffset(b, numSec, secOff, nrva);
                if (noff < 0) continue;

                int end = noff;
                while (end < b.Length && b[end] != 0) end++;
                string name = Encoding.ASCII.GetString(b, noff, end - noff);
                if (!string.Equals(name, exportName, StringComparison.Ordinal)) continue;

                ushort ord = BitConverter.ToUInt16(b, oPos);
                int fPos = funcsOff + (ord * 4);
                if (fPos + 4 > b.Length) return false;
                uint frva = BitConverter.ToUInt32(b, fPos);
                int foff = RvaToPeOffset(b, numSec, secOff, frva);
                if (foff < 0 || foff + 4 > b.Length) return false;

                exportedVal = BitConverter.ToUInt32(b, foff);
                return true;
            }
        }
        catch { }
        return false;
    }

    private static string BuildFileStamp(string path)
    {
        try
        {
            if (string.IsNullOrEmpty(path)) return ":empty";
            FileInfo fi = new FileInfo(path);
            if (!fi.Exists) return path + ":missing";
            return path + ":" + fi.Length.ToString(CultureInfo.InvariantCulture) + ":" +
                   fi.LastWriteTimeUtc.Ticks.ToString(CultureInfo.InvariantCulture);
        }
        catch
        {
            return (path ?? "") + ":err";
        }
    }

    private void InvalidateAgilitySdkCache()
    {
        lock (agilityCacheLock)
        {
            agilitySdkCache = null;
        }
        lock (cacheStampLock)
        {
            cachedLarpStampKey = null;
            cachedLarpStampValue = null;
        }
    }

    private AgilitySdkCacheEntry GetAgilitySdkStateNonBlocking()
    {
        string larpExe = System.IO.Path.Combine(baseDir, "bin", "larp.exe");
        string d3dDir = System.IO.Path.Combine(baseDir, "bin", "D3D12");
        string coreDll = System.IO.Path.Combine(d3dDir, "D3D12Core.dll");
        string layersDll = System.IO.Path.Combine(d3dDir, "d3d12SDKLayers.dll");
        string key = BuildFileStamp(larpExe) + "|" + BuildFileStamp(coreDll) + "|" + BuildFileStamp(layersDll);

        lock (agilityCacheLock)
        {
            if (agilitySdkCache != null && string.Equals(agilitySdkCache.Key, key, StringComparison.Ordinal))
                return agilitySdkCache;
        }

        TriggerAgilitySdkScan();

        lock (agilityCacheLock)
        {
            if (agilitySdkCache != null)
                return agilitySdkCache;
        }

        bool coreExists = File.Exists(coreDll);
        bool layersExists = File.Exists(layersDll);
        return new AgilitySdkCacheEntry
        {
            Key = "",
            ExpectedSdk = ExpectedAgilitySdkVersionFallback,
            Ok = coreExists && layersExists,
            Mismatch = false,
            CoreOk = coreExists,
            LayersOk = layersExists,
            CheckLabel = coreExists
                ? ("Checking D3D12 Agility SDK " + ExpectedAgilityPackageVersion + "...")
                : ("D3D12 Agility SDK " + ExpectedAgilityPackageVersion + " (bin\\D3D12\\D3D12Core.dll missing)"),
            VersionTag = coreExists ? "checking" : "missing"
        };
    }

    private void TriggerAgilitySdkScan()
    {
        if (agilityScanRunning) return;
        agilityScanRunning = true;
        Task.Run(delegate
        {
            try
            {
                GetOrComputeAgilitySdkState();
            }
            catch { }
            finally
            {
                try
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        agilityScanRunning = false;
                        if (!windowClosing)
                            RefreshAll();
                    }));
                }
                catch
                {
                    agilityScanRunning = false;
                }
            }
        });
    }

    private AgilitySdkCacheEntry GetOrComputeAgilitySdkState()
    {
        string larpExe = System.IO.Path.Combine(baseDir, "bin", "larp.exe");
        string d3dDir = System.IO.Path.Combine(baseDir, "bin", "D3D12");
        string coreDll = System.IO.Path.Combine(d3dDir, "D3D12Core.dll");
        string layersDll = System.IO.Path.Combine(d3dDir, "d3d12SDKLayers.dll");
        string key = BuildFileStamp(larpExe) + "|" + BuildFileStamp(coreDll) + "|" + BuildFileStamp(layersDll);

        lock (agilityCacheLock)
        {
            if (agilitySdkCache != null && string.Equals(agilitySdkCache.Key, key, StringComparison.Ordinal))
                return agilitySdkCache;
        }

        int expectedSdk = ExpectedAgilitySdkVersionFallback;
        try
        {
            bool isX64;
            uint sdkVer;
            if (TryInspectPeExportUInt32(larpExe, "D3D12SDKVersion", out isX64, out sdkVer) && sdkVer >= 600 && sdkVer < 10000)
                expectedSdk = (int)sdkVer;
        }
        catch { }

        bool ok;
        bool mismatch = false;
        bool coreOk = false;
        bool layersOk = false;
        string checkLabel;
        string versionTag = "missing";

        if (!File.Exists(coreDll))
        {
            ok = false;
            checkLabel = "D3D12 Agility SDK " + ExpectedAgilityPackageVersion + " (bin\\D3D12\\D3D12Core.dll missing)";
        }
        else
        {
            string fileVerText = "unknown";
            int maj = 0, min = 0, bld = 0;
            try
            {
                FileVersionInfo fvi = FileVersionInfo.GetVersionInfo(coreDll);
                maj = fvi.FileMajorPart;
                min = fvi.FileMinorPart;
                bld = fvi.FileBuildPart;
                fileVerText = !string.IsNullOrEmpty(fvi.FileVersion)
                    ? fvi.FileVersion.Trim()
                    : (maj + "." + min + "." + bld + "." + fvi.FilePrivatePart);
            }
            catch { }

            bool coreX64;
            uint coreSdkVer;
            bool hasSdkExport = TryInspectPeExportUInt32(coreDll, "D3D12SDKVersion", out coreX64, out coreSdkVer);
            versionTag = fileVerText + (hasSdkExport ? ("/sdk" + coreSdkVer) : "");

            bool layersPresent = File.Exists(layersDll);
            bool layersX64 = false;
            if (layersPresent)
            {
                uint unused;
                TryInspectPeExportUInt32(layersDll, "D3D12SDKVersion", out layersX64, out unused);
                if (!layersX64)
                {
                    try
                    {
                        byte[] lb = File.ReadAllBytes(layersDll);
                        if (lb.Length >= 0x100 && lb[0] == 0x4D && lb[1] == 0x5A)
                        {
                            int pe = BitConverter.ToInt32(lb, 0x3C);
                            if (pe >= 0 && pe + 6 <= lb.Length)
                                layersX64 = (BitConverter.ToUInt16(lb, pe + 4) == 0x8664);
                        }
                    }
                    catch { }
                }
            }

            bool fviOk = (maj == 1 && min == expectedSdk && bld >= 2);
            bool sdkOk = hasSdkExport && (coreSdkVer == (uint)expectedSdk);
            coreOk = coreX64 && sdkOk && fviOk;
            layersOk = layersPresent && layersX64;

            if (!coreOk || !layersOk)
            {
                ok = false;
                mismatch = true;
                string foundDesc = fileVerText + (hasSdkExport ? (" (SDK " + coreSdkVer + ")") : "") + (coreX64 ? "" : " [non-x64]");
                if (!layersPresent)
                    foundDesc += ", missing d3d12SDKLayers.dll";
                else if (!layersX64)
                    foundDesc += ", non-x64 d3d12SDKLayers.dll";

                checkLabel = "D3D12 Agility SDK mismatch: found " + foundDesc + ", expected " + ExpectedAgilityPackageVersion + " (SDK " + expectedSdk + ")";
            }
            else
            {
                ok = true;
                checkLabel = "D3D12 Agility SDK " + ExpectedAgilityPackageVersion + " (v" + fileVerText + ", SDK " + coreSdkVer + ", x64)";
            }
        }

        AgilitySdkCacheEntry computed = new AgilitySdkCacheEntry
        {
            Key = key,
            ExpectedSdk = expectedSdk,
            Ok = ok,
            Mismatch = mismatch,
            CoreOk = coreOk,
            LayersOk = layersOk,
            CheckLabel = checkLabel,
            VersionTag = versionTag
        };
        lock (agilityCacheLock)
        {
            agilitySdkCache = computed;
        }
        return computed;
    }

    private int GetExpectedAgilitySdkVersion()
    {
        return GetOrComputeAgilitySdkState().ExpectedSdk;
    }

    private void InspectAgilitySdk(out bool ok, out bool mismatch, out string checkLabel, out string versionTag)
    {
        AgilitySdkCacheEntry entry = GetOrComputeAgilitySdkState();
        ok = entry.Ok;
        mismatch = entry.Mismatch;
        checkLabel = entry.CheckLabel;
        versionTag = entry.VersionTag;
    }

    // ==================== DYNAMIC INTERNAL RENDER RESOLUTION ====================
    private void GetEffectiveOutputResolution(out int outW, out int outH)
    {
        string rawRes = GetF10Value("resolution");
        if (!string.IsNullOrEmpty(rawRes) && !string.Equals(rawRes, "default", StringComparison.OrdinalIgnoreCase))
        {
            int xIdx = rawRes.IndexOf('x');
            if (xIdx > 0)
            {
                int pw, ph;
                if (int.TryParse(rawRes.Substring(0, xIdx), out pw) &&
                    int.TryParse(rawRes.Substring(xIdx + 1), out ph) &&
                    pw > 0 && ph > 0)
                {
                    outW = pw;
                    outH = ph;
                    return;
                }
            }
        }
        try
        {
            System.Drawing.Rectangle bounds = System.Windows.Forms.Screen.PrimaryScreen.Bounds;
            if (bounds.Width >= 640 && bounds.Height >= 480)
            {
                outW = bounds.Width;
                outH = bounds.Height;
                return;
            }
        }
        catch { }
        outW = 3840;
        outH = 2160;
    }

    private static double GetFsrScaleDivisor(string rawMode)
    {
        if (string.Equals(rawMode, "native", StringComparison.OrdinalIgnoreCase)) return 1.0;
        if (string.Equals(rawMode, "ultra quality", StringComparison.OrdinalIgnoreCase)) return 1.3;
        if (string.Equals(rawMode, "quality", StringComparison.OrdinalIgnoreCase)) return 1.5;
        if (string.Equals(rawMode, "balanced", StringComparison.OrdinalIgnoreCase)) return 1.7;
        if (string.Equals(rawMode, "performance", StringComparison.OrdinalIgnoreCase)) return 2.0;
        if (string.Equals(rawMode, "ultra performance", StringComparison.OrdinalIgnoreCase)) return 3.0;
        return 0.0;
    }

    private string FormatFsrChoiceLabel(string rawMode, int outW, int outH)
    {
        if (string.Equals(rawMode, "default", StringComparison.OrdinalIgnoreCase))
            return "Default (Auto)";
        double div = GetFsrScaleDivisor(rawMode);
        if (div <= 0.0) return rawMode;

        int rw = (int)Math.Round(outW / div);
        int rh = (int)Math.Round(outH / div);
        if (div > 1.0 && (rh & 1) == 1) rh -= 1;

        string niceName = rawMode;
        if (string.Equals(rawMode, "native", StringComparison.OrdinalIgnoreCase)) niceName = "Native AA";
        else if (string.Equals(rawMode, "ultra quality", StringComparison.OrdinalIgnoreCase)) niceName = "Ultra Quality";
        else if (string.Equals(rawMode, "quality", StringComparison.OrdinalIgnoreCase)) niceName = "Quality";
        else if (string.Equals(rawMode, "balanced", StringComparison.OrdinalIgnoreCase)) niceName = "Balanced";
        else if (string.Equals(rawMode, "performance", StringComparison.OrdinalIgnoreCase)) niceName = "Performance";
        else if (string.Equals(rawMode, "ultra performance", StringComparison.OrdinalIgnoreCase)) niceName = "Ultra Performance";

        return niceName + " (" + rw + "x" + rh + ")";
    }

    private ComboChoice[] BuildFsrQualityChoices()
    {
        int outW, outH;
        GetEffectiveOutputResolution(out outW, out outH);
        ComboChoice[] arr = new ComboChoice[FsrQualityRawChoices.Length];
        for (int i = 0; i < FsrQualityRawChoices.Length; i++)
        {
            string raw = FsrQualityRawChoices[i];
            arr[i] = new ComboChoice(raw, FormatFsrChoiceLabel(raw, outW, outH));
        }
        return arr;
    }

    private void RefreshDynamicFsrCombos()
    {
        ComboChoice[] updated = BuildFsrQualityChoices();
        string curVal = GetF10Value("upscaler_mode");
        PopulateComboChoices(cmbQuickFsr, updated, curVal);
        ComboBox settingsFsrCb;
        if (f10Combos.TryGetValue("upscaler_mode", out settingsFsrCb))
            PopulateComboChoices(settingsFsrCb, updated, curVal);
    }

    private static bool TryNormalizeCustomResolution(string raw, out string normalized, out int width, out int height)
    {
        normalized = "";
        width = 0;
        height = 0;
        if (string.IsNullOrEmpty(raw)) return false;
        string t = raw.Trim();
        if (t.Equals("4k", StringComparison.OrdinalIgnoreCase) || t.Equals("2160p", StringComparison.OrdinalIgnoreCase))
        { width = 3840; height = 2160; normalized = "3840x2160"; return true; }
        if (t.Equals("1440p", StringComparison.OrdinalIgnoreCase))
        { width = 2560; height = 1440; normalized = "2560x1440"; return true; }
        if (t.Equals("1080p", StringComparison.OrdinalIgnoreCase))
        { width = 1920; height = 1080; normalized = "1920x1080"; return true; }
        if (t.Equals("936p", StringComparison.OrdinalIgnoreCase))
        { width = 1664; height = 936; normalized = "1664x936"; return true; }
        if (t.Equals("720p", StringComparison.OrdinalIgnoreCase))
        { width = 1280; height = 720; normalized = "1280x720"; return true; }

        int xIdx = t.IndexOfAny(new char[] { 'x', 'X', '\u00D7' });
        if (xIdx <= 0 || xIdx >= t.Length - 1) return false;
        int pw, ph;
        if (!int.TryParse(t.Substring(0, xIdx).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out pw) ||
            !int.TryParse(t.Substring(xIdx + 1).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ph))
            return false;

        pw = (pw / 8) * 8;
        ph = (ph / 8) * 8;
        if (pw < 640 || ph < 360 || pw > 16384 || ph > 16384) return false;
        width = pw;
        height = ph;
        normalized = pw.ToString(CultureInfo.InvariantCulture) + "x" + ph.ToString(CultureInfo.InvariantCulture);
        return true;
    }

    private static string FormatResolutionLabel(string raw)
    {
        if (string.Equals(raw, "default", StringComparison.OrdinalIgnoreCase))
            return "Auto (Default)";
        if (raw == "3840x2160") return "16:9  -  3840x2160 (4K)";
        if (raw == "2560x1440") return "16:9  -  2560x1440 (QHD)";
        if (raw == "1920x1080") return "16:9  -  1920x1080 (FHD)";
        if (raw == "1664x936")  return "16:9  -  1664x936";
        if (raw == "1280x720")  return "16:9  -  1280x720 (HD)";
        if (raw == "3840x2400") return "16:10 -  3840x2400";
        if (raw == "2560x1600") return "16:10 -  2560x1600";
        if (raw == "1920x1200") return "16:10 -  1920x1200";
        if (raw == "5120x2160") return "21:9  -  5120x2160";
        if (raw == "3840x1600") return "21:9  -  3840x1600";
        if (raw == "3440x1440") return "21:9  -  3440x1440 (UWQHD)";
        if (raw == "2560x1080") return "21:9  -  2560x1080";
        if (raw == "7680x2160") return "32:9  -  7680x2160";
        if (raw == "5120x1440") return "32:9  -  5120x1440 (DQHD)";
        if (raw == "3840x1080") return "32:9  -  3840x1080";
        return "Custom - " + raw;
    }

    private static ComboChoice[] BuildResolutionChoices(string currentRes)
    {
        List<ComboChoice> list = new List<ComboChoice>();
        bool hasCurrent = false;
        for (int i = 0; i < ResolutionChoices.Length; i++)
        {
            string raw = ResolutionChoices[i];
            if (string.Equals(raw, currentRes, StringComparison.OrdinalIgnoreCase))
                hasCurrent = true;
            list.Add(new ComboChoice(raw, FormatResolutionLabel(raw)));
        }
        if (!string.IsNullOrEmpty(currentRes) &&
            !string.Equals(currentRes, "default", StringComparison.OrdinalIgnoreCase) &&
            !hasCurrent)
        {
            list.Add(new ComboChoice(currentRes, FormatResolutionLabel(currentRes)));
        }
        return list.ToArray();
    }

    private static ComboChoice[] BuildHudChoices(string[] choices, bool placement)
    {
        ComboChoice[] arr = new ComboChoice[choices.Length];
        for (int i = 0; i < choices.Length; i++)
        {
            string raw = choices[i];
            string label;
            if (string.Equals(raw, "default", StringComparison.OrdinalIgnoreCase))
                label = placement ? "Default (Centered)" : "Default (100%)";
            else if (placement)
                label = string.Equals(raw, "screen edges", StringComparison.OrdinalIgnoreCase) ? "Screen Edges" : "Centered";
            else
                label = raw;
            arr[i] = new ComboChoice(raw, label);
        }
        return arr;
    }

    private void ApplyCustomResolutionText(string inputText)
    {
        string norm;
        int w, h;
        if (!TryNormalizeCustomResolution(inputText, out norm, out w, out h))
        {
            MessageBox.Show(
                "Enter a valid Custom WxH resolution (for example 3440x1440 or 2880x1200, at least 640x360).\n" +
                "Custom dimensions are automatically rounded down to multiples of 8.",
                "Invalid Custom Resolution",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }
        SetF10Value("resolution", norm);
        SetStatusText(lblPlayFeedback, "Set Custom Resolution to " + norm + " (rounded down to multiple of 8; takes effect on next start).", "OkGreen");
    }

    private static void PopulateComboChoices(ComboBox cb, object[] choices, string selectedRaw)
    {
        if (cb == null) return;
        cb.Items.Clear();
        for (int i = 0; i < choices.Length; i++)
            cb.Items.Add(choices[i]);
        SelectComboValue(cb, selectedRaw);
    }

    // ==================== THEME ENGINE (SYSTEM / DARK / LIGHT) ====================
    private static bool DetectWindowsDarkMode()
    {
        try
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
            {
                if (key != null)
                {
                    object val = key.GetValue("AppsUseLightTheme");
                    if (val is int)
                        return ((int)val) == 0;
                }
            }
        }
        catch { }
        return true;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct OSVERSIONINFOEXW
    {
        public int dwOSVersionInfoSize;
        public int dwMajorVersion;
        public int dwMinorVersion;
        public int dwBuildNumber;
        public int dwPlatformId;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szCSDVersion;
        public ushort wServicePackMajor;
        public ushort wServicePackMinor;
        public ushort wSuiteMask;
        public byte wProductType;
        public byte wReserved;
    }

    [DllImport("ntdll.dll")]
    private static extern int RtlGetVersion(ref OSVERSIONINFOEXW versionInfo);

    private static bool IsWindows11OrLater()
    {
        try
        {
            OSVERSIONINFOEXW info = new OSVERSIONINFOEXW();
            info.dwOSVersionInfoSize = Marshal.SizeOf(typeof(OSVERSIONINFOEXW));
            if (RtlGetVersion(ref info) == 0 && info.dwBuildNumber > 0)
                return info.dwBuildNumber >= 22000;
        }
        catch { }
        try
        {
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
            {
                if (key != null)
                {
                    object raw = key.GetValue("CurrentBuildNumber") ?? key.GetValue("CurrentBuild");
                    int build;
                    if (raw != null && int.TryParse(raw.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out build))
                        return build >= 22000;
                }
            }
        }
        catch { }
        try
        {
            return Environment.OSVersion.Version.Build >= 22000;
        }
        catch { }
        return false;
    }

    private bool IsEffectiveDarkMode()
    {
        if (string.Equals(themeMode, "Dark", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(themeMode, "Light", StringComparison.OrdinalIgnoreCase)) return false;
        return DetectWindowsDarkMode();
    }

    private string GetThemeButtonLabel()
    {
        if (string.Equals(themeMode, "System", StringComparison.OrdinalIgnoreCase))
            return "Theme: System (" + (darkMode ? "Dark" : "Light") + ")";
        if (string.Equals(themeMode, "Dark", StringComparison.OrdinalIgnoreCase))
            return "Theme: Dark";
        return "Theme: Light";
    }

    private void SetThemeMode(string newMode)
    {
        if (string.Equals(newMode, "Dark", StringComparison.OrdinalIgnoreCase)) themeMode = "Dark";
        else if (string.Equals(newMode, "Light", StringComparison.OrdinalIgnoreCase)) themeMode = "Light";
        else themeMode = "System";

        ApplyThemeResources();
        SaveLauncherConfig();
        if (activeTab == "Input") RefreshInputModePanel();
        RefreshAll();
    }

    private void CycleThemeMode()
    {
        if (string.Equals(themeMode, "System", StringComparison.OrdinalIgnoreCase)) SetThemeMode("Dark");
        else if (string.Equals(themeMode, "Dark", StringComparison.OrdinalIgnoreCase)) SetThemeMode("Light");
        else SetThemeMode("System");
    }

    private void OnSystemUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (windowClosing) return;
        if (!string.Equals(themeMode, "System", StringComparison.OrdinalIgnoreCase)) return;
        if (e.Category == UserPreferenceCategory.General || e.Category == UserPreferenceCategory.Color)
        {
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (!windowClosing)
                    {
                        ApplyThemeResources();
                        RefreshAll();
                    }
                }));
            }
            catch { }
        }
    }

    private void ApplyThemeResources()
    {
        darkMode = IsEffectiveDarkMode();

        if (darkMode)
        {
            // Dark Mode: Obsidian Studio
            SetRes("BgApp", "#0D1016");
            SetRes("BgSidebar", "#12161F");
            SetRes("BgCard", "#171C26");
            SetRes("BgInput", "#10141D");
            SetRes("BgDisabled", "#131720");
            SetRes("BgHover", "#1F2633");
            SetRes("BgPressed", "#283142");
            SetRes("BgPill", "#1B212E");
            SetRes("BgTooltip", "#1C2230");
            SetRes("BorderSub", "#262E3D");
            SetRes("BorderStrong", "#364156");
            SetRes("BorderDisabled", "#202736");
            SetRes("Divider", "#222938");
            SetRes("FgPrimary", "#F3F5F8");
            SetRes("FgSecondary", "#98A2B3");
            SetRes("FgMuted", "#98A2B3");
            SetRes("FgDisabled", "#667085");
            SetRes("Accent", "#E5484D");
            SetRes("AccentHov", "#F05A5F");
            SetRes("AccentFg", "#FFFFFF");
            SetRes("AccentSoft", "#2B181C");
            SetRes("SwitchTrackOff", "#252D3D");
            SetRes("SwitchTrackBorderOff", "#39455B");
            SetRes("SwitchKnob", "#FFFFFF");
            SetRes("ScrollTrack", "#0F131B");
            SetRes("ScrollThumb", "#2E3748");
            SetRes("ScrollThumbHover", "#435068");
            SetRes("OkGreen", "#3DD68C");
            SetRes("OkSoft", "#132A20");
            SetRes("WarnAmber", "#F5B942");
            SetRes("WarnSoft", "#2B2313");
            SetRes("ErrRed", "#FF6B6B");
            SetRes("ErrSoft", "#2E1619");
        }
        else
        {
            // Light Mode: Alabaster Studio
            SetRes("BgApp", "#F4F6F9");
            SetRes("BgSidebar", "#EBEEF3");
            SetRes("BgCard", "#FFFFFF");
            SetRes("BgInput", "#F0F3F8");
            SetRes("BgDisabled", "#E9EDF4");
            SetRes("BgHover", "#EEF2F7");
            SetRes("BgPressed", "#DFE6F0");
            SetRes("BgPill", "#EEF2F7");
            SetRes("BgTooltip", "#FFFFFF");
            SetRes("BorderSub", "#D8DFEA");
            SetRes("BorderStrong", "#B4C0D2");
            SetRes("BorderDisabled", "#D0D8E5");
            SetRes("Divider", "#E4E9F1");
            SetRes("FgPrimary", "#12161F");
            SetRes("FgSecondary", "#525E70");
            SetRes("FgMuted", "#525E70");
            SetRes("FgDisabled", "#8A94A6");
            SetRes("Accent", "#C92A2A");
            SetRes("AccentHov", "#DC3838");
            SetRes("AccentFg", "#FFFFFF");
            SetRes("AccentSoft", "#FDECEC");
            SetRes("SwitchTrackOff", "#CBD5E1");
            SetRes("SwitchTrackBorderOff", "#94A3B8");
            SetRes("SwitchKnob", "#FFFFFF");
            SetRes("ScrollTrack", "#EAEFF5");
            SetRes("ScrollThumb", "#B7C3D4");
            SetRes("ScrollThumbHover", "#8B9BB2");
            SetRes("OkGreen", "#15803D");
            SetRes("OkSoft", "#E8F7EE");
            SetRes("WarnAmber", "#B45309");
            SetRes("WarnSoft", "#FEF5E4");
            SetRes("ErrRed", "#B91C1C");
            SetRes("ErrSoft", "#FDECEC");
        }

        ApplyTitleBarTheme();
        if (btnThemeToggle != null)
            btnThemeToggle.Content = GetThemeButtonLabel();
    }

    private void SetRes(string key, string hex)
    {
        SolidColorBrush b = (SolidColorBrush)(new BrushConverter().ConvertFrom(hex));
        b.Freeze();
        Resources[key] = b;
        if (Application.Current != null)
            Application.Current.Resources[key] = b;
    }

    private static object DynRes(string key)
    {
        return new DynamicResourceExtension(key);
    }

    private void InstallGlobalControlStyles()
    {
        try
        {
            string sbXaml =
                "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'" +
                "       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'" +
                "       TargetType='{x:Type ScrollBar}'>" +
                "  <Setter Property='Stylus.IsFlicksEnabled' Value='false'/>" +
                "  <Setter Property='Background' Value='Transparent'/>" +
                "  <Setter Property='Width' Value='8'/>" +
                "  <Setter Property='MinWidth' Value='8'/>" +
                "  <Setter Property='Margin' Value='0,6,3,6'/>" +
                "  <Setter Property='Template'>" +
                "    <Setter.Value>" +
                "      <ControlTemplate TargetType='{x:Type ScrollBar}'>" +
                "        <Grid Background='{TemplateBinding Background}' SnapsToDevicePixels='true'>" +
                "          <Track Name='PART_Track' IsDirectionReversed='true'>" +
                "            <Track.DecreaseRepeatButton>" +
                "              <RepeatButton Command='ScrollBar.PageUpCommand' Focusable='false' IsTabStop='false'>" +
                "                <RepeatButton.Template>" +
                "                  <ControlTemplate TargetType='{x:Type RepeatButton}'>" +
                "                    <Border Background='Transparent'/>" +
                "                  </ControlTemplate>" +
                "                </RepeatButton.Template>" +
                "              </RepeatButton>" +
                "            </Track.DecreaseRepeatButton>" +
                "            <Track.Thumb>" +
                "              <Thumb>" +
                "                <Thumb.Template>" +
                "                  <ControlTemplate TargetType='{x:Type Thumb}'>" +
                "                    <Border x:Name='Bd' Width='6' HorizontalAlignment='Center' CornerRadius='3' Background='{DynamicResource ScrollThumb}'/>" +
                "                    <ControlTemplate.Triggers>" +
                "                      <Trigger Property='IsMouseOver' Value='true'>" +
                "                        <Setter TargetName='Bd' Property='Background' Value='{DynamicResource ScrollThumbHover}'/>" +
                "                      </Trigger>" +
                "                      <Trigger Property='IsDragging' Value='true'>" +
                "                        <Setter TargetName='Bd' Property='Background' Value='{DynamicResource ScrollThumbHover}'/>" +
                "                      </Trigger>" +
                "                    </ControlTemplate.Triggers>" +
                "                  </ControlTemplate>" +
                "                </Thumb.Template>" +
                "              </Thumb>" +
                "            </Track.Thumb>" +
                "            <Track.IncreaseRepeatButton>" +
                "              <RepeatButton Command='ScrollBar.PageDownCommand' Focusable='false' IsTabStop='false'>" +
                "                <RepeatButton.Template>" +
                "                  <ControlTemplate TargetType='{x:Type RepeatButton}'>" +
                "                    <Border Background='Transparent'/>" +
                "                  </ControlTemplate>" +
                "                </RepeatButton.Template>" +
                "              </RepeatButton>" +
                "            </Track.IncreaseRepeatButton>" +
                "          </Track>" +
                "        </Grid>" +
                "      </ControlTemplate>" +
                "    </Setter.Value>" +
                "  </Setter>" +
                "  <Style.Triggers>" +
                "    <Trigger Property='Orientation' Value='Horizontal'>" +
                "      <Setter Property='Width' Value='Auto'/>" +
                "      <Setter Property='MinWidth' Value='0'/>" +
                "      <Setter Property='Height' Value='8'/>" +
                "      <Setter Property='MinHeight' Value='8'/>" +
                "      <Setter Property='Margin' Value='6,0,6,3'/>" +
                "      <Setter Property='Template'>" +
                "        <Setter.Value>" +
                "          <ControlTemplate TargetType='{x:Type ScrollBar}'>" +
                "            <Grid Background='{TemplateBinding Background}' SnapsToDevicePixels='true'>" +
                "              <Track Name='PART_Track' IsDirectionReversed='false'>" +
                "                <Track.DecreaseRepeatButton>" +
                "                  <RepeatButton Command='ScrollBar.PageLeftCommand' Focusable='false' IsTabStop='false'>" +
                "                    <RepeatButton.Template>" +
                "                      <ControlTemplate TargetType='{x:Type RepeatButton}'>" +
                "                        <Border Background='Transparent'/>" +
                "                      </ControlTemplate>" +
                "                    </RepeatButton.Template>" +
                "                  </RepeatButton>" +
                "                </Track.DecreaseRepeatButton>" +
                "                <Track.Thumb>" +
                "                  <Thumb>" +
                "                    <Thumb.Template>" +
                "                      <ControlTemplate TargetType='{x:Type Thumb}'>" +
                "                        <Border x:Name='Bd' Height='6' VerticalAlignment='Center' CornerRadius='3' Background='{DynamicResource ScrollThumb}'/>" +
                "                        <ControlTemplate.Triggers>" +
                "                          <Trigger Property='IsMouseOver' Value='true'>" +
                "                            <Setter TargetName='Bd' Property='Background' Value='{DynamicResource ScrollThumbHover}'/>" +
                "                          </Trigger>" +
                "                          <Trigger Property='IsDragging' Value='true'>" +
                "                            <Setter TargetName='Bd' Property='Background' Value='{DynamicResource ScrollThumbHover}'/>" +
                "                          </Trigger>" +
                "                        </ControlTemplate.Triggers>" +
                "                      </ControlTemplate>" +
                "                    </Thumb.Template>" +
                "                  </Thumb>" +
                "                </Track.Thumb>" +
                "                <Track.IncreaseRepeatButton>" +
                "                  <RepeatButton Command='ScrollBar.PageRightCommand' Focusable='false' IsTabStop='false'>" +
                "                    <RepeatButton.Template>" +
                "                      <ControlTemplate TargetType='{x:Type RepeatButton}'>" +
                "                        <Border Background='Transparent'/>" +
                "                      </ControlTemplate>" +
                "                    </RepeatButton.Template>" +
                "                  </RepeatButton>" +
                "                </Track.IncreaseRepeatButton>" +
                "              </Track>" +
                "            </Grid>" +
                "          </ControlTemplate>" +
                "        </Setter.Value>" +
                "      </Setter>" +
                "    </Trigger>" +
                "  </Style.Triggers>" +
                "</Style>";
            Style sbStyle = (Style)System.Windows.Markup.XamlReader.Parse(sbXaml);
            Resources[typeof(ScrollBar)] = sbStyle;
            if (Application.Current != null)
                Application.Current.Resources[typeof(ScrollBar)] = sbStyle;
        }
        catch { }

        try
        {
            string ttXaml =
                "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'" +
                "       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'" +
                "       TargetType='{x:Type ToolTip}'>" +
                "  <Setter Property='Background' Value='{DynamicResource BgTooltip}'/>" +
                "  <Setter Property='Foreground' Value='{DynamicResource FgPrimary}'/>" +
                "  <Setter Property='BorderBrush' Value='{DynamicResource BorderStrong}'/>" +
                "  <Setter Property='BorderThickness' Value='1'/>" +
                "  <Setter Property='Padding' Value='10,7,10,7'/>" +
                "  <Setter Property='FontSize' Value='12'/>" +
                "  <Setter Property='Template'>" +
                "    <Setter.Value>" +
                "      <ControlTemplate TargetType='{x:Type ToolTip}'>" +
                "        <Border Background='{TemplateBinding Background}'" +
                "                BorderBrush='{TemplateBinding BorderBrush}'" +
                "                BorderThickness='{TemplateBinding BorderThickness}'" +
                "                CornerRadius='8'" +
                "                Padding='{TemplateBinding Padding}'" +
                "                MaxWidth='340'>" +
                "          <ContentPresenter TextElement.Foreground='{TemplateBinding Foreground}'/>" +
                "        </Border>" +
                "      </ControlTemplate>" +
                "    </Setter.Value>" +
                "  </Setter>" +
                "</Style>";
            Style ttStyle = (Style)System.Windows.Markup.XamlReader.Parse(ttXaml);
            Resources[typeof(ToolTip)] = ttStyle;
            if (Application.Current != null)
                Application.Current.Resources[typeof(ToolTip)] = ttStyle;
        }
        catch { }

        try
        {
            string tbXaml =
                "<Style xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation'" +
                "       xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'" +
                "       TargetType='{x:Type TextBox}'>" +
                "  <Setter Property='Background' Value='{DynamicResource BgInput}'/>" +
                "  <Setter Property='Foreground' Value='{DynamicResource FgPrimary}'/>" +
                "  <Setter Property='CaretBrush' Value='{DynamicResource FgPrimary}'/>" +
                "  <Setter Property='BorderBrush' Value='{DynamicResource BorderSub}'/>" +
                "  <Setter Property='BorderThickness' Value='1'/>" +
                "  <Setter Property='Template'>" +
                "    <Setter.Value>" +
                "      <ControlTemplate TargetType='{x:Type TextBox}'>" +
                "        <Border x:Name='Bd' CornerRadius='8'" +
                "                Background='{TemplateBinding Background}'" +
                "                BorderBrush='{TemplateBinding BorderBrush}'" +
                "                BorderThickness='{TemplateBinding BorderThickness}'" +
                "                SnapsToDevicePixels='true'>" +
                "          <ScrollViewer x:Name='PART_ContentHost' Margin='0' VerticalAlignment='{TemplateBinding VerticalContentAlignment}'/>" +
                "        </Border>" +
                "        <ControlTemplate.Triggers>" +
                "          <Trigger Property='IsMouseOver' Value='true'>" +
                "            <Setter TargetName='Bd' Property='BorderBrush' Value='{DynamicResource BorderStrong}'/>" +
                "          </Trigger>" +
                "          <Trigger Property='IsKeyboardFocused' Value='true'>" +
                "            <Setter TargetName='Bd' Property='BorderBrush' Value='{DynamicResource Accent}'/>" +
                "          </Trigger>" +
                "        </ControlTemplate.Triggers>" +
                "      </ControlTemplate>" +
                "    </Setter.Value>" +
                "  </Setter>" +
                "</Style>";
            Style tbStyle = (Style)System.Windows.Markup.XamlReader.Parse(tbXaml);
            Resources[typeof(TextBox)] = tbStyle;
            if (Application.Current != null)
                Application.Current.Resources[typeof(TextBox)] = tbStyle;
        }
        catch { }
    }

    private void ApplyTitleBarTheme()
    {
        ApplyTitleBarThemeToWindow(this);
    }

    private void ApplyTitleBarThemeToWindow(Window targetWindow)
    {
        try
        {
            if (targetWindow == null) return;
            IntPtr hwnd = new WindowInteropHelper(targetWindow).Handle;
            if (hwnd == IntPtr.Zero) return;

            int darkVal = darkMode ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, 20, ref darkVal, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref darkVal, sizeof(int));

            if (IsWindows11OrLater())
            {
                try
                {
                    // COLORREF 0x00BBGGRR matching BgApp and FgPrimary
                    int captionColor = darkMode ? 0x0016100D : 0x00F9F6F4;
                    int textColor = darkMode ? 0x00F8F5F3 : 0x001F1612;
                    DwmSetWindowAttribute(hwnd, 35, ref captionColor, sizeof(int));
                    DwmSetWindowAttribute(hwnd, 36, ref textColor, sizeof(int));
                }
                catch { }
            }
        }
        catch { }
    }

    // ==================== SIDEBAR ====================
    private UIElement BuildSidebar()
    {
        Border side = new Border { BorderThickness = new Thickness(0, 0, 1, 0) };
        side.SetResourceReference(Border.BackgroundProperty, "BgSidebar");
        side.SetResourceReference(Border.BorderBrushProperty, "BorderSub");
        Grid.SetColumn(side, 0);

        DockPanel dock = new DockPanel { Margin = new Thickness(14, 22, 14, 16) };

        StackPanel brand = new StackPanel { Margin = new Thickness(8, 0, 0, 20) };
        TextBlock bTitle = new TextBlock { Text = "SAN", FontSize = 22, FontWeight = FontWeights.Bold };
        bTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        TextBlock bSub = new TextBlock { Text = "AMD-ENHANCED", FontSize = 11, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 2, 0, 0) };
        bSub.SetResourceReference(TextBlock.ForegroundProperty, "Accent");
        lblSidebarVersion = new TextBlock { Text = "v" + GetCurrentAppVersion(), FontSize = 11, Margin = new Thickness(0, 3, 0, 0) };
        lblSidebarVersion.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        brand.Children.Add(bTitle);
        brand.Children.Add(bSub);
        brand.Children.Add(lblSidebarVersion);
        DockPanel.SetDock(brand, Dock.Top);
        dock.Children.Add(brand);

        StackPanel bottom = new StackPanel();
        badgeSidebarUpdate = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 10),
            Cursor = Cursors.Hand,
            Visibility = Visibility.Collapsed
        };
        badgeSidebarUpdate.SetResourceReference(Border.BackgroundProperty, "BgCard");
        badgeSidebarUpdate.SetResourceReference(Border.BorderBrushProperty, "OkGreen");
        lblSidebarUpdateText = new TextBlock { Text = "Update Available", FontSize = 11.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap };
        lblSidebarUpdateText.SetResourceReference(TextBlock.ForegroundProperty, "OkGreen");
        badgeSidebarUpdate.Child = lblSidebarUpdateText;
        badgeSidebarUpdate.MouseLeftButtonUp += delegate { SwitchTab("Setup"); };
        bottom.Children.Add(badgeSidebarUpdate);

        btnThemeToggle = MakeButton(GetThemeButtonLabel(), "BgCard", "FgPrimary", 0, 34, 12, false);
        btnThemeToggle.Margin = new Thickness(0, 0, 0, 10);
        btnThemeToggle.ToolTip = "Click to cycle theme: System \u2192 Dark \u2192 Light";
        btnThemeToggle.Click += delegate
        {
            CycleThemeMode();
        };
        bottom.Children.Add(btnThemeToggle);

        Border statusCard = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(11, 9, 11, 9) };
        statusCard.SetResourceReference(Border.BackgroundProperty, "BgCard");
        statusCard.SetResourceReference(Border.BorderBrushProperty, "BorderSub");
        StackPanel stRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        dotSidebarStatus = new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        lblSidebarStatus = new TextBlock { Text = "Checking...", FontSize = 12 };
        lblSidebarStatus.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        stRow.Children.Add(dotSidebarStatus);
        stRow.Children.Add(lblSidebarStatus);
        statusCard.Child = stRow;
        bottom.Children.Add(statusCard);

        DockPanel.SetDock(bottom, Dock.Bottom);
        dock.Children.Add(bottom);

        StackPanel nav = new StackPanel();
        string[] tabs = new string[] { "Play", "Input", "Setup", "Saves", "Settings" };
        for (int i = 0; i < tabs.Length; i++)
        {
            string tabName = tabs[i];
            Border item = new Border
            {
                CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(3, 0, 0, 0),
                BorderBrush = Brushes.Transparent,
                Margin = new Thickness(0, 0, 0, 6),
                Padding = new Thickness(12, 11, 14, 11),
                Cursor = Cursors.Hand,
                Background = Brushes.Transparent
            };
            TextBlock tb = new TextBlock { Text = tabName, FontSize = 14, FontWeight = FontWeights.SemiBold };
            tb.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
            item.Child = tb;
            item.MouseLeftButtonUp += delegate { SwitchTab(tabName); };
            item.MouseEnter += delegate { if (item.Tag == null) item.SetResourceReference(Border.BackgroundProperty, "BgHover"); };
            item.MouseLeave += delegate { if (item.Tag == null) item.Background = Brushes.Transparent; };
            navItems[tabName] = item;
            nav.Children.Add(item);
        }
        dock.Children.Add(nav);

        side.Child = dock;
        return side;
    }

    private UIElement GetOrBuildPage(string name)
    {
        UIElement page;
        if (pages.TryGetValue(name, out page) && page != null)
            return page;
        switch (name)
        {
            case "Play": page = BuildPlayPage(); break;
            case "Input": page = BuildInputPage(); break;
            case "Setup": page = BuildSetupPage(); break;
            case "Saves": page = BuildSavesPage(); break;
            case "Settings": page = BuildSettingsPage(); break;
            default: return null;
        }
        pages[name] = page;
        return page;
    }

    private void SwitchTab(string name)
    {
        CancelKeybindCapture();
        activeTab = name;
        foreach (KeyValuePair<string, Border> kv in navItems)
        {
            bool active = (kv.Key == name);
            kv.Value.Tag = active ? "active" : null;
            if (active)
            {
                kv.Value.SetResourceReference(Border.BackgroundProperty, "BgCard");
                kv.Value.SetResourceReference(Border.BorderBrushProperty, "Accent");
            }
            else
            {
                kv.Value.Background = Brushes.Transparent;
                kv.Value.BorderBrush = Brushes.Transparent;
            }
        }
        ReloadSettingsIniIfChanged(true);
        pageHost.Content = GetOrBuildPage(name);
        if (name == "Input")
            RefreshInputModePanel();
        if (name == "Saves")
            TriggerSaveStatusScan();
        if (name == "Settings")
            ShowSettingsCategory(activeSettingsGroup);
        RefreshAll();
    }

    // ==================== TAB 1B: INPUT (4-WAY MODE SELECTOR) ====================
    private static bool TryNormalizeHexRgb(string raw, out string hex6)
    {
        hex6 = "";
        if (string.IsNullOrEmpty(raw)) return false;
        string s = raw.Trim();
        if (s.StartsWith("#", StringComparison.Ordinal))
            s = s.Substring(1).Trim();
        if (s.Length != 6) return false;
        for (int i = 0; i < 6; i++)
        {
            char c = s[i];
            bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!ok) return false;
        }
        hex6 = s.ToUpperInvariant();
        return true;
    }

    private static Color HexRgbToColor(string hex6)
    {
        try
        {
            byte r = byte.Parse(hex6.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte g = byte.Parse(hex6.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            byte b = byte.Parse(hex6.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return Color.FromRgb(r, g, b);
        }
        catch
        {
            return Color.FromRgb(0xE5, 0x48, 0x4D);
        }
    }

    private string GetEffectiveControlsIniPath()
    {
        if (!string.IsNullOrEmpty(controlsIniCustomPath))
            return controlsIniCustomPath.Trim();
        string resolved = GetControlsIniPath(false);
        if (File.Exists(resolved))
            return resolved;
        return "";
    }

    private void BrowseControlsIni()
    {
        try
        {
            using (System.Windows.Forms.OpenFileDialog dlg = new System.Windows.Forms.OpenFileDialog())
            {
                dlg.Title = "Select controls.ini file";
                dlg.Filter = "INI files (*.ini)|*.ini|All files (*.*)|*.*";
                string cur = GetControlsIniPath(true);
                string dir = System.IO.Path.GetDirectoryName(cur);
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    dlg.InitialDirectory = dir;
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                System.Windows.Forms.DialogResult res = (hwnd != IntPtr.Zero) ? dlg.ShowDialog(new Win32Owner(hwnd)) : dlg.ShowDialog();
                if (res == System.Windows.Forms.DialogResult.OK && !string.IsNullOrEmpty(dlg.FileName))
                {
                    controlsIniCustomPath = dlg.FileName;
                    LoadControlsIni();
                    SaveLauncherConfig();
                    RefreshInputModePanel();
                }
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not browse for controls.ini:\n" + ex.Message, "File Picker Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private KeybindDef FindKeybindDef(string bindKey)
    {
        for (int i = 0; i < keybindDefs.Length; i++)
        {
            if (string.Equals(keybindDefs[i].IniKey, bindKey, StringComparison.OrdinalIgnoreCase))
                return keybindDefs[i];
        }
        return null;
    }

    private void CancelKeybindCapture()
    {
        if (capturingBindDef == null) return;
        KeybindDef prevDef = capturingBindDef;
        int prevSlot = capturingBindSlot;
        capturingBindDef = null;
        capturingBindSlot = -1;
        if (keybindCaptureBanner != null)
            keybindCaptureBanner.Visibility = Visibility.Collapsed;
        UpdateSingleKeybindBadge(prevDef, prevSlot);
    }

    private void StartKeybindCapture(KeybindDef def, int slot, string actionLabel)
    {
        if (capturingBindDef != null)
            CancelKeybindCapture();
        capturingBindDef = def;
        capturingBindSlot = slot;
        UpdateSingleKeybindBadge(def, slot);
        string shownLabel = !string.IsNullOrEmpty(actionLabel) ? actionLabel : def.Label;
        if (lblKeybindCapturePrompt != null)
            lblKeybindCapturePrompt.Text = "Listening for " + shownLabel + " (" + (slot == 0 ? "Primary" : "Secondary") + ") \u2014 Press any key or mouse button... (Esc to cancel, Backspace/Del to clear)";
        if (keybindCaptureBanner != null)
            keybindCaptureBanner.Visibility = Visibility.Visible;
        try { Focus(); } catch { }
    }

    private void ApplyCapturedKeybind(string token)
    {
        if (capturingBindDef == null) return;
        KeybindDef def = capturingBindDef;
        int slot = capturingBindSlot;
        if (slot == 0)
            def.Primary = token ?? "";
        else
            def.Secondary = token ?? "";
        capturingBindDef = null;
        capturingBindSlot = -1;
        if (keybindCaptureBanner != null)
            keybindCaptureBanner.Visibility = Visibility.Collapsed;
        SaveControlsIni();
        UpdateSingleKeybindBadge(def, 0);
        UpdateSingleKeybindBadge(def, 1);
    }

    private void OnWindowPreviewKeyDownForBind(object sender, KeyEventArgs e)
    {
        if (capturingBindDef == null) return;
        Key k = (e.Key == Key.System) ? e.SystemKey : e.Key;
        e.Handled = true;
        if (k == Key.Escape)
        {
            CancelKeybindCapture();
            return;
        }
        if (k == Key.Back || k == Key.Delete)
        {
            ApplyCapturedKeybind("");
            return;
        }
        string token = WpfKeyToIniToken(k);
        if (!string.IsNullOrEmpty(token))
            ApplyCapturedKeybind(token);
    }

    private void OnWindowPreviewMouseDownForBind(object sender, MouseButtonEventArgs e)
    {
        if (capturingBindDef == null) return;
        string token = null;
        if (e.ChangedButton == MouseButton.Left) token = "Mouse1";
        else if (e.ChangedButton == MouseButton.Right) token = "Mouse2";
        else if (e.ChangedButton == MouseButton.Middle) token = "Mouse3";
        else if (e.ChangedButton == MouseButton.XButton1) token = "Mouse4";
        else if (e.ChangedButton == MouseButton.XButton2) token = "Mouse5";
        if (string.IsNullOrEmpty(token)) return;
        e.Handled = true;
        ApplyCapturedKeybind(token);
    }

    private void OnWindowPreviewMouseWheelForBind(object sender, MouseWheelEventArgs e)
    {
        if (capturingBindDef == null) return;
        if (e.Delta == 0) return;
        e.Handled = true;
        ApplyCapturedKeybind(e.Delta > 0 ? "WheelUp" : "WheelDown");
    }

    private static string WpfKeyToIniToken(Key k)
    {
        if (k >= Key.A && k <= Key.Z)
            return ((char)('A' + (k - Key.A))).ToString();
        if (k >= Key.D0 && k <= Key.D9)
            return ((char)('0' + (k - Key.D0))).ToString();
        if (k >= Key.NumPad0 && k <= Key.NumPad9)
            return "Num" + (k - Key.NumPad0).ToString(CultureInfo.InvariantCulture);
        if (k >= Key.F1 && k <= Key.F12)
            return "F" + (1 + (k - Key.F1)).ToString(CultureInfo.InvariantCulture);

        switch (k)
        {
            case Key.Space: return "Space";
            case Key.Enter: return "Enter";
            case Key.Tab: return "Tab";
            case Key.LeftShift: return "LShift";
            case Key.RightShift: return "RShift";
            case Key.LeftCtrl: return "LCtrl";
            case Key.RightCtrl: return "RCtrl";
            case Key.LeftAlt: return "LAlt";
            case Key.RightAlt: return "RAlt";
            case Key.Capital: return "CapsLock";
            case Key.Up: return "Up";
            case Key.Down: return "Down";
            case Key.Left: return "Left";
            case Key.Right: return "Right";
            case Key.Insert: return "Insert";
            case Key.Home: return "Home";
            case Key.End: return "End";
            case Key.PageUp: return "PageUp";
            case Key.PageDown: return "PageDown";
            case Key.OemMinus: return "Minus";
            case Key.OemPlus: return "Equals";
            case Key.OemComma: return "Comma";
            case Key.OemPeriod: return "Period";
            case Key.OemQuestion: return "Slash";
            case Key.OemSemicolon: return "Semicolon";
            case Key.OemOpenBrackets: return "LBracket";
            case Key.OemCloseBrackets: return "RBracket";
            case Key.OemPipe: return "Backslash";
            case Key.OemTilde: return "Grave";
            case Key.OemQuotes: return "Quote";
            default: return "";
        }
    }

    private static string FormatKeyBadgeLabel(string rawToken)
    {
        if (string.IsNullOrEmpty(rawToken)) return "\u2014";
        string u = rawToken.Trim().ToUpperInvariant();
        if (u.Length == 0) return "\u2014";
        switch (u)
        {
            case "MOUSE1": case "LMB": return "LMB";
            case "MOUSE2": case "RMB": return "RMB";
            case "MOUSE3": case "MMB": return "MMB";
            case "MOUSE4": case "XBUTTON1": return "Mouse 4";
            case "MOUSE5": case "XBUTTON2": return "Mouse 5";
            case "WHEELUP": case "MWHEELUP": return "Wheel Up";
            case "WHEELDOWN": case "MWHEELDOWN": return "Wheel Down";
            case "LSHIFT": case "LEFT_SHIFT": case "LEFTSHIFT": return "L Shift";
            case "RSHIFT": case "RIGHT_SHIFT": case "RIGHTSHIFT": return "R Shift";
            case "SHIFT": return "Shift";
            case "LCTRL": case "LCONTROL": case "LEFT_CTRL": case "LEFTCTRL": return "L Ctrl";
            case "RCTRL": case "RCONTROL": case "RIGHT_CTRL": case "RIGHTCTRL": return "R Ctrl";
            case "CTRL": case "CONTROL": return "Ctrl";
            case "LALT": case "LMENU": case "LEFT_ALT": case "LEFTALT": return "L Alt";
            case "RALT": case "RMENU": case "RIGHT_ALT": case "RIGHTALT": return "R Alt";
            case "ALT": case "MENU": return "Alt";
            case "SPACE": case "SPACEBAR": return "Space";
            case "ENTER": case "RETURN": return "Enter";
            case "TAB": return "Tab";
            case "ESC": case "ESCAPE": return "Esc";
            case "BACKSPACE": case "BACK": return "Backspace";
            case "CAPSLOCK": case "CAPS": return "Caps Lock";
            case "INSERT": case "INS": return "Ins";
            case "DELETE": case "DEL": return "Del";
            case "HOME": return "Home";
            case "END": return "End";
            case "PAGEUP": case "PGUP": return "PgUp";
            case "PAGEDOWN": case "PGDN": return "PgDn";
            case "UP": case "ARROW_UP": return "Up";
            case "DOWN": case "ARROW_DOWN": return "Down";
            case "LEFT": case "ARROW_LEFT": return "Left";
            case "RIGHT": case "ARROW_RIGHT": return "Right";
            case "MINUS": return "-";
            case "EQUALS": case "PLUS": return "=";
            case "COMMA": return ",";
            case "PERIOD": case "DOT": return ".";
            case "SLASH": return "/";
            case "SEMICOLON": return ";";
            case "LBRACKET": return "[";
            case "RBRACKET": return "]";
            case "BACKSLASH": return "\\";
            case "GRAVE": case "TILDE": return "`";
            case "QUOTE": return "'";
        }
        if (u.StartsWith("NUMPAD", StringComparison.Ordinal) && u.Length == 7)
            return "Num " + u.Substring(6);
        if (u.StartsWith("NUM", StringComparison.Ordinal) && u.Length == 4)
            return "Num " + u.Substring(3);
        return u;
    }

    private void UpdateSingleKeybindBadge(KeybindDef def, int slot)
    {
        if (def == null) return;
        string dictKey = def.IniKey + ":" + slot.ToString(CultureInfo.InvariantCulture);
        List<Button> btns;
        if (!keybindBadgeButtons.TryGetValue(dictKey, out btns) || btns == null) return;
        bool isCapturing = (capturingBindDef == def && capturingBindSlot == slot);
        string tok = (slot == 0) ? def.Primary : def.Secondary;
        for (int i = 0; i < btns.Count; i++)
        {
            if (btns[i] != null)
                ApplyKeybindBadgeStyle(btns[i], tok, isCapturing);
        }
    }

    private void SelectKeybindCategory(string categoryName)
    {
        if (string.IsNullOrEmpty(categoryName) || !keybindCategoryPanels.ContainsKey(categoryName))
            categoryName = "On Foot";
        CancelKeybindCapture();
        selectedKeybindCategory = categoryName;

        foreach (KeyValuePair<string, Button> kv in keybindCategoryPills)
        {
            bool active = string.Equals(kv.Key, selectedKeybindCategory, StringComparison.OrdinalIgnoreCase);
            Button pill = kv.Value;
            if (active)
            {
                pill.Background = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
                pill.BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
                pill.Foreground = Brushes.White;
                pill.FontWeight = FontWeights.Bold;
            }
            else
            {
                if (darkMode)
                {
                    pill.Background = new SolidColorBrush(Color.FromRgb(0x17, 0x1C, 0x26));
                    pill.BorderBrush = new SolidColorBrush(Color.FromRgb(0x26, 0x2F, 0x40));
                }
                else
                {
                    pill.SetResourceReference(Button.BackgroundProperty, "BgCard");
                    pill.SetResourceReference(Button.BorderBrushProperty, "BorderSub");
                }
                pill.SetResourceReference(Button.ForegroundProperty, "FgSecondary");
                pill.FontWeight = FontWeights.SemiBold;
            }
        }

        foreach (KeyValuePair<string, StackPanel> kv in keybindCategoryPanels)
        {
            bool active = string.Equals(kv.Key, selectedKeybindCategory, StringComparison.OrdinalIgnoreCase);
            kv.Value.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ApplyKeybindBadgeStyle(Button btn, string token, bool isCapturing)
    {
        if (isCapturing)
        {
            btn.Content = "Press key...";
            btn.Background = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
            btn.Foreground = Brushes.White;
            btn.BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D));
            btn.FontWeight = FontWeights.Bold;
            return;
        }
        bool hasBind = !string.IsNullOrEmpty(token);
        btn.Content = FormatKeyBadgeLabel(token);
        btn.FontWeight = hasBind ? FontWeights.SemiBold : FontWeights.Normal;
        if (hasBind)
        {
            if (darkMode)
            {
                btn.Background = new SolidColorBrush(Color.FromRgb(0x12, 0x16, 0x1F));
                btn.BorderBrush = new SolidColorBrush(Color.FromRgb(0x36, 0x41, 0x56));
            }
            else
            {
                btn.SetResourceReference(Button.BackgroundProperty, "BgInput");
                btn.SetResourceReference(Button.BorderBrushProperty, "BorderSub");
            }
            btn.SetResourceReference(Button.ForegroundProperty, "FgPrimary");
        }
        else
        {
            btn.Background = Brushes.Transparent;
            if (darkMode)
                btn.BorderBrush = new SolidColorBrush(Color.FromRgb(0x26, 0x2F, 0x40));
            else
                btn.SetResourceReference(Button.BorderBrushProperty, "BorderSub");
            btn.SetResourceReference(Button.ForegroundProperty, "FgMuted");
        }
    }

    private UIElement BuildKeybindingsTable()
    {
        keybindBadgeButtons.Clear();
        keybindCategoryPills.Clear();
        keybindCategoryPanels.Clear();
        StackPanel wrap = new StackPanel { Margin = new Thickness(0, 14, 0, 0) };

        // Header bar: title + Reset to Defaults button
        DockPanel headerBar = new DockPanel { Margin = new Thickness(0, 0, 0, 10) };
        Button btnResetBinds = MakeButton("Reset to Defaults", "BgInput", "FgPrimary", 132, 28, 11.5, false);
        btnResetBinds.ToolTip = "Restore all keyboard and mouse bindings across every category to their default controls.";
        btnResetBinds.Click += delegate
        {
            CancelKeybindCapture();
            for (int i = 0; i < keybindDefs.Length; i++)
            {
                keybindDefs[i].Primary = keybindDefs[i].DefaultPrimary;
                keybindDefs[i].Secondary = keybindDefs[i].DefaultSecondary;
            }
            SaveControlsIni();
            for (int i = 0; i < keybindDefs.Length; i++)
            {
                UpdateSingleKeybindBadge(keybindDefs[i], 0);
                UpdateSingleKeybindBadge(keybindDefs[i], 1);
            }
        };
        DockPanel.SetDock(btnResetBinds, Dock.Right);
        headerBar.Children.Add(btnResetBinds);

        StackPanel titleBlock = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        titleBlock.Children.Add(MakeSectionLabel("KEYBINDINGS"));
        TextBlock sub = new TextBlock
        {
            Text = "Click any Primary or Secondary badge to assign a key, mouse button (including Mouse 4 & Mouse 5), or scroll wheel. Shared controls stay synced across categories.",
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 1, 10, 0)
        };
        sub.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        titleBlock.Children.Add(sub);
        headerBar.Children.Add(titleBlock);
        wrap.Children.Add(headerBar);

        // Horizontal category filter pill bar (8 in-game control categories)
        Border pillBarFrame = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
            Margin = new Thickness(0, 0, 0, 10),
            Background = darkMode ? new SolidColorBrush(Color.FromRgb(0x12, 0x16, 0x1F)) : (Brush)TryFindResource("BgInput"),
            BorderBrush = darkMode ? new SolidColorBrush(Color.FromRgb(0x36, 0x41, 0x56)) : (Brush)TryFindResource("BorderSub")
        };
        Grid pillGrid = new Grid();
        for (int c = 0; c < keybindCategories.Length; c++)
        {
            if (c > 0)
                pillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(4) });
            pillGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        for (int c = 0; c < keybindCategories.Length; c++)
        {
            KeybindCategoryDef cat = keybindCategories[c];
            string catName = cat.Name;
            Button pill = MakeButton(catName, "BgInput", "FgSecondary", 0, 30, 11.5, true);
            pill.Padding = new Thickness(4, 0, 4, 0);
            pill.ToolTip = cat.ToolTip;
            pill.Click += delegate { SelectKeybindCategory(catName); };
            keybindCategoryPills[catName] = pill;
            Grid.SetColumn(pill, c * 2);
            pillGrid.Children.Add(pill);
        }
        pillBarFrame.Child = pillGrid;
        wrap.Children.Add(pillBarFrame);

        // Capture status banner (shown while listening)
        keybindCaptureBanner = new Border
        {
            CornerRadius = new CornerRadius(7),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 8),
            Visibility = Visibility.Collapsed,
            Background = darkMode ? new SolidColorBrush(Color.FromRgb(0x28, 0x16, 0x1B)) : new SolidColorBrush(Color.FromRgb(0xFD, 0xED, 0xEE)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D))
        };
        lblKeybindCapturePrompt = new TextBlock
        {
            Text = "Press any key or mouse button... (Esc to cancel, Backspace/Del to clear)",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap
        };
        lblKeybindCapturePrompt.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        keybindCaptureBanner.Child = lblKeybindCapturePrompt;
        wrap.Children.Add(keybindCaptureBanner);

        // Table container
        Border tableFrame = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Background = darkMode ? new SolidColorBrush(Color.FromRgb(0x12, 0x16, 0x1F)) : (Brush)TryFindResource("BgInput"),
            BorderBrush = darkMode ? new SolidColorBrush(Color.FromRgb(0x36, 0x41, 0x56)) : (Brush)TryFindResource("BorderSub")
        };
        StackPanel tableBody = new StackPanel();

        // Column header row
        Border hdrRow = new Border
        {
            Padding = new Thickness(12, 8, 12, 8),
            BorderThickness = new Thickness(0, 0, 0, 1),
            CornerRadius = new CornerRadius(7, 7, 0, 0),
            Background = darkMode ? new SolidColorBrush(Color.FromRgb(0x17, 0x1C, 0x26)) : (Brush)TryFindResource("BgCard"),
            BorderBrush = darkMode ? new SolidColorBrush(Color.FromRgb(0x36, 0x41, 0x56)) : (Brush)TryFindResource("BorderSub")
        };
        Grid hdrGrid = new Grid();
        hdrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        hdrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });
        hdrGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });

        TextBlock hAct = new TextBlock { Text = "ACTION", FontSize = 11, FontWeight = FontWeights.Bold };
        hAct.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        hdrGrid.Children.Add(hAct);

        TextBlock hPri = new TextBlock { Text = "PRIMARY", FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center };
        hPri.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        Grid.SetColumn(hPri, 1);
        hdrGrid.Children.Add(hPri);

        TextBlock hSec = new TextBlock { Text = "SECONDARY", FontSize = 11, FontWeight = FontWeights.Bold, HorizontalAlignment = HorizontalAlignment.Center };
        hSec.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        Grid.SetColumn(hSec, 2);
        hdrGrid.Children.Add(hSec);

        hdrRow.Child = hdrGrid;
        tableBody.Children.Add(hdrRow);

        // Pre-build all 8 category row panels inside one host Grid for instant, flicker-free switching
        Grid rowsHost = new Grid();
        for (int c = 0; c < keybindCategories.Length; c++)
        {
            KeybindCategoryDef cat = keybindCategories[c];
            StackPanel catRows = new StackPanel { Visibility = Visibility.Collapsed };

            for (int i = 0; i < cat.Rows.Length; i++)
            {
                KeybindActionRow actionRow = cat.Rows[i];
                KeybindDef def = FindKeybindDef(actionRow.BindKey);
                if (def == null) continue;
                bool isLast = (i == cat.Rows.Length - 1);
                Border rowBorder = new Border
                {
                    Padding = new Thickness(12, 6, 12, 6),
                    BorderThickness = isLast ? new Thickness(0) : new Thickness(0, 0, 0, 1),
                    CornerRadius = isLast ? new CornerRadius(0, 0, 7, 7) : new CornerRadius(0),
                    Background = (i % 2 == 1)
                        ? (darkMode ? new SolidColorBrush(Color.FromRgb(0x17, 0x1C, 0x26)) : (Brush)TryFindResource("BgCard"))
                        : Brushes.Transparent,
                    BorderBrush = darkMode ? new SolidColorBrush(Color.FromRgb(0x23, 0x2B, 0x3A)) : (Brush)TryFindResource("BorderSub")
                };

                Grid rGrid = new Grid();
                rGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });
                rGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(126) });

                TextBlock lblAction = new TextBlock
                {
                    Text = actionRow.ActionLabel,
                    FontSize = 12.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Margin = new Thickness(0, 0, 10, 0)
                };
                lblAction.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
                rGrid.Children.Add(lblAction);

                for (int slot = 0; slot < 2; slot++)
                {
                    KeybindDef capDef = def;
                    string capLabel = actionRow.ActionLabel;
                    int capSlot = slot;
                    Button badge = MakeButton("", "BgInput", "FgPrimary", 112, 28, 12, true);
                    badge.Padding = new Thickness(8, 0, 8, 0);
                    badge.HorizontalAlignment = HorizontalAlignment.Center;
                    badge.ToolTip = "Click to bind a key or mouse button (Esc to cancel, Backspace/Del to clear).";
                    badge.Click += delegate { StartKeybindCapture(capDef, capSlot, capLabel); };
                    string dictKey = def.IniKey + ":" + capSlot.ToString(CultureInfo.InvariantCulture);
                    List<Button> list;
                    if (!keybindBadgeButtons.TryGetValue(dictKey, out list))
                    {
                        list = new List<Button>();
                        keybindBadgeButtons[dictKey] = list;
                    }
                    list.Add(badge);
                    ApplyKeybindBadgeStyle(badge, capSlot == 0 ? def.Primary : def.Secondary, false);
                    Grid.SetColumn(badge, slot + 1);
                    rGrid.Children.Add(badge);
                }

                rowBorder.Child = rGrid;
                catRows.Children.Add(rowBorder);
            }

            keybindCategoryPanels[cat.Name] = catRows;
            rowsHost.Children.Add(catRows);
        }

        tableBody.Children.Add(rowsHost);
        tableFrame.Child = tableBody;
        wrap.Children.Add(tableFrame);

        SelectKeybindCategory(selectedKeybindCategory);
        return wrap;
    }

    private UIElement BuildInputPage()
    {
        ScrollViewer sv = new ScrollViewer
        {
            Margin = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Border pageWrap = new Border { Padding = new Thickness(28, 22, 28, 22) };
        StackPanel sp = new StackPanel();

        sp.Children.Add(MakeTitle("Input", "Choose how you want to play. Controls and on-screen button prompts adjust automatically to your selection."));

        // 4-Way Mode Selector Card
        StackPanel modeCard = new StackPanel();
        modeCard.Children.Add(MakeSectionLabel("INPUT MODE"));

        Grid segGrid = new Grid { Margin = new Thickness(0, 4, 0, 2) };
        string[] modeKeys = new string[] { "auto", "kbm", "xbox", "playstation" };
        string[] modeLabels = new string[] { "Auto", "KBM", "Xbox", "PlayStation" };
        string[] modeTips = new string[]
        {
            "Automatically switches between controller and keyboard & mouse as you play.",
            "Play with keyboard and mouse, including sensitivity options and custom keybindings.",
            "Play with an Xbox controller and Xbox on-screen button prompts.",
            "Play with a PlayStation controller, PlayStation button prompts, and DualSense features."
        };
        for (int i = 0; i < modeKeys.Length; i++)
        {
            if (i > 0)
                segGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
            segGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }
        inputModeBtns.Clear();
        for (int i = 0; i < modeKeys.Length; i++)
        {
            string mk = modeKeys[i];
            Button mb = MakeButton(modeLabels[i], "BgInput", "FgPrimary", 0, 38, 13, true);
            mb.ToolTip = modeTips[i];
            mb.Click += delegate
            {
                inputMode = mk;
                SyncLegacyInputFields();
                SaveLauncherConfig();
                RefreshInputModePanel();
                RefreshAll();
            };
            inputModeBtns[mk] = mb;
            Grid.SetColumn(mb, i * 2);
            segGrid.Children.Add(mb);
        }
        modeCard.Children.Add(segGrid);

        sp.Children.Add(MakeCard(modeCard));

        pnlInputDynamic = new StackPanel();
        sp.Children.Add(pnlInputDynamic);

        pageWrap.Child = sp;
        sv.Content = pageWrap;

        RefreshInputModePanel();
        return sv;
    }

    private string GetInputModeSummaryText()
    {
        if (inputMode == "kbm")
            return "Keyboard & mouse with sensitivity options and customizable keybindings.";
        if (inputMode == "xbox")
            return "Xbox controller with standard Xbox button prompts.";
        if (inputMode == "playstation")
            return "PlayStation controller with PlayStation button prompts and DualSense features.";
        return "Automatically switches between controller and keyboard & mouse as you play.";
    }

    private void SyncLegacyInputFields()
    {
        if (inputMode == "kbm")
        {
            controlsMode = "mnk";
            promptStyle = "keys";
        }
        else if (inputMode == "xbox")
        {
            controlsMode = "pad";
            promptStyle = "xbox";
        }
        else if (inputMode == "playstation")
        {
            controlsMode = "pad";
            promptStyle = "playstation";
        }
        else
        {
            controlsMode = "auto";
            promptStyle = "auto";
        }
    }

    private void AppendDualSenseQuickSettings(StackPanel card)
    {
        card.Children.Add(MakeTitledComboRow(
            "DualSense Trigger Resistance",
            "Controls PlayStation DualSense adaptive trigger behavior (LARP_DS_TRIGGERS).",
            "0 = Off, 1 = Title Dynamic Effects, 2 = Fixed Strong Test, 3 = PlayStation Demo Preset.",
            new object[]
            {
                new ComboChoice("0", "Off"),
                new ComboChoice("1", "Title Dynamic Effects"),
                new ComboChoice("2", "Fixed Strong Test"),
                new ComboChoice("3", "PlayStation Demo Preset")
            },
            dsTriggers,
            delegate(string v)
            {
                dsTriggers = v;
                SaveLauncherConfig();
            }));

        bool isCustomLb = !string.Equals(dsLightbar, "dynamic", StringComparison.OrdinalIgnoreCase);
        card.Children.Add(MakeTitledComboRow(
            "Light Bar Color",
            "Let the game change your DualSense light bar automatically, or pick a custom color.",
            "Exports LARP_DS_LIGHTBAR when a custom RGB color is selected.",
            new object[]
            {
                new ComboChoice("dynamic", "Match Game (Dynamic)"),
                new ComboChoice("custom", "Custom Color")
            },
            isCustomLb ? "custom" : "dynamic",
            delegate(string v)
            {
                if (v == "dynamic")
                    dsLightbar = "dynamic";
                else if (string.Equals(dsLightbar, "dynamic", StringComparison.OrdinalIgnoreCase))
                    dsLightbar = "E5484D";
                SaveLauncherConfig();
                RefreshInputModePanel();
            }));

        if (isCustomLb)
        {
            string curHex;
            if (!TryNormalizeHexRgb(dsLightbar, out curHex))
                curHex = "E5484D";

            Grid hexRow = new Grid { Margin = new Thickness(0, 8, 0, 6) };
            hexRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            hexRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
            hexRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            Border swatch = new Border
            {
                Width = 32,
                Height = 32,
                CornerRadius = new CornerRadius(7),
                BorderThickness = new Thickness(1),
                Margin = new Thickness(0, 0, 10, 0),
                Background = new SolidColorBrush(HexRgbToColor(curHex))
            };
            swatch.SetResourceReference(Border.BorderBrushProperty, "BorderSub");
            hexRow.Children.Add(swatch);

            TextBox txtHex = new TextBox
            {
                Text = curHex,
                MaxLength = 7,
                Height = 32,
                Padding = new Thickness(10, 5, 10, 5),
                FontFamily = new FontFamily("Consolas, Courier New"),
                FontSize = 13,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            txtHex.SetResourceReference(TextBox.BackgroundProperty, "BgInput");
            txtHex.SetResourceReference(TextBox.ForegroundProperty, "FgPrimary");
            txtHex.SetResourceReference(TextBox.CaretBrushProperty, "FgPrimary");
            txtHex.SetResourceReference(TextBox.BorderBrushProperty, "BorderSub");
            Grid.SetColumn(txtHex, 1);
            hexRow.Children.Add(txtHex);

            TextBlock lblHexStatus = new TextBlock
            {
                Text = "6-character color code (e.g. E5484D)",
                FontSize = 11.5,
                Margin = new Thickness(10, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            lblHexStatus.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
            Grid.SetColumn(lblHexStatus, 2);
            hexRow.Children.Add(lblHexStatus);

            txtHex.TextChanged += delegate
            {
                if (suppressSync) return;
                string norm;
                if (TryNormalizeHexRgb(txtHex.Text, out norm))
                {
                    dsLightbar = norm;
                    swatch.Background = new SolidColorBrush(HexRgbToColor(norm));
                    lblHexStatus.Text = "Color applied: #" + norm;
                    lblHexStatus.SetResourceReference(TextBlock.ForegroundProperty, "OkGreen");
                    SaveLauncherConfig();
                }
                else
                {
                    lblHexStatus.Text = "Enter 6 hex characters (0-9, A-F)";
                    lblHexStatus.SetResourceReference(TextBlock.ForegroundProperty, "WarnAmber");
                }
            };
            card.Children.Add(hexRow);

            // Quick RGB Swatch Presets
            WrapPanel presets = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
            string[,] presetColors = new string[,]
            {
                { "Crimson", "E5484D" },
                { "PS Blue", "00439C" },
                { "Amber", "F59E0B" },
                { "Magenta", "EC4899" },
                { "White", "FFFFFF" }
            };
            for (int p = 0; p < presetColors.GetLength(0); p++)
            {
                string pName = presetColors[p, 0];
                string pHex = presetColors[p, 1];
                Button pb = MakeButton(pName, "BgInput", "FgPrimary", 0, 28, 11.5, false);
                pb.Padding = new Thickness(10, 0, 10, 0);
                pb.Margin = new Thickness(0, 0, 6, 4);
                pb.ToolTip = pName + " (#" + pHex + ")";
                pb.Click += delegate
                {
                    dsLightbar = pHex;
                    SaveLauncherConfig();
                    RefreshInputModePanel();
                };
                presets.Children.Add(pb);
            }
            card.Children.Add(presets);
        }
    }

    private void RefreshInputModePanel()
    {
        CancelKeybindCapture();
        foreach (KeyValuePair<string, Button> kv in inputModeBtns)
        {
            bool active = string.Equals(kv.Key, inputMode, StringComparison.OrdinalIgnoreCase);
            kv.Value.SetResourceReference(Button.BackgroundProperty, active ? "Accent" : "BgInput");
            kv.Value.SetResourceReference(Button.ForegroundProperty, active ? "AccentFg" : "FgPrimary");
            kv.Value.SetResourceReference(Button.BorderBrushProperty, active ? "Accent" : "BorderSub");
        }
        if (pnlInputDynamic == null) return;

        suppressSync = true;
        try
        {
            pnlInputDynamic.Children.Clear();
            StackPanel card = new StackPanel();

            if (inputMode == "auto")
            {
                card.Children.Add(MakeSectionLabel("AUTO DETECT — QUICK SETTINGS"));
                TextBlock desc = new TextBlock
                {
                    Text = "Automatically switches between controller and keyboard & mouse as you play. Tune DualSense and mouse defaults below.",
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 6)
                };
                desc.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
                card.Children.Add(desc);

                AppendDualSenseQuickSettings(card);

                Border autoDiv = MakeDivider();
                autoDiv.Margin = new Thickness(0, 12, 0, 10);
                card.Children.Add(autoDiv);

                card.Children.Add(MakeSectionLabel("MOUSE QUICK SETTINGS"));
                card.Children.Add(MakeTitledComboRow(
                    "Mouse Sensitivity",
                    "Adjust how fast the camera turns when using keyboard & mouse.",
                    "Synced two-way with controls.ini and LARP_MOUSE_SENS.",
                    new object[] { "0.25", "0.5", "0.75", "1.0", "1.25", "1.5", "2.0", "2.5", "3.0" },
                    mouseSensitivity,
                    delegate(string v)
                    {
                        mouseSensitivity = v;
                        SaveControlsIni();
                        SaveLauncherConfig();
                    }));

                card.Children.Add(MakeTitledToggleRow(
                    "Invert Vertical Look",
                    "Flip up and down mouse camera movement.",
                    "Synced two-way with controls.ini and LARP_MOUSE_INVERT_Y.",
                    mouseInvertY,
                    delegate(bool b)
                    {
                        mouseInvertY = b;
                        SaveControlsIni();
                        SaveLauncherConfig();
                    }));

                DockPanel kbmHintRow = new DockPanel { Margin = new Thickness(0, 10, 0, 0) };
                Button btnEditBinds = MakeButton("Edit Keybindings (KBM)", "BgInput", "FgPrimary", 174, 30, 11.5, true);
                btnEditBinds.Click += delegate
                {
                    inputMode = "kbm";
                    SyncLegacyInputFields();
                    SaveLauncherConfig();
                    RefreshInputModePanel();
                    RefreshAll();
                };
                DockPanel.SetDock(btnEditBinds, Dock.Right);
                kbmHintRow.Children.Add(btnEditBinds);

                TextBlock kbmHintText = new TextBlock
                {
                    Text = "Need full keyboard remapping or custom controls.ini? Switch to KBM mode.",
                    FontSize = 11.5,
                    VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 0, 12, 0)
                };
                kbmHintText.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
                kbmHintRow.Children.Add(kbmHintText);
                card.Children.Add(kbmHintRow);
            }
            else if (inputMode == "kbm")
            {
                card.Children.Add(MakeSectionLabel("KEYBOARD & MOUSE"));

                card.Children.Add(MakeTitledComboRow(
                    "Mouse Sensitivity",
                    "Adjust how fast the camera turns.",
                    "Adjust how fast the camera turns.",
                    new object[] { "0.25", "0.5", "0.75", "1.0", "1.25", "1.5", "2.0", "2.5", "3.0" },
                    mouseSensitivity,
                    delegate(string v)
                    {
                        mouseSensitivity = v;
                        SaveControlsIni();
                        SaveLauncherConfig();
                    }));

                card.Children.Add(MakeTitledToggleRow(
                    "Invert Vertical Look",
                    "Flip up and down camera movement.",
                    "Flip up and down camera movement.",
                    mouseInvertY,
                    delegate(bool b)
                    {
                        mouseInvertY = b;
                        SaveControlsIni();
                        SaveLauncherConfig();
                    }));

                card.Children.Add(MakeTitledToggleRow(
                    "Invert Scroll Wheel",
                    "Reverse scroll direction in menus and weapon wheels.",
                    "Reverse scroll direction in menus and weapon wheels.",
                    wheelInvert,
                    delegate(bool b) { wheelInvert = b; SaveControlsIni(); }));

                card.Children.Add(MakeTitledToggleRow(
                    "Auto-Center Vehicle Camera",
                    "Gently centers the camera behind you while driving.",
                    "Gently centers the camera behind you while driving.",
                    vehicleAutoCenter,
                    delegate(bool b) { vehicleAutoCenter = b; SaveControlsIni(); }));

                card.Children.Add(BuildKeybindingsTable());

                // Collapsed-by-default subtle Advanced expander at the bottom of KBM section
                Border advDiv = MakeDivider();
                advDiv.Margin = new Thickness(0, 14, 0, 8);
                card.Children.Add(advDiv);

                Expander advExp = new Expander
                {
                    IsExpanded = false,
                    Margin = new Thickness(0, 0, 0, 0),
                    BorderThickness = new Thickness(0),
                    Background = Brushes.Transparent
                };
                TextBlock advHeader = new TextBlock
                {
                    Text = "Advanced",
                    FontSize = 12,
                    FontWeight = FontWeights.SemiBold
                };
                advHeader.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
                advExp.Header = advHeader;

                StackPanel advBody = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
                TextBlock iniLab = new TextBlock { Text = "Custom Keybindings File", FontSize = 12.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
                iniLab.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
                advBody.Children.Add(iniLab);

                TextBlock iniSub = new TextBlock
                {
                    Text = "Use the default location or pick a custom bindings file on disk.",
                    FontSize = 11.5,
                    Margin = new Thickness(0, 0, 0, 8),
                    TextWrapping = TextWrapping.Wrap
                };
                iniSub.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
                advBody.Children.Add(iniSub);

                Grid iniRow = new Grid { Margin = new Thickness(0, 0, 0, 10) };
                iniRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                iniRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                iniRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                TextBox txtIniPath = new TextBox
                {
                    Text = string.IsNullOrEmpty(controlsIniCustomPath) ? GetControlsIniPath(true) : controlsIniCustomPath,
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(10, 6, 10, 6),
                    FontSize = 12,
                    VerticalContentAlignment = VerticalAlignment.Center
                };
                txtIniPath.SetResourceReference(TextBox.BackgroundProperty, "BgInput");
                txtIniPath.SetResourceReference(TextBox.ForegroundProperty, "FgPrimary");
                txtIniPath.SetResourceReference(TextBox.CaretBrushProperty, "FgPrimary");
                txtIniPath.SetResourceReference(TextBox.BorderBrushProperty, "BorderSub");
                txtIniPath.LostFocus += delegate
                {
                    string entered = txtIniPath.Text != null ? txtIniPath.Text.Trim() : "";
                    string defPath = System.IO.Path.Combine(baseDir, "data", "7952987A", "controls.ini");
                    controlsIniCustomPath = string.Equals(entered, defPath, StringComparison.OrdinalIgnoreCase) ? "" : entered;
                    SaveLauncherConfig();
                };
                iniRow.Children.Add(txtIniPath);

                Button btnBrowseIni = MakeButton("Browse...", "BgInput", "FgPrimary", 88, 32, 12, false);
                btnBrowseIni.Margin = new Thickness(8, 0, 0, 0);
                btnBrowseIni.Click += delegate { BrowseControlsIni(); };
                Grid.SetColumn(btnBrowseIni, 1);
                iniRow.Children.Add(btnBrowseIni);

                Button btnResetIni = MakeButton("Reset", "BgInput", "FgPrimary", 68, 32, 12, false);
                btnResetIni.Margin = new Thickness(6, 0, 0, 0);
                btnResetIni.ToolTip = "Restore the default bindings file location.";
                btnResetIni.Click += delegate
                {
                    controlsIniCustomPath = "";
                    LoadControlsIni();
                    SaveLauncherConfig();
                    RefreshInputModePanel();
                };
                Grid.SetColumn(btnResetIni, 2);
                iniRow.Children.Add(btnResetIni);

                advBody.Children.Add(iniRow);

                StackPanel ctrlBtns = new StackPanel { Orientation = Orientation.Horizontal };
                Button btnEditCtrl = MakeButton("Open raw file", "BgInput", "FgPrimary", 128, 30, 12, false);
                btnEditCtrl.Click += delegate { OpenControlsIni(); };
                ctrlBtns.Children.Add(btnEditCtrl);
                advBody.Children.Add(ctrlBtns);

                advExp.Content = advBody;
                card.Children.Add(advExp);
            }
            else if (inputMode == "xbox")
            {
                card.Children.Add(MakeSectionLabel("XBOX CONTROLLER"));
                TextBlock desc = new TextBlock
                {
                    Text = "Locks controller input with native Xbox Series X|S / Xbox One button prompts throughout menus and gameplay.",
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 10)
                };
                desc.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
                card.Children.Add(desc);

                Border infoBox = new Border
                {
                    CornerRadius = new CornerRadius(8),
                    BorderThickness = new Thickness(1),
                    Padding = new Thickness(12, 9, 12, 9),
                    Margin = new Thickness(0, 0, 0, 4)
                };
                infoBox.SetResourceReference(Border.BackgroundProperty, "BgInput");
                infoBox.SetResourceReference(Border.BorderBrushProperty, "BorderSub");
                TextBlock xbInfo = new TextBlock
                {
                    Text = "Active Flags: LARP_CONTROLS=pad  \u2022  LARP_PROMPTS=xbox  \u2022  Native XInput / SDL3 controller rumble supported automatically.",
                    FontSize = 11.5,
                    TextWrapping = TextWrapping.Wrap
                };
                xbInfo.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
                infoBox.Child = xbInfo;
                card.Children.Add(infoBox);
            }
            else if (inputMode == "playstation")
            {
                card.Children.Add(MakeSectionLabel("PLAYSTATION CONTROLLER"));

                TextBlock psDesc = new TextBlock
                {
                    Text = "Plays with a PlayStation controller and displays PlayStation button prompts, with optional DualSense trigger resistance and light bar color.",
                    FontSize = 12.5,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 10)
                };
                psDesc.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
                card.Children.Add(psDesc);

                AppendDualSenseQuickSettings(card);
            }

            pnlInputDynamic.Children.Add(MakeCard(card));
        }
        finally
        {
            suppressSync = false;
        }
    }

    // ==================== TAB 1: PLAY ====================
    private UIElement BuildPlayPage()
    {
        ScrollViewer sv = new ScrollViewer
        {
            Margin = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Border pageWrap = new Border { Padding = new Thickness(28, 18, 28, 20) };
        StackPanel sp = new StackPanel();

        // Compact Header: Title + Version Badge
        StackPanel titleLine = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 10)
        };
        TextBlock hdrTitle = new TextBlock { Text = "San AMD-Enhanced", FontSize = 22, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        hdrTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        titleLine.Children.Add(hdrTitle);

        Border verBadge = new Border
        {
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(10, 1, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        verBadge.SetResourceReference(Border.BackgroundProperty, "BgPill");
        verBadge.SetResourceReference(Border.BorderBrushProperty, "BorderSub");
        TextBlock verTxt = new TextBlock { Text = "v" + GetCurrentAppVersion(), FontSize = 11, FontWeight = FontWeights.SemiBold };
        verTxt.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
        verBadge.Child = verTxt;
        titleLine.Children.Add(verBadge);
        sp.Children.Add(titleLine);

        // Non-intrusive Update Available Banner (visible only when an update is found)
        cardPlayUpdateBanner = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 7, 10, 7),
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed
        };
        cardPlayUpdateBanner.SetResourceReference(Border.BackgroundProperty, "OkSoft");
        cardPlayUpdateBanner.SetResourceReference(Border.BorderBrushProperty, "OkGreen");
        Grid updBannerGrid = new Grid();
        updBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        updBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lblPlayUpdateBannerText = new TextBlock { Text = "A new launcher update is available.", FontSize = 12, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        lblPlayUpdateBannerText.SetResourceReference(TextBlock.ForegroundProperty, "OkGreen");
        updBannerGrid.Children.Add(lblPlayUpdateBannerText);
        Button btnBannerUpdate = MakeButton("View Update", "BgCard", "FgPrimary", 98, 26, 11.5, true);
        btnBannerUpdate.Margin = new Thickness(10, 0, 0, 0);
        btnBannerUpdate.Click += delegate { SwitchTab("Setup"); };
        Grid.SetColumn(btnBannerUpdate, 1);
        updBannerGrid.Children.Add(btnBannerUpdate);
        cardPlayUpdateBanner.Child = updBannerGrid;
        sp.Children.Add(cardPlayUpdateBanner);

        // Slim Single-Line Low Pagefile / System Commit Warning Banner
        cardPlayPagefileBanner = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 6, 8, 6),
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed
        };
        cardPlayPagefileBanner.SetResourceReference(Border.BackgroundProperty, "WarnSoft");
        cardPlayPagefileBanner.SetResourceReference(Border.BorderBrushProperty, "WarnAmber");
        Grid pfBannerGrid = new Grid();
        pfBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pfBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        pfBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lblPlayPagefileBannerText = new TextBlock
        {
            Text = "Low Windows pagefile / commit space detected.",
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        lblPlayPagefileBannerText.SetResourceReference(TextBlock.ForegroundProperty, "WarnAmber");
        pfBannerGrid.Children.Add(lblPlayPagefileBannerText);

        Button btnOpenVm = MakeButton("Virtual Memory...", "BgCard", "FgPrimary", 114, 24, 11, true);
        btnOpenVm.Margin = new Thickness(10, 0, 6, 0);
        btnOpenVm.ToolTip = "Open Windows Performance Options > Advanced > Virtual Memory";
        btnOpenVm.Click += delegate { OpenWindowsVirtualMemorySettings(); };
        Grid.SetColumn(btnOpenVm, 1);
        pfBannerGrid.Children.Add(btnOpenVm);

        Button btnDismissPf = MakeButton("\u00D7", "BgCard", "FgMuted", 24, 24, 13, true);
        btnDismissPf.Padding = new Thickness(0);
        btnDismissPf.ToolTip = "Dismiss warning for this session";
        btnDismissPf.Click += delegate
        {
            pagefileBannerDismissed = true;
            if (cardPlayPagefileBanner != null)
                cardPlayPagefileBanner.Visibility = Visibility.Collapsed;
        };
        Grid.SetColumn(btnDismissPf, 2);
        pfBannerGrid.Children.Add(btnDismissPf);

        cardPlayPagefileBanner.Child = pfBannerGrid;
        sp.Children.Add(cardPlayPagefileBanner);

        // Hero Launch Card
        StackPanel heroStack = new StackPanel();

        // Unified Hardware Status Pill Row ([GPU • Arch] [FSR] [SAM/ReBAR] + guardrails)
        pnlPlayStatusPills = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        heroStack.Children.Add(pnlPlayStatusPills);

        // Primary Hero Actions Row (full-width aligned Grid: 1.35* | 1* | 1* | 1*, 12px gaps, 42px height)
        Grid heroActions = new Grid { Margin = new Thickness(0) };
        heroActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.35, GridUnitType.Star) });
        heroActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        heroActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        heroActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        heroActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        heroActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        heroActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        btnPlayPrimary = MakeButton("Play GTA VI", "Accent", "AccentFg", 0, 42, 14.5, true);
        btnPlayPrimary.Padding = new Thickness(10, 0, 10, 0);
        btnPlayPrimary.Click += delegate
        {
            if (startupDiscoveryPending || isLaunchingGame) return;
            if (string.IsNullOrEmpty(gameExe) || !File.Exists(gameExe))
            {
                SwitchTab("Setup");
                return;
            }
            LaunchGame();
        };
        Grid.SetColumn(btnPlayPrimary, 0);
        heroActions.Children.Add(btnPlayPrimary);

        btnPlayPreset = MakeButton("Apply Recommended", "BgInput", "FgPrimary", 0, 42, 12.5, true);
        btnPlayPreset.Padding = new Thickness(10, 0, 10, 0);
        btnPlayPreset.ToolTip = "Automatically tune settings for your detected GPU, VRAM, and CPU core count.";
        btnPlayPreset.IsEnabled = !startupDiscoveryPending;
        btnPlayPreset.Click += delegate { ApplyRecommendedPreset(); };
        Grid.SetColumn(btnPlayPreset, 2);
        heroActions.Children.Add(btnPlayPreset);

        btnPlayWarmup = MakeButton("Shader Warmup", "BgInput", "FgPrimary", 0, 42, 12.5, true);
        btnPlayWarmup.Padding = new Thickness(10, 0, 10, 0);
        btnPlayWarmup.ToolTip = "Precompile shaders and pipelines into cache\\ to reduce in-game hitching.";
        btnPlayWarmup.IsEnabled = !startupDiscoveryPending;
        btnPlayWarmup.Click += delegate { ToggleShaderWarmup(); };
        Grid.SetColumn(btnPlayWarmup, 4);
        heroActions.Children.Add(btnPlayWarmup);

        Button btnLog = MakeButton("Crash Log", "BgInput", "FgPrimary", 0, 42, 12.5, false);
        btnLog.Padding = new Thickness(10, 0, 10, 0);
        btnLog.Click += delegate { OpenCrashLog(); };
        Grid.SetColumn(btnLog, 6);
        heroActions.Children.Add(btnLog);

        heroStack.Children.Add(heroActions);

        // Subtle divider + Aligned 3-Toggle Row + Dedicated Full-Width Active-Config Summary Strip
        Border heroDiv = MakeDivider();
        heroDiv.Margin = new Thickness(0, 10, 0, 9);
        heroStack.Children.Add(heroDiv);

        Grid toggleRowGrid = new Grid { Margin = new Thickness(0) };
        toggleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toggleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        toggleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        toggleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        toggleRowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        UIElement viseCell = MakeHeroToggleCell(
            "VISE Mod Menu",
            "In-game: F7",
            "Enable VISE Mod Menu overlay (In-game: F7; F10 remains larp settings).",
            viseModMenu,
            delegate(bool b)
            {
                viseModMenu = b;
                SaveLauncherConfig();
                ApplyViseRuntimeState(System.IO.Path.Combine(baseDir, "bin"), false);
                RefreshAll();
            },
            out chkPlayViseMenu);
        Grid.SetColumn(viseCell, 0);
        toggleRowGrid.Children.Add(viseCell);

        UIElement spotifyCell = MakeHeroToggleCell(
            "Spotify",
            "Background music",
            "Enable Spotify integration in the in-game radio wheel (requires Spotify Desktop app). D-pad Left + X/B (or Square/Circle) skips tracks.",
            spotifyRadio,
            delegate(bool b)
            {
                spotifyRadio = b;
                SaveLauncherConfig();
                ApplySpotifyRadioRuntimeState(baseDir, false);
                RefreshAll();
            },
            out chkPlaySpotifyRadio);
        Grid.SetColumn(spotifyCell, 2);
        toggleRowGrid.Children.Add(spotifyCell);

        UIElement skipIntroCell = MakeHeroToggleCell(
            "Skip Intro Video",
            "Boot straight to menu",
            "Passes -skipToIIS to skip startup intro videos.",
            skipIntro,
            delegate(bool b)
            {
                skipIntro = b;
                SaveLauncherConfig();
                RefreshAll();
            },
            out chkPlaySkipIntro);
        Grid.SetColumn(skipIntroCell, 4);
        toggleRowGrid.Children.Add(skipIntroCell);

        heroStack.Children.Add(toggleRowGrid);

        Border summaryStrip = new Border
        {
            BorderThickness = new Thickness(0, 1, 0, 0),
            Margin = new Thickness(0, 10, 0, 0),
            Padding = new Thickness(0, 8, 0, 0)
        };
        summaryStrip.SetResourceReference(Border.BorderBrushProperty, "Divider");
        lblPlaySummary = new TextBlock
        {
            FontSize = 12,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            TextWrapping = TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        lblPlaySummary.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        summaryStrip.Child = lblPlaySummary;
        heroStack.Children.Add(summaryStrip);

        Border heroCard = MakeCard(heroStack);
        heroCard.Padding = new Thickness(18, 13, 18, 12);
        heroCard.Margin = new Thickness(0, 0, 0, 10);
        sp.Children.Add(heroCard);

        // Live Warmup Progress Panel on Play Tab (shown when warmup is active or finished)
        StackPanel playWarmInner = new StackPanel();
        Grid pwHeader = new Grid();
        pwHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pwHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lblPlayWarmupStatus = new TextBlock { Text = "Idle", FontSize = 12.5, FontWeight = FontWeights.SemiBold };
        lblPlayWarmupStatus.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        pwHeader.Children.Add(lblPlayWarmupStatus);
        lblPlayWarmupEta = new TextBlock { Text = "", FontSize = 12, FontWeight = FontWeights.SemiBold };
        lblPlayWarmupEta.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        Grid.SetColumn(lblPlayWarmupEta, 1);
        pwHeader.Children.Add(lblPlayWarmupEta);
        playWarmInner.Children.Add(pwHeader);

        pbPlayWarmup = MakeProgressBar(8);
        pbPlayWarmup.Margin = new Thickness(0, 8, 0, 0);
        playWarmInner.Children.Add(pbPlayWarmup);
        playWarmInner.Children.Add(MakeWarmupHelperNote());
        cardPlayWarmup = MakeCard(playWarmInner);
        cardPlayWarmup.Padding = new Thickness(18, 13, 18, 13);
        cardPlayWarmup.Margin = new Thickness(0, 0, 0, 10);
        cardPlayWarmup.Visibility = Visibility.Collapsed;
        sp.Children.Add(cardPlayWarmup);

        // Quick Tuning Card (Full-width 3-way Graphics Profile bar + 4 Symmetrical 2-column Rows, 38px controls, 16px gutters)
        StackPanel qStack = new StackPanel();
        qStack.Children.Add(MakeSectionLabel("QUICK TUNING"));

        // Row 0 (Full-width 3-way segmented bar: Series X | PS5 Pro | Series S)
        StackPanel colConsole = new StackPanel { Margin = new Thickness(0, 10, 0, 12) };
        colConsole.Children.Add(MakeFieldLabel("Graphics Profile"));
        Grid cRow = new Grid { Margin = new Thickness(0) };
        cRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        cRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        cRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        string[] cVals = new string[] { "series-x", "ps5-pro", "series-s" };
        string[] cLabs = new string[] { "Series X", "PS5 Pro", "Series S" };
        string[] cTips = new string[]
        {
            "Xbox Series X profile: full console fidelity with standard settings.",
            "PS5 Pro profile: launches Series X + Hardware RT with enhanced GI, Ultra BVH, and RT shadow overrides in settings.ini.",
            "Xbox Series S profile: lighter GPU & VRAM footprint for 8\u201312 GB GPUs."
        };
        playConsoleBtns.Clear();
        for (int i = 0; i < cVals.Length; i++)
        {
            string cv = cVals[i];
            Button cb = MakeButton(cLabs[i], "BgInput", "FgPrimary", 0, 38, 12.5, true);
            cb.Padding = new Thickness(12, 0, 12, 0);
            cb.Tag = cv;
            cb.ToolTip = cTips[i];
            cb.Click += delegate { SetGraphicsProfile(cv, true); };
            playConsoleBtns.Add(cb);
            Grid.SetColumn(cb, i * 2);
            cRow.Children.Add(cb);
        }
        colConsole.Children.Add(cRow);
        qStack.Children.Add(colConsole);

        // Row 1 (2 columns: 1* | 1*): Ray Tracing | Frame Rate Cap
        Grid row1 = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        // Ray Tracing
        StackPanel colRt = new StackPanel();
        colRt.Children.Add(MakeFieldLabel("Ray Tracing"));
        Grid rtRow = new Grid { Margin = new Thickness(0) };
        rtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        rtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bool[] rtVals = new bool[] { true, false };
        string[] rtLabs = new string[] { "RT On", "RT Off" };
        playRtBtns.Clear();
        for (int i = 0; i < rtVals.Length; i++)
        {
            bool rv = rtVals[i];
            Button rb = MakeButton(rtLabs[i], "BgInput", "FgPrimary", 0, 38, 12, true);
            rb.Padding = new Thickness(10, 0, 10, 0);
            rb.Tag = rv ? "1" : "0";
            rb.Click += delegate { hwRt = rv; SaveLauncherConfig(); RefreshAll(); };
            playRtBtns.Add(rb);
            Grid.SetColumn(rb, i == 0 ? 0 : 2);
            rtRow.Children.Add(rb);
        }
        colRt.Children.Add(rtRow);
        Grid.SetColumn(colRt, 0);
        row1.Children.Add(colRt);

        // Frame Rate Cap
        StackPanel colFps = new StackPanel();
        colFps.Children.Add(MakeFieldLabel("Frame Rate Cap"));
        cmbQuickFps = MakeCombo(FpsChoices);
        cmbQuickFps.Height = 38;
        cmbQuickFps.Margin = new Thickness(0);
        cmbQuickFps.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickFps.SelectedItem == null) return;
            fpsCap = GetComboRawValue(cmbQuickFps);
            SaveLauncherConfig();
            RefreshAll();
        };
        colFps.Children.Add(cmbQuickFps);
        Grid.SetColumn(colFps, 2);
        row1.Children.Add(colFps);

        qStack.Children.Add(row1);

        // Row 2 (2 columns: 1* | 1*): Output Resolution | Upscaler Quality
        Grid row2 = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        StackPanel colRes = new StackPanel();
        colRes.Children.Add(MakeFieldLabel("Output Resolution"));
        cmbQuickRes = MakeCombo(BuildResolutionChoices(GetF10Value("resolution")));
        cmbQuickRes.Height = 38;
        cmbQuickRes.Margin = new Thickness(0);
        cmbQuickRes.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickRes.SelectedItem == null) return;
            SetF10Value("resolution", GetComboRawValue(cmbQuickRes));
        };
        colRes.Children.Add(cmbQuickRes);
        row2.Children.Add(colRes);

        StackPanel colFsr = new StackPanel();
        lblQuickFsrQuality = MakeFieldLabel("Upscaler Quality");
        lblQuickFsrQuality.ToolTip = "Internal render resolution scale for the active upscaler (AMD FSR or Intel XeSS).";
        colFsr.Children.Add(lblQuickFsrQuality);
        cmbQuickFsr = MakeCombo(BuildFsrQualityChoices());
        cmbQuickFsr.Height = 38;
        cmbQuickFsr.Margin = new Thickness(0);
        cmbQuickFsr.ToolTip = "Internal render resolution scale for the active upscaler (AMD FSR or Intel XeSS).";
        ToolTipService.SetShowOnDisabled(cmbQuickFsr, true);
        cmbQuickFsr.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickFsr.SelectedItem == null) return;
            string picked = GetComboRawValue(cmbQuickFsr);
            SetF10Value("upscaler_mode", picked);
        };
        colFsr.Children.Add(cmbQuickFsr);
        Grid.SetColumn(colFsr, 2);
        row2.Children.Add(colFsr);

        qStack.Children.Add(row2);

        // Row 3 (2 columns: 1* | 1*): FSR Version | Frame Generation
        Grid row3 = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        StackPanel colFsrVer = new StackPanel();
        lblQuickFsrVersion = MakeFieldLabel("FSR Version");
        lblQuickFsrVersion.ToolTip = "Select AMD FSR 3.1 or FSR 4 (4.1.2) upscaling (enabled on RDNA 3 & RDNA 4).";
        colFsrVer.Children.Add(lblQuickFsrVersion);
        cmbQuickFsrVersion = MakeCombo(new object[]
        {
            new ComboChoice("auto", "Auto"),
            new ComboChoice("3.1", "FSR 3.1"),
            new ComboChoice("4", "FSR 4")
        });
        cmbQuickFsrVersion.Height = 38;
        cmbQuickFsrVersion.Margin = new Thickness(0);
        cmbQuickFsrVersion.ToolTip = "Select AMD FSR 3.1 or FSR 4 (4.1.2) upscaling (enabled on RDNA 3 & RDNA 4).";
        ToolTipService.SetShowOnDisabled(cmbQuickFsrVersion, true);
        cmbQuickFsrVersion.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickFsrVersion.SelectedItem == null) return;
            fsrVersion = GetComboRawValue(cmbQuickFsrVersion);
            SaveLauncherConfig();
            RefreshAll();
        };
        colFsrVer.Children.Add(cmbQuickFsrVersion);
        row3.Children.Add(colFsrVer);

        StackPanel colFrameGen = new StackPanel();
        colFrameGen.Children.Add(MakeFieldLabel("Frame Generation"));
        bool rdna4Win11Init = IsRdna4FeatureSupported();
        cbiQuickFsr4Fg = new ComboBoxItem
        {
            Content = new ComboChoice("fsr_40", "FSR 4.0 FG (RDNA 4)"),
            Tag = "fsr_40",
            IsEnabled = rdna4Win11Init,
            ToolTip = "Requires AMD RDNA 4 (RX 9000) + Windows 11"
        };
        cmbQuickFrameGen = MakeCombo(new object[]
        {
            new ComboBoxItem { Content = new ComboChoice("off", "Off"), Tag = "off" },
            new ComboBoxItem { Content = new ComboChoice("fsr_31", "FSR 3.1.6 FG"), Tag = "fsr_31" },
            cbiQuickFsr4Fg,
            new ComboBoxItem { Content = new ComboChoice("xess", "XeSS FG"), Tag = "xess" }
        });
        cmbQuickFrameGen.Height = 38;
        cmbQuickFrameGen.Margin = new Thickness(0);
        cmbQuickFrameGen.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickFrameGen.SelectedItem == null) return;
            ApplyQuickFrameGenChoice(GetComboRawValue(cmbQuickFrameGen));
        };
        colFrameGen.Children.Add(cmbQuickFrameGen);
        lblQuickFgWarn = new TextBlock
        {
            Text = "Requires AMD RDNA 4 (RX 9000) + Windows 11",
            FontSize = 10.5,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Visibility = rdna4Win11Init ? Visibility.Collapsed : Visibility.Visible
        };
        lblQuickFgWarn.SetResourceReference(TextBlock.ForegroundProperty, "WarnAmber");
        colFrameGen.Children.Add(lblQuickFgWarn);
        Grid.SetColumn(colFrameGen, 2);
        row3.Children.Add(colFrameGen);

        qStack.Children.Add(row3);

        // Row 4 (2 columns: 1* | 1*): Sharpening (CAS) | CAS Sharpness
        Grid row4 = new Grid { Margin = new Thickness(0) };
        row4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        row4.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        StackPanel colSharpen = new StackPanel();
        TextBlock lblQuickSharpen = MakeFieldLabel("Sharpening (CAS)");
        lblQuickSharpen.ToolTip = "Post-upscale sharpening (FidelityFX CAS is built-in, requires no external DLL). Synced two-way with settings.ini (sharpen_mode).";
        colSharpen.Children.Add(lblQuickSharpen);

        cmbQuickSharpen = MakeCombo(new object[]
        {
            new ComboChoice("cas", "CAS"),
            new ComboChoice("auto", "FSR (Auto)"),
            new ComboChoice("off", "Off"),
            new ComboChoice("nis", "NIS")
        });
        cmbQuickSharpen.Height = 38;
        cmbQuickSharpen.Margin = new Thickness(0);
        cmbQuickSharpen.ToolTip = "FidelityFX CAS is built into the engine (no external DLL required). Synced live with settings.ini (sharpen_mode).";
        cmbQuickSharpen.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickSharpen.SelectedItem == null) return;
            sharpenMode = GetComboRawValue(cmbQuickSharpen);
            SaveLauncherConfig();
            SetWave6F10Value("sharpen_mode", SharpenModeToIni(sharpenMode));
            RefreshAll();
        };
        colSharpen.Children.Add(cmbQuickSharpen);
        row4.Children.Add(colSharpen);

        StackPanel colCasStrength = new StackPanel();
        lblQuickCasStrength = MakeFieldLabel("CAS Sharpness");
        lblQuickCasStrength.ToolTip = "FidelityFX CAS sharpening strength (0.0 to 1.0, default 0.5). Synced two-way with settings.ini (cas_sharpness).";
        colCasStrength.Children.Add(lblQuickCasStrength);

        cmbQuickCasStrength = MakeCombo(new object[]
        {
            new ComboChoice("0.0", "0.0"),
            new ComboChoice("0.1", "0.1"),
            new ComboChoice("0.2", "0.2"),
            new ComboChoice("0.3", "0.3"),
            new ComboChoice("0.4", "0.4"),
            new ComboChoice("0.5", "0.5 (Default)"),
            new ComboChoice("0.6", "0.6"),
            new ComboChoice("0.7", "0.7"),
            new ComboChoice("0.8", "0.8"),
            new ComboChoice("0.9", "0.9"),
            new ComboChoice("1.0", "1.0")
        });
        cmbQuickCasStrength.Height = 38;
        cmbQuickCasStrength.Margin = new Thickness(0);
        cmbQuickCasStrength.ToolTip = "CAS sharpening strength (0.0 to 1.0, default 0.5). Synced live with settings.ini (cas_sharpness).";
        ToolTipService.SetShowOnDisabled(cmbQuickCasStrength, true);
        cmbQuickCasStrength.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickCasStrength.SelectedItem == null) return;
            casSharpness = IniToCasSharpness(GetComboRawValue(cmbQuickCasStrength));
            SaveLauncherConfig();
            SetWave6F10Value("cas_sharpness", CasSharpnessToIni(casSharpness));
            RefreshAll();
        };
        colCasStrength.Children.Add(cmbQuickCasStrength);
        Grid.SetColumn(colCasStrength, 2);
        row4.Children.Add(colCasStrength);

        qStack.Children.Add(row4);

        cardPlayXessNotice = new Border
        {
            CornerRadius = new CornerRadius(6),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 7),
            Margin = new Thickness(0, 8, 0, 0),
            Visibility = Visibility.Collapsed
        };
        cardPlayXessNotice.SetResourceReference(Border.BackgroundProperty, "WarnSoft");
        cardPlayXessNotice.SetResourceReference(Border.BorderBrushProperty, "WarnAmber");
        Grid xessNoticeGrid = new Grid();
        xessNoticeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        xessNoticeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lblPlayXessNoticeText = new TextBlock
        {
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
            Text = "XeSS FG DLLs not found \u2014 place libxess_fg.dll and libxell.dll in bin\\xess\\ to enable XeSS Frame Generation."
        };
        lblPlayXessNoticeText.SetResourceReference(TextBlock.ForegroundProperty, "WarnAmber");
        Grid.SetColumn(lblPlayXessNoticeText, 0);
        xessNoticeGrid.Children.Add(lblPlayXessNoticeText);

        btnPlayDownloadXess = MakeButton("Download XeSS", "Accent", "AccentFg", 116, 26, 11.5, true);
        btnPlayDownloadXess.Margin = new Thickness(10, 0, 0, 0);
        btnPlayDownloadXess.VerticalAlignment = VerticalAlignment.Center;
        btnPlayDownloadXess.Click += async delegate { await RunXessDownloadFromUiAsync(false); };
        Grid.SetColumn(btnPlayDownloadXess, 1);
        xessNoticeGrid.Children.Add(btnPlayDownloadXess);

        cardPlayXessNotice.Child = xessNoticeGrid;
        qStack.Children.Add(cardPlayXessNotice);

        Border quickCard = MakeCard(qStack);
        quickCard.Padding = new Thickness(18, 13, 18, 14);
        quickCard.Margin = new Thickness(0, 0, 0, 8);
        sp.Children.Add(quickCard);

        lblPlayFeedback = new TextBlock { Text = "All in-game F10 graphics settings sync two-way with data\\7952987A\\settings.ini.", FontSize = 11.5, Margin = new Thickness(2, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
        lblPlayFeedback.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        sp.Children.Add(lblPlayFeedback);

        pageWrap.Child = sp;
        sv.Content = pageWrap;
        return sv;
    }

    // ==================== TAB 2: SETUP ====================
    private UIElement BuildSetupPage()
    {
        ScrollViewer sv = new ScrollViewer
        {
            Margin = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Border pageWrap = new Border { Padding = new Thickness(28, 22, 28, 22) };
        StackPanel sp = new StackPanel();
        sp.Children.Add(MakeTitle("Setup", "Select your unpacked game directory, verify/download runtime DLLs, and warm up caches."));

        StackPanel dirStack = new StackPanel();
        dirStack.Children.Add(MakeSectionLabel("GAME DIRECTORY (FOLDER CONTAINING game_scarlett_master.exe)"));

        Grid row = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });

        txtGameDir = new TextBox
        {
            Text = gameDir,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 7, 10, 7),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        txtGameDir.SetResourceReference(TextBox.BackgroundProperty, "BgInput");
        txtGameDir.SetResourceReference(TextBox.ForegroundProperty, "FgPrimary");
        txtGameDir.SetResourceReference(TextBox.CaretBrushProperty, "FgPrimary");
        txtGameDir.SetResourceReference(TextBox.BorderBrushProperty, "BorderSub");
        txtGameDir.LostFocus += delegate { if (!suppressSync) SetGameDirectory(txtGameDir.Text.Trim(), false); };
        txtGameDir.KeyDown += delegate(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                SetGameDirectory(txtGameDir.Text.Trim(), true);
                e.Handled = true;
            }
        };
        row.Children.Add(txtGameDir);

        Button btnPickDir = MakeButton("Select Folder...", "Accent", "AccentFg", 120, 34, 12.5, true);
        btnPickDir.Margin = new Thickness(10, 0, 0, 0);
        btnPickDir.Click += delegate { BrowseGameDirectory(); };
        Grid.SetColumn(btnPickDir, 1);
        row.Children.Add(btnPickDir);
        dirStack.Children.Add(row);

        lblResolvedExe = new TextBlock { FontSize = 12, Margin = new Thickness(0, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        dirStack.Children.Add(lblResolvedExe);
        sp.Children.Add(MakeCard(dirStack));

        // Dependency health + Managed Runtime DLLs card
        StackPanel depStack = new StackPanel();
        depStack.Children.Add(MakeSectionLabel("RUNTIME & SHADER HEALTH CHECK"));
        pnlChecks = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        depStack.Children.Add(pnlChecks);

        Border dllDiv = MakeDivider();
        dllDiv.Margin = new Thickness(0, 12, 0, 10);
        depStack.Children.Add(dllDiv);

        // Compact green summary bar shown when all managed DLLs are installed (toggles expanded list cleanly)
        barManagedDllSummary = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 8, 12, 8),
            Margin = new Thickness(0, 0, 0, 0),
            Cursor = Cursors.Hand,
            Visibility = Visibility.Collapsed
        };
        barManagedDllSummary.SetResourceReference(Border.BackgroundProperty, "OkSoft");
        barManagedDllSummary.SetResourceReference(Border.BorderBrushProperty, "OkGreen");
        lblManagedDllSummary = new TextBlock
        {
            Text = "All Runtime DLLs Installed  \u2022  Manage DLLs \u25BE",
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        lblManagedDllSummary.SetResourceReference(TextBlock.ForegroundProperty, "OkGreen");
        barManagedDllSummary.Child = lblManagedDllSummary;
        barManagedDllSummary.MouseLeftButtonUp += delegate
        {
            managedDllsUserExpanded = !managedDllsUserExpanded;
            UpdateManagedDllCollapseState(true);
        };
        depStack.Children.Add(barManagedDllSummary);

        pnlManagedDllExpandBody = new StackPanel { Margin = new Thickness(0) };

        lblManagedDllsHeader = MakeSectionLabel("MANAGED RUNTIME DLLS");
        lblManagedDllsHeader.Margin = new Thickness(0, 2, 0, 0);
        pnlManagedDllExpandBody.Children.Add(lblManagedDllsHeader);

        Grid dlRow = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        dlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        dlRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        btnDownloadDlls = MakeButton("Auto-Download All DLLs", "Accent", "AccentFg", 188, 34, 12.5, true);
        btnDownloadDlls.Click += delegate { StartMissingDllDownload(); };
        Grid.SetColumn(btnDownloadDlls, 0);
        dlRow.Children.Add(btnDownloadDlls);

        lblDllDownloadStatus = new TextBlock
        {
            Text = "Manages DirectX 12 Agility SDK 1.620.2, SDL3, AMD FidelityFX FSR (CAS is built-in), and Intel XeSS 3.0.2.",
            FontSize = 12,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(12, 0, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        lblDllDownloadStatus.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        Grid.SetColumn(lblDllDownloadStatus, 1);
        dlRow.Children.Add(lblDllDownloadStatus);
        pnlManagedDllExpandBody.Children.Add(dlRow);

        pbDllDownload = MakeProgressBar(7);
        pbDllDownload.Margin = new Thickness(0, 8, 0, 0);
        pbDllDownload.Visibility = Visibility.Collapsed;
        pnlManagedDllExpandBody.Children.Add(pbDllDownload);

        pnlManagedDlls = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
        BuildManagedDllRows();
        pnlManagedDllExpandBody.Children.Add(pnlManagedDlls);

        TextBlock lblCasBuiltInNote = new TextBlock
        {
            Text = "Note: FidelityFX CAS sharpening is built into the engine and requires no external DLL.",
            FontSize = 11.5,
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        lblCasBuiltInNote.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        pnlManagedDllExpandBody.Children.Add(lblCasBuiltInNote);

        depStack.Children.Add(pnlManagedDllExpandBody);

        sp.Children.Add(MakeCard(depStack));

        // Warmup & Cache Maintenance Card
        StackPanel warmStack = new StackPanel();
        warmStack.Children.Add(MakeSectionLabel("GRAPHICS ADAPTER, WARMUP & MAINTENANCE"));

        Grid gpuGrid = new Grid { Margin = new Thickness(0, 8, 0, 4) };
        gpuGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        gpuGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(290) });
        TextBlock gpuLab = new TextBlock { Text = "Graphics Adapter (DirectX 12)", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        gpuLab.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        gpuGrid.Children.Add(gpuLab);
        cmbSetupAdapter = MakeCombo(BuildAdapterChoices());
        SelectComboValue(cmbSetupAdapter, selectedAdapter);
        cmbSetupAdapter.SelectionChanged += delegate
        {
            if (suppressSync || cmbSetupAdapter.SelectedItem == null) return;
            selectedAdapter = GetComboRawValue(cmbSetupAdapter);
            ApplySelectedGpuMetadata();
            SaveLauncherConfig();
            RefreshAll();
        };
        Grid.SetColumn(cmbSetupAdapter, 1);
        gpuGrid.Children.Add(cmbSetupAdapter);
        warmStack.Children.Add(gpuGrid);

        Grid thGrid = new Grid { Margin = new Thickness(0, 6, 0, 10) };
        thGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        thGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(195) });
        TextBlock thLab = new TextBlock { Text = "Shader Compile Threads", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        thLab.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        thGrid.Children.Add(thLab);
        cmbSetupThreads = MakeCombo(PreloadThreadChoices);
        SelectComboValue(cmbSetupThreads, preloadThreads);
        cmbSetupThreads.SelectionChanged += delegate
        {
            if (suppressSync || cmbSetupThreads.SelectedItem == null) return;
            preloadThreads = GetComboRawValue(cmbSetupThreads);
            SaveLauncherConfig();
            RefreshAll();
        };
        Grid.SetColumn(cmbSetupThreads, 1);
        thGrid.Children.Add(cmbSetupThreads);
        warmStack.Children.Add(thGrid);

        WrapPanel maint = new WrapPanel { Margin = new Thickness(0, 2, 0, 0) };
        btnSetupWarmup = MakeButton("Warm Up Shaders & Pipelines", "Accent", "AccentFg", 205, 34, 12.5, true);
        btnSetupWarmup.Margin = new Thickness(0, 0, 10, 6);
        btnSetupWarmup.IsEnabled = !startupDiscoveryPending;
        btnSetupWarmup.Click += delegate { ToggleShaderWarmup(); };
        maint.Children.Add(btnSetupWarmup);

        btnSetupRecheck = MakeButton("Re-check", "BgInput", "FgPrimary", 95, 34, 12.5, false);
        btnSetupRecheck.Margin = new Thickness(0, 0, 10, 6);
        btnSetupRecheck.Click += delegate { StartSetupRecheckAsync(); };
        maint.Children.Add(btnSetupRecheck);

        btnSetupClearCache = MakeButton("Clear Shader Cache", "BgInput", "FgPrimary", 140, 34, 12.5, false);
        btnSetupClearCache.Margin = new Thickness(0, 0, 10, 6);
        btnSetupClearCache.Click += delegate { ClearCache(); };
        maint.Children.Add(btnSetupClearCache);

        Button btnOpen = MakeButton("Open Install Folder", "BgInput", "FgPrimary", 140, 34, 12.5, false);
        btnOpen.Margin = new Thickness(0, 0, 10, 6);
        btnOpen.Click += delegate { SafeOpenPath("explorer.exe", baseDir); };
        maint.Children.Add(btnOpen);

        lblSetupCacheSize = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 0, 6) };
        lblSetupCacheSize.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        maint.Children.Add(lblSetupCacheSize);
        warmStack.Children.Add(maint);

        // Warmup progress bar & ETA on Setup tab
        Grid swHeader = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        swHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        swHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lblSetupWarmupStatus = new TextBlock { Text = "Warmup idle", FontSize = 12, FontWeight = FontWeights.SemiBold };
        lblSetupWarmupStatus.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        swHeader.Children.Add(lblSetupWarmupStatus);
        lblSetupWarmupEta = new TextBlock { Text = "", FontSize = 12, FontWeight = FontWeights.SemiBold };
        lblSetupWarmupEta.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        Grid.SetColumn(lblSetupWarmupEta, 1);
        swHeader.Children.Add(lblSetupWarmupEta);
        warmStack.Children.Add(swHeader);

        pbSetupWarmup = MakeProgressBar(8);
        pbSetupWarmup.Margin = new Thickness(0, 6, 0, 0);
        warmStack.Children.Add(pbSetupWarmup);
        warmStack.Children.Add(MakeWarmupHelperNote());

        txtWarmupLog = new TextBox
        {
            Height = 84,
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(8, 6, 8, 6),
            BorderThickness = new Thickness(1),
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            IsReadOnly = true,
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Text = "Ready. Click 'Warm Up Shaders & Pipelines' to precompile pipelines into cache."
        };
        txtWarmupLog.SetResourceReference(TextBox.BackgroundProperty, "BgInput");
        txtWarmupLog.SetResourceReference(TextBox.ForegroundProperty, "FgMuted");
        txtWarmupLog.SetResourceReference(TextBox.BorderBrushProperty, "BorderSub");
        warmStack.Children.Add(txtWarmupLog);
        sp.Children.Add(MakeCard(warmStack));

        // Updates Card
        StackPanel updStack = new StackPanel();
        updStack.Children.Add(MakeSectionLabel("UPDATES"));

        Grid updHead = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        updHead.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        updHead.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bool isInstallerMode = File.Exists(System.IO.Path.Combine(baseDir, "unins000.exe"));
        lblUpdateCurrentVer = new TextBlock
        {
            Text = "Installed: v" + GetCurrentAppVersion() + " (" + (isInstallerMode ? "Installer" : "Portable") + ")",
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center
        };
        lblUpdateCurrentVer.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        updHead.Children.Add(lblUpdateCurrentVer);

        StackPanel autoChkRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        TextBlock autoChkLbl = new TextBlock { Text = "Auto-check on startup", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
        autoChkLbl.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        autoChkRow.Children.Add(autoChkLbl);
        chkAutoUpdates = MakeSwitch(autoCheckUpdates);
        chkAutoUpdates.Checked += delegate { if (!suppressSync) { autoCheckUpdates = true; SaveLauncherConfig(); } };
        chkAutoUpdates.Unchecked += delegate { if (!suppressSync) { autoCheckUpdates = false; SaveLauncherConfig(); } };
        autoChkRow.Children.Add(chkAutoUpdates);
        Grid.SetColumn(autoChkRow, 1);
        updHead.Children.Add(autoChkRow);
        updStack.Children.Add(updHead);

        WrapPanel updBtns = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        btnCheckUpdate = MakeButton("Check for Updates", "BgInput", "FgPrimary", 155, 34, 12.5, false);
        btnCheckUpdate.Margin = new Thickness(0, 0, 10, 6);
        btnCheckUpdate.Click += delegate { CheckForUpdates(true); };
        updBtns.Children.Add(btnCheckUpdate);

        btnInstallUpdate = MakeButton("Download & Install Update", "Accent", "AccentFg", 205, 34, 12.5, true);
        btnInstallUpdate.Margin = new Thickness(0, 0, 10, 6);
        btnInstallUpdate.IsEnabled = false;
        btnInstallUpdate.Click += delegate { InstallPendingUpdate(); };
        updBtns.Children.Add(btnInstallUpdate);
        updStack.Children.Add(updBtns);

        lblUpdateStatus = new TextBlock { Text = "Checks github.com/san7712/San-AMD-Enhanced releases.", FontSize = 12, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };
        lblUpdateStatus.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        updStack.Children.Add(lblUpdateStatus);

        pbAppUpdate = MakeProgressBar(7);
        pbAppUpdate.Margin = new Thickness(0, 8, 0, 0);
        pbAppUpdate.Visibility = Visibility.Collapsed;
        updStack.Children.Add(pbAppUpdate);
        sp.Children.Add(MakeCard(updStack));

        lblSetupFeedback = new TextBlock { FontSize = 12, Margin = new Thickness(2, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
        lblSetupFeedback.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        sp.Children.Add(lblSetupFeedback);

        pageWrap.Child = sp;
        sv.Content = pageWrap;
        return sv;
    }

    private static TextBlock MakeWarmupHelperNote()
    {
        TextBlock note = new TextBlock
        {
            Text = "A game window will open briefly during GPU compilation and close automatically when done.",
            FontSize = 11,
            Opacity = 0.85,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        note.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        return note;
    }

    // ==================== TAB 3: SAVES ====================
    private UIElement BuildSavesPage()
    {
        ScrollViewer sv = new ScrollViewer
        {
            Margin = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Border pageWrap = new Border { Padding = new Thickness(28, 22, 28, 22) };
        StackPanel sp = new StackPanel();
        sp.Children.Add(MakeTitle("Saves", "Back up, restore, or import both saves and storage folders safely."));

        // Active Save Slot (kept as-is)
        StackPanel info = new StackPanel();
        info.Children.Add(MakeSectionLabel("ACTIVE SAVE SLOT (data\\7952987A)"));
        lblSaveStatus = new TextBlock { FontSize = 13.5, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 4), TextWrapping = TextWrapping.Wrap };
        info.Children.Add(lblSaveStatus);

        lblBackupCount = new TextBlock { FontSize = 12 };
        lblBackupCount.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        info.Children.Add(lblBackupCount);

        StackPanel r1 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        Button btnBk = MakeButton("Backup Saves", "Accent", "AccentFg", 130, 36, 12.5, true);
        btnBk.Click += delegate { StartBackupSavesAsync(true); };
        r1.Children.Add(btnBk);

        Button btnRes = MakeButton("Restore Latest", "BgInput", "FgPrimary", 130, 36, 12.5, false);
        btnRes.Margin = new Thickness(10, 0, 0, 0);
        btnRes.Click += delegate { RestoreLatestBackup(); };
        r1.Children.Add(btnRes);

        Button btnDir = MakeButton("Open Saves Folder", "BgInput", "FgPrimary", 145, 36, 12.5, false);
        btnDir.Margin = new Thickness(10, 0, 0, 0);
        btnDir.Click += delegate { OpenSavesDir(); };
        r1.Children.Add(btnDir);

        info.Children.Add(r1);
        sp.Children.Add(MakeCard(info));

        // Import Saves card (clean 2 buttons, zero external fork names)
        StackPanel imp = new StackPanel();
        imp.Children.Add(MakeSectionLabel("IMPORT SAVES"));
        TextBlock impNote = new TextBlock
        {
            Text = "Automatically creates a safety backup before importing both saves\\ and storage\\ (skips incompatible settings.ini).",
            FontSize = 12,
            Margin = new Thickness(0, 4, 0, 14),
            TextWrapping = TextWrapping.Wrap
        };
        impNote.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        imp.Children.Add(impNote);

        StackPanel r2 = new StackPanel { Orientation = Orientation.Horizontal };
        Button btnAuto = MakeButton("Auto-Detect Global Saves", "BgInput", "FgPrimary", 205, 36, 12.5, true);
        btnAuto.Click += delegate { AutoImportSaves(); };
        r2.Children.Add(btnAuto);

        Button btnPick = MakeButton("Import Save Folder Manually", "BgInput", "FgPrimary", 215, 36, 12.5, false);
        btnPick.Margin = new Thickness(10, 0, 0, 0);
        btnPick.Click += delegate { ImportSavesFromPicker(); };
        r2.Children.Add(btnPick);

        imp.Children.Add(r2);
        sp.Children.Add(MakeCard(imp));

        lblSaveFeedback = new TextBlock { FontSize = 12, Margin = new Thickness(2, 8, 0, 0), TextWrapping = TextWrapping.Wrap };
        lblSaveFeedback.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        sp.Children.Add(lblSaveFeedback);

        pageWrap.Child = sp;
        sv.Content = pageWrap;
        return sv;
    }

    // ==================== TAB 4: SETTINGS ====================
    private UIElement BuildSettingsPage()
    {
        DockPanel dock = new DockPanel();

        StackPanel top = new StackPanel { Margin = new Thickness(28, 22, 28, 0) };
        top.Children.Add(MakeTitle("Settings", "Every launcher flag, controls.ini setting, and in-game F10 option synced with settings.ini."));

        Grid searchGrid = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        searchGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(76) });

        txtSettingsSearch = new TextBox
        {
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 6, 10, 6),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        txtSettingsSearch.SetResourceReference(TextBox.BackgroundProperty, "BgInput");
        txtSettingsSearch.SetResourceReference(TextBox.ForegroundProperty, "FgPrimary");
        txtSettingsSearch.SetResourceReference(TextBox.CaretBrushProperty, "FgPrimary");
        txtSettingsSearch.SetResourceReference(TextBox.BorderBrushProperty, "BorderSub");

        TextBlock searchPlaceholder = new TextBlock
        {
            Text = "Search all F10 / launcher settings (e.g. taa, fsr, bvh, shadow, water)...",
            FontSize = 12.5,
            Margin = new Thickness(12, 0, 10, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false
        };
        searchPlaceholder.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");

        if (settingsSearchTimer != null)
            settingsSearchTimer.Stop();
        settingsSearchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        settingsSearchTimer.Tick += delegate
        {
            settingsSearchTimer.Stop();
            if (!suppressSync && !windowClosing)
                ShowSettingsCategory(activeSettingsGroup);
        };

        txtSettingsSearch.TextChanged += delegate
        {
            searchPlaceholder.Visibility = string.IsNullOrEmpty(txtSettingsSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
            if (!suppressSync)
            {
                settingsSearchTimer.Stop();
                settingsSearchTimer.Start();
            }
        };
        searchGrid.Children.Add(txtSettingsSearch);
        searchGrid.Children.Add(searchPlaceholder);

        Button btnClearSearch = MakeButton("Clear", "BgCard", "FgPrimary", 68, 30, 12, false);
        btnClearSearch.Margin = new Thickness(8, 0, 0, 0);
        btnClearSearch.Click += delegate
        {
            if (!string.IsNullOrEmpty(txtSettingsSearch.Text))
            {
                settingsSearchTimer.Stop();
                suppressSync = true;
                txtSettingsSearch.Text = "";
                searchPlaceholder.Visibility = Visibility.Visible;
                suppressSync = false;
                ShowSettingsCategory(activeSettingsGroup);
            }
        };
        Grid.SetColumn(btnClearSearch, 1);
        searchGrid.Children.Add(btnClearSearch);
        top.Children.Add(searchGrid);

        WrapPanel catBar = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        string[] cats = new string[]
        {
            "General", "Picture", "Frame Gen",
            "Distance & LOD", "Quality", "Shadows & RT", "Water & Reflections",
            "Textures", "All F10"
        };
        for (int i = 0; i < cats.Length; i++)
        {
            string cat = cats[i];
            Button cb = MakeButton(cat, "BgCard", "FgPrimary", 0, 30, 11.5, true);
            cb.Padding = new Thickness(12, 0, 12, 0);
            cb.Margin = new Thickness(0, 0, 6, 6);
            cb.Click += delegate { ShowSettingsCategory(cat); };
            settingsCatBtns[cat] = cb;
            catBar.Children.Add(cb);
        }
        top.Children.Add(catBar);
        DockPanel.SetDock(top, Dock.Top);
        dock.Children.Add(top);

        StackPanel footer = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(28, 12, 28, 22) };
        btnSettingsPreset = MakeButton("Apply Recommended", "Accent", "AccentFg", 162, 34, 12, true);
        btnSettingsPreset.ToolTip = "Automatically tune settings for your detected GPU, VRAM, and CPU.";
        btnSettingsPreset.IsEnabled = !startupDiscoveryPending;
        btnSettingsPreset.Click += delegate { ApplyRecommendedPreset(); };
        footer.Children.Add(btnSettingsPreset);

        Button btnResetAll = MakeButton("Reset All F10 to Default", "BgCard", "FgPrimary", 175, 34, 12, false);
        btnResetAll.Margin = new Thickness(10, 0, 0, 0);
        btnResetAll.Click += delegate
        {
            if (MessageBox.Show("Reset in-game F10 settings back to launcher defaults?", "Reset F10 Settings",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            f10Values.Clear();
            upscalerUltraQuality = false;
            if (string.Equals(consoleMode, "ps5-pro", StringComparison.OrdinalIgnoreCase))
                consoleMode = "series-x";
            f10Values["taa"] = "default";
            f10Values["volumetrics_raymarch_resolution_unclamped"] = "off";
            f10Values["vrs_enabled"] = "on";
            SaveLauncherConfig();
            SaveSettingsIni();
            ShowSettingsCategory(activeSettingsGroup);
            RefreshAll();
        };
        footer.Children.Add(btnResetAll);

        Button btnReload = MakeButton("Reload INIs", "BgCard", "FgPrimary", 110, 34, 12, false);
        btnReload.Margin = new Thickness(10, 0, 0, 0);
        btnReload.Click += delegate
        {
            LoadSettingsIni();
            LoadControlsIni();
            ShowSettingsCategory(activeSettingsGroup);
            RefreshAll();
        };
        footer.Children.Add(btnReload);

        Button btnDevSettings = MakeButton("Developer Settings...", "BgCard", "FgPrimary", 156, 34, 12, false);
        btnDevSettings.Margin = new Thickness(10, 0, 0, 0);
        btnDevSettings.ToolTip = "Configure CPU optimization feature flags, heap merge coalescing, and DRED crash diagnostics.";
        btnDevSettings.Click += delegate { ShowDeveloperSettingsDialog(); };
        footer.Children.Add(btnDevSettings);

        DockPanel.SetDock(footer, Dock.Bottom);
        dock.Children.Add(footer);

        ScrollViewer sv = new ScrollViewer
        {
            Margin = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Border pageWrap = new Border { Padding = new Thickness(28, 0, 28, 10) };
        pnlSettingsContent = new StackPanel();
        pageWrap.Child = pnlSettingsContent;
        sv.Content = pageWrap;
        dock.Children.Add(sv);

        ShowSettingsCategory("General");
        return dock;
    }

    private static bool MatchesFilter(string filter, string a, string b, string c)
    {
        if (string.IsNullOrEmpty(filter)) return true;
        if (!string.IsNullOrEmpty(a) && a.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (!string.IsNullOrEmpty(b) && b.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        if (!string.IsNullOrEmpty(c) && c.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0) return true;
        return false;
    }

    private void ShowSettingsCategory(string category)
    {
        if (category == "Launcher & Warmup" || category == "Controls (M&K)")
            category = "General";
        activeSettingsGroup = category;
        string filter = (txtSettingsSearch != null && txtSettingsSearch.Text != null) ? txtSettingsSearch.Text.Trim() : "";
        bool searching = filter.Length > 0;

        foreach (KeyValuePair<string, Button> kv in settingsCatBtns)
        {
            bool active = (!searching && kv.Key == category);
            kv.Value.SetResourceReference(Button.BackgroundProperty, active ? "Accent" : "BgCard");
            kv.Value.SetResourceReference(Button.ForegroundProperty, active ? "AccentFg" : "FgPrimary");
            kv.Value.SetResourceReference(Button.BorderBrushProperty, active ? "Accent" : "BorderSub");
        }

        suppressSync = true;
        try
        {
            pnlSettingsContent.Children.Clear();
            f10Combos.Clear();
            f10Rows.Clear();
            cmbSettingsGraphicsProfile = null;
            chkSettingsHwRt = null;
            rowSettingsHdrPaperWhite = null;
            cmbSettingsHdrPaperWhite = null;
            rowSettingsHdrPeakNits = null;
            cmbSettingsHdrPeakNits = null;
            rowSettingsCasSharpness = null;
            sldSettingsCasSharpness = null;
            rowSettingsFsrVersion = null;
            cmbSettingsFsrVersion = null;
            rowSettingsPsoWait = null;
            cmbSettingsPsoWait = null;
            rowSettingsAntiLag2Fg = null;
            chkSettingsAntiLag2Fg = null;
            chkWeatherFix = null;
            chkSettingsSkipIntro = null;
            cmbSettingsTheme = null;
            txtSettingsCustomRes = null;

            HashSet<string> renderedGeneralF10Keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            if (searching || category == "General")
            {
                // ---- Card 1: Display & Performance ----
                StackPanel dispCard = new StackPanel();
                dispCard.Children.Add(MakeSectionLabel("DISPLAY & PERFORMANCE"));
                int dispCount = 0;

                if (MatchesFilter(filter, "Graphics Profile Console Profile Series X PS5 Pro Series S", "--console", consoleMode))
                {
                    ComboBox cbProfile;
                    dispCard.Children.Add(MakeTitledComboRow(
                        "Graphics Profile",
                        "Series X for full fidelity, PS5 Pro for enhanced RT/GI overrides, or Series S for lower VRAM usage.",
                        "Flag: --console (PS5 Pro launches Series X + LARP_HW_RT=1 and applies 8 [untested] RT/GI overrides in settings.ini)",
                        new object[]
                        {
                            new ComboChoice("series-x", "Series X"),
                            new ComboChoice("ps5-pro", "PS5 Pro"),
                            new ComboChoice("series-s", "Series S")
                        },
                        consoleMode,
                        delegate(string v) { SetGraphicsProfile(v, true); },
                        out cbProfile));
                    cmbSettingsGraphicsProfile = cbProfile;
                    dispCount++;
                }
                if (MatchesFilter(filter, "Frame Rate Cap FPS Cap", "LARP_FRAME_RATE", fpsCap))
                {
                    dispCard.Children.Add(MakeTitledComboRow(
                        "Frame Rate Cap",
                        "Limits maximum frame rate for steadier frame times.",
                        "Caps maximum frame rate at launch.",
                        (object[])FpsChoices,
                        fpsCap,
                        delegate(string v) { fpsCap = v; SaveLauncherConfig(); RefreshAll(); }));
                    dispCount++;
                }
                if (MatchesFilter(filter, "Startup Display Mode", "LARP_DISPLAY_MODE", displayMode))
                {
                    dispCard.Children.Add(MakeTitledComboRow(
                        "Startup Display Mode",
                        "Window presentation mode when the game launches.",
                        "Controls whether the game starts in Borderless, Windowed, or Fullscreen mode.",
                        new object[] { new ComboChoice("borderless", "Borderless Fullscreen"), new ComboChoice("windowed", "Windowed"), new ComboChoice("fullscreen", "Fullscreen") },
                        displayMode,
                        delegate(string v) { displayMode = v; SaveLauncherConfig(); }));
                    dispCount++;
                }
                if (MatchesFilter(filter, "Hardware Ray Tracing RT", "LARP_HW_RT", ""))
                {
                    CheckBox rtCb;
                    dispCard.Children.Add(MakeTitledToggleRow(
                        "Hardware Ray Tracing",
                        "Enables hardware-accelerated ray-traced lighting and shadows on supported GPUs.",
                        "Uses your GPU's hardware ray-tracing cores when supported.",
                        hwRt,
                        delegate(bool b) { hwRt = b; SaveLauncherConfig(); RefreshAll(); },
                        out rtCb));
                    chkSettingsHwRt = rtCb;
                    dispCount++;
                }
                if (MatchesFilter(filter, "Upscaler Backend FSR 3.1 FSR 4 Intel XeSS libxess", "upscaler LARP_FSR_VERSION", fsrVersion))
                {
                    ComboBox cbUpBackend;
                    dispCard.Children.Add(MakeTitledComboRow(
                        "Upscaler Backend",
                        "Select AMD FSR or Intel XeSS upscaling, or disable upscaling (synced with settings.ini).",
                        "settings.ini: upscaler",
                        new object[]
                        {
                            new ComboChoice("default", "Default (Auto FSR)"),
                            new ComboChoice("fsr", "AMD FSR"),
                            new ComboChoice("xess", "Intel XeSS"),
                            new ComboChoice("off", "Off (Title TAA2)")
                        },
                        GetF10Value("upscaler"),
                        delegate(string v) { SetF10Value("upscaler", v); },
                        out cbUpBackend));
                    f10Combos["upscaler"] = cbUpBackend;
                    renderedGeneralF10Keys.Add("upscaler");

                    ComboBox cbFsrVer;
                    rowSettingsFsrVersion = MakeTitledComboRow(
                        "FSR Version",
                        "Choose FSR 3.1 (RDNA 2/3 safe) or FSR 4 (RDNA 4 / ML upscaling) or Auto.",
                        "Selects AMD FSR 3.1 or FSR 4 for upscaling and FSR frame generation.",
                        new object[]
                        {
                            new ComboChoice("auto", "Auto (FSR 4 on RDNA 4, FSR 3.1 on RDNA 2/3)"),
                            new ComboChoice("3.1", "FSR 3.1"),
                            new ComboChoice("4", "FSR 4")
                        },
                        fsrVersion,
                        delegate(string v) { fsrVersion = v; SaveLauncherConfig(); RefreshAll(); },
                        out cbFsrVer);
                    cmbSettingsFsrVersion = cbFsrVer;
                    dispCard.Children.Add(rowSettingsFsrVersion);
                    dispCount++;
                }
                if (MatchesFilter(filter, "Native HDR10 Output Paper White Peak Nits", "LARP_HDR hdr hdr_paper_white hdr_peak_nits", ""))
                {
                    string hdrNoteText = "Enable Windows HDR first. Synced two-way with settings.ini (hdr, hdr_paper_white, hdr_peak_nits).";
                    dispCard.Children.Add(MakeTitledToggleRow(
                        "Native HDR10",
                        "Outputs native 10-bit HDR10 when Windows HDR is active.",
                        "Enables native 10-bit HDR10 output when Windows HDR is turned on.",
                        hdrEnabled,
                        delegate(bool b)
                        {
                            hdrEnabled = b;
                            f10Values["hdr"] = b ? "on" : "off";
                            SaveLauncherConfig();
                            SaveSettingsIni();
                            RefreshAll();
                        }));
                    ComboBox cbHdrPaper;
                    rowSettingsHdrPaperWhite = MakeTitledComboRow(
                        "HDR Paper White (nits)",
                        "UI/HUD brightness on HDR10 displays (settings.ini: hdr_paper_white).",
                        "Controls UI and HUD brightness in HDR10 mode.",
                        new object[] { "default", "80", "100", "120", "150", "203", "250", "300", "400", "500" },
                        GetF10Value("hdr_paper_white"),
                        delegate(string v) { SetF10Value("hdr_paper_white", v); },
                        out cbHdrPaper);
                    cmbSettingsHdrPaperWhite = cbHdrPaper;
                    f10Combos["hdr_paper_white"] = cbHdrPaper;
                    dispCard.Children.Add(rowSettingsHdrPaperWhite);

                    ComboBox cbHdrPeak;
                    rowSettingsHdrPeakNits = MakeTitledComboRow(
                        "HDR Peak Brightness (nits)",
                        "Display peak nits reported for HDR tone mapping (settings.ini: hdr_peak_nits).",
                        "Sets the display peak brightness reported for HDR tone mapping.",
                        new object[] { "default", "400", "600", "800", "1000", "1500", "2000", "4000" },
                        GetF10Value("hdr_peak_nits"),
                        delegate(string v) { SetF10Value("hdr_peak_nits", v); },
                        out cbHdrPeak);
                    cmbSettingsHdrPeakNits = cbHdrPeak;
                    f10Combos["hdr_peak_nits"] = cbHdrPeak;
                    dispCard.Children.Add(rowSettingsHdrPeakNits);

                    renderedGeneralF10Keys.Add("hdr");
                    renderedGeneralF10Keys.Add("hdr_paper_white");
                    renderedGeneralF10Keys.Add("hdr_peak_nits");

                    Border hdrCallout = new Border
                    {
                        CornerRadius = new CornerRadius(8),
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(10, 7, 10, 7),
                        Margin = new Thickness(0, 6, 0, 2)
                    };
                    hdrCallout.SetResourceReference(Border.BackgroundProperty, "BgInput");
                    hdrCallout.SetResourceReference(Border.BorderBrushProperty, "BorderSub");
                    TextBlock hdrNote = new TextBlock { Text = hdrNoteText, FontSize = 11.5, TextWrapping = TextWrapping.Wrap };
                    hdrNote.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
                    hdrCallout.Child = hdrNote;
                    dispCard.Children.Add(hdrCallout);
                    dispCount++;
                }
                if (MatchesFilter(filter, "ScreenFX Depth of Field Film Grain Lens Flares Vignette", "LARP_DEPTH_OF_FIELD depth_of_field film_grain lens_flares vignette settings.ini", ""))
                {
                    bool dofVal = depthOfField && !string.Equals(GetF10Value("depth_of_field"), "off", StringComparison.OrdinalIgnoreCase);
                    dispCard.Children.Add(MakeTitledToggleRow(
                        "ScreenFX: Depth of Field",
                        "Cinematic depth-of-field blur (default On for stock console fidelity; Off skips DoF passes at runtime with zero shader recompiles).",
                        "LARP_DEPTH_OF_FIELD / settings.ini: depth_of_field",
                        dofVal,
                        delegate(bool b) { depthOfField = b; SetF10Value("depth_of_field", b ? "on" : "off"); }));
                    dispCard.Children.Add(MakeTitledToggleRow(
                        "ScreenFX: Vignette",
                        "Edge darkening overlay (turn off to remove vignette; synced to settings.ini).",
                        "settings.ini: vignette",
                        !string.Equals(GetF10Value("vignette"), "off", StringComparison.OrdinalIgnoreCase),
                        delegate(bool b) { SetF10Value("vignette", b ? "on" : "off"); }));
                    dispCard.Children.Add(MakeTitledToggleRow(
                        "ScreenFX: Film Grain",
                        "Post-process film grain noise (turn off for a cleaner image; synced to settings.ini).",
                        "settings.ini: film_grain",
                        !string.Equals(GetF10Value("film_grain"), "off", StringComparison.OrdinalIgnoreCase),
                        delegate(bool b) { SetF10Value("film_grain", b ? "on" : "off"); }));
                    dispCard.Children.Add(MakeTitledToggleRow(
                        "ScreenFX: Lens Flares",
                        "Bright light and sun lens flares (turn off to disable; synced to settings.ini).",
                        "settings.ini: lens_flares",
                        !string.Equals(GetF10Value("lens_flares"), "off", StringComparison.OrdinalIgnoreCase),
                        delegate(bool b) { SetF10Value("lens_flares", b ? "on" : "off"); }));
                    renderedGeneralF10Keys.Add("depth_of_field");
                    renderedGeneralF10Keys.Add("vignette");
                    renderedGeneralF10Keys.Add("film_grain");
                    renderedGeneralF10Keys.Add("lens_flares");
                    dispCount++;
                }
                if (MatchesFilter(filter, "Smooth Frame Pacing Even Frame Pacing", "LARP_EVEN_PACING", ""))
                {
                    dispCard.Children.Add(MakeTitledToggleRow(
                        "Smooth Frame Pacing",
                        "Evens out frame presentation intervals to reduce micro-stutter.",
                        "Reduces frame-time jitter by pacing frame presentation evenly.",
                        evenPacing,
                        delegate(bool b) { evenPacing = b; SaveLauncherConfig(); RefreshAll(); }));
                    dispCount++;
                }
                if (dispCount > 0) pnlSettingsContent.Children.Add(MakeCard(dispCard));

                // ---- Card 1B: Display / HUD (Custom WxH, HUD Placement, HUD Scale — deduplicated against Picture F10 during search) ----
                if (!searching)
                {
                    StackPanel hudCard = new StackPanel();
                    hudCard.Children.Add(MakeSectionLabel("DISPLAY & HUD"));

                    string curResVal = GetF10Value("resolution");
                    DockPanel customHudRow = new DockPanel { Margin = new Thickness(0, 8, 0, 6) };
                    StackPanel customHudRight = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
                    DockPanel.SetDock(customHudRight, Dock.Right);
                    txtSettingsCustomRes = new TextBox
                    {
                        Width = 148,
                        Height = 30,
                        Padding = new Thickness(8, 4, 8, 4),
                        FontSize = 12.5,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Text = (string.Equals(curResVal, "default", StringComparison.OrdinalIgnoreCase) ? "" : curResVal),
                        ToolTip = "Enter custom WxH (e.g. 3440x1440). Rounded down to multiples of 8."
                    };
                    txtSettingsCustomRes.SetResourceReference(Control.BackgroundProperty, "BgInput");
                    txtSettingsCustomRes.SetResourceReference(Control.ForegroundProperty, "FgPrimary");
                    txtSettingsCustomRes.SetResourceReference(Control.BorderBrushProperty, "BorderSub");
                    Button btnGenCustomRes = MakeButton("Apply", "BgInput", "FgPrimary", 72, 30, 12, false);
                    btnGenCustomRes.Margin = new Thickness(8, 0, 0, 0);
                    btnGenCustomRes.Click += delegate { ApplyCustomResolutionText(txtSettingsCustomRes.Text); };
                    txtSettingsCustomRes.KeyDown += delegate(object s, KeyEventArgs e)
                    {
                        if (e.Key == Key.Enter) ApplyCustomResolutionText(txtSettingsCustomRes.Text);
                    };
                    customHudRight.Children.Add(txtSettingsCustomRes);
                    customHudRight.Children.Add(btnGenCustomRes);
                    customHudRow.Children.Add(customHudRight);

                    StackPanel customHudText = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
                    TextBlock customHudTitle = new TextBlock { Text = "Custom Resolution (WxH)", FontSize = 13, FontWeight = FontWeights.SemiBold };
                    customHudTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
                    TextBlock customHudSub = new TextBlock { Text = "Override output width x height (rounded down to multiples of 8; synced to settings.ini).", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
                    customHudSub.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
                    customHudText.Children.Add(customHudTitle);
                    customHudText.Children.Add(customHudSub);
                    customHudRow.Children.Add(customHudText);
                    hudCard.Children.Add(customHudRow);

                    ComboBox cbGenHudPlace;
                    hudCard.Children.Add(MakeTitledComboRow(
                        "HUD Placement",
                        "Constrain HUD to 16:9 center or span full ultrawide viewport.",
                        "settings.ini: hud_placement",
                        (object[])BuildHudChoices(HudPlacementChoices, true),
                        GetF10Value("hud_placement"),
                        delegate(string v) { SetF10Value("hud_placement", v); },
                        out cbGenHudPlace));
                    f10Combos["hud_placement"] = cbGenHudPlace;

                    ComboBox cbGenHudScale;
                    hudCard.Children.Add(MakeTitledComboRow(
                        "HUD Scale",
                        "Scale on-screen HUD elements cleanly for ultrawide or high-DPI monitors.",
                        "settings.ini: hud_scale",
                        (object[])BuildHudChoices(HudScaleChoices, false),
                        GetF10Value("hud_scale"),
                        delegate(string v) { SetF10Value("hud_scale", v); },
                        out cbGenHudScale));
                    f10Combos["hud_scale"] = cbGenHudScale;

                    pnlSettingsContent.Children.Add(MakeCard(hudCard));
                }

                // ---- Card 1C: Visuals & Sharpening (Wave 2 & 4) ----
                StackPanel visCard = new StackPanel();
                visCard.Children.Add(MakeSectionLabel("VISUALS & SHARPENING"));
                int visCount = 0;
                if (MatchesFilter(filter, "Anisotropic Filtering Texture Filtering", "LARP_ANISOTROPY anisotropy", anisotropyLevel))
                {
                    visCard.Children.Add(MakeTitledComboRow(
                        "Anisotropic Filtering",
                        "Overrides texture sampler anisotropy across the title (also live-toggleable in F10).",
                        "LARP_ANISOTROPY / settings.ini: anisotropy (Auto / 2x / 4x / 8x / 16x)",
                        new object[]
                        {
                            new ComboChoice("Auto", "Auto (Title Default)"),
                            new ComboChoice("2", "2x"),
                            new ComboChoice("4", "4x"),
                            new ComboChoice("8", "8x"),
                            new ComboChoice("16", "16x")
                        },
                        anisotropyLevel,
                        delegate(string v)
                        {
                            anisotropyLevel = v;
                            SaveLauncherConfig();
                            SetWave6F10Value("anisotropy", AnisotropyToIni(v));
                        }));
                    renderedGeneralF10Keys.Add("anisotropy");
                    visCount++;
                }
                if (MatchesFilter(filter, "Sharpening Mode CAS NIS FidelityFX", "LARP_SHARPEN_MODE sharpen_mode", sharpenMode))
                {
                    visCard.Children.Add(MakeTitledComboRow(
                        "Sharpening Mode",
                        "Selects post-upscale sharpener: Auto (FSR RCAS / DLSS NIS), AMD CAS, NVIDIA NIS, or Off.",
                        "LARP_SHARPEN_MODE / settings.ini: sharpen_mode (Auto / CAS / NIS / Off)",
                        new object[]
                        {
                            new ComboChoice("auto", "Auto"),
                            new ComboChoice("cas", "CAS (AMD FidelityFX)"),
                            new ComboChoice("nis", "NIS (NVIDIA Image Scaling)"),
                            new ComboChoice("off", "Off")
                        },
                        sharpenMode,
                        delegate(string v)
                        {
                            sharpenMode = v;
                            SaveLauncherConfig();
                            SetWave6F10Value("sharpen_mode", SharpenModeToIni(v));
                        }));
                    renderedGeneralF10Keys.Add("sharpen_mode");
                    visCount++;
                }
                if (MatchesFilter(filter, "CAS Sharpness Strength", "LARP_CAS_SHARPNESS cas_sharpness", casSharpness.ToString("0.0", CultureInfo.InvariantCulture)))
                {
                    Slider casSlider;
                    rowSettingsCasSharpness = MakeTitledSliderRow(
                        "CAS Sharpness",
                        "Sharpening strength when CAS mode is active (0.0 to 1.0 in 0.1 steps, default 0.5).",
                        "LARP_CAS_SHARPNESS / settings.ini: cas_sharpness (0.0\u20131.0, step 0.1, default 0.5)",
                        0.0,
                        1.0,
                        0.1,
                        Math.Round(casSharpness, 1, MidpointRounding.AwayFromZero),
                        delegate(double val)
                        {
                            casSharpness = Math.Round(val, 1, MidpointRounding.AwayFromZero);
                            SaveLauncherConfig();
                            SetWave6F10Value("cas_sharpness", CasSharpnessToIni(casSharpness));
                        },
                        out casSlider);
                    sldSettingsCasSharpness = casSlider;
                    visCard.Children.Add(rowSettingsCasSharpness);
                    renderedGeneralF10Keys.Add("cas_sharpness");
                    visCount++;
                }
                if (MatchesFilter(filter, "Pre-Upscale Firefly Filter Lighting", "LARP_LIGHTING_FILTER lighting_filter", ""))
                {
                    visCard.Children.Add(MakeTitledToggleRow(
                        "Pre-Upscale Firefly Filter",
                        "Reduces single-frame specular fireflies ahead of upscaling (also live-toggleable in F10).",
                        "LARP_LIGHTING_FILTER / settings.ini: lighting_filter (On / Off, default On)",
                        lightingFilter,
                        delegate(bool b)
                        {
                            lightingFilter = b;
                            SaveLauncherConfig();
                            SetWave6F10Value("lighting_filter", b ? "default" : "off");
                        }));
                    renderedGeneralF10Keys.Add("lighting_filter");
                    visCount++;
                }
                if (MatchesFilter(filter, "Interior Peak Limiter Diffuse", "LARP_NORT_INTERIOR_FIX interior_fix", ""))
                {
                    visCard.Children.Add(MakeTitledToggleRow(
                        "Interior Peak Limiter",
                        "Suppresses bright single-frame orange-dot diffuse peaks in dark interiors (live in F10).",
                        "LARP_NORT_INTERIOR_FIX / settings.ini: interior_fix (On / Off, default On)",
                        interiorPeakLimiter,
                        delegate(bool b)
                        {
                            interiorPeakLimiter = b;
                            SaveLauncherConfig();
                            SetWave6F10Value("interior_fix", b ? "default" : "off");
                        }));
                    renderedGeneralF10Keys.Add("interior_fix");
                    visCount++;
                }
                if (MatchesFilter(filter, "Ultrawide 8-Part Split Indirect", "LARP_SPLIT8", ultrawideSplit8))
                {
                    visCard.Children.Add(MakeTitledComboRow(
                        "Ultrawide 8-Part Split",
                        "Expands indirect compute dispatch splits to 8 parts for >4K / super-ultrawide outputs.",
                        "LARP_SPLIT8 (Auto / On / Off)",
                        new object[]
                        {
                            new ComboChoice("Auto", "Auto (>4K / Ultrawide)"),
                            new ComboChoice("On", "On (Force 8-Part)"),
                            new ComboChoice("Off", "Off (4-Part Cap)")
                        },
                        ultrawideSplit8,
                        delegate(string v) { ultrawideSplit8 = v; SaveLauncherConfig(); }));
                    visCount++;
                }
                if (visCount > 0) pnlSettingsContent.Children.Add(MakeCard(visCard));

                // ---- Card 1D: Performance & Audio (Wave 1 & 2) ----
                StackPanel perfCard = new StackPanel();
                perfCard.Children.Add(MakeSectionLabel("PERFORMANCE & AUDIO"));
                int perfCount = 0;
                if (MatchesFilter(filter, "CPU Profile Physical Cores Subrender Workers Audio Priority XMA Record Priority", "LARP_SUBRENDER_WORKERS LARP_OPT_RECORD_PRIORITY LARP_AUDIO_PRIO LARP_XMA_PRIORITY LARP_PRELOAD_THREADS", cpuProfile))
                {
                    perfCard.Children.Add(MakeTitledComboRow(
                        "CPU Profile",
                        "Tunes subrender workers, record priority, audio/XMA priorities, and auto compile threads for your physical core count.",
                        "Detected " + detectedPhysicalCores + " physical / " + Environment.ProcessorCount + " logical cores (Auto \u2192 " + GetEffectiveCpuTier() + ").\n" +
                        "\u2022 6-Core (<=6C): 5 workers, record priority Off (0), TIME_CRITICAL audio (15), HIGHEST XMA (2), Auto preload \u2192 low.\n" +
                        "\u2022 8-Core (7\u201310C): 6 workers (5 on constrained RAM/VRAM), record priority On (1), audio prio 2, XMA prio 1, Auto preload.\n" +
                        "\u2022 12+ Core (>=12C): 8 workers (6 on constrained RAM/VRAM), record priority On (1), audio prio 2, XMA prio 1, Auto preload.",
                        new object[]
                        {
                            new ComboChoice("Auto", "Auto (" + detectedPhysicalCores + "C \u2192 " + GetEffectiveCpuTier() + ")"),
                            new ComboChoice("6-Core", "6-Core (<=6C: 5W, Audio TC, Low Preload)"),
                            new ComboChoice("8-Core", "8-Core (7\u201310C: 6W, Max FPS, Audio +2)"),
                            new ComboChoice("12+ Core", "12+ Core (>=12C: 8W, Max FPS, Audio +2)")
                        },
                        cpuProfile,
                        delegate(string v) { cpuProfile = v; SaveLauncherConfig(); RefreshAll(); }));
                    perfCount++;
                }
                if (MatchesFilter(filter, "Lean CPU Recording Command Lists", "LARP_RECORD_LEAN", ""))
                {
                    perfCard.Children.Add(MakeTitledToggleRow(
                        "Lean CPU Recording",
                        "Uses lock-free command recording fast paths for lower CPU overhead.",
                        "LARP_RECORD_LEAN (On / Off, default On)",
                        recordLean,
                        delegate(bool b) { recordLean = b; SaveLauncherConfig(); }));
                    perfCount++;
                }
                if (MatchesFilter(filter, "XMA Audio Lookahead Decode", "LARP_AUDIO_LEAD_MS", audioLeadMs))
                {
                    perfCard.Children.Add(MakeTitledComboRow(
                        "XMA Audio Lookahead",
                        "Milliseconds of decoded XMA audio kept ahead of playback to prevent crackles.",
                        "LARP_AUDIO_LEAD_MS (100 / 150 / 200 / 250 ms)",
                        new object[]
                        {
                            new ComboChoice("100", "100 ms (Default)"),
                            new ComboChoice("150", "150 ms"),
                            new ComboChoice("200", "200 ms"),
                            new ComboChoice("250", "250 ms")
                        },
                        audioLeadMs,
                        delegate(string v) { audioLeadMs = v; SaveLauncherConfig(); }));
                    perfCount++;
                }
                if (MatchesFilter(filter, "Frame Spin Margin Pacing Wait", "LARP_FRAME_SPIN_MARGIN", frameSpinMarginUs))
                {
                    perfCard.Children.Add(MakeTitledComboRow(
                        "Frame Spin Margin",
                        "Microsecond spin-tail window before frame deadline to absorb OS sleep jitter.",
                        "LARP_FRAME_SPIN_MARGIN (1500 us default)",
                        new object[]
                        {
                            new ComboChoice("500", "500 us"),
                            new ComboChoice("1000", "1000 us"),
                            new ComboChoice("1500", "1500 us (Default)"),
                            new ComboChoice("2000", "2000 us"),
                            new ComboChoice("2500", "2500 us"),
                            new ComboChoice("3000", "3000 us")
                        },
                        frameSpinMarginUs,
                        delegate(string v) { frameSpinMarginUs = v; SaveLauncherConfig(); }));
                    perfCount++;
                }
                if (perfCount > 0) pnlSettingsContent.Children.Add(MakeCard(perfCard));

                // ---- Card 1E: Memory & 8 GB / ReBAR-Off (Wave 3 & 5) ----
                StackPanel memCard = new StackPanel();
                memCard.Children.Add(MakeSectionLabel("MEMORY & 8 GB / REBAR-OFF"));
                int memCount = 0;
                if (MatchesFilter(filter, "GPU_UPLOAD Heaps ReBAR BAR", "LARP_GPU_UPLOAD_HEAPS", gpuUploadHeaps))
                {
                    memCard.Children.Add(MakeTitledComboRow(
                        "GPU_UPLOAD Heaps",
                        "Auto enables CPU-visible VRAM heaps only on 12+ GiB GPUs with Resizable BAR active.",
                        "LARP_GPU_UPLOAD_HEAPS (Auto / On / Off)",
                        new object[]
                        {
                            new ComboChoice("Auto", "Auto (12+ GB + ReBAR)"),
                            new ComboChoice("On", "On (Force if Supported)"),
                            new ComboChoice("Off", "Off (System Upload)")
                        },
                        gpuUploadHeaps,
                        delegate(string v) { gpuUploadHeaps = v; SaveLauncherConfig(); }));
                    memCount++;
                }
                if (MatchesFilter(filter, "VRAM Give-Back Eviction", "LARP_CARD_GIVE_BACK", cardGiveBack))
                {
                    memCard.Children.Add(MakeTitledComboRow(
                        "VRAM Give-Back",
                        "Reclaims cold reconstructible textures/buffers under tight VRAM pressure.",
                        "LARP_CARD_GIVE_BACK (Auto / On / Off)",
                        new object[]
                        {
                            new ComboChoice("Auto", "Auto (<10 GB / Pressure)"),
                            new ComboChoice("On", "On"),
                            new ComboChoice("Off", "Off")
                        },
                        cardGiveBack,
                        delegate(string v) { cardGiveBack = v; SaveLauncherConfig(); }));
                    memCount++;
                }
                if (MatchesFilter(filter, "Live 1/3 Texture Throttle Streaming", "LARP_STREAM_THIRD_LIVE", streamThirdLive))
                {
                    memCard.Children.Add(MakeTitledComboRow(
                        "Live 1/3 Texture Throttle",
                        "Dynamically caps streamed texture budget to 1/3 during sustained VRAM pressure.",
                        "LARP_STREAM_THIRD_LIVE (Auto / On / Off)",
                        new object[]
                        {
                            new ComboChoice("Auto", "Auto (Pressure-Gated)"),
                            new ComboChoice("On", "On"),
                            new ComboChoice("Off", "Off")
                        },
                        streamThirdLive,
                        delegate(string v) { streamThirdLive = v; SaveLauncherConfig(); }));
                    memCount++;
                }
                if (MatchesFilter(filter, "Hybrid Direct Reads Zero-Copy", "LARP_DIRECT_READS", directReads))
                {
                    memCard.Children.Add(MakeTitledComboRow(
                        "Hybrid Direct Reads",
                        "Reads cold buffer objects directly from write-watched host memory when VRAM is tight.",
                        "LARP_DIRECT_READS (Auto / On / Off)",
                        new object[]
                        {
                            new ComboChoice("Auto", "Auto (When VRAM Tight)"),
                            new ComboChoice("On", "On"),
                            new ComboChoice("Off", "Off")
                        },
                        directReads,
                        delegate(string v) { directReads = v; SaveLauncherConfig(); }));
                    memCount++;
                }
                if (memCount > 0) pnlSettingsContent.Children.Add(MakeCard(memCard));

                // ---- Card 2: Gameplay & Input ----
                StackPanel inputCard = new StackPanel();
                inputCard.Children.Add(MakeSectionLabel("GAMEPLAY & INPUT"));
                int inputCount = 0;

                if (MatchesFilter(filter, "Dynamic Weather Fix", "weather_fix settings.ini", ""))
                {
                    bool weatherOn = string.Equals(GetF10Value("weather_fix"), "on", StringComparison.OrdinalIgnoreCase);
                    CheckBox wCb;
                    inputCard.Children.Add(MakeTitledToggleRow(
                        "Dynamic Weather Fix",
                        "Enables dynamic weather and storm cycles (auto-backs up saves on first enable).",
                        "settings.ini: weather_fix",
                        weatherOn,
                        delegate(bool b) { OnWeatherFixToggled(b); },
                        out wCb));
                    chkWeatherFix = wCb;
                    renderedGeneralF10Keys.Add("weather_fix");
                    inputCount++;
                }
                if (MatchesFilter(filter, "Skip Intro Videos", "-skipToIIS", ""))
                {
                    CheckBox sCb;
                    inputCard.Children.Add(MakeTitledToggleRow(
                        "Skip Intro Videos",
                        "Jumps directly to the title screen without playing startup logos.",
                        "Launch arg: -skipToIIS",
                        skipIntro,
                        delegate(bool b) { skipIntro = b; SaveLauncherConfig(); RefreshAll(); },
                        out sCb));
                    chkSettingsSkipIntro = sCb;
                    inputCount++;
                }
                if (MatchesFilter(filter, "Ultimate Pack Edition DLC Add-On Entitlement", "LARP_ULTIMATE_PACK LARP_OWNED 9PN4LLBR8RCH", ""))
                {
                    inputCard.Children.Add(MakeTitledToggleRow(
                        "Ultimate Pack",
                        "Grants offline add-on entitlement for the Ultimate Edition Upgrade (9PN4LLBR8RCH).",
                        "LARP_ULTIMATE_PACK / LARP_OWNED: 9PN4LLBR8RCH",
                        ultimatePack,
                        delegate(bool b) { ultimatePack = b; SaveLauncherConfig(); RefreshAll(); }));
                    inputCount++;
                }
                if (MatchesFilter(filter, "Vice City Pack DLC Add-On Entitlement", "LARP_VICE_CITY_PACK LARP_OWNED 9PLVSSH8849X", ""))
                {
                    inputCard.Children.Add(MakeTitledToggleRow(
                        "Vice City Pack",
                        "Grants offline add-on entitlement for the Vice City Pack (9PLVSSH8849X).",
                        "LARP_VICE_CITY_PACK / LARP_OWNED: 9PLVSSH8849X",
                        viceCityPack,
                        delegate(bool b) { viceCityPack = b; SaveLauncherConfig(); RefreshAll(); }));
                    inputCount++;
                }
                if (MatchesFilter(filter, "Input Mode Mouse Keyboard Controller DualSense Xbox PlayStation", "LARP_CONTROLS LARP_PROMPTS LARP_DS_TRIGGERS LARP_DS_LIGHTBAR", inputMode))
                {
                    DockPanel inputShortcutRow = new DockPanel { Margin = new Thickness(0, 10, 0, 4) };
                    Button btnOpenInput = MakeButton("Configure Input Tab", "BgInput", "FgPrimary", 156, 32, 12, true);
                    btnOpenInput.Click += delegate { SwitchTab("Input"); };
                    DockPanel.SetDock(btnOpenInput, Dock.Right);
                    inputShortcutRow.Children.Add(btnOpenInput);

                    StackPanel inText = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
                    TextBlock inTitle = new TextBlock { Text = "Active Input Profile: " + inputMode.ToUpperInvariant(), FontSize = 13, FontWeight = FontWeights.SemiBold };
                    inTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
                    TextBlock inSub = new TextBlock { Text = GetInputModeSummaryText(), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) };
                    inSub.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
                    inText.Children.Add(inTitle);
                    inText.Children.Add(inSub);
                    inputShortcutRow.Children.Add(inText);
                    inputCard.Children.Add(inputShortcutRow);
                    inputCount++;
                }
                if (inputCount > 0) pnlSettingsContent.Children.Add(MakeCard(inputCard));

                if (MatchesFilter(filter, "How to Use Spotify music desktop app radio wheel skip track", "spotify", ""))
                {
                    StackPanel spotifyCard = new StackPanel();
                    spotifyCard.Children.Add(MakeSectionLabel("HOW TO USE SPOTIFY"));
                    string[] spotifySteps = new string[]
                    {
                        "1. Turn on the Spotify toggle on the Play page before launching.",
                        "2. Keep the Spotify desktop app open and playing music on your PC.",
                        "3. Open the in-game radio wheel to switch to Spotify and control tracks (D-pad Left + X/B or Square/Circle skips tracks).",
                        "4. Turn the Spotify toggle off at any time to revert cleanly to the default in-game radio."
                    };
                    for (int sIdx = 0; sIdx < spotifySteps.Length; sIdx++)
                    {
                        TextBlock stepTb = new TextBlock
                        {
                            Text = spotifySteps[sIdx],
                            FontSize = 12,
                            TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(0, sIdx == 0 ? 6 : 4, 0, 0)
                        };
                        stepTb.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
                        spotifyCard.Children.Add(stepTb);
                    }
                    pnlSettingsContent.Children.Add(MakeCard(spotifyCard));
                }

                // ---- Card 3: Appearance ----
                StackPanel appCard = new StackPanel();
                appCard.Children.Add(MakeSectionLabel("APPEARANCE"));
                int appCount = 0;
                if (MatchesFilter(filter, "Theme Appearance Dark Light System", "theme_mode", themeMode))
                {
                    ComboBox themeCb;
                    appCard.Children.Add(MakeTitledComboRow(
                        "Theme",
                        "Follows your Windows appearance automatically or locks Dark / Light mode.",
                        "launcher.cfg: theme_mode",
                        new object[]
                        {
                            new ComboChoice("System", "System (Follow Windows)"),
                            new ComboChoice("Dark", "Dark (Obsidian Studio)"),
                            new ComboChoice("Light", "Light (Alabaster Studio)")
                        },
                        themeMode,
                        delegate(string v) { SetThemeMode(v); },
                        out themeCb));
                    cmbSettingsTheme = themeCb;
                    appCount++;
                }
                if (appCount > 0) pnlSettingsContent.Children.Add(MakeCard(appCard));

                // ---- Collapsible Card 4: Advanced Engine Tuning (Collapsed by default, auto-expands on search) ----
                StackPanel advInner = new StackPanel();
                int advCount = 0;

                if (MatchesFilter(filter, "Dynamic VRAM Governor", "LARP_DYNAMIC_VRAM", dynamicVram))
                {
                    advInner.Children.Add(MakeTitledComboRow(
                        "Dynamic VRAM Governor",
                        "Auto enables dynamic VRAM management on <=10.5 GiB GPUs to prevent OOM crashes.",
                        "Automatically scales texture streaming under tight VRAM budgets.",
                        new object[]
                        {
                            new ComboChoice("Auto", "Auto (<=10.5 GB GPUs)"),
                            new ComboChoice("On", "On (Always Enabled)"),
                            new ComboChoice("Off", "Off (Disabled)")
                        },
                        dynamicVram,
                        delegate(string v) { dynamicVram = v; SaveLauncherConfig(); RefreshAll(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Stream Budget", "--stream-budget", streamBudget))
                {
                    advInner.Children.Add(MakeTitledComboRow(
                        "Stream Budget",
                        "Overrides texture & world streaming memory budget in megabytes.",
                        "Flag: --stream-budget",
                        new object[] { "Auto", "2000", "2500", "3000", "4096" },
                        streamBudget,
                        delegate(string v) { streamBudget = v; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Shader Compile Threads", "LARP_PRELOAD_THREADS LARP_PRELOAD_CPU", preloadThreads))
                {
                    advInner.Children.Add(MakeTitledComboRow(
                        "Shader Compile Threads",
                        "Controls CPU concurrency during shader precompilation and warmup.",
                        "Limits or maximizes CPU threads used when compiling shaders.",
                        (object[])PreloadThreadChoices,
                        preloadThreads,
                        delegate(string v) { preloadThreads = v; SaveLauncherConfig(); RefreshAll(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "PSO Wait Limit", "LARP_PIPELINE_WAIT_MS", psoWait))
                {
                    ComboBox cbPsoWait;
                    rowSettingsPsoWait = MakeTitledComboRow(
                        "PSO Wait Limit",
                        "Maximum milliseconds to wait for a missing pipeline state before deferring.",
                        "Caps how long a frame waits for a new shader pipeline before deferring.",
                        new object[] { new ComboChoice("0", "0 ms (Recommended)"), new ComboChoice("1", "1 ms"), new ComboChoice("8", "8 ms") },
                        psoWait,
                        delegate(string v) { psoWait = v; SaveLauncherConfig(); RefreshAll(); },
                        out cbPsoWait);
                    cmbSettingsPsoWait = cbPsoWait;
                    advInner.Children.Add(rowSettingsPsoWait);
                    advCount++;
                }
                if (MatchesFilter(filter, "Precompile Pipelines Before Menu", "LARP_PIPELINE_HOLD", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "Precompile Pipelines Before Menu",
                        "Holds startup until queued pipelines finish compiling to reduce in-world stutter.",
                        "Waits for cached pipelines to finish compiling before entering gameplay.",
                        holdAll,
                        delegate(bool b) { holdAll = b; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Async Shader Compile", "LARP_COMPILE_ASYNC", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "Async Shader Compile",
                        "Compiles newly encountered shaders on background threads during gameplay.",
                        "Keeps frame times smooth by compiling new shaders asynchronously.",
                        asyncCompile,
                        delegate(bool b) { asyncCompile = b; SaveLauncherConfig(); RefreshAll(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Skip Empty Command Lists", "LARP_SKIP_EMPTY_LISTS", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "Skip Empty Command Lists",
                        "Avoids submitting empty D3D12 command lists to reduce driver overhead.",
                        "Skips no-op GPU command lists to save CPU submission overhead.",
                        skipEmpty,
                        delegate(bool b) { skipEmpty = b; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "BVH Atomic Fences", "LARP_BVH_FENCES", bvhFences))
                {
                    advInner.Children.Add(MakeTitledComboRow(
                        "BVH Atomic Fences",
                        "Controls synchronization fences around ray-tracing acceleration structure builds.",
                        "Adjusts ray-tracing acceleration structure fence synchronization.",
                        new object[] { new ComboChoice("Auto", "Auto"), new ComboChoice("0", "Off (0)"), new ComboChoice("1", "On (1)") },
                        bvhFences,
                        delegate(string v) { bvhFences = v; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Startup Performance Overlay", "LARP_PERF_OVERLAY", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "Startup Performance Overlay",
                        "Shows the built-in performance overlay automatically when the game starts.",
                        "Opens the F9 performance overlay automatically at launch.",
                        perfOverlay,
                        delegate(bool b) { perfOverlay = b; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "GPU Crash Breadcrumbs DRED", "LARP_D3D12_DRED", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "GPU Crash Breadcrumbs (DRED)",
                        "Records D3D12 device-removed diagnostics to help identify GPU faults.",
                        "Off by default for maximum performance; enable only when diagnosing GPU crashes.",
                        dredEnabled,
                        delegate(bool b) { dredEnabled = b; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Disable Title Watchdog 30s", "LARP_TITLE_WATCHDOG", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "Disable Title Watchdog",
                        "Disables the 30-second stall watchdog during slow shader builds or debugging.",
                        "Prevents the 30-second hang watchdog from terminating long stalls.",
                        disableWatchdog,
                        delegate(bool b) { disableWatchdog = b; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Silence Startup Advisor", "LARP_NO_ADVISOR", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "Silence Startup Advisor",
                        "Suppresses non-critical startup configuration advisories in the console log.",
                        "Hides non-critical startup hardware advisories from play.log.",
                        silentAdvisor,
                        delegate(bool b) { silentAdvisor = b; SaveLauncherConfig(); }));
                    advCount++;
                }

                if (advCount > 0)
                {
                    Border advDiv = MakeDivider();
                    advDiv.Margin = new Thickness(0, 12, 0, 10);
                    advInner.Children.Add(advDiv);

                    StackPanel advFooter = new StackPanel { Orientation = Orientation.Horizontal };
                    btnResetAdv = MakeButton("Reset Advanced to Recommended", "BgInput", "FgPrimary", 222, 32, 12, false);
                    btnResetAdv.ToolTip = "Resets all Advanced Engine Tuning options to safe hardware-aware defaults.";
                    btnResetAdv.IsEnabled = !startupDiscoveryPending;
                    btnResetAdv.Click += delegate { ResetAdvancedToRecommended(); };
                    advFooter.Children.Add(btnResetAdv);

                    Button btnAdvDev = MakeButton("Developer Settings...", "BgInput", "FgPrimary", 156, 32, 12, false);
                    btnAdvDev.Margin = new Thickness(10, 0, 0, 0);
                    btnAdvDev.ToolTip = "Open Developer Settings to toggle engine optimization flags and DRED diagnostics.";
                    btnAdvDev.Click += delegate { ShowDeveloperSettingsDialog(); };
                    advFooter.Children.Add(btnAdvDev);
                    advInner.Children.Add(advFooter);

                    bool shouldExpand = searching ? true : advancedExpanderOpen;
                    Expander advExp = MakeCardExpander(
                        "Advanced Engine Tuning",
                        "Memory governor, shader compiler, and diagnostic overrides",
                        advInner,
                        shouldExpand,
                        delegate(bool isExp)
                        {
                            if (!searching)
                                advancedExpanderOpen = isExp;
                        });
                    pnlSettingsContent.Children.Add(advExp);
                }

                if (!searching)
                {
                    UpdateDependencyGuards();
                    return;
                }
            }

            StackPanel f10Card = new StackPanel();
            string headerTitle = searching
                ? ("MATCHING F10 SETTINGS (\"" + filter + "\")")
                : (category == "All F10" ? "ALL IN-GAME F10 SETTINGS (settings.ini)" : ("IN-GAME F10 SETTINGS \u2014 " + category.ToUpper(CultureInfo.InvariantCulture)));
            f10Card.Children.Add(MakeSectionLabel(headerTitle));
            int f10Count = 0;
            for (int i = 0; i < AllF10Options.Length; i++)
            {
                F10Option opt = AllF10Options[i];
                if (searching && renderedGeneralF10Keys.Contains(opt.Key)) continue;
                if (!searching && category != "All F10" && opt.Group != category) continue;
                bool matchedF10 = MatchesFilter(filter, opt.Label, opt.Key, opt.Group) ||
                    (opt.Key == "resolution" && MatchesFilter(filter, "Custom WxH Display", "resolution", "HUD"));
                if (searching && !matchedF10) continue;

                string current = GetF10Value(opt.Key);
                string displayLabel = searching || category == "All F10" ? (opt.Label + "  [" + opt.Key + "]") : opt.Label;
                if (opt.Key == "frame_rate" && fpsCap != "Default (F10)")
                    displayLabel += " (Overridden by Launcher: " + fpsCap + ")";

                if (opt.Key == "weather_fix")
                {
                    bool weatherOn = string.Equals(current, "on", StringComparison.OrdinalIgnoreCase);
                    CheckBox weatherCb;
                    f10Card.Children.Add(MakeToggleRow(displayLabel, weatherOn, delegate(bool b) { OnWeatherFixToggled(b); }, out weatherCb));
                    chkWeatherFix = weatherCb;

                    TextBlock weatherNote = new TextBlock
                    {
                        Text = "Note: Dynamic weather and storms can add load in dense city areas. Enables weather_fix in settings.ini (next start; auto-backs up saves on first enable).",
                        FontSize = 11.5,
                        Margin = new Thickness(0, 3, 60, 4),
                        TextWrapping = TextWrapping.Wrap
                    };
                    weatherNote.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
                    f10Card.Children.Add(weatherNote);
                    f10Count++;
                    continue;
                }

                object[] rowChoices;
                if (opt.Key == "upscaler_mode")
                    rowChoices = (object[])BuildFsrQualityChoices();
                else if (opt.Key == "resolution")
                    rowChoices = (object[])BuildResolutionChoices(current);
                else if (opt.Key == "hud_placement")
                    rowChoices = (object[])BuildHudChoices(HudPlacementChoices, true);
                else if (opt.Key == "hud_scale")
                    rowChoices = (object[])BuildHudChoices(HudScaleChoices, false);
                else if (opt.Key == "frame_generator")
                    rowChoices = new object[]
                    {
                        new ComboChoice("default", "Default (Auto)"),
                        new ComboChoice("fsr", "AMD FSR FG (fsr)"),
                        new ComboChoice("xess", "Intel XeSS FG (xess)")
                    };
                else
                    rowChoices = (object[])opt.Choices;
                ComboBox cb;
                UIElement row = MakeComboRow(displayLabel, rowChoices, current, delegate(string v) { SetF10Value(opt.Key, v); }, out cb);
                if (opt.Key == "frame_generation" || opt.Key == "frame_generator")
                {
                    AttachRowTooltipBadge(row, cb, "Frame Gen adds GPU/scheduling overhead and can reduce base smoothness when CPU-bound. XeSS FG works across vendors via its own swap chain (takes effect next start).");
                }
                f10Combos[opt.Key] = cb;
                f10Rows[opt.Key] = row;
                f10Card.Children.Add(row);
                f10Count++;

                if (opt.Key == "frame_generator" && string.Equals(current, "xess", StringComparison.OrdinalIgnoreCase))
                {
                    bool xFgOk, xEllOk;
                    if (!HasXeSsFgDlls(out xFgOk, out xEllOk))
                    {
                        Border xessWarn = new Border
                        {
                            CornerRadius = new CornerRadius(6),
                            BorderThickness = new Thickness(1),
                            Padding = new Thickness(10, 7, 10, 7),
                            Margin = new Thickness(0, 2, 0, 8)
                        };
                        xessWarn.SetResourceReference(Border.BackgroundProperty, "WarnSoft");
                        xessWarn.SetResourceReference(Border.BorderBrushProperty, "WarnAmber");
                        TextBlock xessWarnText = new TextBlock
                        {
                            Text = BuildMissingXessNotice(false, true, true, xFgOk, xEllOk),
                            FontSize = 11.5,
                            TextWrapping = TextWrapping.Wrap
                        };
                        xessWarnText.SetResourceReference(TextBlock.ForegroundProperty, "WarnAmber");
                        xessWarn.Child = xessWarnText;
                        f10Card.Children.Add(xessWarn);
                    }
                }

                if (opt.Key == "upscaler" && !searching && category == "Picture")
                {
                    ComboBox cbPicFsrVer;
                    rowSettingsFsrVersion = MakeTitledComboRow(
                        "FSR Version",
                        "Pin AMD FSR 3.1 or FSR 4 (RDNA 4) for upscaling and FSR frame generation.",
                        "Selects AMD FSR 3.1 or FSR 4 for upscaling and FSR frame generation.",
                        new object[]
                        {
                            new ComboChoice("auto", "Auto (FSR 4 on RDNA 4, FSR 3.1 on RDNA 2/3)"),
                            new ComboChoice("3.1", "FSR 3.1"),
                            new ComboChoice("4", "FSR 4")
                        },
                        fsrVersion,
                        delegate(string v) { fsrVersion = v; SaveLauncherConfig(); RefreshAll(); },
                        out cbPicFsrVer);
                    cmbSettingsFsrVersion = cbPicFsrVer;
                    f10Card.Children.Add(rowSettingsFsrVersion);
                    f10Count++;
                }

                if (opt.Key == "antilag2")
                {
                    CheckBox cbAl2Fg;
                    rowSettingsAntiLag2Fg = MakeTitledToggleRow(
                        "Anti-Lag 2 Frame Gen Signals (Opt-In)",
                        "Keeps Anti-Lag 2 active while Frame Generation runs. Default OFF \u2014 may trigger driver pacer clamping on some setups.",
                        "Opt-in only (default OFF): pairs Anti-Lag 2 signals with Frame Generation.",
                        antiLag2Fg,
                        delegate(bool b) { antiLag2Fg = b; SaveLauncherConfig(); },
                        out cbAl2Fg);
                    chkSettingsAntiLag2Fg = cbAl2Fg;
                    f10Card.Children.Add(rowSettingsAntiLag2Fg);
                    f10Count++;
                }

                if (opt.Key == "resolution")
                {
                    DockPanel customRow = new DockPanel { Margin = new Thickness(0, 6, 0, 8) };
                    TextBlock customLbl = new TextBlock
                    {
                        Text = "Custom Resolution (WxH, rounded down to mult. of 8)",
                        FontSize = 12.5,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    customLbl.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
                    customRow.Children.Add(customLbl);

                    StackPanel customRight = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
                    DockPanel.SetDock(customRight, Dock.Right);
                    txtSettingsCustomRes = new TextBox
                    {
                        Width = 148,
                        Height = 30,
                        Padding = new Thickness(8, 4, 8, 4),
                        FontSize = 12.5,
                        VerticalContentAlignment = VerticalAlignment.Center,
                        Text = (string.Equals(current, "default", StringComparison.OrdinalIgnoreCase) ? "" : current)
                    };
                    txtSettingsCustomRes.SetResourceReference(Control.BackgroundProperty, "BgInput");
                    txtSettingsCustomRes.SetResourceReference(Control.ForegroundProperty, "FgPrimary");
                    txtSettingsCustomRes.SetResourceReference(Control.BorderBrushProperty, "BorderSub");
                    Button btnSetCustom = MakeButton("Apply", "BgInput", "FgPrimary", 72, 30, 12, false);
                    btnSetCustom.Margin = new Thickness(8, 0, 0, 0);
                    btnSetCustom.Click += delegate { ApplyCustomResolutionText(txtSettingsCustomRes.Text); };
                    txtSettingsCustomRes.KeyDown += delegate(object s, KeyEventArgs e)
                    {
                        if (e.Key == Key.Enter) ApplyCustomResolutionText(txtSettingsCustomRes.Text);
                    };
                    customRight.Children.Add(txtSettingsCustomRes);
                    customRight.Children.Add(btnSetCustom);
                    customRow.Children.Insert(0, customRight);
                    f10Card.Children.Add(customRow);
                }
            }
            if (f10Count > 0)
            {
                pnlSettingsContent.Children.Add(MakeCard(f10Card));
            }
            else if (pnlSettingsContent.Children.Count == 0)
            {
                TextBlock emptyTb = new TextBlock { Text = "No settings matched \"" + filter + "\".", FontSize = 13, Margin = new Thickness(4, 12, 0, 0) };
                emptyTb.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
                pnlSettingsContent.Children.Add(emptyTb);
            }
            UpdateDependencyGuards();
        }
        finally
        {
            suppressSync = false;
        }
    }

    private static void ApplyFieldEnabledState(TextBlock label, Control control, bool enabled, string activeTip, string disabledTip)
    {
        if (label != null)
        {
            label.Opacity = enabled ? 1.0 : 0.55;
            label.SetResourceReference(TextBlock.ForegroundProperty, enabled ? "FgSecondary" : "FgDisabled");
            label.ToolTip = enabled ? activeTip : disabledTip;
        }
        if (control != null)
        {
            control.IsEnabled = enabled;
            ToolTipService.SetShowOnDisabled(control, true);
            control.ToolTip = enabled ? activeTip : disabledTip;
        }
    }

    private static void ApplyRowEnabledState(UIElement row, Control primaryControl, bool enabled, string disabledTip)
    {
        if (row == null && primaryControl == null) return;
        FrameworkElement fe = row as FrameworkElement;
        if (fe != null)
        {
            if (fe.Tag == null && fe.ToolTip is string)
                fe.Tag = fe.ToolTip;
            fe.IsEnabled = enabled;
            fe.Opacity = enabled ? 1.0 : 0.56;
            ToolTipService.SetShowOnDisabled(fe, true);
            if (!enabled && !string.IsNullOrEmpty(disabledTip))
                fe.ToolTip = disabledTip;
            else if (enabled && fe.Tag is string)
                fe.ToolTip = (string)fe.Tag;
        }
        if (primaryControl != null)
        {
            primaryControl.IsEnabled = enabled;
            ToolTipService.SetShowOnDisabled(primaryControl, true);
            if (!enabled && !string.IsNullOrEmpty(disabledTip))
                primaryControl.ToolTip = disabledTip;
        }
    }

    private void UpdateDependencyGuards()
    {
        string upscalerVal = GetF10Value("upscaler");
        bool upscalerOff = string.Equals(upscalerVal, "off", StringComparison.OrdinalIgnoreCase);
        bool upscalerXess = string.Equals(upscalerVal, "xess", StringComparison.OrdinalIgnoreCase);
        string fgMode = GetF10Value("frame_generation");
        string fgBackend = GetF10Value("frame_generator");
        bool fgActive = !string.Equals(GetQuickFrameGenChoice(), "off", StringComparison.OrdinalIgnoreCase);
        bool fgIsFsr = !string.Equals(fgMode, "off", StringComparison.OrdinalIgnoreCase) &&
                       string.Equals(fgBackend, "fsr", StringComparison.OrdinalIgnoreCase);
        bool fgIsXess = string.Equals(fgBackend, "xess", StringComparison.OrdinalIgnoreCase);
        bool antiLag2On = string.Equals(GetF10Value("antilag2"), "on", StringComparison.OrdinalIgnoreCase);

        bool hdrChildEnabled = hdrEnabled;
        bool casChildEnabled = string.Equals(sharpenMode, "cas", StringComparison.OrdinalIgnoreCase);
        bool fsrVersionEnabled = (!upscalerOff && !upscalerXess) || fgIsFsr;
        bool upscalerQualityEnabled = !upscalerOff;
        bool psoWaitEnabled = !asyncCompile;
        bool antiLag2FgEnabled = fgActive && !fgIsXess && antiLag2On;

        // Play -> Quick Tuning guards
        ApplyFieldEnabledState(
            lblQuickFsrQuality,
            cmbQuickFsr,
            upscalerQualityEnabled,
            "Internal render resolution scale for the active upscaler (AMD FSR or Intel XeSS).",
            "Disabled because Upscaler Backend is set to Off.");

        ApplyFieldEnabledState(
            lblQuickFsrVersion,
            cmbQuickFsrVersion,
            fsrVersionEnabled,
            "Select AMD FSR 3.1 or FSR 4 (4.1.2) upscaling (enabled on RDNA 3 & RDNA 4).",
            "Disabled because Upscaler Backend is XeSS or Off (and Frame Generator is not FSR).");

        ApplyFieldEnabledState(
            lblQuickCasStrength,
            cmbQuickCasStrength,
            casChildEnabled,
            "CAS sharpening strength (0.0 to 1.0, default 0.5). Synced live with settings.ini (cas_sharpness).",
            "Disabled unless Sharpening Mode is set to CAS.");

        // Settings -> General / Picture / Frame Gen / All F10 guards
        ApplyRowEnabledState(rowSettingsHdrPaperWhite, cmbSettingsHdrPaperWhite, hdrChildEnabled, "Enable Native HDR10 to adjust HDR Paper White.");
        ApplyRowEnabledState(rowSettingsHdrPeakNits, cmbSettingsHdrPeakNits, hdrChildEnabled, "Enable Native HDR10 to adjust HDR Peak Brightness.");
        ApplyRowEnabledState(rowSettingsCasSharpness, sldSettingsCasSharpness, casChildEnabled, "Select CAS in Sharpening Mode to adjust CAS Sharpness.");
        ApplyRowEnabledState(rowSettingsFsrVersion, cmbSettingsFsrVersion, fsrVersionEnabled, "Disabled when Upscaler Backend is XeSS or Off (and Frame Generator is not FSR).");
        ApplyRowEnabledState(rowSettingsPsoWait, cmbSettingsPsoWait, psoWaitEnabled, "Disabled while Async Shader Compile is On (wait limit is bypassed).");
        ApplyRowEnabledState(rowSettingsAntiLag2Fg, chkSettingsAntiLag2Fg, antiLag2FgEnabled, "Requires Frame Generation On (non-XeSS) and AMD Anti-Lag 2 On.");

        UIElement f10Row;
        ComboBox f10Cb;
        if (f10Rows.TryGetValue("hdr_paper_white", out f10Row))
        {
            f10Combos.TryGetValue("hdr_paper_white", out f10Cb);
            ApplyRowEnabledState(f10Row, f10Cb, hdrChildEnabled, "Enable Native HDR10 to adjust HDR Paper White.");
        }
        if (f10Rows.TryGetValue("hdr_peak_nits", out f10Row))
        {
            f10Combos.TryGetValue("hdr_peak_nits", out f10Cb);
            ApplyRowEnabledState(f10Row, f10Cb, hdrChildEnabled, "Enable Native HDR10 to adjust HDR Peak Brightness.");
        }
        if (f10Rows.TryGetValue("cas_sharpness", out f10Row))
        {
            f10Combos.TryGetValue("cas_sharpness", out f10Cb);
            ApplyRowEnabledState(f10Row, f10Cb, casChildEnabled, "Select CAS in Sharpening Mode to adjust CAS Sharpness.");
        }
        if (f10Rows.TryGetValue("upscaler_mode", out f10Row))
        {
            f10Combos.TryGetValue("upscaler_mode", out f10Cb);
            ApplyRowEnabledState(f10Row, f10Cb, upscalerQualityEnabled, "Disabled because Upscaler Backend is set to Off.");
        }
    }

    // ==================== CORE ACTIONS ====================
    private void RefreshAll()
    {
        suppressSync = true;
        try
        {
            bool exeOk = !string.IsNullOrEmpty(gameExe) && File.Exists(gameExe);
            bool larpOk = File.Exists(System.IO.Path.Combine(baseDir, "bin", "larp.exe"));
            AgilitySdkCacheEntry agilityState = GetAgilitySdkStateNonBlocking();
            bool d3dOk = agilityState.Ok;
            bool d3dMismatch = agilityState.Mismatch;
            string d3dCheckLabel = agilityState.CheckLabel;
            bool shadersOk = HasFiles(System.IO.Path.Combine(baseDir, "bin", "shader-replace"), "*.dxil");
            bool xessSrOk = HasXeSsSrDll();
            bool xFgOk, xEllOk;
            bool xessFgOk = HasXeSsFgDlls(out xFgOk, out xEllOk);

            string fsrDetail;
            bool fsrReady;
            string fsrLabel = GetDetectedFsrLabel(out fsrReady, out fsrDetail);
            string upscalerChoice = GetF10Value("upscaler");
            bool isXessUpscaler = string.Equals(upscalerChoice, "xess", StringComparison.OrdinalIgnoreCase);
            bool isOffUpscaler = string.Equals(upscalerChoice, "off", StringComparison.OrdinalIgnoreCase);

            if (btnPlayPrimary != null)
            {
                if (startupDiscoveryPending)
                {
                    btnPlayPrimary.IsEnabled = false;
                    btnPlayPrimary.Content = "Detecting...";
                    btnPlayPrimary.ToolTip = "Detecting GPU hardware and game installation...";
                }
                else if (isLaunchingGame)
                {
                    btnPlayPrimary.IsEnabled = false;
                    btnPlayPrimary.Content = "Launching...";
                    btnPlayPrimary.ToolTip = "Launching GTA VI...";
                }
                else
                {
                    btnPlayPrimary.IsEnabled = true;
                    btnPlayPrimary.Content = exeOk ? "Play GTA VI" : "Select Game Folder";
                    btnPlayPrimary.ToolTip = exeOk
                        ? "Launch GTA VI via San AMD-Enhanced runtime"
                        : "Game folder not configured yet \u2014 click to open Setup";
                }
            }

            if (cardPlayPagefileBanner != null && lblPlayPagefileBannerText != null)
            {
                double physGb, commitGb, availCommitGb, pagefileGb;
                if (!pagefileBannerDismissed &&
                    TryQuerySystemCommit(out physGb, out commitGb, out availCommitGb, out pagefileGb) &&
                    IsLowPagefileOrCommit(physGb, availCommitGb, pagefileGb))
                {
                    lblPlayPagefileBannerText.Text = string.Format(
                        CultureInfo.InvariantCulture,
                        "Low commit/pagefile: {0:0.0} GB free commit, {1:0.0} GB pagefile ({2:0.0} GB RAM) \u2014 may cause OOM crashes.",
                        availCommitGb, pagefileGb, physGb);
                    lblPlayPagefileBannerText.ToolTip = string.Format(
                        CultureInfo.InvariantCulture,
                        "Physical RAM: {0:0.1} GB  |  Pagefile: {1:0.1} GB  |  Available Commit: {2:0.1} GB.\nRecommend >= 8 GB available commit (and >= 16 GB pagefile on <= 18 GB RAM systems).",
                        physGb, pagefileGb, availCommitGb);
                    cardPlayPagefileBanner.Visibility = Visibility.Visible;
                }
                else
                {
                    cardPlayPagefileBanner.Visibility = Visibility.Collapsed;
                }
            }

            if (pnlPlayStatusPills != null)
            {
                pnlPlayStatusPills.Children.Clear();

                string vramTag = detectedVramMb > 0
                    ? (" (" + (detectedVramMb >= 1024
                        ? (Math.Round(detectedVramMb / 1024.0, 1).ToString("0.#", CultureInfo.InvariantCulture) + " GB VRAM)")
                        : (detectedVramMb.ToString(CultureInfo.InvariantCulture) + " MB VRAM)")))
                    : "";
                pnlPlayStatusPills.Children.Add(MakeStatusPill(
                    GetShortGpuDisplayName(),
                    "BgPill", "BorderSub", "FgPrimary",
                    detectedGpuName + vramTag));

                string upscalerPillText = isOffUpscaler
                    ? "Upscaler Off"
                    : (isXessUpscaler
                        ? "Intel XeSS"
                        : (string.Equals(fsrVersion, "4", StringComparison.OrdinalIgnoreCase) ? "FSR 4"
                            : (string.Equals(fsrVersion, "3.1", StringComparison.OrdinalIgnoreCase) ? "FSR 3.1"
                                : (IsRdna4Gpu() && fsrReady && fsrLabel.IndexOf("FSR 4", StringComparison.OrdinalIgnoreCase) >= 0 ? "FSR 4" : "FSR 3.1"))));
                bool upscalerActiveReady = isXessUpscaler ? xessSrOk : fsrReady;
                string upscalerBg = isOffUpscaler ? "BgPill" : (upscalerActiveReady ? "OkSoft" : "WarnSoft");
                string upscalerFg = isOffUpscaler ? "FgMuted" : (upscalerActiveReady ? "OkGreen" : "WarnAmber");
                string upscalerBr = isOffUpscaler ? "BorderSub" : (upscalerActiveReady ? "OkGreen" : "WarnAmber");
                string upscalerTip = isXessUpscaler
                    ? (xessSrOk
                        ? "Intel XeSS 3.0.2 Super Resolution ready (bin\\xess\\libxess.dll)."
                        : "Intel XeSS Super Resolution selected, but bin\\xess\\libxess.dll is missing.")
                    : fsrDetail;
                pnlPlayStatusPills.Children.Add(MakeStatusPill(upscalerPillText, upscalerBg, upscalerBr, upscalerFg, upscalerTip));

                string rebarPrefix = (IsAmdGpu() || detectedVendorId == 0) ? "SAM" : "ReBAR";
                string rebarPillText = detectedReBarState == "on"
                    ? (rebarPrefix + ": Enabled")
                    : (detectedReBarState == "off" ? (rebarPrefix + ": Disabled") : (rebarPrefix + ": Unverified"));
                string rebarBg = detectedReBarState == "on" ? "OkSoft" : (detectedReBarState == "off" ? "WarnSoft" : "BgPill");
                string rebarBr = detectedReBarState == "on" ? "OkGreen" : (detectedReBarState == "off" ? "WarnAmber" : "BorderSub");
                string rebarFg = detectedReBarState == "on" ? "OkGreen" : (detectedReBarState == "off" ? "WarnAmber" : "FgMuted");
                pnlPlayStatusPills.Children.Add(MakeStatusPill(rebarPillText, rebarBg, rebarBr, rebarFg, detectedReBarStatus));

                if (IsRdna2Gpu())
                {
                    pnlPlayStatusPills.Children.Add(MakeStatusPill(
                        "RDNA 2 Safe Mode",
                        "WarnSoft", "WarnAmber", "WarnAmber",
                        "Active automatically for RX 6000 (RDNA 2): uses FSR 3.1 and safe shader compiler mode for stability."));
                }
                else if (IsRdna3Gpu())
                {
                    pnlPlayStatusPills.Children.Add(MakeStatusPill(
                        "RDNA 3 Safe FSR",
                        "BgPill", "BorderSub", "FgSecondary",
                        "Active automatically for RX 7000 (RDNA 3): defaults upscaler and frame generation to FSR 3.1."));
                }

                if (IsIntelGpu())
                {
                    pnlPlayStatusPills.Children.Add(MakeStatusPill(
                        "Intel Arc Safe",
                        "WarnSoft", "WarnAmber", "WarnAmber",
                        "Active automatically for Intel GPUs: disables native Wave32 to prevent shader register spilling."));
                }

                bool vramGovActive = string.Equals(dynamicVram, "On", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(dynamicVram, "Auto", StringComparison.OrdinalIgnoreCase) && detectedVramMb > 0 && detectedVramMb <= 10752);
                if (vramGovActive)
                {
                    string vramTip = string.Equals(dynamicVram, "On", StringComparison.OrdinalIgnoreCase)
                        ? "Dynamic VRAM Governor is forced On."
                        : "Auto VRAM Governor will engage automatically because detected VRAM is <=10.5 GiB.";
                    pnlPlayStatusPills.Children.Add(MakeStatusPill(
                        "Auto VRAM Governor",
                        "OkSoft", "OkGreen", "OkGreen",
                        vramTip));
                }
            }

            if (cardPlayUpdateBanner != null)
            {
                bool hasUpd = !string.IsNullOrEmpty(pendingUpdateUrl);
                cardPlayUpdateBanner.Visibility = hasUpd ? Visibility.Visible : Visibility.Collapsed;
                if (hasUpd && lblPlayUpdateBannerText != null && !string.IsNullOrEmpty(pendingUpdateVersion))
                    lblPlayUpdateBannerText.Text = "San AMD-Enhanced v" + pendingUpdateVersion + " is available.";
            }

            bool ready = exeOk && larpOk && d3dOk && shadersOk;
            if (dotSidebarStatus != null)
                dotSidebarStatus.SetResourceReference(Border.BackgroundProperty, ready ? "OkGreen" : "WarnAmber");
            if (lblSidebarStatus != null)
                lblSidebarStatus.Text = ready ? "Ready to Play" : "Setup Needed";

            for (int i = 0; i < playConsoleBtns.Count; i++)
            {
                bool active = ((string)playConsoleBtns[i].Tag == consoleMode);
                playConsoleBtns[i].SetResourceReference(Button.BackgroundProperty, active ? "Accent" : "BgInput");
                playConsoleBtns[i].SetResourceReference(Button.ForegroundProperty, active ? "AccentFg" : "FgPrimary");
                playConsoleBtns[i].SetResourceReference(Button.BorderBrushProperty, active ? "Accent" : "BorderSub");
            }

            for (int i = 0; i < playRtBtns.Count; i++)
            {
                bool active = (((string)playRtBtns[i].Tag == "1") == hwRt);
                playRtBtns[i].SetResourceReference(Button.BackgroundProperty, active ? "Accent" : "BgInput");
                playRtBtns[i].SetResourceReference(Button.ForegroundProperty, active ? "AccentFg" : "FgPrimary");
                playRtBtns[i].SetResourceReference(Button.BorderBrushProperty, active ? "Accent" : "BorderSub");
            }

            string curResolution = GetF10Value("resolution");
            PopulateComboChoices(cmbQuickRes, BuildResolutionChoices(curResolution), curResolution);
            string customFieldText = string.Equals(curResolution, "default", StringComparison.OrdinalIgnoreCase) ? "" : curResolution;
            if (txtSettingsCustomRes != null && !txtSettingsCustomRes.IsKeyboardFocusWithin)
                txtSettingsCustomRes.Text = customFieldText;
            RefreshDynamicFsrCombos();
            SelectComboValue(cmbQuickFsrVersion, string.IsNullOrEmpty(fsrVersion) ? "auto" : fsrVersion);
            bool rdna4Win11Ok = IsRdna4FeatureSupported();
            if (cbiQuickFsr4Fg != null)
                cbiQuickFsr4Fg.IsEnabled = rdna4Win11Ok;
            if (lblQuickFgWarn != null)
                lblQuickFgWarn.Visibility = rdna4Win11Ok ? Visibility.Collapsed : Visibility.Visible;
            if (!rdna4Win11Ok && string.Equals(fsrFgVersion, "4.0", StringComparison.OrdinalIgnoreCase))
            {
                fsrFgVersion = "3.1";
                SaveLauncherConfig();
            }
            string quickFgChoice = GetQuickFrameGenChoice();
            SelectComboValue(cmbQuickFrameGen, quickFgChoice);
            if (cmbQuickSharpen != null)
                SelectComboValue(cmbQuickSharpen, string.IsNullOrEmpty(sharpenMode) ? "auto" : sharpenMode);
            if (cmbQuickCasStrength != null)
            {
                string casStr = CasSharpnessToIni(casSharpness);
                if (string.Equals(casStr, "default", StringComparison.OrdinalIgnoreCase)) casStr = "0.5";
                SelectComboValue(cmbQuickCasStrength, casStr);
            }
            if (cardPlayXessNotice != null && lblPlayXessNoticeText != null)
            {
                bool needXessSr = isXessUpscaler && !xessSrOk;
                bool needXessFg = string.Equals(quickFgChoice, "xess", StringComparison.OrdinalIgnoreCase) && !xessFgOk;
                if (needXessSr || needXessFg)
                {
                    lblPlayXessNoticeText.Text = BuildMissingXessNotice(isXessUpscaler, string.Equals(quickFgChoice, "xess", StringComparison.OrdinalIgnoreCase), xessSrOk, xFgOk, xEllOk);
                    if (btnPlayDownloadXess != null)
                    {
                        bool busy = IsDllBusy();
                        btnPlayDownloadXess.IsEnabled = !busy;
                        btnPlayDownloadXess.Content = busy ? "Downloading..." : "Download XeSS";
                    }
                    cardPlayXessNotice.Visibility = Visibility.Visible;
                }
                else
                {
                    cardPlayXessNotice.Visibility = Visibility.Collapsed;
                }
            }
            SelectComboValue(cmbQuickFps, fpsCap);
            SelectComboValue(cmbSetupThreads, preloadThreads);

            if (btnPlayPreset != null)
                btnPlayPreset.IsEnabled = !startupDiscoveryPending;
            if (btnSettingsPreset != null)
                btnSettingsPreset.IsEnabled = !startupDiscoveryPending;
            if (btnResetAdv != null)
                btnResetAdv.IsEnabled = !startupDiscoveryPending;
            if (btnPlayWarmup != null)
            {
                btnPlayWarmup.IsEnabled = !startupDiscoveryPending;
                btnPlayWarmup.Content = warmupRunning ? "Cancel Warmup" : "Shader Warmup";
            }
            if (btnSetupWarmup != null)
            {
                btnSetupWarmup.IsEnabled = !startupDiscoveryPending;
                btnSetupWarmup.Content = warmupRunning ? "Cancel Warmup" : "Warm Up Shaders & Pipelines";
            }

            foreach (KeyValuePair<string, ComboBox> kv in f10Combos)
            {
                if (kv.Key == "resolution")
                    PopulateComboChoices(kv.Value, BuildResolutionChoices(curResolution), curResolution);
                else if (kv.Key != "upscaler_mode")
                    SelectComboValue(kv.Value, GetF10Value(kv.Key));
            }
            if (chkWeatherFix != null)
                chkWeatherFix.IsChecked = string.Equals(GetF10Value("weather_fix"), "on", StringComparison.OrdinalIgnoreCase);

            string resShow = GetF10Value("resolution");
            int outW, outH;
            GetEffectiveOutputResolution(out outW, out outH);
            string fsrRaw = GetF10Value("upscaler_mode");
            string fsrDisplay = isOffUpscaler
                ? "Upscaler Off"
                : ((isXessUpscaler ? "XeSS" : fsrLabel) + ": " + FormatFsrChoiceLabel(fsrRaw, outW, outH));
            string fpsShow = (fpsCap == "Default (F10)") ? ("F10 (" + GetF10Value("frame_rate") + ")") : (fpsCap + " FPS");
            if (lblPlaySummary != null)
            {
                string summaryLine = GetConsoleProfileDisplayName(consoleMode)
                    + "  \u2022  " + fpsShow
                    + "  \u2022  " + (resShow == "default" ? ("Auto (" + outW + "x" + outH + ")") : resShow)
                    + "  \u2022  " + fsrDisplay
                    + "  \u2022  " + ((hwRt || string.Equals(consoleMode, "ps5-pro", StringComparison.OrdinalIgnoreCase)) ? "RT On" : "RT Off")
                    + "  \u2022  Even Frame Pacing: " + (evenPacing ? "On" : "Off");
                lblPlaySummary.Text = summaryLine;
                lblPlaySummary.ToolTip = summaryLine;
            }

            if (cmbSettingsGraphicsProfile != null)
                SelectComboValue(cmbSettingsGraphicsProfile, consoleMode);
            if (chkSettingsHwRt != null)
                chkSettingsHwRt.IsChecked = hwRt;
            if (cmbSettingsFsrVersion != null)
                SelectComboValue(cmbSettingsFsrVersion, string.IsNullOrEmpty(fsrVersion) ? "auto" : fsrVersion);
            if (cmbSettingsPsoWait != null)
                SelectComboValue(cmbSettingsPsoWait, psoWait);
            if (sldSettingsCasSharpness != null)
            {
                double snappedCas = Math.Round(casSharpness, 1, MidpointRounding.AwayFromZero);
                if (Math.Abs(sldSettingsCasSharpness.Value - snappedCas) > 0.001)
                    sldSettingsCasSharpness.Value = snappedCas;
            }

            UpdateDependencyGuards();

            if (cmbSetupAdapter != null)
                PopulateComboChoices(cmbSetupAdapter, BuildAdapterChoices(), selectedAdapter);

            UpdateCacheLabels();

            if (txtGameDir != null && txtGameDir.Text != gameDir)
                txtGameDir.Text = gameDir;

            if (lblResolvedExe != null)
            {
                if (exeOk)
                {
                    lblResolvedExe.Text = "Detected executable: " + gameExe;
                    lblResolvedExe.SetResourceReference(TextBlock.ForegroundProperty, "OkGreen");
                }
                else
                {
                    lblResolvedExe.Text = "No game_scarlett_master.exe found yet. Click Select Folder and pick your unpacked game folder.";
                    lblResolvedExe.SetResourceReference(TextBlock.ForegroundProperty, "WarnAmber");
                }
            }

            if (pnlChecks != null)
            {
                pnlChecks.Children.Clear();
                AddCheckRow("Title executable (game_scarlett_master.exe)", exeOk, true);
                AddCheckRow("Runtime executable (bin\\larp.exe)", larpOk, true);
                AddCheckRow(d3dCheckLabel, d3dOk, true, d3dMismatch ? "[MISMATCH]" : null);
                AddCheckRow("Optimized HLSL Shaders (bin\\shader-replace\\*.dxil)", shadersOk, true);
                AddInfoRow(
                    detectedReBarState == "on" ? "[OK]" : (detectedReBarState == "off" ? "[TIP]" : "[INFO]"),
                    detectedReBarStatus,
                    detectedReBarState == "on" ? "OkGreen" : (detectedReBarState == "off" ? "WarnAmber" : "FgMuted"));
            }

            RefreshManagedDllRowsUi(agilityState);

            if (btnDownloadDlls != null)
                btnDownloadDlls.IsEnabled = !IsDllBusy();

            if (d3dMismatch && !d3dAutoRepairAttempted && !IsDllBusy())
            {
                d3dAutoRepairAttempted = true;
                Dispatcher.BeginInvoke(new Action(delegate { StartMissingDllDownload(); }));
            }

            if (chkAutoUpdates != null)
                chkAutoUpdates.IsChecked = autoCheckUpdates;
            if (chkPlayViseMenu != null)
                chkPlayViseMenu.IsChecked = viseModMenu;
            if (chkPlaySpotifyRadio != null)
                chkPlaySpotifyRadio.IsChecked = spotifyRadio;
            if (chkPlaySkipIntro != null)
                chkPlaySkipIntro.IsChecked = skipIntro;
            if (chkSettingsSkipIntro != null)
                chkSettingsSkipIntro.IsChecked = skipIntro;
            if (cmbSettingsTheme != null)
                SelectComboValue(cmbSettingsTheme, themeMode);
            if (btnThemeToggle != null)
                btnThemeToggle.Content = GetThemeButtonLabel();
            if (btnCheckUpdate != null)
                btnCheckUpdate.IsEnabled = !updateCheckRunning && !updateInstallRunning;
            if (btnInstallUpdate != null)
                btnInstallUpdate.IsEnabled = !updateInstallRunning && !string.IsNullOrEmpty(pendingUpdateUrl);
            if (badgeSidebarUpdate != null)
                badgeSidebarUpdate.Visibility = !string.IsNullOrEmpty(pendingUpdateUrl) ? Visibility.Visible : Visibility.Collapsed;
            if (lblSidebarUpdateText != null && !string.IsNullOrEmpty(pendingUpdateVersion))
                lblSidebarUpdateText.Text = "Update available: v" + pendingUpdateVersion;

            if (btnSetupRecheck != null)
                btnSetupRecheck.IsEnabled = !setupRecheckRunning;
            if (btnSetupClearCache != null)
                btnSetupClearCache.IsEnabled = !cacheClearRunning;

            UpdateSaveStatusLabels();
        }
        finally
        {
            suppressSync = false;
        }
    }

    private void UpdateSaveStatusLabels()
    {
        if (lblSaveStatus != null)
        {
            if (!saveScanCompleted && saveScanRunning)
            {
                lblSaveStatus.Text = "Scanning active save slot...";
                lblSaveStatus.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
            }
            else if (cachedHasSaves || cachedHasStorage)
            {
                string partDesc = (cachedHasSaves && cachedHasStorage)
                    ? "saves + storage ready"
                    : (cachedHasSaves ? "saves ready (no storage yet)" : "storage ready (no saves yet)");
                string timePart = cachedSaveLatestTime > DateTime.MinValue
                    ? (" (updated " + cachedSaveLatestTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ")")
                    : "";
                lblSaveStatus.Text = "Active slot: " + partDesc + timePart;
                lblSaveStatus.SetResourceReference(TextBlock.ForegroundProperty, "OkGreen");
            }
            else
            {
                lblSaveStatus.Text = "No local save yet \u2014 import existing saves or launch to start fresh.";
                lblSaveStatus.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
            }
        }

        if (lblBackupCount != null)
        {
            if (cachedBackupCount > 0 && !string.IsNullOrEmpty(cachedLatestBackupName))
                lblBackupCount.Text = "Safety backups stored: " + cachedBackupCount + " (latest: " + cachedLatestBackupName + ")";
            else
                lblBackupCount.Text = "Safety backups stored: " + cachedBackupCount;
        }
    }

    private void TriggerSaveStatusScan()
    {
        if (saveScanRunning) return;
        saveScanRunning = true;
        string saveRoot = System.IO.Path.Combine(baseDir, "data", "7952987A");
        string savesDir = System.IO.Path.Combine(saveRoot, "saves");
        string storageDir = System.IO.Path.Combine(saveRoot, "storage");
        string bkDir = System.IO.Path.Combine(baseDir, "data", "backups");

        Task.Run(delegate
        {
            bool hasSaves = Directory.Exists(savesDir);
            bool hasStorage = Directory.Exists(storageDir);
            DateTime mod = DateTime.MinValue;
            if (hasSaves) mod = GetLatestWriteTime(savesDir);
            if (hasStorage)
            {
                DateTime stMod = GetLatestWriteTime(storageDir);
                if (stMod > mod) mod = stMod;
            }
            string[] bkDirs = SafeGetDirectories(bkDir);
            Array.Sort(bkDirs, StringComparer.OrdinalIgnoreCase);
            int bkCount = bkDirs.Length;
            string latestBk = bkCount > 0 ? System.IO.Path.GetFileName(bkDirs[bkCount - 1]) : "";

            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    cachedHasSaves = hasSaves;
                    cachedHasStorage = hasStorage;
                    cachedSaveLatestTime = mod;
                    cachedBackupCount = bkCount;
                    cachedLatestBackupName = latestBk;
                    saveScanCompleted = true;
                    saveScanRunning = false;
                    if (!windowClosing)
                        UpdateSaveStatusLabels();
                }));
            }
            catch
            {
                saveScanRunning = false;
            }
        });
    }

    private void StartSetupRecheckAsync()
    {
        if (setupRecheckRunning) return;
        setupRecheckRunning = true;
        if (btnSetupRecheck != null) btnSetupRecheck.IsEnabled = false;
        SetStatusText(lblSetupFeedback, "Re-checking GPU, runtime DLLs, and game installation...", "FgMuted");

        string curAdapter = selectedAdapter;
        string curExe = gameExe;
        string curDir = gameDir;
        string appBase = baseDir;
        InvalidateAgilitySdkCache();

        Task.Run(delegate
        {
            GpuProbeSnapshot gpu = ProbeGpuHardware(curAdapter);
            string foundExe, foundDir;
            bool saveNeeded;
            ProbeGameExe(curExe, curDir, appBase, out foundExe, out foundDir, out saveNeeded);
            GetOrComputeAgilitySdkState();
            ComputeLarpCacheStamp();

            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    setupRecheckRunning = false;
                    if (windowClosing) return;
                    ApplyGpuProbeSnapshot(gpu);
                    if (string.IsNullOrEmpty(gameExe) || !File.Exists(gameExe))
                    {
                        gameExe = foundExe;
                        gameDir = foundDir;
                        if (saveNeeded)
                            SaveLauncherConfig();
                    }
                    TriggerCacheSizeScan();
                    TriggerSaveStatusScan();
                    RefreshAll();
                    SetStatusText(lblSetupFeedback, "Runtime health check updated.", "FgMuted");
                }));
            }
            catch
            {
                setupRecheckRunning = false;
            }
        });
    }

    private void ApplyRecommendedPreset()
    {
        if (startupDiscoveryPending) return;
        bool vramKnown = (detectedVramMb > 0);
        bool vram8Gb = (vramKnown && detectedVramMb <= 9216);
        bool vram10To12Gb = (vramKnown && detectedVramMb > 9216 && detectedVramMb <= 13312);
        bool vram16Gb = (vramKnown && detectedVramMb > 13312 && detectedVramMb <= 20480);
        bool vram24Plus = (vramKnown && detectedVramMb > 20480);
        bool modernGpu = IsRdna4Gpu() || IsRdna3Gpu() || IsRdna2Gpu() || IsNvidiaGpu() || IsIntelGpu();
        bool lowCores = (detectedPhysicalCores <= 6);

        string archTag = GetGpuArchitectureTag();
        string tierLabel;
        string targetRes;
        string targetFsrMode = "quality";

        if (vram8Gb)
        {
            tierLabel = archTag + " (8 GB Safe)";
            consoleMode = "series-s";
            hwRt = false;
            targetRes = "1920x1080";
            targetFsrMode = "balanced";
            streamBudget = "2000";
            dynamicVram = "On";
        }
        else if (vram10To12Gb)
        {
            tierLabel = archTag + " (10\u201312 GB Balanced)";
            consoleMode = "series-s";
            hwRt = false;
            targetRes = modernGpu ? "2560x1440" : "1920x1080";
            targetFsrMode = "quality";
            streamBudget = "2500";
            dynamicVram = "Auto";
        }
        else if (vram16Gb)
        {
            tierLabel = archTag + " (16 GB High)";
            consoleMode = modernGpu ? "series-x" : "series-s";
            hwRt = modernGpu;
            targetRes = IsRdna4Gpu() ? "3840x2160" : (modernGpu ? "2560x1440" : "1920x1080");
            targetFsrMode = "quality";
            streamBudget = "Auto";
            dynamicVram = "Auto";
        }
        else if (vram24Plus)
        {
            tierLabel = archTag + " (24 GB+ Ultra)";
            consoleMode = modernGpu ? "series-x" : "series-s";
            hwRt = modernGpu;
            targetRes = modernGpu ? "3840x2160" : "2560x1440";
            targetFsrMode = "quality";
            streamBudget = "Auto";
            dynamicVram = "Auto";
        }
        else
        {
            tierLabel = archTag + " (Safe)";
            consoleMode = "series-s";
            hwRt = false;
            targetRes = "1920x1080";
            targetFsrMode = "quality";
            streamBudget = "Auto";
            dynamicVram = "Auto";
        }

        // Clean, safe runtime defaults (never enable DRED, Anti-Lag 2 FG, or debug/diagnostic overrides)
        fpsCap = "60";
        psoWait = "0";
        evenPacing = true;
        asyncCompile = true;
        holdAll = true;
        skipEmpty = true;
        bvhFences = "Auto";
        preloadThreads = lowCores ? "low" : ((IsRdna2Gpu() || vram8Gb) ? "medium" : "Auto");
        fsrVersion = "auto";
        fsrFgVersion = "auto";
        dredEnabled = false;
        antiLag2Fg = false;
        disableWatchdog = false;
        silentAdvisor = false;
        anisotropyLevel = "Auto";
        sharpenMode = "auto";
        casSharpness = 0.5;
        lightingFilter = true;
        interiorPeakLimiter = true;
        ultrawideSplit8 = "Auto";
        recordLean = true;
        cpuProfile = "Auto";
        audioLeadMs = "100";
        frameSpinMarginUs = "1500";
        gpuUploadHeaps = "Auto";
        cardGiveBack = "Auto";
        streamThirdLive = "Auto";
        directReads = "Auto";

        // Preserve user preferences: skipIntro, hdrEnabled, weather_fix, depthOfField, ultimatePack, viceCityPack, themeMode are NEVER touched.
        ClearPs5ProUntestedOverrides();
        upscalerUltraQuality = false;
        f10Values["resolution"] = targetRes;
        f10Values["upscaler"] = "fsr";
        f10Values["upscaler_mode"] = targetFsrMode;
        f10Values["taa"] = "default";
        f10Values["volumetrics_raymarch_resolution_unclamped"] = "off";
        f10Values["vrs_enabled"] = "on";
        f10Values["lod_scale"] = "1";
        f10Values["frame_generation"] = "off";
        f10Values["frame_generator"] = "default";
        f10Values["antilag2"] = "off";
        f10Values.Remove("anisotropy");
        f10Values.Remove("sharpen_mode");
        f10Values.Remove("cas_sharpness");
        f10Values.Remove("lighting_filter");
        f10Values.Remove("interior_fix");

        SaveLauncherConfig();
        SaveSettingsIni();
        if (activeTab == "Settings")
            ShowSettingsCategory(activeSettingsGroup);
        RefreshAll();

        string budgetNote = streamBudget == "Auto" ? "Auto VRAM/Stream" : (streamBudget + " MB Stream");
        string summary = "Applied " + tierLabel + " preset: "
            + GetConsoleProfileDisplayName(consoleMode)
            + ", 60 FPS, " + targetRes + " FSR " + (targetFsrMode == "balanced" ? "Balanced" : "Quality")
            + ", " + (hwRt ? "RT On" : "RT Off")
            + ", " + budgetNote
            + (lowCores ? ", Low Compile Threads (<=6 cores)." : ".");
        SetStatusText(lblPlayFeedback, summary, "OkGreen");
    }

    private void ResetAdvancedToRecommended()
    {
        if (startupDiscoveryPending) return;
        bool vram8Gb = (detectedVramMb > 0 && detectedVramMb <= 9216);
        bool vram10To12Gb = (detectedVramMb > 9216 && detectedVramMb <= 13312);
        bool lowCores = (detectedPhysicalCores <= 6);

        bool isRdna2 = IsRdna2Gpu();
        dynamicVram = vram8Gb ? "On" : "Auto";
        streamBudget = vram8Gb ? "2000" : (vram10To12Gb ? "2500" : "Auto");
        preloadThreads = lowCores ? "low" : ((isRdna2 || vram8Gb) ? "medium" : "Auto");
        psoWait = "0";
        holdAll = true;
        asyncCompile = true;
        skipEmpty = true;
        bvhFences = "Auto";
        perfOverlay = false;
        antiLag2Fg = false;
        dredEnabled = false;
        disableWatchdog = false;
        silentAdvisor = false;
        anisotropyLevel = "Auto";
        sharpenMode = "auto";
        casSharpness = 0.5;
        lightingFilter = true;
        interiorPeakLimiter = true;
        ultrawideSplit8 = "Auto";
        recordLean = true;
        cpuProfile = "Auto";
        audioLeadMs = "100";
        frameSpinMarginUs = "1500";
        gpuUploadHeaps = "Auto";
        cardGiveBack = "Auto";
        streamThirdLive = "Auto";
        directReads = "Auto";
        f10Values.Remove("anisotropy");
        f10Values.Remove("sharpen_mode");
        f10Values.Remove("cas_sharpness");
        f10Values.Remove("lighting_filter");
        f10Values.Remove("interior_fix");

        SaveLauncherConfig();
        SaveSettingsIni();
        if (activeTab == "Settings")
            ShowSettingsCategory(activeSettingsGroup);
        RefreshAll();
        SetStatusText(lblPlayFeedback, "Advanced engine tuning reset to hardware-aware recommended defaults.", "OkGreen");
    }

    // ==================== MANAGED DLLS & AUTO-DOWNLOAD ====================
    private bool IsDllBusy()
    {
        return dllDownloadRunning || dllDeleteRunning || xessDownloadRunning;
    }

    private string GetManagedDllPrimaryPath(ManagedDllSpec spec)
    {
        return GetManagedDllPrimaryPath(baseDir, spec);
    }

    private static string GetManagedDllPrimaryPath(string rootDir, ManagedDllSpec spec)
    {
        string binDir = System.IO.Path.Combine(rootDir, "bin");
        if (string.IsNullOrEmpty(spec.SubDir))
            return System.IO.Path.Combine(binDir, spec.FileName);
        return System.IO.Path.Combine(binDir, spec.SubDir, spec.FileName);
    }

    private string GetManagedDllDisplayRelPath(ManagedDllSpec spec)
    {
        if (string.IsNullOrEmpty(spec.SubDir))
            return "bin\\" + spec.FileName;
        return "bin\\" + spec.SubDir + "\\" + spec.FileName;
    }

    private bool TryGetExistingManagedDllPath(ManagedDllSpec spec, out string existingPath)
    {
        string primary = GetManagedDllPrimaryPath(spec);
        if (File.Exists(primary))
        {
            existingPath = primary;
            return true;
        }
        if (spec.Group == ManagedDllGroup.XeSs)
        {
            string alt = System.IO.Path.Combine(baseDir, "bin", spec.FileName);
            if (File.Exists(alt))
            {
                existingPath = alt;
                return true;
            }
        }
        existingPath = primary;
        return false;
    }

    private static string FormatBytesShort(long bytes)
    {
        if (bytes >= 1024L * 1024L)
            return (bytes / (1024.0 * 1024.0)).ToString("0.0", CultureInfo.InvariantCulture) + " MB";
        if (bytes >= 1024L)
            return Math.Max(1L, bytes / 1024L).ToString(CultureInfo.InvariantCulture) + " KB";
        return bytes.ToString(CultureInfo.InvariantCulture) + " B";
    }

    private void BuildManagedDllRows()
    {
        if (pnlManagedDlls == null) return;
        pnlManagedDlls.Children.Clear();
        managedDllRows.Clear();

        for (int i = 0; i < ManagedDllSpecs.Length; i++)
        {
            ManagedDllSpec spec = ManagedDllSpecs[i];
            bool isLast = (i == ManagedDllSpecs.Length - 1);

            Border rowBorder = new Border
            {
                BorderThickness = new Thickness(0, 0, 0, isLast ? 0 : 1),
                Padding = new Thickness(0, 8, 0, 8)
            };
            rowBorder.SetResourceReference(Border.BorderBrushProperty, "BorderSub");

            Grid rowGrid = new Grid();
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            StackPanel infoCol = new StackPanel
            {
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0)
            };
            TextBlock lblTitle = new TextBlock
            {
                Text = spec.FileName + " \u2014 " + spec.RoleLabel,
                FontSize = 12.5,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap
            };
            lblTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
            infoCol.Children.Add(lblTitle);

            TextBlock lblPath = new TextBlock
            {
                Text = GetManagedDllDisplayRelPath(spec),
                FontSize = 11,
                Margin = new Thickness(0, 1, 0, 0)
            };
            lblPath.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
            infoCol.Children.Add(lblPath);

            Grid.SetColumn(infoCol, 0);
            rowGrid.Children.Add(infoCol);

            Border statusPill = new Border
            {
                CornerRadius = new CornerRadius(10),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(9, 3, 9, 3),
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            };
            TextBlock statusText = new TextBlock
            {
                Text = "Missing",
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold
            };
            statusPill.Child = statusText;
            Grid.SetColumn(statusPill, 1);
            rowGrid.Children.Add(statusPill);

            ManagedDllSpec capturedSpec = spec;

            Button btnDl = MakeButton("Download", "BgInput", "FgPrimary", 84, 28, 11.5, true);
            btnDl.Margin = new Thickness(0, 0, 6, 0);
            btnDl.VerticalAlignment = VerticalAlignment.Center;
            btnDl.ToolTip = "Download and install " + spec.FileName + " into " + GetManagedDllDisplayRelPath(spec);
            btnDl.Click += delegate { StartSingleDllDownload(capturedSpec); };
            Grid.SetColumn(btnDl, 2);
            rowGrid.Children.Add(btnDl);

            Button btnDel = MakeButton("Delete", "BgInput", "FgPrimary", 68, 28, 11.5, false);
            btnDel.VerticalAlignment = VerticalAlignment.Center;
            btnDel.ToolTip = "Remove " + spec.FileName + " from disk";
            btnDel.Click += delegate { DeleteManagedDll(capturedSpec); };
            Grid.SetColumn(btnDel, 3);
            rowGrid.Children.Add(btnDel);

            rowBorder.Child = rowGrid;
            pnlManagedDlls.Children.Add(rowBorder);

            managedDllRows.Add(new ManagedDllRowUi
            {
                Spec = spec,
                StatusPill = statusPill,
                StatusPillText = statusText,
                DownloadButton = btnDl,
                DeleteButton = btnDel
            });
        }
    }

    private void UpdateManagedDllCollapseState(bool allInstalled)
    {
        if (barManagedDllSummary == null || pnlManagedDllExpandBody == null) return;

        bool forceExpand = !allInstalled || IsDllBusy();
        if (forceExpand)
        {
            barManagedDllSummary.Visibility = Visibility.Collapsed;
            pnlManagedDllExpandBody.Visibility = Visibility.Visible;
            pnlManagedDllExpandBody.Margin = new Thickness(0);
            if (lblManagedDllsHeader != null)
                lblManagedDllsHeader.Visibility = Visibility.Visible;
        }
        else
        {
            barManagedDllSummary.Visibility = Visibility.Visible;
            if (lblManagedDllSummary != null)
            {
                lblManagedDllSummary.Text = managedDllsUserExpanded
                    ? "All Runtime DLLs Installed  \u2022  Hide DLLs \u25B4"
                    : "All Runtime DLLs Installed  \u2022  Manage DLLs \u25BE";
            }
            pnlManagedDllExpandBody.Visibility = managedDllsUserExpanded ? Visibility.Visible : Visibility.Collapsed;
            pnlManagedDllExpandBody.Margin = managedDllsUserExpanded ? new Thickness(0, 10, 0, 0) : new Thickness(0);
            if (lblManagedDllsHeader != null)
                lblManagedDllsHeader.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshManagedDllRowsUi(AgilitySdkCacheEntry agilityState)
    {
        if (managedDllRows.Count == 0) return;

        bool busy = IsDllBusy();
        bool allInstalled = true;
        for (int i = 0; i < managedDllRows.Count; i++)
        {
            ManagedDllRowUi row = managedDllRows[i];
            ManagedDllSpec spec = row.Spec;
            string existingPath;
            bool exists = TryGetExistingManagedDllPath(spec, out existingPath);
            bool agilityMismatch = false;
            if (exists && spec.Group == ManagedDllGroup.AgilitySdk && agilityState != null)
            {
                if (string.Equals(spec.FileName, "D3D12Core.dll", StringComparison.OrdinalIgnoreCase))
                    agilityMismatch = !agilityState.CoreOk;
                else if (string.Equals(spec.FileName, "d3d12SDKLayers.dll", StringComparison.OrdinalIgnoreCase))
                    agilityMismatch = !agilityState.LayersOk;
            }
            if (!exists || agilityMismatch)
                allInstalled = false;

            string sizeText = "";
            if (exists)
            {
                try
                {
                    FileInfo fi = new FileInfo(existingPath);
                    if (fi.Exists)
                        sizeText = FormatBytesShort(fi.Length);
                }
                catch { }
            }

            if (exists && !agilityMismatch)
            {
                row.StatusPillText.Text = string.IsNullOrEmpty(sizeText) ? "Installed" : ("Installed (" + sizeText + ")");
                row.StatusPill.SetResourceReference(Border.BackgroundProperty, "OkSoft");
                row.StatusPill.SetResourceReference(Border.BorderBrushProperty, "OkGreen");
                row.StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, "OkGreen");
                row.StatusPill.ToolTip = "Installed at " + existingPath;
            }
            else if (exists && agilityMismatch)
            {
                row.StatusPillText.Text = string.IsNullOrEmpty(sizeText) ? "Mismatch" : ("Mismatch (" + sizeText + ")");
                row.StatusPill.SetResourceReference(Border.BackgroundProperty, "WarnSoft");
                row.StatusPill.SetResourceReference(Border.BorderBrushProperty, "WarnAmber");
                row.StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, "WarnAmber");
                row.StatusPill.ToolTip = (agilityState != null && !string.IsNullOrEmpty(agilityState.CheckLabel))
                    ? agilityState.CheckLabel
                    : "Version or architecture mismatch detected.";
            }
            else
            {
                row.StatusPillText.Text = "Missing";
                row.StatusPill.SetResourceReference(Border.BackgroundProperty, spec.RequiredForLaunch ? "WarnSoft" : "BgPill");
                row.StatusPill.SetResourceReference(Border.BorderBrushProperty, spec.RequiredForLaunch ? "WarnAmber" : "BorderSub");
                row.StatusPillText.SetResourceReference(TextBlock.ForegroundProperty, spec.RequiredForLaunch ? "WarnAmber" : "FgMuted");
                row.StatusPill.ToolTip = GetManagedDllDisplayRelPath(spec) + " is not installed.";
            }

            row.DownloadButton.IsEnabled = !busy;
            row.DeleteButton.IsEnabled = !busy && exists;
        }
        UpdateManagedDllCollapseState(allInstalled);
    }

    private List<ManagedDllSpec> GetMissingOrMismatchedDllSpecs()
    {
        AgilitySdkCacheEntry agilityState = GetOrComputeAgilitySdkState();
        List<ManagedDllSpec> missing = new List<ManagedDllSpec>();
        for (int i = 0; i < ManagedDllSpecs.Length; i++)
        {
            ManagedDllSpec spec = ManagedDllSpecs[i];
            string existingPath;
            bool exists = TryGetExistingManagedDllPath(spec, out existingPath);
            bool needRepair = false;
            if (exists && spec.Group == ManagedDllGroup.AgilitySdk)
            {
                if (string.Equals(spec.FileName, "D3D12Core.dll", StringComparison.OrdinalIgnoreCase))
                    needRepair = !agilityState.CoreOk;
                else if (string.Equals(spec.FileName, "d3d12SDKLayers.dll", StringComparison.OrdinalIgnoreCase))
                    needRepair = !agilityState.LayersOk;
            }
            if (!exists || needRepair)
                missing.Add(spec);
        }
        return missing;
    }

    private void DeleteManagedDll(ManagedDllSpec spec)
    {
        if (spec == null || IsDllBusy()) return;

        List<string> pathsToDelete = new List<string>();
        string primaryPath = GetManagedDllPrimaryPath(spec);
        if (File.Exists(primaryPath))
            pathsToDelete.Add(primaryPath);
        if (spec.Group == ManagedDllGroup.XeSs)
        {
            string altPath = System.IO.Path.Combine(baseDir, "bin", spec.FileName);
            if (File.Exists(altPath) && !string.Equals(altPath, primaryPath, StringComparison.OrdinalIgnoreCase))
                pathsToDelete.Add(altPath);
        }

        if (pathsToDelete.Count == 0)
        {
            RefreshAll();
            return;
        }

        dllDeleteRunning = true;
        try
        {
            for (int i = 0; i < pathsToDelete.Count; i++)
            {
                string p = pathsToDelete[i];
                try
                {
                    FileAttributes attr = File.GetAttributes(p);
                    if ((attr & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(p, attr & ~FileAttributes.ReadOnly);
                }
                catch { }
                File.Delete(p);
            }

            if (spec.Group == ManagedDllGroup.AgilitySdk)
            {
                d3dAutoRepairAttempted = true;
                InvalidateAgilitySdkCache();
            }

            SetStatusText(lblDllDownloadStatus, "Deleted " + spec.FileName + ".", "OkGreen");
        }
        catch (Exception ex)
        {
            string msg = "Could not delete " + spec.FileName + " because it may be locked by a running game or another process. Close the game and try again.\n\n" + ex.Message;
            SetStatusText(lblDllDownloadStatus, "Delete failed (" + spec.FileName + "): file may be in use by a running game.", "ErrRed");
            MessageBox.Show(msg, "Cannot Delete DLL", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            dllDeleteRunning = false;
            RefreshAll();
        }
    }

    private static void ValidateDownloadedDll(string filePath, string expectedFileName)
    {
        FileInfo fi = new FileInfo(filePath);
        if (!fi.Exists || fi.Length <= 4096)
            throw new IOException(expectedFileName + " download/extraction was invalid or too small (" + (fi.Exists ? fi.Length.ToString(CultureInfo.InvariantCulture) : "0") + " bytes).");

        using (FileStream fs = File.OpenRead(filePath))
        {
            byte[] mz = new byte[64];
            if (fs.Read(mz, 0, 64) < 64 || mz[0] != 0x4D || mz[1] != 0x5A)
                throw new IOException(expectedFileName + " failed PE MZ header validation.");

            int peOff = BitConverter.ToInt32(mz, 0x3C);
            if (peOff < 0 || peOff + 6 > fi.Length)
                throw new IOException(expectedFileName + " has an invalid PE header offset.");

            fs.Seek(peOff, SeekOrigin.Begin);
            byte[] peHdr = new byte[6];
            if (fs.Read(peHdr, 0, 6) < 6 || BitConverter.ToUInt32(peHdr, 0) != 0x00004550)
                throw new IOException(expectedFileName + " failed PE signature validation.");

            ushort machine = BitConverter.ToUInt16(peHdr, 4);
            if (machine != 0x8664)
                throw new IOException(expectedFileName + " is not an x64 DLL (machine 0x" + machine.ToString("X4", CultureInfo.InvariantCulture) + ").");
        }
    }

    private static ZipArchiveEntry FindArchiveEntry(ZipArchive zip, string fileName, string requiredPathToken, bool preferX64Release)
    {
        ZipArchiveEntry fallback = null;
        string normRequired = string.IsNullOrEmpty(requiredPathToken)
            ? null
            : requiredPathToken.Replace('\\', '/');

        for (int i = 0; i < zip.Entries.Count; i++)
        {
            ZipArchiveEntry entry = zip.Entries[i];
            if (entry == null || string.IsNullOrEmpty(entry.Name)) continue;
            if (!string.Equals(entry.Name, fileName, StringComparison.OrdinalIgnoreCase)) continue;

            string normFull = entry.FullName.Replace('\\', '/');
            if (!string.IsNullOrEmpty(normRequired) &&
                normFull.IndexOf(normRequired, StringComparison.OrdinalIgnoreCase) < 0)
            {
                if (fallback == null) fallback = entry;
                continue;
            }

            if (preferX64Release)
            {
                if (normFull.IndexOf("x86", StringComparison.OrdinalIgnoreCase) < 0 &&
                    normFull.IndexOf("arm64", StringComparison.OrdinalIgnoreCase) < 0 &&
                    normFull.IndexOf("Debug", StringComparison.OrdinalIgnoreCase) < 0)
                    return entry;
                if (fallback == null) fallback = entry;
            }
            else
            {
                return entry;
            }
        }
        return fallback;
    }

    private static void ExtractZipEntryToTempAndInstall(ZipArchive zip, string fileName, string requiredPathToken, bool preferX64Release, string destPath, string tempWork)
    {
        ZipArchiveEntry entry = FindArchiveEntry(zip, fileName, requiredPathToken, preferX64Release);
        if (entry == null)
            throw new FileNotFoundException("Expected file missing inside archive: " + fileName);

        string tempFile = System.IO.Path.Combine(tempWork, Guid.NewGuid().ToString("N") + "_" + fileName);
        using (Stream srcStream = entry.Open())
        using (FileStream dstStream = new FileStream(tempFile, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            srcStream.CopyTo(dstStream);
        }

        ValidateDownloadedDll(tempFile, fileName);

        string destDir = System.IO.Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(destDir))
            Directory.CreateDirectory(destDir);
        CopyRequiredFile(tempFile, destPath);
    }

    private static void TryExtractZipLicense(ZipArchive zip, string entryName, string destPath)
    {
        try
        {
            ZipArchiveEntry entry = FindArchiveEntry(zip, entryName, null, false);
            if (entry == null) return;
            string destDir = System.IO.Path.GetDirectoryName(destPath);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);
            using (Stream srcStream = entry.Open())
            using (FileStream dstStream = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                srcStream.CopyTo(dstStream);
            }
        }
        catch { }
    }

    private void InstallAgilitySdkDllsFromArchive(string targetBaseDir, List<ManagedDllSpec> specsToInstall, string tempWork, Action<string, int> reportProgress)
    {
        string d3dDir = System.IO.Path.Combine(targetBaseDir, "bin", "D3D12");
        string licDir = System.IO.Path.Combine(targetBaseDir, "licenses");
        Directory.CreateDirectory(d3dDir);
        Directory.CreateDirectory(licDir);

        if (reportProgress != null)
            reportProgress("Downloading DirectX 12 Agility SDK " + ExpectedAgilityPackageVersion + "...", 0);

        string d3dZip = System.IO.Path.Combine(tempWork, "d3d12.zip");
        DownloadFileWithProgress("https://www.nuget.org/api/v2/package/Microsoft.Direct3D.D3D12/" + ExpectedAgilityPackageVersion, d3dZip,
            delegate(int pct)
            {
                if (reportProgress != null)
                    reportProgress("Downloading DirectX 12 Agility SDK... " + pct + "%", Math.Min(90, pct));
            });

        if (reportProgress != null)
            reportProgress("Extracting DirectX 12 Agility SDK...", 95);

        using (ZipArchive zip = ZipFile.OpenRead(d3dZip))
        {
            for (int i = 0; i < specsToInstall.Count; i++)
            {
                ManagedDllSpec spec = specsToInstall[i];
                string destPath = GetManagedDllPrimaryPath(targetBaseDir, spec);
                ExtractZipEntryToTempAndInstall(zip, spec.FileName, "build/native/bin/x64/", true, destPath, tempWork);
            }
            TryExtractZipLicense(zip, "LICENSE.txt", System.IO.Path.Combine(d3dDir, "microsoft-d3d12-license.txt"));
            TryExtractZipLicense(zip, "LICENSE.txt", System.IO.Path.Combine(licDir, "microsoft-d3d12-license.txt"));
        }

        InvalidateAgilitySdkCache();
        if (File.Exists(System.IO.Path.Combine(d3dDir, "D3D12Core.dll")) &&
            File.Exists(System.IO.Path.Combine(d3dDir, "d3d12SDKLayers.dll")))
        {
            bool verifiedOk, verifiedMismatch;
            string verifiedLabel, verifiedTag;
            InspectAgilitySdk(out verifiedOk, out verifiedMismatch, out verifiedLabel, out verifiedTag);
            if (!verifiedOk)
                throw new Exception("Agility SDK verification failed after extraction: " + verifiedLabel);
        }
    }

    private void InstallSdl3DllFromArchive(string targetBaseDir, List<ManagedDllSpec> specsToInstall, string tempWork, Action<string, int> reportProgress)
    {
        string binDir = System.IO.Path.Combine(targetBaseDir, "bin");
        string licDir = System.IO.Path.Combine(targetBaseDir, "licenses");
        Directory.CreateDirectory(binDir);
        Directory.CreateDirectory(licDir);

        if (reportProgress != null)
            reportProgress("Querying official SDL3 release...", 0);

        string sdlUrl = FindLatestGitHubAsset("https://api.github.com/repos/libsdl-org/SDL/releases?per_page=15", @"^release-3\.", @"^SDL3-.*-win32-x64\.zip$");
        if (string.IsNullOrEmpty(sdlUrl))
            throw new Exception("Could not locate an official SDL3 win32-x64 release package.");

        string sdlZip = System.IO.Path.Combine(tempWork, "sdl3.zip");
        DownloadFileWithProgress(sdlUrl, sdlZip,
            delegate(int pct)
            {
                if (reportProgress != null)
                    reportProgress("Downloading SDL3... " + pct + "%", Math.Min(90, pct));
            });

        if (reportProgress != null)
            reportProgress("Extracting SDL3...", 95);

        using (ZipArchive zip = ZipFile.OpenRead(sdlZip))
        {
            for (int i = 0; i < specsToInstall.Count; i++)
            {
                ManagedDllSpec spec = specsToInstall[i];
                ExtractZipEntryToTempAndInstall(zip, spec.FileName, null, true, GetManagedDllPrimaryPath(targetBaseDir, spec), tempWork);
            }
            TryExtractZipLicense(zip, "LICENSE.txt", System.IO.Path.Combine(licDir, "SDL3-LICENSE.txt"));
        }
    }

    private void InstallFidelityFxDlls(string targetBaseDir, List<ManagedDllSpec> specsToInstall, string tempWork, Action<string, int> reportProgress)
    {
        string fsrDir = System.IO.Path.Combine(targetBaseDir, "bin", "fsr");
        string licDir = System.IO.Path.Combine(targetBaseDir, "licenses");
        Directory.CreateDirectory(fsrDir);
        Directory.CreateDirectory(licDir);

        if (reportProgress != null)
            reportProgress("Querying official AMD FidelityFX SDK release...", 0);

        string ffxExt = System.IO.Path.Combine(tempWork, "ffx");
        Directory.CreateDirectory(ffxExt);

        string ffxTag = null;
        List<string> ffxUrls = new List<string>();
        FindFidelityFxReleaseInfo("https://api.github.com/repos/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/releases?per_page=10", out ffxTag, ffxUrls);
        if (string.IsNullOrEmpty(ffxTag) && ffxUrls.Count == 0)
            throw new Exception("Could not locate an official AMD FidelityFX SDK release.");

        bool gotSignedBinDirect = false;
        if (!string.IsNullOrEmpty(ffxTag))
        {
            try
            {
                string rawBase = "https://raw.githubusercontent.com/GPUOpen-LibrariesAndSDKs/FidelityFX-SDK/" + ffxTag + "/Kits/FidelityFX";
                for (int m = 0; m < specsToInstall.Count; m++)
                {
                    ManagedDllSpec spec = specsToInstall[m];
                    int fileIdx = m;
                    int fileCount = specsToInstall.Count;
                    string dstTemp = System.IO.Path.Combine(ffxExt, spec.FileName);
                    DownloadFileWithProgress(rawBase + "/signedbin/" + spec.FileName, dstTemp,
                        delegate(int pct)
                        {
                            if (reportProgress != null)
                            {
                                int stepPct = ((fileIdx * 100) + pct) / fileCount;
                                reportProgress("Downloading AMD FSR (" + spec.FileName + ")... " + pct + "%", stepPct);
                            }
                        });
                    ValidateDownloadedDll(dstTemp, spec.FileName);
                }

                string dstLicMd = System.IO.Path.Combine(ffxExt, "license.md");
                try
                {
                    DownloadFileWithProgress(rawBase + "/docs/license.md", dstLicMd, delegate(int pct) { });
                    if (File.Exists(dstLicMd))
                        File.Copy(dstLicMd, System.IO.Path.Combine(licDir, "FidelityFX-LICENSE.md"), true);
                }
                catch { }

                for (int m = 0; m < specsToInstall.Count; m++)
                {
                    ManagedDllSpec spec = specsToInstall[m];
                    string srcTemp = System.IO.Path.Combine(ffxExt, spec.FileName);
                    CopyRequiredFile(srcTemp, GetManagedDllPrimaryPath(targetBaseDir, spec));
                }
                gotSignedBinDirect = true;
            }
            catch
            {
                gotSignedBinDirect = false;
            }
        }

        if (!gotSignedBinDirect)
        {
            if (ffxUrls.Count == 0)
                throw new Exception("Could not locate an official AMD FidelityFX SDK release package.");

            bool extractedAll = false;
            for (int u = 0; u < ffxUrls.Count; u++)
            {
                string ffxZip = System.IO.Path.Combine(tempWork, "ffx_" + u + ".zip");
                DownloadFileWithProgress(ffxUrls[u], ffxZip,
                    delegate(int pct)
                    {
                        if (reportProgress != null)
                            reportProgress("Downloading AMD FidelityFX SDK... " + pct + "%", Math.Min(90, pct));
                    });

                if (reportProgress != null)
                    reportProgress("Extracting AMD FidelityFX SDK...", 95);

                using (ZipArchive zip = ZipFile.OpenRead(ffxZip))
                {
                    bool allPresent = true;
                    for (int d = 0; d < specsToInstall.Count; d++)
                    {
                        if (FindArchiveEntry(zip, specsToInstall[d].FileName, null, true) == null)
                        {
                            allPresent = false;
                            break;
                        }
                    }
                    if (!allPresent) continue;

                    for (int d = 0; d < specsToInstall.Count; d++)
                    {
                        ManagedDllSpec spec = specsToInstall[d];
                        ExtractZipEntryToTempAndInstall(zip, spec.FileName, null, true, GetManagedDllPrimaryPath(targetBaseDir, spec), ffxExt);
                    }

                    TryExtractZipLicense(zip, "license.md", System.IO.Path.Combine(licDir, "FidelityFX-LICENSE.md"));
                    TryExtractZipLicense(zip, "LICENSE.txt", System.IO.Path.Combine(licDir, "FidelityFX-LICENSE.txt"));
                    extractedAll = true;
                    break;
                }
            }

            if (!extractedAll)
                throw new Exception("Downloaded FidelityFX package did not contain the requested DLL(s).");
        }
    }

    private void InstallXeSsDllsFromArchive(string targetBaseDir, List<ManagedDllSpec> specsToInstall, string tempWork, Action<string, int> reportProgress)
    {
        string xessDir = System.IO.Path.Combine(targetBaseDir, "bin", "xess");
        string licDir = System.IO.Path.Combine(targetBaseDir, "licenses");
        Directory.CreateDirectory(xessDir);
        Directory.CreateDirectory(licDir);

        if (reportProgress != null)
            reportProgress("Downloading Intel XeSS v3.0.2 SDK archive...", 0);

        string xessZip = System.IO.Path.Combine(tempWork, "xess_v3.0.2.zip");
        DownloadFileWithProgress(XessSdkArchiveUrl, xessZip,
            delegate(int pct)
            {
                if (reportProgress != null)
                    reportProgress("Downloading Intel XeSS v3.0.2 SDK... " + pct + "%", Math.Min(90, pct));
            });

        List<string> fileNames = new List<string>();
        for (int i = 0; i < specsToInstall.Count; i++)
            fileNames.Add(specsToInstall[i].FileName);

        if (reportProgress != null)
            reportProgress("Extracting " + string.Join(", ", fileNames.ToArray()) + " from XeSS v3.0.2 SDK...", 94);

        using (ZipArchive zip = ZipFile.OpenRead(xessZip))
        {
            for (int i = 0; i < specsToInstall.Count; i++)
            {
                ManagedDllSpec spec = specsToInstall[i];
                string destPath = GetManagedDllPrimaryPath(targetBaseDir, spec);
                ExtractZipEntryToTempAndInstall(zip, spec.FileName, "/bin/", true, destPath, tempWork);
            }
            TryExtractZipLicense(zip, "LICENSE.txt", System.IO.Path.Combine(licDir, "Intel-XeSS-LICENSE.txt"));
            TryExtractZipLicense(zip, "LICENSE.pdf", System.IO.Path.Combine(licDir, "Intel-XeSS-LICENSE.pdf"));
        }
    }

    private void StartSingleDllDownload(ManagedDllSpec spec)
    {
        if (spec == null || IsDllBusy()) return;

        dllDownloadRunning = true;
        if (spec.Group == ManagedDllGroup.XeSs)
            xessDownloadRunning = true;

        RefreshAll();
        if (pbDllDownload != null)
        {
            pbDllDownload.Value = 0;
            pbDllDownload.Visibility = Visibility.Visible;
        }
        SetStatusText(lblDllDownloadStatus, "Downloading " + spec.FileName + "...", "WarnAmber");

        ThreadPool.QueueUserWorkItem(delegate
        {
            string tempWork = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SanAmdDllSingle_" + Guid.NewGuid().ToString("N"));
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;
                Directory.CreateDirectory(tempWork);

                List<ManagedDllSpec> singleList = new List<ManagedDllSpec>();
                singleList.Add(spec);

                Action<string, int> report = delegate(string msg, int pct) { ReportDllProgress(msg, pct); };

                switch (spec.Group)
                {
                    case ManagedDllGroup.AgilitySdk:
                        InstallAgilitySdkDllsFromArchive(baseDir, singleList, tempWork, report);
                        break;
                    case ManagedDllGroup.Sdl3:
                        InstallSdl3DllFromArchive(baseDir, singleList, tempWork, report);
                        break;
                    case ManagedDllGroup.FidelityFx:
                        InstallFidelityFxDlls(baseDir, singleList, tempWork, report);
                        break;
                    case ManagedDllGroup.XeSs:
                        InstallXeSsDllsFromArchive(baseDir, singleList, tempWork, report);
                        break;
                }

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    dllDownloadRunning = false;
                    xessDownloadRunning = false;
                    if (pbDllDownload != null) pbDllDownload.Value = 100;
                    SetStatusText(lblDllDownloadStatus, "Installed " + spec.FileName + " to " + GetManagedDllDisplayRelPath(spec) + ".", "OkGreen");
                    RefreshAll();
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    dllDownloadRunning = false;
                    xessDownloadRunning = false;
                    if (pbDllDownload != null) pbDllDownload.Visibility = Visibility.Collapsed;
                    SetStatusText(lblDllDownloadStatus, "Download failed (" + spec.FileName + "): " + ex.Message, "ErrRed");
                    RefreshAll();
                }));
            }
            finally
            {
                try { if (Directory.Exists(tempWork)) Directory.Delete(tempWork, true); } catch { }
            }
        });
    }

    private void StartMissingDllDownload()
    {
        if (IsDllBusy()) return;

        List<ManagedDllSpec> missing = GetMissingOrMismatchedDllSpecs();
        if (missing.Count == 0)
        {
            SetStatusText(lblDllDownloadStatus, "All DLLs are already installed.", "OkGreen");
            if (pbDllDownload != null) pbDllDownload.Visibility = Visibility.Collapsed;
            return;
        }

        List<ManagedDllSpec> agilitySpecs = new List<ManagedDllSpec>();
        List<ManagedDllSpec> sdlSpecs = new List<ManagedDllSpec>();
        List<ManagedDllSpec> ffxSpecs = new List<ManagedDllSpec>();
        List<ManagedDllSpec> xessSpecs = new List<ManagedDllSpec>();

        for (int i = 0; i < missing.Count; i++)
        {
            ManagedDllSpec spec = missing[i];
            switch (spec.Group)
            {
                case ManagedDllGroup.AgilitySdk: agilitySpecs.Add(spec); break;
                case ManagedDllGroup.Sdl3: sdlSpecs.Add(spec); break;
                case ManagedDllGroup.FidelityFx: ffxSpecs.Add(spec); break;
                case ManagedDllGroup.XeSs: xessSpecs.Add(spec); break;
            }
        }

        dllDownloadRunning = true;
        if (xessSpecs.Count > 0)
            xessDownloadRunning = true;

        RefreshAll();
        if (pbDllDownload != null)
        {
            pbDllDownload.Value = 0;
            pbDllDownload.Visibility = Visibility.Visible;
        }
        SetStatusText(lblDllDownloadStatus, "Preparing downloads (" + missing.Count + " DLL" + (missing.Count == 1 ? "" : "s") + ")...", "WarnAmber");

        ThreadPool.QueueUserWorkItem(delegate
        {
            string tempWork = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SanAmdDlls_" + Guid.NewGuid().ToString("N"));
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;
                Directory.CreateDirectory(tempWork);

                List<string> installed = new List<string>();
                int totalTasks = (agilitySpecs.Count > 0 ? 1 : 0)
                    + (sdlSpecs.Count > 0 ? 1 : 0)
                    + (ffxSpecs.Count > 0 ? 1 : 0)
                    + (xessSpecs.Count > 0 ? 1 : 0);
                int doneTasks = 0;

                if (agilitySpecs.Count > 0)
                {
                    int idx = doneTasks;
                    InstallAgilitySdkDllsFromArchive(baseDir, agilitySpecs, tempWork,
                        delegate(string msg, int stepPct)
                        {
                            ReportDllProgress(msg, ((idx * 100) + stepPct) / totalTasks);
                        });
                    for (int k = 0; k < agilitySpecs.Count; k++)
                        installed.Add(agilitySpecs[k].FileName);
                    doneTasks++;
                }

                if (sdlSpecs.Count > 0)
                {
                    int idx = doneTasks;
                    InstallSdl3DllFromArchive(baseDir, sdlSpecs, tempWork,
                        delegate(string msg, int stepPct)
                        {
                            ReportDllProgress(msg, ((idx * 100) + stepPct) / totalTasks);
                        });
                    for (int k = 0; k < sdlSpecs.Count; k++)
                        installed.Add(sdlSpecs[k].FileName);
                    doneTasks++;
                }

                if (ffxSpecs.Count > 0)
                {
                    int idx = doneTasks;
                    InstallFidelityFxDlls(baseDir, ffxSpecs, tempWork,
                        delegate(string msg, int stepPct)
                        {
                            ReportDllProgress(msg, ((idx * 100) + stepPct) / totalTasks);
                        });
                    for (int k = 0; k < ffxSpecs.Count; k++)
                    {
                        if (File.Exists(GetManagedDllPrimaryPath(baseDir, ffxSpecs[k])))
                            installed.Add(ffxSpecs[k].FileName);
                    }
                    doneTasks++;
                }

                if (xessSpecs.Count > 0)
                {
                    int idx = doneTasks;
                    InstallXeSsDllsFromArchive(baseDir, xessSpecs, tempWork,
                        delegate(string msg, int stepPct)
                        {
                            ReportDllProgress(msg, ((idx * 100) + stepPct) / totalTasks);
                        });
                    for (int k = 0; k < xessSpecs.Count; k++)
                        installed.Add(xessSpecs[k].FileName);
                    doneTasks++;
                }

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    dllDownloadRunning = false;
                    xessDownloadRunning = false;
                    if (pbDllDownload != null) pbDllDownload.Value = 100;
                    SetStatusText(lblDllDownloadStatus, "Installed: " + string.Join(", ", installed.ToArray()) + ". Licenses saved to licenses\\.", "OkGreen");
                    RefreshAll();
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    dllDownloadRunning = false;
                    xessDownloadRunning = false;
                    if (pbDllDownload != null) pbDllDownload.Visibility = Visibility.Collapsed;
                    SetStatusText(lblDllDownloadStatus, "Download failed: " + ex.Message, "ErrRed");
                    RefreshAll();
                }));
            }
            finally
            {
                try { if (Directory.Exists(tempWork)) Directory.Delete(tempWork, true); } catch { }
            }
        });
    }

    private void ReportDllProgress(string text, int pct)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                SetStatusText(lblDllDownloadStatus, text, "WarnAmber");
                if (pbDllDownload != null)
                {
                    pbDllDownload.Visibility = Visibility.Visible;
                    pbDllDownload.Value = Math.Max(0, Math.Min(100, pct));
                }
            }));
        }
        catch { }
    }

    private static void CopyRequiredFile(string src, string dst)
    {
        if (!File.Exists(src))
            throw new FileNotFoundException("Expected file missing inside package: " + System.IO.Path.GetFileName(src));
        try
        {
            if (File.Exists(dst))
            {
                FileAttributes attr = File.GetAttributes(dst);
                if ((attr & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(dst, attr & ~FileAttributes.ReadOnly);
            }
        }
        catch { }
        try
        {
            File.Copy(src, dst, true);
        }
        catch (IOException ex)
        {
            throw new IOException("Cannot overwrite " + System.IO.Path.GetFileName(dst) + " (file may be locked by a running game). Close the game and try again. " + ex.Message, ex);
        }
        catch (UnauthorizedAccessException ex)
        {
            throw new UnauthorizedAccessException("Cannot overwrite " + System.IO.Path.GetFileName(dst) + " (file may be locked by a running game). Close the game and try again. " + ex.Message, ex);
        }
    }

    private static string FindFileRecursive(string root, string fileName, bool preferX64Release)
    {
        string fallback = null;
        try
        {
            foreach (string f in Directory.EnumerateFiles(root, fileName, SearchOption.AllDirectories))
            {
                if (!preferX64Release) return f;
                if (f.IndexOf("x86", StringComparison.OrdinalIgnoreCase) < 0 &&
                    f.IndexOf("arm64", StringComparison.OrdinalIgnoreCase) < 0 &&
                    f.IndexOf("Debug", StringComparison.OrdinalIgnoreCase) < 0)
                    return f;
                if (fallback == null) fallback = f;
            }
        }
        catch { }
        return fallback;
    }

    private static string HttpGetJson(string url)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = "San-AMD-Enhanced-Launcher";
        req.Accept = "application/vnd.github+json";
        req.Timeout = 20000;
        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
        using (Stream s = resp.GetResponseStream())
        using (StreamReader sr = new StreamReader(s, Encoding.UTF8))
        {
            return sr.ReadToEnd();
        }
    }

    private static string FindLatestGitHubAsset(string apiUrl, string tagPattern, string assetPattern)
    {
        string json = HttpGetJson(apiUrl);
        JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        ArrayList releases = ser.Deserialize<ArrayList>(json);
        if (releases == null) return null;

        for (int i = 0; i < releases.Count; i++)
        {
            Dictionary<string, object> rel = releases[i] as Dictionary<string, object>;
            if (rel == null) continue;
            bool prerelease = rel.ContainsKey("prerelease") && Convert.ToBoolean(rel["prerelease"]);
            if (prerelease) continue;
            string tag = rel.ContainsKey("tag_name") ? Convert.ToString(rel["tag_name"]) : "";
            if (!string.IsNullOrEmpty(tagPattern) && !Regex.IsMatch(tag, tagPattern)) continue;

            ArrayList assets = rel.ContainsKey("assets") ? (rel["assets"] as ArrayList) : null;
            if (assets == null) continue;
            for (int a = 0; a < assets.Count; a++)
            {
                Dictionary<string, object> asset = assets[a] as Dictionary<string, object>;
                if (asset == null) continue;
                string name = asset.ContainsKey("name") ? Convert.ToString(asset["name"]) : "";
                if (Regex.IsMatch(name, assetPattern))
                    return asset.ContainsKey("browser_download_url") ? Convert.ToString(asset["browser_download_url"]) : null;
            }
        }
        return null;
    }

    private static void FindFidelityFxReleaseInfo(string apiUrl, out string chosenTag, List<string> urls)
    {
        chosenTag = null;
        string json = HttpGetJson(apiUrl);
        JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
        ArrayList releases = ser.Deserialize<ArrayList>(json);
        if (releases == null) return;

        Dictionary<string, object> chosen = null;
        for (int i = 0; i < releases.Count; i++)
        {
            Dictionary<string, object> rel = releases[i] as Dictionary<string, object>;
            if (rel == null) continue;
            bool prerelease = rel.ContainsKey("prerelease") && Convert.ToBoolean(rel["prerelease"]);
            if (prerelease) continue;
            string tag = rel.ContainsKey("tag_name") ? Convert.ToString(rel["tag_name"]) : "";
            if (Regex.IsMatch(tag, @"^v?2\.")) { chosen = rel; chosenTag = tag; break; }
            if (chosen == null) { chosen = rel; chosenTag = tag; }
        }
        if (chosen == null) return;

        ArrayList assets = chosen.ContainsKey("assets") ? (chosen["assets"] as ArrayList) : null;
        if (assets != null)
        {
            for (int a = 0; a < assets.Count; a++)
            {
                Dictionary<string, object> asset = assets[a] as Dictionary<string, object>;
                if (asset == null) continue;
                string name = asset.ContainsKey("name") ? Convert.ToString(asset["name"]) : "";
                string dl = asset.ContainsKey("browser_download_url") ? Convert.ToString(asset["browser_download_url"]) : "";
                if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(dl))
                    urls.Add(dl);
            }
        }
        string zipball = chosen.ContainsKey("zipball_url") ? Convert.ToString(chosen["zipball_url"]) : "";
        if (!string.IsNullOrEmpty(zipball))
            urls.Add(zipball);
    }

    private static void DownloadFileWithProgress(string url, string dstPath, Action<int> onProgress)
    {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;
        HttpWebRequest req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = "San-AMD-Enhanced-Launcher";
        req.Timeout = 30000;
        req.ReadWriteTimeout = 30000;
        using (HttpWebResponse resp = (HttpWebResponse)req.GetResponse())
        using (Stream input = resp.GetResponseStream())
        using (FileStream output = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            long total = resp.ContentLength;
            byte[] buf = new byte[65536];
            long readSoFar = 0;
            int lastPct = -1;
            int n;
            while ((n = input.Read(buf, 0, buf.Length)) > 0)
            {
                output.Write(buf, 0, n);
                readSoFar += n;
                if (total > 0)
                {
                    int pct = (int)Math.Min(100, (readSoFar * 100L) / total);
                    if (pct != lastPct)
                    {
                        lastPct = pct;
                        onProgress(pct);
                    }
                }
            }
            if (lastPct < 100) onProgress(100);
        }
    }

    // ==================== IN-LAUNCHER AUTO-UPDATER ====================
    private string GetCurrentAppVersion()
    {
        try
        {
            string verFile = System.IO.Path.Combine(baseDir, "version.txt");
            if (File.Exists(verFile))
            {
                string raw = File.ReadAllText(verFile, Encoding.UTF8).Trim();
                if (ParseSemVer(raw) != null)
                    return raw.TrimStart('v', 'V');
            }
        }
        catch { }
        return DefaultAppVersion;
    }

    private static Version ParseSemVer(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        string s = raw.Trim().TrimStart('v', 'V');
        int dash = s.IndexOf('-');
        if (dash >= 0) s = s.Substring(0, dash);
        int plus = s.IndexOf('+');
        if (plus >= 0) s = s.Substring(0, plus);
        string[] parts = s.Split('.');
        int maj, min, pat = 0, rev = 0;
        if (parts.Length < 2) return null;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out maj)) return null;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out min)) return null;
        if (parts.Length >= 3 && !int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out pat)) return null;
        if (parts.Length >= 4 && !int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out rev)) return null;
        return new Version(Math.Max(0, maj), Math.Max(0, min), Math.Max(0, pat), Math.Max(0, rev));
    }

    private void CheckForUpdates(bool userInitiated)
    {
        if (updateInstallRunning) return;
        if (userInitiated)
        {
            updateUserInitiated = true;
            SetStatusText(lblUpdateStatus, "Checking GitHub releases...", "WarnAmber");
            if (btnCheckUpdate != null) btnCheckUpdate.IsEnabled = false;
        }
        if (updateCheckRunning) return;
        updateCheckRunning = true;
        if (!userInitiated) updateUserInitiated = false;

        string currentStr = GetCurrentAppVersion();
        bool preferInstaller = File.Exists(System.IO.Path.Combine(baseDir, "unins000.exe"));

        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                string json = HttpGetJson("https://api.github.com/repos/san7712/San-AMD-Enhanced/releases/latest");
                JavaScriptSerializer ser = new JavaScriptSerializer { MaxJsonLength = 8 * 1024 * 1024 };
                Dictionary<string, object> rel = ser.Deserialize<Dictionary<string, object>>(json);
                if (rel == null) throw new Exception("Invalid GitHub release payload.");

                string tag = rel.ContainsKey("tag_name") ? Convert.ToString(rel["tag_name"]) : "";
                Version remoteVer = ParseSemVer(tag);
                Version localVer = ParseSemVer(currentStr) ?? new Version(1, 1, 0, 0);
                if (remoteVer == null) throw new Exception("Unrecognized release tag: " + tag);

                string setupUrl = null, setupName = null, setupSha256 = null;
                string zipUrl = null, zipName = null, zipSha256 = null;
                string checksumsUrl = null;
                ArrayList assets = rel.ContainsKey("assets") ? (rel["assets"] as ArrayList) : null;
                if (assets != null)
                {
                    for (int i = 0; i < assets.Count; i++)
                    {
                        Dictionary<string, object> a = assets[i] as Dictionary<string, object>;
                        if (a == null) continue;
                        string name = a.ContainsKey("name") ? Convert.ToString(a["name"]) : "";
                        string dl = a.ContainsKey("browser_download_url") ? Convert.ToString(a["browser_download_url"]) : "";
                        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(dl)) continue;
                        string digest = NormalizeSha256Hex(a.ContainsKey("digest") ? Convert.ToString(a["digest"]) : null);
                        if (string.Equals(name, "SHA256SUMS.txt", StringComparison.OrdinalIgnoreCase))
                        {
                            checksumsUrl = dl;
                        }
                        else if (name.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase) ||
                                 name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            if (setupUrl == null || name.EndsWith("-Setup.exe", StringComparison.OrdinalIgnoreCase))
                            { setupUrl = dl; setupName = name; setupSha256 = digest; }
                        }
                        else if (name.EndsWith("-Portable.zip", StringComparison.OrdinalIgnoreCase) ||
                                 name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            if (zipUrl == null || name.EndsWith("-Portable.zip", StringComparison.OrdinalIgnoreCase))
                            { zipUrl = dl; zipName = name; zipSha256 = digest; }
                        }
                    }
                }

                string pickedUrl, pickedName, pickedSha256;
                if (preferInstaller)
                {
                    if (setupUrl != null) { pickedUrl = setupUrl; pickedName = setupName; pickedSha256 = setupSha256; }
                    else { pickedUrl = zipUrl; pickedName = zipName; pickedSha256 = zipSha256; }
                }
                else
                {
                    if (zipUrl != null) { pickedUrl = zipUrl; pickedName = zipName; pickedSha256 = zipSha256; }
                    else { pickedUrl = setupUrl; pickedName = setupName; pickedSha256 = setupSha256; }
                }
                bool newer = remoteVer > localVer;
                string cleanRemote = tag.TrimStart('v', 'V');

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    bool notify = updateUserInitiated;
                    updateCheckRunning = false;
                    updateUserInitiated = false;
                    if (newer && !string.IsNullOrEmpty(pickedUrl))
                    {
                        pendingUpdateVersion = cleanRemote;
                        pendingUpdateUrl = pickedUrl;
                        pendingUpdateAssetName = pickedName;
                        pendingUpdateSha256 = pickedSha256;
                        pendingUpdateChecksumsUrl = checksumsUrl;
                        SetStatusText(lblUpdateStatus, "Update v" + cleanRemote + " available (" + pickedName + ").", "OkGreen");
                    }
                    else if (newer)
                    {
                        pendingUpdateVersion = null;
                        pendingUpdateUrl = null;
                        pendingUpdateAssetName = null;
                        pendingUpdateSha256 = null;
                        pendingUpdateChecksumsUrl = null;
                        if (notify)
                            SetStatusText(lblUpdateStatus, "Release v" + cleanRemote + " found, but assets are still building.", "WarnAmber");
                    }
                    else
                    {
                        pendingUpdateVersion = null;
                        pendingUpdateUrl = null;
                        pendingUpdateAssetName = null;
                        pendingUpdateSha256 = null;
                        pendingUpdateChecksumsUrl = null;
                        if (notify)
                            SetStatusText(lblUpdateStatus, "You are on the latest release (v" + currentStr + ").", "OkGreen");
                    }
                    RefreshAll();
                }));
            }
            catch (Exception ex)
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    bool notify = updateUserInitiated;
                    updateCheckRunning = false;
                    updateUserInitiated = false;
                    if (notify)
                        SetStatusText(lblUpdateStatus, "Update check failed: " + ex.Message, "WarnAmber");
                    RefreshAll();
                }));
            }
        });
    }

    private static string NormalizeSha256Hex(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        string s = raw.Trim();
        if (s.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
            s = s.Substring(7).Trim();
        if (s.Length != 64) return null;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex) return null;
        }
        return s.ToLowerInvariant();
    }

    private static string ComputeFileSha256Hex(string filePath)
    {
        using (FileStream fs = File.OpenRead(filePath))
        using (System.Security.Cryptography.SHA256 sha = System.Security.Cryptography.SHA256.Create())
        {
            byte[] hash = sha.ComputeHash(fs);
            StringBuilder sb = new StringBuilder(hash.Length * 2);
            for (int i = 0; i < hash.Length; i++)
                sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }

    private static string ParseSha256Sums(string content, string assetName)
    {
        if (string.IsNullOrEmpty(content) || string.IsNullOrEmpty(assetName)) return null;
        string[] lines = content.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i].Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            int sep = line.IndexOfAny(new char[] { ' ', '\t' });
            if (sep <= 0) continue;
            string hashPart = NormalizeSha256Hex(line.Substring(0, sep));
            if (hashPart == null) continue;
            string namePart = line.Substring(sep).Trim();
            if (namePart.StartsWith("*", StringComparison.Ordinal))
                namePart = namePart.Substring(1).Trim();
            string baseName = System.IO.Path.GetFileName(namePart.Replace('/', '\\'));
            if (string.Equals(namePart, assetName, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(baseName, assetName, StringComparison.OrdinalIgnoreCase))
            {
                return hashPart;
            }
        }
        return null;
    }

    private static bool IsLarpProcessRunning()
    {
        try
        {
            Process[] larpProcs = Process.GetProcessesByName("larp");
            bool running = (larpProcs != null && larpProcs.Length > 0);
            if (larpProcs != null)
            {
                for (int i = 0; i < larpProcs.Length; i++)
                    try { larpProcs[i].Dispose(); } catch { }
            }
            return running;
        }
        catch { return false; }
    }

    private void InstallPendingUpdate()
    {
        if (updateInstallRunning || string.IsNullOrEmpty(pendingUpdateUrl)) return;
        if (warmupRunning)
        {
            MessageBox.Show("Shader warmup is currently running. Please stop or wait for shader warmup to finish before installing an update.",
                "Update Blocked", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (IsLarpProcessRunning())
        {
            MessageBox.Show("An active game session (larp.exe) is currently running. Please close the game before installing an update.",
                "Update Blocked", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (IsInsideLarpSourceRepo(baseDir))
        {
            MessageBox.Show("Self-update is disabled when running inside a source repository.", "Source Tree Detected", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (MessageBox.Show("Download and install San AMD-Enhanced v" + pendingUpdateVersion + "?\nYour saves, settings, and caches will be preserved.",
            "Install Update", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        updateInstallRunning = true;
        string url = pendingUpdateUrl;
        string assetName = pendingUpdateAssetName ?? "update.bin";
        string expectedSha256 = pendingUpdateSha256;
        string checksumsUrl = pendingUpdateChecksumsUrl;
        bool hasUninstaller = File.Exists(System.IO.Path.Combine(baseDir, "unins000.exe"));
        bool isExe = assetName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);

        if (pbAppUpdate != null) { pbAppUpdate.Value = 0; pbAppUpdate.Visibility = Visibility.Visible; }
        SetStatusText(lblUpdateStatus, "Downloading " + assetName + "...", "WarnAmber");
        RefreshAll();

        ThreadPool.QueueUserWorkItem(delegate
        {
            string tempWork = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SanAmdUpdate_" + Guid.NewGuid().ToString("N"));
            try
            {
                Directory.CreateDirectory(tempWork);
                string dlPath = System.IO.Path.Combine(tempWork, assetName);
                DownloadFileWithProgress(url, dlPath, delegate(int pct)
                {
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            if (pbAppUpdate != null) pbAppUpdate.Value = pct;
                            SetStatusText(lblUpdateStatus, "Downloading " + assetName + "... " + pct + "%", "WarnAmber");
                        }));
                    }
                    catch { }
                });

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    SetStatusText(lblUpdateStatus, "Verifying SHA-256 integrity...", "WarnAmber");
                }));

                string actualSha256 = ComputeFileSha256Hex(dlPath);
                string apiSha256 = NormalizeSha256Hex(expectedSha256);
                string sumsSha256 = null;
                if (!string.IsNullOrEmpty(checksumsUrl))
                {
                    string sumsPath = System.IO.Path.Combine(tempWork, "SHA256SUMS.txt");
                    DownloadFileWithProgress(checksumsUrl, sumsPath, delegate(int pct) { });
                    string sumsText = File.ReadAllText(sumsPath, Encoding.UTF8);
                    sumsSha256 = ParseSha256Sums(sumsText, assetName);
                    if (string.IsNullOrEmpty(sumsSha256))
                        throw new Exception("SHA-256 verification failed: SHA256SUMS.txt did not contain a valid checksum for " + assetName + ".");
                }
                if (!string.IsNullOrEmpty(sumsSha256) && !string.IsNullOrEmpty(apiSha256) &&
                    !string.Equals(sumsSha256, apiSha256, StringComparison.OrdinalIgnoreCase))
                {
                    throw new Exception("SHA-256 verification failed: SHA256SUMS.txt and GitHub release digest disagree for " + assetName + ".");
                }
                string resolvedExpected = !string.IsNullOrEmpty(sumsSha256) ? sumsSha256 : apiSha256;
                if (string.IsNullOrEmpty(resolvedExpected))
                    throw new Exception("SHA-256 verification failed: no trusted checksum found for " + assetName + ".");
                if (!string.Equals(actualSha256, resolvedExpected, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("SHA-256 mismatch for " + assetName + " (expected " + resolvedExpected.Substring(0, 12) + "..., got " + actualSha256.Substring(0, 12) + "...).");

                if (warmupRunning || IsLarpProcessRunning())
                    throw new Exception("Update aborted: a game session or shader warmup started during download.");

                if (isExe)
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        try
                        {
                            if (warmupRunning || IsLarpProcessRunning())
                            {
                                try { if (Directory.Exists(tempWork)) Directory.Delete(tempWork, true); } catch { }
                                updateInstallRunning = false;
                                if (pbAppUpdate != null) pbAppUpdate.Visibility = Visibility.Collapsed;
                                SetStatusText(lblUpdateStatus, "Update aborted: a game session or shader warmup is running.", "WarnAmber");
                                RefreshAll();
                                return;
                            }
                            SetStatusText(lblUpdateStatus, hasUninstaller ? "Launching silent installer..." : "Launching interactive installer...", "OkGreen");
                            ProcessStartInfo psi = new ProcessStartInfo();
                            psi.FileName = dlPath;
                            if (hasUninstaller)
                                psi.Arguments = "/SILENT /CLOSEAPPLICATIONS /NORESTART";
                            psi.UseShellExecute = true;
                            Process.Start(psi);
                            windowClosing = true;
                            Application.Current.Shutdown();
                        }
                        catch (Exception ex)
                        {
                            try { if (Directory.Exists(tempWork)) Directory.Delete(tempWork, true); } catch { }
                            updateInstallRunning = false;
                            if (pbAppUpdate != null) pbAppUpdate.Visibility = Visibility.Collapsed;
                            SetStatusText(lblUpdateStatus, "Could not start installer: " + ex.Message, "ErrRed");
                            RefreshAll();
                        }
                    }));
                }
                else
                {
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        SetStatusText(lblUpdateStatus, "Extracting portable update...", "WarnAmber");
                    }));
                    string extDir = System.IO.Path.Combine(tempWork, "extract");
                    ZipFile.ExtractToDirectory(dlPath, extDir);

                    // Support either root files or a single wrapper folder inside the ZIP.
                    string srcRoot = extDir;
                    if (!File.Exists(System.IO.Path.Combine(srcRoot, "SanLauncher.exe")))
                    {
                        string[] subDirs = Directory.GetDirectories(extDir);
                        for (int i = 0; i < subDirs.Length; i++)
                        {
                            if (File.Exists(System.IO.Path.Combine(subDirs[i], "SanLauncher.exe")))
                            {
                                srcRoot = subDirs[i];
                                break;
                            }
                        }
                    }
                    if (!File.Exists(System.IO.Path.Combine(srcRoot, "SanLauncher.exe")))
                        throw new Exception("Portable archive does not contain SanLauncher.exe.");

                    if (warmupRunning || IsLarpProcessRunning())
                        throw new Exception("Update aborted: a game session or shader warmup started during extraction.");

                    string psScript = LaunchPortableUpdateScript(srcRoot, tempWork);
                    Dispatcher.BeginInvoke(new Action(delegate
                    {
                        try
                        {
                            if (warmupRunning || IsLarpProcessRunning())
                            {
                                try { if (File.Exists(psScript)) File.Delete(psScript); } catch { }
                                try { if (Directory.Exists(tempWork)) Directory.Delete(tempWork, true); } catch { }
                                updateInstallRunning = false;
                                if (pbAppUpdate != null) pbAppUpdate.Visibility = Visibility.Collapsed;
                                SetStatusText(lblUpdateStatus, "Update aborted: a game session or shader warmup is running.", "WarnAmber");
                                RefreshAll();
                                return;
                            }
                            ProcessStartInfo psi = new ProcessStartInfo();
                            psi.FileName = "powershell.exe";
                            psi.Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + psScript + "\"";
                            psi.UseShellExecute = false;
                            psi.CreateNoWindow = true;
                            psi.WindowStyle = ProcessWindowStyle.Hidden;
                            Process.Start(psi);
                            windowClosing = true;
                            Application.Current.Shutdown();
                        }
                        catch (Exception ex)
                        {
                            try { if (File.Exists(psScript)) File.Delete(psScript); } catch { }
                            try { if (Directory.Exists(tempWork)) Directory.Delete(tempWork, true); } catch { }
                            updateInstallRunning = false;
                            if (pbAppUpdate != null) pbAppUpdate.Visibility = Visibility.Collapsed;
                            SetStatusText(lblUpdateStatus, "Updater handoff failed: " + ex.Message, "ErrRed");
                            RefreshAll();
                        }
                    }));
                }
            }
            catch (Exception ex)
            {
                try { if (Directory.Exists(tempWork)) Directory.Delete(tempWork, true); } catch { }
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    updateInstallRunning = false;
                    if (pbAppUpdate != null) pbAppUpdate.Visibility = Visibility.Collapsed;
                    SetStatusText(lblUpdateStatus, "Update failed: " + ex.Message, "ErrRed");
                    RefreshAll();
                }));
            }
        });
    }

    private string LaunchPortableUpdateScript(string srcRoot, string tempWork)
    {
        int pid = Process.GetCurrentProcess().Id;
        string targetDir = NormalizeDirPath(baseDir);
        string scriptPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SanPortableUpdate_" + Guid.NewGuid().ToString("N") + ".ps1");
        string escapedPid = pid.ToString(CultureInfo.InvariantCulture);
        string[] psLines = new string[]
        {
            "$ErrorActionPreference = 'Continue'",
            "$parentPid = " + escapedPid,
            "$src = '" + srcRoot.Replace("'", "''") + "'",
            "$dst = '" + targetDir.Replace("'", "''") + "'",
            "$tmp = '" + tempWork.Replace("'", "''") + "'",
            "function Copy-WithRetry {",
            "  param([string]$From, [string]$To)",
            "  for ($attempt = 1; $attempt -le 10; $attempt++) {",
            "    try {",
            "      Copy-Item -LiteralPath $From -Destination $To -Force -ErrorAction Stop",
            "      return $true",
            "    } catch {",
            "      if ($attempt -eq 10) { return $false }",
            "      Start-Sleep -Milliseconds 300",
            "    }",
            "  }",
            "  return $false",
            "}",
            "$deadline = (Get-Date).AddSeconds(30)",
            "while ((Get-Process -Id $parentPid -ErrorAction SilentlyContinue) -and ((Get-Date) -lt $deadline)) { Start-Sleep -Milliseconds 250 }",
            "Start-Sleep -Milliseconds 300",
            "foreach ($dir in @('bin', 'shaders', 'locales', 'mods')) {",
            "  $s = Join-Path $src $dir",
            "  if (Test-Path -LiteralPath $s) {",
            "    $d = Join-Path $dst $dir",
            "    New-Item -ItemType Directory -Force -Path $d | Out-Null",
            "    $sPrefix = $s.TrimEnd('\\') + '\\'",
            "    Get-ChildItem -LiteralPath $s -Recurse -File | ForEach-Object {",
            "      $rel = $_.FullName.Substring($sPrefix.Length)",
            "      $destFile = Join-Path $d $rel",
            "      $skip = $false",
            "      if ($dir -ieq 'bin' -and ($rel -ieq 'vise.ini' -or $rel -ieq 'plugins\\vise-menu-settings.json') -and (Test-Path -LiteralPath $destFile)) { $skip = $true }",
            "      if ($dir -ieq 'mods' -and ($_.Extension -in @('.ini', '.json', '.cfg')) -and (Test-Path -LiteralPath $destFile)) { $skip = $true }",
            "      if (-not $skip) {",
            "        if ($dir -ieq 'bin' -and $rel -ieq 'xinput1_4.dll.disabled') {",
            "          $activeVise = Join-Path $d 'xinput1_4.dll'",
            "          if (Test-Path -LiteralPath $activeVise) { $destFile = $activeVise }",
            "        }",
            "        if ($dir -ieq 'mods' -and $rel -ieq 'vi_radio.asi.disabled') {",
            "          $activeRadio = Join-Path $d 'vi_radio.asi'",
            "          if (Test-Path -LiteralPath $activeRadio) { $destFile = $activeRadio }",
            "        }",
            "        $destParent = Split-Path -Parent $destFile",
            "        if (-not (Test-Path -LiteralPath $destParent)) { New-Item -ItemType Directory -Force -Path $destParent | Out-Null }",
            "        Copy-WithRetry -From $_.FullName -To $destFile | Out-Null",
            "      }",
            "    }",
            "  }",
            "}",
            "foreach ($f in @('version.txt', 'README.md', 'LICENSE', 'SanLauncher.exe')) {",
            "  $sf = Join-Path $src $f",
            "  if (Test-Path -LiteralPath $sf) { Copy-WithRetry -From $sf -To (Join-Path $dst $f) | Out-Null }",
            "}",
            "$exe = Join-Path $dst 'SanLauncher.exe'",
            "if (Test-Path -LiteralPath $exe) { Start-Process -FilePath $exe -WorkingDirectory $dst }",
            "if (Test-Path -LiteralPath $tmp) { Remove-Item -Recurse -Force -LiteralPath $tmp -ErrorAction SilentlyContinue }",
            "Remove-Item -LiteralPath $MyInvocation.MyCommand.Path -Force -ErrorAction SilentlyContinue"
        };
        File.WriteAllText(scriptPath, string.Join(Environment.NewLine, psLines), new UTF8Encoding(false));
        return scriptPath;
    }

    // ==================== SHADER & PIPELINE WARMUP WITH SMOOTHED ETA ====================
    private void ToggleShaderWarmup()
    {
        if (startupDiscoveryPending) return;
        if (updateInstallRunning)
        {
            SetStatusText(lblPlayFeedback, "An update is currently being installed. Please wait until it finishes.", "WarnAmber");
            SetStatusText(lblSetupFeedback, "An update is currently being installed. Please wait until it finishes.", "WarnAmber");
            return;
        }
        if (warmupRunning)
        {
            StopWarmupIfRunning();
            SetWarmupUiState(false, "Warmup cancelled.", "", 0, "WarnAmber");
            SetStatusText(lblPlayFeedback, "Shader & pipeline warmup cancelled.", "WarnAmber");
            SetStatusText(lblSetupFeedback, "Shader & pipeline warmup cancelled.", "WarnAmber");
            AppendWarmupLog("Warmup cancelled by user.");
            RefreshAll();
            return;
        }

        string binDir = System.IO.Path.Combine(baseDir, "bin");
        string larpExe = System.IO.Path.Combine(binDir, "larp.exe");
        string shaderDir = System.IO.Path.Combine(binDir, "shader-replace");
        string fsrDir = System.IO.Path.Combine(binDir, "fsr");
        string cacheDir = System.IO.Path.Combine(baseDir, "cache");
        string dataDir = System.IO.Path.Combine(baseDir, "data");

        if (IsInsideLarpSourceRepo(baseDir))
        {
            MessageBox.Show("Run SanLauncher.exe from an external runtime directory (not inside the source repository).", "Invalid Location", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (string.IsNullOrEmpty(gameExe) || !File.Exists(gameExe))
        {
            MessageBox.Show("Select your unpacked game directory in Setup first.", "Game Directory Missing", MessageBoxButton.OK, MessageBoxImage.Warning);
            SwitchTab("Setup");
            return;
        }
        if (!File.Exists(larpExe))
        {
            MessageBox.Show("Required bin\\larp.exe is missing. Check Setup tab.", "Runtime Missing", MessageBoxButton.OK, MessageBoxImage.Error);
            SwitchTab("Setup");
            return;
        }
        bool d3dOk, d3dMismatch;
        string d3dLabel, d3dTag;
        InspectAgilitySdk(out d3dOk, out d3dMismatch, out d3dLabel, out d3dTag);
        if (!d3dOk)
        {
            MessageBoxResult r = MessageBox.Show(
                d3dLabel + "\n\nDownload and install Microsoft DirectX 12 Agility SDK " + ExpectedAgilityPackageVersion + " into bin\\D3D12\\ now?",
                d3dMismatch ? "Agility SDK Version Mismatch" : "Agility SDK Missing",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            SwitchTab("Setup");
            if (r == MessageBoxResult.Yes) StartMissingDllDownload();
            return;
        }

        EnsureWindowsHighPerformanceGpuPreference(larpExe);
        EnsureCacheBuildStamp(true);

        string logsDir = System.IO.Path.Combine(baseDir, "logs");
        string playLogPath = System.IO.Path.Combine(logsDir, "play.log");
        string prevPlayLogPath = System.IO.Path.Combine(logsDir, "play.prev.log");
        try
        {
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(logsDir);
            if (File.Exists(playLogPath))
            {
                try
                {
                    if (File.Exists(prevPlayLogPath)) File.Delete(prevPlayLogPath);
                    File.Move(playLogPath, prevPlayLogPath);
                }
                catch { }
            }
            SaveLauncherConfig();
            SaveSettingsIni();
            ApplyViseRuntimeState(binDir, true);
            ApplySpotifyRadioRuntimeState(baseDir, true);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not prepare warmup folders:\n" + ex.Message, "Warmup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        string args = "run --execute \"" + gameExe + "\" --console " + GetLaunchConsoleArg();
        if (streamBudget != "Auto") args += " --stream-budget " + streamBudget;

        ProcessStartInfo psi = new ProcessStartInfo();
        psi.FileName = larpExe;
        psi.Arguments = args;
        psi.WorkingDirectory = binDir;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;

        psi.EnvironmentVariables["LARP_PIPELINE_HOLD"] = "all";
        if (preloadThreads != "Auto")
            psi.EnvironmentVariables["LARP_PRELOAD_THREADS"] = preloadThreads;
        else if (GetEffectiveCpuTier() == "6-Core")
            psi.EnvironmentVariables["LARP_PRELOAD_THREADS"] = "low";
        psi.EnvironmentVariables["LARP_COMPILE_ASYNC"] = asyncCompile ? "1" : "0";
        psi.EnvironmentVariables["LARP_SKIP_EMPTY_LISTS"] = skipEmpty ? "1" : "0";
        psi.EnvironmentVariables["LARP_EVEN_PACING"] = evenPacing ? "1" : "0";
        psi.EnvironmentVariables["LARP_DISPLAY_MODE"] = "windowed";
        bool effectiveHwRtWarmup = hwRt || string.Equals(consoleMode, "ps5-pro", StringComparison.OrdinalIgnoreCase);
        psi.EnvironmentVariables["LARP_HW_RT"] = effectiveHwRtWarmup ? "1" : "0";
        if (bvhFences == "Auto") psi.EnvironmentVariables.Remove("LARP_BVH_FENCES");
        else psi.EnvironmentVariables["LARP_BVH_FENCES"] = bvhFences;
        if (disableWatchdog) psi.EnvironmentVariables["LARP_TITLE_WATCHDOG"] = "0";
        else psi.EnvironmentVariables.Remove("LARP_TITLE_WATCHDOG");
        ApplyAmdGpuGuardrails(psi);
        ApplyWave1To6EnvVars(psi);
        ApplyDeveloperEnvVars(psi);
        if (string.IsNullOrEmpty(selectedAdapter) || string.Equals(selectedAdapter, "Auto", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables.Remove("LARP_ADAPTER");
        else
            psi.EnvironmentVariables["LARP_ADAPTER"] = selectedAdapter;
        if (Directory.Exists(fsrDir)) psi.EnvironmentVariables["LARP_FSR_PATH"] = fsrDir;
        if (Directory.Exists(shaderDir)) psi.EnvironmentVariables["LARP_SHADER_REPLACE"] = shaderDir;
        if (File.Exists(System.IO.Path.Combine(binDir, "SDL3.dll"))) psi.EnvironmentVariables["LARP_SDL_PATH"] = binDir;
        psi.EnvironmentVariables["LARP_GAME_DIR"] = gameDir;
        psi.EnvironmentVariables["LARP_CACHE_DIR"] = cacheDir;
        psi.EnvironmentVariables["LARP_DATA_DIR"] = dataDir;

        // Count baseline cached blobs & listed target off the UI thread before spawning larp.exe
        string blobsDir = System.IO.Path.Combine(cacheDir, "pipelines", "blobs");
        string createdBinPath = System.IO.Path.Combine(cacheDir, "pipelines", "created-pipelines.bin");
        string threadsDesc = preloadThreads;
        lock (warmupLock)
        {
            warmupRunning = true;
        }
        SetWarmupUiState(true, "Preparing shader & pipeline warmup...", "Scanning cache...", 0, "FgPrimary");
        SetStatusText(lblPlayFeedback, "Preparing shader & pipeline warmup...", "WarnAmber");
        SetStatusText(lblSetupFeedback, "Preparing shader & pipeline warmup...", "WarnAmber");
        RefreshAll();

        Task.Run(delegate
        {
            long initialBlobs = CountFilesQuick(blobsDir);
            long listedTarget = EstimateListedPipelinesCount(createdBinPath);
            if (listedTarget < 1000) listedTarget = 60000;
            if (initialBlobs > listedTarget) listedTarget = initialBlobs;

            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (windowClosing || !warmupRunning) return;
                    try
                    {
                        Process p = new Process();
                        p.StartInfo = psi;
                        p.EnableRaisingEvents = true;
                        p.OutputDataReceived += delegate(object sender, DataReceivedEventArgs e)
                        {
                            if (!string.IsNullOrEmpty(e.Data)) OnWarmupLogLine(e.Data);
                        };
                        p.ErrorDataReceived += delegate(object sender, DataReceivedEventArgs e)
                        {
                            if (!string.IsNullOrEmpty(e.Data)) OnWarmupLogLine(e.Data);
                        };
                        p.Exited += delegate
                        {
                            int code = -1;
                            try { code = p.ExitCode; } catch { }
                            OnWarmupExited(code);
                        };

                        lock (warmupLock)
                        {
                            warmupProcess = p;
                            warmupRunning = true;
                            warmupStartBlobs = initialBlobs;
                            warmupLastBlobs = initialBlobs;
                            warmupCurrentDone = 0;
                            warmupTotalTarget = listedTarget;
                            warmupSmoothedRate = 0.0;
                            warmupStartUtc = DateTime.UtcNow;
                            warmupLastSampleUtc = warmupStartUtc;
                        }

                        if (txtWarmupLog != null) txtWarmupLog.Clear();
                        AppendWarmupLog("Starting shader & pipeline warmup (full pipeline cache, threads=" + threadsDesc + ")...");
                        SetWarmupUiState(true, "Pipelines completed: 0 / " + listedTarget.ToString("N0", CultureInfo.InvariantCulture) + " (0%)  \u2022  Elapsed: 00:00", "ETA: Calculating...", 0, "FgPrimary");
                        SetStatusText(lblPlayFeedback, "Warming up shaders & pipelines...", "WarnAmber");
                        SetStatusText(lblSetupFeedback, "Warming up shaders & pipelines...", "WarnAmber");
                        StartWarmupTimer();
                        RefreshAll();

                        p.Start();
                        p.BeginOutputReadLine();
                        p.BeginErrorReadLine();
                    }
                    catch (Exception ex)
                    {
                        lock (warmupLock)
                        {
                            warmupProcess = null;
                            warmupRunning = false;
                        }
                        StopWarmupTimer();
                        SetWarmupUiState(false, "Warmup failed to start: " + ex.Message, "", 0, "ErrRed");
                        MessageBox.Show("Could not start shader warmup:\n" + ex.Message, "Warmup Error", MessageBoxButton.OK, MessageBoxImage.Error);
                        RefreshAll();
                    }
                }));
            }
            catch
            {
                lock (warmupLock)
                {
                    warmupRunning = false;
                }
            }
        });
    }

    private void OnWarmupLogLine(string line)
    {
        try
        {
            // Parse exact queued count if emitted: listed=83522 queued=83522
            Match mq = Regex.Match(line, @"queued=(\d+)");
            if (mq.Success)
            {
                long qVal;
                if (long.TryParse(mq.Groups[1].Value, out qVal) && qVal > 100)
                {
                    lock (warmupLock)
                    {
                        warmupTotalTarget = qVal;
                    }
                }
            }

            bool finishedHold = line.IndexOf("every queued one is made", StringComparison.OrdinalIgnoreCase) >= 0;

            Dispatcher.BeginInvoke(new Action(delegate
            {
                AppendWarmupLog(line);
                if (finishedHold && warmupRunning)
                {
                    long doneTotal = warmupTotalTarget;
                    int elapsedSec = Math.Max(1, (int)(DateTime.UtcNow - warmupStartUtc).TotalSeconds);
                    StopWarmupTimer();
                    CloseWarmupProcessCleanly();
                    SetWarmupUiState(true, "Warmup complete: " + doneTotal.ToString("N0", CultureInfo.InvariantCulture) + " / " + doneTotal.ToString("N0", CultureInfo.InvariantCulture) + " (100%) in " + FormatMmSs(elapsedSec), "", 100, "OkGreen");
                    SetStatusText(lblPlayFeedback, "Shader & pipeline warmup complete! Ready to play.", "OkGreen");
                    SetStatusText(lblSetupFeedback, "Shader & pipeline warmup complete! Ready to play.", "OkGreen");
                    TriggerCacheSizeScan();
                    RefreshAll();
                }
            }));
        }
        catch { }
    }

    private void CloseWarmupProcessCleanly()
    {
        Process target = null;
        lock (warmupLock)
        {
            target = warmupProcess;
            warmupRunning = false;
        }
        if (target == null) return;
        ThreadPool.QueueUserWorkItem(delegate
        {
            try
            {
                Thread.Sleep(1200);
                if (!target.HasExited)
                {
                    target.CloseMainWindow();
                    if (!target.WaitForExit(3000) && !target.HasExited)
                        target.Kill();
                }
            }
            catch { }
        });
    }

    private void OnWarmupExited(int exitCode)
    {
        try
        {
            Dispatcher.BeginInvoke(new Action(delegate
            {
                bool wasRunning;
                long totalTarget;
                int elapsedSec = Math.Max(0, (int)(DateTime.UtcNow - warmupStartUtc).TotalSeconds);
                lock (warmupLock)
                {
                    wasRunning = warmupRunning;
                    totalTarget = warmupTotalTarget;
                    if (warmupProcess != null)
                    {
                        try { warmupProcess.Dispose(); } catch { }
                        warmupProcess = null;
                    }
                    warmupRunning = false;
                }
                StopWarmupTimer();
                if (wasRunning)
                {
                    if (exitCode == 0)
                    {
                        SetWarmupUiState(true, "Warmup complete: " + totalTarget.ToString("N0", CultureInfo.InvariantCulture) + " pipelines verified (" + FormatMmSs(elapsedSec) + ")", "", 100, "OkGreen");
                        SetStatusText(lblPlayFeedback, "Shader & pipeline warmup complete! Ready to play.", "OkGreen");
                        SetStatusText(lblSetupFeedback, "Shader & pipeline warmup complete!", "OkGreen");
                    }
                    else
                    {
                        SetWarmupUiState(true, "Warmup stopped (exit " + exitCode + ") after " + FormatMmSs(elapsedSec), "", 0, "WarnAmber");
                        SetStatusText(lblPlayFeedback, "Warmup exited (code " + exitCode + "). Check Setup warmup log.", "WarnAmber");
                        SetStatusText(lblSetupFeedback, "Warmup exited (code " + exitCode + ").", "WarnAmber");
                    }
                }
                TriggerCacheSizeScan();
                RefreshAll();
            }));
        }
        catch { }
    }

    private void StartWarmupTimer()
    {
        StopWarmupTimer();
        warmupTimer = new DispatcherTimer();
        warmupTimer.Interval = TimeSpan.FromSeconds(1);
        warmupTimer.Tick += delegate { PollWarmupProgress(); };
        warmupTimer.Start();
    }

    private void PollWarmupProgress()
    {
        if (!warmupRunning) { StopWarmupTimer(); return; }
        if (warmupCountingBlobs) return;
        warmupCountingBlobs = true;

        string blobsDir = System.IO.Path.Combine(baseDir, "cache", "pipelines", "blobs");
        ThreadPool.QueueUserWorkItem(delegate
        {
            long blobsNow = CountFilesQuick(blobsDir);
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    warmupCountingBlobs = false;
                    if (!warmupRunning) return;

                    DateTime now = DateTime.UtcNow;
                    double elapsed = (now - warmupStartUtc).TotalSeconds;
                    double dt = Math.Max(0.2, (now - warmupLastSampleUtc).TotalSeconds);

                    long newBlobs = Math.Max(0, blobsNow - warmupStartBlobs);
                    // On warm runs where blobs already existed on disk, report total verified/present up to target
                    long effectiveDone = (warmupStartBlobs > 1000) ? Math.Min(warmupTotalTarget, Math.Max(newBlobs, blobsNow)) : newBlobs;
                    if (effectiveDone > warmupTotalTarget && warmupTotalTarget > 0)
                        warmupTotalTarget = effectiveDone;

                    long delta = Math.Max(0, blobsNow - warmupLastBlobs);
                    warmupLastBlobs = blobsNow;
                    warmupLastSampleUtc = now;
                    warmupCurrentDone = effectiveDone;

                    double pct = warmupTotalTarget > 0 ? Math.Min(99.0, (effectiveDone * 100.0) / warmupTotalTarget) : 0.0;
                    double instRate = delta / dt;
                    double avgRate = elapsed > 0.5 ? (newBlobs / elapsed) : 0.0;
                    double sampleRate = (instRate > 0.1) ? (0.4 * instRate + 0.6 * avgRate) : avgRate;
                    if (sampleRate > 0.05)
                    {
                        if (warmupSmoothedRate <= 0.0) warmupSmoothedRate = sampleRate;
                        else warmupSmoothedRate = 0.25 * sampleRate + 0.75 * warmupSmoothedRate;
                    }

                    string etaText = "ETA: Calculating...";
                    if (elapsed >= 5.0 && pct > 1.0 && warmupSmoothedRate > 0.05 && effectiveDone < warmupTotalTarget)
                    {
                        long remaining = warmupTotalTarget - effectiveDone;
                        int etaSecs = Math.Max(1, (int)Math.Round(remaining / warmupSmoothedRate));
                        etaText = "ETA: ~" + FormatMmSs(etaSecs);
                    }

                    string statusText = "Pipelines completed: " + effectiveDone.ToString("N0", CultureInfo.InvariantCulture)
                        + " / " + warmupTotalTarget.ToString("N0", CultureInfo.InvariantCulture)
                        + " (" + pct.ToString("0", CultureInfo.InvariantCulture) + "%)  \u2022  Elapsed: " + FormatMmSs((int)elapsed);

                    SetWarmupUiState(true, statusText, etaText, pct, "FgPrimary");
                }));
            }
            catch
            {
                warmupCountingBlobs = false;
            }
        });
    }

    private void SetWarmupUiState(bool showPlayCard, string statusText, string etaText, double pct, string colorRes)
    {
        if (cardPlayWarmup != null)
            cardPlayWarmup.Visibility = showPlayCard ? Visibility.Visible : Visibility.Collapsed;
        if (lblPlayWarmupStatus != null) SetStatusText(lblPlayWarmupStatus, statusText, colorRes);
        if (lblPlayWarmupEta != null) lblPlayWarmupEta.Text = etaText;
        if (pbPlayWarmup != null) pbPlayWarmup.Value = Math.Max(0, Math.Min(100, pct));

        if (lblSetupWarmupStatus != null) SetStatusText(lblSetupWarmupStatus, statusText, colorRes);
        if (lblSetupWarmupEta != null) lblSetupWarmupEta.Text = etaText;
        if (pbSetupWarmup != null) pbSetupWarmup.Value = Math.Max(0, Math.Min(100, pct));
    }

    private static string FormatMmSs(int totalSeconds)
    {
        if (totalSeconds < 0) totalSeconds = 0;
        int hrs = totalSeconds / 3600;
        int mins = (totalSeconds % 3600) / 60;
        int secs = totalSeconds % 60;
        if (hrs > 0)
            return hrs.ToString(CultureInfo.InvariantCulture) + ":" + mins.ToString("00", CultureInfo.InvariantCulture) + ":" + secs.ToString("00", CultureInfo.InvariantCulture);
        return mins.ToString("00", CultureInfo.InvariantCulture) + ":" + secs.ToString("00", CultureInfo.InvariantCulture);
    }

    private static long CountFilesQuick(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
        long count = 0;
        Stack<DirectoryInfo> stack = new Stack<DirectoryInfo>();
        try { stack.Push(new DirectoryInfo(dir)); }
        catch { return 0; }

        while (stack.Count > 0)
        {
            DirectoryInfo cur = stack.Pop();
            try
            {
                foreach (FileInfo f in cur.EnumerateFiles())
                    count++;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch { }

            try
            {
                foreach (DirectoryInfo sub in cur.EnumerateDirectories())
                    stack.Push(sub);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch { }
        }
        return count;
    }

    private static long EstimateListedPipelinesCount(string createdBinPath)
    {
        if (!File.Exists(createdBinPath)) return 0;
        try
        {
            long count = 0;
            using (FileStream fs = new FileStream(createdBinPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (BinaryReader br = new BinaryReader(fs))
            {
                if (fs.Length < 8) return 0;
                fs.Seek(8, SeekOrigin.Begin); // skip "VICPSOS1"
                while (fs.Position + 4 <= fs.Length)
                {
                    uint len = br.ReadUInt32();
                    if (fs.Position + len > fs.Length) break;
                    fs.Seek(len, SeekOrigin.Current);
                    count++;
                }
            }
            return count;
        }
        catch { return 0; }
    }

    private void StopWarmupTimer()
    {
        if (warmupTimer != null)
        {
            try { warmupTimer.Stop(); } catch { }
            warmupTimer = null;
        }
    }

    private void StopWarmupIfRunning()
    {
        StopWarmupTimer();
        lock (warmupLock)
        {
            if (warmupProcess != null)
            {
                try
                {
                    if (!warmupProcess.HasExited)
                        warmupProcess.Kill();
                }
                catch { }
                try { warmupProcess.Dispose(); } catch { }
                warmupProcess = null;
            }
            warmupRunning = false;
        }
    }

    private void AppendWarmupLog(string line)
    {
        if (txtWarmupLog == null) return;
        if (txtWarmupLog.Text.Length > 24000)
            txtWarmupLog.Clear();
        txtWarmupLog.AppendText(line + Environment.NewLine);
        txtWarmupLog.ScrollToEnd();
    }

    // ==================== LAUNCH GAME ====================
    private bool HasXeSsSrDll()
    {
        string binDir = System.IO.Path.Combine(baseDir, "bin");
        string xessDir = System.IO.Path.Combine(binDir, "xess");
        return File.Exists(System.IO.Path.Combine(xessDir, "libxess.dll"))
            || File.Exists(System.IO.Path.Combine(binDir, "libxess.dll"));
    }

    private bool HasXeSsFgDlls(out bool hasFgDll, out bool hasXellDll)
    {
        string binDir = System.IO.Path.Combine(baseDir, "bin");
        string xessDir = System.IO.Path.Combine(binDir, "xess");
        hasFgDll = File.Exists(System.IO.Path.Combine(xessDir, "libxess_fg.dll"))
            || File.Exists(System.IO.Path.Combine(binDir, "libxess_fg.dll"));
        hasXellDll = File.Exists(System.IO.Path.Combine(xessDir, "libxell.dll"))
            || File.Exists(System.IO.Path.Combine(binDir, "libxell.dll"));
        return hasFgDll && hasXellDll;
    }

    private static string BuildMissingXessNotice(bool needSr, bool needFg, bool hasSrDll, bool hasFgDll, bool hasXellDll)
    {
        List<string> missing = new List<string>();
        if (needSr && !hasSrDll) missing.Add("libxess.dll");
        if (needFg && !hasFgDll) missing.Add("libxess_fg.dll");
        if (needFg && !hasXellDll) missing.Add("libxell.dll");
        if (missing.Count == 0) return "";
        string targetDesc = needSr && needFg ? "Intel XeSS Upscaler & FG"
            : (needSr ? "Intel XeSS Super Resolution" : "XeSS Frame Generation");
        return "XeSS DLLs missing \u2014 place " + string.Join(", ", missing.ToArray()) + " in bin\\xess\\ to enable " + targetDesc + ".";
    }

    private async Task<Tuple<bool, string>> DownloadXessDllsAsync(string targetBaseDir)
    {
        if (IsDllBusy())
            return Tuple.Create(false, "Another DLL download is already in progress.");

        xessDownloadRunning = true;
        dllDownloadRunning = true;
        RefreshAll();
        string tempWork = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SanAmdXess_" + Guid.NewGuid().ToString("N"));
        try
        {
            List<ManagedDllSpec> xessSpecs = new List<ManagedDllSpec>();
            for (int i = 0; i < ManagedDllSpecs.Length; i++)
            {
                if (ManagedDllSpecs[i].Group == ManagedDllGroup.XeSs)
                    xessSpecs.Add(ManagedDllSpecs[i]);
            }

            await Task.Run(new Action(delegate
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;
                Directory.CreateDirectory(tempWork);
                InstallXeSsDllsFromArchive(targetBaseDir, xessSpecs, tempWork, null);
            }));

            return Tuple.Create(true, (string)null);
        }
        catch (Exception ex)
        {
            return Tuple.Create(false, ex.Message);
        }
        finally
        {
            try { if (Directory.Exists(tempWork)) Directory.Delete(tempWork, true); } catch { }
            xessDownloadRunning = false;
            dllDownloadRunning = false;
        }
    }

    private async Task RunXessDownloadFromUiAsync(bool launchAfter)
    {
        if (IsDllBusy()) return;

        if (btnPlayDownloadXess != null)
        {
            btnPlayDownloadXess.IsEnabled = false;
            btnPlayDownloadXess.Content = "Downloading...";
        }
        SetStatusText(lblPlayFeedback, "Downloading Intel XeSS v3.0.2 DLLs into bin\\xess\\...", "FgSecondary");

        Tuple<bool, string> res = await DownloadXessDllsAsync(baseDir);

        if (btnPlayDownloadXess != null)
        {
            btnPlayDownloadXess.IsEnabled = true;
            btnPlayDownloadXess.Content = "Download XeSS";
        }

        bool hasSr = HasXeSsSrDll();
        bool xFgOk, xEllOk;
        bool hasFg = HasXeSsFgDlls(out xFgOk, out xEllOk);
        bool needSr = string.Equals(GetF10Value("upscaler"), "xess", StringComparison.OrdinalIgnoreCase);
        bool needFg = string.Equals(GetQuickFrameGenChoice(), "xess", StringComparison.OrdinalIgnoreCase);
        bool neededOk = (!needSr || hasSr) && (!needFg || hasFg);
        if (cardPlayXessNotice != null && lblPlayXessNoticeText != null)
        {
            if (neededOk)
            {
                cardPlayXessNotice.Visibility = Visibility.Collapsed;
            }
            else
            {
                lblPlayXessNoticeText.Text = BuildMissingXessNotice(needSr, needFg, hasSr, xFgOk, xEllOk);
                cardPlayXessNotice.Visibility = Visibility.Visible;
            }
        }

        if (res.Item1 && hasSr && hasFg)
        {
            SetStatusText(lblPlayFeedback, "Intel XeSS v3.0.2 DLLs installed to bin\\xess\\.", "OkGreen");
            RefreshAll();
            if (launchAfter) LaunchGame();
        }
        else
        {
            RefreshAll();
            string err = string.IsNullOrEmpty(res.Item2) ? "DLL verification failed." : res.Item2;
            SetStatusText(lblPlayFeedback, "XeSS download failed: " + err, "WarnAmber");
            if (launchAfter)
                MessageBox.Show("Failed to download XeSS v3.0.2 DLLs:\n" + err, "XeSS Download Failed", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private int PromptMissingXessOnPlay(string noticeText)
    {
        int choice = 0;
        Window dlg = new Window
        {
            Title = "XeSS DLLs Missing",
            Owner = this,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight,
            ShowInTaskbar = false,
            MinWidth = 420,
            MaxWidth = 500
        };
        if (this.Resources != null)
            dlg.Resources.MergedDictionaries.Add(this.Resources);
        dlg.SetResourceReference(Window.BackgroundProperty, "BgApp");

        StackPanel root = new StackPanel { Margin = new Thickness(20, 18, 20, 18) };
        TextBlock body = new TextBlock
        {
            Text = noticeText + "\n\nDownload Intel XeSS v3.0.2 DLLs (libxess.dll, libxess_fg.dll, and libxell.dll) into bin\\xess\\ now?",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Margin = new Thickness(0, 0, 0, 16)
        };
        body.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        root.Children.Add(body);

        StackPanel btns = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right
        };

        Button btnDlPlay = MakeButton("Download & Play", "Accent", "AccentFg", 132, 34, 12.5, true);
        btnDlPlay.Margin = new Thickness(0, 0, 8, 0);
        btnDlPlay.IsDefault = true;
        btnDlPlay.Click += delegate { choice = 1; dlg.DialogResult = true; };

        Button btnAnyway = MakeButton("Launch Anyway", "BgInput", "FgPrimary", 120, 34, 12.5, false);
        btnAnyway.Margin = new Thickness(0, 0, 8, 0);
        btnAnyway.Click += delegate { choice = 2; dlg.DialogResult = true; };

        Button btnCancel = MakeButton("Cancel", "BgInput", "FgPrimary", 82, 34, 12.5, false);
        btnCancel.IsCancel = true;
        btnCancel.Click += delegate { choice = 0; dlg.DialogResult = false; };

        btns.Children.Add(btnDlPlay);
        btns.Children.Add(btnAnyway);
        btns.Children.Add(btnCancel);
        root.Children.Add(btns);

        dlg.Content = root;
        dlg.ShowDialog();
        return choice;
    }

    private static void FocusProcessWindow(Process p)
    {
        if (p == null) return;
        try
        {
            p.Refresh();
            IntPtr hWnd = p.MainWindowHandle;
            if (hWnd != IntPtr.Zero)
            {
                if (IsIconic(hWnd)) ShowWindow(hWnd, SW_RESTORE);
                SetForegroundWindow(hWnd);
            }
        }
        catch { }
    }

    private bool TryFocusExistingGameProcess()
    {
        lock (activeGameLock)
        {
            if (activeGameProcess != null)
            {
                try
                {
                    if (!activeGameProcess.HasExited)
                    {
                        FocusProcessWindow(activeGameProcess);
                        return true;
                    }
                }
                catch { }
                activeGameProcess = null;
            }
        }

        Process[] existing = null;
        try
        {
            existing = Process.GetProcessesByName("larp");
            for (int i = 0; i < existing.Length; i++)
            {
                Process p = existing[i];
                try
                {
                    if (!p.HasExited)
                    {
                        FocusProcessWindow(p);
                        return true;
                    }
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            if (existing != null)
            {
                for (int i = 0; i < existing.Length; i++)
                {
                    try { existing[i].Dispose(); } catch { }
                }
            }
        }
        return false;
    }

    private void RestorePlayButtonUi()
    {
        if (btnPlayPrimary == null) return;
        if (startupDiscoveryPending)
        {
            btnPlayPrimary.IsEnabled = false;
            btnPlayPrimary.Content = "Detecting...";
            btnPlayPrimary.ToolTip = "Detecting GPU hardware and game installation...";
            return;
        }
        bool exeOk = !string.IsNullOrEmpty(gameExe) && File.Exists(gameExe);
        btnPlayPrimary.IsEnabled = true;
        btnPlayPrimary.Content = exeOk ? "Play GTA VI" : "Select Game Folder";
        btnPlayPrimary.ToolTip = exeOk
            ? "Launch GTA VI via San AMD-Enhanced runtime"
            : "Game folder not configured yet \u2014 click to open Setup";
    }

    private void ApplyViseRuntimeState(string binDir, bool throwOnError)
    {
        try
        {
            if (string.IsNullOrEmpty(binDir) || !Directory.Exists(binDir)) return;
            string xinputActive = System.IO.Path.Combine(binDir, "xinput1_4.dll");
            string xinputDisabled = System.IO.Path.Combine(binDir, "xinput1_4.dll.disabled");
            string pluginsDir = System.IO.Path.Combine(binDir, "plugins");

            if (viseModMenu)
            {
                if (!File.Exists(xinputActive) && File.Exists(xinputDisabled))
                {
                    File.Move(xinputDisabled, xinputActive);
                }
                else if (File.Exists(xinputActive) && File.Exists(xinputDisabled))
                {
                    File.Delete(xinputDisabled);
                }
                string mnkActive = System.IO.Path.Combine(pluginsDir, "vise-mnk.asi");
                if (File.Exists(mnkActive))
                {
                    string mnkDisabledDir = System.IO.Path.Combine(pluginsDir, "disabled");
                    Directory.CreateDirectory(mnkDisabledDir);
                    string mnkDisabled = System.IO.Path.Combine(mnkDisabledDir, "vise-mnk.asi");
                    if (File.Exists(mnkDisabled)) File.Delete(mnkDisabled);
                    File.Move(mnkActive, mnkDisabled);
                }
                string viseIni = System.IO.Path.Combine(binDir, "vise.ini");
                if (!File.Exists(viseIni))
                {
                    File.WriteAllText(viseIni,
                        "[vise]\r\ntick_hz = 60\r\nlog_level = info\r\nenable_luau_watch = true\r\n",
                        new UTF8Encoding(false));
                }
                Directory.CreateDirectory(pluginsDir);
                string menuSettingsPath = System.IO.Path.Combine(pluginsDir, "vise-menu-settings.json");
                if (!File.Exists(menuSettingsPath))
                {
                    File.WriteAllText(menuSettingsPath,
                        "{\n  \"ui\": {\n    \"theme\": 5,\n    \"toggle_vk\": 118\n  }\n}\n",
                        new UTF8Encoding(false));
                }
            }
            else
            {
                if (File.Exists(xinputActive))
                {
                    if (File.Exists(xinputDisabled)) File.Delete(xinputDisabled);
                    File.Move(xinputActive, xinputDisabled);
                }
            }
        }
        catch
        {
            if (throwOnError) throw;
        }
    }

    private void ApplySpotifyRadioRuntimeState(string rootDir, bool throwOnError)
    {
        try
        {
            if (string.IsNullOrEmpty(rootDir)) return;
            string modsDir = System.IO.Path.Combine(rootDir, "mods");
            if (!Directory.Exists(modsDir)) return;
            string radioActive = System.IO.Path.Combine(modsDir, "vi_radio.asi");
            string radioDisabled = System.IO.Path.Combine(modsDir, "vi_radio.asi.disabled");

            if (spotifyRadio)
            {
                if (!File.Exists(radioActive) && File.Exists(radioDisabled))
                {
                    File.Move(radioDisabled, radioActive);
                }
                else if (File.Exists(radioActive) && File.Exists(radioDisabled))
                {
                    File.Delete(radioDisabled);
                }
            }
            else
            {
                if (File.Exists(radioActive))
                {
                    if (File.Exists(radioDisabled)) File.Delete(radioDisabled);
                    File.Move(radioActive, radioDisabled);
                }
            }
        }
        catch
        {
            if (throwOnError) throw;
        }
    }

    private void LaunchGame()
    {
        if (startupDiscoveryPending || isLaunchingGame) return;
        if (updateInstallRunning)
        {
            SetStatusText(lblPlayFeedback, "An update is currently being installed. Please wait until it finishes.", "WarnAmber");
            return;
        }
        if (TryFocusExistingGameProcess())
        {
            SetStatusText(lblPlayFeedback, "Game is already running.", "WarnAmber");
            return;
        }

        isLaunchingGame = true;
        if (btnPlayPrimary != null)
        {
            btnPlayPrimary.IsEnabled = false;
            btnPlayPrimary.Content = "Launching...";
        }

        bool started = false;
        try
        {
        string binDir = System.IO.Path.Combine(baseDir, "bin");
        string larpExe = System.IO.Path.Combine(binDir, "larp.exe");
        string shaderDir = System.IO.Path.Combine(binDir, "shader-replace");
        string fsrDir = System.IO.Path.Combine(binDir, "fsr");
        string xessDir = System.IO.Path.Combine(binDir, "xess");
        string cacheDir = System.IO.Path.Combine(baseDir, "cache");
        string dataDir = System.IO.Path.Combine(baseDir, "data");

        if (IsInsideLarpSourceRepo(baseDir))
        {
            MessageBox.Show(
                "SanLauncher is running inside a larp source repository (.larp-root detected).\n" +
                "larp.exe refuses to write cache/data inside the source tree.\n\n" +
                "Run SanLauncher.exe from an external folder such as C:\\Games\\Llama-Runtime or the installed location.",
                "Invalid Runtime Location",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (string.IsNullOrEmpty(gameExe) || !File.Exists(gameExe))
        {
            MessageBox.Show("Select your unpacked game directory (containing game_scarlett_master.exe) in the Setup tab first.", "Game Directory Missing", MessageBoxButton.OK, MessageBoxImage.Warning);
            SwitchTab("Setup");
            return;
        }
        if (!File.Exists(larpExe))
        {
            MessageBox.Show("Required bin\\larp.exe is missing. Check the Setup tab.", "Incomplete Install", MessageBoxButton.OK, MessageBoxImage.Error);
            SwitchTab("Setup");
            return;
        }
        bool d3dOk, d3dMismatch;
        string d3dLabel, d3dTag;
        InspectAgilitySdk(out d3dOk, out d3dMismatch, out d3dLabel, out d3dTag);
        if (!d3dOk)
        {
            MessageBoxResult r = MessageBox.Show(
                d3dLabel + "\n\nLaunching without the exact matching x64 Agility SDK (" + ExpectedAgilityPackageVersion + ") causes 0x887e0003 crashes.\n\nDownload and install it into bin\\D3D12\\ now?",
                d3dMismatch ? "Agility SDK Version Mismatch" : "Agility SDK Missing",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            SwitchTab("Setup");
            if (r == MessageBoxResult.Yes) StartMissingDllDownload();
            return;
        }

        EnsureWindowsHighPerformanceGpuPreference(larpExe);
        EnsureCacheBuildStamp(true);
        if (!CheckHardwareGuardrail())
            return;
        if (!CheckRdna2And8GbBootGuards())
            return;
        if (!CheckPagefilePreflight())
            return;

        bool needSr = string.Equals(GetF10Value("upscaler"), "xess", StringComparison.OrdinalIgnoreCase);
        bool needFg = string.Equals(GetQuickFrameGenChoice(), "xess", StringComparison.OrdinalIgnoreCase);
        bool xSrOk = HasXeSsSrDll();
        bool xFgOk, xEllOk;
        bool xFgBothOk = HasXeSsFgDlls(out xFgOk, out xEllOk);
        if ((needSr && !xSrOk) || (needFg && !xFgBothOk))
        {
            int xessChoice = PromptMissingXessOnPlay(BuildMissingXessNotice(needSr, needFg, xSrOk, xFgOk, xEllOk));
            if (xessChoice == 1)
            {
                Dispatcher.BeginInvoke(new Action(async delegate { await RunXessDownloadFromUiAsync(true); }));
                return;
            }
            if (xessChoice == 0)
                return;
        }

        if (TryFocusExistingGameProcess())
        {
            SetStatusText(lblPlayFeedback, "Game is already running.", "WarnAmber");
            return;
        }

        string logsDir = System.IO.Path.Combine(baseDir, "logs");
        string playLogPath = System.IO.Path.Combine(logsDir, "play.log");
        string prevPlayLogPath = System.IO.Path.Combine(logsDir, "play.prev.log");
        try
        {
            Directory.CreateDirectory(cacheDir);
            Directory.CreateDirectory(dataDir);
            Directory.CreateDirectory(logsDir);
            if (File.Exists(playLogPath))
            {
                try
                {
                    if (File.Exists(prevPlayLogPath)) File.Delete(prevPlayLogPath);
                    File.Move(playLogPath, prevPlayLogPath);
                }
                catch { }
            }
            SaveLauncherConfig();
            SaveSettingsIni();
            ApplyViseRuntimeState(binDir, true);
            ApplySpotifyRadioRuntimeState(baseDir, true);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not prepare runtime folders:\n" + ex.Message, "Launch Preparation Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        string args = "run --execute \"" + gameExe + "\" --console " + GetLaunchConsoleArg();
        if (streamBudget != "Auto") args += " --stream-budget " + streamBudget;
        if (skipIntro) args += " -- -skipToIIS";

        ProcessStartInfo psi = new ProcessStartInfo();
        psi.FileName = larpExe;
        psi.Arguments = args;
        psi.WorkingDirectory = binDir;
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;

        if (fpsCap == "Default (F10)") psi.EnvironmentVariables.Remove("LARP_FRAME_RATE");
        else psi.EnvironmentVariables["LARP_FRAME_RATE"] = fpsCap;

        bool isUltraQualityActive = !string.Equals(GetF10Value("upscaler"), "off", StringComparison.OrdinalIgnoreCase) &&
            (upscalerUltraQuality || string.Equals(GetF10Value("upscaler_mode"), "ultra quality", StringComparison.OrdinalIgnoreCase));
        if (isUltraQualityActive)
            psi.EnvironmentVariables["LARP_UPSCALER_SCALE"] = "0.7692";
        else
            psi.EnvironmentVariables.Remove("LARP_UPSCALER_SCALE");

        bool effectiveHwRt = hwRt || string.Equals(consoleMode, "ps5-pro", StringComparison.OrdinalIgnoreCase);
        psi.EnvironmentVariables["LARP_HW_RT"] = effectiveHwRt ? "1" : "0";
        if (string.IsNullOrEmpty(selectedAdapter) || string.Equals(selectedAdapter, "Auto", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables.Remove("LARP_ADAPTER");
        else
            psi.EnvironmentVariables["LARP_ADAPTER"] = selectedAdapter;
        psi.EnvironmentVariables["LARP_DISPLAY_MODE"] = displayMode;
        ApplyAmdGpuGuardrails(psi);
        ApplyWave1To6EnvVars(psi);

        // 4-Way Input Mode env vars (Auto | KBM | Xbox | PlayStation)
        psi.EnvironmentVariables.Remove("LARP_CONTROLS");
        psi.EnvironmentVariables.Remove("LARP_MNK");
        psi.EnvironmentVariables.Remove("LARP_PROMPTS");
        psi.EnvironmentVariables.Remove("LARP_MOUSE_SENS");
        psi.EnvironmentVariables.Remove("LARP_MOUSE_INVERT_Y");
        psi.EnvironmentVariables.Remove("LARP_CONTROLS_INI");
        psi.EnvironmentVariables.Remove("LARP_DS_TRIGGERS");
        psi.EnvironmentVariables.Remove("LARP_DS_LIGHTBAR");

        if (inputMode == "kbm")
        {
            psi.EnvironmentVariables["LARP_CONTROLS"] = "mnk";
            psi.EnvironmentVariables["LARP_MNK"] = "1";
            psi.EnvironmentVariables["LARP_PROMPTS"] = "keys";
            if (!string.IsNullOrEmpty(mouseSensitivity))
                psi.EnvironmentVariables["LARP_MOUSE_SENS"] = mouseSensitivity;
            psi.EnvironmentVariables["LARP_MOUSE_INVERT_Y"] = mouseInvertY ? "1" : "0";
            string effectiveControlsIni = GetEffectiveControlsIniPath();
            if (!string.IsNullOrEmpty(effectiveControlsIni))
                psi.EnvironmentVariables["LARP_CONTROLS_INI"] = effectiveControlsIni;
        }
        else if (inputMode == "xbox")
        {
            psi.EnvironmentVariables["LARP_CONTROLS"] = "pad";
            psi.EnvironmentVariables["LARP_MNK"] = "0";
            psi.EnvironmentVariables["LARP_PROMPTS"] = "xbox";
        }
        else if (inputMode == "playstation")
        {
            psi.EnvironmentVariables["LARP_CONTROLS"] = "pad";
            psi.EnvironmentVariables["LARP_MNK"] = "0";
            psi.EnvironmentVariables["LARP_PROMPTS"] = "playstation";
            ApplyDualSenseEnvVars(psi);
        }
        else
        {
            psi.EnvironmentVariables["LARP_CONTROLS"] = "auto";
            if (!string.IsNullOrEmpty(mouseSensitivity))
                psi.EnvironmentVariables["LARP_MOUSE_SENS"] = mouseSensitivity;
            psi.EnvironmentVariables["LARP_MOUSE_INVERT_Y"] = mouseInvertY ? "1" : "0";
            string effectiveControlsIni = GetEffectiveControlsIniPath();
            if (!string.IsNullOrEmpty(effectiveControlsIni))
                psi.EnvironmentVariables["LARP_CONTROLS_INI"] = effectiveControlsIni;
            ApplyDualSenseEnvVars(psi);
        }

        // HDR10 & Paper White / Peak Nits (synced with settings.ini)
        psi.EnvironmentVariables["LARP_HDR"] = hdrEnabled ? "1" : "0";
        psi.EnvironmentVariables["LARP_DEPTH_OF_FIELD"] = depthOfField ? "1" : "0";
        psi.EnvironmentVariables["LARP_ULTIMATE_PACK"] = ultimatePack ? "1" : "0";
        psi.EnvironmentVariables["LARP_VICE_CITY_PACK"] = viceCityPack ? "1" : "0";
        List<string> ownedPacks = new List<string>();
        if (ultimatePack) ownedPacks.Add("9PN4LLBR8RCH");
        if (viceCityPack) ownedPacks.Add("9PLVSSH8849X");
        if (ownedPacks.Count > 0)
            psi.EnvironmentVariables["LARP_OWNED"] = string.Join(",", ownedPacks.ToArray());
        else
            psi.EnvironmentVariables.Remove("LARP_OWNED");
        string hdrPaperWhite = GetF10Value("hdr_paper_white");
        if (!string.Equals(hdrPaperWhite, "default", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_HDR_PAPER_WHITE"] = hdrPaperWhite;
        else
            psi.EnvironmentVariables.Remove("LARP_HDR_PAPER_WHITE");
        string hdrPeakNits = GetF10Value("hdr_peak_nits");
        if (!string.Equals(hdrPeakNits, "default", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_HDR_MAX_NITS"] = hdrPeakNits;
        else
            psi.EnvironmentVariables.Remove("LARP_HDR_MAX_NITS");

        // Frame Generation, Frame Generator & Anti-Lag 2 / Anti-Lag 2 FG signals
        string fgMode = GetF10Value("frame_generation");
        if (!string.Equals(fgMode, "default", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_FRAME_GENERATION"] = fgMode;
        else
            psi.EnvironmentVariables.Remove("LARP_FRAME_GENERATION");

        string fgBackend = GetF10Value("frame_generator");
        if (!string.Equals(fgBackend, "default", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_FRAME_GENERATOR"] = fgBackend;
        else
            psi.EnvironmentVariables.Remove("LARP_FRAME_GENERATOR");

        if (Directory.Exists(xessDir))
            psi.EnvironmentVariables["LARP_XESS_PATH"] = xessDir;
        else
            psi.EnvironmentVariables.Remove("LARP_XESS_PATH");

        string antiLagVal = GetF10Value("antilag2");
        if (string.Equals(antiLagVal, "on", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_ANTILAG2"] = "1";
        else if (string.Equals(antiLagVal, "off", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_ANTILAG2"] = "0";
        else
            psi.EnvironmentVariables.Remove("LARP_ANTILAG2");

        if (antiLag2Fg)
            psi.EnvironmentVariables["LARP_ANTILAG2_FG"] = "1";
        else
            psi.EnvironmentVariables.Remove("LARP_ANTILAG2_FG");
        psi.EnvironmentVariables["LARP_EVEN_PACING"] = evenPacing ? "1" : "0";
        psi.EnvironmentVariables["LARP_COMPILE_ASYNC"] = asyncCompile ? "1" : "0";
        psi.EnvironmentVariables["LARP_SKIP_EMPTY_LISTS"] = skipEmpty ? "1" : "0";
        bool constrainedMem = (detectedVramMb > 0 && detectedVramMb <= 8192) || (detectedRamMb > 0 && detectedRamMb <= 16896);
        if (!psi.EnvironmentVariables.ContainsKey("LARP_SWAP_BUFFERS"))
            psi.EnvironmentVariables["LARP_SWAP_BUFFERS"] = constrainedMem ? "2" : "3";
        if (string.Equals(dynamicVram, "On", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_DYNAMIC_VRAM"] = "1";
        else if (string.Equals(dynamicVram, "Off", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_DYNAMIC_VRAM"] = "0";
        else
            psi.EnvironmentVariables.Remove("LARP_DYNAMIC_VRAM");
        psi.EnvironmentVariables["LARP_PERF_OVERLAY"] = perfOverlay ? "1" : "0";

        psi.EnvironmentVariables["LARP_PIPELINE_HOLD"] = holdAll ? "all" : "drawn";

        if (preloadThreads == "Auto") psi.EnvironmentVariables.Remove("LARP_PRELOAD_THREADS");
        else psi.EnvironmentVariables["LARP_PRELOAD_THREADS"] = preloadThreads;

        ApplyCpuProfileEnvVars(psi, constrainedMem);

        psi.EnvironmentVariables["LARP_PIPELINE_WAIT_MS"] = (asyncCompile || psoWait == "0") ? "0" : psoWait;

        if (bvhFences == "Auto") psi.EnvironmentVariables.Remove("LARP_BVH_FENCES");
        else psi.EnvironmentVariables["LARP_BVH_FENCES"] = bvhFences;

        ApplyDeveloperEnvVars(psi);

        if (disableWatchdog) psi.EnvironmentVariables["LARP_TITLE_WATCHDOG"] = "0";
        else psi.EnvironmentVariables.Remove("LARP_TITLE_WATCHDOG");

        if (silentAdvisor) psi.EnvironmentVariables["LARP_NO_ADVISOR"] = "1";
        else psi.EnvironmentVariables.Remove("LARP_NO_ADVISOR");

        if (Directory.Exists(fsrDir)) psi.EnvironmentVariables["LARP_FSR_PATH"] = fsrDir;
        if (Directory.Exists(shaderDir)) psi.EnvironmentVariables["LARP_SHADER_REPLACE"] = shaderDir;
        if (File.Exists(System.IO.Path.Combine(binDir, "SDL3.dll"))) psi.EnvironmentVariables["LARP_SDL_PATH"] = binDir;

        psi.EnvironmentVariables["LARP_GAME_DIR"] = gameDir;
        psi.EnvironmentVariables["LARP_CACHE_DIR"] = cacheDir;
        psi.EnvironmentVariables["LARP_DATA_DIR"] = dataDir;

        StreamWriter logWriter = null;
        ManualResetEvent logStreamsDone = null;
        System.Threading.Timer logFlushTimer = null;
        try
        {
            logWriter = new StreamWriter(new FileStream(playLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false), 16384);
            logWriter.AutoFlush = false;
            logStreamsDone = new ManualResetEvent(false);
            object logLock = new object();
            int openStreams = 2;
            bool logClosed = false;
            logFlushTimer = new System.Threading.Timer(delegate
            {
                lock (logLock)
                {
                    if (!logClosed && logWriter != null)
                    {
                        try { logWriter.Flush(); } catch { }
                    }
                }
            }, null, 250, 250);

            DataReceivedEventHandler onLogData = delegate(object sender, DataReceivedEventArgs e)
            {
                lock (logLock)
                {
                    if (e.Data == null)
                    {
                        openStreams--;
                        if (openStreams <= 0 && !logClosed)
                        {
                            logClosed = true;
                            try { if (logFlushTimer != null) logFlushTimer.Dispose(); } catch { }
                            try { if (logWriter != null) { logWriter.Flush(); logWriter.Dispose(); } } catch { }
                            try { logStreamsDone.Set(); } catch { }
                        }
                    }
                    else if (!logClosed && logWriter != null)
                    {
                        try { logWriter.WriteLine(e.Data); } catch { }
                    }
                }
            };

            Process proc = new Process();
            proc.StartInfo = psi;
            proc.EnableRaisingEvents = true;
            proc.OutputDataReceived += onLogData;
            proc.ErrorDataReceived += onLogData;
            proc.Exited += delegate
            {
                int exitCode = 0;
                try { exitCode = proc.ExitCode; } catch { }
                if (exitCode != 0 && !windowClosing)
                {
                    try { logStreamsDone.WaitOne(1000); } catch { }
                }
                lock (logLock)
                {
                    if (!logClosed && logWriter != null)
                    {
                        try { logWriter.Flush(); } catch { }
                    }
                    if (logFlushTimer != null)
                    {
                        try { logFlushTimer.Dispose(); } catch { }
                    }
                }
                lock (activeGameLock)
                {
                    if (object.ReferenceEquals(activeGameProcess, proc))
                        activeGameProcess = null;
                }
                try { proc.Dispose(); } catch { }
                if (!windowClosing)
                {
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            if (!windowClosing)
                            {
                                isLaunchingGame = false;
                                RestorePlayButtonUi();
                                TriggerSaveStatusScan();
                                if (exitCode != 0)
                                    ShowCrashDiagnosticsDialog(exitCode);
                            }
                        }));
                    }
                    catch { }
                }
            };
            if (!proc.Start())
            {
                try { proc.Dispose(); } catch { }
                lock (logLock)
                {
                    logClosed = true;
                    try { if (logFlushTimer != null) logFlushTimer.Dispose(); } catch { }
                    try { if (logWriter != null) { logWriter.Flush(); logWriter.Dispose(); } } catch { }
                    try { logStreamsDone.Set(); } catch { }
                }
                MessageBox.Show("Windows did not start larp.exe.", "Launch Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            lock (activeGameLock)
            {
                activeGameProcess = proc;
            }
            started = true;
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            SetStatusText(lblPlayFeedback, "Game launched (" + GetConsoleProfileDisplayName(consoleMode) + "). First boot compiles pipelines once.", "OkGreen");

            DispatcherTimer debounceTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.0) };
            debounceTimer.Tick += delegate
            {
                debounceTimer.Stop();
                if (!windowClosing)
                {
                    isLaunchingGame = false;
                    RestorePlayButtonUi();
                }
            };
            debounceTimer.Start();
        }
        catch (Exception ex)
        {
            try { if (logFlushTimer != null) logFlushTimer.Dispose(); } catch { }
            try { if (logWriter != null) { logWriter.Flush(); logWriter.Dispose(); } } catch { }
            try { if (logStreamsDone != null) logStreamsDone.Set(); } catch { }
            MessageBox.Show("Failed to launch larp.exe:\n" + ex.Message, "Launch Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        }
        finally
        {
            if (!started)
            {
                isLaunchingGame = false;
                RestorePlayButtonUi();
            }
        }
    }

    private void ApplyDualSenseEnvVars(ProcessStartInfo psi)
    {
        if (psi == null) return;
        if (dsTriggers == "1" || dsTriggers == "2" || dsTriggers == "3")
            psi.EnvironmentVariables["LARP_DS_TRIGGERS"] = dsTriggers;
        string lbHex;
        if (!string.Equals(dsLightbar, "dynamic", StringComparison.OrdinalIgnoreCase) && TryNormalizeHexRgb(dsLightbar, out lbHex))
            psi.EnvironmentVariables["LARP_DS_LIGHTBAR"] = lbHex;
    }

    private string ComputeLarpCacheStamp()
    {
        string larpExe = System.IO.Path.Combine(baseDir, "bin", "larp.exe");
        string ver = GetCurrentAppVersion();
        bool d3dOk, d3dMismatch;
        string d3dLabel, d3dTag;
        InspectAgilitySdk(out d3dOk, out d3dMismatch, out d3dLabel, out d3dTag);
        string stampKey = ver + "|" + BuildFileStamp(larpExe) + "|" + d3dTag;

        lock (cacheStampLock)
        {
            if (cachedLarpStampValue != null && string.Equals(cachedLarpStampKey, stampKey, StringComparison.Ordinal))
                return cachedLarpStampValue;
        }

        string computed = "ver=" + ver + ";d3d=" + d3dTag;
        try
        {
            if (File.Exists(larpExe))
            {
                FileInfo fi = new FileInfo(larpExe);
                string hashHex = "";
                using (FileStream fs = new FileStream(larpExe, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(fs);
                    StringBuilder sb = new StringBuilder(16);
                    for (int i = 0; i < Math.Min(8, h.Length); i++)
                        sb.Append(h[i].ToString("x2", CultureInfo.InvariantCulture));
                    hashHex = sb.ToString();
                }
                computed = "ver=" + ver + ";len=" + fi.Length.ToString(CultureInfo.InvariantCulture) + ";sha=" + hashHex + ";d3d=" + d3dTag;
            }
        }
        catch { }

        lock (cacheStampLock)
        {
            cachedLarpStampKey = stampKey;
            cachedLarpStampValue = computed;
        }
        return computed;
    }

    private void WriteCacheBuildStampSafe()
    {
        try
        {
            string cacheDir = System.IO.Path.Combine(baseDir, "cache");
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(System.IO.Path.Combine(cacheDir, "build_version.txt"), ComputeLarpCacheStamp(), new UTF8Encoding(false));
        }
        catch { }
    }

    private void ClearShaderAndPipelineCachesOnly()
    {
        string cacheDir = System.IO.Path.Combine(baseDir, "cache");
        string shadersDir = System.IO.Path.Combine(cacheDir, "shaders");
        string pipelinesDir = System.IO.Path.Combine(cacheDir, "pipelines");
        ForceDeleteDirectory(shadersDir);
        ForceDeleteDirectory(pipelinesDir);
        try { Directory.CreateDirectory(cacheDir); } catch { }
        cachedCacheMb = null;
        TriggerCacheSizeScan();
    }

    private void ClearShaderAndPipelineCachesOnlyAsync(string doneMessage, string doneTitle, bool openSetupTab)
    {
        SetStatusText(lblPlayFeedback, "Clearing compiled shader & pipeline caches...", "WarnAmber");
        SetStatusText(lblSetupFeedback, "Clearing compiled shader & pipeline caches...", "WarnAmber");
        Task.Run(delegate
        {
            string cacheDir = System.IO.Path.Combine(baseDir, "cache");
            string shadersDir = System.IO.Path.Combine(cacheDir, "shaders");
            string pipelinesDir = System.IO.Path.Combine(cacheDir, "pipelines");
            ForceDeleteDirectory(shadersDir);
            ForceDeleteDirectory(pipelinesDir);
            try { Directory.CreateDirectory(cacheDir); } catch { }
            WriteCacheBuildStampSafe();

            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    if (windowClosing) return;
                    cachedCacheMb = null;
                    TriggerCacheSizeScan();
                    SetStatusText(lblPlayFeedback, "Cleared compiled shader & pipeline caches safely.", "OkGreen");
                    SetStatusText(lblSetupFeedback, "Cleared compiled shader & pipeline caches safely.", "OkGreen");
                    if (openSetupTab)
                        SwitchTab("Setup");
                    if (!string.IsNullOrEmpty(doneMessage))
                        MessageBox.Show(doneMessage, doneTitle ?? "Cache Cleared", MessageBoxButton.OK, MessageBoxImage.Information);
                }));
            }
            catch { }
        });
    }

    private void EnsureCacheBuildStamp(bool allowPrompt)
    {
        try
        {
            string cacheDir = System.IO.Path.Combine(baseDir, "cache");
            string stampPath = System.IO.Path.Combine(cacheDir, "build_version.txt");
            string shadersDir = System.IO.Path.Combine(cacheDir, "shaders");
            string pipelinesDir = System.IO.Path.Combine(cacheDir, "pipelines");
            string expected = ComputeLarpCacheStamp();
            bool hasCompiledCache = Directory.Exists(shadersDir) || Directory.Exists(pipelinesDir);

            if (!hasCompiledCache)
            {
                Directory.CreateDirectory(cacheDir);
                File.WriteAllText(stampPath, expected, new UTF8Encoding(false));
                return;
            }

            if (File.Exists(stampPath))
            {
                string current = File.ReadAllText(stampPath, Encoding.UTF8).Trim();
                if (string.Equals(current, expected, StringComparison.Ordinal))
                    return;

                ClearShaderAndPipelineCachesOnly();
                File.WriteAllText(stampPath, expected, new UTF8Encoding(false));
                SetStatusText(lblPlayFeedback, "Updated larp.exe detected: cleared stale shader/pipeline cache cleanly (DirectStorage & saves kept).", "WarnAmber");
                SetStatusText(lblSetupFeedback, "Cleared stale shader/pipeline cache after larp.exe update.", "WarnAmber");
                return;
            }

            if (allowPrompt)
            {
                MessageBoxResult r = MessageBox.Show(
                    "Existing compiled shader/pipeline caches were found without a matching build stamp (build_version.txt).\n\n" +
                    "Clearing stale DXIL shaders and PSO blobs prevents world-load crashes (0xC0000005) while keeping your multi-GB DirectStorage cache and saves intact.\n\n" +
                    "Clear stale compiled shaders & pipelines now?",
                    "Stale Shader Cache Check",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (r == MessageBoxResult.Yes)
                {
                    ClearShaderAndPipelineCachesOnly();
                    SetStatusText(lblPlayFeedback, "Cleared stale shader/pipeline cache cleanly (DirectStorage & saves kept).", "OkGreen");
                }
            }
            Directory.CreateDirectory(cacheDir);
            File.WriteAllText(stampPath, expected, new UTF8Encoding(false));
        }
        catch { }
    }

    private void ApplySafeLowVramProfile()
    {
        bool vram8Gb = (detectedVramMb > 0 && detectedVramMb <= 9216);
        bool wasPs5Pro = string.Equals(consoleMode, "ps5-pro", StringComparison.OrdinalIgnoreCase);
        consoleMode = "series-s";
        hwRt = false;
        streamBudget = vram8Gb ? "2000" : "2500";
        dynamicVram = vram8Gb ? "On" : "Auto";
        if (wasPs5Pro)
        {
            ClearPs5ProUntestedOverrides();
            SaveSettingsIni();
        }
        SaveLauncherConfig();
        RefreshAll();
        if (activeTab == "Settings")
            ShowSettingsCategory(activeSettingsGroup);
        SetStatusText(lblPlayFeedback, "Applied safe low-VRAM profile: Series S, RT Off, " + streamBudget + " MB stream budget.", "OkGreen");
    }

    private bool CheckHardwareGuardrail()
    {
        if (hardwareGuardrailWarned) return true;
        bool lowVram = (detectedVramMb > 0 && detectedVramMb <= 12288);
        bool lowRam = (detectedRamMb > 0 && detectedRamMb <= 16896);
        if (!lowVram && !lowRam) return true;
        bool isHighProfileWithRt = (string.Equals(consoleMode, "series-x", StringComparison.OrdinalIgnoreCase) && hwRt) ||
                                   string.Equals(consoleMode, "ps5-pro", StringComparison.OrdinalIgnoreCase);
        if (!isHighProfileWithRt) return true;

        string specText = "";
        if (detectedVramMb > 0)
            specText += "GPU VRAM: " + Math.Round(detectedVramMb / 1024.0, 1).ToString("0.#", CultureInfo.InvariantCulture) + " GB";
        if (detectedRamMb > 0)
        {
            if (specText.Length > 0) specText += "  |  ";
            specText += "System RAM: " + Math.Round(detectedRamMb / 1024.0, 1).ToString("0.#", CultureInfo.InvariantCulture) + " GB";
        }

        MessageBoxResult res = MessageBox.Show(
            "Pre-flight Hardware Guardrail (" + specText + ")\n\n" +
            "Running Xbox Series X mode with Hardware Ray Tracing ON on 8–12 GB VRAM GPUs or 16 GB RAM systems can trigger VRAM exhaustion (0x887A0005) or OOM crashes right after loading a save.\n\n" +
            "• Yes — Switch to Safe Profile (Series S, RT Off, 2500 MB stream budget) and Launch\n" +
            "• No — Launch Anyway as configured\n" +
            "• Cancel — Go back and adjust settings manually",
            "Low VRAM / RAM Safety Notice",
            MessageBoxButton.YesNoCancel,
            MessageBoxImage.Warning);

        if (res == MessageBoxResult.Cancel)
            return false;
        if (res == MessageBoxResult.Yes)
        {
            ApplySafeLowVramProfile();
            return true;
        }
        hardwareGuardrailWarned = true;
        SaveLauncherConfig();
        return true;
    }

    private static bool TryParseInvariantDouble(string raw, out double value)
    {
        value = 0.0;
        if (string.IsNullOrEmpty(raw)) return false;
        return double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }

    private bool HasUncappedCompileThreadsSetting()
    {
        if (string.Equals(preloadThreads, "max", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(preloadThreads, "high", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(preloadThreads, "Auto", StringComparison.OrdinalIgnoreCase) && Environment.ProcessorCount > 6))
            return true;

        string iniThreads;
        if (unknownIniEntries.TryGetValue("compile_threads", out iniThreads) && !string.IsNullOrEmpty(iniThreads))
        {
            string t = iniThreads.Trim();
            if (string.Equals(t, "max", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t, "high", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(t, "auto", StringComparison.OrdinalIgnoreCase))
                return true;
            int n;
            if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out n) && (n <= 0 || n > 6))
                return true;
        }
        return false;
    }

    private bool IsNativeUpscalerScaleActive()
    {
        if (string.Equals(GetF10Value("upscaler_mode"), "native", StringComparison.OrdinalIgnoreCase))
            return true;
        string rawScale;
        double scaleVal;
        if (unknownIniEntries.TryGetValue("upscaler_scale", out rawScale) &&
            TryParseInvariantDouble(rawScale, out scaleVal) &&
            scaleVal >= 0.99)
            return true;
        return false;
    }

    private bool CheckRdna2And8GbBootGuards()
    {
        bool isRdna2 = IsRdna2Gpu();
        bool isLowVram8Gb = (detectedVramMb > 0 && detectedVramMb <= 8192);
        bool isSeriesS = string.Equals(consoleMode, "series-s", StringComparison.OrdinalIgnoreCase);

        if (isRdna2 || isLowVram8Gb)
        {
            bool uncappedThreads = HasUncappedCompileThreadsSetting();
            bool needSeriesS = isLowVram8Gb && !isSeriesS;
            if (uncappedThreads || needSeriesS)
            {
                List<string> notes = new List<string>();
                if (uncappedThreads)
                {
                    notes.Add(
                        "• Shader compile threads (" + preloadThreads + ") are uncapped/high on " +
                        (isRdna2 ? "RDNA 2 (RX 6000)" : "<= 8 GB VRAM") +
                        ". Capping compile threads to 4–6 (medium) avoids PSO OOM and driver timeouts.");
                }
                if (needSeriesS)
                {
                    notes.Add(
                        "• Detected VRAM is <= 8 GB (" + detectedVramMb.ToString(CultureInfo.InvariantCulture) +
                        " MB) while console profile is Series X. The Series S preset is recommended to prevent startup crashes.");
                }

                string msg = "Pre-flight RDNA 2 / 8 GB Boot Guard\n\n" +
                    string.Join("\n", notes.ToArray()) + "\n\n" +
                    "• Yes — Apply safe defaults (" +
                    (uncappedThreads ? "cap compile threads to medium [4–6 threads]" : "") +
                    (uncappedThreads && needSeriesS ? " + " : "") +
                    (needSeriesS ? "switch to Series S preset" : "") +
                    ") and Launch\n" +
                    "• No — Launch Anyway as configured\n" +
                    "• Cancel — Go back and adjust settings manually";

                MessageBoxResult res = MessageBox.Show(
                    msg,
                    "RDNA 2 / 8 GB VRAM Boot Guard",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Warning);

                if (res == MessageBoxResult.Cancel)
                    return false;
                if (res == MessageBoxResult.Yes)
                {
                    if (uncappedThreads)
                    {
                        preloadThreads = "medium";
                        unknownIniEntries.Remove("compile_threads");
                    }
                    if (needSeriesS)
                    {
                        bool wasPs5Pro = string.Equals(consoleMode, "ps5-pro", StringComparison.OrdinalIgnoreCase);
                        consoleMode = "series-s";
                        hwRt = false;
                        streamBudget = "2000";
                        dynamicVram = "On";
                        if (wasPs5Pro)
                            ClearPs5ProUntestedOverrides();
                        isSeriesS = true;
                    }
                    SaveLauncherConfig();
                    SaveSettingsIni();
                    RefreshAll();
                    if (activeTab == "Settings")
                        ShowSettingsCategory(activeSettingsGroup);
                }
            }
        }

        if ((isSeriesS || isLowVram8Gb) && IsNativeUpscalerScaleActive())
        {
            MessageBoxResult res = MessageBox.Show(
                "Pre-flight Upscaler Scale Guard\n\n" +
                "Native 100% scale (upscaler_scale = 1.0 / Native AA) is active while running the " +
                (isSeriesS ? "Series S profile" : "<= 8 GB VRAM GPU") +
                ". Native 100% scale in Series S / <= 8 GB mode triggers known startup crashes.\n\n" +
                "• Yes — Clamp upscaler to FSR Quality/Balanced (safe scale) and Launch\n" +
                "• No — Launch Anyway at 100% native scale\n" +
                "• Cancel — Go back and adjust settings manually",
                "Series S / 8 GB Upscaler Scale Guard",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            if (res == MessageBoxResult.Cancel)
                return false;
            if (res == MessageBoxResult.Yes)
            {
                unknownIniEntries.Remove("upscaler_scale");
                upscalerUltraQuality = false;
                if (string.Equals(GetF10Value("upscaler"), "off", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(GetF10Value("upscaler"), "default", StringComparison.OrdinalIgnoreCase))
                    f10Values["upscaler"] = "fsr";
                f10Values["upscaler_mode"] = isLowVram8Gb ? "balanced" : "quality";
                SaveLauncherConfig();
                SaveSettingsIni();
                RefreshAll();
                if (activeTab == "Settings")
                    ShowSettingsCategory(activeSettingsGroup);
                SetStatusText(lblPlayFeedback, "Clamped native 100% scale to safe FSR preset for Series S / <= 8 GB VRAM.", "OkGreen");
            }
        }

        return true;
    }

    private bool CheckPagefilePreflight()
    {
        double physGb, commitGb, availCommitGb, pagefileGb;
        if (!TryQuerySystemCommit(out physGb, out commitGb, out availCommitGb, out pagefileGb))
            return true;
        if (!IsLowPagefileOrCommit(physGb, availCommitGb, pagefileGb))
            return true;

        bool launchAnyway = false;
        Window dlg = new Window
        {
            Title = "Low Windows Pagefile / System Commit Warning",
            Width = 540,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Owner = this,
            FontFamily = this.FontFamily
        };
        dlg.SetResourceReference(Window.BackgroundProperty, "BgApp");
        dlg.SetResourceReference(Window.ForegroundProperty, "FgPrimary");
        dlg.Resources = this.Resources;

        StackPanel root = new StackPanel { Margin = new Thickness(22, 18, 22, 18) };

        TextBlock title = new TextBlock
        {
            Text = "Low System Commit / Pagefile Detected",
            FontSize = 16,
            FontWeight = FontWeights.Bold,
            Margin = new Thickness(0, 0, 0, 8)
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "WarnAmber");
        root.Children.Add(title);

        TextBlock body = new TextBlock
        {
            Text = string.Format(
                CultureInfo.InvariantCulture,
                "Detected Physical RAM: {0:0.1} GB  |  Pagefile: {1:0.1} GB\nTotal Commit Limit: {2:0.1} GB  |  Available Commit: {3:0.1} GB\n\n" +
                "Recommended minimum: >= 8 GB available commit (and >= 16 GB Windows pagefile on <= 18 GB RAM systems).\n" +
                "On 8-12 GB VRAM GPUs, D3D12 spills heavily into system commit; a small pagefile can cause sudden out-of-memory (OOM) crashes during loading or gameplay.\n\n" +
                "You can increase your pagefile in Windows Performance Options > Advanced > Virtual Memory, or launch anyway.",
                physGb, pagefileGb, commitGb, availCommitGb),
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 14)
        };
        body.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        root.Children.Add(body);

        StackPanel btnRow = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button btnVm = MakeButton("Virtual Memory...", "BgCard", "FgPrimary", 130, 34, 12, false);
        btnVm.Margin = new Thickness(0, 0, 8, 0);
        btnVm.Click += delegate { OpenWindowsVirtualMemorySettings(); };
        btnRow.Children.Add(btnVm);

        Button btnCancel = MakeButton("Cancel", "BgCard", "FgPrimary", 88, 34, 12, false);
        btnCancel.Margin = new Thickness(0, 0, 8, 0);
        btnCancel.Click += delegate { launchAnyway = false; dlg.Close(); };
        btnRow.Children.Add(btnCancel);

        Button btnLaunch = MakeButton("Launch Anyway", "Accent", "AccentFg", 132, 34, 12, true);
        btnLaunch.Click += delegate { launchAnyway = true; dlg.Close(); };
        btnRow.Children.Add(btnLaunch);

        root.Children.Add(btnRow);
        dlg.Content = root;
        dlg.ShowDialog();
        return launchAnyway;
    }

    private void BrowseGameDirectory()
    {
        try
        {
            using (System.Windows.Forms.FolderBrowserDialog dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.Description = "Select your unpacked game folder (containing game_scarlett_master.exe)";
                if (!string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir))
                    dlg.SelectedPath = gameDir;
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                System.Windows.Forms.DialogResult res = (hwnd != IntPtr.Zero) ? dlg.ShowDialog(new Win32Owner(hwnd)) : dlg.ShowDialog();
                if (res == System.Windows.Forms.DialogResult.OK)
                    SetGameDirectory(dlg.SelectedPath, true);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not open folder picker:\n" + ex.Message, "Folder Picker Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void SetGameDirectory(string pickedDir, bool warnIfMissing)
    {
        if (string.IsNullOrEmpty(pickedDir) || !Directory.Exists(pickedDir))
        {
            gameDir = pickedDir ?? "";
            gameExe = "";
            SaveLauncherConfig();
            RefreshAll();
            return;
        }

        string direct = System.IO.Path.Combine(pickedDir, "game_scarlett_master.exe");
        string found = File.Exists(direct) ? direct : FindExeRecursive(pickedDir, 3);

        if (!string.IsNullOrEmpty(found))
        {
            gameExe = found;
            gameDir = System.IO.Path.GetDirectoryName(found);
            SetStatusText(lblSetupFeedback, "Detected game_scarlett_master.exe cleanly.", "OkGreen");
        }
        else
        {
            gameDir = pickedDir;
            gameExe = "";
            if (warnIfMissing)
                MessageBox.Show("Could not find game_scarlett_master.exe inside:\n" + pickedDir, "Executable Not Found", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        SaveLauncherConfig();
        RefreshAll();
    }

    private static void ProbeGameExe(string curExe, string curDir, string appBase, out string outExe, out string outDir, out bool shouldSave)
    {
        outExe = curExe ?? "";
        outDir = curDir ?? "";
        shouldSave = false;
        if (!string.IsNullOrEmpty(outExe) && File.Exists(outExe))
        {
            if (string.IsNullOrEmpty(outDir))
                outDir = System.IO.Path.GetDirectoryName(outExe);
            return;
        }
        if (!string.IsNullOrEmpty(outDir) && Directory.Exists(outDir))
        {
            string found = FindExeRecursive(outDir, 3);
            if (!string.IsNullOrEmpty(found))
            {
                outExe = found;
                outDir = System.IO.Path.GetDirectoryName(found);
                return;
            }
        }
        string[] commonDirs = new string[]
        {
            appBase,
            System.IO.Path.Combine(appBase, "game"),
            @"C:\Games\Grand Theft Auto VI",
            @"C:\Games\GTA VI",
            @"C:\Games\GTAVI",
            @"D:\Games\Grand Theft Auto VI",
            @"D:\Games\GTA VI",
            @"D:\Games\GTAVI"
        };
        for (int i = 0; i < commonDirs.Length; i++)
        {
            if (!Directory.Exists(commonDirs[i])) continue;
            string hit = FindExeRecursive(commonDirs[i], 2);
            if (!string.IsNullOrEmpty(hit))
            {
                outExe = hit;
                outDir = System.IO.Path.GetDirectoryName(hit);
                shouldSave = true;
                return;
            }
        }
    }

    private void AutoValidateOrLocateGameExe()
    {
        string foundExe, foundDir;
        bool shouldSave;
        ProbeGameExe(gameExe, gameDir, baseDir, out foundExe, out foundDir, out shouldSave);
        gameExe = foundExe;
        gameDir = foundDir;
        if (shouldSave)
            SaveLauncherConfig();
    }

    private static string FindExeRecursive(string dir, int maxDepth)
    {
        if (maxDepth < 0) return null;
        try
        {
            string f = System.IO.Path.Combine(dir, "game_scarlett_master.exe");
            if (File.Exists(f)) return f;
            foreach (string sub in Directory.GetDirectories(dir))
            {
                string hit = FindExeRecursive(sub, maxDepth - 1);
                if (hit != null) return hit;
            }
        }
        catch { }
        return null;
    }

    // ==================== SAVE MANAGEMENT ====================
    private static string[] SafeGetDirectories(string dir)
    {
        try
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return new string[0];
            return Directory.GetDirectories(dir);
        }
        catch
        {
            return new string[0];
        }
    }

    private bool BackupSavesCore(out string createdFolderName, out string errorMsg)
    {
        createdFolderName = "";
        errorMsg = "";
        string src = System.IO.Path.Combine(baseDir, "data", "7952987A");
        string srcSaves = System.IO.Path.Combine(src, "saves");
        string srcStorage = System.IO.Path.Combine(src, "storage");
        if (!Directory.Exists(srcSaves) && !Directory.Exists(srcStorage))
        {
            errorMsg = "NO_SAVES";
            return false;
        }
        try
        {
            string bkRoot = System.IO.Path.Combine(baseDir, "data", "backups");
            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string dst = System.IO.Path.Combine(bkRoot, "backup-" + stamp);
            int suffix = 1;
            while (Directory.Exists(dst))
            {
                dst = System.IO.Path.Combine(bkRoot, "backup-" + stamp + "-" + suffix);
                suffix++;
            }
            if (Directory.Exists(srcSaves)) CopyDir(srcSaves, System.IO.Path.Combine(dst, "saves"));
            if (Directory.Exists(srcStorage)) CopyDir(srcStorage, System.IO.Path.Combine(dst, "storage"));
            createdFolderName = System.IO.Path.GetFileName(dst);
            return true;
        }
        catch (Exception ex)
        {
            errorMsg = ex.Message;
            return false;
        }
    }

    private bool BackupSaves(bool showFeedback)
    {
        string folderName, err;
        bool ok = BackupSavesCore(out folderName, out err);
        if (ok)
        {
            if (showFeedback)
                SetStatusText(lblSaveFeedback, "Backup created: data\\backups\\" + folderName, "OkGreen");
            TriggerSaveStatusScan();
            return true;
        }
        if (err == "NO_SAVES")
        {
            if (showFeedback) SetStatusText(lblSaveFeedback, "No local saves or storage found to back up yet.", "WarnAmber");
            return false;
        }
        MessageBox.Show("Backup failed:\n" + err, "Backup Error", MessageBoxButton.OK, MessageBoxImage.Error);
        return false;
    }

    private void StartBackupSavesAsync(bool showFeedback)
    {
        if (saveOpRunning)
        {
            if (showFeedback) SetStatusText(lblSaveFeedback, "A save backup or import is already in progress...", "WarnAmber");
            return;
        }
        saveOpRunning = true;
        if (showFeedback) SetStatusText(lblSaveFeedback, "Creating safety backup of saves & storage...", "WarnAmber");

        Task.Run(delegate
        {
            string folderName, err;
            bool ok = BackupSavesCore(out folderName, out err);
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    saveOpRunning = false;
                    if (windowClosing) return;
                    if (ok)
                    {
                        if (showFeedback)
                            SetStatusText(lblSaveFeedback, "Backup created: data\\backups\\" + folderName, "OkGreen");
                        TriggerSaveStatusScan();
                    }
                    else if (err == "NO_SAVES")
                    {
                        if (showFeedback)
                            SetStatusText(lblSaveFeedback, "No local saves or storage found to back up yet.", "WarnAmber");
                    }
                    else
                    {
                        SetStatusText(lblSaveFeedback, "Backup failed: " + err, "ErrRed");
                        MessageBox.Show("Backup failed:\n" + err, "Backup Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                }));
            }
            catch
            {
                saveOpRunning = false;
            }
        });
    }

    private void RestoreLatestBackup()
    {
        string bkRoot = System.IO.Path.Combine(baseDir, "data", "backups");
        string[] dirs = SafeGetDirectories(bkRoot);
        if (dirs.Length == 0)
        {
            SetStatusText(lblSaveFeedback, "No backups found in data\\backups.", "WarnAmber");
            return;
        }
        Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
        string latest = dirs[dirs.Length - 1];

        if (MessageBox.Show("Create a safety backup of current saves and restore '" + System.IO.Path.GetFileName(latest) + "'?",
            "Restore Saves", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            ImportFromResolvedRoot(latest, true);
    }

    private void AutoImportSaves()
    {
        if (saveOpRunning)
        {
            SetStatusText(lblSaveFeedback, "A save backup or import is already in progress...", "WarnAmber");
            return;
        }
        saveOpRunning = true;
        SetStatusText(lblSaveFeedback, "Scanning standard folders for existing 7952987A saves...", "WarnAmber");
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string ownRoot = NormalizeDirPath(System.IO.Path.Combine(baseDir, "data", "7952987A"));
        string parentDir = System.IO.Path.GetDirectoryName(NormalizeDirPath(baseDir));

        Task.Run(delegate
        {
            List<string> candidates = new List<string>();
            try
            {
                foreach (string appDir in SafeGetDirectories(local))
                {
                    candidates.Add(System.IO.Path.Combine(appDir, "data", "7952987A"));
                    candidates.Add(System.IO.Path.Combine(appDir, "7952987A"));
                }
                string[] extraRoots = new string[] { @"C:\Games", @"D:\Games", @"E:\Games", parentDir };
                for (int r = 0; r < extraRoots.Length; r++)
                {
                    string root = extraRoots[r];
                    foreach (string gDir in SafeGetDirectories(root))
                    {
                        candidates.Add(System.IO.Path.Combine(gDir, "data", "7952987A"));
                        candidates.Add(System.IO.Path.Combine(gDir, "7952987A"));
                    }
                }
            }
            catch { }

            string best = null;
            DateTime bestTime = DateTime.MinValue;
            for (int i = 0; i < candidates.Count; i++)
            {
                string cand = candidates[i];
                if (string.Equals(NormalizeDirPath(cand), ownRoot, StringComparison.OrdinalIgnoreCase))
                    continue;
                string s = System.IO.Path.Combine(cand, "saves");
                string st = System.IO.Path.Combine(cand, "storage");
                if (!Directory.Exists(s) && !Directory.Exists(st)) continue;

                DateTime t = Directory.Exists(s) ? GetLatestWriteTime(s) : GetLatestWriteTime(st);
                if (t > bestTime) { bestTime = t; best = cand; }
            }

            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    saveOpRunning = false;
                    if (windowClosing) return;
                    if (best == null)
                    {
                        SetStatusText(lblSaveFeedback, "No external 7952987A save folders found automatically.", "FgMuted");
                        MessageBox.Show("No external 7952987A save folders were detected in standard local paths.\nUse 'Import Save Folder Manually' to browse to any folder.",
                            "Auto-Detect Global Saves", MessageBoxButton.OK, MessageBoxImage.Information);
                        return;
                    }
                    SetStatusText(lblSaveFeedback, "Found save folder: " + best, "FgMuted");
                    if (MessageBox.Show("Import saves and storage from:\n" + best + "\n\nExisting San AMD-Enhanced saves will be backed up first (incompatible settings.ini is skipped).",
                        "Confirm Import", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                        ImportFromResolvedRoot(best, true);
                }));
            }
            catch
            {
                saveOpRunning = false;
            }
        });
    }

    private void ImportSavesFromPicker()
    {
        try
        {
            using (System.Windows.Forms.FolderBrowserDialog dlg = new System.Windows.Forms.FolderBrowserDialog())
            {
                dlg.Description = "Select a folder containing saves\\ and storage\\ (or a 7952987A / data folder)";
                IntPtr hwnd = new WindowInteropHelper(this).Handle;
                System.Windows.Forms.DialogResult res = (hwnd != IntPtr.Zero) ? dlg.ShowDialog(new Win32Owner(hwnd)) : dlg.ShowDialog();
                if (res != System.Windows.Forms.DialogResult.OK) return;

                string resolved = ResolveSaveRoot(dlg.SelectedPath);
                if (resolved == null)
                {
                    MessageBox.Show("No 'saves' or 'storage' folder found inside:\n" + dlg.SelectedPath, "Invalid Save Folder", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }

                string ownRoot = NormalizeDirPath(System.IO.Path.Combine(baseDir, "data", "7952987A"));
                if (string.Equals(NormalizeDirPath(resolved), ownRoot, StringComparison.OrdinalIgnoreCase))
                {
                    MessageBox.Show("That is already the active San AMD-Enhanced save folder.", "Same Folder", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }

                if (MessageBox.Show("Import saves and storage from:\n" + resolved + "\n\nExisting San AMD-Enhanced saves will be backed up first (incompatible settings.ini is skipped).",
                    "Confirm Import", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
                    ImportFromResolvedRoot(resolved, true);
            }
        }
        catch (Exception ex)
        {
            MessageBox.Show("Import picker failed:\n" + ex.Message, "Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string ResolveSaveRoot(string picked)
    {
        if (string.IsNullOrEmpty(picked) || !Directory.Exists(picked)) return null;
        string clean = picked.TrimEnd('\\', '/');
        string folderName = System.IO.Path.GetFileName(clean);

        // Guard against nested saves\saves or storage\storage selections.
        if (string.Equals(folderName, "saves", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(folderName, "storage", StringComparison.OrdinalIgnoreCase))
        {
            string nested = System.IO.Path.Combine(clean, folderName);
            if (Directory.Exists(nested) && HasAnyFile(nested))
            {
                // User picked the outer wrapper containing `saves\saves`; treat `clean` as the save root cleanly.
                return clean;
            }
            string parent = System.IO.Path.GetDirectoryName(clean);
            if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent) &&
                (HasAnyFile(System.IO.Path.Combine(parent, "saves")) || HasAnyFile(System.IO.Path.Combine(parent, "storage"))))
                return parent;
        }

        string directSaves = System.IO.Path.Combine(clean, "saves");
        string directStorage = System.IO.Path.Combine(clean, "storage");
        if (HasAnyFile(directSaves) || HasAnyFile(directStorage))
            return clean;
        if (Directory.Exists(directSaves) || Directory.Exists(directStorage))
            return clean;

        string n1 = System.IO.Path.Combine(clean, "7952987A");
        if (Directory.Exists(System.IO.Path.Combine(n1, "saves")) || Directory.Exists(System.IO.Path.Combine(n1, "storage")))
            return n1;

        string n2 = System.IO.Path.Combine(clean, "data", "7952987A");
        if (Directory.Exists(System.IO.Path.Combine(n2, "saves")) || Directory.Exists(System.IO.Path.Combine(n2, "storage")))
            return n2;

        return null;
    }

    private static string UnwrapNestedSubfolder(string dir, string expectedName)
    {
        string cur = dir;
        for (int depth = 0; depth < 3; depth++)
        {
            string nested = System.IO.Path.Combine(cur, expectedName);
            string[] topFiles;
            try { topFiles = Directory.Exists(cur) ? Directory.GetFiles(cur) : new string[0]; }
            catch { topFiles = new string[0]; }
            if (Directory.Exists(nested) && topFiles.Length == 0 && HasAnyFile(nested))
                cur = nested;
            else
                break;
        }
        return cur;
    }

    private void ImportFromResolvedRoot(string sourceRoot, bool safetyBackup)
    {
        if (saveOpRunning)
        {
            SetStatusText(lblSaveFeedback, "A save backup or import is already in progress...", "WarnAmber");
            return;
        }
        saveOpRunning = true;
        SetStatusText(lblSaveFeedback, "Importing saves & storage (creating safety backup first)...", "WarnAmber");

        Task.Run(delegate
        {
            string errTitle = null;
            string errMsg = null;
            MessageBoxImage errImg = MessageBoxImage.Error;
            try
            {
                string dst = System.IO.Path.Combine(baseDir, "data", "7952987A");
                string dstSaves = System.IO.Path.Combine(dst, "saves");
                string dstStorage = System.IO.Path.Combine(dst, "storage");
                if (safetyBackup && (Directory.Exists(dstSaves) || Directory.Exists(dstStorage)))
                {
                    string bkName, bkErr;
                    if (!BackupSavesCore(out bkName, out bkErr))
                    {
                        errTitle = "Backup Required";
                        errMsg = "Import cancelled because the pre-import safety backup could not be created." +
                                 (string.IsNullOrEmpty(bkErr) || bkErr == "NO_SAVES" ? "" : ("\n\n" + bkErr));
                        errImg = MessageBoxImage.Error;
                    }
                }

                if (errMsg == null)
                {
                    Directory.CreateDirectory(dst);
                    string srcSaves = System.IO.Path.Combine(sourceRoot, "saves");
                    string srcStorage = System.IO.Path.Combine(sourceRoot, "storage");
                    if (!Directory.Exists(srcSaves) && !Directory.Exists(srcStorage))
                    {
                        errTitle = "Nothing to Import";
                        errMsg = "Source has neither saves\\ nor storage\\:\n" + sourceRoot;
                        errImg = MessageBoxImage.Warning;
                    }
                    else
                    {
                        if (Directory.Exists(srcSaves))
                        {
                            string cleanSaves = UnwrapNestedSubfolder(srcSaves, "saves");
                            ReplaceDirSafely(cleanSaves, dstSaves);
                        }
                        if (Directory.Exists(srcStorage))
                        {
                            string cleanStorage = UnwrapNestedSubfolder(srcStorage, "storage");
                            ReplaceDirSafely(cleanStorage, dstStorage);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                errTitle = "Import Error";
                errMsg = "Import failed:\n" + ex.Message;
                errImg = MessageBoxImage.Error;
            }

            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    saveOpRunning = false;
                    if (windowClosing) return;
                    if (errMsg != null)
                    {
                        SetStatusText(lblSaveFeedback, errTitle + ": " + errMsg.Replace("\n", " "), "ErrRed");
                        MessageBox.Show(errMsg, errTitle, MessageBoxButton.OK, errImg);
                    }
                    else
                    {
                        SetStatusText(lblSaveFeedback, "Safely imported saves + storage from " + sourceRoot + " (settings.ini untouched).", "OkGreen");
                    }
                    TriggerSaveStatusScan();
                }));
            }
            catch
            {
                saveOpRunning = false;
            }
        });
    }

    private static void ReplaceDirSafely(string src, string dst)
    {
        string stage = dst + ".import_tmp";
        string old = dst + ".old_tmp";
        ForceDeleteDirectory(stage);
        ForceDeleteDirectory(old);

        CopyDir(src, stage);
        try
        {
            if (Directory.Exists(dst))
            {
                ClearDirectoryReadOnly(dst);
                Directory.Move(dst, old);
            }
            Directory.Move(stage, dst);
            ForceDeleteDirectory(old);
        }
        catch
        {
            if (!Directory.Exists(dst) && Directory.Exists(old))
            {
                try { Directory.Move(old, dst); } catch { }
            }
            ForceDeleteDirectory(stage);
            throw;
        }
    }

    private static void ClearDirectoryReadOnly(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    FileAttributes attr = File.GetAttributes(f);
                    if ((attr & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(f, attr & ~FileAttributes.ReadOnly);
                }
                catch { }
            }
            foreach (string d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories))
            {
                try
                {
                    FileAttributes attr = File.GetAttributes(d);
                    if ((attr & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(d, attr & ~FileAttributes.ReadOnly);
                }
                catch { }
            }
            FileAttributes rootAttr = File.GetAttributes(dir);
            if ((rootAttr & FileAttributes.ReadOnly) != 0)
                File.SetAttributes(dir, rootAttr & ~FileAttributes.ReadOnly);
        }
        catch { }
    }

    private static void ForceDeleteDirectory(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            ClearDirectoryReadOnly(dir);
            Directory.Delete(dir, true);
        }
        catch { }
    }

    private void OpenSavesDir()
    {
        string dir = System.IO.Path.Combine(baseDir, "data", "7952987A");
        try { Directory.CreateDirectory(dir); } catch { }
        SafeOpenPath("explorer.exe", dir);
    }

    private void OpenCrashLog()
    {
        ShowCrashDiagnosticsDialog(0);
    }

    private static string ReadTailText(string path, int maxLines)
    {
        if (!File.Exists(path)) return "";
        try
        {
            Queue<string> lines = new Queue<string>(maxLines + 1);
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (lines.Count >= maxLines) lines.Dequeue();
                    lines.Enqueue(line);
                }
            }
            return string.Join(Environment.NewLine, lines.ToArray());
        }
        catch { return ""; }
    }

    private static string ReadLatestCrashEntry(string path)
    {
        if (!File.Exists(path)) return "";
        try
        {
            List<string> currentEntry = new List<string>();
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (StreamReader sr = new StreamReader(fs, Encoding.UTF8))
            {
                string line;
                while ((line = sr.ReadLine()) != null)
                {
                    if (line.StartsWith("unix time ", StringComparison.OrdinalIgnoreCase))
                        currentEntry.Clear();
                    currentEntry.Add(line);
                }
            }
            return string.Join(Environment.NewLine, currentEntry);
        }
        catch { return ""; }
    }

    private void AnalyzeCrashLogs(int exitCode, out string summary, out string fixLabel, out Action fixAction, out string logExcerpt, out string rawLogPath)
    {
        string dataSaveDir = System.IO.Path.Combine(baseDir, "data", "7952987A");
        string crashesLog = System.IO.Path.Combine(dataSaveDir, "crashes.log");
        string stallsLog = System.IO.Path.Combine(baseDir, "data", "stalls.log");
        string logsPlayLog = System.IO.Path.Combine(baseDir, "logs", "play.log");
        string rootPlayLog = System.IO.Path.Combine(baseDir, "play.log");
        string binPlayLog = System.IO.Path.Combine(baseDir, "bin", "play.log");
        string activePlayLog = File.Exists(logsPlayLog) ? logsPlayLog : (File.Exists(rootPlayLog) ? rootPlayLog : binPlayLog);

        string crashTail = ReadLatestCrashEntry(crashesLog);
        string stallTail = ReadTailText(stallsLog, 60);
        string playTail = ReadTailText(activePlayLog, 120);

        rawLogPath = File.Exists(crashesLog) ? crashesLog : (File.Exists(stallsLog) ? stallsLog : (File.Exists(activePlayLog) ? activePlayLog : dataSaveDir));

        StringBuilder excerpt = new StringBuilder();
        if (!string.IsNullOrEmpty(crashTail))
        {
            excerpt.AppendLine("=== crashes.log (latest entry) ===");
            excerpt.AppendLine(crashTail);
        }
        if (!string.IsNullOrEmpty(stallTail))
        {
            if (excerpt.Length > 0) excerpt.AppendLine();
            excerpt.AppendLine("=== stalls.log (tail) ===");
            excerpt.AppendLine(stallTail);
        }
        if (!string.IsNullOrEmpty(playTail) && (string.IsNullOrEmpty(crashTail) || exitCode != 0))
        {
            if (excerpt.Length > 0) excerpt.AppendLine();
            excerpt.AppendLine("=== play.log (tail) ===");
            excerpt.AppendLine(playTail);
        }
        logExcerpt = excerpt.Length > 0 ? excerpt.ToString() : "No crashes.log, stalls.log, or play.log entries found in data\\7952987A\\ yet.";

        string diagSource = !string.IsNullOrEmpty(crashTail) ? crashTail : (stallTail + "\n" + playTail);
        string combined = (diagSource + "\n" +
            exitCode.ToString(CultureInfo.InvariantCulture) + "\n" +
            unchecked((uint)exitCode).ToString("X8", CultureInfo.InvariantCulture)).ToLowerInvariant();
        fixLabel = null;
        fixAction = null;

        if (combined.Contains("887e0003") || combined.Contains("-2005008381") || combined.Contains("d3d12_error_invalid_redist") ||
            combined.Contains("d3d12serializeversionedrootsignature"))
        {
            summary = "D3D12 Agility SDK Missing or Version Mismatch (0x887e0003 / D3D12_ERROR_INVALID_REDIST).\n" +
                      "larp.exe requires x64 Microsoft.Direct3D.D3D12 Agility SDK " + ExpectedAgilityPackageVersion +
                      " (D3D12SDKVersion " + GetExpectedAgilitySdkVersion() + ") in bin\\D3D12\\D3D12Core.dll. " +
                      "Click below to download and install the exact matching Agility SDK.";
            fixLabel = "Download / Repair Agility SDK " + ExpectedAgilityPackageVersion;
            fixAction = delegate
            {
                SwitchTab("Setup");
                StartMissingDllDownload();
            };
        }
        else if (combined.Contains("1455") || combined.Contains("error_commitment_limit") || combined.Contains("commit limit") ||
                 combined.Contains("refused to commit pages") || combined.Contains("pagefile") || combined.Contains("paging file"))
        {
            summary = "Windows Virtual Memory / Pagefile Too Small (Error 1455).\nWindows ran out of commit space while committing game memory. Increase your Windows Paging File size (recommended: 24–32 GB) or close heavy background apps.";
            fixLabel = "Open Windows Performance / Virtual Memory";
            fixAction = delegate { SafeOpenPath("SystemPropertiesPerformance.exe", ""); };
        }
        else if (combined.Contains("887a0005") || combined.Contains("887a0006") || combined.Contains("887a0007") ||
                 combined.Contains("-2005270523") || combined.Contains("-2005270522") ||
                 combined.Contains("device_removed") || combined.Contains("device_hung") || combined.Contains("device_reset") ||
                 combined.Contains("host gpu failure") || combined.Contains("8007000e") || combined.Contains("no memory to fetch") || combined.Contains("out of video memory"))
        {
            summary = "GPU Device Removed / Hung or Out of Video Memory (0x887A0005 / 0x887A0006).\nThe GPU driver reset or ran out of VRAM (common right after loading a save on 8–12 GB VRAM GPUs with Series X + Hardware RT).";
            fixLabel = "Apply Safe Low-VRAM Profile";
            fixAction = delegate
            {
                ApplySafeLowVramProfile();
                MessageBox.Show("Switched to Series S, Hardware RT Off, 2500 MB stream budget (and Dynamic VRAM on <=10 GB cards).", "Safe Profile Applied", MessageBoxButton.OK, MessageBoxImage.Information);
            };
        }
        else if (combined.Contains("-1073740791") || combined.Contains("c0000409") || combined.Contains("stack_buffer_overrun") || combined.Contains("fastfail"))
        {
            summary = "Fatal Stack / Fast-Fail Termination (-1073740791 / 0xC0000409).\nA critical fast-fail exception occurred inside the runtime, GPU driver, or an injected overlay (Discord / MSI Afterburner / RivaTuner / ReShade). Disable third-party overlays and clear compiled shader/pipeline caches.";
            fixLabel = "Clear Shader & Pipeline Cache";
            fixAction = delegate
            {
                ClearShaderAndPipelineCachesOnlyAsync(
                    "Cleared compiled shader and pipeline caches safely. Also disable third-party overlays before relaunching.",
                    "Cache Cleared",
                    false);
            };
        }
        else if ((combined.Contains("c0000005") || combined.Contains("-1073741819") || combined.Contains("access_violation")) &&
                 (combined.Contains("larp-image-") || (!combined.Contains("amdxc64") && !combined.Contains("blob refused") && !combined.Contains("damaged blob"))))
        {
            Match frame0Match = Regex.Match(crashTail, @"^\s*#0\s+([^\r\n]+)", RegexOptions.Multiline);
            Match atMatch = Regex.Match(crashTail, @"(larp-image-[^\s]+\.dll\+0x[0-9a-fA-F]+)", RegexOptions.IgnoreCase);
            Match opMatch = Regex.Match(crashTail, @"\((read|write|execute)\s+0x[0-9a-fA-F]+[^)]*\)", RegexOptions.IgnoreCase);
            string frame0 = frame0Match.Success ? frame0Match.Groups[1].Value.Trim() : (atMatch.Success ? atMatch.Groups[1].Value : "unknown offset");
            string opDetail = opMatch.Success ? " (" + opMatch.Value.Trim('(', ')') + ")" : "";
            summary = "Access Violation (0xC0000005) at #0 " + frame0 + opDetail + ".\n" +
                      "A read/write access violation occurred in title code. Verify Windows Virtual Memory / Pagefile (24–32 GB recommended), and if this occurred right after updating, clear compiled shaders and re-run Warm Up Shaders & Pipelines in Setup.";
            fixLabel = "Clear Shader Cache & Open Setup";
            fixAction = delegate
            {
                ClearShaderAndPipelineCachesOnlyAsync(
                    "Cleared compiled shader and pipeline caches safely (saves & DirectStorage cache kept). Re-run Warm Up Shaders & Pipelines in Setup, and check Windows Virtual Memory if the issue persists.",
                    "Ready for Warmup",
                    true);
            };
        }
        else if (combined.Contains("amdxc64") || combined.Contains("c0000005") || combined.Contains("-1073741819") || combined.Contains("access_violation") || combined.Contains("blob refused") || combined.Contains("damaged blob"))
        {
            summary = "Access Violation / Stale Shader or Pipeline Cache (0xC0000005).\nIncompatible DXIL shaders or driver PSO blobs after a runtime or GPU driver update can crash amdxc64.dll during world entry. Clearing compiled shaders & PSO blobs preserves your saves and DirectStorage cache.";
            fixLabel = "Clear Shader & Pipeline Cache";
            fixAction = delegate
            {
                ClearShaderAndPipelineCachesOnlyAsync(
                    "Cleared compiled shader and pipeline caches safely. Your saves and DirectStorage cache were kept.",
                    "Cache Cleared",
                    false);
            };
        }
        else if (combined.Contains("247af2d") || combined.Contains("80000003") || combined.Contains("-2147483645") || combined.Contains("ui_pool"))
        {
            summary = "UI Resolution Pool Assertion (0x80000003 / +0x247AF2D).\nA non-standard resolution or mismatched pool setting triggered a title assertion during initialization. Resetting Output Resolution to Default (Auto) or standard 1920x1080 / 3840x2160 resolves it.";
            fixLabel = "Reset Output Resolution to Default";
            fixAction = delegate
            {
                SetF10Value("resolution", "default");
                MessageBox.Show("Output Resolution reset to Default (Auto) in settings.ini.", "Resolution Reset", MessageBoxButton.OK, MessageBoxImage.Information);
            };
        }
        else if (!string.IsNullOrEmpty(stallTail) || combined.Contains("watchdog"))
        {
            summary = "Game Frame Stall or Title Watchdog Timeout.\nShader compilation or background streaming stalled frame start. Lower Shader Compile Threads in Setup or enable 'Disable Title Watchdog' in Settings.";
        }
        else if (exitCode != 0)
        {
            summary = "larp.exe exited unexpectedly with code " + exitCode + " (0x" + exitCode.ToString("X", CultureInfo.InvariantCulture) + ").\nReview the log tail below or run Warm Up Shaders & Pipelines in Setup before launching.";
        }
        else if (string.IsNullOrEmpty(crashTail) && string.IsNullOrEmpty(stallTail))
        {
            summary = "No crash logs recorded yet in data\\7952987A\\crashes.log.";
        }
        else
        {
            summary = "Review the most recent entries in crashes.log / play.log below.";
        }
    }

    private void ShowCrashDiagnosticsDialog(int exitCode)
    {
        string summary, fixLabel, logExcerpt, rawLogPath;
        Action fixAction;
        AnalyzeCrashLogs(exitCode, out summary, out fixLabel, out fixAction, out logExcerpt, out rawLogPath);

        Window dlg = new Window
        {
            Title = exitCode != 0 ? "Crash Diagnostics (Exit 0x" + exitCode.ToString("X", CultureInfo.InvariantCulture) + ")" : "Smart Crash Log Reader",
            Width = 680,
            Height = 470,
            MinWidth = 540,
            MinHeight = 360,
            WindowStartupLocation = IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("Segoe UI")
        };
        if (IsVisible) dlg.Owner = this;
        dlg.Resources = Resources;
        dlg.SetResourceReference(BackgroundProperty, "BgApp");
        dlg.SetResourceReference(ForegroundProperty, "FgPrimary");
        dlg.SourceInitialized += delegate { ApplyTitleBarThemeToWindow(dlg); };

        Grid root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        StackPanel sumPanel = new StackPanel();
        sumPanel.Children.Add(MakeSectionLabel("DIAGNOSIS"));
        TextBlock sumTxt = new TextBlock { Text = summary, FontSize = 13, Margin = new Thickness(0, 6, 0, 0), TextWrapping = TextWrapping.Wrap };
        sumTxt.SetResourceReference(TextBlock.ForegroundProperty, exitCode != 0 ? "WarnAmber" : "FgPrimary");
        sumPanel.Children.Add(sumTxt);
        Border sumCard = MakeCard(sumPanel);
        sumCard.Margin = new Thickness(0, 0, 0, 12);
        root.Children.Add(sumCard);

        TextBox tb = new TextBox
        {
            Text = logExcerpt,
            IsReadOnly = true,
            FontFamily = new FontFamily("Consolas"),
            FontSize = 11.5,
            Padding = new Thickness(10, 8, 10, 8),
            BorderThickness = new Thickness(1),
            TextWrapping = TextWrapping.NoWrap,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        tb.SetResourceReference(TextBox.BackgroundProperty, "BgInput");
        tb.SetResourceReference(TextBox.ForegroundProperty, "FgMuted");
        tb.SetResourceReference(TextBox.BorderBrushProperty, "BorderSub");
        tb.ScrollToEnd();
        Grid.SetRow(tb, 1);
        root.Children.Add(tb);

        WrapPanel btns = new WrapPanel { Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        if (!string.IsNullOrEmpty(fixLabel) && fixAction != null)
        {
            Button btnFix = MakeButton(fixLabel, "Accent", "AccentFg", 0, 34, 12.5, true);
            btnFix.Padding = new Thickness(14, 0, 14, 0);
            btnFix.Margin = new Thickness(0, 0, 10, 0);
            btnFix.Click += delegate { fixAction(); dlg.Close(); };
            btns.Children.Add(btnFix);
        }
        Button btnRaw = MakeButton(File.Exists(rawLogPath) ? "Open Raw Log" : "Open Data Folder", "BgInput", "FgPrimary", 145, 34, 12.5, false);
        btnRaw.Margin = new Thickness(0, 0, 10, 0);
        btnRaw.Click += delegate
        {
            if (File.Exists(rawLogPath)) SafeOpenPath("notepad.exe", rawLogPath);
            else { try { Directory.CreateDirectory(rawLogPath); } catch { } SafeOpenPath("explorer.exe", rawLogPath); }
        };
        btns.Children.Add(btnRaw);

        Button btnClose = MakeButton("Close", "BgInput", "FgPrimary", 90, 34, 12.5, false);
        btnClose.Click += delegate { dlg.Close(); };
        btns.Children.Add(btnClose);
        Grid.SetRow(btns, 2);
        root.Children.Add(btns);

        dlg.Content = root;
        dlg.ShowDialog();
    }

    private void ShowDeveloperSettingsDialog()
    {
        Window dlg = new Window
        {
            Title = "Developer Settings (v" + GetCurrentAppVersion() + ")",
            Width = 640,
            Height = 520,
            MinWidth = 540,
            MinHeight = 420,
            WindowStartupLocation = IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("Segoe UI")
        };
        if (IsVisible) dlg.Owner = this;
        dlg.Resources = Resources;
        dlg.SetResourceReference(BackgroundProperty, "BgApp");
        dlg.SetResourceReference(ForegroundProperty, "FgPrimary");
        dlg.SourceInitialized += delegate { ApplyTitleBarThemeToWindow(dlg); };

        Grid root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        StackPanel hdrPanel = new StackPanel();
        hdrPanel.Children.Add(MakeSectionLabel("RUNTIME OPTIMIZATION & DIAGNOSTIC FLAGS"));
        TextBlock hdrTxt = new TextBlock
        {
            Text = "Persisted in launcher.cfg and exported to larp.exe at launch. Changes take effect on the next game start.",
            FontSize = 12,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        hdrTxt.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        hdrPanel.Children.Add(hdrTxt);
        Border hdrCard = MakeCard(hdrPanel);
        hdrCard.Margin = new Thickness(0, 0, 0, 12);
        root.Children.Add(hdrCard);

        ScrollViewer sv = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        StackPanel listPanel = new StackPanel();
        Action populateRows = null;
        populateRows = delegate
        {
            listPanel.Children.Clear();

            StackPanel optPanel = new StackPanel();
            optPanel.Children.Add(MakeSectionLabel("CPU & GPU OPTIMIZATIONS"));
            optPanel.Children.Add(MakeTitledToggleRow(
                "Give-Back VRAM Relief",
                "Enables safe VRAM over-budget give-back relief in larp-gpu.",
                "LARP_OPT_GIVE_BACK_RELIEF (Default: On)",
                optGiveBackRelief,
                delegate(bool b) { optGiveBackRelief = b; SaveLauncherConfig(); }));
            optPanel.Children.Add(MakeTitledToggleRow(
                "Pieces Size Index",
                "Uses O(log N) best-fit size index for pieces free-list allocations.",
                "LARP_OPT_PIECES_SIZE_INDEX (Default: On)",
                optPiecesSizeIndex,
                delegate(bool b) { optPiecesSizeIndex = b; SaveLauncherConfig(); }));
            optPanel.Children.Add(MakeTitledToggleRow(
                "Fast Command Staging",
                "Enables stage_lists scratch reuse, 64 KiB Built keep cap, and standing-table fast path.",
                "LARP_OPT_STAGE_FAST (Default: On)",
                optStageFast,
                delegate(bool b) { optStageFast = b; SaveLauncherConfig(); }));
            optPanel.Children.Add(MakeTitledToggleRow(
                "Frame-Bounded Shadow TLS Cache",
                "Caches non-fed BUFFERS lookups per thread within the current frame (8 slots).",
                "LARP_OPT_SHADOW_TLS (Default: On)",
                optShadowTls,
                delegate(bool b) { optShadowTls = b; SaveLauncherConfig(); }));
            listPanel.Children.Add(MakeCard(optPanel));

            StackPanel abPanel = new StackPanel();
            abPanel.Children.Add(MakeSectionLabel("A/B TESTING & DIAGNOSTICS"));
            abPanel.Children.Add(MakeTitledToggleRow(
                "WC Upload Coalescing (Heap Merge Gap)",
                "Coalesces fed-heap writes (4096 B gap) for A/B testing write-combined upload batching.",
                "LARP_HEAP_MERGE_GAP=4096 when On (Default: Off)",
                heapMergeGap,
                delegate(bool b) { heapMergeGap = b; SaveLauncherConfig(); }));
            abPanel.Children.Add(MakeTitledToggleRow(
                "GPU Crash Breadcrumbs (DRED)",
                "Records D3D12 device-removed diagnostics (synced with Advanced Engine Tuning).",
                "LARP_D3D12_DRED (Default: Off)",
                dredEnabled,
                delegate(bool b)
                {
                    dredEnabled = b;
                    SaveLauncherConfig();
                    if (activeTab == "Settings")
                        ShowSettingsCategory(activeSettingsGroup);
                }));
            listPanel.Children.Add(MakeCard(abPanel));
        };
        populateRows();

        sv.Content = listPanel;
        Grid.SetRow(sv, 1);
        root.Children.Add(sv);

        WrapPanel btns = new WrapPanel { Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        Button btnDefaults = MakeButton("Reset to Defaults", "BgInput", "FgPrimary", 140, 34, 12.5, false);
        btnDefaults.Margin = new Thickness(0, 0, 10, 0);
        btnDefaults.Click += delegate
        {
            optGiveBackRelief = true;
            optPiecesSizeIndex = true;
            optStageFast = true;
            optShadowTls = true;
            heapMergeGap = false;
            dredEnabled = false;
            SaveLauncherConfig();
            populateRows();
            if (activeTab == "Settings")
                ShowSettingsCategory(activeSettingsGroup);
        };
        btns.Children.Add(btnDefaults);

        Button btnClose = MakeButton("Close", "Accent", "AccentFg", 96, 34, 12.5, true);
        btnClose.Click += delegate { dlg.Close(); };
        btns.Children.Add(btnClose);
        Grid.SetRow(btns, 2);
        root.Children.Add(btns);

        dlg.Content = root;
        dlg.ShowDialog();
    }

    private void ClearCache()
    {
        if (cacheClearRunning) return;
        string cacheDir = System.IO.Path.Combine(baseDir, "cache");
        if (!Directory.Exists(cacheDir))
        {
            cachedCacheMb = 0;
            UpdateCacheLabels();
            SetStatusText(lblSetupFeedback, "Shader cache is already empty.", "FgMuted");
            return;
        }
        if (MessageBox.Show("Delete shader & pipeline cache? Next launch will rebuild it once.", "Clear Cache",
            MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
            return;

        cacheClearRunning = true;
        if (btnSetupClearCache != null) btnSetupClearCache.IsEnabled = false;
        SetStatusText(lblSetupFeedback, "Clearing shader & pipeline cache...", "WarnAmber");

        Task.Run(delegate
        {
            string errMsg = null;
            try
            {
                if (Directory.Exists(cacheDir))
                {
                    ClearDirectoryReadOnly(cacheDir);
                    Directory.Delete(cacheDir, true);
                }
                Directory.CreateDirectory(cacheDir);
            }
            catch (Exception ex)
            {
                errMsg = ex.Message;
                try { Directory.CreateDirectory(cacheDir); } catch { }
            }

            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    cacheClearRunning = false;
                    if (btnSetupClearCache != null) btnSetupClearCache.IsEnabled = true;
                    if (windowClosing) return;
                    cachedCacheMb = null;
                    if (errMsg == null)
                    {
                        SetStatusText(lblSetupFeedback, "Shader & pipeline cache cleared.", "OkGreen");
                    }
                    else
                    {
                        SetStatusText(lblSetupFeedback, "Cache partially cleared (some files locked): " + errMsg, "WarnAmber");
                        MessageBox.Show("Close the game before clearing cache:\n" + errMsg, "Clear Cache Error", MessageBoxButton.OK, MessageBoxImage.Error);
                    }
                    // Always rescan cache size even on partial delete
                    TriggerCacheSizeScan();
                }));
            }
            catch
            {
                cacheClearRunning = false;
            }
        });
    }

    private static void SafeOpenPath(string exe, string pathArg)
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo();
            psi.FileName = exe;
            psi.Arguments = "\"" + pathArg + "\"";
            psi.UseShellExecute = true;
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not open:\n" + pathArg + "\n\n" + ex.Message, "Open Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    // ==================== CONTROLS.INI TWO-WAY SYNC ====================
    private string GetControlsIniPath(bool forWrite)
    {
        if (!string.IsNullOrEmpty(controlsIniCustomPath))
        {
            string custom = controlsIniCustomPath.Trim();
            if (forWrite || File.Exists(custom))
                return custom;
        }
        string rootIni = System.IO.Path.Combine(baseDir, "controls.ini");
        string dataIni = System.IO.Path.Combine(baseDir, "data", "7952987A", "controls.ini");
        string binIni = System.IO.Path.Combine(baseDir, "bin", "controls.ini");
        if (File.Exists(rootIni)) return rootIni;
        if (File.Exists(dataIni)) return dataIni;
        if (File.Exists(binIni)) return binIni;
        return forWrite ? dataIni : rootIni;
    }

    private void LoadControlsIni()
    {
        for (int i = 0; i < keybindDefs.Length; i++)
        {
            keybindDefs[i].Primary = keybindDefs[i].DefaultPrimary;
            keybindDefs[i].Secondary = keybindDefs[i].DefaultSecondary;
        }
        string path = GetControlsIniPath(false);
        if (!File.Exists(path)) return;
        try
        {
            Dictionary<string, string> entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string text = File.ReadAllText(path, Encoding.UTF8);
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            using (StringReader sr = new StringReader(text))
            {
                string raw;
                while ((raw = sr.ReadLine()) != null)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#") || line.StartsWith("[")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string v = line.Substring(eq + 1);
                    int c = v.IndexOfAny(new char[] { ';', '#' });
                    if (c >= 0) v = v.Substring(0, c);
                    v = v.Trim();
                    entries[k] = v;
                    if (k == "sensitivity" || k == "mouse_sensitivity") mouseSensitivity = v;
                    else if (k == "invert_y") mouseInvertY = (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "wheel_invert") wheelInvert = (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "vehicle_auto_center") vehicleAutoCenter = !(v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase));
                }
            }
            for (int i = 0; i < keybindDefs.Length; i++)
            {
                KeybindDef def = keybindDefs[i];
                string val;
                if (!entries.TryGetValue(def.IniKey, out val) && !string.IsNullOrEmpty(def.AliasKey))
                    entries.TryGetValue(def.AliasKey, out val);
                if (val == null) continue;
                string[] parts = val.Split(',');
                List<string> toks = new List<string>();
                for (int p = 0; p < parts.Length; p++)
                {
                    string t = parts[p].Trim();
                    if (t.Length > 0) toks.Add(t);
                }
                def.Primary = toks.Count > 0 ? toks[0] : "";
                def.Secondary = toks.Count > 1 ? toks[1] : "";
            }
            for (int i = 0; i < keybindDefs.Length; i++)
            {
                UpdateSingleKeybindBadge(keybindDefs[i], 0);
                UpdateSingleKeybindBadge(keybindDefs[i], 1);
            }
        }
        catch { }
    }

    private static string ReadAllTextSharedWithRetry(string path)
    {
        Exception lastEx = null;
        int[] delays = new int[] { 35, 75, 140 };
        for (int attempt = 0; attempt <= delays.Length; attempt++)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (StreamReader sr = new StreamReader(fs, Encoding.UTF8, true))
                {
                    return sr.ReadToEnd();
                }
            }
            catch (IOException ex)
            {
                lastEx = ex;
                if (attempt < delays.Length) Thread.Sleep(delays[attempt]);
            }
            catch (UnauthorizedAccessException ex)
            {
                lastEx = ex;
                if (attempt < delays.Length) Thread.Sleep(delays[attempt]);
            }
        }
        if (lastEx != null) throw lastEx;
        return "";
    }

    private static bool WriteFileAtomicallyWithRetry(string targetPath, string content, string label)
    {
        string tmp = targetPath + ".new";
        Exception lastEx = null;
        int[] delays = new int[] { 40, 80, 160 };
        try
        {
            string dir = System.IO.Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            for (int attempt = 0; attempt <= delays.Length; attempt++)
            {
                try
                {
                    File.WriteAllText(tmp, content, new UTF8Encoding(false));
                    if (File.Exists(targetPath))
                        File.Replace(tmp, targetPath, null);
                    else
                        File.Move(tmp, targetPath);
                    return true;
                }
                catch (IOException ex)
                {
                    lastEx = ex;
                    if (attempt < delays.Length) Thread.Sleep(delays[attempt]);
                }
                catch (UnauthorizedAccessException ex)
                {
                    lastEx = ex;
                    if (attempt < delays.Length) Thread.Sleep(delays[attempt]);
                }
            }
        }
        catch (Exception ex)
        {
            lastEx = ex;
        }
        finally
        {
            try
            {
                if (File.Exists(tmp))
                    File.Delete(tmp);
            }
            catch { }
        }

        if (lastEx != null)
            Trace.WriteLine("[SanLauncher] Failed to save " + label + " (" + targetPath + "): " + lastEx.Message);
        return false;
    }

    private void SaveControlsIni()
    {
        try
        {
            string path = GetControlsIniPath(true);
            string dir = System.IO.Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            List<string> lines;
            if (File.Exists(path))
            {
                string existing = ReadAllTextSharedWithRetry(path);
                if (existing.Length > 0 && existing[0] == '\uFEFF') existing = existing.Substring(1);
                lines = new List<string>(existing.Replace("\r\n", "\n").Split('\n'));
                if (lines.Count > 0 && lines[lines.Count - 1] == "") lines.RemoveAt(lines.Count - 1);
            }
            else
            {
                lines = new List<string>();
                lines.Add("; Managed by San AMD-Enhanced Launcher (custom M&K bindings for larp)");
            }

            SetFlatIniLine(lines, "sensitivity", mouseSensitivity);
            SetFlatIniLine(lines, "invert_y", mouseInvertY ? "1" : "0");
            SetFlatIniLine(lines, "wheel_invert", wheelInvert ? "1" : "0");
            SetFlatIniLine(lines, "vehicle_auto_center", vehicleAutoCenter ? "1" : "0");

            for (int i = 0; i < keybindDefs.Length; i++)
            {
                KeybindDef def = keybindDefs[i];
                if (!string.IsNullOrEmpty(def.AliasKey) && !string.Equals(def.AliasKey, def.IniKey, StringComparison.OrdinalIgnoreCase))
                    RemoveFlatIniLine(lines, def.AliasKey);
                string p = def.Primary != null ? def.Primary.Trim() : "";
                string s = def.Secondary != null ? def.Secondary.Trim() : "";
                if (p.Length > 0 && s.Length > 0)
                    SetFlatIniLine(lines, def.IniKey, p + ", " + s);
                else if (p.Length > 0)
                    SetFlatIniLine(lines, def.IniKey, p);
                else if (s.Length > 0)
                    SetFlatIniLine(lines, def.IniKey, s);
                else
                    RemoveFlatIniLine(lines, def.IniKey);
            }

            WriteFileAtomicallyWithRetry(path, string.Join("\n", lines.ToArray()) + "\n", "controls.ini");
        }
        catch (Exception ex)
        {
            Trace.WriteLine("[SanLauncher] SaveControlsIni error: " + ex.Message);
        }
    }

    private static void RemoveFlatIniLine(List<string> lines, string key)
    {
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            string t = lines[i].Trim();
            if (t.Length == 0 || t.StartsWith(";") || t.StartsWith("#") || t.StartsWith("[")) continue;
            int eq = t.IndexOf('=');
            if (eq <= 0) continue;
            string k = t.Substring(0, eq).Trim();
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
                lines.RemoveAt(i);
        }
    }

    private string GetQuickFrameGenChoice()
    {
        string fgMode = GetF10Value("frame_generation");
        string fgBackend = GetF10Value("frame_generator");
        if (string.Equals(fgMode, "off", StringComparison.OrdinalIgnoreCase))
            return "off";
        if (string.Equals(fgMode, "default", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(fgBackend, "xess", StringComparison.OrdinalIgnoreCase)) return "xess";
            if (!string.Equals(fgBackend, "fsr", StringComparison.OrdinalIgnoreCase)) return "off";
        }
        else if (string.Equals(fgBackend, "xess", StringComparison.OrdinalIgnoreCase))
        {
            return "xess";
        }

        if (!IsRdna4FeatureSupported())
            return "fsr_31";
        if (string.Equals(fsrFgVersion, "4.0", StringComparison.OrdinalIgnoreCase))
            return "fsr_40";
        if (string.Equals(fsrFgVersion, "3.1", StringComparison.OrdinalIgnoreCase))
            return "fsr_31";
        if (string.Equals(fsrVersion, "4", StringComparison.OrdinalIgnoreCase) ||
            (string.Equals(fsrVersion, "auto", StringComparison.OrdinalIgnoreCase) && IsRdna4Gpu()))
            return "fsr_40";
        return "fsr_31";
    }

    private void ApplyQuickFrameGenChoice(string choice)
    {
        if (string.Equals(choice, "off", StringComparison.OrdinalIgnoreCase))
        {
            f10Values["frame_generation"] = "off";
        }
        else if (string.Equals(choice, "xess", StringComparison.OrdinalIgnoreCase))
        {
            string curFg = GetF10Value("frame_generation");
            if (string.Equals(curFg, "off", StringComparison.OrdinalIgnoreCase) || string.Equals(curFg, "default", StringComparison.OrdinalIgnoreCase))
                f10Values["frame_generation"] = "2x";
            f10Values["frame_generator"] = "xess";
        }
        else
        {
            bool want40 = string.Equals(choice, "fsr_40", StringComparison.OrdinalIgnoreCase) && IsRdna4FeatureSupported();
            fsrFgVersion = want40 ? "4.0" : "3.1";
            string curFg = GetF10Value("frame_generation");
            if (string.Equals(curFg, "off", StringComparison.OrdinalIgnoreCase) || string.Equals(curFg, "default", StringComparison.OrdinalIgnoreCase))
                f10Values["frame_generation"] = "2x";
            f10Values["frame_generator"] = "fsr";
        }
        SaveLauncherConfig();
        SaveSettingsIni();
        RefreshAll();
        if (string.Equals(choice, "xess", StringComparison.OrdinalIgnoreCase))
        {
            bool xFgOk, xEllOk;
            if (!HasXeSsFgDlls(out xFgOk, out xEllOk))
                SetStatusText(lblPlayFeedback, BuildMissingXessNotice(false, true, true, xFgOk, xEllOk), "WarnAmber");
        }
    }

    private void OpenControlsIni()
    {
        string path = GetControlsIniPath(true);
        if (!File.Exists(path)) SaveControlsIni();
        SafeOpenPath("notepad.exe", path);
    }

    private static void SetFlatIniLine(List<string> lines, string key, string value)
    {
        string formatted = key + " = " + value;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            string t = lines[i].Trim();
            if (t.Length == 0 || t.StartsWith(";") || t.StartsWith("#") || t.StartsWith("[")) continue;
            int eq = t.IndexOf('=');
            if (eq <= 0) continue;
            string k = t.Substring(0, eq).Trim();
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                lines[i] = formatted;
                return;
            }
        }
        lines.Add(formatted);
    }

    // ==================== SETTINGS.INI TWO-WAY SYNC ====================
    private void ApplySilentDefaultsIfUnset()
    {
        if (!File.Exists(settingsIniPath))
        {
            f10Values["taa"] = "default";
            f10Values["volumetrics_raymarch_resolution_unclamped"] = "off";
            f10Values["vrs_enabled"] = "on";
            SaveSettingsIni();
        }
    }

    private string GetF10Value(string key)
    {
        string val;
        if (f10Values.TryGetValue(key, out val) && !string.IsNullOrEmpty(val))
            return val;
        return "default";
    }

    private string GetF10ValueForIniWrite(string key)
    {
        string val = GetF10Value(key);
        // Never write invalid "ultra quality" to settings.ini (settings.rs accepts "quality"; launcher exports LARP_UPSCALER_SCALE=0.7692)
        if (string.Equals(key, "upscaler_mode", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(val, "ultra quality", StringComparison.OrdinalIgnoreCase))
            return "quality";
        return val;
    }

    private void SetF10Value(string key, string val)
    {
        if (string.Equals(key, "upscaler_mode", StringComparison.OrdinalIgnoreCase))
        {
            upscalerUltraQuality = string.Equals(val, "ultra quality", StringComparison.OrdinalIgnoreCase);
            SaveLauncherConfig();
        }
        if (string.IsNullOrEmpty(val) || string.Equals(val, "default", StringComparison.OrdinalIgnoreCase))
            f10Values.Remove(key);
        else
            f10Values[key] = val;
        if (string.Equals(key, "frame_generator", StringComparison.OrdinalIgnoreCase))
        {
            if (string.Equals(val, "xess", StringComparison.OrdinalIgnoreCase) || string.Equals(val, "fsr", StringComparison.OrdinalIgnoreCase))
            {
                string curFg = GetF10Value("frame_generation");
                if (string.Equals(curFg, "off", StringComparison.OrdinalIgnoreCase) || string.Equals(curFg, "default", StringComparison.OrdinalIgnoreCase))
                    f10Values["frame_generation"] = "2x";
            }
        }
        if (string.Equals(key, "hdr", StringComparison.OrdinalIgnoreCase))
        {
            hdrEnabled = string.Equals(val, "on", StringComparison.OrdinalIgnoreCase);
            SaveLauncherConfig();
        }
        if (string.Equals(key, "depth_of_field", StringComparison.OrdinalIgnoreCase))
        {
            depthOfField = !string.Equals(val, "off", StringComparison.OrdinalIgnoreCase);
            SaveLauncherConfig();
        }
        if (string.Equals(key, "anisotropy", StringComparison.OrdinalIgnoreCase))
        {
            anisotropyLevel = IniToAnisotropy(val);
            SaveLauncherConfig();
        }
        if (string.Equals(key, "sharpen_mode", StringComparison.OrdinalIgnoreCase))
        {
            sharpenMode = IniToSharpenMode(val);
            SaveLauncherConfig();
        }
        if (string.Equals(key, "cas_sharpness", StringComparison.OrdinalIgnoreCase))
        {
            casSharpness = IniToCasSharpness(val);
            SaveLauncherConfig();
        }
        if (string.Equals(key, "lighting_filter", StringComparison.OrdinalIgnoreCase))
        {
            lightingFilter = !string.Equals(val, "off", StringComparison.OrdinalIgnoreCase);
            SaveLauncherConfig();
        }
        if (string.Equals(key, "interior_fix", StringComparison.OrdinalIgnoreCase))
        {
            interiorPeakLimiter = !string.Equals(val, "off", StringComparison.OrdinalIgnoreCase);
            SaveLauncherConfig();
        }
        SaveSettingsIni();
        if ((string.Equals(key, "frame_generator", StringComparison.OrdinalIgnoreCase)
                || string.Equals(key, "upscaler", StringComparison.OrdinalIgnoreCase))
            && activeTab == "Settings")
            ShowSettingsCategory(activeSettingsGroup);
        RefreshAll();
        if (string.Equals(key, "upscaler", StringComparison.OrdinalIgnoreCase)
            && string.Equals(val, "xess", StringComparison.OrdinalIgnoreCase)
            && !HasXeSsSrDll())
        {
            SetStatusText(lblPlayFeedback, BuildMissingXessNotice(true, false, false, true, true), "WarnAmber");
        }
        if (string.Equals(key, "frame_generator", StringComparison.OrdinalIgnoreCase)
            && string.Equals(val, "xess", StringComparison.OrdinalIgnoreCase))
        {
            bool xFgOk, xEllOk;
            if (!HasXeSsFgDlls(out xFgOk, out xEllOk))
                SetStatusText(lblPlayFeedback, BuildMissingXessNotice(false, true, true, xFgOk, xEllOk), "WarnAmber");
        }
    }

    private void OnWeatherFixToggled(bool enable)
    {
        if (enable)
        {
            string saveRoot = System.IO.Path.Combine(baseDir, "data", "7952987A");
            bool hasSaveData = Directory.Exists(System.IO.Path.Combine(saveRoot, "saves")) ||
                               Directory.Exists(System.IO.Path.Combine(saveRoot, "storage"));
            if (!weatherFixSaveBackedUp && hasSaveData)
            {
                if (!BackupSaves(true))
                {
                    if (chkWeatherFix != null)
                    {
                        suppressSync = true;
                        chkWeatherFix.IsChecked = false;
                        suppressSync = false;
                    }
                    return;
                }
                weatherFixSaveBackedUp = true;
                SaveLauncherConfig();
                SetStatusText(lblPlayFeedback, "Created timestamped save backup in data\\backups\\ before enabling Dynamic Weather Fix.", "OkGreen");
            }
            SetF10Value("weather_fix", "on");
        }
        else
        {
            SetF10Value("weather_fix", "off");
        }
    }

    private static string AnisotropyToIni(string level)
    {
        if (string.Equals(level, "2", StringComparison.OrdinalIgnoreCase)) return "2x";
        if (string.Equals(level, "4", StringComparison.OrdinalIgnoreCase)) return "4x";
        if (string.Equals(level, "8", StringComparison.OrdinalIgnoreCase)) return "8x";
        if (string.Equals(level, "16", StringComparison.OrdinalIgnoreCase)) return "16x";
        return "default";
    }

    private static string IniToAnisotropy(string val)
    {
        if (string.IsNullOrEmpty(val)) return "Auto";
        string t = val.Trim().ToLowerInvariant();
        if (t == "2" || t == "2x") return "2";
        if (t == "4" || t == "4x") return "4";
        if (t == "8" || t == "8x") return "8";
        if (t == "16" || t == "16x") return "16";
        return "Auto";
    }

    private static string SharpenModeToIni(string mode)
    {
        if (string.Equals(mode, "cas", StringComparison.OrdinalIgnoreCase)) return "CAS";
        if (string.Equals(mode, "nis", StringComparison.OrdinalIgnoreCase)) return "NIS";
        if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase)) return "off";
        return "default";
    }

    private static string IniToSharpenMode(string val)
    {
        if (string.IsNullOrEmpty(val)) return "auto";
        string t = val.Trim().ToLowerInvariant();
        if (t == "cas") return "cas";
        if (t == "nis") return "nis";
        if (t == "off") return "off";
        return "auto";
    }

    private static string CasSharpnessToIni(double val)
    {
        double snapped = Math.Round(Math.Max(0.0, Math.Min(1.0, val)), 1, MidpointRounding.AwayFromZero);
        if (Math.Abs(snapped - 0.5) < 0.05) return "default";
        return snapped.ToString("0.0", CultureInfo.InvariantCulture);
    }

    private static double IniToCasSharpness(string val)
    {
        if (string.IsNullOrEmpty(val) || string.Equals(val, "default", StringComparison.OrdinalIgnoreCase))
            return 0.5;
        double parsed;
        if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out parsed) && !double.IsNaN(parsed))
            return Math.Max(0.0, Math.Min(1.0, Math.Round(parsed, 2)));
        return 0.5;
    }

    private void SetWave6F10Value(string key, string iniVal)
    {
        if (string.IsNullOrEmpty(iniVal) || string.Equals(iniVal, "default", StringComparison.OrdinalIgnoreCase))
            f10Values.Remove(key);
        else
            f10Values[key] = iniVal;

        ComboBox cb;
        if (f10Combos.TryGetValue(key, out cb))
        {
            bool prevSuppress = suppressSync;
            suppressSync = true;
            try { SelectComboValue(cb, GetF10Value(key)); }
            finally { suppressSync = prevSuppress; }
        }
        SaveSettingsIni();
        if (!suppressSync)
            RefreshAll();
    }

    private void ReloadSettingsIniIfChanged()
    {
        ReloadSettingsIniIfChanged(false);
    }

    private void ReloadSettingsIniIfChanged(bool suppressUiRefresh)
    {
        try
        {
            if (!File.Exists(settingsIniPath)) return;
            DateTime writeUtc = File.GetLastWriteTimeUtc(settingsIniPath);
            if (writeUtc > lastIniWriteUtc)
            {
                if (LoadSettingsIni() && !suppressUiRefresh)
                {
                    if (activeTab == "Settings")
                        ShowSettingsCategory(activeSettingsGroup);
                    RefreshAll();
                }
            }
        }
        catch { }
    }

    private bool LoadSettingsIni()
    {
        if (!File.Exists(settingsIniPath))
        {
            f10Values.Clear();
            unknownIniEntries.Clear();
            lastIniWriteUtc = DateTime.MinValue;
            return true;
        }

        Dictionary<string, F10Option> known = new Dictionary<string, F10Option>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < AllF10Options.Length; i++)
            known[AllF10Options[i].Key] = AllF10Options[i];

        Dictionary<string, string> tempF10 = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, string> tempUnknown = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        DateTime readWriteUtc;

        try
        {
            readWriteUtc = File.GetLastWriteTimeUtc(settingsIniPath);
            string text = ReadAllTextSharedWithRetry(settingsIniPath);
            if (text.Length > 0 && text[0] == '\uFEFF')
                text = text.Substring(1);

            using (StringReader sr = new StringReader(text))
            {
                string raw;
                while ((raw = sr.ReadLine()) != null)
                {
                    string line = raw.Trim();
                    if (line.Length == 0 || line.StartsWith(";") || line.StartsWith("#") || line.StartsWith("[")) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string k = line.Substring(0, eq).Trim();
                    string v = line.Substring(eq + 1);
                    int commentIdx = v.IndexOfAny(new char[] { ';', '#' });
                    if (commentIdx >= 0) v = v.Substring(0, commentIdx);
                    v = v.Trim();

                    F10Option opt;
                    if (known.TryGetValue(k, out opt))
                    {
                        string normalized = NormalizeIniChoice(opt, v);
                        if (string.Equals(normalized, "default", StringComparison.OrdinalIgnoreCase))
                            tempF10.Remove(opt.Key);
                        else
                            tempF10[opt.Key] = normalized;
                    }
                    else
                    {
                        tempUnknown[k] = v;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            // Keep existing f10Values intact if larp.exe holds a transient lock on settings.ini
            Trace.WriteLine("[SanLauncher] LoadSettingsIni skipped due to I/O error: " + ex.Message);
            return false;
        }

        // Only replace live state after complete, successful read & parse
        f10Values.Clear();
        foreach (KeyValuePair<string, string> kv in tempF10)
            f10Values[kv.Key] = kv.Value;
        unknownIniEntries.Clear();
        foreach (KeyValuePair<string, string> kv in tempUnknown)
            unknownIniEntries[kv.Key] = kv.Value;
        lastIniWriteUtc = readWriteUtc;

        // Reconcile Ultra Quality flag with valid settings.ini upscaler_mode ("quality")
        string iniUpMode;
        if (f10Values.TryGetValue("upscaler_mode", out iniUpMode))
        {
            if (string.Equals(iniUpMode, "ultra quality", StringComparison.OrdinalIgnoreCase))
            {
                upscalerUltraQuality = true;
            }
            else if (string.Equals(iniUpMode, "quality", StringComparison.OrdinalIgnoreCase) && upscalerUltraQuality)
            {
                f10Values["upscaler_mode"] = "ultra quality";
            }
            else
            {
                upscalerUltraQuality = false;
            }
        }
        else
        {
            upscalerUltraQuality = false;
        }

        string iniHdr;
        if (f10Values.TryGetValue("hdr", out iniHdr))
            hdrEnabled = string.Equals(iniHdr, "on", StringComparison.OrdinalIgnoreCase);
        else if (hdrEnabled)
            f10Values["hdr"] = "on";

        string iniDof;
        if (f10Values.TryGetValue("depth_of_field", out iniDof))
            depthOfField = !string.Equals(iniDof, "off", StringComparison.OrdinalIgnoreCase);
        else if (!depthOfField)
            f10Values["depth_of_field"] = "off";

        string iniAniso;
        if (f10Values.TryGetValue("anisotropy", out iniAniso))
            anisotropyLevel = IniToAnisotropy(iniAniso);
        else if (!string.Equals(anisotropyLevel, "Auto", StringComparison.OrdinalIgnoreCase))
            f10Values["anisotropy"] = AnisotropyToIni(anisotropyLevel);

        string iniSmode;
        if (f10Values.TryGetValue("sharpen_mode", out iniSmode))
            sharpenMode = IniToSharpenMode(iniSmode);
        else if (!string.Equals(sharpenMode, "auto", StringComparison.OrdinalIgnoreCase))
            f10Values["sharpen_mode"] = SharpenModeToIni(sharpenMode);

        string iniCas;
        if (f10Values.TryGetValue("cas_sharpness", out iniCas))
            casSharpness = IniToCasSharpness(iniCas);
        else if (Math.Abs(casSharpness - 0.5) >= 0.05)
            f10Values["cas_sharpness"] = CasSharpnessToIni(casSharpness);

        string iniLight;
        if (f10Values.TryGetValue("lighting_filter", out iniLight))
            lightingFilter = !string.Equals(iniLight, "off", StringComparison.OrdinalIgnoreCase);
        else if (!lightingFilter)
            f10Values["lighting_filter"] = "off";

        string iniInterior;
        if (f10Values.TryGetValue("interior_fix", out iniInterior))
            interiorPeakLimiter = !string.Equals(iniInterior, "off", StringComparison.OrdinalIgnoreCase);
        else if (!interiorPeakLimiter)
            f10Values["interior_fix"] = "off";

        return true;
    }

    private static string NormalizeIniChoice(F10Option opt, string rawVal)
    {
        if (string.IsNullOrEmpty(rawVal) || string.Equals(rawVal, "default", StringComparison.OrdinalIgnoreCase))
            return "default";

        for (int i = 0; i < opt.Choices.Length; i++)
        {
            if (string.Equals(opt.Choices[i], rawVal, StringComparison.OrdinalIgnoreCase))
                return opt.Choices[i];
        }

        if (opt.Key == "resolution")
        {
            string normRes;
            int rw, rh;
            if (TryNormalizeCustomResolution(rawVal, out normRes, out rw, out rh))
                return normRes;
        }
        if (opt.Key == "hud_placement")
        {
            if (rawVal == "0") return "centered";
            if (rawVal == "1" || string.Equals(rawVal, "screen_edges", StringComparison.OrdinalIgnoreCase)) return "screen edges";
        }
        if (opt.Key == "hud_scale")
        {
            string t = rawVal.Trim();
            if (t.EndsWith("%", StringComparison.Ordinal))
                t = t.Substring(0, t.Length - 1).Trim();
            double parsedScale;
            if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedScale))
            {
                if (parsedScale <= 5.0) parsedScale *= 100.0;
                if (Math.Abs(parsedScale - 50.0) < 0.5) return "50%";
                if (Math.Abs(parsedScale - 75.0) < 0.5) return "75%";
                if (Math.Abs(parsedScale - 100.0) < 0.5) return "100%";
                if (Math.Abs(parsedScale - 125.0) < 0.5) return "125%";
                if (Math.Abs(parsedScale - 150.0) < 0.5) return "150%";
            }
        }
        if (opt.Choices == OffOn || HasChoices(opt.Choices, "off", "on"))
        {
            if (rawVal == "0") return "off";
            if (rawVal == "1") return "on";
        }
        if (opt.Key == "upscaler")
        {
            if (rawVal == "0") return "off";
            if (rawVal == "2") return "fsr";
            if (rawVal == "3") return "xess";
        }
        if (opt.Key == "frame_generator")
        {
            if (rawVal == "2") return "fsr";
            if (rawVal == "5") return "xess";
        }
        if (opt.Key == "frame_generation")
        {
            if (rawVal == "0") return "off";
            if (rawVal == "1") return "2x";
            if (rawVal == "2") return "3x";
            if (rawVal == "3") return "4x";
        }
        if (opt.Key == "texture_detail")
        {
            if (rawVal == "0") return "full";
            if (rawVal == "1") return "1 level down";
            if (rawVal == "2") return "2 levels down";
        }
        if (opt.Choices == Qual4)
        {
            if (rawVal == "0") return "low";
            if (rawVal == "1") return "medium";
            if (rawVal == "2") return "high";
            if (rawVal == "3") return "ultra";
        }
        return rawVal;
    }

    private static bool HasChoices(string[] choices, string a, string b)
    {
        bool hasA = false, hasB = false;
        for (int i = 0; i < choices.Length; i++)
        {
            if (choices[i] == a) hasA = true;
            if (choices[i] == b) hasB = true;
        }
        return hasA && hasB;
    }

    private void SaveSettingsIni()
    {
        try
        {
            string dir = System.IO.Path.GetDirectoryName(settingsIniPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            List<string> lines;
            if (File.Exists(settingsIniPath))
            {
                string existing = ReadAllTextSharedWithRetry(settingsIniPath);
                if (existing.Length > 0 && existing[0] == '\uFEFF')
                    existing = existing.Substring(1);
                lines = new List<string>(existing.Replace("\r\n", "\n").Split('\n'));
                if (lines.Count > 0 && lines[lines.Count - 1] == "")
                    lines.RemoveAt(lines.Count - 1);

                for (int i = 0; i < AllF10Options.Length; i++)
                {
                    F10Option opt = AllF10Options[i];
                    string val = GetF10ValueForIniWrite(opt.Key);
                    SetIniLineInPlace(lines, opt.Key, val, opt.Section);
                }
            }
            else
            {
                lines = new List<string>();
                lines.Add("; Managed by San AMD-Enhanced Launcher (synced two-way with in-game F10 menu)");
                lines.Add("");
                lines.Add("[picture]");
                for (int i = 0; i < AllF10Options.Length; i++)
                {
                    if (AllF10Options[i].Section == "picture")
                        lines.Add(AllF10Options[i].Key + " = " + GetF10ValueForIniWrite(AllF10Options[i].Key));
                }
                lines.Add("");
                lines.Add("[untested]");
                for (int i = 0; i < AllF10Options.Length; i++)
                {
                    if (AllF10Options[i].Section == "untested")
                        lines.Add(AllF10Options[i].Key + " = " + GetF10ValueForIniWrite(AllF10Options[i].Key));
                }
                foreach (KeyValuePair<string, string> kv in unknownIniEntries)
                    lines.Add(kv.Key + " = " + kv.Value);
            }

            if (WriteFileAtomicallyWithRetry(settingsIniPath, string.Join("\n", lines.ToArray()) + "\n", "settings.ini"))
            {
                try { lastIniWriteUtc = File.GetLastWriteTimeUtc(settingsIniPath); } catch { }
            }
        }
        catch (Exception ex)
        {
            Trace.WriteLine("[SanLauncher] SaveSettingsIni error: " + ex.Message);
        }
    }

    private static void SetIniLineInPlace(List<string> lines, string key, string value, string section)
    {
        string formatted = key + " = " + value;
        int matchedIndex = -1;
        for (int i = lines.Count - 1; i >= 0; i--)
        {
            string t = lines[i].Trim();
            if (t.Length == 0 || t.StartsWith(";") || t.StartsWith("#") || t.StartsWith("[")) continue;
            int eq = t.IndexOf('=');
            if (eq <= 0) continue;
            string k = t.Substring(0, eq).Trim();
            if (string.Equals(k, key, StringComparison.OrdinalIgnoreCase))
            {
                if (matchedIndex < 0)
                {
                    lines[i] = formatted;
                    matchedIndex = i;
                }
                else
                {
                    lines.RemoveAt(i);
                    matchedIndex--;
                }
            }
        }
        if (matchedIndex >= 0) return;

        string header = "[" + section + "]";
        int secStart = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (string.Equals(lines[i].Trim(), header, StringComparison.OrdinalIgnoreCase))
            {
                secStart = i;
                break;
            }
        }

        if (secStart >= 0)
        {
            int secEnd = lines.Count;
            for (int i = secStart + 1; i < lines.Count; i++)
            {
                if (lines[i].Trim().StartsWith("["))
                {
                    secEnd = i;
                    break;
                }
            }
            int insertAfter = secStart;
            for (int i = secEnd - 1; i > secStart; i--)
            {
                string t = lines[i].Trim();
                if (t.Length > 0 && !t.StartsWith(";") && !t.StartsWith("#") && t.IndexOf('=') > 0)
                {
                    insertAfter = i;
                    break;
                }
            }
            lines.Insert(insertAfter + 1, formatted);
        }
        else
        {
            lines.Add("");
            lines.Add(header);
            lines.Add(formatted);
        }
    }

    // ==================== LAUNCHER.CFG PERSISTENCE ====================
    private void SaveLauncherConfig()
    {
        try
        {
            File.WriteAllLines(cfgPath, new string[] {
                "theme_mode=" + themeMode,
                "dark_mode=" + (IsEffectiveDarkMode() ? "1" : "0"),
                "game_dir=" + gameDir,
                "game_exe=" + gameExe,
                "adapter=" + selectedAdapter,
                "console=" + consoleMode,
                "fps=" + fpsCap,
                "display=" + displayMode,
                "pso=" + psoWait,
                "preload_threads=" + preloadThreads,
                "budget=" + streamBudget,
                "prompts=" + promptStyle,
                "controls=" + controlsMode,
                "input_mode=" + inputMode,
                "controls_ini_path=" + controlsIniCustomPath,
                "mouse_sens=" + mouseSensitivity,
                "mouse_invert_y=" + (mouseInvertY ? "1" : "0"),
                "ds_triggers=" + dsTriggers,
                "ds_lightbar=" + dsLightbar,
                "upscaler_ultra_quality=" + (upscalerUltraQuality ? "1" : "0"),
                "fsr_version=" + fsrVersion,
                "fsr_fg_version=" + fsrFgVersion,
                "antilag2_fg=" + (antiLag2Fg ? "1" : "0"),
                "bvh_fences=" + bvhFences,
                "hw_rt=" + (hwRt ? "1" : "0"),
                "hdr=" + (hdrEnabled ? "1" : "0"),
                "even_pacing=" + (evenPacing ? "1" : "0"),
                "async_compile=" + (asyncCompile ? "1" : "0"),
                "hold_all=" + (holdAll ? "1" : "0"),
                "skip_empty=" + (skipEmpty ? "1" : "0"),
                "dynamic_vram=" + dynamicVram,
                "perf_overlay=" + (perfOverlay ? "1" : "0"),
                "dred=" + (dredEnabled ? "1" : "0"),
                "disable_watchdog=" + (disableWatchdog ? "1" : "0"),
                "silent_advisor=" + (silentAdvisor ? "1" : "0"),
                "skip_intro=" + (skipIntro ? "1" : "0"),
                "vise_mod_menu=" + (viseModMenu ? "1" : "0"),
                "spotify_radio=" + (spotifyRadio ? "1" : "0"),
                "depth_of_field=" + (depthOfField ? "1" : "0"),
                "ultimate_pack=" + (ultimatePack ? "1" : "0"),
                "vice_city_pack=" + (viceCityPack ? "1" : "0"),
                "auto_check_updates=" + (autoCheckUpdates ? "1" : "0"),
                "hw_guardrail_warned=" + (hardwareGuardrailWarned ? "1" : "0"),
                "weather_fix_save_backed_up=" + (weatherFixSaveBackedUp ? "1" : "0"),
                "anisotropy=" + anisotropyLevel,
                "sharpen_mode=" + sharpenMode,
                "cas_sharpness=" + casSharpness.ToString("0.00", CultureInfo.InvariantCulture),
                "lighting_filter=" + (lightingFilter ? "1" : "0"),
                "interior_peak_limiter=" + (interiorPeakLimiter ? "1" : "0"),
                "ultrawide_split8=" + ultrawideSplit8,
                "record_lean=" + (recordLean ? "1" : "0"),
                "audio_lead_ms=" + audioLeadMs,
                "frame_spin_margin_us=" + frameSpinMarginUs,
                "gpu_upload_heaps=" + gpuUploadHeaps,
                "card_give_back=" + cardGiveBack,
                "stream_third_live=" + streamThirdLive,
                "direct_reads=" + directReads,
                "cpu_profile=" + cpuProfile,
                "opt_give_back_relief=" + (optGiveBackRelief ? "1" : "0"),
                "opt_pieces_size_index=" + (optPiecesSizeIndex ? "1" : "0"),
                "opt_stage_fast=" + (optStageFast ? "1" : "0"),
                "opt_shadow_tls=" + (optShadowTls ? "1" : "0"),
                "heap_merge_gap=" + (heapMergeGap ? "1" : "0")
            }, new UTF8Encoding(false));
        }
        catch { }
    }

    private void LoadLauncherConfig()
    {
        if (!File.Exists(cfgPath)) return;
        try
        {
            bool hasThemeMode = false;
            bool hasLegacyDark = false;
            bool legacyDark = true;
            bool hasInputMode = false;

            foreach (string raw in File.ReadAllLines(cfgPath, Encoding.UTF8))
            {
                int idx = raw.IndexOf('=');
                if (idx <= 0) continue;
                string k = raw.Substring(0, idx).Trim();
                string v = raw.Substring(idx + 1).Trim();
                if (k == "theme_mode")
                {
                    if (string.Equals(v, "Dark", StringComparison.OrdinalIgnoreCase)) { themeMode = "Dark"; hasThemeMode = true; }
                    else if (string.Equals(v, "Light", StringComparison.OrdinalIgnoreCase)) { themeMode = "Light"; hasThemeMode = true; }
                    else if (string.Equals(v, "System", StringComparison.OrdinalIgnoreCase)) { themeMode = "System"; hasThemeMode = true; }
                }
                else if (k == "dark_mode")
                {
                    legacyDark = (v == "1");
                    hasLegacyDark = true;
                }
                else if (k == "game_dir") gameDir = v;
                else if (k == "game_exe") gameExe = v;
                else if (k == "adapter" && !string.IsNullOrEmpty(v)) selectedAdapter = v;
                else if (k == "console" && (v == "series-x" || v == "ps5-pro" || v == "series-s")) consoleMode = v;
                else if (k == "fps")
                {
                    if (v == "Unlimited" || v == "Default (F10)") fpsCap = "Default (F10)";
                    else if (v == "30" || v == "40" || v == "45" || v == "60" || v == "120" || v == "240") fpsCap = v;
                }
                else if (k == "display" && (v == "borderless" || v == "windowed" || v == "fullscreen")) displayMode = v;
                else if (k == "pso" && (v == "0" || v == "1" || v == "8")) psoWait = v;
                else if (k == "preload_threads" && (v == "Auto" || v == "low" || v == "medium" || v == "high" || v == "max")) preloadThreads = v;
                else if (k == "budget" && (v == "Auto" || v == "2000" || v == "2500" || v == "3000" || v == "4096")) streamBudget = v;
                else if (k == "prompts" && (v == "auto" || v == "playstation" || v == "keys" || v == "xbox")) promptStyle = v;
                else if (k == "controls" && (v == "auto" || v == "mnk" || v == "pad")) controlsMode = v;
                else if (k == "input_mode")
                {
                    if (string.Equals(v, "auto", StringComparison.OrdinalIgnoreCase)) { inputMode = "auto"; hasInputMode = true; }
                    else if (string.Equals(v, "kbm", StringComparison.OrdinalIgnoreCase)) { inputMode = "kbm"; hasInputMode = true; }
                    else if (string.Equals(v, "xbox", StringComparison.OrdinalIgnoreCase)) { inputMode = "xbox"; hasInputMode = true; }
                    else if (string.Equals(v, "playstation", StringComparison.OrdinalIgnoreCase)) { inputMode = "playstation"; hasInputMode = true; }
                }
                else if (k == "controls_ini_path") controlsIniCustomPath = v;
                else if (k == "mouse_sens" && !string.IsNullOrEmpty(v)) mouseSensitivity = v;
                else if (k == "mouse_invert_y") mouseInvertY = (v == "1");
                else if (k == "ds_triggers" && (v == "0" || v == "1" || v == "2" || v == "3")) dsTriggers = v;
                else if (k == "ds_lightbar")
                {
                    string hex6;
                    if (string.Equals(v, "dynamic", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(v))
                        dsLightbar = "dynamic";
                    else if (TryNormalizeHexRgb(v, out hex6))
                        dsLightbar = hex6;
                }
                else if (k == "upscaler_ultra_quality") upscalerUltraQuality = (v == "1");
                else if (k == "fsr_version")
                {
                    if (string.Equals(v, "3.1", StringComparison.OrdinalIgnoreCase)) fsrVersion = "3.1";
                    else if (string.Equals(v, "4", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "4.0", StringComparison.OrdinalIgnoreCase)) fsrVersion = "4";
                    else fsrVersion = "auto";
                }
                else if (k == "fsr_fg_version")
                {
                    if (string.Equals(v, "3.1", StringComparison.OrdinalIgnoreCase)) fsrFgVersion = "3.1";
                    else if (string.Equals(v, "4.0", StringComparison.OrdinalIgnoreCase) || string.Equals(v, "4", StringComparison.OrdinalIgnoreCase)) fsrFgVersion = "4.0";
                    else fsrFgVersion = "auto";
                }
                else if (k == "antilag2_fg") antiLag2Fg = (v == "1");
                else if (k == "bvh_fences" && (v == "Auto" || v == "0" || v == "1")) bvhFences = v;
                else if (k == "hw_rt") hwRt = (v == "1");
                else if (k == "hdr") hdrEnabled = (v == "1");
                else if (k == "even_pacing") evenPacing = (v == "1");
                else if (k == "async_compile") asyncCompile = (v == "1");
                else if (k == "hold_all") holdAll = (v == "1");
                else if (k == "skip_empty") skipEmpty = (v == "1");
                else if (k == "dynamic_vram")
                {
                    if (v == "1" || string.Equals(v, "on", StringComparison.OrdinalIgnoreCase))
                        dynamicVram = "On";
                    else if (string.Equals(v, "off", StringComparison.OrdinalIgnoreCase))
                        dynamicVram = "Off";
                    else
                        dynamicVram = "Auto";
                }
                else if (k == "perf_overlay") perfOverlay = (v == "1");
                else if (k == "dred") dredEnabled = (v == "1");
                else if (k == "disable_watchdog") disableWatchdog = (v == "1");
                else if (k == "silent_advisor") silentAdvisor = (v == "1");
                else if (k == "skip_intro") skipIntro = (v == "1");
                else if (k == "vise_mod_menu") viseModMenu = (v == "1");
                else if (k == "spotify_radio") spotifyRadio = (v == "1");
                else if (k == "depth_of_field") depthOfField = (v != "0");
                else if (k == "ultimate_pack") ultimatePack = (v == "1");
                else if (k == "vice_city_pack") viceCityPack = (v == "1");
                else if (k == "auto_check_updates") autoCheckUpdates = (v != "0");
                else if (k == "hw_guardrail_warned") hardwareGuardrailWarned = (v == "1");
                else if (k == "weather_fix_save_backed_up") weatherFixSaveBackedUp = (v == "1");
                else if (k == "anisotropy" && (v == "Auto" || v == "2" || v == "4" || v == "8" || v == "16")) anisotropyLevel = v;
                else if (k == "sharpen_mode" && (v == "auto" || v == "cas" || v == "nis" || v == "off")) sharpenMode = v;
                else if (k == "cas_sharpness")
                {
                    double parsedCas;
                    if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out parsedCas) && !double.IsNaN(parsedCas))
                        casSharpness = Math.Max(0.0, Math.Min(1.0, Math.Round(parsedCas, 2)));
                }
                else if (k == "lighting_filter") lightingFilter = (v != "0");
                else if (k == "interior_peak_limiter") interiorPeakLimiter = (v != "0");
                else if (k == "ultrawide_split8" && (v == "Auto" || v == "On" || v == "Off")) ultrawideSplit8 = v;
                else if (k == "record_lean") recordLean = (v != "0");
                else if (k == "audio_lead_ms" && (v == "100" || v == "150" || v == "200" || v == "250")) audioLeadMs = v;
                else if (k == "frame_spin_margin_us")
                {
                    int parsedUs;
                    if (int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedUs) && parsedUs >= 0 && parsedUs <= 4000)
                        frameSpinMarginUs = parsedUs.ToString(CultureInfo.InvariantCulture);
                }
                else if (k == "gpu_upload_heaps" && (v == "Auto" || v == "On" || v == "Off")) gpuUploadHeaps = v;
                else if (k == "card_give_back" && (v == "Auto" || v == "On" || v == "Off")) cardGiveBack = v;
                else if (k == "stream_third_live" && (v == "Auto" || v == "On" || v == "Off")) streamThirdLive = v;
                else if (k == "direct_reads" && (v == "Auto" || v == "On" || v == "Off")) directReads = v;
                else if (k == "cpu_profile" && (v == "Auto" || v == "6-Core" || v == "8-Core" || v == "12+ Core")) cpuProfile = v;
                else if (k == "opt_give_back_relief") optGiveBackRelief = (v != "0");
                else if (k == "opt_pieces_size_index") optPiecesSizeIndex = (v != "0");
                else if (k == "opt_stage_fast") optStageFast = (v != "0");
                else if (k == "opt_shadow_tls") optShadowTls = (v != "0");
                else if (k == "heap_merge_gap") heapMergeGap = (v == "1");
            }

            if (!hasThemeMode && hasLegacyDark)
                themeMode = legacyDark ? "Dark" : "Light";
            if (!hasInputMode)
            {
                if (controlsMode == "mnk") inputMode = "kbm";
                else if (controlsMode == "pad" && promptStyle == "playstation") inputMode = "playstation";
                else if (controlsMode == "pad") inputMode = "xbox";
                else inputMode = "auto";
            }
            SyncLegacyInputFields();
        }
        catch { }
    }

    // ==================== STYLED UI BUILDERS ====================
    private Border MakeDivider()
    {
        Border d = new Border { Height = 1, SnapsToDevicePixels = true };
        d.SetResourceReference(Border.BackgroundProperty, "Divider");
        return d;
    }

    private TextBlock MakeFieldLabel(string text)
    {
        TextBlock t = new TextBlock
        {
            Text = text,
            FontSize = 11.5,
            FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 6)
        };
        t.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
        return t;
    }

    private UIElement MakeHeroToggleCell(string title, string subtitle, string tooltip, bool initial, Action<bool> onChange, out CheckBox checkBox)
    {
        StackPanel row = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0),
            ToolTip = tooltip
        };
        ToolTipService.SetInitialShowDelay(row, 150);

        CheckBox cb = MakeSwitch(initial);
        cb.VerticalAlignment = VerticalAlignment.Center;
        cb.Checked += delegate { if (!suppressSync) onChange(true); };
        cb.Unchecked += delegate { if (!suppressSync) onChange(false); };
        row.Children.Add(cb);

        StackPanel labelStack = new StackPanel
        {
            Orientation = Orientation.Vertical,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 0, 0),
            Cursor = Cursors.Hand
        };
        TextBlock lblTitle = new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.Medium
        };
        lblTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        TextBlock lblSub = new TextBlock
        {
            Text = subtitle,
            FontSize = 10.5
        };
        lblSub.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        labelStack.Children.Add(lblTitle);
        labelStack.Children.Add(lblSub);
        labelStack.MouseLeftButtonUp += delegate { cb.IsChecked = !(cb.IsChecked == true); };
        row.Children.Add(labelStack);

        checkBox = cb;
        return row;
    }

    private Border MakeStatusPill(string text, string bgRes, string borderRes, string fgRes, string tooltip)
    {
        Border pill = new Border
        {
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 3, 10, 3),
            Margin = new Thickness(0, 0, 7, 4),
            VerticalAlignment = VerticalAlignment.Center
        };
        pill.SetResourceReference(Border.BackgroundProperty, bgRes);
        pill.SetResourceReference(Border.BorderBrushProperty, borderRes);
        if (!string.IsNullOrEmpty(tooltip))
        {
            pill.ToolTip = tooltip;
            ToolTipService.SetInitialShowDelay(pill, 150);
        }
        TextBlock tb = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        tb.SetResourceReference(TextBlock.ForegroundProperty, fgRes);
        pill.Child = tb;
        return pill;
    }

    private UIElement MakeTitledComboRow(string title, string subtitle, string tooltip, object[] items, string selected, Action<string> onChange)
    {
        ComboBox unused;
        return MakeTitledComboRow(title, subtitle, tooltip, items, selected, onChange, out unused);
    }

    private UIElement MakeTitledComboRow(string title, string subtitle, string tooltip, object[] items, string selected, Action<string> onChange, out ComboBox combo)
    {
        Grid g = new Grid { Margin = new Thickness(0, 10, 0, 2) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(225) });
        if (!string.IsNullOrEmpty(tooltip))
        {
            g.ToolTip = tooltip;
            ToolTipService.SetInitialShowDelay(g, 180);
        }

        StackPanel textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        TextBlock tbTitle = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap };
        tbTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        textCol.Children.Add(tbTitle);
        if (!string.IsNullOrEmpty(subtitle))
        {
            TextBlock tbSub = new TextBlock { Text = subtitle, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
            tbSub.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
            textCol.Children.Add(tbSub);
        }
        g.Children.Add(textCol);

        ComboBox cb = MakeCombo(items);
        cb.VerticalAlignment = VerticalAlignment.Center;
        SelectComboValue(cb, selected);
        cb.SelectionChanged += delegate
        {
            if (suppressSync || cb.SelectedItem == null) return;
            onChange(GetComboRawValue(cb));
        };
        Grid.SetColumn(cb, 1);
        g.Children.Add(cb);
        combo = cb;
        return g;
    }

    private UIElement MakeTitledToggleRow(string title, string subtitle, string tooltip, bool initial, Action<bool> onChange)
    {
        CheckBox unused;
        return MakeTitledToggleRow(title, subtitle, tooltip, initial, onChange, out unused);
    }

    private UIElement MakeTitledToggleRow(string title, string subtitle, string tooltip, bool initial, Action<bool> onChange, out CheckBox checkBox)
    {
        Grid g = new Grid { Margin = new Thickness(0, 10, 0, 2) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });
        if (!string.IsNullOrEmpty(tooltip))
        {
            g.ToolTip = tooltip;
            ToolTipService.SetInitialShowDelay(g, 180);
        }

        StackPanel textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        TextBlock tbTitle = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap };
        tbTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        textCol.Children.Add(tbTitle);
        if (!string.IsNullOrEmpty(subtitle))
        {
            TextBlock tbSub = new TextBlock { Text = subtitle, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
            tbSub.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
            textCol.Children.Add(tbSub);
        }
        g.Children.Add(textCol);

        CheckBox cb = MakeSwitch(initial);
        cb.HorizontalAlignment = HorizontalAlignment.Right;
        cb.VerticalAlignment = VerticalAlignment.Center;
        cb.Checked += delegate { if (!suppressSync) onChange(true); };
        cb.Unchecked += delegate { if (!suppressSync) onChange(false); };
        g.Children.Add(cb);
        Grid.SetColumn(cb, 1);
        checkBox = cb;
        return g;
    }

    private UIElement MakeTitledSliderRow(string title, string subtitle, string tooltip, double min, double max, double step, double initial, Action<double> onChange)
    {
        Slider unused;
        return MakeTitledSliderRow(title, subtitle, tooltip, min, max, step, initial, onChange, out unused);
    }

    private UIElement MakeTitledSliderRow(string title, string subtitle, string tooltip, double min, double max, double step, double initial, Action<double> onChange, out Slider sliderOut)
    {
        Grid g = new Grid { Margin = new Thickness(0, 10, 0, 2) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(225) });
        if (!string.IsNullOrEmpty(tooltip))
        {
            g.ToolTip = tooltip;
            ToolTipService.SetInitialShowDelay(g, 180);
        }

        StackPanel textCol = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 14, 0) };
        TextBlock tbTitle = new TextBlock { Text = title, FontSize = 13, FontWeight = FontWeights.Medium, TextWrapping = TextWrapping.Wrap };
        tbTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        textCol.Children.Add(tbTitle);
        if (!string.IsNullOrEmpty(subtitle))
        {
            TextBlock tbSub = new TextBlock { Text = subtitle, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
            tbSub.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
            textCol.Children.Add(tbSub);
        }
        g.Children.Add(textCol);

        int roundDigits = (step >= 0.1) ? 1 : 2;
        string valFmt = (roundDigits == 1) ? "0.0" : "0.00";

        DockPanel rightCol = new DockPanel { VerticalAlignment = VerticalAlignment.Center };
        TextBlock tbVal = new TextBlock
        {
            Text = Math.Round(initial, roundDigits, MidpointRounding.AwayFromZero).ToString(valFmt, CultureInfo.InvariantCulture),
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Width = 38,
            TextAlignment = TextAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 0, 0)
        };
        tbVal.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        DockPanel.SetDock(tbVal, Dock.Right);
        rightCol.Children.Add(tbVal);

        Slider slider = new Slider
        {
            Minimum = min,
            Maximum = max,
            TickFrequency = step,
            SmallChange = step,
            LargeChange = step,
            IsSnapToTickEnabled = true,
            Value = Math.Max(min, Math.Min(max, Math.Round(initial, roundDigits, MidpointRounding.AwayFromZero))),
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.Hand
        };
        slider.SetResourceReference(Control.ForegroundProperty, "Accent");
        slider.ValueChanged += delegate(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            double v = Math.Round(e.NewValue, roundDigits, MidpointRounding.AwayFromZero);
            tbVal.Text = v.ToString(valFmt, CultureInfo.InvariantCulture);
            if (!suppressSync) onChange(v);
        };
        rightCol.Children.Add(slider);

        Grid.SetColumn(rightCol, 1);
        g.Children.Add(rightCol);
        sliderOut = slider;
        return g;
    }

    private Expander MakeCardExpander(string title, string subtitle, UIElement content, bool initialExpanded, Action<bool> onExpandedChanged)
    {
        ControlTemplate toggleTpl = new ControlTemplate(typeof(ToggleButton));
        FrameworkElementFactory headerBd = new FrameworkElementFactory(typeof(Border));
        headerBd.Name = "ExpHeaderBd";
        headerBd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        headerBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        headerBd.SetValue(Border.PaddingProperty, new Thickness(2, 2, 2, 2));

        FrameworkElementFactory headerGrid = new FrameworkElementFactory(typeof(Grid));
        FrameworkElementFactory c0 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c0.SetValue(ColumnDefinition.WidthProperty, new GridLength(1, GridUnitType.Star));
        FrameworkElementFactory c1 = new FrameworkElementFactory(typeof(ColumnDefinition));
        c1.SetValue(ColumnDefinition.WidthProperty, GridLength.Auto);
        headerGrid.AppendChild(c0);
        headerGrid.AppendChild(c1);

        FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        headerGrid.AppendChild(cp);

        FrameworkElementFactory chev = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        chev.Name = "ExpChevron";
        chev.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 0,0 L 5,5 L 10,0"));
        chev.SetValue(Shape.StrokeThicknessProperty, 1.8);
        chev.SetValue(Shape.StrokeStartLineCapProperty, PenLineCap.Round);
        chev.SetValue(Shape.StrokeEndLineCapProperty, PenLineCap.Round);
        chev.SetResourceReference(Shape.StrokeProperty, "FgMuted");
        chev.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        chev.SetValue(FrameworkElement.MarginProperty, new Thickness(12, 0, 4, 0));
        chev.SetValue(Grid.ColumnProperty, 1);
        headerGrid.AppendChild(chev);

        headerBd.AppendChild(headerGrid);
        toggleTpl.VisualTree = headerBd;

        Trigger tHov = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        tHov.Setters.Add(new Setter(Shape.StrokeProperty, DynRes("FgPrimary"), "ExpChevron"));
        toggleTpl.Triggers.Add(tHov);

        Trigger tExp = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        tExp.Setters.Add(new Setter(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 0,5 L 5,0 L 10,5"), "ExpChevron"));
        tExp.Setters.Add(new Setter(Shape.StrokeProperty, DynRes("Accent"), "ExpChevron"));
        toggleTpl.Triggers.Add(tExp);

        ControlTemplate expTpl = new ControlTemplate(typeof(Expander));
        FrameworkElementFactory outerBd = new FrameworkElementFactory(typeof(Border));
        outerBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
        outerBd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        outerBd.SetValue(Border.PaddingProperty, new Thickness(18, 15, 18, 15));
        outerBd.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 0, 12));
        outerBd.SetResourceReference(Border.BackgroundProperty, "BgCard");
        outerBd.SetResourceReference(Border.BorderBrushProperty, "BorderSub");

        FrameworkElementFactory stack = new FrameworkElementFactory(typeof(StackPanel));
        FrameworkElementFactory headerBtn = new FrameworkElementFactory(typeof(ToggleButton));
        headerBtn.Name = "HeaderSite";
        headerBtn.SetValue(Control.TemplateProperty, toggleTpl);
        headerBtn.SetValue(FrameworkElement.CursorProperty, Cursors.Hand);
        headerBtn.SetValue(FrameworkElement.FocusVisualStyleProperty, null);
        headerBtn.SetValue(ContentControl.ContentProperty, new TemplateBindingExtension(HeaderedContentControl.HeaderProperty));
        headerBtn.SetBinding(ToggleButton.IsCheckedProperty, new Binding("IsExpanded")
        {
            Mode = BindingMode.TwoWay,
            RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent)
        });
        stack.AppendChild(headerBtn);

        FrameworkElementFactory contentHost = new FrameworkElementFactory(typeof(ContentPresenter));
        contentHost.Name = "ExpandSite";
        contentHost.SetValue(UIElement.VisibilityProperty, Visibility.Collapsed);
        contentHost.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 8, 0, 0));
        stack.AppendChild(contentHost);

        outerBd.AppendChild(stack);
        expTpl.VisualTree = outerBd;

        Trigger expShow = new Trigger { Property = Expander.IsExpandedProperty, Value = true };
        expShow.Setters.Add(new Setter(UIElement.VisibilityProperty, Visibility.Visible, "ExpandSite"));
        expTpl.Triggers.Add(expShow);

        StackPanel hdrContent = new StackPanel();
        TextBlock tTitle = new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeights.SemiBold };
        tTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        hdrContent.Children.Add(tTitle);
        if (!string.IsNullOrEmpty(subtitle))
        {
            TextBlock tSub = new TextBlock { Text = subtitle, FontSize = 11.5, Margin = new Thickness(0, 2, 0, 0), TextWrapping = TextWrapping.Wrap };
            tSub.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
            hdrContent.Children.Add(tSub);
        }

        Expander exp = new Expander
        {
            Header = hdrContent,
            Content = content,
            IsExpanded = initialExpanded,
            Template = expTpl,
            FocusVisualStyle = null
        };
        exp.Expanded += delegate { if (onExpandedChanged != null) onExpandedChanged(true); };
        exp.Collapsed += delegate { if (onExpandedChanged != null) onExpandedChanged(false); };
        return exp;
    }

    private UIElement MakeComboRow(string label, object[] items, string selected, Action<string> onChange, out ComboBox combo)
    {
        Grid g = new Grid { Margin = new Thickness(0, 7, 0, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(225) });

        TextBlock tb = new TextBlock { Text = label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0), TextWrapping = TextWrapping.Wrap };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        g.Children.Add(tb);

        ComboBox cb = MakeCombo(items);
        SelectComboValue(cb, selected);
        cb.SelectionChanged += delegate
        {
            if (suppressSync || cb.SelectedItem == null) return;
            onChange(GetComboRawValue(cb));
        };
        Grid.SetColumn(cb, 1);
        g.Children.Add(cb);
        combo = cb;
        return g;
    }

    private UIElement MakeToggleRow(string label, bool initial, Action<bool> onChange, out CheckBox checkBox)
    {
        Grid g = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(56) });

        TextBlock tb = new TextBlock { Text = label, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        tb.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        g.Children.Add(tb);

        CheckBox cb = MakeSwitch(initial);
        cb.HorizontalAlignment = HorizontalAlignment.Right;
        cb.Checked += delegate { if (!suppressSync) onChange(true); };
        cb.Unchecked += delegate { if (!suppressSync) onChange(false); };
        g.Children.Add(cb);
        Grid.SetColumn(cb, 1);
        checkBox = cb;
        return g;
    }

    private ProgressBar MakeProgressBar(double height)
    {
        ControlTemplate tpl = new ControlTemplate(typeof(ProgressBar));
        FrameworkElementFactory root = new FrameworkElementFactory(typeof(Grid));
        root.Name = "TemplateRoot";

        FrameworkElementFactory track = new FrameworkElementFactory(typeof(Border));
        track.Name = "PART_Track";
        track.SetValue(Border.CornerRadiusProperty, new CornerRadius(height / 2.0));
        track.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        track.SetResourceReference(Border.BackgroundProperty, "BgInput");
        track.SetResourceReference(Border.BorderBrushProperty, "BorderSub");
        root.AppendChild(track);

        FrameworkElementFactory ind = new FrameworkElementFactory(typeof(Border));
        ind.Name = "PART_Indicator";
        ind.SetValue(Border.CornerRadiusProperty, new CornerRadius(height / 2.0));
        ind.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        ind.SetResourceReference(Border.BackgroundProperty, "Accent");
        root.AppendChild(ind);

        tpl.VisualTree = root;

        ProgressBar pb = new ProgressBar
        {
            Height = height,
            Minimum = 0,
            Maximum = 100,
            Value = 0,
            Template = tpl
        };
        return pb;
    }

    private CheckBox MakeSwitch(bool isChecked)
    {
        ControlTemplate tpl = new ControlTemplate(typeof(CheckBox));
        FrameworkElementFactory track = new FrameworkElementFactory(typeof(Border));
        track.Name = "Track";
        track.SetValue(Border.WidthProperty, 44.0);
        track.SetValue(Border.HeightProperty, 24.0);
        track.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
        track.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        track.SetResourceReference(Border.BackgroundProperty, "SwitchTrackOff");
        track.SetResourceReference(Border.BorderBrushProperty, "SwitchTrackBorderOff");

        FrameworkElementFactory knob = new FrameworkElementFactory(typeof(Border));
        knob.Name = "Knob";
        knob.SetValue(Border.WidthProperty, 18.0);
        knob.SetValue(Border.HeightProperty, 18.0);
        knob.SetValue(Border.CornerRadiusProperty, new CornerRadius(9));
        knob.SetResourceReference(Border.BackgroundProperty, "SwitchKnob");
        knob.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        knob.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        knob.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 2, 0));
        track.AppendChild(knob);

        Trigger hoverTrig = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hoverTrig.Setters.Add(new Setter(Border.BorderBrushProperty, DynRes("Accent"), "Track"));
        tpl.Triggers.Add(hoverTrig);

        Trigger checkedTrig = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        checkedTrig.Setters.Add(new Setter(Border.BackgroundProperty, DynRes("Accent"), "Track"));
        checkedTrig.Setters.Add(new Setter(Border.BorderBrushProperty, DynRes("Accent"), "Track"));
        checkedTrig.Setters.Add(new Setter(Border.BackgroundProperty, Brushes.White, "Knob"));
        checkedTrig.Setters.Add(new Setter(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right, "Knob"));
        tpl.Triggers.Add(checkedTrig);

        Trigger disabledTrig = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disabledTrig.Setters.Add(new Setter(UIElement.OpacityProperty, 0.5, "Track"));
        tpl.Triggers.Add(disabledTrig);

        tpl.VisualTree = track;

        return new CheckBox { IsChecked = isChecked, Cursor = Cursors.Hand, FocusVisualStyle = null, Template = tpl };
    }

    private ComboBox MakeCombo(object[] items)
    {
        ControlTemplate toggleTpl = new ControlTemplate(typeof(ToggleButton));
        FrameworkElementFactory tBd = new FrameworkElementFactory(typeof(Border));
        tBd.Name = "ComboBd";
        tBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        tBd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        tBd.SetResourceReference(Border.BackgroundProperty, "BgInput");
        tBd.SetResourceReference(Border.BorderBrushProperty, "BorderSub");

        FrameworkElementFactory arrow = new FrameworkElementFactory(typeof(System.Windows.Shapes.Path));
        arrow.Name = "ComboArrow";
        arrow.SetValue(System.Windows.Shapes.Path.DataProperty, Geometry.Parse("M 0,0 L 4,4 L 8,0"));
        arrow.SetValue(Shape.StrokeThicknessProperty, 1.6);
        arrow.SetValue(Shape.StrokeStartLineCapProperty, PenLineCap.Round);
        arrow.SetValue(Shape.StrokeEndLineCapProperty, PenLineCap.Round);
        arrow.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Right);
        arrow.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        arrow.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 1, 11, 0));
        arrow.SetResourceReference(Shape.StrokeProperty, "FgMuted");
        tBd.AppendChild(arrow);

        Trigger tHov = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        tHov.Setters.Add(new Setter(Border.BackgroundProperty, DynRes("BgHover"), "ComboBd"));
        tHov.Setters.Add(new Setter(Border.BorderBrushProperty, DynRes("BorderStrong"), "ComboBd"));
        tHov.Setters.Add(new Setter(Shape.StrokeProperty, DynRes("FgPrimary"), "ComboArrow"));
        toggleTpl.Triggers.Add(tHov);

        Trigger tOpen = new Trigger { Property = ToggleButton.IsCheckedProperty, Value = true };
        tOpen.Setters.Add(new Setter(Border.BorderBrushProperty, DynRes("Accent"), "ComboBd"));
        tOpen.Setters.Add(new Setter(Shape.StrokeProperty, DynRes("Accent"), "ComboArrow"));
        toggleTpl.Triggers.Add(tOpen);

        Trigger tDis = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        tDis.Setters.Add(new Setter(Border.BackgroundProperty, DynRes("BgDisabled"), "ComboBd"));
        tDis.Setters.Add(new Setter(Border.BorderBrushProperty, DynRes("BorderDisabled"), "ComboBd"));
        tDis.Setters.Add(new Setter(Shape.StrokeProperty, DynRes("FgDisabled"), "ComboArrow"));
        toggleTpl.Triggers.Add(tDis);

        toggleTpl.VisualTree = tBd;

        ControlTemplate cbTpl = new ControlTemplate(typeof(ComboBox));
        FrameworkElementFactory root = new FrameworkElementFactory(typeof(Grid));

        FrameworkElementFactory toggle = new FrameworkElementFactory(typeof(ToggleButton));
        toggle.SetValue(Control.TemplateProperty, toggleTpl);
        toggle.SetValue(Control.FocusableProperty, false);
        toggle.SetValue(ButtonBase.ClickModeProperty, ClickMode.Press);
        toggle.SetBinding(ToggleButton.IsCheckedProperty, new Binding("IsDropDownOpen")
        {
            Mode = BindingMode.TwoWay,
            RelativeSource = new RelativeSource(RelativeSourceMode.TemplatedParent)
        });
        root.AppendChild(toggle);

        FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.Name = "ContentSite";
        cp.SetValue(ContentPresenter.IsHitTestVisibleProperty, false);
        cp.SetValue(ContentPresenter.ContentProperty, new TemplateBindingExtension(ComboBox.SelectionBoxItemProperty));
        cp.SetValue(ContentPresenter.ContentTemplateProperty, new TemplateBindingExtension(ComboBox.SelectionBoxItemTemplateProperty));
        cp.SetValue(ContentPresenter.ContentStringFormatProperty, new TemplateBindingExtension(ComboBox.SelectionBoxItemStringFormatProperty));
        cp.SetValue(FrameworkElement.MarginProperty, new Thickness(10, 0, 26, 0));
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        root.AppendChild(cp);

        FrameworkElementFactory popup = new FrameworkElementFactory(typeof(Popup));
        popup.Name = "PART_Popup";
        popup.SetValue(Popup.PlacementProperty, PlacementMode.Bottom);
        popup.SetValue(Popup.AllowsTransparencyProperty, true);
        popup.SetValue(Popup.FocusableProperty, false);
        popup.SetValue(Popup.PopupAnimationProperty, PopupAnimation.Fade);
        popup.SetValue(Popup.IsOpenProperty, new TemplateBindingExtension(ComboBox.IsDropDownOpenProperty));

        FrameworkElementFactory dropBd = new FrameworkElementFactory(typeof(Border));
        dropBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        dropBd.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        dropBd.SetValue(Border.PaddingProperty, new Thickness(3));
        dropBd.SetValue(FrameworkElement.MinWidthProperty, new TemplateBindingExtension(FrameworkElement.ActualWidthProperty));
        dropBd.SetValue(FrameworkElement.MaxHeightProperty, 260.0);
        dropBd.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 4, 0, 0));
        dropBd.SetResourceReference(Border.BackgroundProperty, "BgCard");
        dropBd.SetResourceReference(Border.BorderBrushProperty, "BorderStrong");

        FrameworkElementFactory scroller = new FrameworkElementFactory(typeof(ScrollViewer));
        scroller.SetValue(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto);
        scroller.SetValue(ScrollViewer.CanContentScrollProperty, true);
        scroller.SetValue(UIElement.SnapsToDevicePixelsProperty, true);
        FrameworkElementFactory itemsPres = new FrameworkElementFactory(typeof(ItemsPresenter));
        itemsPres.SetValue(KeyboardNavigation.DirectionalNavigationProperty, KeyboardNavigationMode.Contained);
        scroller.AppendChild(itemsPres);
        dropBd.AppendChild(scroller);
        popup.AppendChild(dropBd);
        root.AppendChild(popup);
        cbTpl.VisualTree = root;

        Trigger cbDis = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        cbDis.Setters.Add(new Setter(Control.ForegroundProperty, DynRes("FgDisabled")));
        cbTpl.Triggers.Add(cbDis);

        ControlTemplate itemTpl = new ControlTemplate(typeof(ComboBoxItem));
        FrameworkElementFactory itemBd = new FrameworkElementFactory(typeof(Border));
        itemBd.Name = "ItemBd";
        itemBd.SetValue(Border.CornerRadiusProperty, new CornerRadius(5));
        itemBd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        itemBd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        itemBd.SetValue(UIElement.SnapsToDevicePixelsProperty, true);
        FrameworkElementFactory itemCp = new FrameworkElementFactory(typeof(ContentPresenter));
        itemCp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        itemCp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        itemBd.AppendChild(itemCp);
        itemTpl.VisualTree = itemBd;

        Style itemStyle = new Style(typeof(ComboBoxItem));
        itemStyle.Setters.Add(new Setter(Control.TemplateProperty, itemTpl));
        itemStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 6, 10, 6)));
        itemStyle.Setters.Add(new Setter(Control.BackgroundProperty, Brushes.Transparent));
        itemStyle.Setters.Add(new Setter(Control.ForegroundProperty, DynRes("FgPrimary")));
        itemStyle.Setters.Add(new Setter(FrameworkElement.CursorProperty, Cursors.Hand));
        itemStyle.Setters.Add(new Setter(FrameworkElement.FocusVisualStyleProperty, null));

        Trigger hi = new Trigger { Property = ComboBoxItem.IsHighlightedProperty, Value = true };
        hi.Setters.Add(new Setter(Control.BackgroundProperty, DynRes("BgHover")));
        hi.Setters.Add(new Setter(Control.ForegroundProperty, DynRes("FgPrimary")));
        itemStyle.Triggers.Add(hi);

        Trigger sel = new Trigger { Property = ComboBoxItem.IsSelectedProperty, Value = true };
        sel.Setters.Add(new Setter(Control.BackgroundProperty, DynRes("Accent")));
        sel.Setters.Add(new Setter(Control.ForegroundProperty, DynRes("AccentFg")));
        itemStyle.Triggers.Add(sel);

        Trigger disItem = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disItem.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45));
        disItem.Setters.Add(new Setter(Control.ForegroundProperty, DynRes("FgMuted")));
        itemStyle.Triggers.Add(disItem);

        ComboBox cb = new ComboBox
        {
            Height = 32,
            FontSize = 12.5,
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            Template = cbTpl,
            ItemContainerStyle = itemStyle
        };
        cb.SetResourceReference(Control.ForegroundProperty, "FgPrimary");
        for (int i = 0; i < items.Length; i++) cb.Items.Add(items[i]);
        if (items.Length > 0) cb.SelectedIndex = 0;
        return cb;
    }

    private static string GetComboItemRawValue(object item)
    {
        if (item == null) return "";
        ComboBoxItem cbi = item as ComboBoxItem;
        if (cbi != null)
        {
            ComboChoice cbiChoice = cbi.Content as ComboChoice;
            if (cbiChoice != null) return cbiChoice.RawValue;
            if (cbi.Tag != null) return cbi.Tag.ToString();
            return cbi.Content != null ? cbi.Content.ToString() : "";
        }
        ComboChoice cc = item as ComboChoice;
        return (cc != null) ? cc.RawValue : item.ToString();
    }

    private static string GetComboRawValue(ComboBox cb)
    {
        if (cb == null || cb.SelectedItem == null) return "";
        return GetComboItemRawValue(cb.SelectedItem);
    }

    private static void SelectComboValue(ComboBox cb, string val)
    {
        if (cb == null) return;
        for (int i = 0; i < cb.Items.Count; i++)
        {
            string raw = GetComboItemRawValue(cb.Items[i]);
            if (string.Equals(raw, val, StringComparison.OrdinalIgnoreCase))
            {
                cb.SelectedIndex = i;
                return;
            }
        }
        if (cb.Items.Count > 0) cb.SelectedIndex = 0;
    }

    private void AddCheckRow(string label, bool ok, bool required)
    {
        AddCheckRow(label, ok, required, null);
    }

    private void AddCheckRow(string label, bool ok, bool required, string customFailTag)
    {
        StackPanel row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
        TextBlock tag = new TextBlock
        {
            Text = ok ? "[OK]" : (!string.IsNullOrEmpty(customFailTag) ? customFailTag : (required ? "[MISSING]" : "[OPTIONAL]")),
            Width = 88,
            FontSize = 11.5,
            FontWeight = FontWeights.Bold
        };
        tag.SetResourceReference(TextBlock.ForegroundProperty, ok ? "OkGreen" : (required ? "ErrRed" : "WarnAmber"));
        TextBlock text = new TextBlock { Text = label, FontSize = 12.5, TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        row.Children.Add(tag);
        row.Children.Add(text);
        pnlChecks.Children.Add(row);
    }

    private void AddInfoRow(string tagText, string label, string tagColorKey)
    {
        StackPanel row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 4, 0, 4) };
        TextBlock tag = new TextBlock
        {
            Text = tagText,
            Width = 88,
            FontSize = 11.5,
            FontWeight = FontWeights.Bold
        };
        tag.SetResourceReference(TextBlock.ForegroundProperty, tagColorKey);
        TextBlock text = new TextBlock { Text = label, FontSize = 12, TextWrapping = TextWrapping.Wrap };
        text.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        row.Children.Add(tag);
        row.Children.Add(text);
        pnlChecks.Children.Add(row);
    }

    private static void AttachRowTooltipBadge(UIElement rowElement, ComboBox combo, string tipText)
    {
        Grid g = rowElement as Grid;
        if (g == null) return;
        ToolTipService.SetInitialShowDelay(combo, 200);
        combo.ToolTip = tipText;
        TextBlock tb = null;
        for (int i = 0; i < g.Children.Count; i++)
        {
            TextBlock candidate = g.Children[i] as TextBlock;
            if (candidate != null && Grid.GetColumn(candidate) == 0)
            {
                tb = candidate;
                break;
            }
        }
        if (tb == null) return;
        g.Children.Remove(tb);
        tb.Margin = new Thickness(0, 0, 6, 0);
        StackPanel wrap = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        wrap.Children.Add(tb);
        Border badge = new Border
        {
            CornerRadius = new CornerRadius(8),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = tipText,
            Cursor = Cursors.Help
        };
        badge.SetResourceReference(Border.BackgroundProperty, "BgInput");
        badge.SetResourceReference(Border.BorderBrushProperty, "BorderSub");
        ToolTipService.SetInitialShowDelay(badge, 150);
        TextBlock q = new TextBlock { Text = "CPU tip", FontSize = 10, FontWeight = FontWeights.SemiBold };
        q.SetResourceReference(TextBlock.ForegroundProperty, "WarnAmber");
        badge.Child = q;
        wrap.Children.Add(badge);
        wrap.ToolTip = tipText;
        ToolTipService.SetInitialShowDelay(wrap, 150);
        g.Children.Add(wrap);
    }

    private UIElement MakeTitle(string title, string subtitle)
    {
        StackPanel sp = new StackPanel { Margin = new Thickness(0, 0, 0, 14) };
        TextBlock t = new TextBlock { Text = title, FontSize = 23, FontWeight = FontWeights.Bold };
        t.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        TextBlock s = new TextBlock { Text = subtitle, FontSize = 12.5, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
        s.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        sp.Children.Add(t);
        sp.Children.Add(s);
        return sp;
    }

    private TextBlock MakeSectionLabel(string text)
    {
        TextBlock t = new TextBlock { Text = text, FontSize = 10.5, FontWeight = FontWeights.Bold };
        t.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        return t;
    }

    private Border MakeCard(UIElement child)
    {
        Border b = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(18, 16, 18, 16),
            Margin = new Thickness(0, 0, 0, 12),
            Child = child,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                Color = Colors.Black,
                BlurRadius = 14,
                ShadowDepth = 2,
                Direction = 270,
                Opacity = 0.08
            }
        };
        b.SetResourceReference(Border.BackgroundProperty, "BgCard");
        b.SetResourceReference(Border.BorderBrushProperty, "BorderSub");
        return b;
    }

    private Button MakeButton(string text, string bgRes, string fgRes, double width, double height, double fontSize, bool bold)
    {
        ControlTemplate tpl = new ControlTemplate(typeof(Button));
        FrameworkElementFactory bd = new FrameworkElementFactory(typeof(Border));
        bd.Name = "BtnBorder";
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(8));
        bd.SetValue(Border.BackgroundProperty, new TemplateBindingExtension(Control.BackgroundProperty));
        bd.SetValue(Border.BorderBrushProperty, new TemplateBindingExtension(Control.BorderBrushProperty));
        bd.SetValue(Border.BorderThicknessProperty, new TemplateBindingExtension(Control.BorderThicknessProperty));
        bd.SetValue(Border.PaddingProperty, new TemplateBindingExtension(Control.PaddingProperty));
        FrameworkElementFactory cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(ContentPresenter.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(ContentPresenter.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        tpl.VisualTree = bd;

        bool isAccent = (bgRes == "Accent");
        Trigger hoverTrig = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        if (isAccent)
        {
            hoverTrig.Setters.Add(new Setter(Border.BackgroundProperty, DynRes("AccentHov"), "BtnBorder"));
            hoverTrig.Setters.Add(new Setter(Border.BorderBrushProperty, DynRes("AccentHov"), "BtnBorder"));
        }
        else
        {
            hoverTrig.Setters.Add(new Setter(Border.BackgroundProperty, DynRes("BgHover"), "BtnBorder"));
            hoverTrig.Setters.Add(new Setter(Border.BorderBrushProperty, DynRes("BorderStrong"), "BtnBorder"));
        }
        tpl.Triggers.Add(hoverTrig);

        Trigger pressTrig = new Trigger { Property = ButtonBase.IsPressedProperty, Value = true };
        if (isAccent)
            pressTrig.Setters.Add(new Setter(UIElement.OpacityProperty, 0.85, "BtnBorder"));
        else
            pressTrig.Setters.Add(new Setter(Border.BackgroundProperty, DynRes("BgPressed"), "BtnBorder"));
        tpl.Triggers.Add(pressTrig);

        Trigger disTrig = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        disTrig.Setters.Add(new Setter(UIElement.OpacityProperty, 0.45, "BtnBorder"));
        tpl.Triggers.Add(disTrig);

        Button b = new Button
        {
            Content = text,
            BorderThickness = new Thickness(1),
            Height = height,
            FontSize = fontSize,
            FontWeight = bold ? FontWeights.Bold : FontWeights.SemiBold,
            Cursor = Cursors.Hand,
            FocusVisualStyle = null,
            Template = tpl
        };
        if (width > 0) b.Width = width;
        b.SetResourceReference(Control.BackgroundProperty, bgRes);
        b.SetResourceReference(Control.ForegroundProperty, fgRes);
        b.SetResourceReference(Control.BorderBrushProperty, isAccent ? "Accent" : "BorderSub");
        return b;
    }

    private static void SetStatusText(TextBlock tb, string text, string colorRes)
    {
        if (tb == null) return;
        tb.Text = text;
        tb.SetResourceReference(TextBlock.ForegroundProperty, colorRes);
    }

    private static bool IsInsideLarpSourceRepo(string path)
    {
        try
        {
            DirectoryInfo cur = new DirectoryInfo(System.IO.Path.GetFullPath(path));
            while (cur != null)
            {
                if (File.Exists(System.IO.Path.Combine(cur.FullName, ".larp-root")))
                    return true;
                cur = cur.Parent;
            }
        }
        catch { }
        return false;
    }

    private static string NormalizeDirPath(string path)
    {
        try { return System.IO.Path.GetFullPath(path).TrimEnd('\\', '/'); }
        catch { return (path ?? "").TrimEnd('\\', '/'); }
    }

    private static bool HasFiles(string dir, string pattern)
    {
        try
        {
            if (!Directory.Exists(dir)) return false;
            foreach (string f in Directory.EnumerateFiles(dir, pattern))
                return true;
        }
        catch { }
        return false;
    }

    private void UpdateCacheLabels()
    {
        if (cachedCacheMb.HasValue)
        {
            long mb = cachedCacheMb.Value;
            if (lblSetupCacheSize != null)
                lblSetupCacheSize.Text = mb > 0 ? ("Cache: Warm (" + mb + " MB)") : "Cache: Cold (0 MB)";
        }
        else if (lblSetupCacheSize != null)
        {
            lblSetupCacheSize.Text = cacheScanRunning ? "Cache: Scanning..." : "Cache: Cold (0 MB)";
        }
    }

    private void TriggerCacheSizeScan()
    {
        if (cacheScanRunning) return;
        string cacheDir = System.IO.Path.Combine(baseDir, "cache");
        cacheScanRunning = true;
        UpdateCacheLabels();
        ThreadPool.QueueUserWorkItem(delegate
        {
            long mb = (!Directory.Exists(cacheDir) || !HasAnyFile(cacheDir)) ? 0 : GetDirSizeMb(cacheDir);
            try
            {
                Dispatcher.BeginInvoke(new Action(delegate
                {
                    cachedCacheMb = mb;
                    cacheScanRunning = false;
                    UpdateCacheLabels();
                }));
            }
            catch
            {
                cacheScanRunning = false;
            }
        });
    }

    private static bool HasAnyFile(string dir)
    {
        try
        {
            DirectoryInfo di = new DirectoryInfo(dir);
            foreach (FileInfo f in di.EnumerateFiles("*", SearchOption.AllDirectories))
                return true;
        }
        catch { }
        return false;
    }

    private static long GetDirSizeMb(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return 0;
        long bytes = 0;
        Stack<DirectoryInfo> stack = new Stack<DirectoryInfo>();
        try { stack.Push(new DirectoryInfo(dir)); }
        catch { return 0; }

        while (stack.Count > 0)
        {
            DirectoryInfo cur = stack.Pop();
            try
            {
                foreach (FileInfo f in cur.EnumerateFiles())
                {
                    try { bytes += f.Length; }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch { }

            try
            {
                foreach (DirectoryInfo sub in cur.EnumerateDirectories())
                    stack.Push(sub);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch { }
        }
        return bytes / (1024 * 1024);
    }

    private static DateTime GetLatestWriteTime(string dir)
    {
        DateTime latest = DateTime.MinValue;
        try
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
                return DateTime.MinValue;
            latest = Directory.GetLastWriteTime(dir);
        }
        catch
        {
            return DateTime.MinValue;
        }

        Stack<string> stack = new Stack<string>();
        stack.Push(dir);
        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            try
            {
                foreach (string f in Directory.EnumerateFiles(cur))
                {
                    try
                    {
                        DateTime ft = File.GetLastWriteTime(f);
                        if (ft > latest) latest = ft;
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch { }

            try
            {
                foreach (string sub in Directory.EnumerateDirectories(cur))
                    stack.Push(sub);
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch { }
        }
        return latest;
    }

    private static void CopyDir(string src, string dst)
    {
        Directory.CreateDirectory(dst);
        foreach (string f in Directory.GetFiles(src))
        {
            string targetFile = System.IO.Path.Combine(dst, System.IO.Path.GetFileName(f));
            try
            {
                if (File.Exists(targetFile))
                {
                    FileAttributes existingAttr = File.GetAttributes(targetFile);
                    if ((existingAttr & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(targetFile, existingAttr & ~FileAttributes.ReadOnly);
                }
            }
            catch { }
            File.Copy(f, targetFile, true);
            try
            {
                FileAttributes copiedAttr = File.GetAttributes(targetFile);
                if ((copiedAttr & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(targetFile, copiedAttr & ~FileAttributes.ReadOnly);
            }
            catch { }
        }
        foreach (string d in Directory.GetDirectories(src))
            CopyDir(d, System.IO.Path.Combine(dst, System.IO.Path.GetFileName(d)));
    }

    private static void EnablePerMonitorDpi()
    {
        try
        {
            if (SetProcessDpiAwarenessContext(new IntPtr(-4))) return;
        }
        catch { }
        try { SetProcessDPIAware(); } catch { }
    }

    [STAThread]
    public static void Main(string[] args)
    {
        if (args != null && args.Length > 0 && string.Equals(args[0], "--sync-mods", StringComparison.OrdinalIgnoreCase))
        {
            string root = AppDomain.CurrentDomain.BaseDirectory;
            SanLauncherWindow syncHelper = new SanLauncherWindow(true);
            syncHelper.ApplyViseRuntimeState(System.IO.Path.Combine(root, "bin"), true);
            syncHelper.ApplySpotifyRadioRuntimeState(root, true);
            return;
        }
        EnablePerMonitorDpi();
        try
        {
            Application app = new Application();
            app.DispatcherUnhandledException += delegate(object s, DispatcherUnhandledExceptionEventArgs e)
            {
                MessageBox.Show("Unexpected UI error:\n" + e.Exception.Message, "SanLauncher Error", MessageBoxButton.OK, MessageBoxImage.Error);
                e.Handled = true;
            };
            app.Run(new SanLauncherWindow());
        }
        catch (Exception ex)
        {
            MessageBox.Show(ex.ToString(), "SanLauncher Startup Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }
}
