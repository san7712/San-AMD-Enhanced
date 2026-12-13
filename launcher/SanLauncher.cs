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
[assembly: System.Reflection.AssemblyVersion("1.3.0.0")]
[assembly: System.Reflection.AssemblyFileVersion("1.3.0.0")]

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

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX lpBuffer);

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

    private const string DefaultAppVersion = "1.3.0";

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
    private Button btnThemeToggle;
    private UserPreferenceChangedEventHandler sysPrefHandler;

    // Launcher config state
    private string gameDir = "";
    private string gameExe = "";
    private string consoleMode = "series-x";
    private string fpsCap = "60";
    private string displayMode = "borderless";
    private string psoWait = "1";
    private string preloadThreads = "Auto";
    private string streamBudget = "Auto";
    private string promptStyle = "auto";
    private string controlsMode = "auto";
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
    private bool autoCheckUpdates = true;
    private bool hardwareGuardrailWarned = false;
    private bool weatherFixSaveBackedUp = false;

    // Two-way synced controls.ini values
    private string controlsProfile = "classic";
    private string mouseSensitivity = "1.0";
    private bool mouseInvertY = false;
    private bool wheelInvert = false;
    private bool vehicleAutoCenter = true;
    private bool keyboardDriving = true;
    private bool wheelPhoneBack = true;
    private bool flightMouse = false;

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
    private bool d3dAutoRepairAttempted = false;
    private readonly object agilityCacheLock = new object();
    private AgilitySdkCacheEntry agilitySdkCache = null;

    private sealed class AgilitySdkCacheEntry
    {
        public string Key;
        public int ExpectedSdk;
        public bool Ok;
        public bool Mismatch;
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
    private TextBlock lblPlayReBar;
    private TextBlock lblPlayGameStatus;
    private TextBlock lblPlayCache;
    private TextBlock lblPlayFeedback;
    private WrapPanel pnlPlayStatusPills;
    private Border cardPlayUpdateBanner;
    private TextBlock lblPlayUpdateBannerText;
    private readonly List<Button> playConsoleBtns = new List<Button>();
    private readonly List<Button> playRtBtns = new List<Button>();
    private ComboBox cmbQuickRes;
    private ComboBox cmbQuickFsr;
    private ComboBox cmbQuickFps;
    private ComboBox cmbQuickHudPlacement;
    private ComboBox cmbQuickHudScale;
    private TextBox txtQuickCustomRes;
    private TextBox txtSettingsCustomRes;
    private Button btnPlayWarmup;
    private Border cardPlayWarmup;
    private ProgressBar pbPlayWarmup;
    private TextBlock lblPlayWarmupStatus;
    private TextBlock lblPlayWarmupEta;
    private CheckBox chkPlaySkipIntro;
    private long? cachedCacheMb = null;
    private bool cacheScanRunning = false;

    // Setup page controls
    private TextBox txtGameDir;
    private TextBlock lblResolvedExe;
    private ComboBox cmbSetupAdapter;
    private StackPanel pnlChecks;
    private TextBlock lblSetupCacheSize;
    private TextBlock lblSetupFeedback;
    private ComboBox cmbSetupThreads;
    private Button btnSetupWarmup;
    private ProgressBar pbSetupWarmup;
    private TextBlock lblSetupWarmupStatus;
    private TextBlock lblSetupWarmupEta;
    private TextBox txtWarmupLog;
    private Button btnDownloadDlls;
    private ProgressBar pbDllDownload;
    private TextBlock lblDllDownloadStatus;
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

    // Settings page controls
    private readonly Dictionary<string, Button> settingsCatBtns = new Dictionary<string, Button>();
    private StackPanel pnlSettingsContent;
    private TextBox txtSettingsSearch;
    private CheckBox chkWeatherFix;
    private CheckBox chkSettingsSkipIntro;
    private ComboBox cmbSettingsTheme;
    private bool advancedExpanderOpen = false;
    private string activeSettingsGroup = "General";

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
        new F10Option("picture", "upscaler", "Picture", "Upscaler", new string[] { "default", "off", "fsr" }),
        new F10Option("picture", "upscaler_mode", "Picture", "FSR Quality Mode", FsrQualityRawChoices),
        new F10Option("picture", "upscaler_sharpening", "Picture", "Upscaler Sharpening", new string[] { "default", "off", "0.1", "0.2", "0.3", "0.4", "0.5", "0.6", "0.7", "0.8", "0.9", "1" }),
        new F10Option("picture", "exposure", "Picture", "Exposure (EV)", new string[] { "default", "-2.0", "-1.5", "-1.0", "-0.75", "-0.5", "-0.25", "0.0", "+0.25", "+0.5", "+0.75", "+1.0", "+1.5", "+2.0" }),
        new F10Option("picture", "borderless", "Picture", "Borderless Fullscreen (F10)", OffOn),
        new F10Option("picture", "first_person", "Picture", "First-Person View (F7)", OffOn),
        new F10Option("picture", "darner_mouse", "Picture", "Mouse & Keyboard (Darner)", OffOn),
        new F10Option("picture", "weather_fix", "Picture", "Dynamic Weather Fix (Experimental)", OffOn),
        new F10Option("picture", "scaling_mode", "Picture", "Render Scale (Title's)", new string[] { "default", "1/1", "1/2", "2/3", "3/4", "4/5", "5/6", "7/8", "9/10", "11/12", "14/15", "29/30" }),
        new F10Option("picture", "taa", "Picture", "Temporal Anti-Aliasing (TAA)", new string[] { "default", "0", "1", "2" }),
        new F10Option("picture", "motion_blur", "Picture", "Motion Blur", OffOn),
        new F10Option("picture", "motion_blur_limit", "Picture", "Motion Blur Limit", new string[] { "default", "4", "8", "12", "16", "24", "32" }),
        new F10Option("picture", "motion_blur_scale", "Picture", "Motion Blur Scale", new string[] { "default", "0.25", "0.5", "0.75", "1", "1.5", "2" }),
        new F10Option("picture", "gamma", "Picture", "Gamma (15 = 2.4)", Gamma31),
        new F10Option("picture", "sync_interval", "Picture", "Sync Interval", new string[] { "default", "1", "2", "3", "4" }),

        // Frame Generation & Low Latency ([picture])
        new F10Option("picture", "frame_generation", "Frame Gen", "Frame Generation", new string[] { "default", "off", "2x", "3x", "4x" }),
        new F10Option("picture", "frame_generator", "Frame Gen", "Frame Generator Backend", new string[] { "default", "fsr" }),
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

    public SanLauncherWindow()
    {
        baseDir = AppDomain.CurrentDomain.BaseDirectory;
        cfgPath = System.IO.Path.Combine(baseDir, "launcher.cfg");
        settingsIniPath = System.IO.Path.Combine(baseDir, "data", "7952987A", "settings.ini");

        DetectSystemMemory();
        LoadLauncherConfig();
        DetectGpuHardware();
        AutoValidateOrLocateGameExe();
        LoadSettingsIni();
        ApplySilentDefaultsIfUnset();
        LoadControlsIni();

        Title = "San AMD-Enhanced Launcher";
        LoadEmbeddedWindowIcon();
        Width = 1020;
        Height = 690;
        MinWidth = 920;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI");
        UseLayoutRounding = true;
        SnapsToDevicePixels = true;

        ApplyThemeResources();
        InstallGlobalControlStyles();
        SetResourceReference(BackgroundProperty, "BgApp");
        SetResourceReference(ForegroundProperty, "FgPrimary");
        SourceInitialized += delegate { ApplyTitleBarTheme(); };
        Activated += delegate { ReloadSettingsIniIfChanged(); };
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
        pages["Setup"] = BuildSetupPage();
        pages["Saves"] = BuildSavesPage();
        pages["Settings"] = BuildSettingsPage();

        SwitchTab("Play");
        TriggerCacheSizeScan();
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
        detectedReBarState = "tip";
        detectedReBarStatus = "Resizable BAR: Unverified (ensure Above 4G Decoding & ReBAR / SAM is enabled in BIOS)";
        if (adapterKey == null) return;
        try
        {
            uint val;
            if (ReadRegistryDword(adapterKey, "KMD_RebarControlMode", out val) == 1)
            {
                if (val == 1)
                {
                    detectedReBarState = "on";
                    detectedReBarStatus = (ven == 0x1002 || ven == 0)
                        ? "Resizable BAR (AMD SAM): Enabled"
                        : "Resizable BAR: Enabled";
                    return;
                }
                if (val == 0)
                {
                    detectedReBarState = "off";
                    detectedReBarStatus = "Resizable BAR: Disabled in driver (enable Above 4G Decoding & ReBAR / SAM in BIOS)";
                    return;
                }
            }
            if (ReadRegistryDword(adapterKey, "RMResizableBar", out val) == 1 ||
                ReadRegistryDword(adapterKey, "EnableLargeBar", out val) == 1)
            {
                if (val != 0)
                {
                    detectedReBarState = "on";
                    detectedReBarStatus = "Resizable BAR: Enabled";
                }
                else
                {
                    detectedReBarState = "off";
                    detectedReBarStatus = "Resizable BAR: Disabled (check BIOS Above 4G Decoding & ReBAR)";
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

    private void EnumerateDxgiAdapters()
    {
        detectedAdapters.Clear();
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
                                detectedAdapters.Add(info);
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
        if (detectedAdapters.Count == 0)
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
                                    detectedAdapters.Add(info);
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

    private void DetectResizableBarForAdapter(int ven, int dev)
    {
        detectedReBarState = "tip";
        detectedReBarStatus = "Resizable BAR: Unverified (ensure Above 4G Decoding & ReBAR / SAM is enabled in BIOS)";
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
                            DetectResizableBarStatus(k, ven);
                            return;
                        }
                    }
                }
            }
        }
        catch { }
    }

    private void ApplySelectedGpuMetadata()
    {
        if (detectedAdapters.Count == 0)
            return;

        DxgiAdapterInfo chosen = null;
        if (!string.IsNullOrEmpty(selectedAdapter) && !string.Equals(selectedAdapter, "Auto", StringComparison.OrdinalIgnoreCase))
        {
            for (int i = 0; i < detectedAdapters.Count; i++)
            {
                if (string.Equals(detectedAdapters[i].OverrideId, selectedAdapter, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(detectedAdapters[i].Name, selectedAdapter, StringComparison.OrdinalIgnoreCase))
                {
                    chosen = detectedAdapters[i];
                    break;
                }
            }
        }

        if (chosen == null)
        {
            List<DxgiAdapterInfo> ranked = new List<DxgiAdapterInfo>(detectedAdapters);
            ranked.Sort(CompareAdaptersForAutoSelect);
            chosen = ranked[0];
        }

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

    private void DetectGpuHardware()
    {
        EnumerateDxgiAdapters();
        if (detectedAdapters.Count > 0)
        {
            ApplySelectedGpuMetadata();
            return;
        }

        // Last-resort registry fallback only if DXGI returned zero hardware adapters
        try
        {
            using (RegistryKey root = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}"))
            {
                if (root == null) return;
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
                detectedGpuName = bestName;
                detectedVendorId = bestVen;
                detectedDeviceId = bestDev;
                detectedVramMb = bestVram;
                if (bestSub != null)
                {
                    using (RegistryKey fk = root.OpenSubKey(bestSub))
                    {
                        DetectResizableBarStatus(fk, bestVen);
                    }
                }
                else
                {
                    DetectResizableBarStatus(null, bestVen);
                }
            }
        }
        catch { }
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
            string[] tokens = new string[] { "RX 7", "7900", "7800", "7700", "7600" };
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
            (detectedGpuName.IndexOf("RX 90", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("9070", StringComparison.OrdinalIgnoreCase) >= 0 ||
             detectedGpuName.IndexOf("9060", StringComparison.OrdinalIgnoreCase) >= 0))
            return true;
        return false;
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
        if (IsNonRdna4AmdGpu())
        {
            psi.EnvironmentVariables["LARP_FSR_VERSION"] = "3.1";
            psi.EnvironmentVariables["LARP_FSR_FG_VERSION"] = "3.1";
        }
        else
        {
            psi.EnvironmentVariables.Remove("LARP_FSR_VERSION");
            psi.EnvironmentVariables.Remove("LARP_FSR_FG_VERSION");
        }

        if (IsRdna2Gpu())
        {
            psi.EnvironmentVariables["LARP_HEAP_FIRST_LANE"] = "1";
            psi.EnvironmentVariables["LARP_COMPILER_GUARD"] = "1";
        }
        else
        {
            psi.EnvironmentVariables.Remove("LARP_HEAP_FIRST_LANE");
            psi.EnvironmentVariables.Remove("LARP_COMPILER_GUARD");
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

        if (major >= 4 && IsRdna4Gpu())
        {
            detail = "Upscaler DLL " + (string.IsNullOrEmpty(dllVerStr) ? "4.x" : dllVerStr) + " (RDNA 4 - full performance)";
            return "AMD FSR 4";
        }
        if (IsRdna2Gpu())
        {
            detail = "RDNA 2 (RX 6000) guardrail: FSR 3.1 + LARP_HEAP_FIRST_LANE=1 + LARP_COMPILER_GUARD=1";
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

            if (!coreX64 || !sdkOk || !fviOk || !layersPresent || !layersX64)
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

    private static bool IsWindows11OrLater()
    {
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
            SetRes("BgHover", "#1F2633");
            SetRes("BgPressed", "#283142");
            SetRes("BgPill", "#1B212E");
            SetRes("BgTooltip", "#1C2230");
            SetRes("BorderSub", "#262E3D");
            SetRes("BorderStrong", "#364156");
            SetRes("Divider", "#222938");
            SetRes("FgPrimary", "#F3F5F8");
            SetRes("FgSecondary", "#98A2B3");
            SetRes("FgMuted", "#98A2B3");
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
            SetRes("BgHover", "#EEF2F7");
            SetRes("BgPressed", "#DFE6F0");
            SetRes("BgPill", "#EEF2F7");
            SetRes("BgTooltip", "#FFFFFF");
            SetRes("BorderSub", "#D8DFEA");
            SetRes("BorderStrong", "#B4C0D2");
            SetRes("Divider", "#E4E9F1");
            SetRes("FgPrimary", "#12161F");
            SetRes("FgSecondary", "#525E70");
            SetRes("FgMuted", "#525E70");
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
        string[] tabs = new string[] { "Play", "Setup", "Saves", "Settings" };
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

    private void SwitchTab(string name)
    {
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
        ReloadSettingsIniIfChanged();
        pageHost.Content = pages[name];
        if (name == "Settings")
            ShowSettingsCategory(activeSettingsGroup);
        RefreshAll();
    }

    // ==================== TAB 1: PLAY ====================
    private UIElement BuildPlayPage()
    {
        ScrollViewer sv = new ScrollViewer
        {
            Margin = new Thickness(0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
        };
        Border pageWrap = new Border { Padding = new Thickness(28, 22, 28, 22) };
        StackPanel sp = new StackPanel();

        // Clean Header: Title + Version Badge
        Grid headerRow = new Grid { Margin = new Thickness(0, 0, 0, 12) };
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        headerRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        StackPanel titleStack = new StackPanel();
        StackPanel titleLine = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        TextBlock hdrTitle = new TextBlock { Text = "San AMD-Enhanced", FontSize = 24, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center };
        hdrTitle.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        titleLine.Children.Add(hdrTitle);

        Border verBadge = new Border
        {
            CornerRadius = new CornerRadius(11),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(9, 2, 9, 2),
            Margin = new Thickness(10, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        verBadge.SetResourceReference(Border.BackgroundProperty, "BgPill");
        verBadge.SetResourceReference(Border.BorderBrushProperty, "BorderSub");
        TextBlock verTxt = new TextBlock { Text = "v" + GetCurrentAppVersion(), FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        verTxt.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
        verBadge.Child = verTxt;
        titleLine.Children.Add(verBadge);
        titleStack.Children.Add(titleLine);

        TextBlock hdrSub = new TextBlock { Text = "Ready-to-play AMD-enhanced launcher with automatic hardware tuning.", FontSize = 12.5, Margin = new Thickness(0, 3, 0, 0), TextWrapping = TextWrapping.Wrap };
        hdrSub.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        titleStack.Children.Add(hdrSub);
        headerRow.Children.Add(titleStack);
        sp.Children.Add(headerRow);

        // Non-intrusive Update Available Banner (visible only when an update is found)
        cardPlayUpdateBanner = new Border
        {
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(16, 10, 16, 10),
            Margin = new Thickness(0, 0, 0, 10),
            Visibility = Visibility.Collapsed
        };
        cardPlayUpdateBanner.SetResourceReference(Border.BackgroundProperty, "OkSoft");
        cardPlayUpdateBanner.SetResourceReference(Border.BorderBrushProperty, "OkGreen");
        Grid updBannerGrid = new Grid();
        updBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        updBannerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lblPlayUpdateBannerText = new TextBlock { Text = "A new launcher update is available.", FontSize = 12.5, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        lblPlayUpdateBannerText.SetResourceReference(TextBlock.ForegroundProperty, "OkGreen");
        updBannerGrid.Children.Add(lblPlayUpdateBannerText);
        Button btnBannerUpdate = MakeButton("View Update", "BgCard", "FgPrimary", 104, 30, 12, true);
        btnBannerUpdate.Margin = new Thickness(12, 0, 0, 0);
        btnBannerUpdate.Click += delegate { SwitchTab("Setup"); };
        Grid.SetColumn(btnBannerUpdate, 1);
        updBannerGrid.Children.Add(btnBannerUpdate);
        cardPlayUpdateBanner.Child = updBannerGrid;
        sp.Children.Add(cardPlayUpdateBanner);

        // Hero Launch Card
        StackPanel heroStack = new StackPanel();

        // Hardware & Protection Status Strip
        pnlPlayStatusPills = new WrapPanel { Margin = new Thickness(0, 0, 0, 8) };
        heroStack.Children.Add(pnlPlayStatusPills);

        lblPlayReBar = new TextBlock { FontSize = 11.5, Margin = new Thickness(0, 0, 0, 9), TextWrapping = TextWrapping.Wrap };
        lblPlayReBar.SetResourceReference(TextBlock.ForegroundProperty, detectedReBarState == "on" ? "OkGreen" : (detectedReBarState == "off" ? "WarnAmber" : "FgMuted"));
        heroStack.Children.Add(lblPlayReBar);

        // Primary Hero Actions Row
        WrapPanel heroActions = new WrapPanel { Margin = new Thickness(0) };
        btnPlayPrimary = MakeButton("Play GTA VI", "Accent", "AccentFg", 196, 44, 15, true);
        btnPlayPrimary.Margin = new Thickness(0, 0, 10, 4);
        btnPlayPrimary.Click += delegate
        {
            if (string.IsNullOrEmpty(gameExe) || !File.Exists(gameExe))
            {
                SwitchTab("Setup");
                return;
            }
            LaunchGame();
        };
        heroActions.Children.Add(btnPlayPrimary);

        Button btnPreset = MakeButton("Apply Recommended", "BgInput", "FgPrimary", 168, 44, 12.5, true);
        btnPreset.Margin = new Thickness(0, 0, 10, 4);
        btnPreset.ToolTip = "Automatically tune settings for your detected GPU, VRAM, and CPU core count.";
        btnPreset.Click += delegate { ApplyRecommendedPreset(); };
        heroActions.Children.Add(btnPreset);

        btnPlayWarmup = MakeButton("Shader Warmup", "BgInput", "FgPrimary", 142, 44, 12.5, true);
        btnPlayWarmup.Margin = new Thickness(0, 0, 10, 4);
        btnPlayWarmup.ToolTip = "Precompile shaders and pipelines into cache\\ to reduce in-game hitching.";
        btnPlayWarmup.Click += delegate { ToggleShaderWarmup(); };
        heroActions.Children.Add(btnPlayWarmup);

        Button btnLog = MakeButton("Crash Log", "BgInput", "FgPrimary", 98, 44, 12.5, false);
        btnLog.Margin = new Thickness(0, 0, 0, 4);
        btnLog.Click += delegate { OpenCrashLog(); };
        heroActions.Children.Add(btnLog);

        heroStack.Children.Add(heroActions);

        // Subtle divider + Quick Launch Row (Skip Intro + Active Profile Summary)
        Border heroDiv = MakeDivider();
        heroDiv.Margin = new Thickness(0, 6, 0, 9);
        heroStack.Children.Add(heroDiv);

        Grid quickMetaRow = new Grid { Margin = new Thickness(0) };
        quickMetaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        quickMetaRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        StackPanel skipIntroRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 16, 0),
            ToolTip = "Skips startup intro videos (-skipToIIS)"
        };
        ToolTipService.SetInitialShowDelay(skipIntroRow, 150);
        chkPlaySkipIntro = MakeSwitch(skipIntro);
        chkPlaySkipIntro.Checked += delegate { if (!suppressSync) { skipIntro = true; SaveLauncherConfig(); RefreshAll(); } };
        chkPlaySkipIntro.Unchecked += delegate { if (!suppressSync) { skipIntro = false; SaveLauncherConfig(); RefreshAll(); } };
        skipIntroRow.Children.Add(chkPlaySkipIntro);
        TextBlock lblSkipIntro = new TextBlock
        {
            Text = "Skip Intro Videos",
            FontSize = 12.5,
            FontWeight = FontWeights.Medium,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(9, 0, 0, 0),
            Cursor = Cursors.Hand
        };
        lblSkipIntro.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        lblSkipIntro.MouseLeftButtonUp += delegate { chkPlaySkipIntro.IsChecked = !(chkPlaySkipIntro.IsChecked == true); };
        skipIntroRow.Children.Add(lblSkipIntro);
        quickMetaRow.Children.Add(skipIntroRow);

        lblPlaySummary = new TextBlock
        {
            FontSize = 12,
            Margin = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Right
        };
        lblPlaySummary.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        Grid.SetColumn(lblPlaySummary, 1);
        quickMetaRow.Children.Add(lblPlaySummary);
        heroStack.Children.Add(quickMetaRow);

        Border heroCard = MakeCard(heroStack);
        heroCard.Padding = new Thickness(18, 13, 18, 13);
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

        // Quick Tuning Card (Clean Secondary Surface)
        StackPanel qStack = new StackPanel();
        qStack.Children.Add(MakeSectionLabel("QUICK TUNING"));

        // Quick Controls Row 1: Console Mode | Ray Tracing | FPS Cap
        Grid row1 = new Grid { Margin = new Thickness(0, 8, 0, 9) };
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        row1.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        // Console Mode
        StackPanel colConsole = new StackPanel();
        colConsole.Children.Add(MakeFieldLabel("Graphics Profile"));
        Grid cRow = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        cRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        cRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        cRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        string[] cVals = new string[] { "series-x", "series-s" };
        string[] cLabs = new string[] { "Series X", "Series S" };
        for (int i = 0; i < cVals.Length; i++)
        {
            string cv = cVals[i];
            Button cb = MakeButton(cLabs[i], "BgInput", "FgPrimary", 0, 32, 12, true);
            cb.Padding = new Thickness(10, 0, 10, 0);
            cb.Tag = cv;
            cb.Click += delegate { consoleMode = cv; SaveLauncherConfig(); RefreshAll(); };
            playConsoleBtns.Add(cb);
            Grid.SetColumn(cb, i == 0 ? 0 : 2);
            cRow.Children.Add(cb);
        }
        colConsole.Children.Add(cRow);
        row1.Children.Add(colConsole);

        // Ray Tracing ON / OFF
        StackPanel colRt = new StackPanel();
        colRt.Children.Add(MakeFieldLabel("Ray Tracing"));
        Grid rtRow = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        rtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(6) });
        rtRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bool[] rtVals = new bool[] { true, false };
        string[] rtLabs = new string[] { "RT On", "RT Off" };
        for (int i = 0; i < rtVals.Length; i++)
        {
            bool rv = rtVals[i];
            Button rb = MakeButton(rtLabs[i], "BgInput", "FgPrimary", 0, 32, 12, true);
            rb.Padding = new Thickness(10, 0, 10, 0);
            rb.Tag = rv ? "1" : "0";
            rb.Click += delegate { hwRt = rv; SaveLauncherConfig(); RefreshAll(); };
            playRtBtns.Add(rb);
            Grid.SetColumn(rb, i == 0 ? 0 : 2);
            rtRow.Children.Add(rb);
        }
        colRt.Children.Add(rtRow);
        Grid.SetColumn(colRt, 2);
        row1.Children.Add(colRt);

        // FPS Cap
        StackPanel colFps = new StackPanel();
        colFps.Children.Add(MakeFieldLabel("Frame Rate Cap"));
        cmbQuickFps = MakeCombo(FpsChoices);
        cmbQuickFps.Margin = new Thickness(0, 4, 0, 0);
        cmbQuickFps.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickFps.SelectedItem == null) return;
            fpsCap = GetComboRawValue(cmbQuickFps);
            SaveLauncherConfig();
            RefreshAll();
        };
        colFps.Children.Add(cmbQuickFps);
        Grid.SetColumn(colFps, 4);
        row1.Children.Add(colFps);

        qStack.Children.Add(row1);

        // Quick Controls Row 2: Output Resolution | FSR Quality (aligned to same column axes)
        Grid row2 = new Grid { Margin = new Thickness(0) };
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        row2.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        StackPanel colRes = new StackPanel();
        colRes.Children.Add(MakeFieldLabel("Output Resolution"));
        cmbQuickRes = MakeCombo(BuildResolutionChoices(GetF10Value("resolution")));
        cmbQuickRes.Margin = new Thickness(0, 4, 0, 0);
        cmbQuickRes.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickRes.SelectedItem == null) return;
            SetF10Value("resolution", GetComboRawValue(cmbQuickRes));
        };
        colRes.Children.Add(cmbQuickRes);
        row2.Children.Add(colRes);

        StackPanel colFsr = new StackPanel();
        colFsr.Children.Add(MakeFieldLabel("FSR Quality (Internal Render Resolution)"));
        cmbQuickFsr = MakeCombo(BuildFsrQualityChoices());
        cmbQuickFsr.Margin = new Thickness(0, 4, 0, 0);
        cmbQuickFsr.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickFsr.SelectedItem == null) return;
            string picked = GetComboRawValue(cmbQuickFsr);
            if (!string.Equals(picked, "default", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(GetF10Value("upscaler"), "off", StringComparison.OrdinalIgnoreCase))
                f10Values["upscaler"] = "fsr";
            SetF10Value("upscaler_mode", picked);
        };
        colFsr.Children.Add(cmbQuickFsr);
        Grid.SetColumn(colFsr, 2);
        Grid.SetColumnSpan(colFsr, 3);
        row2.Children.Add(colFsr);

        qStack.Children.Add(row2);

        // Quick Controls Row 3: Custom WxH | HUD Placement | HUD Scale
        Grid row3 = new Grid { Margin = new Thickness(0, 9, 0, 0) };
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.15, GridUnitType.Star) });
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        row3.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.0, GridUnitType.Star) });

        StackPanel colCustomRes = new StackPanel();
        colCustomRes.Children.Add(MakeFieldLabel("Custom WxH"));
        DockPanel customDock = new DockPanel { Margin = new Thickness(0, 4, 0, 0) };
        Button btnQuickCustomRes = MakeButton("Set", "BgInput", "FgPrimary", 56, 32, 12, false);
        btnQuickCustomRes.Margin = new Thickness(6, 0, 0, 0);
        DockPanel.SetDock(btnQuickCustomRes, Dock.Right);
        customDock.Children.Add(btnQuickCustomRes);
        txtQuickCustomRes = new TextBox
        {
            Height = 32,
            Padding = new Thickness(9, 5, 9, 5),
            FontSize = 12.5,
            VerticalContentAlignment = VerticalAlignment.Center,
            ToolTip = "Enter custom WxH (e.g. 3440x1440). Rounded down to multiples of 8."
        };
        txtQuickCustomRes.SetResourceReference(Control.BackgroundProperty, "BgInput");
        txtQuickCustomRes.SetResourceReference(Control.ForegroundProperty, "FgPrimary");
        txtQuickCustomRes.SetResourceReference(Control.BorderBrushProperty, "BorderSub");
        customDock.Children.Add(txtQuickCustomRes);
        btnQuickCustomRes.Click += delegate { ApplyCustomResolutionText(txtQuickCustomRes.Text); };
        txtQuickCustomRes.KeyDown += delegate(object s, KeyEventArgs e)
        {
            if (e.Key == Key.Enter) ApplyCustomResolutionText(txtQuickCustomRes.Text);
        };
        colCustomRes.Children.Add(customDock);
        row3.Children.Add(colCustomRes);

        StackPanel colHudPlace = new StackPanel();
        colHudPlace.Children.Add(MakeFieldLabel("HUD Placement"));
        cmbQuickHudPlacement = MakeCombo(BuildHudChoices(HudPlacementChoices, true));
        cmbQuickHudPlacement.Margin = new Thickness(0, 4, 0, 0);
        cmbQuickHudPlacement.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickHudPlacement.SelectedItem == null) return;
            SetF10Value("hud_placement", GetComboRawValue(cmbQuickHudPlacement));
        };
        colHudPlace.Children.Add(cmbQuickHudPlacement);
        Grid.SetColumn(colHudPlace, 2);
        row3.Children.Add(colHudPlace);

        StackPanel colHudScale = new StackPanel();
        colHudScale.Children.Add(MakeFieldLabel("HUD Scale"));
        cmbQuickHudScale = MakeCombo(BuildHudChoices(HudScaleChoices, false));
        cmbQuickHudScale.Margin = new Thickness(0, 4, 0, 0);
        cmbQuickHudScale.SelectionChanged += delegate
        {
            if (suppressSync || cmbQuickHudScale.SelectedItem == null) return;
            SetF10Value("hud_scale", GetComboRawValue(cmbQuickHudScale));
        };
        colHudScale.Children.Add(cmbQuickHudScale);
        Grid.SetColumn(colHudScale, 4);
        row3.Children.Add(colHudScale);

        qStack.Children.Add(row3);

        // Compact Status Footer inside Quick Tuning Card: Game Directory & Shader Cache
        Border qDiv = MakeDivider();
        qDiv.Margin = new Thickness(0, 10, 0, 9);
        qStack.Children.Add(qDiv);

        Grid stats = new Grid();
        stats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        stats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(12) });
        stats.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        StackPanel stL = new StackPanel();
        stL.Children.Add(MakeSectionLabel("GAME DIRECTORY"));
        lblPlayGameStatus = new TextBlock { FontSize = 12.5, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        stL.Children.Add(lblPlayGameStatus);

        StackPanel stR = new StackPanel();
        stR.Children.Add(MakeSectionLabel("SHADER & PIPELINE CACHE"));
        lblPlayCache = new TextBlock { FontSize = 12.5, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        lblPlayCache.SetResourceReference(TextBlock.ForegroundProperty, "FgPrimary");
        stR.Children.Add(lblPlayCache);
        Grid.SetColumn(stR, 2);

        stats.Children.Add(stL);
        stats.Children.Add(stR);
        qStack.Children.Add(stats);

        Border quickCard = MakeCard(qStack);
        quickCard.Padding = new Thickness(18, 13, 18, 13);
        quickCard.Margin = new Thickness(0, 0, 0, 8);
        sp.Children.Add(quickCard);

        lblPlayFeedback = new TextBlock { Text = "All in-game F10 graphics settings sync two-way with data\\7952987A\\settings.ini.", FontSize = 12, Margin = new Thickness(2, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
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

        // Dependency health + Auto-Download Missing DLLs card
        StackPanel depStack = new StackPanel();
        depStack.Children.Add(MakeSectionLabel("RUNTIME DLL & SHADER HEALTH CHECK"));
        pnlChecks = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
        depStack.Children.Add(pnlChecks);

        StackPanel dlRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
        btnDownloadDlls = MakeButton("Auto-Download Missing DLLs", "Accent", "AccentFg", 205, 34, 12.5, true);
        btnDownloadDlls.Click += delegate { StartMissingDllDownload(); };
        dlRow.Children.Add(btnDownloadDlls);

        lblDllDownloadStatus = new TextBlock { Text = "Checks bin\\D3D12, bin\\SDL3.dll, and bin\\fsr from official releases.", FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), TextWrapping = TextWrapping.Wrap };
        lblDllDownloadStatus.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        dlRow.Children.Add(lblDllDownloadStatus);
        depStack.Children.Add(dlRow);

        pbDllDownload = MakeProgressBar(7);
        pbDllDownload.Margin = new Thickness(0, 8, 0, 0);
        pbDllDownload.Visibility = Visibility.Collapsed;
        depStack.Children.Add(pbDllDownload);

        sp.Children.Add(MakeCard(depStack));

        // Warmup & Cache Maintenance Card
        StackPanel warmStack = new StackPanel();
        warmStack.Children.Add(MakeSectionLabel("GRAPHICS ADAPTER, WARMUP & MAINTENANCE"));

        Grid gpuGrid = new Grid { Margin = new Thickness(0, 8, 0, 4) };
        gpuGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        gpuGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(290) });
        TextBlock gpuLab = new TextBlock { Text = "Graphics Adapter (D3D12 / LARP_ADAPTER)", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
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
        TextBlock thLab = new TextBlock { Text = "Shader Compile Threads (LARP_PRELOAD_THREADS)", FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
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
        btnSetupWarmup.Click += delegate { ToggleShaderWarmup(); };
        maint.Children.Add(btnSetupWarmup);

        Button btnRe = MakeButton("Re-check", "BgInput", "FgPrimary", 95, 34, 12.5, false);
        btnRe.Margin = new Thickness(0, 0, 10, 6);
        btnRe.Click += delegate { DetectGpuHardware(); AutoValidateOrLocateGameExe(); TriggerCacheSizeScan(); RefreshAll(); SetStatusText(lblSetupFeedback, "Runtime health check updated.", "FgMuted"); };
        maint.Children.Add(btnRe);

        Button btnClear = MakeButton("Clear Shader Cache", "BgInput", "FgPrimary", 140, 34, 12.5, false);
        btnClear.Margin = new Thickness(0, 0, 10, 6);
        btnClear.Click += delegate { ClearCache(); };
        maint.Children.Add(btnClear);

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
            Text = "Ready. Click 'Warm Up Shaders & Pipelines' to precompile pipelines into cache\\."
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
        btnBk.Click += delegate { BackupSaves(true); };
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

        txtSettingsSearch.TextChanged += delegate
        {
            searchPlaceholder.Visibility = string.IsNullOrEmpty(txtSettingsSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
            if (!suppressSync) ShowSettingsCategory(activeSettingsGroup);
        };
        searchGrid.Children.Add(txtSettingsSearch);
        searchGrid.Children.Add(searchPlaceholder);

        Button btnClearSearch = MakeButton("Clear", "BgCard", "FgPrimary", 68, 30, 12, false);
        btnClearSearch.Margin = new Thickness(8, 0, 0, 0);
        btnClearSearch.Click += delegate
        {
            if (!string.IsNullOrEmpty(txtSettingsSearch.Text))
            {
                txtSettingsSearch.Text = "";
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
        Button btnPreset = MakeButton("Apply Recommended", "Accent", "AccentFg", 162, 34, 12, true);
        btnPreset.ToolTip = "Automatically tune settings for your detected GPU, VRAM, and CPU.";
        btnPreset.Click += delegate { ApplyRecommendedPreset(); };
        footer.Children.Add(btnPreset);

        Button btnResetAll = MakeButton("Reset All F10 to Default", "BgCard", "FgPrimary", 175, 34, 12, false);
        btnResetAll.Margin = new Thickness(10, 0, 0, 0);
        btnResetAll.Click += delegate
        {
            if (MessageBox.Show("Reset in-game F10 settings back to launcher defaults?", "Reset F10 Settings",
                MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
            f10Values.Clear();
            f10Values["taa"] = "0";
            f10Values["vrs_enabled"] = "on";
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
            chkWeatherFix = null;
            chkSettingsSkipIntro = null;
            cmbSettingsTheme = null;
            txtSettingsCustomRes = null;

            if (searching || category == "General")
            {
                // ---- Card 1: Display & Performance ----
                StackPanel dispCard = new StackPanel();
                dispCard.Children.Add(MakeSectionLabel("DISPLAY & PERFORMANCE"));
                int dispCount = 0;

                if (MatchesFilter(filter, "Graphics Profile Console Profile", "--console", consoleMode))
                {
                    dispCard.Children.Add(MakeTitledComboRow(
                        "Graphics Profile",
                        "Choose Xbox Series X for higher fidelity or Series S for lower VRAM usage.",
                        "Flag: --console",
                        new object[] { new ComboChoice("series-x", "Xbox Series X"), new ComboChoice("series-s", "Xbox Series S") },
                        consoleMode,
                        delegate(string v) { consoleMode = v; SaveLauncherConfig(); RefreshAll(); }));
                    dispCount++;
                }
                if (MatchesFilter(filter, "Frame Rate Cap FPS Cap", "LARP_FRAME_RATE", fpsCap))
                {
                    dispCard.Children.Add(MakeTitledComboRow(
                        "Frame Rate Cap",
                        "Limits maximum frame rate for steadier frame times.",
                        "Env: LARP_FRAME_RATE",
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
                        "Env: LARP_DISPLAY_MODE",
                        new object[] { new ComboChoice("borderless", "Borderless Fullscreen"), new ComboChoice("windowed", "Windowed"), new ComboChoice("fullscreen", "Fullscreen") },
                        displayMode,
                        delegate(string v) { displayMode = v; SaveLauncherConfig(); }));
                    dispCount++;
                }
                if (MatchesFilter(filter, "Hardware Ray Tracing RT", "LARP_HW_RT", ""))
                {
                    dispCard.Children.Add(MakeTitledToggleRow(
                        "Hardware Ray Tracing",
                        "Enables hardware-accelerated ray-traced lighting and shadows on supported GPUs.",
                        "Env: LARP_HW_RT",
                        hwRt,
                        delegate(bool b) { hwRt = b; SaveLauncherConfig(); RefreshAll(); }));
                    dispCount++;
                }
                if (MatchesFilter(filter, "Native HDR10 Output", "LARP_HDR", ""))
                {
                    string hdrNoteText = "Enable Windows HDR first. In-game, open Settings > Display > HDR Calibration and adjust the Paper White slider by one step to activate HDR.";
                    dispCard.Children.Add(MakeTitledToggleRow(
                        "Native HDR10",
                        "Outputs native 10-bit HDR10 when Windows HDR is active.",
                        "Env: LARP_HDR \u2014 " + hdrNoteText,
                        hdrEnabled,
                        delegate(bool b) { hdrEnabled = b; SaveLauncherConfig(); }));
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
                if (MatchesFilter(filter, "Smooth Frame Pacing Even Frame Pacing", "LARP_EVEN_PACING", ""))
                {
                    dispCard.Children.Add(MakeTitledToggleRow(
                        "Smooth Frame Pacing",
                        "Evens out frame presentation intervals to reduce micro-stutter.",
                        "Env: LARP_EVEN_PACING",
                        evenPacing,
                        delegate(bool b) { evenPacing = b; SaveLauncherConfig(); RefreshAll(); }));
                    dispCount++;
                }
                if (dispCount > 0) pnlSettingsContent.Children.Add(MakeCard(dispCard));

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
                if (MatchesFilter(filter, "Input Mode Mouse Keyboard Controller", "LARP_CONTROLS", controlsMode))
                {
                    inputCard.Children.Add(MakeTitledComboRow(
                        "Input Mode",
                        "Automatically detect input devices or lock to Mouse & Keyboard / Controller.",
                        "Env: LARP_CONTROLS",
                        new object[] { new ComboChoice("auto", "Auto Detect"), new ComboChoice("mnk", "Mouse & Keyboard"), new ComboChoice("pad", "Controller") },
                        controlsMode,
                        delegate(string v) { controlsMode = v; SaveLauncherConfig(); }));
                    inputCount++;
                }
                if (MatchesFilter(filter, "Keyboard Control Profile Classic Modern", "controls.ini profile", controlsProfile))
                {
                    inputCard.Children.Add(MakeTitledComboRow(
                        "Keyboard Control Profile",
                        "Classic PC adds contextual driving, flight, walking, phone and puzzle controls.",
                        "controls.ini: profile",
                        new object[] { new ComboChoice("classic", "Classic PC"), new ComboChoice("modern", "Modern / Previous"), new ComboChoice("custom", "Custom (manual controls.ini)") },
                        controlsProfile,
                        delegate(string v) { controlsProfile = v; SaveControlsIni(); }));
                    inputCount++;
                }
                if (MatchesFilter(filter, "Button Prompts Icons", "LARP_PROMPTS", promptStyle))
                {
                    inputCard.Children.Add(MakeTitledComboRow(
                        "Button Prompts",
                        "Choose which controller or keyboard icons appear in-game.",
                        "Env: LARP_PROMPTS",
                        new object[] { new ComboChoice("auto", "Auto"), new ComboChoice("xbox", "Xbox"), new ComboChoice("playstation", "PlayStation"), new ComboChoice("keys", "Keyboard Keys") },
                        promptStyle,
                        delegate(string v) { promptStyle = v; SaveLauncherConfig(); }));
                    inputCount++;
                }
                if (MatchesFilter(filter, "Mouse Sensitivity", "controls.ini sensitivity", mouseSensitivity))
                {
                    inputCard.Children.Add(MakeTitledComboRow(
                        "Mouse Sensitivity",
                        "Adjusts camera look speed synced with controls.ini.",
                        "controls.ini: sensitivity",
                        new object[] { "0.5", "0.75", "1.0", "1.25", "1.5", "2.0", "2.5", "3.0" },
                        mouseSensitivity,
                        delegate(string v) { mouseSensitivity = v; SaveControlsIni(); }));
                    inputCount++;
                }
                if (MatchesFilter(filter, "Invert Mouse Y", "controls.ini invert_y", ""))
                {
                    inputCard.Children.Add(MakeTitledToggleRow(
                        "Invert Mouse Y",
                        "Reverses vertical mouse look direction.",
                        "controls.ini: invert_y",
                        mouseInvertY,
                        delegate(bool b) { mouseInvertY = b; SaveControlsIni(); }));
                    inputCount++;
                }
                if (MatchesFilter(filter, "Invert Scroll Wheel", "controls.ini wheel_invert", ""))
                {
                    inputCard.Children.Add(MakeTitledToggleRow(
                        "Invert Scroll Wheel",
                        "Reverses scroll wheel direction in menus and weapon wheels.",
                        "controls.ini: wheel_invert",
                        wheelInvert,
                        delegate(bool b) { wheelInvert = b; SaveControlsIni(); }));
                    inputCount++;
                }
                if (MatchesFilter(filter, "Vehicle Camera Auto-Center", "controls.ini vehicle_auto_center", ""))
                {
                    inputCard.Children.Add(MakeTitledToggleRow(
                        "Vehicle Camera Auto-Center",
                        "Automatically centers the camera behind vehicles while driving.",
                        "controls.ini: vehicle_auto_center",
                        vehicleAutoCenter,
                        delegate(bool b) { vehicleAutoCenter = b; SaveControlsIni(); }));
                    inputCount++;
                }
                if (MatchesFilter(filter, "Keyboard Driving Vehicle Controls", "controls.ini keyboard_driving", ""))
                {
                    inputCard.Children.Add(MakeTitledToggleRow(
                        "Keyboard Driving",
                        "At the wheel: W/S gas and brake, A/D steer, Shift/Ctrl lean, Space handbrake.",
                        "controls.ini: keyboard_driving",
                        keyboardDriving,
                        delegate(bool b) { keyboardDriving = b; SaveControlsIni(); }));
                    inputCount++;
                }
                if (MatchesFilter(filter, "Phone Back At Wheel", "controls.ini wheel_phone_back", ""))
                {
                    inputCard.Children.Add(MakeTitledToggleRow(
                        "Phone Back Key At Wheel",
                        "While the phone is open at the wheel, Ctrl goes back / puts it away instead of leaning.",
                        "controls.ini: wheel_phone_back",
                        wheelPhoneBack,
                        delegate(bool b) { wheelPhoneBack = b; SaveControlsIni(); }));
                    inputCount++;
                }
                if (MatchesFilter(filter, "Flight Mouse Aircraft", "controls.ini flight_mouse", ""))
                {
                    inputCard.Children.Add(MakeTitledToggleRow(
                        "Mouse Flight Controls",
                        "In an aircraft pilot seat, mouse movement controls pitch and roll instead of the camera.",
                        "controls.ini: flight_mouse",
                        flightMouse,
                        delegate(bool b) { flightMouse = b; SaveControlsIni(); }));
                    inputCount++;
                }
                if (!searching)
                {
                    StackPanel ctrlBtns = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 12, 0, 0) };
                    Button btnClassicDefaults = MakeButton("Apply Classic Defaults", "Accent", "AccentFg", 165, 32, 12, true);
                    btnClassicDefaults.Margin = new Thickness(0, 0, 8, 0);
                    btnClassicDefaults.Click += delegate { ApplyClassicPcDefaults(); };
                    ctrlBtns.Children.Add(btnClassicDefaults);
                    Button btnMapKeys = MakeButton("Quick Keyboard Mapping", "BgInput", "FgPrimary", 170, 32, 12, false);
                    btnMapKeys.Margin = new Thickness(0, 0, 8, 0);
                    btnMapKeys.Click += delegate { OpenKeyboardMappingEditor(); };
                    ctrlBtns.Children.Add(btnMapKeys);
                    Button btnEditCtrl = MakeButton("Open / Edit controls.ini", "BgInput", "FgPrimary", 165, 32, 12, false);
                    btnEditCtrl.Click += delegate { OpenControlsIni(); };
                    ctrlBtns.Children.Add(btnEditCtrl);
                    inputCard.Children.Add(ctrlBtns);
                }
                if (inputCount > 0) pnlSettingsContent.Children.Add(MakeCard(inputCard));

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
                        "Env: LARP_DYNAMIC_VRAM (Auto = unset, On = 1, Off = 0)",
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
                        "Env: LARP_PRELOAD_THREADS",
                        (object[])PreloadThreadChoices,
                        preloadThreads,
                        delegate(string v) { preloadThreads = v; SaveLauncherConfig(); RefreshAll(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "PSO Wait Limit", "LARP_PIPELINE_WAIT_MS", psoWait))
                {
                    advInner.Children.Add(MakeTitledComboRow(
                        "PSO Wait Limit",
                        "Maximum milliseconds to wait for a missing pipeline state before deferring.",
                        "Env: LARP_PIPELINE_WAIT_MS",
                        new object[] { new ComboChoice("1", "1 ms (Recommended)"), new ComboChoice("8", "8 ms"), new ComboChoice("0", "0 ms (Unset)") },
                        psoWait,
                        delegate(string v) { psoWait = v; SaveLauncherConfig(); RefreshAll(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Precompile Pipelines Before Menu", "LARP_PIPELINE_HOLD", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "Precompile Pipelines Before Menu",
                        "Holds startup until queued pipelines finish compiling to reduce in-world stutter.",
                        "Env: LARP_PIPELINE_HOLD=all",
                        holdAll,
                        delegate(bool b) { holdAll = b; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Async Shader Compile", "LARP_COMPILE_ASYNC", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "Async Shader Compile",
                        "Compiles newly encountered shaders on background threads during gameplay.",
                        "Env: LARP_COMPILE_ASYNC",
                        asyncCompile,
                        delegate(bool b) { asyncCompile = b; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Skip Empty Command Lists", "LARP_SKIP_EMPTY_LISTS", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "Skip Empty Command Lists",
                        "Avoids submitting empty D3D12 command lists to reduce driver overhead.",
                        "Env: LARP_SKIP_EMPTY_LISTS",
                        skipEmpty,
                        delegate(bool b) { skipEmpty = b; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "BVH Atomic Fences", "LARP_BVH_FENCES", bvhFences))
                {
                    advInner.Children.Add(MakeTitledComboRow(
                        "BVH Atomic Fences",
                        "Controls synchronization fences around ray-tracing acceleration structure builds.",
                        "Env: LARP_BVH_FENCES",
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
                        "Env: LARP_PERF_OVERLAY",
                        perfOverlay,
                        delegate(bool b) { perfOverlay = b; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "GPU Crash Breadcrumbs DRED", "LARP_D3D12_DRED", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "GPU Crash Breadcrumbs (DRED)",
                        "Records D3D12 device-removed diagnostics to help identify GPU faults.",
                        "Env: LARP_D3D12_DRED",
                        dredEnabled,
                        delegate(bool b) { dredEnabled = b; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Disable Title Watchdog 30s", "LARP_TITLE_WATCHDOG", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "Disable Title Watchdog",
                        "Disables the 30-second stall watchdog during slow shader builds or debugging.",
                        "Env: LARP_TITLE_WATCHDOG=0",
                        disableWatchdog,
                        delegate(bool b) { disableWatchdog = b; SaveLauncherConfig(); }));
                    advCount++;
                }
                if (MatchesFilter(filter, "Silence Startup Advisor", "LARP_NO_ADVISOR", ""))
                {
                    advInner.Children.Add(MakeTitledToggleRow(
                        "Silence Startup Advisor",
                        "Suppresses non-critical startup configuration advisories in the console log.",
                        "Env: LARP_NO_ADVISOR",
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
                    Button btnResetAdv = MakeButton("Reset Advanced to Recommended", "BgInput", "FgPrimary", 222, 32, 12, false);
                    btnResetAdv.ToolTip = "Resets all Advanced Engine Tuning options to safe hardware-aware defaults.";
                    btnResetAdv.Click += delegate { ResetAdvancedToRecommended(); };
                    advFooter.Children.Add(btnResetAdv);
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

                if (!searching) return;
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
                if (!searching && category != "All F10" && opt.Group != category) continue;
                if (searching && !MatchesFilter(filter, opt.Label, opt.Key, opt.Group)) continue;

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
                else
                    rowChoices = (object[])opt.Choices;
                ComboBox cb;
                UIElement row = MakeComboRow(displayLabel, rowChoices, current, delegate(string v) { SetF10Value(opt.Key, v); }, out cb);
                if (opt.Key == "frame_generation" || opt.Key == "frame_generator")
                {
                    AttachRowTooltipBadge(row, cb, "Frame Gen adds GPU/scheduling overhead and can reduce base smoothness when CPU-bound.");
                }
                f10Combos[opt.Key] = cb;
                f10Card.Children.Add(row);
                f10Count++;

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
        }
        finally
        {
            suppressSync = false;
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
            bool d3dOk;
            bool d3dMismatch;
            string d3dCheckLabel;
            string d3dVerTag;
            InspectAgilitySdk(out d3dOk, out d3dMismatch, out d3dCheckLabel, out d3dVerTag);
            bool shadersOk = HasFiles(System.IO.Path.Combine(baseDir, "bin", "shader-replace"), "*.dxil");
            bool fsrLoaderOk = File.Exists(System.IO.Path.Combine(baseDir, "bin", "fsr", "amd_fidelityfx_loader_dx12.dll"));
            bool fsrUpscalerOk = File.Exists(System.IO.Path.Combine(baseDir, "bin", "fsr", "amd_fidelityfx_upscaler_dx12.dll"));
            bool fsrFgOk = File.Exists(System.IO.Path.Combine(baseDir, "bin", "fsr", "amd_fidelityfx_framegeneration_dx12.dll"));
            bool fsrOk = fsrLoaderOk && fsrUpscalerOk;
            bool sdlOk = File.Exists(System.IO.Path.Combine(baseDir, "bin", "SDL3.dll"));

            string fsrDetail;
            bool fsrReady;
            string fsrLabel = GetDetectedFsrLabel(out fsrReady, out fsrDetail);
            string upscalerChoice = GetF10Value("upscaler");

            if (btnPlayPrimary != null)
            {
                btnPlayPrimary.Content = exeOk ? "Play GTA VI" : "Select Game Folder";
                btnPlayPrimary.ToolTip = exeOk
                    ? "Launch GTA VI via San AMD-Enhanced runtime"
                    : "Game folder not configured yet \u2014 click to open Setup";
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

                string upscalerPillText = string.Equals(upscalerChoice, "off", StringComparison.OrdinalIgnoreCase)
                    ? "Upscaler Off"
                    : (IsRdna4Gpu() && fsrReady && fsrLabel.IndexOf("FSR 4", StringComparison.OrdinalIgnoreCase) >= 0 ? "FSR 4" : "FSR 3.1");
                string upscalerBg = string.Equals(upscalerChoice, "off", StringComparison.OrdinalIgnoreCase) ? "BgPill" : (fsrReady ? "OkSoft" : "WarnSoft");
                string upscalerFg = string.Equals(upscalerChoice, "off", StringComparison.OrdinalIgnoreCase) ? "FgMuted" : (fsrReady ? "OkGreen" : "WarnAmber");
                string upscalerBr = string.Equals(upscalerChoice, "off", StringComparison.OrdinalIgnoreCase) ? "BorderSub" : (fsrReady ? "OkGreen" : "WarnAmber");
                pnlPlayStatusPills.Children.Add(MakeStatusPill(upscalerPillText, upscalerBg, upscalerBr, upscalerFg, fsrDetail));

                if (IsRdna2Gpu())
                {
                    pnlPlayStatusPills.Children.Add(MakeStatusPill(
                        "RDNA 2 Safe Mode",
                        "WarnSoft", "WarnAmber", "WarnAmber",
                        "Active automatically for RX 6000 (RDNA 2): uses FSR 3.1 with LARP_HEAP_FIRST_LANE=1 and LARP_COMPILER_GUARD=1 for stability."));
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
                        "Active automatically for Intel GPUs: sets LARP_NATIVE_WAVE32=0 to prevent shader GRF register spilling."));
                }

                bool vramGovActive = string.Equals(dynamicVram, "On", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(dynamicVram, "Auto", StringComparison.OrdinalIgnoreCase) && detectedVramMb > 0 && detectedVramMb <= 10752);
                if (vramGovActive)
                {
                    string vramTip = string.Equals(dynamicVram, "On", StringComparison.OrdinalIgnoreCase)
                        ? "Dynamic VRAM Governor is forced On (LARP_DYNAMIC_VRAM=1)."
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
            SelectComboValue(cmbQuickHudPlacement, GetF10Value("hud_placement"));
            SelectComboValue(cmbQuickHudScale, GetF10Value("hud_scale"));
            string customFieldText = string.Equals(curResolution, "default", StringComparison.OrdinalIgnoreCase) ? "" : curResolution;
            if (txtQuickCustomRes != null && !txtQuickCustomRes.IsKeyboardFocusWithin)
                txtQuickCustomRes.Text = customFieldText;
            if (txtSettingsCustomRes != null && !txtSettingsCustomRes.IsKeyboardFocusWithin)
                txtSettingsCustomRes.Text = customFieldText;
            RefreshDynamicFsrCombos();
            SelectComboValue(cmbQuickFps, fpsCap);
            SelectComboValue(cmbSetupThreads, preloadThreads);

            if (btnPlayWarmup != null)
                btnPlayWarmup.Content = warmupRunning ? "Cancel Warmup" : "Shader Warmup";
            if (btnSetupWarmup != null)
                btnSetupWarmup.Content = warmupRunning ? "Cancel Warmup" : "Warm Up Shaders & Pipelines";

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
            string fsrDisplay = string.Equals(GetF10Value("upscaler"), "off", StringComparison.OrdinalIgnoreCase)
                ? "Upscaler Off"
                : (fsrLabel + ": " + FormatFsrChoiceLabel(fsrRaw, outW, outH));
            string fpsShow = (fpsCap == "Default (F10)") ? ("F10 (" + GetF10Value("frame_rate") + ")") : (fpsCap + " FPS");
            if (lblPlaySummary != null)
            {
                lblPlaySummary.Text = (consoleMode == "series-x" ? "Series X" : "Series S")
                    + "  \u2022  " + fpsShow
                    + "  \u2022  " + (resShow == "default" ? ("Auto (" + outW + "x" + outH + ")") : resShow)
                    + "  \u2022  " + fsrDisplay
                    + "  \u2022  " + (hwRt ? "RT On" : "RT Off")
                    + (evenPacing ? "  \u2022  Even Pacing" : "");
            }

            if (cmbSetupAdapter != null)
                PopulateComboChoices(cmbSetupAdapter, BuildAdapterChoices(), selectedAdapter);

            if (lblPlayReBar != null)
            {
                lblPlayReBar.Text = detectedReBarStatus;
                lblPlayReBar.SetResourceReference(TextBlock.ForegroundProperty, detectedReBarState == "on" ? "OkGreen" : (detectedReBarState == "off" ? "WarnAmber" : "FgMuted"));
            }

            if (lblPlayGameStatus != null)
            {
                lblPlayGameStatus.Text = exeOk ? gameDir : "Not configured \u2014 open Setup tab";
                lblPlayGameStatus.SetResourceReference(TextBlock.ForegroundProperty, exeOk ? "OkGreen" : "WarnAmber");
            }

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
                AddCheckRow("AMD FidelityFX Upscaler (" + fsrLabel + ")", fsrOk, false);
                AddCheckRow("AMD FSR Frame Generation (bin\\fsr\\amd_fidelityfx_framegeneration_dx12.dll)", fsrFgOk, false);
                AddCheckRow("SDL3 Controller Support (bin\\SDL3.dll)", sdlOk, false);
                AddInfoRow(
                    detectedReBarState == "on" ? "[OK]" : (detectedReBarState == "off" ? "[TIP]" : "[INFO]"),
                    detectedReBarStatus,
                    detectedReBarState == "on" ? "OkGreen" : (detectedReBarState == "off" ? "WarnAmber" : "FgMuted"));
            }

            if (btnDownloadDlls != null)
                btnDownloadDlls.IsEnabled = !dllDownloadRunning;

            if (d3dMismatch && !d3dAutoRepairAttempted && !dllDownloadRunning)
            {
                d3dAutoRepairAttempted = true;
                Dispatcher.BeginInvoke(new Action(delegate { StartMissingDllDownload(); }));
            }

            if (chkAutoUpdates != null)
                chkAutoUpdates.IsChecked = autoCheckUpdates;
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

            string saveRoot = System.IO.Path.Combine(baseDir, "data", "7952987A");
            string savesDir = System.IO.Path.Combine(saveRoot, "saves");
            string storageDir = System.IO.Path.Combine(saveRoot, "storage");
            bool hasSaves = Directory.Exists(savesDir);
            bool hasStorage = Directory.Exists(storageDir);
            if (lblSaveStatus != null)
            {
                if (hasSaves || hasStorage)
                {
                    DateTime mod = GetLatestWriteTime(hasSaves ? savesDir : storageDir);
                    if (hasSaves && hasStorage)
                    {
                        DateTime stMod = GetLatestWriteTime(storageDir);
                        if (stMod > mod) mod = stMod;
                    }
                    string partDesc = (hasSaves && hasStorage) ? "saves + storage ready" : (hasSaves ? "saves ready (no storage yet)" : "storage ready (no saves yet)");
                    lblSaveStatus.Text = "Active slot: " + partDesc + " (updated " + mod.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) + ")";
                    lblSaveStatus.SetResourceReference(TextBlock.ForegroundProperty, "OkGreen");
                }
                else
                {
                    lblSaveStatus.Text = "No local save yet \u2014 import existing saves or launch to start fresh.";
                    lblSaveStatus.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
                }
            }

            string bkDir = System.IO.Path.Combine(baseDir, "data", "backups");
            string[] bkDirs = Directory.Exists(bkDir) ? Directory.GetDirectories(bkDir) : new string[0];
            Array.Sort(bkDirs, StringComparer.OrdinalIgnoreCase);
            if (lblBackupCount != null)
            {
                if (bkDirs.Length > 0)
                    lblBackupCount.Text = "Safety backups stored: " + bkDirs.Length + " (latest: " + System.IO.Path.GetFileName(bkDirs[bkDirs.Length - 1]) + ")";
                else
                    lblBackupCount.Text = "Safety backups stored: 0";
            }
        }
        finally
        {
            suppressSync = false;
        }
    }

    private void ApplyRecommendedPreset()
    {
        bool lowVram = (detectedVramMb > 0 && detectedVramMb <= 10240);
        bool highVram = (detectedVramMb == 0 || detectedVramMb >= 12288);
        bool ultraVram = (detectedVramMb >= 15360);
        bool lowCores = (Environment.ProcessorCount <= 6);

        string tierLabel;
        string targetRes;
        string targetFsrMode = "quality";

        if (IsRdna4Gpu())
        {
            tierLabel = lowVram ? "RDNA 4 (Low-VRAM Safe)" : "RDNA 4";
            consoleMode = lowVram ? "series-s" : "series-x";
            hwRt = !lowVram;
            targetRes = lowVram ? "2560x1440" : "3840x2160";
            streamBudget = lowVram ? "2500" : "Auto";
        }
        else if (IsRdna3Gpu())
        {
            tierLabel = lowVram ? "RDNA 3 (Low-VRAM Safe)" : "RDNA 3";
            consoleMode = lowVram ? "series-s" : "series-x";
            hwRt = highVram;
            targetRes = ultraVram ? "3840x2160" : (lowVram ? "1920x1080" : "2560x1440");
            streamBudget = lowVram ? "2500" : "Auto";
        }
        else if (IsRdna2Gpu())
        {
            tierLabel = "RDNA 2 Safe";
            consoleMode = highVram ? "series-x" : "series-s";
            hwRt = highVram;
            targetRes = highVram ? "2560x1440" : "1920x1080";
            streamBudget = highVram ? "Auto" : "2500";
        }
        else if (IsIntelGpu())
        {
            tierLabel = "Intel Arc";
            consoleMode = highVram ? "series-x" : "series-s";
            hwRt = highVram;
            targetRes = highVram ? "2560x1440" : "1920x1080";
            streamBudget = highVram ? "Auto" : "2500";
        }
        else if (IsNvidiaGpu())
        {
            tierLabel = lowVram ? "NVIDIA (Low-VRAM Safe)" : "NVIDIA";
            consoleMode = highVram ? "series-x" : "series-s";
            hwRt = highVram;
            targetRes = ultraVram ? "3840x2160" : (highVram ? "2560x1440" : "1920x1080");
            streamBudget = highVram ? "Auto" : "2500";
        }
        else
        {
            tierLabel = lowVram ? "Low-VRAM Safe" : "Older GPU Safe";
            consoleMode = "series-s";
            hwRt = false;
            targetRes = "1920x1080";
            targetFsrMode = lowVram ? "balanced" : "quality";
            streamBudget = "2500";
        }

        fpsCap = "60";
        psoWait = "1";
        evenPacing = true;
        asyncCompile = true;
        holdAll = true;
        skipEmpty = true;
        bvhFences = "Auto";
        dynamicVram = "Auto";
        preloadThreads = lowCores ? "low" : "Auto";

        // Preserve user preferences: skipIntro, hdrEnabled, weather_fix, themeMode are NEVER touched.
        f10Values["resolution"] = targetRes;
        f10Values["upscaler"] = "fsr";
        f10Values["upscaler_mode"] = targetFsrMode;
        f10Values["taa"] = "0";
        f10Values["vrs_enabled"] = "on";
        f10Values["lod_scale"] = "1";
        f10Values["frame_generation"] = "off";
        f10Values["antilag2"] = "off";

        SaveLauncherConfig();
        SaveSettingsIni();
        if (activeTab == "Settings")
            ShowSettingsCategory(activeSettingsGroup);
        RefreshAll();

        string summary = "Applied " + tierLabel + " preset: "
            + (consoleMode == "series-x" ? "Series X" : "Series S")
            + ", 60 FPS, " + targetRes + " FSR " + (targetFsrMode == "balanced" ? "Balanced" : "Quality")
            + ", " + (hwRt ? "RT On" : "RT Off")
            + ", Auto VRAM Governor"
            + (lowCores ? ", Low Compile Threads (<=6 cores)." : ".");
        SetStatusText(lblPlayFeedback, summary, "OkGreen");
    }

    private void ResetAdvancedToRecommended()
    {
        bool lowVram = (detectedVramMb > 0 && detectedVramMb <= 10240);
        bool lowCores = (Environment.ProcessorCount <= 6);

        dynamicVram = "Auto";
        streamBudget = lowVram ? "2500" : "Auto";
        preloadThreads = lowCores ? "low" : "Auto";
        psoWait = "1";
        holdAll = true;
        asyncCompile = true;
        skipEmpty = true;
        bvhFences = "Auto";
        perfOverlay = false;
        dredEnabled = false;
        disableWatchdog = false;
        silentAdvisor = false;

        SaveLauncherConfig();
        if (activeTab == "Settings")
            ShowSettingsCategory(activeSettingsGroup);
        RefreshAll();
        SetStatusText(lblPlayFeedback, "Advanced engine tuning reset to hardware-aware recommended defaults.", "OkGreen");
    }

    // ==================== AUTO-DOWNLOAD MISSING DLLS ====================
    private void StartMissingDllDownload()
    {
        if (dllDownloadRunning) return;

        string binDir = System.IO.Path.Combine(baseDir, "bin");
        string d3dDir = System.IO.Path.Combine(binDir, "D3D12");
        string fsrDir = System.IO.Path.Combine(binDir, "fsr");
        string licDir = System.IO.Path.Combine(baseDir, "licenses");

        bool d3dOk;
        bool d3dMismatch;
        string d3dCheckLabel;
        string d3dVerTag;
        InspectAgilitySdk(out d3dOk, out d3dMismatch, out d3dCheckLabel, out d3dVerTag);

        bool needD3D = !d3dOk;
        bool needSdl = !File.Exists(System.IO.Path.Combine(binDir, "SDL3.dll"));
        bool needFsr = !File.Exists(System.IO.Path.Combine(fsrDir, "amd_fidelityfx_loader_dx12.dll")) ||
                       !File.Exists(System.IO.Path.Combine(fsrDir, "amd_fidelityfx_upscaler_dx12.dll")) ||
                       !File.Exists(System.IO.Path.Combine(fsrDir, "amd_fidelityfx_framegeneration_dx12.dll"));

        if (!needD3D && !needSdl && !needFsr)
        {
            SetStatusText(lblDllDownloadStatus, "All runtime DLLs (Agility SDK 1.620.2, SDL3, FidelityFX FSR) are verified and up to date.", "OkGreen");
            if (pbDllDownload != null) pbDllDownload.Visibility = Visibility.Collapsed;
            return;
        }

        dllDownloadRunning = true;
        if (btnDownloadDlls != null) btnDownloadDlls.IsEnabled = false;
        if (pbDllDownload != null)
        {
            pbDllDownload.Value = 0;
            pbDllDownload.Visibility = Visibility.Visible;
        }
        SetStatusText(lblDllDownloadStatus, "Preparing downloads...", "WarnAmber");

        ThreadPool.QueueUserWorkItem(delegate
        {
            string tempWork = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SanAmdDlls_" + Guid.NewGuid().ToString("N"));
            try
            {
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | (SecurityProtocolType)3072;
                Directory.CreateDirectory(tempWork);
                Directory.CreateDirectory(binDir);
                Directory.CreateDirectory(d3dDir);
                Directory.CreateDirectory(fsrDir);
                Directory.CreateDirectory(licDir);

                List<string> installed = new List<string>();
                int totalTasks = (needD3D ? 1 : 0) + (needSdl ? 1 : 0) + (needFsr ? 1 : 0);
                int doneTasks = 0;

                if (needD3D)
                {
                    int idx = doneTasks;
                    ReportDllProgress("Downloading DirectX 12 Agility SDK 1.620.2...", (idx * 100) / totalTasks);
                    string d3dZip = System.IO.Path.Combine(tempWork, "d3d12.zip");
                    string d3dExt = System.IO.Path.Combine(tempWork, "d3d12");
                    DownloadFileWithProgress("https://www.nuget.org/api/v2/package/Microsoft.Direct3D.D3D12/1.620.2", d3dZip,
                        delegate(int pct) { ReportDllProgress("Downloading DirectX 12 Agility SDK... " + pct + "%", ((idx * 100) + pct) / totalTasks); });

                    ReportDllProgress("Extracting DirectX 12 Agility SDK...", ((idx * 100) + 95) / totalTasks);
                    ZipFile.ExtractToDirectory(d3dZip, d3dExt);
                    CopyRequiredFile(System.IO.Path.Combine(d3dExt, "build", "native", "bin", "x64", "D3D12Core.dll"), System.IO.Path.Combine(d3dDir, "D3D12Core.dll"));
                    CopyRequiredFile(System.IO.Path.Combine(d3dExt, "build", "native", "bin", "x64", "d3d12SDKLayers.dll"), System.IO.Path.Combine(d3dDir, "d3d12SDKLayers.dll"));
                    InvalidateAgilitySdkCache();
                    string d3dLic = System.IO.Path.Combine(d3dExt, "LICENSE.txt");
                    if (File.Exists(d3dLic))
                    {
                        File.Copy(d3dLic, System.IO.Path.Combine(d3dDir, "microsoft-d3d12-license.txt"), true);
                        File.Copy(d3dLic, System.IO.Path.Combine(licDir, "microsoft-d3d12-license.txt"), true);
                    }
                    bool verifiedOk, verifiedMismatch;
                    string verifiedLabel, verifiedTag;
                    InspectAgilitySdk(out verifiedOk, out verifiedMismatch, out verifiedLabel, out verifiedTag);
                    if (!verifiedOk)
                        throw new Exception("Agility SDK verification failed after extraction: " + verifiedLabel);
                    installed.Add("D3D12 Agility SDK 1.620.2");
                    doneTasks++;
                }

                if (needSdl)
                {
                    int idx = doneTasks;
                    ReportDllProgress("Querying official SDL3 release...", (idx * 100) / totalTasks);
                    string sdlUrl = FindLatestGitHubAsset("https://api.github.com/repos/libsdl-org/SDL/releases?per_page=15", @"^release-3\.", @"^SDL3-.*-win32-x64\.zip$");
                    if (string.IsNullOrEmpty(sdlUrl))
                        throw new Exception("Could not locate an official SDL3 win32-x64 release package.");

                    string sdlZip = System.IO.Path.Combine(tempWork, "sdl3.zip");
                    string sdlExt = System.IO.Path.Combine(tempWork, "sdl3");
                    DownloadFileWithProgress(sdlUrl, sdlZip,
                        delegate(int pct) { ReportDllProgress("Downloading SDL3... " + pct + "%", ((idx * 100) + pct) / totalTasks); });

                    ReportDllProgress("Extracting SDL3...", ((idx * 100) + 95) / totalTasks);
                    ZipFile.ExtractToDirectory(sdlZip, sdlExt);
                    string sdlDll = FindFileRecursive(sdlExt, "SDL3.dll", false);
                    if (string.IsNullOrEmpty(sdlDll))
                        throw new Exception("SDL3.dll was not found inside the downloaded archive.");
                    File.Copy(sdlDll, System.IO.Path.Combine(binDir, "SDL3.dll"), true);
                    string sdlLic = FindFileRecursive(sdlExt, "LICENSE.txt", false);
                    if (!string.IsNullOrEmpty(sdlLic))
                        File.Copy(sdlLic, System.IO.Path.Combine(licDir, "SDL3-LICENSE.txt"), true);

                    installed.Add("SDL3");
                    doneTasks++;
                }

                if (needFsr)
                {
                    int idx = doneTasks;
                    ReportDllProgress("Querying official AMD FidelityFX SDK release...", (idx * 100) / totalTasks);
                    string ffxExt = System.IO.Path.Combine(tempWork, "ffx");
                    Directory.CreateDirectory(ffxExt);

                    List<string> missingFsr = new List<string>();
                    if (!File.Exists(System.IO.Path.Combine(fsrDir, "amd_fidelityfx_loader_dx12.dll")))
                        missingFsr.Add("amd_fidelityfx_loader_dx12.dll");
                    if (!File.Exists(System.IO.Path.Combine(fsrDir, "amd_fidelityfx_upscaler_dx12.dll")))
                        missingFsr.Add("amd_fidelityfx_upscaler_dx12.dll");
                    if (!File.Exists(System.IO.Path.Combine(fsrDir, "amd_fidelityfx_framegeneration_dx12.dll")))
                        missingFsr.Add("amd_fidelityfx_framegeneration_dx12.dll");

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
                            for (int m = 0; m < missingFsr.Count; m++)
                            {
                                string dllName = missingFsr[m];
                                int fileIdx = m;
                                int fileCount = missingFsr.Count;
                                string dstTemp = System.IO.Path.Combine(ffxExt, dllName);
                                DownloadFileWithProgress(rawBase + "/signedbin/" + dllName, dstTemp,
                                    delegate(int pct)
                                    {
                                        int stepPct = ((fileIdx * 100) + pct) / fileCount;
                                        ReportDllProgress("Downloading AMD FSR (" + dllName + ")... " + pct + "%", ((idx * 100) + stepPct) / totalTasks);
                                    });
                            }
                            string dstLicMd = System.IO.Path.Combine(ffxExt, "license.md");
                            try
                            {
                                DownloadFileWithProgress(rawBase + "/docs/license.md", dstLicMd, delegate(int pct) { });
                                if (File.Exists(dstLicMd))
                                    File.Copy(dstLicMd, System.IO.Path.Combine(licDir, "FidelityFX-LICENSE.md"), true);
                            }
                            catch { }
                            for (int m = 0; m < missingFsr.Count; m++)
                                CopyRequiredFile(System.IO.Path.Combine(ffxExt, missingFsr[m]), System.IO.Path.Combine(fsrDir, missingFsr[m]));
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

                        for (int u = 0; u < ffxUrls.Count; u++)
                        {
                            string ffxZip = System.IO.Path.Combine(tempWork, "ffx_" + u + ".zip");
                            string partExt = System.IO.Path.Combine(ffxExt, "part_" + u);
                            DownloadFileWithProgress(ffxUrls[u], ffxZip,
                                delegate(int pct) { ReportDllProgress("Downloading AMD FidelityFX SDK... " + pct + "%", ((idx * 100) + pct) / totalTasks); });
                            ReportDllProgress("Extracting AMD FidelityFX SDK...", ((idx * 100) + 95) / totalTasks);
                            ZipFile.ExtractToDirectory(ffxZip, partExt);
                            if (!string.IsNullOrEmpty(FindFileRecursive(partExt, "amd_fidelityfx_loader_dx12.dll", true)))
                                break;
                        }

                        for (int d = 0; d < missingFsr.Count; d++)
                        {
                            string found = FindFileRecursive(ffxExt, missingFsr[d], true);
                            if (string.IsNullOrEmpty(found))
                                found = FindFileRecursive(ffxExt, missingFsr[d], false);
                            if (string.IsNullOrEmpty(found))
                                throw new Exception("Downloaded FidelityFX package did not contain " + missingFsr[d]);
                            File.Copy(found, System.IO.Path.Combine(fsrDir, missingFsr[d]), true);
                        }
                        string ffxLic = FindFileRecursive(ffxExt, "license.md", false) ?? FindFileRecursive(ffxExt, "LICENSE.txt", false) ?? FindFileRecursive(ffxExt, "LICENSE", false);
                        if (!string.IsNullOrEmpty(ffxLic))
                        {
                            string licDst = ffxLic.EndsWith(".md", StringComparison.OrdinalIgnoreCase) ? "FidelityFX-LICENSE.md" : "FidelityFX-LICENSE.txt";
                            File.Copy(ffxLic, System.IO.Path.Combine(licDir, licDst), true);
                        }
                    }

                    installed.Add("AMD FidelityFX FSR");
                    doneTasks++;
                }

                Dispatcher.BeginInvoke(new Action(delegate
                {
                    dllDownloadRunning = false;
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
        File.Copy(src, dst, true);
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
            "foreach ($dir in @('bin', 'shaders', 'locales')) {",
            "  $s = Join-Path $src $dir",
            "  if (Test-Path -LiteralPath $s) {",
            "    $d = Join-Path $dst $dir",
            "    New-Item -ItemType Directory -Force -Path $d | Out-Null",
            "    $sPrefix = $s.TrimEnd('\\') + '\\'",
            "    Get-ChildItem -LiteralPath $s -Recurse -File | ForEach-Object {",
            "      $rel = $_.FullName.Substring($sPrefix.Length)",
            "      $destFile = Join-Path $d $rel",
            "      $destParent = Split-Path -Parent $destFile",
            "      if (-not (Test-Path -LiteralPath $destParent)) { New-Item -ItemType Directory -Force -Path $destParent | Out-Null }",
            "      Copy-WithRetry -From $_.FullName -To $destFile | Out-Null",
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
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not prepare warmup folders:\n" + ex.Message, "Warmup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        // Count baseline cached blobs & listed target from created-pipelines.bin (fallback ~60,000 initial menu batch)
        string blobsDir = System.IO.Path.Combine(cacheDir, "pipelines", "blobs");
        long initialBlobs = CountFilesQuick(blobsDir);
        long listedTarget = EstimateListedPipelinesCount(System.IO.Path.Combine(cacheDir, "pipelines", "created-pipelines.bin"));
        if (listedTarget < 1000) listedTarget = 60000;
        if (initialBlobs > listedTarget) listedTarget = initialBlobs;

        string args = "run --execute \"" + gameExe + "\" --console " + consoleMode;
        if (streamBudget != "Auto") args += " --stream-budget " + streamBudget;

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
        psi.CreateNoWindow = false;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;

        psi.EnvironmentVariables["LARP_PIPELINE_HOLD"] = "all";
        if (preloadThreads != "Auto")
            psi.EnvironmentVariables["LARP_PRELOAD_THREADS"] = preloadThreads;
        psi.EnvironmentVariables["LARP_COMPILE_ASYNC"] = asyncCompile ? "1" : "0";
        psi.EnvironmentVariables["LARP_SKIP_EMPTY_LISTS"] = skipEmpty ? "1" : "0";
        psi.EnvironmentVariables["LARP_EVEN_PACING"] = evenPacing ? "1" : "0";
        psi.EnvironmentVariables["LARP_DISPLAY_MODE"] = "windowed";
        psi.EnvironmentVariables["LARP_HW_RT"] = hwRt ? "1" : "0";
        if (bvhFences == "Auto") psi.EnvironmentVariables.Remove("LARP_BVH_FENCES");
        else psi.EnvironmentVariables["LARP_BVH_FENCES"] = bvhFences;
        if (dredEnabled) psi.EnvironmentVariables["LARP_D3D12_DRED"] = "1";
        else psi.EnvironmentVariables.Remove("LARP_D3D12_DRED");
        if (disableWatchdog) psi.EnvironmentVariables["LARP_TITLE_WATCHDOG"] = "0";
        else psi.EnvironmentVariables.Remove("LARP_TITLE_WATCHDOG");
        ApplyAmdGpuGuardrails(psi);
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
            AppendWarmupLog("Starting shader & pipeline warmup (LARP_PIPELINE_HOLD=all, threads=" + preloadThreads + ")...");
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
        if (!Directory.Exists(dir)) return 0;
        long count = 0;
        try
        {
            DirectoryInfo di = new DirectoryInfo(dir);
            foreach (FileInfo f in di.EnumerateFiles("*", SearchOption.AllDirectories))
                count++;
        }
        catch { }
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
    private void LaunchGame()
    {
        if (updateInstallRunning)
        {
            SetStatusText(lblPlayFeedback, "An update is currently being installed. Please wait until it finishes.", "WarnAmber");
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
        }
        catch (Exception ex)
        {
            MessageBox.Show("Could not prepare runtime folders:\n" + ex.Message, "Launch Preparation Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        string args = "run --execute \"" + gameExe + "\" --console " + consoleMode;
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

        if (string.Equals(GetF10Value("upscaler_mode"), "ultra quality", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables["LARP_UPSCALER_SCALE"] = "0.7692";
        else
            psi.EnvironmentVariables.Remove("LARP_UPSCALER_SCALE");

        psi.EnvironmentVariables["LARP_HW_RT"] = hwRt ? "1" : "0";
        if (string.IsNullOrEmpty(selectedAdapter) || string.Equals(selectedAdapter, "Auto", StringComparison.OrdinalIgnoreCase))
            psi.EnvironmentVariables.Remove("LARP_ADAPTER");
        else
            psi.EnvironmentVariables["LARP_ADAPTER"] = selectedAdapter;
        psi.EnvironmentVariables["LARP_DISPLAY_MODE"] = displayMode;
        ApplyAmdGpuGuardrails(psi);
        psi.EnvironmentVariables["LARP_PROMPTS"] = promptStyle;
        psi.EnvironmentVariables["LARP_CONTROLS"] = controlsMode;
        psi.EnvironmentVariables["LARP_HDR"] = hdrEnabled ? "1" : "0";
        psi.EnvironmentVariables["LARP_EVEN_PACING"] = evenPacing ? "1" : "0";
        psi.EnvironmentVariables["LARP_COMPILE_ASYNC"] = asyncCompile ? "1" : "0";
        psi.EnvironmentVariables["LARP_SKIP_EMPTY_LISTS"] = skipEmpty ? "1" : "0";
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

        if (psoWait == "0") psi.EnvironmentVariables.Remove("LARP_PIPELINE_WAIT_MS");
        else psi.EnvironmentVariables["LARP_PIPELINE_WAIT_MS"] = psoWait;

        if (bvhFences == "Auto") psi.EnvironmentVariables.Remove("LARP_BVH_FENCES");
        else psi.EnvironmentVariables["LARP_BVH_FENCES"] = bvhFences;

        if (dredEnabled) psi.EnvironmentVariables["LARP_D3D12_DRED"] = "1";
        else psi.EnvironmentVariables.Remove("LARP_D3D12_DRED");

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
        try
        {
            logWriter = new StreamWriter(new FileStream(playLogPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false));
            logWriter.AutoFlush = true;
            logStreamsDone = new ManualResetEvent(false);
            object logLock = new object();
            int openStreams = 2;
            bool logClosed = false;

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
                try { proc.Dispose(); } catch { }
                if (exitCode != 0 && !windowClosing)
                {
                    try
                    {
                        Dispatcher.BeginInvoke(new Action(delegate
                        {
                            if (!windowClosing)
                            {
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
                    try { if (logWriter != null) logWriter.Dispose(); } catch { }
                    try { logStreamsDone.Set(); } catch { }
                }
                MessageBox.Show("Windows did not start larp.exe.", "Launch Error", MessageBoxButton.OK, MessageBoxImage.Error);
                return;
            }
            proc.BeginOutputReadLine();
            proc.BeginErrorReadLine();
            SetStatusText(lblPlayFeedback, "Game launched (" + consoleMode + "). First boot compiles pipelines once.", "OkGreen");
        }
        catch (Exception ex)
        {
            try { if (logWriter != null) logWriter.Dispose(); } catch { }
            try { if (logStreamsDone != null) logStreamsDone.Set(); } catch { }
            MessageBox.Show("Failed to launch larp.exe:\n" + ex.Message, "Launch Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private string ComputeLarpCacheStamp()
    {
        string larpExe = System.IO.Path.Combine(baseDir, "bin", "larp.exe");
        string ver = GetCurrentAppVersion();
        bool d3dOk, d3dMismatch;
        string d3dLabel, d3dTag;
        InspectAgilitySdk(out d3dOk, out d3dMismatch, out d3dLabel, out d3dTag);
        try
        {
            if (File.Exists(larpExe))
            {
                FileInfo fi = new FileInfo(larpExe);
                string hashHex = "";
                using (FileStream fs = File.OpenRead(larpExe))
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(fs);
                    StringBuilder sb = new StringBuilder(16);
                    for (int i = 0; i < Math.Min(8, h.Length); i++)
                        sb.Append(h[i].ToString("x2", CultureInfo.InvariantCulture));
                    hashHex = sb.ToString();
                }
                return "ver=" + ver + ";len=" + fi.Length.ToString(CultureInfo.InvariantCulture) + ";sha=" + hashHex + ";d3d=" + d3dTag;
            }
        }
        catch { }
        return "ver=" + ver + ";d3d=" + d3dTag;
    }

    private void ClearShaderAndPipelineCachesOnly()
    {
        string cacheDir = System.IO.Path.Combine(baseDir, "cache");
        string shadersDir = System.IO.Path.Combine(cacheDir, "shaders");
        string pipelinesDir = System.IO.Path.Combine(cacheDir, "pipelines");
        ForceDeleteDirectory(shadersDir);
        ForceDeleteDirectory(pipelinesDir);
        Directory.CreateDirectory(cacheDir);
        cachedCacheMb = null;
        TriggerCacheSizeScan();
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
        consoleMode = "series-s";
        hwRt = false;
        streamBudget = "2500";
        dynamicVram = (detectedVramMb > 0 && detectedVramMb <= 10752) ? "On" : "Auto";
        SaveLauncherConfig();
        RefreshAll();
        if (activeTab == "Settings")
            ShowSettingsCategory(activeSettingsGroup);
        SetStatusText(lblPlayFeedback, "Applied safe low-VRAM profile: Series S, RT Off, 2500 MB stream budget.", "OkGreen");
    }

    private bool CheckHardwareGuardrail()
    {
        if (hardwareGuardrailWarned) return true;
        bool lowVram = (detectedVramMb > 0 && detectedVramMb <= 12288);
        bool lowRam = (detectedRamMb > 0 && detectedRamMb <= 16896);
        if (!lowVram && !lowRam) return true;
        if (!(consoleMode == "series-x" && hwRt)) return true;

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

    private void AutoValidateOrLocateGameExe()
    {
        if (!string.IsNullOrEmpty(gameExe) && File.Exists(gameExe))
        {
            if (string.IsNullOrEmpty(gameDir))
                gameDir = System.IO.Path.GetDirectoryName(gameExe);
            return;
        }
        if (!string.IsNullOrEmpty(gameDir) && Directory.Exists(gameDir))
        {
            string found = FindExeRecursive(gameDir, 3);
            if (!string.IsNullOrEmpty(found))
            {
                gameExe = found;
                gameDir = System.IO.Path.GetDirectoryName(found);
                return;
            }
        }
        string[] commonDirs = new string[]
        {
            baseDir,
            System.IO.Path.Combine(baseDir, "game"),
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
                gameExe = hit;
                gameDir = System.IO.Path.GetDirectoryName(hit);
                SaveLauncherConfig();
                return;
            }
        }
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
    private bool BackupSaves(bool showFeedback)
    {
        string src = System.IO.Path.Combine(baseDir, "data", "7952987A");
        string srcSaves = System.IO.Path.Combine(src, "saves");
        string srcStorage = System.IO.Path.Combine(src, "storage");
        if (!Directory.Exists(srcSaves) && !Directory.Exists(srcStorage))
        {
            if (showFeedback) SetStatusText(lblSaveFeedback, "No local saves or storage found to back up yet.", "WarnAmber");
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
            if (showFeedback)
                SetStatusText(lblSaveFeedback, "Backup created: data\\backups\\" + System.IO.Path.GetFileName(dst), "OkGreen");
            RefreshAll();
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show("Backup failed:\n" + ex.Message, "Backup Error", MessageBoxButton.OK, MessageBoxImage.Error);
            return false;
        }
    }

    private void RestoreLatestBackup()
    {
        string bkRoot = System.IO.Path.Combine(baseDir, "data", "backups");
        if (!Directory.Exists(bkRoot))
        {
            SetStatusText(lblSaveFeedback, "No backups found in data\\backups.", "WarnAmber");
            return;
        }
        string[] dirs = Directory.GetDirectories(bkRoot);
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
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string ownRoot = NormalizeDirPath(System.IO.Path.Combine(baseDir, "data", "7952987A"));
        List<string> candidates = new List<string>();

        try
        {
            if (Directory.Exists(local))
            {
                foreach (string appDir in Directory.GetDirectories(local))
                {
                    candidates.Add(System.IO.Path.Combine(appDir, "data", "7952987A"));
                    candidates.Add(System.IO.Path.Combine(appDir, "7952987A"));
                }
            }
            string[] extraRoots = new string[] { @"C:\Games", @"D:\Games", @"E:\Games", System.IO.Path.GetDirectoryName(NormalizeDirPath(baseDir)) };
            for (int r = 0; r < extraRoots.Length; r++)
            {
                string root = extraRoots[r];
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;
                foreach (string gDir in Directory.GetDirectories(root))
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

        if (best == null)
        {
            MessageBox.Show("No external 7952987A save folders were detected in standard local paths.\nUse 'Import Save Folder Manually' to browse to any folder.",
                "Auto-Detect Global Saves", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (MessageBox.Show("Import saves and storage from:\n" + best + "\n\nExisting San AMD-Enhanced saves will be backed up first (incompatible settings.ini is skipped).",
            "Confirm Import", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
            ImportFromResolvedRoot(best, true);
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
            string[] topFiles = Directory.Exists(cur) ? Directory.GetFiles(cur) : new string[0];
            if (Directory.Exists(nested) && topFiles.Length == 0 && HasAnyFile(nested))
                cur = nested;
            else
                break;
        }
        return cur;
    }

    private void ImportFromResolvedRoot(string sourceRoot, bool safetyBackup)
    {
        try
        {
            string dst = System.IO.Path.Combine(baseDir, "data", "7952987A");
            string dstSaves = System.IO.Path.Combine(dst, "saves");
            string dstStorage = System.IO.Path.Combine(dst, "storage");
            if (safetyBackup && (Directory.Exists(dstSaves) || Directory.Exists(dstStorage)))
            {
                if (!BackupSaves(false))
                {
                    MessageBox.Show("Import cancelled because the pre-import safety backup could not be created.", "Backup Required", MessageBoxButton.OK, MessageBoxImage.Error);
                    return;
                }
            }
            Directory.CreateDirectory(dst);

            string srcSaves = System.IO.Path.Combine(sourceRoot, "saves");
            string srcStorage = System.IO.Path.Combine(sourceRoot, "storage");
            if (!Directory.Exists(srcSaves) && !Directory.Exists(srcStorage))
            {
                MessageBox.Show("Source has neither saves\\ nor storage\\:\n" + sourceRoot, "Nothing to Import", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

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

            SetStatusText(lblSaveFeedback, "Safely imported saves + storage from " + sourceRoot + " (settings.ini untouched).", "OkGreen");
            RefreshAll();
        }
        catch (Exception ex)
        {
            MessageBox.Show("Import failed:\n" + ex.Message, "Import Error", MessageBoxButton.OK, MessageBoxImage.Error);
        }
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

    private void AnalyzeCrashLogs(int exitCode, out string summary, out string fixLabel, out Action fixAction, out string logExcerpt, out string rawLogPath)
    {
        string dataSaveDir = System.IO.Path.Combine(baseDir, "data", "7952987A");
        string crashesLog = System.IO.Path.Combine(dataSaveDir, "crashes.log");
        string stallsLog = System.IO.Path.Combine(baseDir, "data", "stalls.log");
        string logsPlayLog = System.IO.Path.Combine(baseDir, "logs", "play.log");
        string rootPlayLog = System.IO.Path.Combine(baseDir, "play.log");
        string binPlayLog = System.IO.Path.Combine(baseDir, "bin", "play.log");
        string activePlayLog = File.Exists(logsPlayLog) ? logsPlayLog : (File.Exists(rootPlayLog) ? rootPlayLog : binPlayLog);

        string crashTail = ReadTailText(crashesLog, 140);
        string stallTail = ReadTailText(stallsLog, 60);
        string playTail = ReadTailText(activePlayLog, 120);

        rawLogPath = File.Exists(crashesLog) ? crashesLog : (File.Exists(stallsLog) ? stallsLog : (File.Exists(activePlayLog) ? activePlayLog : dataSaveDir));

        StringBuilder excerpt = new StringBuilder();
        if (!string.IsNullOrEmpty(crashTail))
        {
            excerpt.AppendLine("=== crashes.log (tail) ===");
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

        string combined = (crashTail + "\n" + stallTail + "\n" + playTail + "\n" +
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
                ClearShaderAndPipelineCachesOnly();
                File.WriteAllText(System.IO.Path.Combine(baseDir, "cache", "build_version.txt"), ComputeLarpCacheStamp(), new UTF8Encoding(false));
                MessageBox.Show("Cleared compiled shader and pipeline caches safely. Also disable third-party overlays before relaunching.", "Cache Cleared", MessageBoxButton.OK, MessageBoxImage.Information);
            };
        }
        else if (combined.Contains("amdxc64") || combined.Contains("c0000005") || combined.Contains("-1073741819") || combined.Contains("access_violation") || combined.Contains("blob refused") || combined.Contains("damaged blob"))
        {
            summary = "Access Violation / Stale Shader or Pipeline Cache (0xC0000005).\nIncompatible DXIL shaders or driver PSO blobs after a runtime or GPU driver update can crash amdxc64.dll during world entry. Clearing compiled shaders & PSO blobs preserves your saves and DirectStorage cache.";
            fixLabel = "Clear Shader & Pipeline Cache";
            fixAction = delegate
            {
                ClearShaderAndPipelineCachesOnly();
                File.WriteAllText(System.IO.Path.Combine(baseDir, "cache", "build_version.txt"), ComputeLarpCacheStamp(), new UTF8Encoding(false));
                MessageBox.Show("Cleared compiled shader and pipeline caches safely. Your saves and DirectStorage cache were kept.", "Cache Cleared", MessageBoxButton.OK, MessageBoxImage.Information);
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

    private void ClearCache()
    {
        string cacheDir = System.IO.Path.Combine(baseDir, "cache");
        if (!Directory.Exists(cacheDir) || !HasAnyFile(cacheDir))
        {
            cachedCacheMb = 0;
            UpdateCacheLabels();
            SetStatusText(lblSetupFeedback, "Shader cache is already empty.", "FgMuted");
            return;
        }
        if (MessageBox.Show("Delete shader & pipeline cache? Next launch will rebuild it once.", "Clear Cache",
            MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes)
        {
            try
            {
                Directory.Delete(cacheDir, true);
                Directory.CreateDirectory(cacheDir);
                cachedCacheMb = 0;
                UpdateCacheLabels();
                SetStatusText(lblSetupFeedback, "Shader & pipeline cache cleared.", "OkGreen");
            }
            catch (Exception ex)
            {
                MessageBox.Show("Close the game before clearing cache:\n" + ex.Message, "Clear Cache Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
        }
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
    private static readonly string[] ControlBindingKeys = new string[]
    {
        "move_up", "moveup", "move_down", "movedown", "move_left", "moveleft", "move_right", "moveright",
        "sprint", "confirm", "jump", "reload", "cancel", "enter_vehicle", "interact", "weapon_wheel",
        "cover", "crouch", "look_behind", "focus", "view", "back", "select", "menu", "start", "pause", "map", "handbrake",
        "lt", "aim_key", "rt", "shoot_key", "dpad_up", "dpadup", "dpad_down", "dpaddown", "dpad_left", "dpadleft",
        "dpad_right", "dpadright", "right_stick_up", "rightstickup", "right_stick_down", "rightstickdown",
        "right_stick_left", "rightstickleft", "right_stick_right", "rightstickright",
        "right_stick_mouse", "rightstickmouse", "walk", "horn", "radio_wheel", "headlights", "left_stick_drag", "right_stick_drag",
        "flight_throttle_up", "flightthrottleup", "flight_throttle_down", "flightthrottledown",
        "flight_yaw_left", "flightyawleft", "flight_yaw_right", "flightyawright",
        "flight_pitch_down", "flightpitchdown", "flight_pitch_up", "flightpitchup",
        "flight_roll_left", "flightrollleft", "flight_roll_right", "flightrollright",
        "flight_fire", "flightfire", "flight_gear", "flightgear",
        "a", "x", "b", "y", "lb", "rb", "ls", "rs"
    };

    private sealed class KeyboardBindingRow
    {
        public readonly string IniKey;
        public readonly string Title;
        public readonly string Subtitle;
        public readonly string ClassicDefault;
        public readonly string ModernDefault;

        public KeyboardBindingRow(string iniKey, string title, string subtitle, string classicDefault, string modernDefault)
        {
            IniKey = iniKey;
            Title = title;
            Subtitle = subtitle;
            ClassicDefault = classicDefault;
            ModernDefault = modernDefault;
        }
    }

    private static readonly KeyboardBindingRow[] KeyboardBindingRows = new KeyboardBindingRow[]
    {
        new KeyboardBindingRow("move_up", "Move forward", "Left stick forward; gas at the wheel with keyboard driving.", "W", "W"),
        new KeyboardBindingRow("move_down", "Move backward", "Left stick back; brake / reverse at the wheel.", "S", "S"),
        new KeyboardBindingRow("move_left", "Move / steer left", "Left stick left.", "A", "A"),
        new KeyboardBindingRow("move_right", "Move / steer right", "Left stick right.", "D", "D"),
        new KeyboardBindingRow("crouch", "Sprint / horn", "Presses L3. Classic PC default: Shift.", "SHIFT", "CTRL"),
        new KeyboardBindingRow("sprint", "Jump / confirm / handbrake", "Presses A. Classic PC default: Space.", "SPACE", "SHIFT"),
        new KeyboardBindingRow("jump", "Melee / contextual action", "Presses X. Classic PC default: keyboard B.", "B", "SPACE"),
        new KeyboardBindingRow("reload", "Reload / crouch / back", "Presses B. Classic PC default: Ctrl.", "CTRL", "R"),
        new KeyboardBindingRow("enter_vehicle", "Interact / enter vehicle", "Presses Y. Classic PC default: F or E.", "F, E", "F"),
        new KeyboardBindingRow("interact", "Context interact", "Presses D-pad Right. Classic PC leaves this unbound because F/E use Y.", "none", "E"),
        new KeyboardBindingRow("weapon_wheel", "Weapon / loadout wheel", "Presses LB.", "TAB", "TAB"),
        new KeyboardBindingRow("cover", "Cover / next wheel panel", "Presses RB. Classic PC default: Q or middle mouse.", "Q, MOUSE3", "Q"),
        new KeyboardBindingRow("look_behind", "Look behind", "Presses right stick click.", "C", "C"),
        new KeyboardBindingRow("focus", "Focus / special", "Presses L3 + R3 together.", "CAPSLOCK", "CAPSLOCK"),
        new KeyboardBindingRow("confirm", "Menu confirm", "Presses A in menus.", "ENTER", "ENTER"),
        new KeyboardBindingRow("cancel", "Menu back / cancel", "Presses B in menus.", "BACKSPACE", "BACKSPACE"),
        new KeyboardBindingRow("right_stick_mouse", "Mouse-to-right-stick hold", "Hold to steer the right stick directly with the mouse in minigames.", "ALT", "ALT"),
        new KeyboardBindingRow("right_stick_up", "Right stick up", "Keyboard camera fallback while the mouse is idle.", "I", "I"),
        new KeyboardBindingRow("right_stick_down", "Right stick down", "Keyboard camera fallback while the mouse is idle.", "K", "K"),
        new KeyboardBindingRow("right_stick_left", "Right stick left", "Keyboard camera fallback while the mouse is idle.", "J", "J"),
        new KeyboardBindingRow("right_stick_right", "Right stick right", "Keyboard camera fallback while the mouse is idle.", "L", "L"),
        new KeyboardBindingRow("left_stick_drag", "Puzzle drag: left stick", "Hold and move the mouse for left-stick puzzles. Classic PC default: Mouse4.", "MOUSE4", "none"),
        new KeyboardBindingRow("right_stick_drag", "Puzzle drag: right stick", "Hold and move the mouse for right-stick puzzles. Classic PC default: R or Mouse5.", "R, MOUSE5", "none"),
        new KeyboardBindingRow("view", "Camera / view", "Presses Back/View.", "V, M", "V"),
        new KeyboardBindingRow("menu", "Pause menu", "Presses Start/Menu.", "ESC", "ESC"),
        new KeyboardBindingRow("pause", "Pause menu (alternate)", "Also presses Start/Menu.", "P", "P"),
        new KeyboardBindingRow("map", "Map key", "Classic PC leaves this unbound because M cycles camera view.", "none", "M"),
        new KeyboardBindingRow("handbrake", "Vehicle handbrake", "Presses A while driving.", "SPACE", "SPACE"),
        new KeyboardBindingRow("aim_key", "Aim keyboard fallback", "Presses LT. RMB also aims while not rebound to a mouse button.", "Z", "Z"),
        new KeyboardBindingRow("shoot_key", "Shoot keyboard fallback", "Presses RT. LMB also shoots while not rebound to a mouse button.", "X", "X"),
        new KeyboardBindingRow("walk", "Walk slowly (hold)", "Classic PC default: G.", "G", "none"),
        new KeyboardBindingRow("horn", "Vehicle horn", "Presses L3 at the wheel only. Classic PC default: G.", "G", "none"),
        new KeyboardBindingRow("radio_wheel", "Radio / vehicle menu", "Presses D-pad Left at the wheel only. Classic PC default: Q.", "Q", "none"),
        new KeyboardBindingRow("headlights", "Vehicle headlights", "Presses X at the wheel only. Classic PC default: H.", "H", "none"),
        new KeyboardBindingRow("dpad_up", "Phone / D-pad Up", "Classic PC default: Up arrow or T.", "UP, T", "UP"),
        new KeyboardBindingRow("dpad_down", "D-pad Down", "Character switch / menu down.", "DOWN", "DOWN"),
        new KeyboardBindingRow("dpad_left", "D-pad Left", "Menu left.", "LEFT", "LEFT"),
        new KeyboardBindingRow("dpad_right", "D-pad Right", "Menu right.", "RIGHT", "RIGHT"),
        new KeyboardBindingRow("flight_throttle_up", "Aircraft throttle / climb", "Pilot seat only. Classic PC default: W or Num+.", "W, NUMADD", "none"),
        new KeyboardBindingRow("flight_throttle_down", "Aircraft brake / descend", "Pilot seat only. Classic PC default: S or Num-.", "S, NUMSUBTRACT", "none"),
        new KeyboardBindingRow("flight_yaw_left", "Aircraft yaw left", "Pilot seat only. Classic PC default: A or Num7.", "A, NUM7", "none"),
        new KeyboardBindingRow("flight_yaw_right", "Aircraft yaw right", "Pilot seat only. Classic PC default: D or Num9.", "D, NUM9", "none"),
        new KeyboardBindingRow("flight_pitch_down", "Aircraft nose down", "Pilot seat only. Classic PC default: Num8 or I.", "NUM8, I", "none"),
        new KeyboardBindingRow("flight_pitch_up", "Aircraft nose up", "Pilot seat only. Classic PC default: Num5 or K.", "NUM5, K", "none"),
        new KeyboardBindingRow("flight_roll_left", "Aircraft roll left", "Pilot seat only. Classic PC default: Num4 or J.", "NUM4, J", "none"),
        new KeyboardBindingRow("flight_roll_right", "Aircraft roll right", "Pilot seat only. Classic PC default: Num6 or L.", "NUM6, L", "none"),
        new KeyboardBindingRow("flight_fire", "Aircraft fire", "Pilot seat only. Classic PC default: Space or Num0.", "SPACE, NUM0", "none"),
        new KeyboardBindingRow("flight_gear", "Aircraft landing gear", "Pilot seat only. Classic PC default: G.", "G", "none")
    };

    private static string KeyChoiceDisplay(string raw)
    {
        if (string.Equals(raw, "none", StringComparison.OrdinalIgnoreCase)) return "Unbound";
        string[] parts = raw.Split(',');
        for (int i = 0; i < parts.Length; i++)
        {
            string p = parts[i].Trim().ToUpperInvariant();
            switch (p)
            {
                case "SPACE": parts[i] = "Space"; break;
                case "SHIFT": parts[i] = "Shift"; break;
                case "CTRL": parts[i] = "Ctrl"; break;
                case "ALT": parts[i] = "Alt"; break;
                case "TAB": parts[i] = "Tab"; break;
                case "ENTER": parts[i] = "Enter"; break;
                case "ESC": parts[i] = "Esc"; break;
                case "BACKSPACE": parts[i] = "Backspace"; break;
                case "CAPSLOCK": parts[i] = "Caps Lock"; break;
                case "UP": parts[i] = "Up Arrow"; break;
                case "DOWN": parts[i] = "Down Arrow"; break;
                case "LEFT": parts[i] = "Left Arrow"; break;
                case "RIGHT": parts[i] = "Right Arrow"; break;
                case "MOUSE1": parts[i] = "Left Mouse Button"; break;
                case "MOUSE2": parts[i] = "Right Mouse Button"; break;
                case "MOUSE3": parts[i] = "Middle Mouse Button"; break;
                case "MOUSE4": parts[i] = "Mouse Button 4"; break;
                case "MOUSE5": parts[i] = "Mouse Button 5"; break;
                case "NUMADD": parts[i] = "Numpad +"; break;
                case "NUMSUBTRACT": parts[i] = "Numpad -"; break;
                case "NUMDECIMAL": parts[i] = "Numpad ."; break;
                case "NUMMULTIPLY": parts[i] = "Numpad *"; break;
                case "NUMDIVIDE": parts[i] = "Numpad /"; break;
                default:
                    if (p.StartsWith("NUM", StringComparison.Ordinal) && p.Length == 4)
                        parts[i] = "Numpad " + p.Substring(3);
                    else
                        parts[i] = p;
                    break;
            }
        }
        return string.Join(" or ", parts);
    }

    private static object[] KeyboardKeyChoices()
    {
        List<string> keys = new List<string>
        {
            "none", "SPACE", "SHIFT", "CTRL", "ALT", "TAB", "ENTER", "ESC", "BACKSPACE", "CAPSLOCK",
            "UP", "DOWN", "LEFT", "RIGHT", "MOUSE1", "MOUSE2", "MOUSE3", "MOUSE4", "MOUSE5",
            "F, E", "Q, MOUSE3", "V, M", "UP, T", "R, MOUSE5",
            "W, NUMADD", "S, NUMSUBTRACT", "A, NUM7", "D, NUM9", "NUM8, I", "NUM5, K", "NUM4, J", "NUM6, L", "SPACE, NUM0"
        };
        for (char c = 'A'; c <= 'Z'; c++) keys.Add(c.ToString());
        for (char c = '0'; c <= '9'; c++) keys.Add(c.ToString());
        for (int i = 1; i <= 12; i++) keys.Add("F" + i.ToString(CultureInfo.InvariantCulture));
        for (int i = 0; i <= 9; i++) keys.Add("NUM" + i.ToString(CultureInfo.InvariantCulture));
        keys.Add("NUMADD");
        keys.Add("NUMSUBTRACT");
        keys.Add("NUMDECIMAL");
        keys.Add("NUMMULTIPLY");
        keys.Add("NUMDIVIDE");

        List<object> choices = new List<object>();
        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string key in keys)
        {
            if (seen.Add(key)) choices.Add(new ComboChoice(key, KeyChoiceDisplay(key)));
        }
        return choices.ToArray();
    }

    private static object[] KeyboardChoicesWithCurrent(string current)
    {
        object[] baseChoices = KeyboardKeyChoices();
        if (string.IsNullOrEmpty(current)) return baseChoices;
        foreach (object item in baseChoices)
        {
            ComboChoice cc = item as ComboChoice;
            if (cc != null && string.Equals(cc.RawValue, current, StringComparison.OrdinalIgnoreCase)) return baseChoices;
        }
        List<object> all = new List<object>();
        all.Add(new ComboChoice(current, "Custom: " + current));
        all.AddRange(baseChoices);
        return all.ToArray();
    }

    private string GetControlsIniPath(bool forWrite)
    {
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
        string path = GetControlsIniPath(false);
        if (!File.Exists(path)) return;
        bool hasControlBindings = false;
        bool sawProfile = false;
        try
        {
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
                    if (Array.IndexOf(ControlBindingKeys, k) >= 0) hasControlBindings = true;
                    if (k == "profile" && (v == "classic" || v == "modern" || v == "custom")) { controlsProfile = v; sawProfile = true; }
                    else if (k == "sensitivity" || k == "mouse_sensitivity") mouseSensitivity = v;
                    else if (k == "invert_y") mouseInvertY = (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "wheel_invert") wheelInvert = (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                    else if (k == "vehicle_auto_center") vehicleAutoCenter = !(v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase));
                    else if (k == "keyboard_driving") keyboardDriving = !(v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase));
                    else if (k == "wheel_phone_back") wheelPhoneBack = !(v == "0" || string.Equals(v, "false", StringComparison.OrdinalIgnoreCase));
                    else if (k == "flight_mouse") flightMouse = (v == "1" || string.Equals(v, "true", StringComparison.OrdinalIgnoreCase));
                }
            }
        }
        catch { }
        if (!sawProfile) controlsProfile = hasControlBindings ? "modern" : "classic";
    }

    private void SaveControlsIni()
    {
        SaveControlsIni(null, false);
    }

    private void ApplyClassicPcDefaults()
    {
        MessageBoxResult r = MessageBox.Show(
            "Replace every custom keyboard binding with the Classic PC defaults?",
            "Apply Classic PC Defaults",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (r != MessageBoxResult.Yes) return;
        controlsProfile = "classic";
        keyboardDriving = true;
        wheelPhoneBack = true;
        flightMouse = false;
        Dictionary<string, string> updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (KeyboardBindingRow row in KeyboardBindingRows)
            updates[row.IniKey] = row.ClassicDefault;
        SaveControlsIni(updates, true);
        SetStatusText(lblSetupFeedback, "Classic PC default keyboard bindings applied.", "OkGreen");
        SetStatusText(lblPlayFeedback, "Classic PC default keyboard bindings applied.", "OkGreen");
        RefreshAll();
    }

    private void SaveControlsIni(Dictionary<string, string> bindingUpdates, bool resetBindings)
    {
        try
        {
            string path = GetControlsIniPath(true);
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
            List<string> lines;
            if (File.Exists(path))
            {
                string existing = File.ReadAllText(path, Encoding.UTF8);
                if (existing.Length > 0 && existing[0] == '\uFEFF') existing = existing.Substring(1);
                lines = new List<string>(existing.Replace("\r\n", "\n").Split('\n'));
                if (lines.Count > 0 && lines[lines.Count - 1] == "") lines.RemoveAt(lines.Count - 1);
            }
            else
            {
                lines = new List<string>();
                lines.Add("; Managed by San AMD-Enhanced Launcher (custom M&K bindings for larp)");
            }

            if (resetBindings)
            {
                lines.RemoveAll(delegate(string line)
                {
                    string t = line.Trim();
                    if (t.Length == 0 || t.StartsWith(";") || t.StartsWith("#") || t.StartsWith("[")) return false;
                    int eq = t.IndexOf('=');
                    if (eq <= 0) return false;
                    string key = t.Substring(0, eq).Trim();
                    foreach (string known in ControlBindingKeys)
                    {
                        if (string.Equals(known, key, StringComparison.OrdinalIgnoreCase)) return true;
                    }
                    return false;
                });
            }

            SetFlatIniLine(lines, "profile", controlsProfile);
            SetFlatIniLine(lines, "sensitivity", mouseSensitivity);
            SetFlatIniLine(lines, "invert_y", mouseInvertY ? "1" : "0");
            SetFlatIniLine(lines, "wheel_invert", wheelInvert ? "1" : "0");
            SetFlatIniLine(lines, "vehicle_auto_center", vehicleAutoCenter ? "1" : "0");
            SetFlatIniLine(lines, "keyboard_driving", keyboardDriving ? "1" : "0");
            SetFlatIniLine(lines, "wheel_phone_back", wheelPhoneBack ? "1" : "0");
            SetFlatIniLine(lines, "flight_mouse", flightMouse ? "1" : "0");

            if (bindingUpdates != null)
            {
                foreach (KeyValuePair<string, string> pair in bindingUpdates)
                    SetFlatIniLine(lines, pair.Key, pair.Value);
            }

            string tmp = path + ".new";
            File.WriteAllText(tmp, string.Join("\n", lines.ToArray()) + "\n", new UTF8Encoding(false));
            if (File.Exists(path)) File.Replace(tmp, path, null);
            else File.Move(tmp, path);
        }
        catch { }
    }

    private Dictionary<string, string> ReadControlsIniEntries()
    {
        Dictionary<string, string> entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string path = GetControlsIniPath(false);
            if (!File.Exists(path)) return entries;
            foreach (string raw in File.ReadAllLines(path, Encoding.UTF8))
            {
                string line = raw.TrimStart('\uFEFF');
                int comment = line.IndexOfAny(new char[] { ';', '#' });
                if (comment >= 0) line = line.Substring(0, comment);
                line = line.Trim();
                if (line.Length == 0 || line.StartsWith("[")) continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;
                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string value = line.Substring(eq + 1).Trim();
                if (key.Length > 0) entries[key] = value;
            }
        }
        catch { }
        return entries;
    }

    private static string[] AliasesForBinding(string key)
    {
        switch (key)
        {
            case "move_up": return new string[] { "moveup" };
            case "move_down": return new string[] { "movedown" };
            case "move_left": return new string[] { "moveleft" };
            case "move_right": return new string[] { "moveright" };
            case "sprint": return new string[] { "a" };
            case "jump": return new string[] { "x" };
            case "reload": return new string[] { "b" };
            case "enter_vehicle": return new string[] { "y" };
            case "weapon_wheel": return new string[] { "lb" };
            case "cover": return new string[] { "rb" };
            case "crouch": return new string[] { "ls" };
            case "look_behind": return new string[] { "rs" };
            case "menu": return new string[] { "start" };
            case "view": return new string[] { "back", "select" };
            case "aim_key": return new string[] { "lt" };
            case "shoot_key": return new string[] { "rt" };
            case "dpad_up": return new string[] { "dpadup" };
            case "dpad_down": return new string[] { "dpaddown" };
            case "dpad_left": return new string[] { "dpadleft" };
            case "dpad_right": return new string[] { "dpadright" };
            case "right_stick_mouse": return new string[] { "rightstickmouse" };
            case "right_stick_up": return new string[] { "rightstickup" };
            case "right_stick_down": return new string[] { "rightstickdown" };
            case "right_stick_left": return new string[] { "rightstickleft" };
            case "right_stick_right": return new string[] { "rightstickright" };
            case "flight_throttle_up": return new string[] { "flightthrottleup" };
            case "flight_throttle_down": return new string[] { "flightthrottledown" };
            case "flight_yaw_left": return new string[] { "flightyawleft" };
            case "flight_yaw_right": return new string[] { "flightyawright" };
            case "flight_pitch_down": return new string[] { "flightpitchdown" };
            case "flight_pitch_up": return new string[] { "flightpitchup" };
            case "flight_roll_left": return new string[] { "flightrollleft" };
            case "flight_roll_right": return new string[] { "flightrollright" };
            case "flight_fire": return new string[] { "flightfire" };
            case "flight_gear": return new string[] { "flightgear" };
            default: return new string[0];
        }
    }

    private void OpenKeyboardMappingEditor()
    {
        Dictionary<string, string> entries = ReadControlsIniEntries();
        bool classic = string.Equals(controlsProfile, "classic", StringComparison.OrdinalIgnoreCase);
        Dictionary<string, ComboBox> combos = new Dictionary<string, ComboBox>(StringComparer.OrdinalIgnoreCase);

        Window dlg = new Window
        {
            Title = "Quick Keyboard Mapping",
            Width = 780,
            Height = 680,
            MinWidth = 650,
            MinHeight = 480,
            WindowStartupLocation = IsVisible ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("Segoe UI")
        };
        if (IsVisible) dlg.Owner = this;
        dlg.Resources = Resources;
        dlg.SetResourceReference(Window.BackgroundProperty, "BgApp");
        dlg.SetResourceReference(Window.ForegroundProperty, "FgPrimary");
        dlg.SourceInitialized += delegate { ApplyTitleBarThemeToWindow(dlg); };

        Grid root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        StackPanel introPanel = new StackPanel();
        introPanel.Children.Add(MakeSectionLabel("KEYBOARD MAPPING"));
        TextBlock intro = new TextBlock
        {
            Text = "Pick a key for each action. Entries named “A or B” are alternatives. Saving writes a clean canonical controls.ini map, removing stale aliases and duplicate old bindings. Use Reset if the game is mixing Classic and older San bindings.",
            FontSize = 12.5,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap
        };
        intro.SetResourceReference(TextBlock.ForegroundProperty, "FgMuted");
        introPanel.Children.Add(intro);
        Border introCard = MakeCard(introPanel);
        introCard.Margin = new Thickness(0, 0, 0, 12);
        root.Children.Add(introCard);

        ScrollViewer scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        StackPanel rows = new StackPanel { Margin = new Thickness(0, 0, 8, 0) };
        foreach (KeyboardBindingRow row in KeyboardBindingRows)
        {
            string profileDefault = classic ? row.ClassicDefault : row.ModernDefault;
            string current = profileDefault;
            string value;
            if (!entries.TryGetValue(row.IniKey, out value))
            {
                foreach (string alias in AliasesForBinding(row.IniKey))
                {
                    if (entries.TryGetValue(alias, out value)) break;
                }
            }
            if (!string.IsNullOrEmpty(value)) current = value;
            object[] choices = KeyboardChoicesWithCurrent(current);
            ComboBox combo;
            rows.Children.Add(MakeTitledComboRow(
                row.Title,
                row.Subtitle,
                "controls.ini: " + row.IniKey,
                choices,
                current,
                delegate(string v) { },
                out combo));
            combos[row.IniKey] = combo;
        }
        scroll.Content = rows;
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        WrapPanel btns = new WrapPanel { Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Right };
        Button btnReset = MakeButton("Reset to Profile Defaults", "BgInput", "FgPrimary", 190, 34, 12.5, false);
        btnReset.Margin = new Thickness(0, 0, 10, 0);
        btnReset.Click += delegate
        {
            MessageBoxResult r = MessageBox.Show(
                "Remove every custom key binding line and use the selected profile's defaults?",
                "Reset Keyboard Bindings",
                MessageBoxButton.YesNo,
                MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes)
            {
                SaveControlsIni(null, true);
                dlg.Close();
            }
        };
        btns.Children.Add(btnReset);

        Button btnSave = MakeButton("Save Mapping", "Accent", "AccentFg", 130, 34, 12.5, true);
        btnSave.Margin = new Thickness(0, 0, 10, 0);
        btnSave.Click += delegate
        {
            Dictionary<string, string> updates = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyboardBindingRow row in KeyboardBindingRows)
            {
                ComboBox combo;
                if (!combos.TryGetValue(row.IniKey, out combo)) continue;
                string selected = GetComboRawValue(combo);
                if (string.IsNullOrEmpty(selected)) selected = classic ? row.ClassicDefault : row.ModernDefault;
                updates[row.IniKey] = selected;
            }
            SaveControlsIni(updates, true);
            dlg.DialogResult = true;
            dlg.Close();
        };
        btns.Children.Add(btnSave);

        Button btnCancel = MakeButton("Cancel", "BgInput", "FgPrimary", 90, 34, 12.5, false);
        btnCancel.Click += delegate { dlg.Close(); };
        btns.Children.Add(btnCancel);
        Grid.SetRow(btns, 2);
        root.Children.Add(btns);

        dlg.Content = root;
        if (dlg.ShowDialog() == true)
        {
            SetStatusText(lblSetupFeedback, "Keyboard mapping saved to controls.ini.", "OkGreen");
            SetStatusText(lblPlayFeedback, "Keyboard mapping saved to controls.ini.", "OkGreen");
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
            f10Values["taa"] = "0";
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

    private void SetF10Value(string key, string val)
    {
        if (string.IsNullOrEmpty(val) || string.Equals(val, "default", StringComparison.OrdinalIgnoreCase))
            f10Values.Remove(key);
        else
            f10Values[key] = val;
        SaveSettingsIni();
        RefreshAll();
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

    private void ReloadSettingsIniIfChanged()
    {
        try
        {
            if (!File.Exists(settingsIniPath)) return;
            DateTime writeUtc = File.GetLastWriteTimeUtc(settingsIniPath);
            if (writeUtc > lastIniWriteUtc)
            {
                LoadSettingsIni();
                if (activeTab == "Settings")
                    ShowSettingsCategory(activeSettingsGroup);
                RefreshAll();
            }
        }
        catch { }
    }

    private void LoadSettingsIni()
    {
        f10Values.Clear();
        unknownIniEntries.Clear();
        if (!File.Exists(settingsIniPath))
        {
            lastIniWriteUtc = DateTime.MinValue;
            return;
        }

        Dictionary<string, F10Option> known = new Dictionary<string, F10Option>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < AllF10Options.Length; i++)
            known[AllF10Options[i].Key] = AllF10Options[i];

        try
        {
            lastIniWriteUtc = File.GetLastWriteTimeUtc(settingsIniPath);
            string text = File.ReadAllText(settingsIniPath, Encoding.UTF8);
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
                            f10Values.Remove(opt.Key);
                        else
                            f10Values[opt.Key] = normalized;
                    }
                    else
                    {
                        unknownIniEntries[k] = v;
                    }
                }
            }
        }
        catch { }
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
        }
        if (opt.Key == "frame_generator")
        {
            if (rawVal == "2") return "fsr";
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
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(settingsIniPath));
            List<string> lines;
            if (File.Exists(settingsIniPath))
            {
                string existing = File.ReadAllText(settingsIniPath, Encoding.UTF8);
                if (existing.Length > 0 && existing[0] == '\uFEFF')
                    existing = existing.Substring(1);
                lines = new List<string>(existing.Replace("\r\n", "\n").Split('\n'));
                if (lines.Count > 0 && lines[lines.Count - 1] == "")
                    lines.RemoveAt(lines.Count - 1);

                for (int i = 0; i < AllF10Options.Length; i++)
                {
                    F10Option opt = AllF10Options[i];
                    string val = GetF10Value(opt.Key);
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
                        lines.Add(AllF10Options[i].Key + " = " + GetF10Value(AllF10Options[i].Key));
                }
                lines.Add("");
                lines.Add("[untested]");
                for (int i = 0; i < AllF10Options.Length; i++)
                {
                    if (AllF10Options[i].Section == "untested")
                        lines.Add(AllF10Options[i].Key + " = " + GetF10Value(AllF10Options[i].Key));
                }
                foreach (KeyValuePair<string, string> kv in unknownIniEntries)
                    lines.Add(kv.Key + " = " + kv.Value);
            }

            string tmp = settingsIniPath + ".new";
            File.WriteAllText(tmp, string.Join("\n", lines.ToArray()) + "\n", new UTF8Encoding(false));
            if (File.Exists(settingsIniPath))
                File.Replace(tmp, settingsIniPath, null);
            else
                File.Move(tmp, settingsIniPath);
            lastIniWriteUtc = File.GetLastWriteTimeUtc(settingsIniPath);
        }
        catch { }
    }

    private static void SetIniLineInPlace(List<string> lines, string key, string value, string section)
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
                "auto_check_updates=" + (autoCheckUpdates ? "1" : "0"),
                "hw_guardrail_warned=" + (hardwareGuardrailWarned ? "1" : "0"),
                "weather_fix_save_backed_up=" + (weatherFixSaveBackedUp ? "1" : "0")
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
                else if (k == "console" && (v == "series-x" || v == "series-s")) consoleMode = v;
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
                else if (k == "auto_check_updates") autoCheckUpdates = (v != "0");
                else if (k == "hw_guardrail_warned") hardwareGuardrailWarned = (v == "1");
                else if (k == "weather_fix_save_backed_up") weatherFixSaveBackedUp = (v == "1");
            }

            if (!hasThemeMode && hasLegacyDark)
                themeMode = legacyDark ? "Dark" : "Light";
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
        TextBlock t = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeights.SemiBold };
        t.SetResourceReference(TextBlock.ForegroundProperty, "FgSecondary");
        return t;
    }

    private Border MakeStatusPill(string text, string bgRes, string borderRes, string fgRes, string tooltip)
    {
        Border pill = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(11, 4, 11, 4),
            Margin = new Thickness(0, 0, 8, 6),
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

    private static string GetComboRawValue(ComboBox cb)
    {
        if (cb == null || cb.SelectedItem == null) return "";
        ComboChoice cc = cb.SelectedItem as ComboChoice;
        return (cc != null) ? cc.RawValue : cb.SelectedItem.ToString();
    }

    private static void SelectComboValue(ComboBox cb, string val)
    {
        if (cb == null) return;
        for (int i = 0; i < cb.Items.Count; i++)
        {
            ComboChoice cc = cb.Items[i] as ComboChoice;
            string raw = (cc != null) ? cc.RawValue : cb.Items[i].ToString();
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
            if (lblPlayCache != null)
                lblPlayCache.Text = mb > 0 ? ("Warm (" + mb + " MB)") : "Cold (First boot compiles once)";
            if (lblSetupCacheSize != null)
                lblSetupCacheSize.Text = "Cache size: " + mb + " MB";
        }
        else
        {
            string cacheDir = System.IO.Path.Combine(baseDir, "cache");
            bool cold = !Directory.Exists(cacheDir) || !HasAnyFile(cacheDir);
            if (cold)
            {
                if (lblPlayCache != null) lblPlayCache.Text = "Cold (First boot compiles once)";
                if (lblSetupCacheSize != null) lblSetupCacheSize.Text = "Cache size: 0 MB";
            }
            else
            {
                if (lblPlayCache != null) lblPlayCache.Text = "Warm (measuring...)";
                if (lblSetupCacheSize != null) lblSetupCacheSize.Text = "Cache size: measuring...";
            }
        }
    }

    private void TriggerCacheSizeScan()
    {
        if (cacheScanRunning) return;
        string cacheDir = System.IO.Path.Combine(baseDir, "cache");
        if (!Directory.Exists(cacheDir) || !HasAnyFile(cacheDir))
        {
            cachedCacheMb = 0;
            UpdateCacheLabels();
            return;
        }
        cacheScanRunning = true;
        ThreadPool.QueueUserWorkItem(delegate
        {
            long mb = GetDirSizeMb(cacheDir);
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
        if (!Directory.Exists(dir)) return 0;
        long bytes = 0;
        try
        {
            DirectoryInfo di = new DirectoryInfo(dir);
            foreach (FileInfo f in di.EnumerateFiles("*", SearchOption.AllDirectories))
                bytes += f.Length;
        }
        catch { }
        return bytes / (1024 * 1024);
    }

    private static DateTime GetLatestWriteTime(string dir)
    {
        DateTime latest = Directory.GetLastWriteTime(dir);
        try
        {
            foreach (string f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
            {
                DateTime ft = File.GetLastWriteTime(f);
                if (ft > latest) latest = ft;
            }
        }
        catch { }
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
    public static void Main()
    {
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
