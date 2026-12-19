using SRFlasher.Services;
using SRFlasher.Utilities;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Windows;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SRFlasher.ViewModels
{
    /// <summary>
    /// ViewModel for MainWindow containing all business logic for ROM flashing operations.
    /// </summary>
    public partial class MainWindowViewModel : ViewModelBase
    {
        private readonly LoggingService _logger;
        private readonly ProcessManager _processManager;
        private readonly RomValidator _romValidator;
        private readonly ErrorTranslator _errorTranslator;
        private readonly FlashService _flashService;
        private readonly DeviceDetailsService _deviceDetailsService;
        private readonly DispatcherTimer _deviceMonitorTimer;

        public enum DeviceMode
        {
            Disconnected,
            AdbSystem,
            AdbRecovery,
            Sideload,
            Fastboot,
            FastbootD,
            Unauthorized,
            Edl,
            /// <summary>adb lists the device but its shell is closed — a recovery
            /// holding no authorized host key, with no prompt to grant one.</summary>
            AdbRecoveryNoShell
        }

        private DeviceMode _currentPhoneMode = DeviceMode.Disconnected;
        private DateTime _lastEdlProbe = DateTime.MinValue;
        /// <summary>Set once when pnputil cannot run on this machine — the
        /// monitor then stops probing for EDL devices every 8 seconds.</summary>
        private bool _edlProbeUnavailable;
        private string _currentActiveSlot = "Unknown";
        // Read-only view for dialogs (root flash confirm shows the slot).
        public string CurrentActiveSlot => _currentActiveSlot;
        private string _currentLockStatus = "Unknown";
        private string _selectedFilePath = string.Empty;
        private bool _isFlashing = false;
        private bool _isDetectingMode = false;
        private CancellationTokenSource _cts;
        private CancellationTokenSource _batchCts;

        // Partition selection state bound to the ROM tab checkboxes.
        private bool _chkDtbo;
        private bool _chkInitBoot;
        private bool _chkVendorBoot;
        private bool _chkRecovery;
        private bool _chkBoot;

        // Observable properties for UI binding
        private ObservableCollection<string> _logMessages;
        private List<string> _logBuffer;
        // Cap on the rolling log buffer (and therefore the visible list).
        private const int MaxLogEntries = 1000;
        private double _progressValue;
        private string _progressText;

        public ObservableCollection<string> LogMessages
        {
            get => _logMessages;
            set => SetField(ref _logMessages, value);
        }

        public double ProgressValue
        {
            get => _progressValue;
            set => SetField(ref _progressValue, value);
        }

        public string ProgressText
        {
            get => _progressText;
            set => SetField(ref _progressText, value);
        }

        // ==================== Device card (sidebar) ====================
        private string _deviceBadgeLetter = "?";
        private Brush _deviceBadgeBrush;
        private string _deviceName = "No device";
        private string _deviceCodename = "";
        private string _deviceAndroidDisplay = "—";
        private string _deviceSecurityPatch = "";
        private string _deviceBootloaderState = "Unknown";
        private Brush _deviceBootloaderBrush;
        private double _deviceBatteryLevel;
        private Visibility _deviceBatteryBarVisibility = Visibility.Collapsed;
        private string _deviceBatteryDisplay = "—";
        private Brush _deviceBatteryBrush;
        private Brush _deviceBatteryBarBrush;
        private string _deviceSlotDisplay = "—";
        private string _deviceModeDisplay = "Disconnected";
        private string _deviceSerialDisplay = "—";
        private string _deviceLastSeen = "";
        private bool _deviceConnected;
        private ImageSource _deviceLogoImage;
        private Visibility _deviceLogoVisibility = Visibility.Collapsed;
        private Visibility _deviceBadgeVisibility = Visibility.Visible;
        private string _deviceAntiDisplay = "—";
        private Brush _deviceAntiBrush;
        private Visibility _deviceAntiVisibility = Visibility.Collapsed;

        public string DeviceBadgeLetter { get => _deviceBadgeLetter; private set => SetField(ref _deviceBadgeLetter, value); }
        public Brush DeviceBadgeBrush { get => _deviceBadgeBrush; private set => SetField(ref _deviceBadgeBrush, value); }
        public string DeviceName { get => _deviceName; private set => SetField(ref _deviceName, value); }
        public string DeviceCodename
        {
            get => _deviceCodename;
            private set
            {
                if (SetField(ref _deviceCodename, value))
                {
                    RaiseRomGate();
                    RefreshButtonStates();
                    RefreshVerifiedDeviceMatch();
                }
            }
        }
        public string DeviceAndroidDisplay { get => _deviceAndroidDisplay; private set => SetField(ref _deviceAndroidDisplay, value); }
        public string DeviceSecurityPatch { get => _deviceSecurityPatch; private set => SetField(ref _deviceSecurityPatch, value); }
        public string DeviceBootloaderState { get => _deviceBootloaderState; private set => SetField(ref _deviceBootloaderState, value); }
        public Brush DeviceBootloaderBrush { get => _deviceBootloaderBrush; private set => SetField(ref _deviceBootloaderBrush, value); }
        public double DeviceBatteryLevel { get => _deviceBatteryLevel; private set => SetField(ref _deviceBatteryLevel, value); }
        public Visibility DeviceBatteryBarVisibility { get => _deviceBatteryBarVisibility; private set => SetField(ref _deviceBatteryBarVisibility, value); }
        public string DeviceBatteryDisplay { get => _deviceBatteryDisplay; private set => SetField(ref _deviceBatteryDisplay, value); }
        public Brush DeviceBatteryBrush { get => _deviceBatteryBrush; private set => SetField(ref _deviceBatteryBrush, value); }
        public Brush DeviceBatteryBarBrush { get => _deviceBatteryBarBrush; private set => SetField(ref _deviceBatteryBarBrush, value); }
        public string DeviceSlotDisplay { get => _deviceSlotDisplay; private set => SetField(ref _deviceSlotDisplay, value); }
        public string DeviceModeDisplay
        {
            get => _deviceModeDisplay;
            private set
            {
                if (SetField(ref _deviceModeDisplay, value))
                {
                    OnPropertyChanged(nameof(WindowTitle));
                    OnPropertyChanged(nameof(IdleFooterLeft));
                    OnPropertyChanged(nameof(IdleFooterVisibility));
                }
            }
        }
        public string DeviceSerialDisplay { get => _deviceSerialDisplay; private set => SetField(ref _deviceSerialDisplay, value); }
        public string DeviceLastSeen { get => _deviceLastSeen; private set => SetField(ref _deviceLastSeen, value); }
        public bool DeviceConnected
        {
            get => _deviceConnected;
            private set
            {
                if (SetField(ref _deviceConnected, value))
                {
                    OnPropertyChanged(nameof(IdleFooterVisibility));
                    OnPropertyChanged(nameof(IdleFooterLeft));
                    OnPropertyChanged(nameof(WelcomeVisibility));
                    OnPropertyChanged(nameof(WelcomeNoDeviceVisibility));
                    OnPropertyChanged(nameof(WelcomeDeviceVisibility));
                    OnPropertyChanged(nameof(WelcomeUnauthorizedVisibility));
                    OnPropertyChanged(nameof(VerifiedDevicesVisibility));
                    // The DEVICE dashboard's refresh button gates on this —
                    // without these, its tooltip/reason and enabled state go
                    // stale after connect/disconnect.
                    OnPropertyChanged(nameof(DeviceDashboardRefreshEnabled));
                    OnPropertyChanged(nameof(DeviceDashboardRefreshReason));
                }
            }
        }
        public ImageSource DeviceLogoImage { get => _deviceLogoImage; private set => SetField(ref _deviceLogoImage, value); }
        public Visibility DeviceLogoVisibility { get => _deviceLogoVisibility; private set => SetField(ref _deviceLogoVisibility, value); }
        public Visibility DeviceBadgeVisibility { get => _deviceBadgeVisibility; private set => SetField(ref _deviceBadgeVisibility, value); }
        public string DeviceAntiDisplay { get => _deviceAntiDisplay; private set => SetField(ref _deviceAntiDisplay, value); }
        public Brush DeviceAntiBrush { get => _deviceAntiBrush; private set => SetField(ref _deviceAntiBrush, value); }
        public Visibility DeviceAntiVisibility { get => _deviceAntiVisibility; private set => SetField(ref _deviceAntiVisibility, value); }

        // Brand accent colors for the letter badge.
        private static readonly Dictionary<string, string> BrandColorMap =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            { "google", "#4285F4" }, { "samsung", "#1428A0" }, { "xiaomi", "#FF6900" },
            { "redmi", "#FF6900" }, { "poco", "#FFD600" }, { "oneplus", "#EB0028" },
            { "nothing", "#0944AB" }, { "motorola", "#5C92FA" }, { "oppo", "#046A38" },
            { "vivo", "#415FFF" }, { "realme", "#FFC915" }, { "asus", "#00539B" },
            { "nokia", "#124191" }, { "hmd", "#124191" }, { "sony", "#37474F" },
            { "fairphone", "#3EB3C2" }, { "honor", "#0F4C81" }, { "huawei", "#CF0A2C" },
            { "tecno", "#0B5FA5" }, { "infinix", "#0B5FA5" }, { "lenovo", "#E2231A" }
        };

        private Brush GetBrandBrush(string brand)
        {
            if (!string.IsNullOrWhiteSpace(brand) && BrandColorMap.TryGetValue(brand.Trim(), out var hex))
            {
                try
                {
                    var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
                    brush.Freeze();
                    return brush;
                }
                catch { /* fall through to theme color */ }
            }

            return Application.Current?.TryFindResource("ActionBlue") as Brush ?? Brushes.SteelBlue;
        }

        private static Brush FrozenBrush(string hex)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
            brush.Freeze();
            return brush;
        }

        /// <summary>
        /// Frozen horizontal gradient brush (used for the battery bar and accents).
        /// </summary>
        private static Brush FrozenGradient(string startHex, string endHex)
        {
            var brush = new LinearGradientBrush
            {
                StartPoint = new Point(0, 0),
                EndPoint = new Point(1, 0)
            };
            brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(startHex), 0.0));
            brush.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(endHex), 1.0));
            brush.Freeze();
            return brush;
        }

        private static string ShortModeName(string mode)
        {
            switch (mode)
            {
                case "AdbSystem": return "ADB (System)";
                case "AdbRecovery": return "ADB (Recovery)";
                case "AdbRecoveryNoShell": return "ADB (recovery, no shell)";
                case "Sideload": return "ADB (Sideload)";
                case "Fastboot": return "Fastboot";
                case "FastbootD": return "FastbootD";
                case "Unauthorized": return "UNAUTHORIZED";
                case "Edl": return "EDL (9008)";
                case "Disconnected": return "Disconnected";
                default: return mode ?? "Unknown";
            }
        }

        /// <summary>
        /// Map a DeviceDetails snapshot onto the sidebar device card bindings.
        /// Keeps the last connected snapshot cached so a mid-flash reboot
        /// (device vanishes from adb/fastboot for a while) can hold the card
        /// instead of demoting it to "Disconnected" while SR Flasher is
        /// driving the phone.
        /// </summary>
        private DeviceDetails _lastConnectedDetails;

        private void UpdateDeviceCard(DeviceDetails d)
        {
            if (!string.IsNullOrEmpty(d.Mode) && d.Mode != "Disconnected")
                _lastConnectedDetails = d;
            var brand = d.Brand ?? string.Empty;
            DeviceBadgeLetter = string.IsNullOrEmpty(brand) ? "?" : char.ToUpperInvariant(brand.Trim()[0]).ToString();
            DeviceBadgeBrush = GetBrandBrush(brand);

            // Optional brand logo override (Logos\<Brand>.png next to the exe)
            DeviceLogoImage = LoadBrandLogo(brand);
            DeviceLogoVisibility = DeviceLogoImage != null ? Visibility.Visible : Visibility.Collapsed;
            DeviceBadgeVisibility = DeviceLogoImage == null ? Visibility.Visible : Visibility.Collapsed;

            DeviceName = d.MarketingName ?? d.Model ?? d.Codename
                ?? (string.IsNullOrWhiteSpace(d.Serial) ? "No device" : d.Serial);
            DeviceCodename = string.IsNullOrWhiteSpace(d.Codename) ? string.Empty : d.Codename;
            DeviceAndroidDisplay = string.IsNullOrWhiteSpace(d.AndroidVersion) ? "—" : $"Android {d.AndroidVersion}";
            DeviceSecurityPatch = string.IsNullOrWhiteSpace(d.SecurityPatch) ? string.Empty : $"Security patch: {d.SecurityPatch}";

            DeviceBootloaderState = string.IsNullOrWhiteSpace(d.BootloaderState) ? "Unknown" : d.BootloaderState;
            DeviceBootloaderBrush =
                DeviceBootloaderState == "Unlocked" ? FrozenBrush("#00B894") :
                DeviceBootloaderState == "Locked" ? FrozenBrush("#E74C3C") :
                FrozenBrush("#8A93A6");

            DeviceBatteryLevel = d.BatteryLevel ?? 0;
            DeviceBatteryBarVisibility = d.BatteryLevel.HasValue ? Visibility.Visible : Visibility.Collapsed;
            DeviceBatteryDisplay = d.BatteryLevel.HasValue
                ? $"{d.BatteryLevel.Value}%" + (d.BatteryCharging == true ? " (charging)" : "")
                : "—";
            bool batteryLow = d.BatteryLevel.HasValue && d.BatteryCharging != true && d.BatteryLevel.Value < _batteryThreshold;
            DeviceBatteryBrush = batteryLow ? FrozenBrush("#E17055") : FrozenBrush("#00B894");
            DeviceBatteryBarBrush = batteryLow ? FrozenGradient("#E17055", "#F09A7E") : FrozenGradient("#00B894", "#55EFC4");

            DeviceConnected = !string.IsNullOrEmpty(d.Mode) && d.Mode != "Disconnected";

            DeviceAntiDisplay = d.AntiVersion.HasValue
                ? $"v{d.AntiVersion.Value}" + (d.AntiVersion.Value > 0 ? " (active)" : "")
                : "—";
            DeviceAntiBrush = d.AntiVersion.HasValue && d.AntiVersion.Value > 0
                ? FrozenBrush("#E17055")
                : FrozenBrush("#8A93A6");
            DeviceAntiVisibility = d.AntiVersion.HasValue ? Visibility.Visible : Visibility.Collapsed;

            DeviceSlotDisplay = string.IsNullOrWhiteSpace(d.ActiveSlot) ? "—" : d.ActiveSlot;
            DeviceModeDisplay = ShortModeName(d.Mode);
            DeviceSerialDisplay = string.IsNullOrWhiteSpace(d.Serial) ? "—" : d.Serial;
            DeviceLastSeen = d.Mode == "Disconnected" && d.LastSeen != default
                ? $"Last seen {d.LastSeen:HH:mm}"
                : string.Empty;
        }

        // Guided step banners shown on the ROM and Additional Files tabs.
        private string _romStepText = "STEP 1: Drag a ROM package onto the drop zone, or click Browse to pick one.";
        private string _additionalStepText = "";

        public string RomStepText
        {
            get => _romStepText;
            set
            {
                if (SetField(ref _romStepText, value))
                {
                    // The instruction banner is state-colored: red while something
                    // needs attention or went wrong, green on completion, neutral
                    // otherwise. All ~30 step messages route through this setter.
                    var t = (value ?? string.Empty).ToLowerInvariant();
                    bool bad = t.Contains("failed") || t.Contains("error") || t.Contains("mismatch")
                               || t.Contains("cancelled") || t.Contains("not detected") || t.Contains("refus");
                    bool good = t.Contains("complete") || t.Contains("✓") || t.Contains("finished");
                    RomStepBorderBrush = bad ? System.Windows.Application.Current.Resources["AccentRed"] as System.Windows.Media.Brush
                                        : good ? System.Windows.Application.Current.Resources["SuccessTintBorder"] as System.Windows.Media.Brush
                                        : System.Windows.Application.Current.Resources["BorderMedium"] as System.Windows.Media.Brush;
                    RomStepBg = bad ? System.Windows.Application.Current.Resources["DangerTintBg"] as System.Windows.Media.Brush
                               : good ? System.Windows.Application.Current.Resources["SuccessTintBg"] as System.Windows.Media.Brush
                               : System.Windows.Application.Current.Resources["InstructionBoxBg"] as System.Windows.Media.Brush;
                }
            }
        }

        private System.Windows.Media.Brush _romStepBorderBrush;
        /// <summary>Instruction banner border, state-colored from the step text.</summary>
        public System.Windows.Media.Brush RomStepBorderBrush { get => _romStepBorderBrush; private set => SetField(ref _romStepBorderBrush, value); }

        private System.Windows.Media.Brush _romStepBg;
        /// <summary>Instruction banner background, state-colored from the step text.</summary>
        public System.Windows.Media.Brush RomStepBg { get => _romStepBg; private set => SetField(ref _romStepBg, value); }

        public string AdditionalStepText
        {
            get => _additionalStepText;
            set => SetField(ref _additionalStepText, value);
        }

        /// <summary>
        /// True when the currently detected device is in a fastboot mode.
        /// </summary>
        private bool IsFastbootMode =>
            _currentPhoneMode == DeviceMode.Fastboot || _currentPhoneMode == DeviceMode.FastbootD;

        /// <summary>
        /// True when the currently detected device is reachable over ADB
        /// (system, recovery, or sideload).
        /// </summary>
        private bool IsModeAdb =>
            _currentPhoneMode == DeviceMode.AdbSystem ||
            _currentPhoneMode == DeviceMode.AdbRecovery ||
            _currentPhoneMode == DeviceMode.Sideload;

        // ==================== Button state machine ====================
        // One source of truth for every button's IsEnabled + reason tooltip.

        private string BusyReason()
        {
            if (IsFlashing) return "An operation is in progress";
            if (KnownDeviceSerials != null && KnownDeviceSerials.Count > 1 &&
                string.IsNullOrWhiteSpace(_preferredDeviceSerial))
                return "More than one device is attached — pick the one to work with in the device picker";
            return null;
        }

        public bool RebootBootloaderEnabled => !IsFlashing && IsModeAdb;
        public string RebootBootloaderReason =>
            BusyReason() ?? (IsModeAdb
                ? "Reboot the connected device to the bootloader"
                : "Requires a device connected in ADB mode");

        // One-click install: active as soon as a ROM is loaded, verified for
        // the connected device and checksum-clean — in ANY connected mode.
        // The flow reboots the device to the bootloader itself; the lock state
        // is verified at flash time (fastboot pre-flight), so an adb-connected
        // device with an unknown lock state does not block the button.
        public bool FlashEnabled => !IsFlashing && (IsFastbootMode || IsModeAdb) &&
            !string.IsNullOrWhiteSpace(SelectedFilePath) &&
            (_isExpertMode || !RomFastbootNotApplicable) &&
            (GetFlashPartitions().Count > 0 || RomFlashesWholePackage) &&
            !RomDeviceMismatch &&
            _romChecksumState != ChecksumState.Mismatch && _romChecksumState != ChecksumState.Verifying &&
            (IsFastbootMode ? _currentLockStatus == "Unlocked" : true);
        public string FlashReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!IsFastbootMode && !IsModeAdb)
                    return "Connect the device (USB debugging or fastboot) — the install reboots it to the bootloader itself";
                if (IsFastbootMode && _currentLockStatus == "Locked")
                    return "Bootloader is locked — unlocking is required before flashing";
                if (IsFastbootMode && _currentLockStatus != "Unlocked")
                    return "Bootloader lock state unknown — cannot verify the unlock";
                if (string.IsNullOrWhiteSpace(SelectedFilePath)) return "Select a ROM file first";
                if (RomDeviceMismatch) return $"Package is built for {RomDeviceTargets}, but this device is {DeviceCodename}";
                if (_romChecksumState == ChecksumState.Mismatch) return "ROM does not match its published checksum — re-download it";
                if (_romChecksumState == ChecksumState.Verifying) return "Verifying the ROM checksum…";
                if (!_isExpertMode && RomFastbootNotApplicable)
                    return RomNeedsSideload
                        ? "This package installs from recovery — use INSTALL FROM RECOVERY (SIDELOAD)"
                        : "This app cannot flash this package — see the notice above";
                if (RomIsPayloadOta && !_isExpertMode)
                    return "Two-stage install: flash the boot chain, then recovery applies the package";
                if (GetFlashPartitions().Count == 0 && !RomFlashesWholePackage)
                    return _isExpertMode
                        ? "Select at least one partition"
                        : "The package does not name a partition this app can write";
                return "Flash the selected partitions to the device";
            }
        }

        // ==================== ROM package checks ====================
        // Two gates sit between "a file is selected" and "flashing is allowed":
        // the package must be built for the connected device, and its hash must
        // not contradict a published checksum. A package that names no device
        // cannot be compared, so it is allowed through with a warning instead.

        public enum ChecksumState { Unknown, Verifying, Verified, Mismatch }

        private string[] _romDeviceIdentifiers = new string[0];
        private string[] _romPlanPartitions = new string[0];
        private RomPackageKind _romKind = RomPackageKind.Unknown;
        private RomInstallMethod _romInstallMethod = RomInstallMethod.None;
        private string _romKindDisplay = string.Empty;
        private string _romPlanNote = string.Empty;
        private ChecksumState _romChecksumState = ChecksumState.Unknown;
        private string _romIntegrityText = string.Empty;
        private Brush _romIntegrityBrush;

        // Shared state colours, so reading a bound property never allocates.
        private static readonly Brush GateOk = FrozenBrush("#00B894");
        private static readonly Brush GateWarn = FrozenBrush("#E17055");
        private static readonly Brush GateBad = FrozenBrush("#E74C3C");

        /// <summary>Device codename(s) the selected package declares, if any.</summary>
        public string RomDeviceTargets => _romDeviceIdentifiers == null || _romDeviceIdentifiers.Length == 0
            ? string.Empty
            : string.Join(", ", _romDeviceIdentifiers);

        /// <summary>
        /// True only when the package names a device and that device is not the
        /// connected one. A package that names nothing is not a mismatch.
        /// </summary>
        public bool RomDeviceMismatch =>
            _romDeviceIdentifiers != null && _romDeviceIdentifiers.Length > 0 &&
            !string.IsNullOrWhiteSpace(DeviceCodename) &&
            !RomValidator.MatchesDevice(_romDeviceIdentifiers, DeviceCodename);

        public string RomCompatibilityText
        {
            get
            {
                if (string.IsNullOrWhiteSpace(SelectedFilePath)) return string.Empty;
                // "Cannot tell" is its own verdict, not a pass: an unnamed
                // package has not been checked against this phone.
                if (_romDeviceIdentifiers == null || _romDeviceIdentifiers.Length == 0)
                    return "⚠ Device check: CANNOT TELL — the package names no device. Confirm it is built for this phone.";
                if (string.IsNullOrWhiteSpace(DeviceCodename))
                    return $"• Package is built for {RomDeviceTargets}";

                return RomDeviceMismatch
                    ? $"✗ Built for {RomDeviceTargets} — this device is {DeviceCodename}"
                    : $"✓ Built for {DeviceCodename}";
            }
        }

        public Brush RomCompatibilityBrush
        {
            get
            {
                if (_romDeviceIdentifiers == null || _romDeviceIdentifiers.Length == 0)
                    return GateWarn;
                return RomDeviceMismatch ? GateBad : GateOk;
            }
        }

        public Visibility RomCompatibilityVisibility =>
            string.IsNullOrWhiteSpace(SelectedFilePath) ? Visibility.Collapsed : Visibility.Visible;

        public string RomIntegrityText
        {
            get => _romIntegrityText;
            private set => SetField(ref _romIntegrityText, value);
        }

        public Brush RomIntegrityBrush
        {
            get => _romIntegrityBrush;
            private set => SetField(ref _romIntegrityBrush, value);
        }

        public Visibility RomIntegrityVisibility =>
            string.IsNullOrWhiteSpace(_romIntegrityText) ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>What the selected package is — payload ROM, boot chain, tgz…</summary>
        public string RomKindDisplay => _romKindDisplay;

        /// <summary>How this package has to be installed.</summary>
        public string RomPlanNote => _romPlanNote;

        public Visibility RomKindVisibility =>
            string.IsNullOrWhiteSpace(SelectedFilePath) ? Visibility.Collapsed : Visibility.Visible;

        public Brush RomKindBrush => _romInstallMethod == RomInstallMethod.FastbootFlash ? GateOk
            : _romInstallMethod == RomInstallMethod.Sideload ? GateWarn
            : GateBad;

        /// <summary>True when the package installs itself from recovery, not over fastboot.</summary>
        public bool RomNeedsSideload => _romInstallMethod == RomInstallMethod.Sideload;

        /// <summary>True when the package installs every image it carries (MIUI/HyperOS .tgz).</summary>
        public bool RomFlashesWholePackage => _romKind == RomPackageKind.FastbootTgz;

        /// <summary>
        /// True when the fastboot path would not install this package. A payload
        /// ROM is EXCLUDED: its two-stage install starts in fastboot (boot chain,
        /// then a reboot to recovery). Expert mode may also write boot chains
        /// deliberately; unknown packages stay blocked.
        /// </summary>
        public bool RomFastbootNotApplicable =>
            (_romInstallMethod == RomInstallMethod.Sideload && _romKind != RomPackageKind.PayloadOta) ||
            _romInstallMethod == RomInstallMethod.Unsupported;

        /// <summary>True when the package is a payload ROM handled as a two-stage install.</summary>
        public bool RomIsPayloadOta => _romKind == RomPackageKind.PayloadOta;

        /// <summary>
        /// What stage 1 writes over fastboot before the package installs itself.
        /// Only vendor_boot and recovery: that is all a recovery needs to start
        /// on this phone, and the package's own installer writes boot, init_boot,
        /// dtbo, vbmeta and everything else into the target slot — so writing
        /// them twice buys nothing and risks overwriting the slot that still
        /// boots. Proven on the 13:14 RR install: vendor_boot + recovery were
        /// the only images flashed, the recovery started, the sideload applied
        /// and the system booted. payload-dumper-go extracts whichever of these
        /// the payload actually carries; an absent one is logged, not invented.
        /// </summary>
        public static readonly string[] PayloadStage1Partitions =
            { "vendor_boot", "recovery" };

        /// <summary>Banner that explains the route when fastboot alone cannot install the package.</summary>
        public Visibility RomRouteVisibility =>
            !string.IsNullOrWhiteSpace(SelectedFilePath) && RomFastbootNotApplicable
                ? Visibility.Visible : Visibility.Collapsed;

        public string RomRouteHeadline => RomIsPayloadOta
            ? "TWO-STAGE INSTALL — FASTBOOT THEN RECOVERY"
            : RomNeedsSideload
                ? "THIS PACKAGE INSTALLS FROM RECOVERY"
                : "THIS PACKAGE CANNOT BE FLASHED BY THIS APP";

        public string RomRouteText => _romPlanNote;

        /// <summary>Show the recovery-install button only for packages that cannot use the fastboot path.</summary>
        public Visibility RomSideloadVisibility =>
            RomNeedsSideload && !RomIsPayloadOta && !string.IsNullOrWhiteSpace(SelectedFilePath)
                ? Visibility.Visible : Visibility.Collapsed;

        public bool RomSideloadEnabled => !IsFlashing && !string.IsNullOrWhiteSpace(SelectedFilePath) &&
            (IsModeAdb || (IsFastbootMode && IsRecoveryImg(_recoveryFilePath)));

        public string RomSideloadReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (string.IsNullOrWhiteSpace(SelectedFilePath)) return "Select a ROM package first";
                if (string.IsNullOrWhiteSpace(CurrentDeviceSerial))
                    return "Connect the device (ADB, recovery or fastboot) to install from recovery";
                if (!IsModeAdb && !(IsFastbootMode && IsRecoveryImg(_recoveryFilePath)))
                    return "The phone is in fastboot and no recovery .img is selected — add one, or boot a recovery first";
                return "Reboot through recovery into sideload and apply this package";
            }
        }

        /// <summary>Label for the primary action, so it names what it really does.</summary>
        public string FlashActionLabel
        {
            get
            {
                if (_isExpertMode) return "INSTALL ROM";
                switch (_romKind)
                {
                    case RomPackageKind.BootChainZip: return "FLASH BOOT CHAIN";
                    case RomPackageKind.FastbootTgz: return "INSTALL FIRMWARE PACKAGE";
                    case RomPackageKind.PayloadOta: return "INSTALL ROM";
                    case RomPackageKind.AddOnZip: return "INSTALL FROM RECOVERY";
                    default: return "INSTALL ROM";
                }
            }
        }

        /// <summary>Warning line for the confirm dialog (empty when unneeded).</summary>
        public string RomPackageNote => _romDeviceIdentifiers == null || _romDeviceIdentifiers.Length == 0
            ? "This package does not declare a target device, so it could not be checked against the connected phone."
            : string.Empty;

        // ==================== Simple / Expert mode ====================
        // Simple shows one action plus a one-line plan; Expert reveals the
        // partition, slot and vbmeta controls the plan is built from.

        private bool _isExpertMode;

        private bool _autoBackupAfterFlash;
        /// <summary>A4: run BACKUP CRITICAL automatically once the system boots
        /// after each flash (opt-in, SETTINGS).</summary>
        public bool AutoBackupAfterFlash
        {
            get => _autoBackupAfterFlash;
            set
            {
                if (!SetField(ref _autoBackupAfterFlash, value)) return;
                try
                {
                    Properties.Settings.Default.AutoBackupAfterFlash = value;
                    Properties.Settings.Default.Save();
                }
                catch (Exception ex) { _logger.Debug("AutoBackupAfterFlash persist failed: {Message}", ex.Message); }
            }
        }

        private bool _backupBeforeCleanFlash;
        /// <summary>
        /// Save the boot chain to the PC before a CLEAN flash erases anything.
        /// ON unless the user turns it off in SETTINGS — the wipe erases
        /// userdata and nothing else is saved first.
        /// </summary>
        public bool BackupBeforeCleanFlash
        {
            get => _backupBeforeCleanFlash;
            set
            {
                if (!SetField(ref _backupBeforeCleanFlash, value)) return;
                try
                {
                    Properties.Settings.Default.BackupBeforeCleanFlash = value;
                    Properties.Settings.Default.Save();
                }
                catch (Exception ex) { _logger.Debug("BackupBeforeCleanFlash persist failed: {Message}", ex.Message); }
            }
        }

        public bool IsExpertMode
        {
            get => _isExpertMode;
            set
            {
                if (!SetField(ref _isExpertMode, value)) return;

                try
                {
                    Properties.Settings.Default.ExpertMode = value;
                    Properties.Settings.Default.Save();
                }
                catch (Exception ex)
                {
                    _logger.Debug("Failed to save expert mode: {Message}", ex.Message);
                }

                OnPropertyChanged(nameof(IsExpertMode));
                OnPropertyChanged(nameof(IsSimpleMode));
                OnPropertyChanged(nameof(RomRouteBannerVisibility));
                OnPropertyChanged(nameof(AdvancedVisibility));
                OnPropertyChanged(nameof(SimpleWipeVisibility));
                OnPropertyChanged(nameof(SimplePlanVisibility));
                OnPropertyChanged(nameof(FlashActionLabel));
                RaiseRomPlan();
                RefreshButtonStates();
            }
        }

        public Visibility AdvancedVisibility => _isExpertMode ? Visibility.Visible : Visibility.Collapsed;
        public Visibility SimplePlanVisibility => _isExpertMode ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>Bindable inverse of IsExpertMode for the segmented mode switch.</summary>
        public bool IsSimpleMode
        {
            get => !_isExpertMode;
            set { if (value && _isExpertMode) IsExpertMode = false; }
        }

        // ==================== Plan chips (THE PLAN card, Simple mode) ====================
        private string _romPlanPartitionsChip = string.Empty;
        public string RomPlanPartitionsChip { get => _romPlanPartitionsChip; private set { if (SetField(ref _romPlanPartitionsChip, value)) OnPropertyChanged(nameof(RomPlanPartitionsVisibility)); } }
        public Visibility RomPlanPartitionsVisibility => string.IsNullOrEmpty(_romPlanPartitionsChip) ? Visibility.Collapsed : Visibility.Visible;

        private string _romPlanWipeChip = string.Empty;
        public string RomPlanWipeChip { get => _romPlanWipeChip; private set => SetField(ref _romPlanWipeChip, value); }

        private string _romPlanAfterChip = string.Empty;
        public string RomPlanAfterChip { get => _romPlanAfterChip; private set => SetField(ref _romPlanAfterChip, value); }

        // The slot the write will target. Simple mode showed no slot at all,
        // which is the one fact an A/B flash depends on.
        private string _romPlanSlotChip = string.Empty;
        public string RomPlanSlotChip { get => _romPlanSlotChip; private set => SetField(ref _romPlanSlotChip, value); }

        // A full ROM installed dirty only works when the package is an update of
        // the ROM already on the phone. The package's family lives inside
        // payload.bin and cannot be read without a full extraction, so this states
        // what to check instead of guessing a family.
        public string RomWipeCaution =>
            !ChkWipeDataBeforeFlash && RomIsPayloadOta && !string.IsNullOrWhiteSpace(SelectedFilePath)
                ? "DIRTY keeps your apps and settings, and only works when this package is an update of the ROM " +
                  "already on the phone. Coming from stock HyperOS/MIUI or a different ROM? Choose CLEAN — the " +
                  "phone will not boot otherwise."
                : string.Empty;

        public Visibility RomWipeCautionVisibility =>
            string.IsNullOrEmpty(RomWipeCaution) ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>Refresh the plan sentence and its fact chips together.</summary>
        private void RaiseRomPlan()
        {
            OnPropertyChanged(nameof(RomPlanSummary));

            if (RomIsPayloadOta)
                RomPlanPartitionsChip = "STAGE 1 WRITES: " + string.Join(" · ", PayloadStage1Partitions);
            else if (_romInstallMethod == RomInstallMethod.FastbootFlash && _romPlanPartitions != null && _romPlanPartitions.Length > 0)
                RomPlanPartitionsChip = "WRITES: " + string.Join(" · ", _romPlanPartitions);
            else
                RomPlanPartitionsChip = string.Empty;

            RomPlanWipeChip = ChkWipeDataBeforeFlash ? "CLEAN INSTALL — DATA ERASED" : "KEEPS YOUR DATA";

            OnPropertyChanged(nameof(RomWipeCaution));
            OnPropertyChanged(nameof(RomWipeCautionVisibility));

            // No device means no slot verdict: the chip says so instead of
            // claiming "NO A/B SLOTS" from an unreadable answer.
            RomPlanSlotChip = Utilities.DeviceStateRules.PlanSlotChip(
                DeviceConnected, IsAbDevice, RomIsPayloadOta, _currentActiveSlot);

            RomPlanAfterChip = RomIsPayloadOta
                ? "AFTER ROM: REBOOTS ITSELF"
                : "AFTER: STAYS IN FASTBOOT";
        }

        /// <summary>What the ROM tab's primary action is going to do.</summary>
        public string RomPlanSummary
        {
            get
            {
                if (string.IsNullOrWhiteSpace(SelectedFilePath))
                    return "Choose a package and the app will state exactly what it writes.";

                // A package that has to install itself from recovery is described by
                // its route, not by a partition list it will never honour.
                if (RomIsPayloadOta)
                    return "Two-stage install: vendor_boot and recovery are flashed over fastboot, the device " +
                           "reboots to recovery, and the package is sideloaded so its installer writes " +
                           "everything else — system, vendor, product, boot and init_boot.";
                if (_romInstallMethod == RomInstallMethod.Sideload)
                    return "This package is applied from recovery. Use INSTALL FROM RECOVERY below.";

                if (_romInstallMethod == RomInstallMethod.Unsupported)
                    return _romPlanNote;

                var data = ChkWipeDataBeforeFlash ? "erases all data" : "keeps your data";
                var after = "stays in fastboot";

                if (RomFlashesWholePackage)
                    return $"This writes every image in the package — a full firmware install — {data}, then {after}.";

                var parts = GetFlashPartitions();
                if (parts.Count == 0) return _romPlanNote;

                var slot = SlotChoice == "Auto" ? "active slot"
                    : SlotChoice == "Both" ? "both slots"
                    : $"slot {SlotChoice}";

                return $"This writes {string.Join(", ", parts)} only to the {slot}, {data}, then {after}.";
            }
        }

        /// <summary>
        /// The single source of truth for what a flash writes: what the package
        /// itself declares, or — in Expert mode — the partition check boxes.
        /// Nothing is ever assumed from a saved selection the package contradicts.
        /// A payload ROM asks for its whole boot chain; payload-dumper extracts
        /// whichever of those the payload actually carries.
        /// </summary>
        public List<string> GetFlashPartitions()
        {
            if (_isExpertMode) return GetSelectedPartitions();
            if (RomIsPayloadOta) return PayloadStage1Partitions.ToList();
            return _romPlanPartitions.ToList();
        }

        private void ResetRomChecks()
        {
            _romDeviceIdentifiers = new string[0];
            _romPlanPartitions = new string[0];
            _romKind = RomPackageKind.Unknown;
            _romInstallMethod = RomInstallMethod.None;
            _romKindDisplay = string.Empty;
            _romPlanNote = string.Empty;
            _romChecksumState = ChecksumState.Unknown;
            RomIntegrityText = string.Empty;
            RomIntegrityBrush = null;
            RaiseRomGate();
        }

        private void RaiseRomGate()
        {
            OnPropertyChanged(nameof(RomRouteBannerVisibility));
            OnPropertyChanged(nameof(RomDeviceTargets));
            OnPropertyChanged(nameof(RomDeviceMismatch));
            OnPropertyChanged(nameof(RomCompatibilityText));
            OnPropertyChanged(nameof(RomCompatibilityBrush));
            OnPropertyChanged(nameof(RomCompatibilityVisibility));
            OnPropertyChanged(nameof(RomIntegrityVisibility));
            OnPropertyChanged(nameof(RomPackageNote));
            OnPropertyChanged(nameof(RomKindDisplay));
            OnPropertyChanged(nameof(RomPlanNote));
            OnPropertyChanged(nameof(RomKindVisibility));
            OnPropertyChanged(nameof(RomKindBrush));
            OnPropertyChanged(nameof(RomNeedsSideload));
            OnPropertyChanged(nameof(RomFlashesWholePackage));
            OnPropertyChanged(nameof(RomIsPayloadOta));
            OnPropertyChanged(nameof(RomFastbootNotApplicable));
            OnPropertyChanged(nameof(RomRouteVisibility));
            OnPropertyChanged(nameof(RomRouteHeadline));
            OnPropertyChanged(nameof(RomRouteText));
            OnPropertyChanged(nameof(RomSideloadVisibility));
            RaiseRomPlan();
            OnPropertyChanged(nameof(FlashActionLabel));
            RefreshButtonStates();
        }

        private void SetRomIntegrity(ChecksumState state, string text)
        {
            _romChecksumState = state;
            RomIntegrityText = text;
            RomIntegrityBrush = state == ChecksumState.Verified ? GateOk
                : state == ChecksumState.Mismatch ? GateBad
                : GateWarn;
            OnPropertyChanged(nameof(RomIntegrityVisibility));
            RefreshButtonStates();
        }

        private async Task RunChecksumVerificationAsync(string filePath, string algorithm, string expected, string origin)
        {
            SetRomIntegrity(ChecksumState.Verifying, $"Verifying {algorithm} from {origin}…");
            Log($"[Checksum] Calculating {algorithm} for {Path.GetFileName(filePath)} ({origin})…");

            try
            {
                // Hash off the UI thread and show the percent: a multi-GB ROM
                // used to sit on "Verifying…" with no movement for minutes.
                Action<double> onProgress = p =>
                {
                    var text = $"Verifying {algorithm} from {origin}… {(int)p}%";
                    var app = System.Windows.Application.Current;
                    if (app?.Dispatcher != null) app.Dispatcher.BeginInvoke(new Action(() => RomIntegrityText = text));
                };
                var actual = await _romValidator.CalculateHashAsync(filePath, algorithm, onProgress);

                // The user may have picked another file while the hash was running.
                if (!string.Equals(filePath, SelectedFilePath, StringComparison.OrdinalIgnoreCase))
                    return;

                if (string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    SetRomIntegrity(ChecksumState.Verified, $"✓ {algorithm} verified ({origin})");
                    ShowToast("Success", "Checksum verified", $"{algorithm} check passed ({origin}).");
                    Log($"[✓] Checksum verified ({algorithm}): {actual}");
                }
                else
                {
                    SetRomIntegrity(ChecksumState.Mismatch, $"✗ {algorithm} mismatch — this is not the published file");
                    ShowToast("Error", "Checksum mismatch", "The ROM does not match its published checksum — re-download it.");
                    Log($"[ERROR] Checksum mismatch: expected {expected}, file is {actual}. Re-download the ROM before flashing.");
                }
            }
            catch (Exception ex)
            {
                SetRomIntegrity(ChecksumState.Unknown, "Checksum check failed — see LOGS");
                Log($"[ERROR] Checksum verification failed: {ex.Message}");
            }
        }

        public bool AdditionalFlashEnabled => !IsFlashing && IsFastbootMode;
        public string AdditionalFlashReason =>
            BusyReason() ?? (IsFastbootMode
                ? "Flash extra image files (name each file after its partition)"
                : "Requires the device in fastboot/bootloader mode");

        public bool RebootRecoveryEnabled => !IsFlashing && (IsFastbootMode || _currentPhoneMode == DeviceMode.AdbSystem);
        public string RebootRecoveryReason =>
            BusyReason() ?? ((IsFastbootMode || _currentPhoneMode == DeviceMode.AdbSystem)
                ? "Reboot the device to recovery"
                : "Requires a connected device in fastboot or ADB mode");

        public bool WipeCacheEnabled => !IsFlashing &&
            (IsFastbootMode || RecoveryInRecoveryMode ||
             _currentPhoneMode == DeviceMode.AdbSystem || _currentPhoneMode == DeviceMode.AdbRecovery);
        public string WipeCacheReason =>
            BusyReason() ?? (RecoveryInRecoveryMode
                ? "Wipe cache + dalvik via the twrp CLI"
                : IsFastbootMode
                    ? "Wipe the cache partition via fastboot"
                    : "Reboots to the bootloader first, then wipes cache via fastboot");

        public bool FinishRebootEnabled => RebootRecoveryEnabled || RecoveryInRecoveryMode;
        public string FinishRebootReason =>
            RecoveryInRecoveryMode
                ? "Reboots the system via the twrp CLI (TWRP does not reboot on its own)"
                : RebootRecoveryReason;

        public bool SideloadEnabled => !IsFlashing &&
            (_currentPhoneMode == DeviceMode.Sideload || _currentPhoneMode == DeviceMode.AdbRecovery ||
             _currentPhoneMode == DeviceMode.AdbSystem || IsFastbootMode);
        public string SideloadReason =>
            BusyReason() ?? (_currentPhoneMode == DeviceMode.Sideload
                ? "Apply a ZIP package via ADB sideload"
                : _currentPhoneMode == DeviceMode.AdbRecovery || _currentPhoneMode == DeviceMode.AdbSystem || IsFastbootMode
                    ? "Select a ZIP — the app will reboot through recovery into sideload automatically"
                    : "Requires a connected device (system, recovery, sideload, or fastboot)");

        public bool CanClearCompletedJobs => !IsFlashing &&
            BatchOperationManager.Instance.JobQueue.Any(j =>
                j.Status == RomFlashJob.JobStatus.Completed ||
                j.Status == RomFlashJob.JobStatus.Failed ||
                j.Status == RomFlashJob.JobStatus.Cancelled);

        /// <summary>
        /// ABORT only has work while a queue run is active: an enabled-looking
        /// button that does nothing reads as broken.
        /// </summary>
        public bool CanAbortBatch => IsFlashing &&
            BatchOperationManager.Instance.JobQueue.Any(j =>
                j.Status == RomFlashJob.JobStatus.Queued ||
                j.Status == RomFlashJob.JobStatus.Running);

        public bool ProcessBatchEnabled => !IsFlashing &&
            BatchOperationManager.Instance.GetQueuedJobCount() > 0 && (IsFastbootMode || IsModeAdb);
        public string ProcessBatchReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (BatchOperationManager.Instance.GetQueuedJobCount() == 0) return "The batch queue is empty";
                if (!IsFastbootMode && !IsModeAdb) return "Requires a connected device";
                return "Process all queued jobs sequentially";
            }
        }

        /// <summary>
        /// Re-raise every button-state property (called whenever any input to
        /// the state machine changes: mode, flashing, lock state, selection).
        /// </summary>
        // ==================== Easy Flow · step trail ====================
        // Five stages the session walks through: CONNECT · MODE · FILE ·
        // FLASH · FINISH. States recompute on every RefreshButtonStates call;
        // done steps turn green, the current one carries the red accent.
        public class StepTrailItem : ViewModelBase
        {
            public string Label { get; set; }
            private string _state = "Pending";
            public string State { get => _state; set => SetField(ref _state, value); }   // Done / Current / Pending
            public bool IsFirst { get; set; }
        }

        public ObservableCollection<StepTrailItem> StepTrailSteps { get; private set; }

        private string _stepTrailHint = "";
        public string StepTrailHint { get => _stepTrailHint; private set => SetField(ref _stepTrailHint, value); }

        private void InitStepTrail()
        {
            StepTrailSteps = new ObservableCollection<StepTrailItem>
            {
                new StepTrailItem { Label = "CONNECT", IsFirst = true },
                new StepTrailItem { Label = "MODE" },
                new StepTrailItem { Label = "FILE" },
                new StepTrailItem { Label = "FLASH" },
                new StepTrailItem { Label = "EXTRAS" },
                new StepTrailItem { Label = "FINISH" },
            };
            UpdateStepTrail();
        }

        private void UpdateStepTrail()
        {
            if (StepTrailSteps == null) return;

            bool connected = !string.IsNullOrWhiteSpace(CurrentDeviceSerial) &&
                _currentPhoneMode != DeviceMode.Disconnected;
            bool usableMode = connected && _currentPhoneMode != DeviceMode.Unauthorized && _currentPhoneMode != DeviceMode.Edl;
            bool fileStaged = !string.IsNullOrWhiteSpace(_recoveryFilePath) || !string.IsNullOrWhiteSpace(SelectedFilePath);
            bool flashDone = _payloadStage >= 2 ||
                (!_lastFlashFailed && !string.IsNullOrWhiteSpace(_lastFlashSummary));
            bool sessionDone = !_payloadSessionActive && !_romInstallWaitingRecovery && flashDone &&
                _currentPhoneMode == DeviceMode.AdbSystem;

            var state = new[] { "Pending", "Pending", "Pending", "Pending", "Pending", "Pending" };

            if (connected) state[0] = "Done"; else state[0] = "Current";

            if (!connected)
            {
                /* CONNECT stays current; everything after stays pending */
            }
            else if (!usableMode)
            {
                state[1] = "Current";
            }
            else
            {
                state[1] = "Done";
                if (!fileStaged) state[2] = "Current";
                else
                {
                    state[2] = "Done";
                    if (IsFlashing) state[3] = "Current";
                    else if (flashDone) state[3] = "Done";
                    else state[3] = "Current";

                    if (flashDone)
                    {
                        // EXTRAS: the add-on decision. Current while the session
                        // is still driving the phone (ROM applying, waiting for
                        // recovery, or the user flashing/skipping extras); done
                        // once the extras decision is made (session over — the
                        // user either applied extras or skipped to system).
                        bool sessionActive = _payloadSessionActive || _romInstallWaitingRecovery;
                        state[4] = sessionActive ? "Current" : "Done";

                        // FINISH: current while the phone boots into the new
                        // system after the session ended; done when it's up.
                        if (sessionActive) state[5] = "Pending";
                        else state[5] = sessionDone ? "Done" : "Current";
                    }
                }
            }

            for (int i = 0; i < StepTrailSteps.Count; i++)
                StepTrailSteps[i].State = state[i];

            // One hint at a time: the most useful next physical action.
            string hint;
            if (_currentPhoneMode == DeviceMode.Edl)
                hint = "The device is in EMERGENCY DOWNLOAD (9008) — see the LOGS tab.";
            else if (_currentPhoneMode == DeviceMode.Unauthorized)
                hint = "Accept the USB debugging prompt on the phone screen.";
            else if (!connected)
                hint = "Connect the device with USB debugging enabled.";
            else if (IsFlashing)
                hint = "Keep the cable connected — do not unplug during the operation.";
            else if (_payloadSessionActive || _romInstallWaitingRecovery)
                hint = _currentPhoneMode == DeviceMode.Sideload
                    ? "The package is installing — follow the phone's progress."
                    : "Waiting for the device to reach recovery — keep the cable connected.";
            else if (_currentPhoneMode == DeviceMode.AdbRecovery && RecoveryInRecoveryMode && flashDone)
                hint = "Extras step: flash GAPPS, Magisk or other zips on ADDITIONAL FILES — or FINISH & REBOOT to skip.";
            else if (_currentPhoneMode == DeviceMode.AdbRecovery && RecoveryInRecoveryMode)
                hint = "Recovery session active — sideload or flash from the ADDITIONAL FILES tab.";
            else if (!fileStaged && usableMode)
                hint = "Add a ROM or file on the FLASH ROM / ADDITIONAL FILES tabs.";
            else if (usableMode)
                hint = "Ready — the app chains reboots between modes automatically.";
            else
                hint = "";
            StepTrailHint = hint;
        }

        private void RefreshButtonStates()
        {
            UpdateStepTrail();
            RaiseRomPlan();
            OnPropertyChanged(nameof(RebootBootloaderEnabled));
            OnPropertyChanged(nameof(RebootBootloaderReason));
            OnPropertyChanged(nameof(SaveStockBootImageEnabled));
            OnPropertyChanged(nameof(SaveStockBootImageReason));
            OnPropertyChanged(nameof(GuidedRootEnabled));
            OnPropertyChanged(nameof(GuidedRootReason));
            OnPropertyChanged(nameof(UnrootEnabled));
            OnPropertyChanged(nameof(UnrootReason));
            OnPropertyChanged(nameof(FlashEnabled));
            OnPropertyChanged(nameof(FlashReason));
            OnPropertyChanged(nameof(AdditionalFlashEnabled));
            OnPropertyChanged(nameof(AdditionalFlashReason));
            OnPropertyChanged(nameof(RebootRecoveryEnabled));
            OnPropertyChanged(nameof(RebootRecoveryReason));
            OnPropertyChanged(nameof(WipeCacheEnabled));
            OnPropertyChanged(nameof(WipeCacheReason));
            OnPropertyChanged(nameof(FinishRebootEnabled));
            OnPropertyChanged(nameof(FinishRebootReason));
            OnPropertyChanged(nameof(SideloadEnabled));
            OnPropertyChanged(nameof(SideloadReason));
            OnPropertyChanged(nameof(RecoveryZipSideloadEnabled));
            OnPropertyChanged(nameof(RecoveryZipSideloadReason));
            OnPropertyChanged(nameof(ProcessBatchEnabled));
            OnPropertyChanged(nameof(ProcessBatchReason));
            OnPropertyChanged(nameof(CanClearCompletedJobs));
            OnPropertyChanged(nameof(CanAbortBatch));
            OnPropertyChanged(nameof(EnterSideloadEnabled));
            OnPropertyChanged(nameof(EnterSideloadReason));
            OnPropertyChanged(nameof(AdditionalZipActionEnabled));
            OnPropertyChanged(nameof(AdditionalZipActionReason));
            OnPropertyChanged(nameof(AdditionalZipIsRomUpdate));
            OnPropertyChanged(nameof(AdditionalImageActionEnabled));
            OnPropertyChanged(nameof(AdditionalImageActionReason));
            OnPropertyChanged(nameof(AdditionalImagePartition));
            OnPropertyChanged(nameof(EffectiveAdditionalImagePartition));
            OnPropertyChanged(nameof(AdditionalImageIsRecovery));
            OnPropertyChanged(nameof(AdditionalRecoveryVisibility));
            OnPropertyChanged(nameof(AdditionalPlainImageVisibility));
            OnPropertyChanged(nameof(AdditionalRootImageText));
            OnPropertyChanged(nameof(AdditionalRootImageVisibility));
            OnPropertyChanged(nameof(RootingGuideVisibility));
            OnPropertyChanged(nameof(StagedFileExplanation));
            OnPropertyChanged(nameof(StagedFileActionsVisibility));
            OnPropertyChanged(nameof(RecoveryToolsVisibility));
            OnPropertyChanged(nameof(BootRecoveryImageEnabled));
            OnPropertyChanged(nameof(BootRecoveryImageReason));
            OnPropertyChanged(nameof(FlashRecoveryImageEnabled));
            OnPropertyChanged(nameof(FlashRecoveryImageReason));
            OnPropertyChanged(nameof(RecoveryZipCliVisibility));
            OnPropertyChanged(nameof(RecoveryImageCliVisibility));
            OnPropertyChanged(nameof(RecoveryCliInstallEnabled));
            OnPropertyChanged(nameof(RecoveryCliInstallReason));
            OnPropertyChanged(nameof(RecoveryCliFlashImageEnabled));
            OnPropertyChanged(nameof(RecoveryCliFlashImageReason));
            OnPropertyChanged(nameof(RecoveryStockRestoreEnabled));
            OnPropertyChanged(nameof(CriticalBackupEnabled));
            OnPropertyChanged(nameof(CriticalBackupReason));
            OnPropertyChanged(nameof(UpdateDownloadEnabled));
            OnPropertyChanged(nameof(UpdateDownloadReason));
            OnPropertyChanged(nameof(VerifyRootEnabled));
            OnPropertyChanged(nameof(VerifyRootReason));
            OnPropertyChanged(nameof(ManagerAppActionEnabled));
            OnPropertyChanged(nameof(ManagerAppActionReason));
            OnPropertyChanged(nameof(ManagerAppActionVisible));
            OnPropertyChanged(nameof(RootingGuideVisibility));
            OnPropertyChanged(nameof(VerifyRootReason));
            OnPropertyChanged(nameof(RecoveryBothSlotsVisibility));
            OnPropertyChanged(nameof(RecoveryBothSlotsEnabled));
            OnPropertyChanged(nameof(RecoveryBothSlotsReason));
            OnPropertyChanged(nameof(RecoveryStockRestoreReason));
            OnPropertyChanged(nameof(RecoveryBackupText));
            OnPropertyChanged(nameof(RecoveryBackupVisibility));
            var scanKey = _currentPhoneMode + "|" + (CurrentDeviceSerial ?? string.Empty);
            if (scanKey != _backupScanKey)
            {
                _backupScanKey = scanKey;
                ScanRecoveryBackup();
                ScanCriticalBackup();
            }
            OnPropertyChanged(nameof(CriticalBackupStampDisplay));
            OnPropertyChanged(nameof(EraseFrpEnabled));
            OnPropertyChanged(nameof(EraseFrpReason));
            OnPropertyChanged(nameof(EraseMetadataEnabled));
            OnPropertyChanged(nameof(EraseMetadataReason));
            OnPropertyChanged(nameof(EraseMiscEnabled));
            OnPropertyChanged(nameof(EraseMiscReason));
            OnPropertyChanged(nameof(SwitchSlotEnabled));
            OnPropertyChanged(nameof(SwitchSlotReason));
            OnPropertyChanged(nameof(BootFastbootdEnabled));
            OnPropertyChanged(nameof(BootFastbootdReason));
            OnPropertyChanged(nameof(RecoveryTwrpBackupVisibility));
            OnPropertyChanged(nameof(RecoveryTwrpBackupEnabled));
            OnPropertyChanged(nameof(RecoveryTwrpBackupReason));
            OnPropertyChanged(nameof(RecoveryTwrpRestoreEnabled));
            OnPropertyChanged(nameof(RecoveryTwrpRestoreReason));
            OnPropertyChanged(nameof(RebootSystemEnabled));
            OnPropertyChanged(nameof(RebootSystemReason));
            OnPropertyChanged(nameof(FactoryWipeEnabled));
            OnPropertyChanged(nameof(FactoryWipeReason));
            OnPropertyChanged(nameof(RomSideloadEnabled));
            OnPropertyChanged(nameof(RomSideloadReason));
        }

        public string SelectedFilePath
        {
            get => _selectedFilePath;
            set
            {
                if (SetField(ref _selectedFilePath, value))
                {
                    // A new file has not been checked yet; ValidateAndSelectRomAsync
                    // fills these in straight afterwards.
                    RomFileSizeDisplay = string.Empty;
                    ResetRomChecks();
                    OnPropertyChanged(nameof(RomFileName));
                    OnPropertyChanged(nameof(RomIsFileLoaded));
                    OnPropertyChanged(nameof(RomFileLoadedVisibility));
                    OnPropertyChanged(nameof(RomFileEmptyVisibility));
                    OnPropertyChanged(nameof(RomFileStagedVisibility));
                }
            }
        }

        // ==================== File card (drop zone, loaded state) ====================
        public bool RomIsFileLoaded => !string.IsNullOrWhiteSpace(SelectedFilePath);
        public Visibility RomFileLoadedVisibility => RomIsFileLoaded ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>The plan, the data choice and INSTALL ROM mean nothing until a
        /// package is staged — they stay hidden so the empty tab shows one
        /// job: ADD A FILE. They appear the moment a file is picked.</summary>
        public Visibility RomFileStagedVisibility => RomIsFileLoaded ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RomFileEmptyVisibility => RomIsFileLoaded ? Visibility.Collapsed : Visibility.Visible;
        public string RomFileName => RomIsFileLoaded ? Path.GetFileName(SelectedFilePath) : "";

        private string _romFileSizeDisplay = string.Empty;
        public string RomFileSizeDisplay
        {
            get => _romFileSizeDisplay;
            private set
            {
                if (SetField(ref _romFileSizeDisplay, value))
                    OnPropertyChanged(nameof(RomFileSizeVisibility));
            }
        }
        public Visibility RomFileSizeVisibility => string.IsNullOrEmpty(_romFileSizeDisplay) ? Visibility.Collapsed : Visibility.Visible;

        public bool ChkDtbo
        {
            get => _chkDtbo;
            set { if (SetField(ref _chkDtbo, value)) { SavePartitionsSetting(); RefreshButtonStates(); } }
        }

        public bool ChkInitBoot
        {
            get => _chkInitBoot;
            set { if (SetField(ref _chkInitBoot, value)) { SavePartitionsSetting(); RefreshButtonStates(); } }
        }

        public bool ChkVendorBoot
        {
            get => _chkVendorBoot;
            set { if (SetField(ref _chkVendorBoot, value)) { SavePartitionsSetting(); RefreshButtonStates(); } }
        }

        public bool ChkRecovery
        {
            get => _chkRecovery;
            set { if (SetField(ref _chkRecovery, value)) { SavePartitionsSetting(); RefreshButtonStates(); } }
        }

        public bool ChkBoot
        {
            get => _chkBoot;
            set { if (SetField(ref _chkBoot, value)) { SavePartitionsSetting(); RefreshButtonStates(); } }
        }

        // ==================== Per-slot target selection ====================
        private string _slotChoice = "Auto";
        public string SlotChoice
        {
            get => _slotChoice;
            private set
            {
                if (SetField(ref _slotChoice, value))
                {
                    OnPropertyChanged(nameof(SlotAuto));
                    OnPropertyChanged(nameof(SlotA));
                    OnPropertyChanged(nameof(SlotB));
                    OnPropertyChanged(nameof(SlotBoth));
                    RaiseRomPlan();
                    Log($"[Slot] Stage-1 boot-chain slot: {(value == "Auto" ? "auto (active slot)" : value)}" +
                        " — a payload ROM's stage 2 installs to the inactive slot and switches to it.");
                }
            }
        }

        public bool SlotAuto { get => _slotChoice == "Auto"; set { if (value) SlotChoice = "Auto"; } }
        public bool SlotA { get => _slotChoice == "A"; set { if (value) SlotChoice = "A"; } }
        public bool SlotB { get => _slotChoice == "B"; set { if (value) SlotChoice = "B"; } }
        public bool SlotBoth { get => _slotChoice == "Both"; set { if (value) SlotChoice = "Both"; } }

        // ==================== P1: custom recovery (TWRP / OrangeFox) ====================

        // True when the added .img looks like a custom recovery image
        // (TWRP / OrangeFox / a plain recovery.img). Such images offer a
        // temporary BOOT that writes nothing, next to the permanent flash.
        public bool AdditionalImageIsRecovery
        {
            get
            {
                var name = System.IO.Path.GetFileNameWithoutExtension(_recoveryFilePath ?? "") ?? "";
                var n = name.ToLowerInvariant();
                return n.Contains("twrp") || n.Contains("orangefox") || n.Contains("ofx") || n.Contains("recovery");
            }
        }
        public Visibility AdditionalRecoveryVisibility =>
            AdditionalImageChosenVisibility == Visibility.Visible && AdditionalImageIsRecovery
                ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AdditionalPlainImageVisibility =>
            AdditionalImageChosenVisibility == Visibility.Visible && !AdditionalImageIsRecovery
                ? Visibility.Visible : Visibility.Collapsed;

        // BOOT RECOVERY: `fastboot boot <img>` runs the recovery once without
        // writing anything — the safest way to use TWRP/OrangeFox.
        public bool BootRecoveryImageEnabled => !IsFlashing && AdditionalImageIsRecovery &&
            !string.IsNullOrWhiteSpace(_recoveryFilePath) && File.Exists(_recoveryFilePath) &&
            IsFastbootMode && _currentLockStatus == "Unlocked";
        public string BootRecoveryImageReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (string.IsNullOrWhiteSpace(_recoveryFilePath) || !File.Exists(_recoveryFilePath))
                    return "Add a custom recovery image (drag & drop or browse)";
                if (!AdditionalImageIsRecovery)
                    return "The added image is not a recovery image — use FLASH IMAGE";
                if (!IsFastbootMode)
                    return _currentPhoneMode == DeviceMode.AdbRecovery
                        ? "The recovery is already running — reboot to bootloader to swap it"
                        : "Reboot to bootloader — the recovery boots over fastboot";
                if (_currentLockStatus == "Locked") return "Bootloader is locked — unlocking is required";
                if (_currentLockStatus != "Unlocked") return "Bootloader lock state unknown — cannot verify the unlock";
                return "Runs the recovery once — nothing is written; a normal reboot restores the previous recovery";
            }
        }

        // FLASH RECOVERY (persistent): fine on devices with a dedicated
        // recovery partition; on A/B devices the recovery ramdisk lives in
        // boot/vendor_boot, so this is refused with guidance.
        public bool FlashRecoveryImageEnabled => !IsFlashing && AdditionalImageIsRecovery &&
            !string.IsNullOrWhiteSpace(_recoveryFilePath) && File.Exists(_recoveryFilePath) &&
            IsFastbootMode && _currentLockStatus == "Unlocked" && !IsAbDevice;
        public string FlashRecoveryImageReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!AdditionalImageIsRecovery) return "The added image is not a recovery image";
                if (!IsFastbootMode) return "Reboot to bootloader first";
                if (_currentLockStatus != "Unlocked") return "Bootloader must be unlocked";
                if (IsAbDevice)
                    return "A/B devices have no separate recovery partition — boot the recovery temporarily instead; installing it permanently is done from inside TWRP (Install Recovery Ramdisk)";
                return "Writes the recovery permanently to the 'recovery' partition";
            }
        }

        // An A/B device exposes an active slot; a dedicated-recovery device
        // reports no slot at all.
        public bool IsAbDevice =>
            _currentActiveSlot != "Unknown" &&
            !string.IsNullOrWhiteSpace(_currentActiveSlot);

        public async System.Threading.Tasks.Task BootRecoveryImageAsync()
        {
            if (IsFlashing || !BootRecoveryImageEnabled) return;
            var path = _recoveryFilePath;
            SetBusyOverlayTitle("BOOTING RECOVERY IMAGE");
            IsFlashing = true;
            StartFlashStopwatch();
            SetFlashPhase("Done", "Done", "Done", "Active", "WRITE");
            try
            {
                Log("[Recovery] Temporarily booting " + System.IO.Path.GetFileName(path) +
                    " — nothing is written to the device.");
                var bootRun = await GetCombinedToolOutputAsync(
                    ToolPathResolver.GetToolPath("fastboot"),
                    "-s \"" + CurrentDeviceSerial + "\" boot \"" + path + "\"",
                    TimeSpan.FromSeconds(60), AbortToken);
                var ok = !bootRun.TimedOut && (bootRun.Says("OKAY") || bootRun.Says("booting"));
                Log("[Recovery] " + (ok ? "Recovery is booting. The monitor picks it up as ADB (Recovery) in a few seconds."
                                        : "Temporary recovery boot failed — if the device loops back to the bootloader, flash a vbmeta with verity disabled and try again."));
                ShowToast(ok ? "Info" : "Error", ok ? "Recovery booting (temporary)" : "Boot failed",
                    ok ? "Nothing was written — a normal reboot restores the previous recovery."
                       : "The recovery image could not be booted — check the log.");
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
                SetFlashPhase("Done", "Done", "Done", "Done", indeterminate: false);
                RefreshButtonStates();
            }
        }

        public async System.Threading.Tasks.Task FlashRecoveryImageAsync()
        {
            if (IsFlashing || !FlashRecoveryImageEnabled) return;
            var path = _recoveryFilePath;
            if (IsAbDevice)
            {
                Log("[Recovery] A/B device — there is no separate recovery partition to flash. " +
                    "Boot the recovery temporarily instead; installing it permanently is done from inside TWRP.");
                ShowToast("Info", "A/B device", "No recovery partition exists — use BOOT RECOVERY (temporary).");
                return;
            }
            // Safety net: pull the current stock recovery first. If it cannot
            // be backed up, the user decides whether to continue unprotected.
            var backedUp = await BackupStockRecoveryAutoAsync(CurrentDeviceSerial);
            if (!backedUp)
            {
                var proceed = await System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                    Dialogs.ConfirmDialog.Show(
                        System.Windows.Application.Current?.MainWindow,
                        "BACKUP FAILED",
                        "The stock recovery could not be backed up." + "\n" +
                        "Without a backup there is no way back if the custom recovery fails to load." + "\n\n" +
                        "Continue anyway?",
                        "CONTINUE ANYWAY", "CANCEL", danger: true));
                if (!proceed)
                {
                    Log("[Backup] User cancelled the flash — no backup, no write.");
                    return;
                }
            }
            IsFlashing = true;
            StartFlashStopwatch();
            try
            {
                Log("[Recovery] Flashing " + System.IO.Path.GetFileName(path) + " -> recovery (persistent).");
                var result = await _flashService.FlashPartitionAsync(
                    CurrentDeviceSerial, "recovery", path, null, _cts?.Token ?? CancellationToken.None);
                if (result.Success)
                {
                    Log("[✓] Custom recovery installed. Use REBOOT TO RECOVERY to enter it.");
                    ShowToast("Success", "Recovery installed",
                        "A custom recovery is now permanent — use REBOOT TO RECOVERY.");
                }
                else
                {
                    Log("[ERROR] " + result.Message);
                    if (!string.IsNullOrWhiteSpace(result.TechnicalDetails)) Log("    " + result.TechnicalDetails);
                    ShowToast("Error", "Flash failed", result.Message);
                }
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
                RefreshButtonStates();
            }
        }

        // ==================== A/B: recovery repair — fetch, compare, flash both slots ====================
        // onyx (POCO F7) is an A/B device WITH a dedicated recovery partition.
        // When a sideloaded installer zip reports success but the device still
        // boots the old recovery, this action gathers evidence first: it
        // FETCHES the current recovery_a and hash-compares it with the zip's
        // recovery.img, then (with confirmation) writes the zip's image to
        // recovery_a AND recovery_b and re-fetches to verify the write landed.
        public bool RecoveryBothSlotsEnabled => !IsFlashing && IsAbDevice &&
            AdditionalZipIsRecoveryInstaller &&
            !string.IsNullOrWhiteSpace(_recoveryFilePath) && File.Exists(_recoveryFilePath);
        public string RecoveryBothSlotsReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (!IsAbDevice) return "Only for A/B devices";
                if (!AdditionalZipIsRecoveryInstaller) return "Add an OrangeFox/TWRP installer zip first";
                return "Checks what is really in the recovery partitions, then flashes the zip's recovery.img to BOTH slots (with write verification)";
            }
        }
        public System.Windows.Visibility RecoveryBothSlotsVisibility =>
            RecoveryBothSlotsEnabled ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        private static string Sha256OfFile(string path)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var stream = File.OpenRead(path))
                return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
        }

        // Deferred write verification: when fastboot fetch is unsupported, the
        // repair flash cannot be read back in fastboot. The expected hash is
        // kept here and verified over adb (dd) the next time the device
        // reaches a recovery with shell access.
        private string _pendingRecoveryVerifyHash;
        private string _pendingRecoveryVerifyPartition;

        /// <summary>
        /// Read a partition back from a recovery session via dd, pull the
        /// image over adb and hash-compare it with the expected value.
        /// </summary>
        private async System.Threading.Tasks.Task VerifyRecoveryReadbackViaAdbAsync(string partition, string expectedHash)
        {
            try
            {
                var adb = ToolPathResolver.GetToolPath("adb");
                var devPath = "/dev/block/by-name/" + partition;
                var remote = "/sdcard/srflasher-verify-" + partition + ".img";
                Log("[Verify] Reading " + partition + " back via dd (" + devPath + ")...");
                var dd = await GetToolTextAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell dd if=" + devPath + " of=" + remote,
                    TimeSpan.FromMinutes(5), AbortToken);
                Log("[Verify] dd: " + (string.IsNullOrWhiteSpace(dd) ? "(done)" : dd.Trim().Split('\n').LastOrDefault()?.Trim()));

                var dir = BackupDirForSerial(CurrentDeviceSerial);
                Directory.CreateDirectory(dir);
                var local = System.IO.Path.Combine(dir, partition + "-readback-verify.img");
                try { if (File.Exists(local)) File.Delete(local); } catch { }
                var pull = await GetToolTextAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" pull \"" + remote + "\" \"" + local + "\"",
                    TimeSpan.FromMinutes(5), AbortToken);
                // Clean the temp copy on the device either way.
                await GetCombinedToolOutputAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell rm -f \"" + remote + "\"",
                    TimeSpan.FromSeconds(15), AbortToken);

                if (!File.Exists(local) || new FileInfo(local).Length < 1024)
                {
                    Log("[Verify] " + partition + " readback unavailable (dd/pull failed) — write stays verified by fastboot OKAY only.");
                    return;
                }
                var actual = Sha256OfFile(local);
                if (actual == expectedHash)
                    Log("[✓] " + partition + " VERIFIED by dd readback — the image matches what was flashed.");
                else
                    Log("[ERROR] " + partition + " dd readback MISMATCH — the flashed image does not read back the same! (sha256 " +
                        actual.Substring(0, 16) + "…)");
                try { File.Delete(local); } catch { }
            }
            catch (Exception ex)
            {
                Log("[Verify] Readback verification could not run: " + ex.Message);
            }
        }

        private async System.Threading.Tasks.Task<string> FetchPartitionToTempAsync(string fastboot, string partition, string label)
        {
            var dir = BackupDirForSerial(CurrentDeviceSerial);
            Directory.CreateDirectory(dir);
            var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var file = System.IO.Path.Combine(dir, partition + "-" + label + "-" + stamp + ".img");
            try { if (File.Exists(file)) File.Delete(file); } catch { }
            var output = await GetToolTextAsync(fastboot,
                "-s \"" + CurrentDeviceSerial + "\" fetch " + partition + " \"" + file + "\"",
                TimeSpan.FromMinutes(6), AbortToken);
            var exists = File.Exists(file) && new FileInfo(file).Length > 1024;
            if (!exists)
            {
                var reason = (output ?? "").Trim();
                if (reason.Contains("does not support fetch") || reason.Contains("max-fetch-size"))
                    Log("[Repair] " + partition + " readback unavailable — this device's bootloader does not support 'fastboot fetch' (no max-fetch-size). " +
                        "Verification will rely on fastboot's OKAY, or a dd read from a recovery session.");
                else if (string.IsNullOrWhiteSpace(reason))
                    Log("[Repair] " + partition + " fetch produced no output — readback unavailable.");
                else
                    Log("[Repair] " + partition + " fetch failed: " + reason);
                try { if (File.Exists(file)) File.Delete(file); } catch { }
                return null;
            }
            return file;
        }

        public async System.Threading.Tasks.Task FlashRecoveryBothSlotsAsync()
        {
            if (IsFlashing || !RecoveryBothSlotsEnabled) return;

            var proceed = await System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                Dialogs.ConfirmDialog.Show(
                    System.Windows.Application.Current?.MainWindow,
                    "REPAIR RECOVERY (BOTH SLOTS)",
                    "This reads the current recovery_a, compares it with the zip's\n" +
                    "recovery.img, then flashes the zip's image to BOTH recovery\n" +
                    "partitions (recovery_a and recovery_b) and verifies the write.\n\n" +
                    "Use when a sideloaded installer did not replace the recovery.\n\n" +
                    "Continue?",
                    "CHECK + FLASH", "CANCEL", danger: true));
            if (!proceed) return;

            IsFlashing = true;
            StartFlashStopwatch();
            string extracted = null;
            var workDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SRFlasher", "recovery_repair");
            try
            {
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — check the LOGS tab.");
                    return;
                }
                var fastboot = ToolPathResolver.GetToolPath("fastboot");

                // Extract recovery.img from the zip (never flash the ZIP itself
                // via fastboot — the OrangeFox wiki forbids that).
                using (var archive = System.IO.Compression.ZipFile.OpenRead(_recoveryFilePath))
                {
                    var entry = archive.Entries.FirstOrDefault(en =>
                        en.Name.Equals("recovery.img", StringComparison.OrdinalIgnoreCase));
                    if (entry == null)
                    {
                        Log("[ERROR] The installer zip contains no recovery.img — " +
                            "download the separate .img build and flash it with FLASH RECOVERY (PERSISTENT) instead.");
                        ShowToast("Error", "No recovery.img in zip", "Use the .img build for repair flashing.");
                        return;
                    }
                    Directory.CreateDirectory(workDir);
                    extracted = System.IO.Path.Combine(workDir, "recovery.img");
                    System.IO.Compression.ZipFileExtensions.ExtractToFile(entry, extracted, overwrite: true);
                }
                var wantedHash = Sha256OfFile(extracted);
                Log("[Repair] Extracted recovery.img (" + (new FileInfo(extracted).Length / 1024 / 1024) + " MB) — sha256 " +
                    wantedHash.Substring(0, 16) + "…");

                // Evidence first: what is in recovery_a right now? The fetched
                // image is KEPT in the serial's backup folder — it is the
                // pre-repair state and the rollback image if anything goes wrong.
                var currentA = await FetchPartitionToTempAsync(fastboot, "recovery_a", "pre-repair");
                if (currentA != null)
                {
                    var currentHash = Sha256OfFile(currentA);
                    Log("[Repair] Pre-repair state saved to " + System.IO.Path.GetFileName(currentA) + " — keep it; it restores the old recovery via fastboot if ever needed.");
                    if (currentHash == wantedHash)
                        Log("[Repair] recovery_a ALREADY holds the OrangeFox image (hash match) — the sideload write DID land. " +
                            "If a reboot still shows the old recovery, the bootloader is loading the recovery from another partition (vendor_boot). Do not re-flash.");
                    else
                        Log("[Repair] recovery_a holds something DIFFERENT (sha256 " + currentHash.Substring(0, 16) + "…) — " +
                            "the sideload write did not stick. Flashing both slots now.");
                }
                else
                    Log("[Repair] Could not read the current recovery_a — no pre-repair comparison possible; flashing now.");

                var allOk = true;
                var verifiedAny = false;
                foreach (var partition in new[] { "recovery_a", "recovery_b" })
                {
                    Log("[Repair] Flashing recovery.img -> " + partition + "...");
                    var result = await _flashService.FlashPartitionAsync(
                        CurrentDeviceSerial, partition, extracted, null, _cts?.Token ?? CancellationToken.None);
                    if (result.Success)
                    {
                        Log("[✓] " + partition + " written (fastboot reported OKAY).");
                        // Verify the write landed by reading it back (kept as backup).
                        var verifyFile = await FetchPartitionToTempAsync(fastboot, partition, "repaired");
                        if (verifyFile != null)
                        {
                            var verifyHash = Sha256OfFile(verifyFile);
                            Log(verifyHash == wantedHash
                                ? "[✓] " + partition + " verified — readback matches the OrangeFox image (" + System.IO.Path.GetFileName(verifyFile) + ")."
                                : "[ERROR] " + partition + " readback MISMATCH — the write did not stick! (sha256 " + verifyHash.Substring(0, 16) + "…)");
                            if (verifyHash == wantedHash) verifiedAny = true;
                            else allOk = false;
                        }
                        else
                            Log("[Repair] " + partition + ": readback unavailable (fastboot fetch unsupported) — relying on fastboot's OKAY only.");
                    }
                    else
                    {
                        allOk = false;
                        Log("[ERROR] " + partition + ": " + result.Message);
                        if (!string.IsNullOrWhiteSpace(result.TechnicalDetails)) Log("    " + result.TechnicalDetails);
                    }
                }
                if (allOk)
                {
                    Log(verifiedAny
                        ? "[✓] Both recovery partitions now hold the OrangeFox image (verified by readback). Reboot to recovery to enter it."
                        : "[✓] Both recovery partitions flashed OKAY — fastboot fetch is unsupported here, so the write will be VERIFIED by dd readback the next time the device reaches recovery.");
                    if (!verifiedAny)
                    {
                        // Defer the readback verification to the next recovery
                        // session — dd over adb reads what actually boots.
                        _pendingRecoveryVerifyHash = wantedHash;
                        _pendingRecoveryVerifyPartition = "recovery_a";
                    }
                    ShowToast("Success", "Recovery repaired",
                        "recovery_a and recovery_b both flashed OKAY — REBOOT TO RECOVERY to enter it (and complete verification).");
                }
                else
                    ShowToast("Error", "Repair incomplete", "Not every partition was written — check the LOGS tab.");
            }
            catch (Exception ex)
            {
                Log("[ERROR] Recovery repair failed: " + ex.Message);
                ShowToast("Error", "Repair failed", ex.Message);
            }
            finally
            {
                try { if (Directory.Exists(workDir)) Directory.Delete(workDir, true); } catch { }
                IsFlashing = false;
                StopFlashStopwatch();
                RefreshButtonStates();
            }
        }

        /// <summary>
        /// Reboot to recovery, tolerating the recovery's own ADB authorization
        /// prompt: an "unauthorized" rejection retries for ~30 s while the
        /// user accepts the prompt on the phone screen.
        /// </summary>
        private async System.Threading.Tasks.Task<bool> RebootToRecoveryWithAuthRetryAsync()
        {
            var token = _cts?.Token ?? CancellationToken.None;
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                var rec = await _flashService.RebootViaAdbAsync(CurrentDeviceSerial, "recovery", token);
                if (rec.Success) return true;
                var lower = (rec.Message ?? "").ToLowerInvariant();
                if (!lower.Contains("unauthorized") && !lower.Contains("not authorized"))
                {
                    Log("[ERROR] Reboot to recovery failed: " + rec.Message);
                    return false;
                }
                if (attempt < 3)
                    Log("[Recovery] The recovery's ADB is not authorized — accept the debugging prompt on the phone screen. Retrying in 10 seconds (" + attempt + " of 3)...");
                await System.Threading.Tasks.Task.Delay(10000, token);
            }
            Log("[ERROR] The recovery ADB stayed unauthorized — accept the prompt on the phone screen, then use REBOOT TO RECOVERY.");
            return false;
        }

        // ==================== P3: direct-install routes via the twrp CLI ====================

        // Route B (zips): push to device storage, then `twrp install`. No
        // sideload session needed — useful when sideload is flaky, for queued
        // add-ons in one recovery stay, and when a zip must read files from
        // device storage.
        public bool RecoveryCliInstallEnabled => !IsFlashing &&
            !string.IsNullOrWhiteSpace(_recoveryFilePath) && File.Exists(_recoveryFilePath) &&
            Path.GetExtension(_recoveryFilePath).Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
            _currentPhoneMode == DeviceMode.AdbRecovery && RecoveryCliAvailable;
        public string RecoveryCliInstallReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (string.IsNullOrWhiteSpace(_recoveryFilePath) || !File.Exists(_recoveryFilePath))
                    return "Add a ZIP package first";
                if (_currentPhoneMode != DeviceMode.AdbRecovery)
                    return "Requires the device in recovery";
                if (!_recoveryProbeDone) return "Waiting for the recovery probe...";
                if (!RecoveryCliAvailable) return "No twrp CLI in this recovery — sideload is the install route";
                return RecoverySdcardMounted
                    ? "Pushes the zip to /sdcard and installs it with the twrp CLI — no sideload session needed"
                    : "Data is locked: pushes to /tmp (RAM) if the zip fits — otherwise use sideload";
            }
        }

        public async System.Threading.Tasks.Task InstallZipViaRecoveryCliAsync()
        {
            if (IsFlashing || !RecoveryCliInstallEnabled) return;
            var path = _recoveryFilePath;
            var fileName = System.IO.Path.GetFileName(path);

            // Pick the on-device target: /sdcard when data is readable,
            // otherwise /tmp — but tmpfs is RAM, so size-gate it (256 MB
            // headroom for the recovery itself).
            string dest;
            if (RecoverySdcardMounted)
                dest = "/sdcard/" + fileName;
            else
            {
                var size = new FileInfo(path).Length;
                if (_recoveryProbeTmpFreeBytes < size + 256L * 1024 * 1024)
                {
                    Log("[Recovery] Data is locked and /tmp has no room for " + fileName +
                        " (" + (size / 1024 / 1024) + " MB) — use APPLY UPDATE.ZIP (SIDELOAD) instead.");
                    ShowToast("Info", "Not enough recovery storage",
                        "Data is locked and /tmp is too small for this zip — use the sideload route.");
                    return;
                }
                dest = "/tmp/" + fileName;
            }

            IsFlashing = true;
            StartFlashStopwatch();
            SetFlashPhase("Done", "Active", "Pending", "Pending", "WRITE — INSTALLING");
            try
            {
                var adb = ToolPathResolver.GetToolPath("adb");
                Log("[Recovery] Pushing " + fileName + " -> " + dest + " ...");
                var push = await _processManager.ExecuteAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" push \"" + path + "\" \"" + dest + "\"",
                    TimeSpan.FromMinutes(15), _cts?.Token ?? CancellationToken.None);
                if (push.Cancelled || push.TimedOut ||
                    (push.Error ?? "").ToLowerInvariant().Contains("failed") ||
                    (push.Error ?? "").Contains("No such device"))
                {
                    Log("[ERROR] Push to " + dest + " failed — check the log.");
                    ShowToast("Error", "Push failed", "The zip could not be copied to the device — use the sideload route.");
                    return;
                }

                Log("[Recovery] Installing via the twrp CLI: twrp install " + dest);
                var output = await GetToolTextAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell twrp install \"" + dest + "\"",
                    TimeSpan.FromMinutes(20), AbortToken);
                var o = (output ?? string.Empty);
                var oLower = o.ToLowerInvariant();
                var failed = oLower.Contains("failed") || oLower.Contains("e:error") || o.Contains("E:");
                var succeeded = oLower.Contains("completed successfully") || oLower.Contains("success");
                Log(!string.IsNullOrWhiteSpace(o) ? o.Trim() : "[Recovery] (no CLI output)");
                if (succeeded && !failed)
                {
                    if (dest.StartsWith("/tmp/"))
                    {
                        // tmpfs is RAM: do not leave the copy behind.
                        await GetCombinedToolOutputAsync(adb,
                            "-s \"" + CurrentDeviceSerial + "\" shell rm -f \"" + dest + "\"",
                            TimeSpan.FromSeconds(15));
                    }
                    Log("[✓] ZIP installed via the twrp CLI. Flash more zips, or press FINISH & REBOOT when done.");
                    AdditionalStepText = "ZIP installed from storage — flash more zips, or press FINISH & REBOOT when done.";
                    ShowToast("Success", "ZIP installed", "Installed via the twrp CLI — FINISH & REBOOT when done.");
                }
                else
                {
                    Log("[ERROR] The twrp CLI install did not report success — check the phone screen and the log.");
                    ShowToast("Error", "Install failed", "The twrp CLI reported a problem — check the phone screen.");
                }
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
                SetFlashPhase("Done", "Done", "Done", "Done", indeterminate: false);
                RefreshButtonStates();
            }
        }

        // Images through the recovery CLI: `twrp flash <img>` writes the image
        // while staying inside recovery (no bootloader round-trip).
        public bool RecoveryCliFlashImageEnabled => !IsFlashing &&
            !string.IsNullOrWhiteSpace(_recoveryFilePath) && File.Exists(_recoveryFilePath) &&
            Path.GetExtension(_recoveryFilePath).Equals(".img", StringComparison.OrdinalIgnoreCase) &&
            _currentPhoneMode == DeviceMode.AdbRecovery && RecoveryCliAvailable;
        public string RecoveryCliFlashImageReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (string.IsNullOrWhiteSpace(_recoveryFilePath) || !File.Exists(_recoveryFilePath))
                    return "Add an .img image first";
                if (_currentPhoneMode != DeviceMode.AdbRecovery)
                    return "Requires the device in recovery";
                if (!_recoveryProbeDone) return "Waiting for the recovery probe...";
                if (!RecoveryCliAvailable) return "No twrp CLI in this recovery — use fastboot instead";
                return "Writes the image with the twrp CLI — no bootloader round-trip; partition detected from the file name";
            }
        }

        public async System.Threading.Tasks.Task InstallImageViaRecoveryCliAsync()
        {
            if (IsFlashing || !RecoveryCliFlashImageEnabled) return;
            var path = _recoveryFilePath;
            var fileName = System.IO.Path.GetFileName(path);
            var partition = AdditionalImagePartition;

            string dest;
            if (RecoverySdcardMounted)
                dest = "/sdcard/" + fileName;
            else
            {
                var size = new FileInfo(path).Length;
                if (_recoveryProbeTmpFreeBytes < size + 256L * 1024 * 1024)
                {
                    Log("[Recovery] Data is locked and /tmp has no room for " + fileName +
                        " — reboot to bootloader and use FLASH IMAGE over fastboot instead.");
                    ShowToast("Info", "Not enough recovery storage",
                        "Data is locked and /tmp is too small — use the fastboot route.");
                    return;
                }
                dest = "/tmp/" + fileName;
            }

            IsFlashing = true;
            StartFlashStopwatch();
            SetFlashPhase("Done", "Active", "Pending", "Pending", "WRITE — INSTALLING");
            try
            {
                var adb = ToolPathResolver.GetToolPath("adb");
                Log("[Recovery] Pushing " + fileName + " -> " + dest + " ...");
                var push = await _processManager.ExecuteAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" push \"" + path + "\" \"" + dest + "\"",
                    TimeSpan.FromMinutes(15), _cts?.Token ?? CancellationToken.None);
                if (push.Cancelled || push.TimedOut ||
                    (push.Error ?? "").ToLowerInvariant().Contains("failed"))
                {
                    Log("[ERROR] Push to " + dest + " failed — check the log.");
                    ShowToast("Error", "Push failed", "The image could not be copied to the device — use the fastboot route.");
                    return;
                }

                Log("[Recovery] Flashing via the twrp CLI: twrp flash " + dest + " (partition: " + partition + ")");
                var output = await GetToolTextAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell twrp flash \"" + dest + "\"",
                    TimeSpan.FromMinutes(20), AbortToken);
                var o = (output ?? string.Empty);
                var oLower = o.ToLowerInvariant();
                var failed = oLower.Contains("failed") || oLower.Contains("e:error") || o.Contains("E:");
                var succeeded = oLower.Contains("completed successfully") || oLower.Contains("success");
                Log(!string.IsNullOrWhiteSpace(o) ? o.Trim() : "[Recovery] (no CLI output)");
                if (succeeded && !failed)
                {
                    if (dest.StartsWith("/tmp/"))
                        await GetCombinedToolOutputAsync(adb,
                            "-s \"" + CurrentDeviceSerial + "\" shell rm -f \"" + dest + "\"",
                            TimeSpan.FromSeconds(15));
                    Log("[✓] Image written to '" + partition + "' via the twrp CLI. Use REBOOT TO SYSTEM when ready.");
                    AdditionalStepText = "Image written to '" + partition + "' — use REBOOT TO SYSTEM when ready.";
                    ShowToast("Success", "Image flashed",
                        "'" + fileName + "' written to '" + partition + "' via the twrp CLI.");
                }
                else
                {
                    Log("[ERROR] The twrp CLI flash did not report success — check the phone screen and the log.");
                    ShowToast("Error", "Flash failed", "The twrp CLI reported a problem — check the phone screen.");
                }
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
                SetFlashPhase("Done", "Done", "Done", "Done", indeterminate: false);
                RefreshButtonStates();
            }
        }

        // The stock-recovery backup + rescue coordinator now lives in
        // MainWindowViewModel.Backup.cs (session 3, stage 1 extraction).


        // ==================== P2: recovery capability probe ====================

        // One probe per recovery session: identifies TWRP/OrangeFox vs stock,
        // checks the twrp CLI and the data mount state. Reset when the device
        // leaves recovery.
        private bool _recoveryProbeDone;
        private string _recoveryProbeKind = string.Empty;
        private string _recoveryProbeSummary = string.Empty;
        private bool _recoveryProbeCli;
        private bool _recoveryProbeSdcard;
        private long _recoveryProbeTmpFreeBytes = -1;

        // P3 gates: the twrp CLI unlocks the direct-install routes (no
        // sideload session needed) for zips and images.
        public bool RecoveryCliAvailable => _recoveryProbeDone && _recoveryProbeCli;
        public bool RecoverySdcardMounted => _recoveryProbeDone && _recoveryProbeSdcard;
        public bool RecoveryInRecoveryMode => _currentPhoneMode == DeviceMode.AdbRecovery && RecoveryCliAvailable;
        public Visibility RecoveryZipCliVisibility =>
            !string.IsNullOrWhiteSpace(_recoveryFilePath) &&
            Path.GetExtension(_recoveryFilePath).Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
            RecoveryInRecoveryMode ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RecoveryImageCliVisibility =>
            !string.IsNullOrWhiteSpace(_recoveryFilePath) &&
            Path.GetExtension(_recoveryFilePath).Equals(".img", StringComparison.OrdinalIgnoreCase) &&
            RecoveryInRecoveryMode ? Visibility.Visible : Visibility.Collapsed;

        public string RecoveryProbeKind { get => _recoveryProbeKind; private set => SetField(ref _recoveryProbeKind, value); }
        public string RecoveryProbeSummary { get => _recoveryProbeSummary; private set => SetField(ref _recoveryProbeSummary, value); }
        public Visibility RecoveryProbeVisibility =>
            _currentPhoneMode == DeviceMode.AdbRecovery && !string.IsNullOrEmpty(_recoveryProbeSummary)
                ? Visibility.Visible : Visibility.Collapsed;

        private void ResetRecoveryProbe()
        {
            _recoveryProbeDone = false;
            _recoveryProbeCli = false;
            _recoveryProbeSdcard = false;
            _recoveryProbeTmpFreeBytes = -1;
            RecoveryProbeKind = string.Empty;
            RecoveryProbeSummary = string.Empty;
            OnPropertyChanged(nameof(RecoveryCliAvailable));
            OnPropertyChanged(nameof(RecoverySdcardMounted));
            OnPropertyChanged(nameof(RecoveryInRecoveryMode));
            OnPropertyChanged(nameof(RecoveryZipCliVisibility));
            OnPropertyChanged(nameof(RecoveryImageCliVisibility));
            OnPropertyChanged(nameof(RecoveryCliInstallEnabled));
            OnPropertyChanged(nameof(RecoveryCliInstallReason));
            OnPropertyChanged(nameof(RecoveryCliFlashImageEnabled));
            OnPropertyChanged(nameof(RecoveryCliFlashImageReason));
            OnPropertyChanged(nameof(RecoveryProbeVisibility));
            OnPropertyChanged(nameof(AdditionalImageBothSlotsVisible));
            OnPropertyChanged(nameof(RecoveryProbeRecheckEnabled));
            OnPropertyChanged(nameof(RecoveryProbeRecheckReason));
            OnPropertyChanged(nameof(DeviceDashboardRefreshEnabled));
            OnPropertyChanged(nameof(DeviceDashboardRefreshReason));
        }

        // 2.1: the probe is one-shot per recovery session, but the device
        // state can change while still in recovery (data mount toggled,
        // recovery re-attached) — let the user re-run it.
        public bool RecoveryProbeRecheckEnabled => !IsFlashing && _currentPhoneMode == DeviceMode.AdbRecovery;
        public string RecoveryProbeRecheckReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (_currentPhoneMode != DeviceMode.AdbRecovery) return "Requires the device in recovery";
                return "Re-runs the recovery detection (CLI, mounts, /tmp space) in case the device changed";
            }
        }

        public async System.Threading.Tasks.Task RecheckRecoveryProbeAsync()
        {
            if (IsFlashing || _currentPhoneMode != DeviceMode.AdbRecovery) return;
            if (string.IsNullOrWhiteSpace(CurrentDeviceSerial)) return;
            _recoveryProbeDone = false;
            Log("[Probe] Re-checking recovery capabilities...");
            await ProbeRecoveryCapabilitiesAsync(CurrentDeviceSerial);
        }

        private async System.Threading.Tasks.Task ProbeRecoveryCapabilitiesAsync(string serial)
        {
            _recoveryProbeDone = true;
            try
            {
                var adb = ToolPathResolver.GetToolPath("adb");
                System.Func<string, System.Threading.Tasks.Task<string>> sh = async args =>
                    await GetCombinedToolOutputAsync(adb, "-s \"" + serial + "\" shell " + args,
                        TimeSpan.FromSeconds(10), AbortToken);

                // --- Identify the recovery ---
                var twrp = (await sh("getprop ro.twrp.version") ?? "").Trim();
                var fox = (await sh("getprop ro.fox.version") ?? "").Trim();
                if (string.IsNullOrEmpty(fox)) fox = (await sh("getprop ro.orangefox.version") ?? "").Trim();
                string kind;
                if (!string.IsNullOrEmpty(fox)) kind = "OrangeFox " + fox;
                else if (!string.IsNullOrEmpty(twrp)) kind = "TWRP " + twrp;
                else kind = "Stock recovery";

                // --- twrp CLI available? ---
                var cliHelp = (await sh("twrp -v 2>/dev/null") ?? "");
                var cliLower = cliHelp.ToLowerInvariant();
                var cli = cliLower.Contains("openrecoveryscript") || cliLower.Contains("twrp version");

                // --- /data mounted (decrypted or unencrypted)? ---
                var mounts = (await sh("cat /proc/mounts 2>/dev/null") ?? "");
                var dataMounted = mounts.Contains(" /data ");
                var sdcardMounted = mounts.Contains(" /data/media") ||
                    (await sh("ls /sdcard 2>/dev/null | head -1") ?? "").Trim().Length > 0;
                // --- /tmp free space (tmpfs — big pushes may not fit) ---
                var tmpFree = string.Empty;
                var df = (await sh("df -k /tmp 2>/dev/null") ?? "");
                var dfLines = df.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                if (dfLines.Length >= 2)
                {
                    var cols = dfLines[dfLines.Length - 1].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                    if (cols.Length >= 4 && long.TryParse(cols[cols.Length - 4], out var availKb))
                    {
                        _recoveryProbeTmpFreeBytes = availKb * 1024L;
                        tmpFree = (availKb / 1024) + " MB free";
                    }
                }

                _recoveryProbeCli = cli;
                _recoveryProbeSdcard = sdcardMounted;
                var summary = kind +
                    (cli ? " · twrp CLI ✓" : " · twrp CLI ✗") +
                    (sdcardMounted ? " · /sdcard mounted ✓" : " · /sdcard unavailable") +
                    (dataMounted ? " · data mounted ✓" : " · data locked") +
                    (string.IsNullOrEmpty(tmpFree) ? "" : " · /tmp " + tmpFree);
                RecoveryProbeKind = kind;
                RecoveryProbeSummary = summary;
                OnPropertyChanged(nameof(RecoveryCliAvailable));
                OnPropertyChanged(nameof(RecoverySdcardMounted));
                OnPropertyChanged(nameof(RecoveryInRecoveryMode));
                OnPropertyChanged(nameof(RecoveryZipCliVisibility));
                OnPropertyChanged(nameof(RecoveryImageCliVisibility));
                Log("[Recovery] " + summary);
                if (kind == "Stock recovery")
                    Log("[Recovery] No TWRP/OrangeFox detected — ZIP sideload works, twrp CLI actions stay hidden.");
            }
            catch (Exception ex)
            {
                Log("[Recovery] Capability probe failed: " + ex.Message);
                RecoveryProbeKind = "Unknown";
                RecoveryProbeSummary = "Recovery probe failed — ZIP sideload still works.";
            }
            OnPropertyChanged(nameof(RecoveryProbeVisibility));
        }

        // ==================== Custom recovery (TWRP / OrangeFox) ====================
        private string _recoveryFilePath = "";
        // Cached boot-image header verdict for the staged .img (v1.2 root
        // flow). Keyed by path so a changed file re-parses; cheap by design
        // (64 bytes). Null when the staged file is not a parseable Android
        // boot image — callers then fall back to the file-name guess.
        private string _detectedPartitionPath;
        private string _detectedPartition;
        public string AdditionalImageDetectedPartition
        {
            get
            {
                var path = _recoveryFilePath;
                if (string.IsNullOrWhiteSpace(path) ||
                    !System.IO.Path.GetExtension(path).Equals(".img", StringComparison.OrdinalIgnoreCase))
                    return null;
                if (_detectedPartitionPath == path) return _detectedPartition;
                _detectedPartition = Utilities.BootImageHeader.DetectPartition(path);
                _detectedPartitionPath = path;
                return _detectedPartition;
            }
        }

        // The partition a root-patched image will actually be written to:
        // the header verdict when readable, the file-name guess otherwise.
        public string EffectiveAdditionalImagePartition =>
            AdditionalImageDetectedPartition ?? AdditionalImagePartition;

        // Root strip on ADDITIONAL FILES: names the manager, the detection
        // and the target partition BEFORE the flash dialog does.
        public string AdditionalRootImageText
        {
            get
            {
                var path = _recoveryFilePath;
                if (string.IsNullOrWhiteSpace(path) ||
                    !System.IO.Path.GetExtension(path).Equals(".img", StringComparison.OrdinalIgnoreCase) ||
                    !Utilities.AdditionalFileRules.LooksLikePatchedImage(System.IO.Path.GetFileName(path)))
                    return "";
                var detected = AdditionalImageDetectedPartition;
                var manager = Utilities.AdditionalFileRules.ManagerNameForImage(System.IO.Path.GetFileName(path));
                var target = EffectiveAdditionalImagePartition;
                return manager + " image detected — " + Utilities.BootImageHeader.Explain(detected) +
                       ". FLASH writes it to '" + target + "'" +
                       (IsAbDevice ? " (active slot)" : "") +
                       ". The stock boot chain is backed up to the PC first.";
            }
        }

        public Visibility AdditionalRootImageVisibility =>
            string.IsNullOrEmpty(AdditionalRootImageText) ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>The step-by-step rooting card shows until a patched image or
        /// a non-root-manager ZIP is staged — then the staged-file action takes
        /// over the flow (a ROM update must not advertise rooting).</summary>
        public Visibility RootingGuideVisibility =>
            Utilities.AdditionalFileRules.RootingGuideVisible(
                AdditionalRootImageVisibility == Visibility.Visible,
                AdditionalZipChosenVisibility == Visibility.Visible,
                AdditionalZipIsRootManager)
                ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>Noob-first redesign: the staged-file actions collapse into
        /// ONE expander, visible only when any action block applies.</summary>
        public Visibility StagedFileActionsVisibility =>
            (AdditionalZipPlainVisibility == Visibility.Visible ||
             AdditionalZipInstallerVisibility == Visibility.Visible ||
             AdditionalRecoveryVisibility == Visibility.Visible ||
             AdditionalPlainImageVisibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>Recovery safety-net expander: backups, restore, TWRP tools,
        /// the recovery probe — visible when any of them has something to say.</summary>
        public Visibility RecoveryToolsVisibility =>
            (RecoveryBackupVisibility == Visibility.Visible ||
             RecoveryTwrpBackupVisibility == Visibility.Visible ||
             RecoveryZipCliVisibility == Visibility.Visible ||
             RecoveryImageCliVisibility == Visibility.Visible ||
             RecoveryProbeVisibility == Visibility.Visible)
                ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>One plain-language line about the staged file — what it IS
        /// and what happens next — shown under the file name.</summary>
        public string StagedFileExplanation
        {
            get
            {
                var path = _recoveryFilePath;
                if (string.IsNullOrWhiteSpace(path)) return "";
                var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
                if (ext == ".zip")
                {
                    if (AdditionalZipIsRecoveryInstaller)
                        return "A recovery installer — sideloading it replaces the phone's recovery (TWRP / OrangeFox).";
                    if (AdditionalZipIsRootManager)
                        return "A root-manager installer — installs on the phone through recovery sideload.";
                    if (AdditionalZipIsRomUpdate)
                        return "A ROM update package — APPLY UPDATE.ZIP (SIDELOAD) updates the ROM and keeps your data.";
                    return "A flashable package — it installs through recovery sideload (APPLY UPDATE.ZIP).";
                }
                if (ext == ".img")
                {
                    if (AdditionalImageIsRecovery)
                        return "A custom recovery image — boot it once (writes nothing) or flash it permanently.";
                    if (!string.IsNullOrEmpty(AdditionalRootImageText))
                        return "A patched root image — flashing it roots the phone. Target: " +
                            EffectiveAdditionalImagePartition + ".";
                    return "An image that writes to the " + EffectiveAdditionalImagePartition +
                        " partition — the target is detected from the file itself.";
                }
                return "";
            }
        }

        public string RecoveryFilePath
        {
            get => _recoveryFilePath;
            set
            {
                if (SetField(ref _recoveryFilePath, value))
                {
                    _detectedPartitionPath = null;
                    _detectedPartition = null;
                    OnPropertyChanged(nameof(AdditionalImageDetectedPartition));
                    OnPropertyChanged(nameof(EffectiveAdditionalImagePartition));
                    OnPropertyChanged(nameof(AdditionalRootImageText));
                    OnPropertyChanged(nameof(AdditionalRootImageVisibility));
                    OnPropertyChanged(nameof(RecoveryFileName));
                    OnPropertyChanged(nameof(RecoveryFileEmptyVisibility));
                    OnPropertyChanged(nameof(RecoveryFileLoadedVisibility));
                    var ext = System.IO.Path.GetExtension(value ?? "").ToLowerInvariant();
                    if (ext != ".zip") _additionalZipHasPayload = false;
                    OnPropertyChanged(nameof(AdditionalZipChosenVisibility));
                    OnPropertyChanged(nameof(AdditionalZipIsRecoveryInstaller));
                    OnPropertyChanged(nameof(AdditionalZipIsRomUpdate));
                    OnPropertyChanged(nameof(AdditionalZipInstallerVisibility));
                    OnPropertyChanged(nameof(AdditionalZipPlainVisibility));
                    OnPropertyChanged(nameof(AdditionalImageChosenVisibility));
                    OnPropertyChanged(nameof(StagedFileExplanation));
                    OnPropertyChanged(nameof(StagedFileActionsVisibility));
                    OnPropertyChanged(nameof(RecoveryToolsVisibility));
                    var zipName = System.IO.Path.GetFileName(value ?? "").ToLowerInvariant();
                    var zipInstaller = ext == ".zip" &&
                        Utilities.AdditionalFileRules.IsRecoveryInstallerZipName(zipName);
                    var zipRoot = ext == ".zip" &&
                        Utilities.AdditionalFileRules.IsRootManagerZipName(zipName);
                    RecoveryFileTypeDisplay = ext == ".img" ? ".IMG \u2192 BOOT / FLASH"
                        : zipInstaller ? ".ZIP \u2192 INSTALLS THE CUSTOM RECOVERY"
                        : zipRoot ? ".ZIP \u2192 INSTALLS THE ROOT MANAGER"
                        : ext == ".zip" ? ".ZIP \u2192 SIDELOAD" : string.Empty;
                    RefreshButtonStates();
                }
            }
        }

        // P6: what the chosen recovery file can do (.img -> boot/flash, .zip -> sideload)
        private string _recoveryFileTypeDisplay = string.Empty;
        public string RecoveryFileTypeDisplay
        {
            get => _recoveryFileTypeDisplay;
            private set { if (SetField(ref _recoveryFileTypeDisplay, value)) OnPropertyChanged(nameof(RecoveryFileTypeVisibility)); }
        }
        public Visibility RecoveryFileTypeVisibility => string.IsNullOrEmpty(_recoveryFileTypeDisplay) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility RecoveryFileEmptyVisibility => string.IsNullOrWhiteSpace(_recoveryFilePath) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility RecoveryFileLoadedVisibility => string.IsNullOrWhiteSpace(_recoveryFilePath) ? Visibility.Collapsed : Visibility.Visible;
        // Which contextual action block applies to the added file.
        // Recovery-INSTALLER zips: OrangeFox / TWRP distribute their recovery
        // as a flashable zip that replaces the current recovery of a custom
        // ROM when sideloaded (or CLI-installed) from a recovery. Never
        // flashable via fastboot.
        private bool _additionalZipHasPayload;
        /// <summary>The staged ZIP is a payload ROM update (payload.bin), not an add-on.</summary>
        public bool AdditionalZipIsRomUpdate =>
            AdditionalZipChosenVisibility == Visibility.Visible &&
            !AdditionalZipIsRecoveryInstaller && !AdditionalZipIsRootManager && _additionalZipHasPayload;

        public bool AdditionalZipIsRecoveryInstaller
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_recoveryFilePath)) return false;
                if (!System.IO.Path.GetExtension(_recoveryFilePath).Equals(".zip", StringComparison.OrdinalIgnoreCase)) return false;
                return Utilities.AdditionalFileRules.IsRecoveryInstallerZipName(
                    System.IO.Path.GetFileName(_recoveryFilePath));
            }
        }

        // Root-manager installers that flash from recovery: KernelSU(-Next),
        // APatch, KernelSU-associated kernel zips. Magisk is an .apk now — it
        // is installed from inside Android, never sideloaded.
        public bool AdditionalZipIsRootManager
        {
            get
            {
                if (string.IsNullOrWhiteSpace(_recoveryFilePath)) return false;
                if (!System.IO.Path.GetExtension(_recoveryFilePath).Equals(".zip", StringComparison.OrdinalIgnoreCase)) return false;
                if (AdditionalZipIsRecoveryInstaller) return false;
                return Utilities.AdditionalFileRules.IsRootManagerZipName(
                    System.IO.Path.GetFileName(_recoveryFilePath));
            }
        }
        public Visibility AdditionalZipInstallerVisibility =>
            AdditionalZipChosenVisibility == Visibility.Visible && AdditionalZipIsRecoveryInstaller
                ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AdditionalZipPlainVisibility =>
            AdditionalZipChosenVisibility == Visibility.Visible && !AdditionalZipIsRecoveryInstaller
                ? Visibility.Visible : Visibility.Collapsed;

        public Visibility AdditionalZipChosenVisibility =>
            !string.IsNullOrWhiteSpace(_recoveryFilePath) &&
            Path.GetExtension(_recoveryFilePath).Equals(".zip", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AdditionalImageChosenVisibility =>
            !string.IsNullOrWhiteSpace(_recoveryFilePath) &&
            Path.GetExtension(_recoveryFilePath).Equals(".img", StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;

        public string RecoveryFileName => string.IsNullOrWhiteSpace(_recoveryFilePath)
            ? "No recovery image selected."
            : Path.GetFileName(_recoveryFilePath);

        private static bool IsRecoveryImg(string path) =>
            !string.IsNullOrWhiteSpace(path) &&
            File.Exists(path) &&
            Path.GetExtension(path).Equals(".img", StringComparison.OrdinalIgnoreCase);

        public bool RecoveryZipSideloadEnabled => !IsFlashing &&
            !string.IsNullOrWhiteSpace(_recoveryFilePath) &&
            Path.GetExtension(_recoveryFilePath).Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
            (_currentPhoneMode == DeviceMode.Sideload || _currentPhoneMode == DeviceMode.AdbRecovery ||
             _currentPhoneMode == DeviceMode.AdbSystem || IsFastbootMode);
        public string RecoveryZipSideloadReason =>
            BusyReason() ?? (string.IsNullOrWhiteSpace(_recoveryFilePath) || !File.Exists(_recoveryFilePath)
                ? "Browse to select a recovery or update ZIP first"
                : !Path.GetExtension(_recoveryFilePath).Equals(".zip", StringComparison.OrdinalIgnoreCase)
                    ? "Select a .zip package — .img files are booted or flashed as recovery images"
                    : !IsModeAdb && !IsFastbootMode
                        ? "Requires a connected device (system/recovery/sideload/fastboot)"
                        : "Sideload this selected ZIP (the app handles the reboot into sideload)");

        public bool EnterSideloadEnabled => !IsFlashing && IsModeAdb;
        public string EnterSideloadReason =>
            BusyReason() ?? (IsModeAdb
                ? "Reboot the device into sideload mode (recovery → Apply update from ADB)"
                : "Requires a device connected in ADB mode");

        // ---------- Unified file slot: type- and mode-aware gating ----------
        // .zip  -> installs through recovery sideload (GAPPS, Magisk, OTAs)
        // .img  -> flashes through fastboot (boot, vbmeta, recovery, ...)
        // Recovery mode accepts only .zip; bootloader only .img.
        public bool AdditionalZipActionEnabled => !IsFlashing &&
            !string.IsNullOrWhiteSpace(_recoveryFilePath) && File.Exists(_recoveryFilePath) &&
            Path.GetExtension(_recoveryFilePath).Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
            (_currentPhoneMode == DeviceMode.AdbRecovery || _currentPhoneMode == DeviceMode.AdbSystem ||
             _currentPhoneMode == DeviceMode.Sideload);
        public string AdditionalZipActionReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (string.IsNullOrWhiteSpace(_recoveryFilePath) || !File.Exists(_recoveryFilePath))
                    return "Add a .zip package (drag & drop or browse)";
                if (!Path.GetExtension(_recoveryFilePath).Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    return "The added file is an .img — images flash in fastboot: reboot to bootloader";
                if (IsFastbootMode)
                    return "Bootloader mode accepts .img files only — reboot to recovery for ZIPs";
                return "Sideload this ZIP through recovery (the app handles rebooting into recovery/sideload when needed)";
            }
        }

        public bool AdditionalImageActionEnabled => !IsFlashing &&
            !string.IsNullOrWhiteSpace(_recoveryFilePath) && File.Exists(_recoveryFilePath) &&
            Path.GetExtension(_recoveryFilePath).Equals(".img", StringComparison.OrdinalIgnoreCase) &&
            IsFastbootMode && _currentLockStatus == "Unlocked";
        public string AdditionalImageActionReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (string.IsNullOrWhiteSpace(_recoveryFilePath) || !File.Exists(_recoveryFilePath))
                    return "Add an .img image (drag & drop or browse)";
                if (!Path.GetExtension(_recoveryFilePath).Equals(".img", StringComparison.OrdinalIgnoreCase))
                    return "The added file is a .zip — ZIPs install through recovery sideload";
                if (!IsFastbootMode)
                    return _currentPhoneMode == DeviceMode.AdbRecovery
                        ? "Recovery accepts .zip packages only — reboot to bootloader to flash .img files"
                        : "Reboot to bootloader — .img images flash over fastboot";
                if (_currentLockStatus == "Locked") return "Bootloader is locked — unlocking is required before flashing";
                if (_currentLockStatus != "Unlocked") return "Bootloader lock state unknown — cannot verify the unlock";
                return "Flash to the '" + AdditionalImagePartition + "' partition via fastboot";
            }
        }

        // Which partition a dropped .img targets (name convention: boot.img -> boot,
        // magisk_patched-XXXX.img -> boot, vbmeta.img -> vbmeta, ...).
        public string AdditionalImagePartition => Utilities.AdditionalFileRules.GuessPartitionImage(_recoveryFilePath);

        // 2.2: patched-root boot images land on the ACTIVE slot only by
        // default. The other slot still holds the unpatched boot of the
        // (previous) ROM — the next OTA slot flip would silently drop root.
        // This opt-in writes the image to BOTH slots (default OFF — rooting
        // both slots is a deliberate choice).
        private bool _additionalImageBothSlots;
        public bool AdditionalImageBothSlots
        {
            get => _additionalImageBothSlots;
            set
            {
                if (SetField(ref _additionalImageBothSlots, value)) RefreshButtonStates();
            }
        }
        public bool AdditionalImageBothSlotsVisible =>
            (EffectiveAdditionalImagePartition.Equals("boot", StringComparison.OrdinalIgnoreCase) ||
             EffectiveAdditionalImagePartition.Equals("init_boot", StringComparison.OrdinalIgnoreCase)) &&
            IsAbDevice && IsFastbootMode && _currentLockStatus == "Unlocked";

        // Accepts a dropped/browsed file for the unified slot — enforces the
        // mode/type rules (recovery: .zip only; bootloader: .img only).
        public void SetAdditionalFile(string path)
        {
            if (IsFlashing) { Log("[Files] An operation is in progress — try again after it finishes."); return; }
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                Log("[Files] File not found.");
                ShowToast("Error", "File not found", "The dropped file could not be read.");
                return;
            }
            var ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
            if (ext != ".zip" && ext != ".img")
            {
                Log("[Files] " + System.IO.Path.GetFileName(path) + " rejected — only .zip packages and .img images are accepted here.");
                ShowToast("Error", "Unsupported file", "Only .zip packages and .img images are accepted on this page.");
                return;
            }
            if (IsFastbootMode && ext == ".zip")
            {
                // Staging is not an action: a ZIP may be added in any mode.
                // INSTALL RECOVERY ZIP (SIDELOAD) auto-chains to recovery.
                Log("[Files] " + System.IO.Path.GetFileName(path) + " staged while in bootloader mode — INSTALL RECOVERY ZIP (SIDELOAD) reboots to recovery automatically.");
            }
            if (_currentPhoneMode == DeviceMode.AdbRecovery && ext == ".img")
            {
                // The twrp CLI can flash images from recovery — allow the
                // image when the probe has confirmed the CLI (or is still
                // running); otherwise keep the old fastboot-only rule.
                if (_recoveryProbeDone && !RecoveryCliAvailable)
                {
                    Log("[Files] " + System.IO.Path.GetFileName(path) + " rejected — this recovery has no twrp CLI. Reboot to bootloader for .img files.");
                    ShowToast("Info", "Wrong mode for an image",
                        "This recovery has no twrp CLI — reboot to bootloader for .img files.");
                    return;
                }
                Log("[Files] " + System.IO.Path.GetFileName(path) + " will flash via the twrp CLI once the probe confirms it.");
            }
            // A .zip bound to APPLY UPDATE.ZIP must pass the same structural
            // checks the ROM picker applies. Before this, ADDITIONAL FILES took
            // any ZIP — including a 5 KB payload shell with no payload.bin —
            // and the sideload then waited 90 seconds for a phone it could
            // never install anything onto.
            var zipHasPayload = false;
            if (ext == ".zip" && !_romValidator.TryCheckUpdatePackage(path, out var rejectReason, out zipHasPayload))
            {
                Log("[ERROR] " + System.IO.Path.GetFileName(path) + " rejected — " + rejectReason);
                ShowToast("Error", "Not a flashable package", rejectReason);
                return;
            }

            _additionalZipHasPayload = ext == ".zip" && zipHasPayload;
            RecoveryFilePath = path;
            RecentFilesManager.Instance.AddRecentAdditional(path);
            RefreshRecentAdditional();
            if (AdditionalZipIsRecoveryInstaller)
            {
                Log("[Files] Added recovery installer zip " + System.IO.Path.GetFileName(path) + " — sideloading it replaces the device's current recovery.");
                ShowToast("Success", "Recovery installer added",
                    "INSTALL RECOVERY ZIP (SIDELOAD) replaces the current recovery, then REBOOT TO RECOVERY enters the new one.");
            }
            else if (AdditionalImageIsRecovery)
            {
                Log("[Files] Added custom recovery " + System.IO.Path.GetFileName(path) + " — BOOT RECOVERY (temporary) runs it without writing anything.");
                ShowToast("Success", "Custom recovery added",
                    "BOOT RECOVERY (temporary) runs it without writing; FLASH RECOVERY installs it permanently.");
            }
            else if (AdditionalZipIsRomUpdate)
            {
                Log("[Files] Added ROM update package " + System.IO.Path.GetFileName(path) + ".");
                Log("[Plan] Update package staged — APPLY UPDATE.ZIP (SIDELOAD) keeps data, does not wipe, " +
                    "and does not rewrite the boot chain. Use INSTALL ROM on the ROM tab only for a clean/full install.");
                ShowToast("Success", "Update package added",
                    "APPLY UPDATE.ZIP (SIDELOAD) updates the ROM and keeps your data. It does not wipe and does not rewrite the boot chain.");
            }
            else
            {
                Log("[Files] Added " + System.IO.Path.GetFileName(path) + " — " +
                    (ext == ".zip" ? "sideload package." : "image, targets partition '" + AdditionalImagePartition + "'."));
                ShowToast("Success", "File added",
                    ext == ".zip" ? "ZIP package added — APPLY UPDATE.ZIP (SIDELOAD) installs it."
                                   : "Image added — FLASH IMAGE writes it to '" + AdditionalImagePartition + "'.");
            }
        }

        /// <summary>
        /// Gate for APPLY UPDATE.ZIP. The action needs a package that is bound
        /// to it and structurally flashable; otherwise it is refused here with
        /// a message instead of polling the phone for a minute and a half.
        /// </summary>
        public bool CheckUpdatePackageOrExplain(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            {
                Log("[ERROR] No update package is selected — add a .zip on ADDITIONAL FILES first, then press APPLY UPDATE.ZIP.");
                ShowToast("Error", "No package selected",
                    "Add a .zip package to ADDITIONAL FILES first — nothing was sideloaded.");
                return false;
            }
            if (!System.IO.Path.GetExtension(path).Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                Log("[ERROR] " + System.IO.Path.GetFileName(path) + " is not a .zip — APPLY UPDATE.ZIP only sideloads ZIP packages.");
                ShowToast("Error", "Not a ZIP package", "APPLY UPDATE.ZIP only sideloads .zip packages.");
                return false;
            }
            if (!_romValidator.TryCheckUpdatePackage(path, out var reason))
            {
                Log("[ERROR] " + System.IO.Path.GetFileName(path) + " rejected — " + reason);
                ShowToast("Error", "Not a flashable package", reason);
                return false;
            }
            _sessionUpdatePackage = path;
            return true;
        }

        /// <summary>
        /// One-press image flash: writes the added .img to the partition its
        /// name indicates (boot.img -> boot, magisk_patched -> init_boot,
        /// ...) — or to <paramref name="partitionOverride"/> when the root
        /// confirm dialog chose the target explicitly. For root-patched
        /// images the stock boot chain is fetched to the PC first.
        /// Requires the device in fastboot/bootloader mode with an unlocked
        /// bootloader. Flashes to the ACTIVE slot (no explicit suffix).
        /// </summary>
        public async System.Threading.Tasks.Task FlashDroppedImageAsync(
            bool isRootBoot = false, string partitionOverride = null)
        {
            if (IsFlashing) return;
            var path = _recoveryFilePath;
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path) ||
                !System.IO.Path.GetExtension(path).Equals(".img", StringComparison.OrdinalIgnoreCase))
            {
                Log("[Files] Add an .img image first.");
                return;
            }
            if (_currentLockStatus != "Unlocked")
            {
                Log("[Files] Bootloader must be unlocked to flash images.");
                ShowToast("Error", "Bootloader locked", "Unlock the bootloader before flashing images.");
                return;
            }
            // The override comes from a dialog, but this entry point is public.
            // Never let a free string reach 'fastboot flash'.
            if (!string.IsNullOrWhiteSpace(partitionOverride) &&
                !System.Text.RegularExpressions.Regex.IsMatch(partitionOverride, "^[a-z0-9_]{2,32}$"))
            {
                Log("[Files] Refused a partition name that is not a plain partition: '" + partitionOverride + "'.");
                ShowToast("Error", "Partition not allowed", "Choose one of the offered partitions.");
                return;
            }

            var partition = partitionOverride ?? EffectiveAdditionalImagePartition;
            IsFlashing = true;
            StartFlashStopwatch();
            try
            {
                // One-press chain: reach bootloader automatically from any ADB
                // mode — no more "use REBOOT TO BOOTLOADER and try again".
                if (!IsFastbootMode)
                {
                    if (!DeviceConnected || !IsModeAdb)
                    {
                        Log("[Files] Flashing needs fastboot — the device is not reachable over ADB right now.");
                        ShowToast("Error", "No device", "Reboot to bootloader manually and retry.");
                        return;
                    }
                    Log("[Files] Device is in " + DeviceModeDisplay + " — rebooting to bootloader for the flash...");
                    var rb = await _flashService.RebootToBootloaderAsync(
                        CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);
                    if (!rb.Success)
                    {
                        Log("[ERROR] Reboot to bootloader failed: " + rb.Message);
                        ShowToast("Error", "Reboot failed", rb.Message);
                        return;
                    }
                    Log("[Files] Device is in fastboot/bootloader mode.");
                }

                // v1.2 root flow: before a patched image is written, fetch the
                // stock boot chain to the PC — the way back if the phone
                // bootloops. Failures are loud but not fatal (the user already
                // confirmed the flash; their ROM zip is the last resort).
                if (isRootBoot)
                {
                    var backed = await BackupStockRecoveryAutoAsync(CurrentDeviceSerial);
                    if (!backed)
                        Log("[WARNING] No stock boot-chain backup was possible — keep the ROM zip you are " +
                            "flashing safe: it is the way back if this image does not boot.");
                }

                Log("[Files] Flashing " + System.IO.Path.GetFileName(path) + " -> " + partition);
                AdditionalLastMapping.Clear();
                AdditionalLastMapping.Add("  " + System.IO.Path.GetFileName(path) + "  ->  " + partition);
                RaiseAdditionalMapping();
                // P6: vbmeta is always flashed with verity/verification
                // disabled here — that is the whole point of dropping a
                // vbmeta.img on this page (custom recoveries bootloops without
                // it on strict-verity devices).
                System.Threading.Tasks.Task<FlashResult> flashTask;
                if (partition.Equals("vbmeta", StringComparison.OrdinalIgnoreCase))
                {
                    flashTask = _flashService.FlashVbmetaDisabledAsync(
                        CurrentDeviceSerial, partition, path, null, _cts?.Token ?? CancellationToken.None);
                }
                else if (_additionalImageBothSlots && IsAbDevice &&
                         (partition.Equals("boot", StringComparison.OrdinalIgnoreCase) ||
                          partition.Equals("init_boot", StringComparison.OrdinalIgnoreCase)))
                {
                    // Write the image to both A/B slots so root survives the
                    // next OTA slot flip. The partition must be the one the
                    // image really is: an init_boot image written to boot
                    // leaves no bootable slot.
                    flashTask = FlashBootBothSlotsAsync(path, partition);
                }
                else
                {
                    flashTask = _flashService.FlashPartitionAsync(
                        CurrentDeviceSerial, partition, path, null, _cts?.Token ?? CancellationToken.None);
                }
                var result = await flashTask;
                if (result.Success)
                {
                    Log("[✓] Image written to '" + partition + "'" +
                        (partition.Equals("vbmeta", StringComparison.OrdinalIgnoreCase)
                            ? " with verity/verification DISABLED." : "."));
                    if (isRootBoot)
                    {
                        Log("[Root] Patched image written to '" + partition + "'. On the first boot the root " +
                            "manager applies root — open its app afterwards to confirm it shows Installed. " +
                            "If the phone does not boot, RESTORE STOCK RECOVERY (DEVICE tab) writes the " +
                            "backed-up stock boot chain back.");
                    }

                    // One-press chain part 2: straight back into the system on
                    // success — the user never reboots manually.
                    Log("[Files] Flash OK — rebooting to system automatically...");
                    var reboot = await _flashService.RebootAsync(
                        CurrentDeviceSerial, "system", _cts?.Token ?? CancellationToken.None);
                    if (reboot.Success)
                    {
                        Log("[✓] Device is rebooting to system.");
                        // A1: when the system comes up, verify root
                        // automatically — the loop closes hands-free.
                        if (isRootBoot) _awaitingRootVerify = true;
                        ShowToast("Success", isRootBoot ? "Root boot flashed" : "Image flashed",
                            isRootBoot
                                ? "'" + System.IO.Path.GetFileName(path) + "' written to boot. The phone is rebooting — root is verified automatically when the system is up (or check it in your root manager app)."
                                : "'" + System.IO.Path.GetFileName(path) + "' written to '" + partition + "'. The phone is rebooting to system.");
                    }
                    else
                    {
                        // The write worked, the reboot did not: say both, or the
                        // user sees a success toast and a phone that stays in
                        // the bootloader.
                        Log("[ERROR] Reboot to system failed: " + reboot.Message + " — use REBOOT TO SYSTEM when ready.");
                        ShowToast("Warning", "Image written — reboot failed",
                            "'" + System.IO.Path.GetFileName(path) + "' is on '" + partition +
                            "', but the phone did not restart. Press REBOOT TO SYSTEM on this tab.");
                    }
                }
                else
                {
                    Log("[ERROR] " + result.Message);
                    if (!string.IsNullOrWhiteSpace(result.TechnicalDetails)) Log("    " + result.TechnicalDetails);
                    ShowToast("Error", "Flash failed", result.Message);
                }
            }
            finally
            {
                StopFlashStopwatch();
                IsFlashing = false;
            }
        }

        private async System.Threading.Tasks.Task<FlashResult> FlashBootBothSlotsAsync(string path, string partition)
        {
            foreach (var slot in new[] { "a", "b" })
            {
                var result = await _flashService.FlashPartitionAsync(
                    CurrentDeviceSerial, partition, path, slot, AbortToken);
                if (!result.Success)
                    return FlashResult.Fail(
                        partition + " was not written to both slots.",
                        result.Message + " The slots may now hold different images — reflash " +
                        partition + " to both slots, or restore a backup.");
            }
            return FlashResult.Ok(partition + " written to both slots (A and B).");
        }

        /// <summary>Reboot to system — from any reachable mode: fastboot via fastboot,
        /// custom recovery via the twrp CLI, everything else via adb.</summary>
        public bool RebootSystemEnabled => !IsFlashing &&
            (IsFastbootMode || _currentPhoneMode == DeviceMode.AdbSystem ||
             _currentPhoneMode == DeviceMode.AdbRecovery || _currentPhoneMode == DeviceMode.Sideload);
        public string RebootSystemReason =>
            BusyReason() ?? (IsFastbootMode
                ? "Reboot the device to the operating system"
                : _currentPhoneMode == DeviceMode.AdbRecovery && RecoveryInRecoveryMode
                    ? "Reboot to system via the recovery's CLI"
                    : _currentPhoneMode == DeviceMode.AdbRecovery || _currentPhoneMode == DeviceMode.Sideload
                        ? "Reboot to system via adb — accept the recovery's ADB prompt if it asks"
                        : _currentPhoneMode == DeviceMode.AdbSystem
                            ? "Reboot the device to the operating system"
                            : "Requires a connected device in fastboot, recovery, sideload or system mode");


        public bool FactoryWipeEnabled => !IsFlashing && _currentLockStatus == "Unlocked" &&
            (IsFastbootMode || RecoveryInRecoveryMode ||
             _currentPhoneMode == DeviceMode.AdbSystem || _currentPhoneMode == DeviceMode.AdbRecovery);
        public string FactoryWipeReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (RecoveryInRecoveryMode)
                    return "FORMAT DATA via the twrp CLI — erases everything INCLUDING encryption keys and the screen lock";
                if (_currentLockStatus == "Locked") return "Bootloader is locked — unlocking is required first";
                if (_currentLockStatus != "Unlocked") return "Bootloader lock state unknown — cannot verify the unlock";
                return IsFastbootMode
                    ? "Erase userdata + cache (fastboot -w) — required when crossing ROM families"
                    : "Reboots to the bootloader first, then erases userdata + cache (fastboot -w)";
            }
        }

        // vbmeta verity/verification disable toggle (cross-ROM migrations)
        private bool _chkVbmetaVerityOff;
        public bool ChkVbmetaVerityOff
        {
            get => _chkVbmetaVerityOff;
            set => SetField(ref _chkVbmetaVerityOff, value);
        }

        // Clean vs dirty flash: wipe userdata before flashing (session-only, default = dirty)
        private bool _chkWipeDataBeforeFlash;
        public bool ChkWipeDataBeforeFlash
        {
            get => _chkWipeDataBeforeFlash;
            set
            {
                if (SetField(ref _chkWipeDataBeforeFlash, value))
                {
                    OnPropertyChanged(nameof(IsCleanFlash));
                    OnPropertyChanged(nameof(IsDirtyFlash));
                    RaiseRomPlan();
                    RefreshButtonStates();
                }
            }
        }

        // Simple-mode clean/dirty choice — same backing flag as the Expert checkbox
        public bool IsCleanFlash
        {
            get => _chkWipeDataBeforeFlash;
            set { if (_chkWipeDataBeforeFlash != value) ChkWipeDataBeforeFlash = value; }
        }
        public bool IsDirtyFlash
        {
            get => !_chkWipeDataBeforeFlash;
            set { if (_chkWipeDataBeforeFlash == value) ChkWipeDataBeforeFlash = !value; }
        }
        public Visibility SimpleWipeVisibility => _isExpertMode ? Visibility.Collapsed : Visibility.Visible;

        /// <summary>
        /// Returns the partitions selected in the ROM tab, in the order the UI
        /// lists them, so plan sentences and queue rows read naturally.
        /// </summary>
        public List<string> GetSelectedPartitions()
        {
            var partitions = new List<string>();
            if (_chkBoot) partitions.Add("boot");
            if (_chkInitBoot) partitions.Add("init_boot");
            if (_chkVendorBoot) partitions.Add("vendor_boot");
            if (_chkDtbo) partitions.Add("dtbo");
            if (_chkRecovery) partitions.Add("recovery");
            return partitions;
        }

        public bool IsFlashing
        {
            get => _isFlashing;
            set
            {
                if (SetField(ref _isFlashing, value))
                {
                    // Falling out of busy clears the per-operation cover headline
                    // (REBOOTING TO BOOTLOADER etc.) — the next cover shows the
                    // session-state title again.
                    if (!value && _busyOverlayTitle != null)
                        _busyOverlayTitle = null;
                    // A new operation replaces the previous persistent 100% result.
                    if (value && _showInstallCompleteResult)
                        _showInstallCompleteResult = false;
                    OnPropertyChanged(nameof(IsNotFlashing));
                    OnPropertyChanged(nameof(FlashProgressVisibility));
                    OnPropertyChanged(nameof(FooterAbortEnabled));
                    OnPropertyChanged(nameof(FlashOverlayVisibility));
                    OnPropertyChanged(nameof(FlashOverlayTitle));
                    OnPropertyChanged(nameof(QueueBadgeVisibility));
                    OnPropertyChanged(nameof(QueueBadgeText));
                    OnPropertyChanged(nameof(IdleFooterVisibility));
                    RefreshButtonStates();
                }
            }
        }

        public bool IsNotFlashing => !_isFlashing;

        public Visibility FlashProgressVisibility =>
            (IsFlashing || _payloadSessionActive || _romInstallWaitingRecovery ||
             _standaloneUpdatePending || _showInstallCompleteResult) ? Visibility.Visible : Visibility.Collapsed;

        // Full-content flash overlay: covers the tab content while work is
        // actually happening on the phone — active operations (IsFlashing) and
        // the reboot wait between the two payload stages, which the flashing
        // view must not treat as finished. The RECOVERY BOOTED guidance window
        // (a separate owned window) floats above the overlay with the
        // “Apply from ADB” instructions, so the user can still act on the
        // phone without the app looking finished.
        // The cover belongs to the WRITE stage and the stage-1 wait. Once the
        // package is applied (stage >= 2, 90%) the work moves to the phone and
        // to the ADDITIONAL FILES tab, so the cover must drop: it used to stay
        // up for the rest of the session, still animating the transfer diagram,
        // which read as "still flashing" while the phone sat in recovery. The
        // footer keeps the 90% value, the session and ABORT.
        public Visibility FlashOverlayVisibility =>
            Utilities.DeviceStateRules.OverlayVisible(IsFlashing, _payloadStage, _romInstallWaitingRecovery)
                ? Visibility.Visible : Visibility.Collapsed;

        // Overlay headline that follows the session state.
        // The decision lives in Utilities.DeviceStateRules so the payload stage
        // machine is covered by the offline tests: stage 2 is set the moment the
        // package is applied (90%), while IsFlashing only clears when the 90%
        // block returns — checking IsFlashing first claimed a running flash while
        // the phone was already rebooting into recovery.
        public string FlashOverlayTitle =>
            Utilities.DeviceStateRules.OverlayTitle(IsFlashing, _payloadStage, _romInstallWaitingRecovery, _busyOverlayTitle);

        // Short operations (reboots, wipes, backups) set their own headline so
        // the cover says what the user actually clicked instead of the generic
        // 'FLASHING IN PROGRESS'. It is picked up by FlashOverlayTitle and
        // cleared when the operation finishes.
        private string _busyOverlayTitle;
        private void SetBusyOverlayTitle(string title)
        {
            if (_busyOverlayTitle == title) return;
            _busyOverlayTitle = title;
            RaiseFlashOverlayChanged();
        }

        private void RaiseFlashOverlayChanged()
        {
            OnPropertyChanged(nameof(FlashOverlayVisibility));
            OnPropertyChanged(nameof(FlashOverlayTitle));
        }

        // ---------- Full-page welcome (sidebar becomes a full view) ----------
        // The app opens on a full-width page that shows only the device status.
        // Once a device is connected the page asks "What do you want to do
        // today?" with FLASH A ROM / FLASH FILES; picking one slides the page
        // left into the sidebar and reveals the matching tab. Once left, the
        // page never returns for the rest of the session.
        private bool _appEntered;
        public Visibility WelcomeVisibility => _appEntered ? Visibility.Collapsed : Visibility.Visible;
        public Visibility WelcomeNoDeviceVisibility => DeviceConnected ? Visibility.Collapsed : Visibility.Visible;
        public Visibility WelcomeDeviceVisibility => DeviceConnected ? Visibility.Visible : Visibility.Collapsed;
        // "adb sees the phone but the PC has no permission" and "adb sees
        // nothing" need different steps; the welcome page used to show only
        // the second one.
        public Visibility WelcomeUnauthorizedVisibility =>
            _currentPhoneMode == DeviceMode.Unauthorized ? Visibility.Visible : Visibility.Collapsed;

        // The main TabControl index (ROM=0, ADDITIONAL FILES=1, LOGS=2).
        public int SelectedTabIndex { get => _selectedTabIndex; set => SetField(ref _selectedTabIndex, value); }
        private int _selectedTabIndex;

        private void EnterAppCore()
        {
            if (_appEntered) return;
            _appEntered = true;
            OnPropertyChanged(nameof(WelcomeVisibility));
            // First-run guided tour: starts when the user leaves the welcome
            // page (the welcome screen owns the very first moment; the tour
            // explains what comes after). Shown once ever, skippable.
            StartTourIfNeeded();
        }

        public void EnterAppFlashRom() { EnterAppCore(); SelectedTabIndex = 0; }
        public void EnterAppFlashFiles() { EnterAppCore(); SelectedTabIndex = 1; }
        public void EnterAppSkip() { EnterAppCore(); }

        // Payload ROM install session: the footer and progress bar stay visible
        // from stage 1 until the system actually boots. Progress contract:
        //   60%  stage 1 (boot chain) written
        //   90%  ROM applied via sideload
        //   95%  GAPPS / add-on zip applied
        //   100% system successfully booted
        private bool _payloadSessionActive;
        private int _payloadStage;
        // One-shot log guard: note the mid-install device hold once per session.
        private bool _deviceHoldLogged;
        // Stage 1 of a two-stage ROM install is written, the device is
        // rebooting to recovery and the package will install by itself. Until
        // the sideload session takes over, the flashing footer must stay
        // visible — the install is NOT finished just because the writes are.
        private bool _romInstallWaitingRecovery;
        // Standalone ZIP applied on ADDITIONAL FILES: the phone's installer is
        // working and the app waits for boot, slot and build verification.
        private bool _standaloneUpdatePending;
        private bool _standaloneRomUpdate;
        // Keep the 100% completion bar visible after the session closes until
        // the next operation starts — the user must be able to see the result.
        private bool _showInstallCompleteResult;
        // Last sideload-entry failure, shown on screen (toast + step strips).
        private string _lastSideloadEntryError;
        /// <summary>Sets the stage-1 wait flag and refreshes the footer/abort bindings.</summary>
        private void SetRomInstallWaitingRecovery(bool value)
        {
            if (_romInstallWaitingRecovery == value) return;
            _romInstallWaitingRecovery = value;
            OnPropertyChanged(nameof(FlashProgressVisibility));
            OnPropertyChanged(nameof(FooterAbortEnabled));
            RaiseFlashOverlayChanged();
        }
        private void SetStandaloneUpdatePending(bool pending, bool romUpdate)
        {
            _standaloneUpdatePending = pending;
            _standaloneRomUpdate = pending && romUpdate;
            OnPropertyChanged(nameof(FlashProgressVisibility));
            OnPropertyChanged(nameof(FooterAbortEnabled));
            RaiseFlashOverlayChanged();
        }
        private string SessionLockedSerial =>
            Utilities.DeviceStateRules.SessionLockedSerial(
                IsFlashing, _payloadSessionActive, _romInstallWaitingRecovery,
                _standaloneUpdatePending, _currentDeviceSerial);
        private bool InstallSessionActive =>
            _payloadSessionActive || _romInstallWaitingRecovery || _standaloneUpdatePending;
        public bool PayloadSessionActive => _payloadSessionActive;

        /// <summary>Stage transition — the overlay headline follows it.</summary>
        private void SetPayloadStage(int stage)
        {
            if (_payloadStage == stage) return;
            _payloadStage = stage;
            RaiseFlashOverlayChanged();
        }
        public bool FooterAbortEnabled => IsFlashing || _payloadSessionActive || _romInstallWaitingRecovery || _standaloneUpdatePending;

        // Reads the device's build fingerprint over adb (null when the device
        // is unreachable or unauthorized - callers treat null as "unknown").
        private async Task<string> GetDeviceFingerprintAsync(string serial)
        {
            try
            {
                var output = await _processManager.GetOutputAsync(
                    ToolPathResolver.GetToolPath("adb"),
                    "-s " + serial + " shell getprop ro.build.fingerprint",
                    timeout: TimeSpan.FromSeconds(10));
                return string.IsNullOrWhiteSpace(output) ? null : output.Trim();
            }
            catch
            {
                return null;
            }
        }

        // Reads the device's active A/B slot suffix ("_a"/"_b"; "" on
        // non-A/B devices - callers treat empty as "no signal").
        private async Task<string> GetDeviceSlotAsync(string serial)
        {
            try
            {
                var output = await _processManager.GetOutputAsync(
                    ToolPathResolver.GetToolPath("adb"),
                    "-s " + serial + " shell getprop ro.boot.slot_suffix",
                    timeout: TimeSpan.FromSeconds(10));
                return output == null ? null : output.Trim();
            }
            catch
            {
                return null;
            }
        }

        // The ROM's own name as the phone reports it. A Lineage-family build puts
        // it in ro.lineage.display.version ('ResurrectedRemix-20261207-OFFICIAL-onyx')
        // even while it keeps the stock fingerprint; RR also sets
        // ro.rr.display.version, and a ROM with neither still names itself in
        // ro.build.flavor ('clover_onyx-user'). On this POCO F7
        // ro.build.display.id is the stock 'CP2A.260605.016 release-keys', which
        // names no ROM — reading it first made the ROM warning skip every custom
        // ROM. When the phone answers nothing (it is in fastboot) or only with a
        // stock build id, the identity cached from the last adb session is used,
        // exactly like the fingerprint.
        private async Task<string> GetDeviceRomIdentityAsync(string serial)
        {
            if (string.IsNullOrWhiteSpace(serial)) return _lastConnectedDetails?.RomIdentity;
            string identity = null;
            try
            {
                var output = await _processManager.GetOutputAsync(
                    ToolPathResolver.GetToolPath("adb"),
                    "-s " + serial + " shell \"getprop ro.lineage.display.version; " +
                    "getprop ro.rr.display.version; getprop ro.modversion; " +
                    "getprop ro.build.flavor; getprop ro.build.display.id\"",
                    timeout: TimeSpan.FromSeconds(10));
                // Empty props print empty lines: keep their places.
                var lines = (output ?? string.Empty).Replace("\r", string.Empty).Split('\n');
                string At(int i) => i < lines.Length ? (lines[i] ?? string.Empty).Trim() : string.Empty;
                identity = DeviceStateRules.RomIdentityFromProps(
                    At(0), At(1), At(2), At(3), At(4), DeviceCodename);
            }
            catch
            {
                identity = null;
            }

            if (!string.IsNullOrWhiteSpace(identity) && DeviceStateRules.NamesRomFamily(identity))
                return identity;

            var cached = _lastConnectedDetails?.RomIdentity;
            if (!string.IsNullOrWhiteSpace(cached) && DeviceStateRules.NamesRomFamily(cached))
            {
                Log("[Plan] The phone names no ROM now ('" + (identity ?? "no answer") +
                    "') — using the ROM name from the last adb connection: '" + cached + "'.");
                return cached;
            }
            return identity;
        }

        private void BeginPayloadSession()
        {
            _sessionRomFile = SelectedFilePath;
            _sessionBackups.Clear();
            // Only a FRESH session starts at stage 0. Re-entering the session
            // for stage 2 must keep the stage stage 1 set when the boot chain
            // was written: the sideload result (90% / 95%) and the boot
            // completion (100%) both branch on it. Resetting it here left the
            // bar parked at 90% forever after the device booted to system.
            var startingFresh = !_payloadSessionActive;
            _payloadSessionActive = true;
            // The session now owns the progress UI — the stage-1 wait flag
            // hands over here.
            SetRomInstallWaitingRecovery(false);
            if (startingFresh) _payloadStage = 0; // stage 0 = partition flashing occupies 0-15%
            if (startingFresh)
            {
                _bootWithoutAdbPolls = 0;
                _installCompletedAfterBoot = false;
                _lastMediaProbeUtc = DateTime.MinValue;
                _lastMediaProbeResult = false;
            }
            _additionalFilesSwitched = false;
            OnPropertyChanged(nameof(PayloadSessionActive));
            OnPropertyChanged(nameof(FlashProgressVisibility));
            OnPropertyChanged(nameof(FooterAbortEnabled));
        }

        private bool _backupNudged;
        /// <summary>The ROM zip the user chose for the guided-root stock
        /// image — honoured ahead of the staged ROM and RECENT.</summary>
        private string _guidedRomZip;
        /// <summary>A1: set after a patched root image flashed and rebooted —
        /// the monitor then verifies root automatically once the system boots.</summary>
        private bool _awaitingRootVerify;

        private void EndPayloadSession()
        {
            CancelSlotWait("payload session ended");
            _payloadSessionActive = false;
            _standaloneUpdatePending = false;
            _standaloneRomUpdate = false;
            SetPayloadStage(0);
            SetRomInstallWaitingRecovery(false);
            _additionalFilesSwitched = false;
            // One gentle nudge per app run, exactly when it matters: the
            // phone is healthy RIGHT NOW, and persist/modem/radio cannot be
            // re-downloaded after a mistake.
            if (!_backupNudged)
            {
                _backupNudged = true;
                var autoBackup = false;
                try { autoBackup = Properties.Settings.Default.AutoBackupAfterFlash; } catch { }
                if (autoBackup)
                {
                    // A4: opt-in — run the critical backup NOW, while the phone
                    // is healthy, without asking again every flash.
                    Log("[Plan] Auto-backup after flash is ON — running BACKUP CRITICAL now (the phone returns to the system afterwards).");
                    // Observe the fault: a fire-and-forget task used to lose it.
                    _ = BackupCriticalPartitionsAsync().ContinueWith(
                        t => Log("[Backup] Automatic backup failed: " +
                                 t.Exception?.GetBaseException().Message),
                        System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
                }
                else
                {
                    Log("[Plan] The phone is healthy right now — a good moment for BACKUP CRITICAL (DEVICE tab): " +
                        "persist, modem and radio data cannot be re-downloaded once lost. (Turn it on in SETTINGS: " +
                        "'Back up critical partitions automatically after every flash'.)");
                }
            }
            OnPropertyChanged(nameof(PayloadSessionActive));
            OnPropertyChanged(nameof(FlashProgressVisibility));
            OnPropertyChanged(nameof(FooterAbortEnabled));
        }

        // Guards the monitor-driven stage-2 auto-apply against double-firing.
        private bool _payloadAutoApplyRunning;

        // Set once per payload session when the monitor moves the app to the
        // ADDITIONAL FILES tab because the device rebooted to recovery.
        private bool _additionalFilesSwitched;

        // The device's build fingerprint captured before a payload install.
        // When a dropped sideload link leaves the outcome unknown, the monitor
        // re-reads the fingerprint after the reboot: a change proves the new
        // ROM applied - no user confirmation needed.
        private string _preFlashFingerprint;

        // The fingerprint observed after the install completed (session report).
        private string _lastFlashFingerprint;

        // The active A/B slot captured before a payload install. Applying a
        // payload OTA switches the slot even when re-flashing the identical
        // ROM, so this catches the "same ROM again" case that a fingerprint
        // comparison cannot.
        private string _preFlashSlot;

        // Consecutive polls with no adb and no fastboot while a payload session
        // waits for the boot. The media-device probe runs only after enough of
        // them: a fresh install has USB debugging off, so a phone that booted
        // answers nothing on either transport.
        private int _bootWithoutAdbPolls;

        // Set once the session reached 100% from a boot signal — a media device
        // with no adb, or adb in the system — so the slot wait and the monitor
        // never complete the same install twice.
        private bool _installCompletedAfterBoot;

        // Set when a stage-1 sideload attempt ends in an adb error: the link
        // can drop the moment the package finishes and the device reboots, so
        // a failure here is AMBIGUOUS — resolved when the next device state
        // is known (see the monitor's AdbSystem branch).
        private bool _sideloadAttemptFailed;

        // The themed RECOVERY BOOTED guidance window closes itself the moment
        // the app detects sideload — through any of its detection paths.
        public event Action SideloadGuidanceClosed;
        private void RaiseSideloadGuidanceClosed()
        {
            try { SideloadGuidanceClosed?.Invoke(); }
            catch { /* closing a popup must never take the flow down */ }
        }

        // ---------- Sideload progress ramp ----------
        // adb sideload does not print the device's install percentage on every
        // build, so the bar is driven by a time-based estimate over the package
        // size (clamped below 90 until the real completion event). If adb DOES
        // stream percentages they override the estimate, so the bar tracks the
        // same 0-100 the recovery screen shows, mapped onto 15-90.
        private DispatcherTimer _sideloadRampTimer;
        private DateTime _sideloadRampStart;
        private double _sideloadRampExpectedMs;
        private double _sideloadRampStreamedPct = -1;
        private bool _sideloadRampActive;
        // The transfer is the longest silent stretch of an install. adb flushes
        // its own counters late, so the app must show and log its progress
        // itself — the field holds the last logged percentage for that.
        private int _sideloadLastLoggedPct = -1;
        private DateTime _sideloadRampLastLogged;

        private void StartSideloadRamp(string filePath)
        {
            StopSideloadRamp();
            long bytes = 0;
            try { bytes = new FileInfo(filePath).Length; } catch { }
            _sideloadRampExpectedMs = bytes > 0
                ? bytes / 6.5e6 * 1000.0
                : TimeSpan.FromMinutes(10).TotalMilliseconds;
            _sideloadRampStart = DateTime.UtcNow;
            _sideloadRampStreamedPct = -1;
            _sideloadLastLoggedPct = -1;
            _sideloadRampLastLogged = DateTime.UtcNow;
            _sideloadRampActive = true;
            if (_sideloadRampTimer == null)
            {
                _sideloadRampTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
                _sideloadRampTimer.Tick += (s, e) =>
                {
                    if (!_sideloadRampActive) { _sideloadRampTimer.Stop(); return; }
                    if (_payloadSessionActive && _payloadStage != 1 && _payloadStage != 2) { StopSideloadRamp(); return; }
                    var elapsed = (DateTime.UtcNow - _sideloadRampStart).TotalMilliseconds;
                    var estPct = _sideloadRampExpectedMs > 0
                        ? Math.Min(1.0, elapsed / _sideloadRampExpectedMs) * 100
                        : 0;
                    var shownPct = _sideloadRampStreamedPct >= 0 ? _sideloadRampStreamedPct : estPct;
                    // Say how far the transfer is, in the cover text: a still
                    // caption for 8 minutes read as a frozen app.
                    var pctLabel = Math.Round(shownPct);
                    if (_payloadSessionActive && _payloadStage == 1)
                    {
                        var mapped = Math.Min(15 + shownPct * 0.75, 89.5);
                        UpdateProgress(mapped, $"SIDELOADING ROM… {pctLabel:0}%");
                    }
                    else if (_payloadSessionActive && _payloadStage == 2)
                    {
                        var mapped = Math.Min(90 + shownPct * 0.05, 94.9);
                        UpdateProgress(mapped, $"APPLYING ADD-ON ZIP… {pctLabel:0}%");
                    }
                    else
                    {
                        // Standalone sideload (installer zips, add-ons applied
                        // outside a payload session): the bar used to freeze —
                        // now it follows the same estimated-pace ramp.
                        var mapped = Math.Min(5 + shownPct * 0.85, 89.5);
                        UpdateProgress(mapped, $"SIDELOADING PACKAGE… {pctLabel:0}%");
                    }
                    // A heartbeat every 15 s: the log then shows the transfer
                    // moving instead of one wall of lines when it ends.
                    if ((DateTime.UtcNow - _sideloadRampLastLogged).TotalSeconds >= 15)
                    {
                        _sideloadRampLastLogged = DateTime.UtcNow;
                        Log($"[Sideload] Transfer running — about {pctLabel:0}% " +
                            $"({(DateTime.UtcNow - _sideloadRampStart).TotalSeconds:0}s elapsed). " +
                            "The phone is reading the package; adb prints its own counters when its buffer flushes.");
                    }
                };
            }
            _sideloadRampTimer.Start();
        }

        private void StopSideloadRamp()
        {
            _sideloadRampActive = false;
            _sideloadRampTimer?.Stop();
        }

        private async Task AutoApplyPayloadStage2Async()
        {
            try
            {
                if (_payloadStage != 1 || IsFlashing) return;
                // A mid-transfer failure (USB glitch, adb hiccup) leaves the
                // device STILL in sideload with no state change to re-trigger
                // the monitor — retry a bounded number of times while the
                // device keeps offering sideload.
                for (int attempt = 1; attempt <= 3; attempt++)
                {
                    if (_payloadStage != 1) break;
                    var applied = await SideloadUpdateAsync(SelectedFilePath, allowRebootChain: false);
                    if (applied)
                    {
                        // adb only proves the package was DELIVERED. The slot
                        // switch update_engine asks for is refused by some
                        // bootloaders (this POCO F7 answers '-2: Operation
                        // failed'), which leaves the phone booting the old slot
                        // with the new boot chain written over it. Check with the
                        // bootloader and switch the slot if it did not.
                        // The slot check now lives at the end of
                        // SideloadUpdateAsync so the manual two-stage install
                        // gets it too; running it here as well would double it.
                        return;
                    }
                    Log($"[Plan] Stage 2 — sideload attempt {attempt} of 3 failed" +
                        (attempt < 3 ? "; retrying in 10 seconds…" : "; the session keeps waiting. " +
                        "Enter 'Apply update from ADB' again to retry."));
                    if (attempt >= 3) break;
                    await Task.Delay(10000);
                    var det = await _flashService.DetectModeAsync(
                        CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);
                    if (det != "Sideload")
                    {
                        Log("[Plan] Stage 2 — the device left sideload; waiting for it to re-enter (no time limit).");
                        return;
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"[ERROR] Stage 2 auto-apply failed: {ex.Message}");
            }
            finally
            {
                _payloadAutoApplyRunning = false;
            }
        }

        /// <summary>"a"/"b" from "A"/"B"/"_a"; null when the value carries no slot.</summary>
        private static string NormalizeSlot(string slot)
        {
            var s = (slot ?? string.Empty).Trim().TrimStart('_').ToLowerInvariant();
            return s == "a" || s == "b" ? s : null;
        }

        /// <summary>
        /// A payload OTA writes the slot that was INACTIVE when the install
        /// started, then asks the device to boot it. That switch runs through the
        /// recovery's boot_control HAL, which some bootloaders refuse: this POCO
        /// F7 answers "SetActiveBootSlot(1) failed ... '-2: Operation failed'",
        /// update_engine then reports kPostInstallRunnerError, and the phone is
        /// left on the OLD slot with the NEW boot chain written over it — it
        /// cannot boot. Once the package is delivered, ask the bootloader which
        /// slot is current, switch it if the installer could not, verify, then
        /// boot the ROM.
        /// </summary>
        /// <summary>
        /// One slot check at a time: the sideload path and the device monitor can
        /// both notice the phone sitting in the bootloader after an install.
        /// </summary>
        private async Task EnsurePayloadSlotActiveAsync()
        {
            if (_slotCheckRunning) return;
            _slotCheckRunning = true;
            try { await EnsurePayloadSlotActiveCoreAsync(); }
            finally
            {
                _slotCheckRunning = false;
                _slotWaitActive = false;
            }
        }

        private bool _slotCheckRunning;
        /// <summary>Cancelled when a NEW sideload starts or the payload session
        /// ends — a stale slot-waiter must never reboot the phone during another
        /// operation's transfer (it killed a GApps sideload at 47%).</summary>
        private CancellationTokenSource _slotWaitCts;

        private bool _slotWaitActive;
        private void CancelSlotWait(string why)
        {
            var wasActive = _slotWaitActive;
            try { _slotWaitCts?.Cancel(); } catch { }
            _slotWaitCts = new CancellationTokenSource();
            _slotWaitActive = false;
            if (Utilities.DeviceStateRules.ShouldLogSlotWaitCancel(wasActive, why))
                _logger.Debug("Slot wait cancelled: {Message}", why);
        }

        private async Task EnsurePayloadSlotActiveCoreAsync()
        {
            CancelSlotWait(null);          // fresh wait, fresh token
            _slotWaitActive = true;
            var token = _slotWaitCts.Token;
            var pre = NormalizeSlot(_preFlashSlot);
            if (pre == null)
            {
                Log("[Slot] The pre-install slot is unknown, so the slot this update wrote to cannot be " +
                    "checked. If the phone does not boot, use REBOOT TO BOOTLOADER and read 'current-slot'.");
                return;
            }

            var target = pre == "a" ? "b" : "a";

            // The installer keeps working after the transfer ends: it applies the
            // payload and reboots the phone itself. Demanding the bootloader now
            // would cut that off, so wait for the phone to settle first. A package
            // that writes firmware usually ends up parked in the bootloader rather
            // than in the new system, which is why the session used to stall at 90%.
            var reachedBootloader = false;
            // Did anything answer on either transport during the wait? A phone
            // that BOOTED with USB debugging off answers nothing at all, and
            // that silence must not be reported as a timed-out installer.
            var answeredAfterInstall = false;
            // Local count: the device monitor polls the same phone and keeps its
            // own counter, so a shared one would be reset under this loop.
            var silentPolls = 0;
            for (int waited = 0; waited < 144; waited++)
            {
                var mode = await _flashService.DetectModeAsync(CurrentDeviceSerial, token);
                if (!string.IsNullOrEmpty(mode) && mode != "Disconnected")
                    answeredAfterInstall = true;
                if (mode == "Fastboot" || mode == "FastbootD") { reachedBootloader = true; break; }

                // A fresh install has USB debugging off: a phone that booted
                // into setup answers NEITHER adb nor fastboot for as long as the
                // user leaves it alone. Windows still shows it as a MEDIA device
                // (MTP), and only a booted Android exposes that. Without this
                // signal the run waited six minutes and then called a good
                // install unconfirmed.
                if ((string.IsNullOrEmpty(mode) || mode == "Disconnected") &&
                    ++silentPolls >= 8 &&
                    await IsPhoneUpWithoutAdbAsync())
                {
                    CompleteInstallAfterBootWithoutAdb();
                    return;
                }

                // A recovery's adbd also answers "device" for a short while after
                // the install (its shell is closed, though), so "AdbSystem" on its
                // own does not prove the ROM booted. Without this the wait ended
                // minutes early, the slot was never verified, and the phone was
                // declared 100% while it was still restarting.
                if (mode == "AdbSystem" && await IsSystemFullyBootedAsync())
                {
                    Log("[Slot] The phone booted the installed ROM by itself — no slot fix needed.");
                    // adb answers here, so USB debugging is ON: read the ROM back
                    // and never claim it is off.
                    await CompleteInstallAfterBootWithAdbAsync();
                    return;
                }

                if (waited % 12 == 0)
                {
                    Log(waited == 0
                        ? "[Slot] Waiting for the installer to finish on the phone before checking the slot..."
                        : $"[Slot] Still waiting for the phone ({waited * 5 / 2}s) — the installer is applying the package.");
                    UpdateProgress(90, "Installer running on the phone");
                }

                try { await Task.Delay(2500, token); }
                catch (OperationCanceledException)
                {
                    Log("[Slot] Installer wait ended — a new operation took over the device.");
                    return;   // never reboot during someone else's transfer
                }
            }

            if (!reachedBootloader)
            {
                if (!answeredAfterInstall)
                {
                    // Six minutes of silence on both transports. On a fresh
                    // install that is the NORMAL end, not a failure: USB
                    // debugging is off, so a phone that booted into setup is
                    // invisible to adb. Say what the silence means and give the
                    // one action that finishes the check.
                    Log("[Slot] Nothing answered adb or fastboot for six minutes, and Windows never listed the " +
                        "phone as a media device either — so this is not a quiet boot with USB debugging off: the " +
                        "cable is unplugged, the phone is off, or it is stuck before Android starts. Plug it in " +
                        "(or turn on Developer options → USB debugging): the monitor finishes the check and the " +
                        "session closes at 100% by itself.");
                    UpdateProgress(90, "INSTALL UNCONFIRMED — TURN ON USB DEBUGGING");
                    RomStepText = "STEP 4: the package is installed and the phone left recovery. The app cannot " +
                        "confirm the first boot because a fresh install has USB debugging off. Turn it on " +
                        "(Settings → About phone → tap Build number 7 times → Developer options → USB debugging) " +
                        "and the session closes at 100% on its own.";
                    AdditionalStepText = "Install unconfirmed — turn on USB debugging and the app finishes the check.";
                    return;
                }

                // The phone answered, but never reached fastboot or a booted
                // system: leave the decision to the user. Rebooting from here
                // once killed a GApps sideload that had started meanwhile.
                Log("[Slot] The installer wait timed out — the slot check is left to you. " +
                    "If the phone does not boot, use REBOOT TO BOOTLOADER and check 'current-slot'.");
                return;
            }

            // The phone landing in the bootloader is the first real verdict of
            // the install: the target slot was tried and did not boot, or the
            // apply itself failed. Read the bootloader's own flags before
            // touching the slot, so a failed boot is visible in the log instead
            // of looking like a slot mix-up.
            var slotHealth = await _flashService.QuerySlotHealthAsync(
                CurrentDeviceSerial, token, verbose: false);
            if (!string.IsNullOrWhiteSpace(slotHealth))
            {
                Log("[Slot] Bootloader slot status after the install: " + slotHealth + ". " +
                    "A slot that lost retries — or reads UNBOOTABLE — was tried and did not boot: that is the " +
                    "install failing, not a slot mix-up.");
            }

            // The recovery HAL is the component that refused the switch, so the
            // answer has to come from the bootloader itself.
            Log("[Slot] Asking the bootloader about the active slot — the installer's own switch cannot be " +
                "taken on trust.");
            if (!await EnsureFastbootAsync())
            {
                Log("[ERROR] The active slot stays unchecked. Run REBOOT TO BOOTLOADER and read " +
                    "'current-slot' before booting.");
                return;
            }

            var current = NormalizeSlot(await _flashService.QueryActiveSlotAsync(CurrentDeviceSerial, token));
            if (current == target)
            {
                Log("[Slot] ✓ The installer switched the slot — the bootloader reports " +
                    target.ToUpperInvariant() + ", which is where the package was written.");
            }
            else
            {
                Log("[WARNING] The package installed to slot " + target.ToUpperInvariant() +
                    ", but the bootloader still boots " + (current?.ToUpperInvariant() ?? "an unknown slot") +
                    ". Switching it so the new ROM can boot...");

                var set = await _flashService.SetActiveSlotAsync(CurrentDeviceSerial, target, token);
                if (!set.Success)
                {
                    Log("[ERROR] The slot switch was refused: " + set.Message);
                    Log("[ERROR] Nothing else was changed and the phone is in the bootloader: run " +
                        "'fastboot --set-active=" + target + "', then boot it.");
                    return;
                }

                var after = NormalizeSlot(await _flashService.QueryActiveSlotAsync(CurrentDeviceSerial, token));
                if (after != target)
                {
                    Log("[ERROR] The bootloader still reports " + (after?.ToUpperInvariant() ?? "an unknown slot") +
                        " after the switch — boot the phone manually and check the LOGS tab.");
                    return;
                }
                Log("[Slot] ✓ Slot switched to " + target.ToUpperInvariant() + ".");
            }

            var boot = await _flashService.RebootAsync(CurrentDeviceSerial, "system", token);
            if (boot.Success)
                Log("[Slot] Rebooting to system — the ROM is verified once it boots (100%).");
            else
                Log("[ERROR] Reboot to system failed: " + boot.Message + " — use REBOOT TO SYSTEM when ready.");
        }

        // C22: the window title carries the current state
        public string WindowTitle => IsFlashing
            ? "SR Flasher — FLASHING"
            : $"SR Flasher — {_deviceModeDisplay}";

        // D2: a live badge on the ADDITIONAL FILES tab while the queue runs
        public Visibility QueueBadgeVisibility =>
            IsFlashing && BatchOperationManager.Instance.JobQueue.Any(j => j.Status == RomFlashJob.JobStatus.Queued)
                ? Visibility.Visible : Visibility.Collapsed;
        public string QueueBadgeText =>
            $"QUEUE {BatchOperationManager.Instance.JobQueue.Count(j => j.Status == RomFlashJob.JobStatus.Queued)} LEFT";

        // D3: idle footer bar (thin, always readable when a device is connected)
        public Visibility IdleFooterVisibility =>
            (!IsFlashing && DeviceConnected) ? Visibility.Visible : Visibility.Collapsed;
        public string IdleFooterLeft => DeviceConnected ? $"DEVICE: {_deviceModeDisplay}" : "NO DEVICE CONNECTED";
        public string IdleFooterRight =>
            string.IsNullOrEmpty(_lastFlashSummary) ? null : _lastFlashSummary;
        private string _lastFlashSummary = "";

        // ==================== After care (Simple mode) ====================
        // Shown after a successful flash in Simple mode: three honest next
        // steps instead of leaving the user staring at a finished flash.
        private string _flashJournal = string.Empty;

        public bool ShowAfterCare { get; private set; }

        public Visibility AfterCareVisibility => ShowAfterCare ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// The red route banner is only needed when THE PLAN does not already
        /// explain the route: Simple mode + payload reads the two-stage story
        /// from THE PLAN card, so the banner would repeat it right above.
        /// </summary>
        public Visibility RomRouteBannerVisibility
            => RomRouteVisibility == Visibility.Visible && !(IsSimpleMode && RomIsPayloadOta)
                ? Visibility.Visible
                : Visibility.Collapsed;

        private void RaiseAfterCare()
        {
            OnPropertyChanged(nameof(ShowAfterCare));
            OnPropertyChanged(nameof(AfterCareVisibility));
        }

        public string AfterCareHeadline { get; private set; } = "";

        public string AfterCareBody { get; private set; } = "";

        private void BeginFlashJournal(string headline)
        {
            _flashJournal = $"[{DateTime.Now:HH:mm:ss}] {headline}" + Environment.NewLine;
            ShowAfterCare = false;
            RaiseAfterCare();
        }

        private void Journal(string line) => _flashJournal += $"[{DateTime.Now:HH:mm:ss}] {line}" + Environment.NewLine;

        private void ShowAfterCarePanel(string headline, string body)
        {
            Journal(headline);
            _lastFlashSummary = headline;
            UpdateStepTrail();
            OnPropertyChanged(nameof(IdleFooterRight));
            AfterCareHeadline = headline;
            AfterCareBody = body + Environment.NewLine + Environment.NewLine + _flashJournal.TrimEnd();
            ShowAfterCare = true;
            RaiseAfterCare();
            OnPropertyChanged(nameof(AfterCareHeadline));
            OnPropertyChanged(nameof(AfterCareBody));
        }

        // ==================== Flash phases (footer) ====================
        // "Pending" (dim) / "Active" (red) / "Done" (green). The mapper below is
        // driven from the FlashService step names so the footer reflects the
        // pipeline instead of a percent that can sit frozen for minutes.
        public string FlashPhaseChecks { get; private set; } = "Pending";
        public string FlashPhaseWrite { get; private set; } = "Pending";
        public string FlashPhaseVerify { get; private set; } = "Pending";
        public string FlashPhaseReboot { get; private set; } = "Pending";

        /// <summary>The WRITE chip's caption: a counter, PREPARING, or APPLYING.</summary>
        public string FlashPhaseWriteLabel { get; private set; } = "WRITE";

        /// <summary>True while a phase runs without measurable progress (extraction, reboots, sideload).</summary>
        public bool FlashBarIndeterminate { get; private set; }

        private void SetFlashPhase(string checks, string write, string verify, string reboot,
                                   string writeLabel = null, bool indeterminate = false)
        {
            FlashPhaseChecks = checks; FlashPhaseWrite = write;
            FlashPhaseVerify = verify; FlashPhaseReboot = reboot;
            if (writeLabel != null) FlashPhaseWriteLabel = writeLabel;
            FlashBarIndeterminate = indeterminate;
            OnPropertyChanged(nameof(FlashPhaseChecks)); OnPropertyChanged(nameof(FlashPhaseWrite));
            OnPropertyChanged(nameof(FlashPhaseVerify)); OnPropertyChanged(nameof(FlashPhaseReboot));
            OnPropertyChanged(nameof(FlashPhaseWriteLabel)); OnPropertyChanged(nameof(FlashBarIndeterminate));
        }

        // FlashService ProgressChanged handler body — always invoked on the
        // Dispatcher thread (the subscription marshals when needed).
        private void OnFlashProgress(Services.FlashProgressEventArgs e)
        {
            double percent = e.Percent;
            string text = null;
            // Payload session remap: the sideload stages occupy a fixed
            // slice of the whole install so the bar hits exactly 90% when
            // the ROM is applied and 95% when an add-on zip is applied.
            if (_payloadSessionActive)
            {
                if (_payloadStage == 0 && e.Step != "Sideload")
                {
                    // Stage 1: partition flashes occupy 0-15% of the whole
                    // install. Sideload events are EXCLUDED here — a raw
                    // device "1%" mapped into this slice would show ~1%
                    // instead of the slice start.
                    percent = e.Percent * 0.15;
                }
                else if (e.Step == "Sideload")
                {
                    // Sideload events at ANY stage: the slice contract wins.
                    // Stage 0 (shouldn't happen) and stage 1 park/track on
                    // 15-90; stage 2 (add-on zip) tracks on 90-95.
                    var isRomStage = _payloadStage < 2;
                    var sliceBase = isRomStage ? 15.0 : 90.0;
                    var sliceWidth = isRomStage ? 0.75 : 0.05;
                    if (e.Percent <= 5)
                    {
                        // The fixed "Applying update via ADB sideload..."
                        // kickoff event — park the bar on the slice start;
                        // the ramp timer takes it from here.
                        percent = sliceBase;
                    }
                    else
                    {
                        // adb streamed the device's real install percentage:
                        // track the same 0-100 the recovery screen shows,
                        // mapped onto the stage slice (15-90 / 90-95).
                        _sideloadRampStreamedPct = e.Percent;
                        percent = sliceBase + e.Percent * sliceWidth;
                        // Log the real, adb-reported percentage in 10% steps so
                        // the log carries the transfer while it happens.
                        if (e.Percent >= _sideloadLastLoggedPct + 10)
                        {
                            _sideloadLastLoggedPct = e.Percent;
                            Log($"[Sideload] The phone has read {e.Percent}% of the package.");
                        }
                    }
                    // Bar and text must agree — and the status text carries
                    // no percentage: the phone's own screen shows the ROM's
                    // progress. Raw device values never leak into the text.
                    text = _payloadStage < 2
                        ? $"SIDELOADING ROM… {e.Percent}%"
                        : $"APPLYING ADD-ON ZIP… {e.Percent}%";
                }
                else if (_payloadStage >= 2)
                {
                    percent = _payloadStage == 2 ? 90 : 95;
                    text = _payloadStage == 2
                        ? "Package delivered — installer running on the phone"
                        : "Add-on installed — waiting for system boot";
                }
            }
            if (text == null)
                text = string.IsNullOrWhiteSpace(e.Message)
                    ? $"{Math.Round(percent)}%"
                    : e.Message;
            if (!string.IsNullOrWhiteSpace(e.Partition))
                text = $"[{e.Partition}] {text}";
            UpdateProgress(percent, text);
            UpdateFlashPhases((int)Math.Round(percent), e.Step, e.Partition, e.Message);
        }

        private void UpdateFlashPhases(int percent, string step, string partition, string message)
        {
            step = step ?? string.Empty;
            var d = percent >= 100;

            // A payload session owns a defined progress slice at every stage
            // (partitions 0-15, ROM 15-90, add-on 90-95), so the value bar must
            // always track its percentage — never swap it for the indeterminate
            // pulse during reboots, extraction or sideload.
            var noPulse = _payloadSessionActive;

            if (d)
            {
                SetFlashPhase("Done", "Done", "Done", "Done", "WRITE", indeterminate: false);
                return;
            }

            if (step == "Flash partition")
            {
                if (partition == null)
                {
                    // The 85% "all partitions flashed" event.
                    SetFlashPhase("Done", "Done", "Active", "Pending", "WRITE");
                    return;
                }
                // Count "image i of n" from the message when present.
                var label = "WRITE";
                var m = System.Text.RegularExpressions.Regex.Match(message ?? "",
                    @"\((\d+)/(\d+)\)");
                if (m.Success) label = $"WRITE {m.Groups[1].Value}/{m.Groups[2].Value}";
                SetFlashPhase("Done", "Active", "Pending", "Pending", label);
                return;
            }

            if (step == "Prepare images" || step == "Sideload")
            {
                // Inside a payload session the boot chain is already written:
                // the sideloaded package applying itself is the VERIFY slice.
                if (_payloadSessionActive && step == "Sideload")
                {
                    SetFlashPhase("Done", "Done", "Active", "Pending",
                        "VERIFY — APPLYING", indeterminate: !noPulse);
                    return;
                }
                SetFlashPhase("Done", "Active", "Pending", "Pending",
                    step == "Sideload" ? "WRITE — APPLYING" : "WRITE — PREPARING",
                    indeterminate: !noPulse);
                return;
            }

            if (step == "Boot recovery" || step.StartsWith("Reboot"))
            {
                if (step == "Reboot to bootloader" && percent < 50)
                {
                    // Early travel: device is being brought INTO the bootloader.
                    SetFlashPhase("Active", "Pending", "Pending", "Pending", "WRITE", indeterminate: !noPulse);
                    return;
                }
                // Both the fastboot reboot after a partition flash and the
                // "Boot recovery" handoff light REBOOT — the write is done.
                SetFlashPhase("Done", "Done", "Done", "Active", "WRITE");
                return;
            }

            // Detect device / battery / lock / anti / wipe / slot all belong to CHECKS.
            SetFlashPhase("Active", "Pending", "Pending", "Pending", "WRITE");
        }


        // Theme and UI Features
        private string _logSearchTerm = string.Empty;
        private ObservableCollection<string> _filteredLogs;
        private ObservableCollection<string> _recentFiles;
        private ObservableCollection<RomFlashJob> _jobQueue;
        private bool _hasBatchJobs;
        private string _currentDeviceSerial = string.Empty;

        private string _logLevelFilter = "All";
        /// <summary>"All", "Errors" or "Warnings" — the severity chips on the LOGS tab.</summary>
        public string LogLevelFilter
        {
            get => _logLevelFilter;
            set
            {
                if (SetField(ref _logLevelFilter, value))
                {
                    OnPropertyChanged(nameof(LogEmptyMessage));
                    UpdateFilteredLogs();
                }
            }
        }

        private bool _followLogs = true;
        /// <summary>Keep the log scrolled to the newest line (L2).</summary>
        public bool FollowLogs
        {
            get => _followLogs;
            set => SetField(ref _followLogs, value);
        }

        public string LogSearchTerm
        {
            get => _logSearchTerm;
            set
            {
                if (SetField(ref _logSearchTerm, value))
                {
                    // The empty-state hint depends on the term, not just on
                    // whether any lines are visible.
                    OnPropertyChanged(nameof(LogEmptyMessage));
                    UpdateFilteredLogs();
                }
            }
        }

        /// <summary>
        /// Hint shown in the LOGS tab when the list is empty. Distinguishes
        /// "nothing logged yet" from "the search filter hid every line".
        /// </summary>
        public string LogEmptyMessage
        {
            get
            {
                var levelNote = _logLevelFilter == "All"
                    ? ""
                    : _logLevelFilter == "Errors" ? " with severity ERRORS"
                    : _logLevelFilter == "Warnings" ? " with severity WARNINGS"
                    : " showing flashing steps only";
                if (!string.IsNullOrWhiteSpace(_logSearchTerm))
                    return $"No log lines match \u201c{_logSearchTerm.Trim()}\u201d{levelNote}. Clear the log search or the severity filter to see everything again.";
                return "No log output yet — connect a device or select a ROM to see adb/fastboot activity here.";
            }
        }

        public ObservableCollection<string> FilteredLogs
        {
            get => _filteredLogs;
            set => SetField(ref _filteredLogs, value);
        }

        public ObservableCollection<string> RecentFiles
        {
            get => _recentFiles;
            set => SetField(ref _recentFiles, value);
        }

        public ObservableCollection<RomFlashJob> JobQueue
        {
            get => _jobQueue;
            set => SetField(ref _jobQueue, value);
        }

        public bool HasBatchJobs { get => _hasBatchJobs; private set => SetField(ref _hasBatchJobs, value); }

        /// <summary>
        /// Raw device serial as reported by adb/fastboot.
        /// Empty when no device is connected (meaning "any device" for tool commands).
        /// </summary>
        public string CurrentDeviceSerial
        {
            get => _currentDeviceSerial;
            private set
            {
                var previous = _currentDeviceSerial;
                if (SetField(ref _currentDeviceSerial, value))
                {
                    // A different phone must not inherit the previous phone's
                    // install session, probe or slot facts.
                    if (!string.IsNullOrWhiteSpace(previous) &&
                        !string.Equals(previous, value, StringComparison.OrdinalIgnoreCase))
                    {
                        var midSession = _payloadSessionActive || _romInstallWaitingRecovery || _standaloneUpdatePending;
                        if (midSession)
                        {
                            Log("[Device] Serial changed from " + previous + " to " + value +
                                " during a session — the session ends here and nothing is applied to the new phone.");
                            SetRomInstallWaitingRecovery(false);
                            EndPayloadSession();
                        }
                        _preFlashFingerprint = null;
                        _preFlashSlot = null;
                        _recoveryProbeDone = false;
                        RecoveryProbeSummary = string.Empty;
                        Log("[Device] Device changed to " + (string.IsNullOrWhiteSpace(value) ? "none" : value) +
                            "; probe, fingerprint and slot state reset.");
                        DeviceDashboard = new ObservableCollection<DeviceInfoRow>();
                    }
                    OnPropertyChanged(nameof(CurrentDeviceSerialDisplay));
                    // FIX: the settings-page backup path is per-device; it was
                    // never notified, so it went stale as devices changed.
                    OnPropertyChanged(nameof(BackupDirDisplay));
                }
            }
        }

        /// <summary>
        /// Friendly display text for the toolbar (never empty).
        /// </summary>
        public string CurrentDeviceSerialDisplay =>
            string.IsNullOrWhiteSpace(_currentDeviceSerial) ? "No device" : _currentDeviceSerial;

        // Battery guard settings
        private int _batteryThreshold = 30;

        /// <summary>True when the reported battery reading is below the
        /// recommended threshold (an unknown battery never warns).</summary>
        public bool IsBatteryBelowRecommended =>
            DeviceBatteryBarVisibility == Visibility.Visible && DeviceBatteryLevel < _batteryThreshold;

        /// <summary>
        /// Flash-time battery guard: when the reading is below the recommended
        /// value, a popup informs the user and lets them charge first or
        /// continue at their own risk. Continuing sets a one-run bypass on
        /// FlashService so its pre-flight logs a warning instead of failing.
        /// Returns false when the user chooses to charge first (abort flash).
        /// </summary>
        /// <summary>
        /// Hard-brick guard: anti-rollback consent. Runs on the flash pipeline
        /// thread, marshals the dialog to the UI thread. Fail-closed — any
        /// error showing the dialog counts as "no".
        /// </summary>
        private System.Threading.Tasks.Task<bool> RequestAntiRollbackConsentAsync(int antiVersion)
        {
            var app = System.Windows.Application.Current;
            if (app == null)
            {
                Log("[Anti-rollback] No UI available — refusing to continue (fail-safe).");
                return System.Threading.Tasks.Task.FromResult(false);
            }

            var tcs = new System.Threading.Tasks.TaskCompletionSource<bool>();
            app.Dispatcher.InvokeAsync(() =>
            {
                try
                {
                    var ok = Dialogs.ConfirmDialog.Show(
                        app.MainWindow,
                        "ANTI-ROLLBACK IS ACTIVE",
                        "This device's anti-rollback version is " + antiVersion + ".\n\n" +
                        "Flashing firmware built for an OLDER anti version will PERMANENTLY BRICK the device — " +
                        "the bootloader will refuse it and there is no recovery route. This cannot be undone.\n\n" +
                        "Most custom ROMs are fine — the danger is older official firmware or an old ROM release.\n\n" +
                        "!!If this package is a DOWNGRADE (older than what is on the phone now), STOP." +
                        "\nCheck the package's release notes for its anti-rollback version before continuing." +
                        "\n\nFlash anyway?",
                        "FLASH ANYWAY", "CANCEL — SAFER", danger: true);
                    tcs.SetResult(ok);
                }
                catch (Exception ex)
                {
                    _logger.Debug("Anti-rollback consent dialog failed: {Message}", ex.Message);
                    tcs.SetResult(false);
                }
            });
            return tcs.Task;
        }

        /// <summary>
        /// Hard-brick guard: flashing the boot chain to BOTH slots removes the
        /// device's fallback slot — a bad boot image written to both leaves no
        /// bootable slot. Warn and require consent when the user picked BOTH
        /// while boot-chain partitions are selected.
        /// </summary>
        public bool ConfirmBothSlotBootChainBeforeFlash()
        {
            if (!string.Equals(SlotChoice, "Both", StringComparison.OrdinalIgnoreCase))
                return true;

            var bootChain = GetFlashPartitions()
                .Where(p => p == "boot" || p == "init_boot" || p == "vendor_boot" || p == "dtbo")
                .ToList();
            if (bootChain.Count == 0) return true;

            var ok = Dialogs.ConfirmDialog.Show(
                System.Windows.Application.Current?.MainWindow,
                "BOTH SLOTS SELECTED",
                "This flash writes " + string.Join(", ", bootChain) + " to BOTH slots (A and B).\n\n" +
                "A/B devices keep a fallback slot — if one slot's boot chain is bad, the phone boots from the other. " +
                "Writing this boot chain to both slots removes that fallback: if the image is wrong for this device, " +
                "neither slot will boot and only an authorized EDL flasher can recover it.\n\n" +
                "Is the image verified for THIS device?",
                "FLASH BOTH SLOTS", "ACTIVE SLOT ONLY", danger: true);
            if (!ok)
            {
                SlotChoice = "Auto";
                Log("[Slot] Switched to the active slot after the both-slot boot-chain warning.");
                return true; // continue — with the safer slot choice
            }
            Log($"[Slot] User accepted writing {string.Join(", ", bootChain)} to BOTH slots.");
            return true;
        }

        public bool ConfirmLowBatteryBeforeFlash()
        {
            _flashService.AllowBelowMinBattery = false;   // every run re-prompts
            if (!IsBatteryBelowRecommended) return true;
            var ok = Dialogs.ConfirmDialog.Show(
                System.Windows.Application.Current?.MainWindow,
                "LOW BATTERY",
                $"The device battery is at {(int)DeviceBatteryLevel}% — below the recommended {_batteryThreshold}%.\n\n" +
                "If the phone loses power mid-flash, recovering it can be difficult.\n\n" +
                "Continue with the flash anyway?",
                "FLASH ANYWAY", "CHARGE FIRST", danger: true);
            if (!ok)
            {
                Log("[Battery] Flash cancelled at the low-battery warning — charge the device first.");
                return false;
            }
            _flashService.AllowBelowMinBattery = true;
            Log($"[Battery] Below the recommended {_batteryThreshold}% ({(int)DeviceBatteryLevel}%) — user chose to continue.");
            return true;
        }

        public int BatteryThreshold
        {
            get => _batteryThreshold;
            set
            {
                var clamped = Math.Max(0, Math.Min(90, value));
                if (SetField(ref _batteryThreshold, clamped))
                {
                    try
                    {
                        Properties.Settings.Default.BatteryThreshold = clamped;
                        Properties.Settings.Default.Save();
                    }
                    catch (Exception ex)
                    {
                        _logger.Debug("Failed to save battery threshold: {Message}", ex.Message);
                    }
                    _flashService.MinBatteryLevel = clamped;
                    OnPropertyChanged(nameof(DeviceBatteryBrush));
                    RefreshButtonStates();
                }
            }
        }

        public MainWindowViewModel()
        {
            _logger = LoggingService.Instance;
            _processManager = new ProcessManager();
            _romValidator = new RomValidator();
            _errorTranslator = new ErrorTranslator();
            _flashService = new FlashService();
            _flashService.MinBatteryLevel = _batteryThreshold;
            // Hard-brick guard: when the device has an ACTIVE anti-rollback
            // version, the flash service asks via this dialog before writing.
            _flashService.AntiRollbackConsentRequest = RequestAntiRollbackConsentAsync;
            _deviceDetailsService = new DeviceDetailsService(_processManager);

            InitStepTrail();

            // Wire flash service progress and logging to the UI. Progress
            // events arrive on the flash pipeline thread after the consent
            // await hops off the dispatcher — marshal everything to the UI
            // thread here, in one place, so no handler can ever mutate UI
            // state off-thread.
            _flashService.ProgressChanged += (s, e) =>
            {
                // Progress events arrive on the flash pipeline thread after
                // the consent await hops off the dispatcher — marshal to the
                // UI thread in ONE place so no handler can ever mutate UI
                // state off-thread.
                var dispatcher = System.Windows.Application.Current?.Dispatcher;
                if (dispatcher != null && !dispatcher.CheckAccess())
                {
                    dispatcher.Invoke(() => OnFlashProgress(e));
                    return;
                }
                OnFlashProgress(e);
            };
            _flashService.LogMessage += (s, m) => Log(m);

            _cts = new CancellationTokenSource();
            _ = CheckToolVersionsAsync();

            // Keep the toolbar theme label in sync with ThemeManager.
            ThemeManager.Instance.ThemeChanged += (s, e) =>
            {
                UpdateThemeLabel();
                OnPropertyChanged(nameof(IsThemeDark));
                OnPropertyChanged(nameof(IsThemeLight));
                OnPropertyChanged(nameof(IsThemeOled));
                OnPropertyChanged(nameof(IsThemeHighContrast));
                OnPropertyChanged(nameof(IsThemeAuto));
                OnPropertyChanged(nameof(AboutLogoPath));
            };
            UpdateThemeLabel();

            // Button states depend on the batch queue contents.
            BatchOperationManager.Instance.QueueChanged += (s, e) =>
            {
                HasBatchJobs = BatchOperationManager.Instance.JobQueue.Count > 0;
                RefreshButtonStates();
            };
            BatchOperationManager.Instance.JobStatusChanged += (s, e) => RefreshButtonStates();

            // Initialize the device card to the disconnected state.
            UpdateDeviceCard(new DeviceDetails { Mode = "Disconnected", BootloaderState = "Unknown", ActiveSlot = "Unknown" });

            LogMessages = new ObservableCollection<string>();
            _logBuffer = new List<string>();
            FilteredLogs = new ObservableCollection<string>();
            RecentFiles = new ObservableCollection<string>();
            LoadVerifiedDevices();
            RecentAdditional = new ObservableCollection<string>();
            BackupInventory = new System.Collections.ObjectModel.ObservableCollection<BackupInventoryItem>();
            RomLooseImages = new ObservableCollection<string>();
            DeviceDashboard = new ObservableCollection<DeviceInfoRow>();
            JobQueue = BatchOperationManager.Instance.JobQueue;
            HasBatchJobs = JobQueue.Count > 0;
            BatchOperationManager.Instance.JobQueue.CollectionChanged += (s, e) => HasBatchJobs = JobQueue.Count > 0;

            // Batch queue persistence: restore the previous session's queued jobs,
            // then keep the saved snapshot in sync as the queue changes.
            try
            {
                BatchOperationManager.Instance.RestoreQueue(Properties.Settings.Default.BatchQueue);
            }
            catch (Exception ex)
            {
                _logger.Debug("Failed to restore batch queue: {Message}", ex.Message);
            }
            BatchOperationManager.Instance.QueueChanged += (s, e) => SaveBatchQueue();
            BatchOperationManager.Instance.JobStatusChanged += (s, e) => SaveBatchQueue();

            // Initialize theme manager
            ThemeManager.Instance.ApplyTheme(ThemeManager.Instance.CurrentTheme);

            // Load recent files
            RefreshRecentFiles();
            RefreshRecentAdditional();

            _logger.Information("MainWindowViewModel initialized");

            // Restore the last used partition selection, then the view mode.
            WirePartitionOptions();
            LoadSavedPartitions();
            RefreshToolStatus();
            _isExpertMode = Properties.Settings.Default.ExpertMode;
            try { _autoBackupAfterFlash = Properties.Settings.Default.AutoBackupAfterFlash; } catch { }
            try { _backupBeforeCleanFlash = Properties.Settings.Default.BackupBeforeCleanFlash; }
            catch { _backupBeforeCleanFlash = true; }
            try { _batteryThreshold = Math.Max(0, Math.Min(90, Properties.Settings.Default.BatteryThreshold)); } catch { }
            try { _logRetentionDays = Math.Max(7, Math.Min(365, Properties.Settings.Default.LogRetentionDays)); } catch { }
            // U5: Windows' own animation setting is the default; the switch can add to it.
            try
            {
                Utilities.Motion.ReduceMotion = Properties.Settings.Default.ReduceMotion ||
                    !System.Windows.SystemParameters.ClientAreaAnimation;
            }
            catch { }
            // FIX: sync the persisted battery gate into FlashService — before this,
            // a saved threshold above 30% was silently ignored until the user
            // touched the slider again.
            _flashService.MinBatteryLevel = _batteryThreshold;

            // Remove leftover payload extraction folders from previous runs.
            _flashService.CleanTempExtractions();

            // Setup device monitor timer
            _deviceMonitorTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(2)
            };
            _deviceMonitorTimer.Tick += async (s, e) => await MonitorDeviceStateAsync();
        }

        /// <summary>
        /// Start monitoring device connection state.
        /// </summary>
        public void StartDeviceMonitoring()
        {
            _logger.Information("Starting device monitoring");
            _deviceMonitorTimer.Start();
        }

        /// <summary>
        /// Stop monitoring device connection state.
        /// </summary>
        public void StopDeviceMonitoring()
        {
            _logger.Information("Stopping device monitoring");
            _deviceMonitorTimer.Stop();
        }

        /// <summary>
        /// Toolbar label reflecting the current theme mode.
        /// </summary>
        public string ThemeLabel
        {
            get => _themeLabel;
            private set => SetField(ref _themeLabel, value);
        }

        private string _themeLabel = "Theme: Dark";

        private void UpdateThemeLabel()
        {
            var mode = ThemeManager.Instance.CurrentTheme;
            ThemeLabel = mode == ThemeManager.ThemeMode.Auto ? "Theme: Auto"
                : mode == ThemeManager.ThemeMode.Light ? "Theme: Light"
                : mode == ThemeManager.ThemeMode.Oled ? "Theme: OLED"
                : "Theme: Dark";
            UpdateWelcomeLogo();
        }

        // The welcome page's brand logo: the "on dark" art for Dark/OLED/Auto,
        // the "on light" art for Light. Rebuilt whenever the theme changes.
        public ImageSource WelcomeLogoImage
        {
            get => _welcomeLogoImage;
            private set => SetField(ref _welcomeLogoImage, value);
        }
        private ImageSource _welcomeLogoImage;

        private void UpdateWelcomeLogo()
        {
            var light = ThemeManager.Instance.EffectiveTheme == ThemeManager.ThemeMode.Light;
            var name = light ? "flasher-logo-on-light-256.png" : "flasher-logo-on-dark-256.png";
            try
            {
                WelcomeLogoImage = BitmapFrame.Create(new Uri(
                    "pack://application:,,,/Assets/" + name, UriKind.Absolute));
            }
            catch (Exception ex)
            {
                _logger.Debug("Welcome logo load failed: {Message}", ex.Message);
            }
        }

        /// <summary>
        /// Persist the current queued (pending) batch jobs to user settings.
        /// </summary>
        public void SaveBatchQueue()
        {
            try
            {
                Properties.Settings.Default.BatchQueue = BatchOperationManager.Instance.SerializeQueue();
                Properties.Settings.Default.Save();
            }
            catch (Exception ex)
            {
                _logger.Debug("Failed to save batch queue: {Message}", ex.Message);
            }
        }

        /// <summary>
        /// Load an optional brand logo PNG from a "Logos" folder next to the exe
        /// (e.g. Logos\Google.png). Returns null when absent — the letter badge is
        /// used as fallback.
        /// </summary>
        private ImageSource LoadBrandLogo(string brand)
        {
            if (string.IsNullOrWhiteSpace(brand)) return null;
            try
            {
                // Exe folder first (zip layout), then the all-in-one's
                // per-user extraction folder.
                var path = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logos", $"{brand.Trim()}.png");
                if (!File.Exists(path))
                    path = Path.Combine(Utilities.BundledTools.BundledLogosDir, $"{brand.Trim()}.png");
                if (!File.Exists(path)) return null;
                var img = new BitmapImage();
                img.BeginInit();
                img.CacheOption = BitmapCacheOption.OnLoad;
                img.UriSource = new Uri(path, UriKind.Absolute);
                img.EndInit();
                img.Freeze();
                return img;
            }
            catch (Exception ex)
            {
                _logger.Debug("Failed to load brand logo for '{Brand}': {Message}", brand, ex.Message);
                return null;
            }
        }

        /// <summary>
        /// Force an immediate device state refresh (F5).
        /// </summary>
        public async Task RefreshDeviceStateAsync()
        {
            if (IsFlashing)
            {
                Log("[Device] Refresh is paused while an operation runs.");
                ShowToast("Info", "Refresh paused",
                    "Refresh resumes when the current flash or install finishes.");
                return;
            }
            if (_isDetectingMode)
                return;

            await MonitorDeviceStateAsync();
        }

        /// <summary>
        /// v1.2 device picker: the user picked a serial on the DEVICE tab.
        /// The preference wins over every automatic rule (including the
        /// emulator-beats-phone ranking) until they pick differently.
        /// </summary>
        public async System.Threading.Tasks.Task SelectKnownDeviceAsync(string serial)
        {
            if (string.IsNullOrWhiteSpace(serial)) return;
            if (string.Equals(serial, CurrentDeviceSerial, StringComparison.OrdinalIgnoreCase))
            {
                _preferredDeviceSerial = serial;
                return;
            }
            var lockedSerial = SessionLockedSerial;
            if (!string.IsNullOrWhiteSpace(lockedSerial) &&
                !Utilities.DeviceStateRules.SerialMatches(serial, lockedSerial))
            {
                Log("[Devices] Ignored request to switch to '" + serial + "' — an install is active on '" + lockedSerial + "'.");
                ShowToast("Info", "Device locked",
                    "An install is in progress on " + lockedSerial + ". Wait for it to finish before switching devices.");
                return;
            }
            _preferredDeviceSerial = serial;
            Log("[Devices] Working with '" + serial + "' from now on — re-reading its state...");
            if (!IsFlashing && !_isDetectingMode)
                await MonitorDeviceStateAsync();
        }

        private async Task MonitorDeviceStateAsync()
        {
            if (IsFlashing || _isDetectingMode)
                return;

            _isDetectingMode = true;
            try
            {
                var (detectedMode, detectedSerial) = await DetectConnectedDeviceAsync();

                // During an operation/session the target serial is locked. If
                // the target is rebooting and another attached phone answers,
                // keep the target in Disconnected state instead of silently
                // switching the active device and resetting session state.
                var lockedSerial = SessionLockedSerial;
                if (!string.IsNullOrWhiteSpace(lockedSerial) &&
                    !Utilities.DeviceStateRules.SerialMatches(detectedSerial, lockedSerial))
                {
                    if (detectedMode != DeviceMode.Disconnected && !_ignoredOtherDeviceDuringSession)
                    {
                        _ignoredOtherDeviceDuringSession = true;
                        Log("[Monitor] The target phone " + lockedSerial +
                            " is not attached right now — keeping the session on it and ignoring another attached device.");
                    }
                    detectedMode = DeviceMode.Disconnected;
                    detectedSerial = lockedSerial;
                }
                else if (string.IsNullOrWhiteSpace(lockedSerial))
                {
                    _ignoredOtherDeviceDuringSession = false;
                }

                if (!string.Equals(detectedSerial, _currentDeviceSerial, StringComparison.OrdinalIgnoreCase))
                {
                    CurrentDeviceSerial = detectedSerial;
                }
                // Remember the last device that answered normally so it stays
                // preferred over another phone/emulator that appears later.
                if (!string.IsNullOrWhiteSpace(detectedSerial) && detectedMode != DeviceMode.Disconnected)
                    _preferredDeviceSerial = detectedSerial;

                // One service call gathers identity, versions, lock state, slot,
                // and battery (merging with cached values per serial).
                var details = await _deviceDetailsService.GetDetailsAsync(
                    detectedSerial, detectedMode.ToString(), _cts?.Token ?? CancellationToken.None);

                var previousState = $"{_currentPhoneMode}|{_currentActiveSlot}|{_currentLockStatus}";
                _currentPhoneMode = detectedMode;
                // The sidebar card and the session report both read this display
                // string, but it used to be refreshed only later in
                // UpdateDeviceCard — so a report written from the 100% completion
                // branch (same tick) named the PREVIOUS mode, e.g. UNAUTHORIZED
                // from the recovery handoff after the system had already booted.
                DeviceModeDisplay = ShortModeName(detectedMode.ToString());
                _currentActiveSlot = string.IsNullOrWhiteSpace(details.ActiveSlot) ? "Unknown" : details.ActiveSlot;
                _currentLockStatus = string.IsNullOrWhiteSpace(details.BootloaderState) ? "Unknown" : details.BootloaderState;
                var currentState = $"{_currentPhoneMode}|{_currentActiveSlot}|{_currentLockStatus}";

                if (previousState != currentState)
                {
                    var serialSuffix = string.IsNullOrWhiteSpace(detectedSerial)
                        ? string.Empty
                        : $" ({detectedSerial})";
                    Log($"[Monitor] Device state changed to: {_currentPhoneMode}{serialSuffix}");
                    if (_currentPhoneMode == DeviceMode.Unauthorized)
                        Log("[Monitor] The phone is connected but not authorized — accept the USB debugging prompt on its screen (the new ROM starts with no trusted hosts).");
                    if (_currentPhoneMode == DeviceMode.AdbRecoveryNoShell)
                        Log("[Monitor] The phone's recovery is connected, but its adb shell is closed: this recovery holds no " +
                            "authorized host key and shows no prompt to accept one (a data format erases /data/misc/adb/adb_keys). " +
                            "Nothing can be read from it over adb — use the recovery's own menu or Terminal on the phone, then boot " +
                            "the ROM. Sideload still works from this state.");
                    if (_currentPhoneMode == DeviceMode.Edl)
                        Log("[Monitor] The phone is in EMERGENCY DOWNLOAD mode (Qualcomm 9008) — this is the hard-brick state. " +
                            "SR Flasher cannot talk to it from here; recovery requires an authorized EDL flasher (e.g. MiFlash with the right credentials) or manufacturer service. " +
                            "Nothing was lost by trying — the device is simply not flashable in this state.");
                }

                // A payload install can end with the phone parked in the
                // bootloader, because a package that writes firmware reboots
                // there. Pick that up from the monitor so the session does not
                // sit at 90% once the install has actually finished. The same
                // check applies to a standalone ROM update.
                if (_currentPhoneMode == DeviceMode.Fastboot && !IsFlashing &&
                    ((_payloadSessionActive && _payloadStage >= 2) || _standaloneUpdatePending))
                {
                    Log("[Monitor] The phone came back in the bootloader after the install — checking the slot, then booting it.");
                    _ = EnsurePayloadSlotActiveAsync();
                }

                // P2: identify a booted custom recovery once per recovery
                // session (TWRP/OrangeFox vs stock, CLI, mounts, /tmp space).
                if (detectedMode == DeviceMode.AdbRecovery)
                {
                    if (!_recoveryProbeDone && !IsFlashing && !string.IsNullOrWhiteSpace(detectedSerial))
                        // Probe off the monitor path: six adb calls must not
                        // freeze device-state updates on a slow cable.
                        _ = ProbeRecoveryCapabilitiesAsync(detectedSerial);

                    // A deferred write verification from the recovery repair —
                    // run it now that the device offers a recovery shell.
                    if (!string.IsNullOrWhiteSpace(_pendingRecoveryVerifyHash) &&
                        !IsFlashing && !string.IsNullOrWhiteSpace(detectedSerial))
                    {
                        var pendingHash = _pendingRecoveryVerifyHash;
                        var pendingPartition = _pendingRecoveryVerifyPartition;
                        _pendingRecoveryVerifyHash = null;
                        _pendingRecoveryVerifyPartition = null;
                        await VerifyRecoveryReadbackViaAdbAsync(pendingPartition, pendingHash);
                    }
                }
                else if (_recoveryProbeDone)
                {
                    ResetRecoveryProbe();
                }

                // Payload session stage 2 auto-resume: whenever the device
                // shows up in sideload while the session is waiting (stage 1),
                // apply the ROM — no matter how long the user took on the
                // recovery screen. The ROM tab stays the home of the flow.
                if (_payloadSessionActive && _payloadStage == 1 && !IsFlashing &&
                    !_payloadAutoApplyRunning &&
                    detectedMode == DeviceMode.Sideload &&
                    !string.IsNullOrWhiteSpace(SelectedFilePath) && File.Exists(SelectedFilePath))
                {
                    _payloadAutoApplyRunning = true;
                    Log("[Plan] Stage 2 — sideload detected by the monitor; installing the ROM package...");
                    RaiseSideloadGuidanceClosed();
                    _ = AutoApplyPayloadStage2Async();
                }

                // Stage 2 follow-up: the ROM's own updater can send the device
                // back to recovery (e.g. the user chose "flash additional
                // files"). Move the app to the ADDITIONAL FILES tab; when the
                // device instead reboots to system, the 100% branch below ends
                // the session.
                // Stage 1 + a failed sideload link + the device booting to
                // system: the package may have applied anyway (adb often
                // errors out the moment the device reboots). Ask the user.
                if (_payloadSessionActive && _payloadStage == 1 && _sideloadAttemptFailed &&
                    detectedMode == DeviceMode.AdbSystem && !string.IsNullOrWhiteSpace(CurrentDeviceSerial))
                {
                    _sideloadAttemptFailed = false;
                    Log("[Plan] The sideload link dropped, but the device has rebooted to system - checking whether the new ROM is running...");
                    var currentFingerprint = await GetDeviceFingerprintAsync(CurrentDeviceSerial);
                    var currentSlot = await GetDeviceSlotAsync(CurrentDeviceSerial);
                    var fingerprintChanged =
                        !string.IsNullOrWhiteSpace(currentFingerprint) &&
                        !string.IsNullOrWhiteSpace(_preFlashFingerprint) &&
                        !string.Equals(currentFingerprint.Trim(), _preFlashFingerprint.Trim(),
                            StringComparison.OrdinalIgnoreCase);
                    // A payload OTA switches the active slot even when
                    // re-flashing the SAME ROM, so the slot covers the case a
                    // fingerprint comparison misses.
                    var slotSwitched =
                        !string.IsNullOrWhiteSpace(currentSlot) &&
                        !string.IsNullOrWhiteSpace(_preFlashSlot) &&
                        !string.Equals(currentSlot.Trim(), _preFlashSlot.Trim(),
                            StringComparison.OrdinalIgnoreCase);
                    var newRomRunning = fingerprintChanged || slotSwitched;
                    if (newRomRunning)
                    {
                        Log(newRomRunning
                            ? "[Plan] " +
                              (fingerprintChanged
                                  ? "Build fingerprint changed"
                                  : "Active slot switched (" + _preFlashSlot.Trim() + " -> " + currentSlot.Trim() + ")") +
                              " — the new ROM is running. Completing the install (100%)."
                            : "[Plan] The selected SYSTEM destination has booted after sideload. Completing the install (100%).");

                        if (RecoveryBackupExists)
                            Log("[Plan] Reminder: the ROM's payload replaced any custom recovery. " +
                                "The stock-recovery backup from " + _recoveryBackupStamp + " is on the PC if you need the old recovery back.");
                        _lastFlashFingerprint = currentFingerprint?.Trim();
                        _showInstallCompleteResult = true;
                        SaveSessionReport();
                        UpdateProgress(100, "System is up — install complete");
                            RomStepText = "STEP 4: Install complete — the ROM is installed and the system booted (100%).";
                            AdditionalStepText = "Install complete (100%) — the ROM is installed and the system is up.";
                            Journal("System booted — install complete (100%, sideload link had dropped).");
                            ShowToast("Success", "Install complete",
                                "The ROM is installed and the system is up.");
                            EndPayloadSession();
                            RefreshButtonStates();
                            System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                            {
                                Dialogs.ConfirmDialog.Show(
                                    System.Windows.Application.Current?.MainWindow,
                                    "INSTALL COMPLETE",
                                    "INSTALL COMPLETE" + "\n" + "\n" + "The ROM is installed and the system booted successfully.",
                                    "OK", null, danger: false);
                            }));
                        }
                        else
                        {
                            Log("[Plan] The build fingerprint is unchanged - the new ROM did not install. The session stays open; press INSTALL ROM to re-run.");
                            RomStepText = "STEP 3: The install did not finish. Press INSTALL ROM to re-run it " +
                                "(stage 1 re-flashes harmlessly and the package installs again).";
                            ShowToast("Install unfinished", "The ROM did not apply",
                                "The system booted the previous ROM. Press INSTALL ROM to re-run the install.");
                        }
                    }

                if (_payloadSessionActive && _payloadStage >= 2 &&
                    detectedMode == DeviceMode.AdbRecovery && !_additionalFilesSwitched)
                {
                    _additionalFilesSwitched = true;
                    Log("[Plan] Device returned to recovery after the ROM — switching to the ADDITIONAL FILES tab.");
                    RomStepText = "STEP 4: ROM installed — the device is in recovery. Flash GAPPS or other add-ons on the " +
                        "ADDITIONAL FILES tab (progress reaches 95%). The install completes at 100% once the system boots.";
                    SelectedTabIndex = 1;
                    RefreshButtonStates();
                }

                // A1: after a patched root image the phone reboots to the
                // system on its own — verify root automatically so the loop
                // closes hands-free (one check per flash).
                if (_awaitingRootVerify && detectedMode == DeviceMode.AdbSystem && !IsFlashing &&
                    !_payloadSessionActive)
                {
                    _awaitingRootVerify = false;
                    Log("[Root] The phone booted after the patched image — checking root automatically...");
                    await VerifyRootAsync();
                }

                // Payload or standalone update final stage: the system actually
                // booted — 100%. The same boot can arrive with USB debugging
                // OFF, when adb and fastboot stay silent: Windows then lists the
                // phone as a media device, which only a booted Android exposes.
                // Both paths finish at 100% and only the first one runs.
                var waitingForBoot = (_payloadSessionActive && _payloadStage >= 2) || _standaloneUpdatePending;
                if (waitingForBoot && detectedMode == DeviceMode.Disconnected)
                {
                    if (++_bootWithoutAdbPolls >= 8 && await IsPhoneUpWithoutAdbAsync())
                        CompleteInstallAfterBootWithoutAdb();
                }
                else if (detectedMode != DeviceMode.Disconnected)
                {
                    _bootWithoutAdbPolls = 0;
                }

                if (_payloadSessionActive && _payloadStage >= 2 &&
                    detectedMode == DeviceMode.AdbSystem)
                {
                    Log("[Plan] The system is up — install complete (100%).");
                    _sideloadAttemptFailed = false;
                    var finalFingerprint = await GetDeviceFingerprintAsync(CurrentDeviceSerial);
                    _lastFlashFingerprint = finalFingerprint?.Trim();
                    _showInstallCompleteResult = true;
                    SaveSessionReport();
                    UpdateProgress(100, "System is up — install complete");
                    RomStepText = "STEP 4: Install complete — the ROM is installed and the system booted (100%).";
                    // The ADDITIONAL FILES tab keeps its own strip; without this
                    // it still said "ROM applied (90%) — the device is rebooting"
                    // after the system had booted.
                    AdditionalStepText = "Install complete (100%) — the ROM is installed and the system is up.";
                    Journal("System booted — install complete (100%).");
                    ShowToast("Success", "Install complete",
                        "The ROM is installed and the system is up.");
                    EndPayloadSession();
                    RefreshButtonStates();
                    var popupText = "INSTALL COMPLETE\nThe ROM is installed and the system booted successfully.";
                    System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                        new Action(() => Dialogs.ConfirmDialog.Show(
                            System.Windows.Application.Current?.MainWindow,
                            "INSTALL COMPLETE", popupText, "OK", null, danger: false)));
                }

                // Standalone ROM update completion: wait for sys.boot_completed,
                // then read the build and check the slot before showing 100%.
                if (_standaloneUpdatePending && !IsFlashing &&
                    detectedMode == DeviceMode.AdbSystem &&
                    await IsSystemFullyBootedAsync())
                {
                    Log("[Plan] The phone booted after the standalone update — reading the build and checking the slot...");
                    await CompleteInstallAfterBootWithAdbAsync();
                }

                bool sessionBusy = _romInstallWaitingRecovery || _payloadSessionActive || _standaloneUpdatePending;
                if (sessionBusy && _lastConnectedDetails != null &&
                    (string.IsNullOrWhiteSpace(details.Mode) || details.Mode == "Disconnected"))
                {
                    // The flash session is driving the phone: the stage-1 →
                    // recovery reboot and the post-add-on reboot make the device
                    // vanish from adb/fastboot for a minute. Hold the last known
                    // identity instead of demoting the card to "Disconnected" —
                    // the install is still running.
                    if (!_deviceHoldLogged)
                    {
                        _deviceHoldLogged = true;
                        Log("[Monitor] The phone left adb/fastboot view mid-install — expected while it reboots; holding the last known card state until it returns.");
                    }
                    var held = _lastConnectedDetails;
                    held.Mode = "Flash running";
                    UpdateDeviceCard(held);
                }
                else
                {
                    if (!sessionBusy)
                        _deviceHoldLogged = false;
                    UpdateDeviceCard(details);
                }
                RefreshButtonStates();
            }
            catch (Exception ex)
            {
                _logger.Error("Error monitoring device state: {Message}", ex.Message);
            }
            finally
            {
                _isDetectingMode = false;
            }
        }

        // ==================== v1.2: device picker ====================
        // With more than one adb device attached (emulator + phone is the
        // common trap — an emulator used to steal detection), the user gets
        // a picker on the DEVICE tab. Without an explicit choice the phone
        // wins: emulator-* serials rank last, the user's manual preference
        // ranks first.
        private string _preferredDeviceSerial;
        private bool _ignoredOtherDeviceDuringSession;
        public System.Collections.ObjectModel.ObservableCollection<string> KnownDeviceSerials { get; private set; }
            = new System.Collections.ObjectModel.ObservableCollection<string>();

        public Visibility DevicePickerVisibility =>
            KnownDeviceSerials != null && KnownDeviceSerials.Count > 1
                ? Visibility.Visible : Visibility.Collapsed;

        public string DevicePickerLabel => KnownDeviceSerials != null && KnownDeviceSerials.Count > 1
            ? "MULTIPLE DEVICES ATTACHED — PICK WHICH ONE SR FLASHER WORKS WITH:"
            : "";

        private void UpdateKnownDevices(IEnumerable<(DeviceMode Mode, string Serial)> adbCandidates)
        {
            var serials = adbCandidates.Select(c => c.Serial)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            var before = KnownDeviceSerials != null ? string.Join("|", KnownDeviceSerials) : "";
            var after = string.Join("|", serials);
            if (before != after)
            {
                KnownDeviceSerials = new System.Collections.ObjectModel.ObservableCollection<string>(serials);
                OnPropertyChanged(nameof(KnownDeviceSerials));
                OnPropertyChanged(nameof(DevicePickerVisibility));
                OnPropertyChanged(nameof(DevicePickerLabel));
            }
        }

        private (DeviceMode Mode, string Serial) PickDeviceCandidate(
            List<(DeviceMode Mode, string Serial)> candidates)
        {
            var remembered = string.IsNullOrWhiteSpace(_preferredDeviceSerial)
                ? _currentDeviceSerial
                : _preferredDeviceSerial;
            return candidates
                .OrderByDescending(c => string.Equals(c.Serial, remembered, StringComparison.OrdinalIgnoreCase))
                .ThenBy(c => (c.Serial ?? "").StartsWith("emulator-", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .First();
        }

        private async Task<(DeviceMode Mode, string Serial)> DetectConnectedDeviceAsync()
        {
            try
            {
                var adbOutput = await _processManager.GetOutputAsync(
                    ToolPathResolver.GetToolPath("adb"),
                    "devices",
                    timeout: TimeSpan.FromSeconds(5));

                // adb devices prints a header line, then "serial\tstate" rows.
                // v1.2: collect ALL candidates instead of returning on the
                // first one — the emulator-vs-phone trap.
                var adbCandidates = new List<(DeviceMode Mode, string Serial)>();
                if (!string.IsNullOrWhiteSpace(adbOutput))
                {
                    foreach (var line in adbOutput.Split(new[] { "\r\n", "\r", "\n" },
                                 StringSplitOptions.RemoveEmptyEntries).Skip(1))
                    {
                        var parts = line.Trim().Split(new[] { '\t' }, 2);
                        if (parts.Length != 2)
                            continue;
                        var serial = parts[0].Trim();
                        var state = parts[1].Trim();
                        DeviceMode mode;
                        if (state == "sideload") mode = DeviceMode.Sideload;
                        else if (state == "device")
                        {
                            // A recovery adbd answers "device" while its shell is
                            // closed, so a booted system is only reported once the
                            // shell actually answers.
                            mode = await _flashService.IsAdbShellAliveAsync(serial, AbortToken)
                                ? DeviceMode.AdbSystem
                                : DeviceMode.AdbRecoveryNoShell;
                        }
                        else if (state == "recovery") mode = DeviceMode.AdbRecovery;
                        // A freshly installed ROM starts with no authorized
                        // hosts: adb reports "unauthorized" until the RSA
                        // prompt is accepted on the phone. This must NOT read
                        // as Disconnected — the user would think the cable
                        // came loose during the most fragile moment.
                        else if (state == "unauthorized") mode = DeviceMode.Unauthorized;
                        else continue;
                        adbCandidates.Add((mode, serial));
                    }
                }

                UpdateKnownDevices(adbCandidates);
                if (adbCandidates.Count > 0)
                {
                    return PickDeviceCandidate(adbCandidates);
                }

                var fastbootOutput = await _processManager.GetOutputAsync(
                    ToolPathResolver.GetToolPath("fastboot"),
                    "devices",
                    timeout: TimeSpan.FromSeconds(5));

                // fastboot devices prints "serial\tfastboot" rows (no header).
                var fastbootCandidates = new List<(DeviceMode Mode, string Serial)>();
                if (!string.IsNullOrWhiteSpace(fastbootOutput))
                {
                    // One row parser for adb and fastboot (AdbDeviceList.Rows).
                    foreach (var row in Utilities.AdbDeviceList.Rows(fastbootOutput))
                    {
                        if (!row.Value.Equals("fastboot", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var serial = row.Key.Trim();

                        // Distinguish fastbootd (userspace) from the bootloader.
                        var userspace = await GetToolTextAsync(
                            ToolPathResolver.GetToolPath("fastboot"),
                            $"-s \"{serial}\" getvar is-userspace",
                            TimeSpan.FromSeconds(5));
                        // A timeout is unknown, not "no". Read it as such.
                        if (Utilities.ToolOutput.TimedOut(userspace))
                            Log($"[Device] {serial}: the fastbootd check timed out — reported as the bootloader.");
                        var fbMode = Utilities.ToolOutput.Says(userspace, "yes")
                            ? DeviceMode.FastbootD : DeviceMode.Fastboot;
                        fastbootCandidates.Add((fbMode, serial));
                    }

                    // Two phones in the bootloader used to be silent: the first
                    // row won. They now share the picker, and BusyReason() blocks
                    // every write until the user chooses.
                    if (fastbootCandidates.Count > 0)
                    {
                        UpdateKnownDevices(fastbootCandidates);
                        if (fastbootCandidates.Count > 1)
                            Log("[Device] " + fastbootCandidates.Count + " devices are in fastboot. " +
                                "Pick the right one in the device picker before any write.");
                        return PickDeviceCandidate(fastbootCandidates);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.Debug("Error detecting device mode: {Message}", ex.Message);
            }

            // Nothing on adb or fastboot — before declaring Disconnected,
            // check for a Qualcomm Emergency Download device (VID 05C6 PID
            // 9008): a hard-bricked phone looks exactly like "cable came
            // loose" unless we name it. Throttled — pnputil is cheap but
            // not free, and this only runs while nothing else is connected.
            if ((DateTime.Now - _lastEdlProbe).TotalSeconds >= 8 && !_edlProbeUnavailable)
            {
                _lastEdlProbe = DateTime.Now;
                try
                {
                    // pnputil lives in System32 but is NOT present on every
                    // Windows install (Home/ltsc images drop it) — the failed
                    // CreateProcess logged an ERROR every 8 seconds for the
                    // whole session. Check the file first; a missing pnputil
                    // is a permanent, quiet "EDL detection off", not noise.
                    var pnputil = System.IO.Path.Combine(Environment.SystemDirectory, "pnputil.exe");
                    if (!System.IO.File.Exists(pnputil))
                    {
                        _edlProbeUnavailable = true;
                        _logger.Debug("pnputil.exe not present — EDL (hard-brick) detection disabled quietly.");
                    }
                    else
                    {
                        var pnp = await GetToolTextAsync(pnputil, "/enum-devices /connected",
                            TimeSpan.FromSeconds(4));
                        if (string.IsNullOrWhiteSpace(pnp))
                        {
                            // A start failure returns an empty result rather than
                            // throwing — one silent failure is enough to stop
                            // probing every 8 seconds.
                            _edlProbeUnavailable = true;
                            Log("[Monitor] EDL (hard-brick) detection unavailable — pnputil could not run on this machine. Everything else is unaffected.");
                        }
                        else if (pnp.ToUpperInvariant().Contains("VID_05C6&PID_9008"))
                            return (DeviceMode.Edl, "9008");
                    }
                }
                catch
                {
                    _edlProbeUnavailable = true;
                    Log("[Monitor] EDL (hard-brick) detection unavailable — pnputil could not run on this machine. Everything else is unaffected.");
                }
            }

            return (DeviceMode.Disconnected, string.Empty);
        }

        /// <summary>
        /// Run a tool and return the combined stdout + stderr.
        /// fastboot writes getvar results and errors to stderr, so both
        /// streams must be considered.
        /// </summary>
        private async Task<Utilities.ToolRun> GetCombinedToolOutputAsync(string tool, string args, TimeSpan timeout,
            CancellationToken ct = default)
        {
            var result = await _processManager.ExecuteAsync(tool, args, timeout, ct);
            if (result.TimedOut)
                return new Utilities.ToolRun(Utilities.ToolOutput.TimeoutMarker, true, result.ExitCode);

            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(result.Output))
                sb.Append(result.Output);
            if (!string.IsNullOrWhiteSpace(result.Error))
            {
                if (sb.Length > 0)
                    sb.AppendLine();
                sb.Append(result.Error);
            }
            return new Utilities.ToolRun(sb.ToString(), false, result.ExitCode);
        }

        /// <summary>
        /// The text of a tool run, for a caller that only prints it. A caller
        /// that judges the answer uses GetCombinedToolOutputAsync and reads
        /// TimedOut, so a timeout is 'unknown', not 'no'.
        /// </summary>
        private async Task<string> GetToolTextAsync(string tool, string args, TimeSpan timeout,
            CancellationToken ct = default)
        {
            var run = await GetCombinedToolOutputAsync(tool, args, timeout, ct);
            return run.Text;
        }

        // ==================== First-run guided tour ====================
        // The website's Easy Flow trail, ported into the app for first
        // launch: five steps in plain words, dismissed once, never nagging.
        private static readonly string[] TourTitles =
        {
            "WELCOME TO SR FLASHER",
            "STEP 1 · PICK YOUR ROM",
            "STEP 2 · CONNECT THE PHONE",
            "STEP 3 · FLASH",
            "STEP 4 · ROOT & AFTER-CARE",
        };

        // Visible to the offline tests: the first step must name the tabs that
        // really exist, in their real order (it once listed a FLASH tab that
        // does not exist and left SETTINGS out).
        internal static readonly string[] TourBodies =
        {
            "This app drives the whole flashing pipeline: fastboot commands, " +
                "the recovery handoff, sideload, progress and safety checks — " +
                "so you make decisions, not shell commands.\n\n" +
                "Five tabs carry the flow, left to right: ROM → ADDITIONAL FILES → DEVICE → " +
                "LOGS → SETTINGS. This tour takes about a minute — skip any time.",

            "On the ROM tab, choose a .zip fastboot ROM (a payload.bin package). " +
                "The app reads the payload itself and shows exactly which partitions it will touch.\n\n" +
                "DIRTY keeps your apps and data; CLEAN erases everything and is required when " +
                "crossing ROM families. The app asks before anything destructive.",

            "Enable Developer options and USB debugging on the phone, then plug in USB — " +
                "the DEVICE tab shows the phone's state live.\n\n" +
                "No cable handy? CONNECT OVER WI-FI on the DEVICE tab pairs the PC with " +
                "the phone's wireless debugging using a code from the phone's screen.",

            "On the ROM tab choose DIRTY or CLEAN and press INSTALL ROM. The app: backs up the " +
                "stock boot chain, drives Stage 1, hands off to recovery, and walks you " +
                "through the sideload step with on-screen instructions.\n\n" +
                "The overlay stays up the whole time — when it says WAITING FOR RECOVERY, " +
                "the LOGS tab and the guide dialog tell you exactly what to do.",

            "Rooting: the ADDITIONAL FILES tab shows the whole loop step by step — " +
                "GET MANAGER APP installs the manager APK, SAVE STOCK INIT_BOOT saves the " +
                "image the manager patches, and the patched result flashes back here with " +
                "the partition chosen automatically. VERIFY ROOT checks the phone.\n\n" +
                "And while the phone is healthy: BACKUP CRITICAL saves persist, modem and " +
                "radio data to the PC. Do it now — it cannot be done after a mistake.",
        };

        private int _tourStepIndex;
        private Visibility _tourVisibility = Visibility.Collapsed;

        public Visibility TourVisibility
        {
            get => _tourVisibility;
            private set { if (SetField(ref _tourVisibility, value)) OnPropertyChanged(nameof(TourVisibility)); }
        }

        public string TourTitle => TourTitles[_tourStepIndex];
        public string TourBody => TourBodies[_tourStepIndex];
        public string TourStepIndicator => $"STEP {_tourStepIndex + 1} OF {TourTitles.Length}";
        public string TourNextCaption => _tourStepIndex == TourTitles.Length - 1 ? "GOT IT" : "NEXT";

        /// <summary>Trail-dot opacity: the active step is solid, the rest dim.</summary>
        public double TourDot0 => _tourStepIndex == 0 ? 1 : 0.25;
        public double TourDot1 => _tourStepIndex == 1 ? 1 : 0.25;
        public double TourDot2 => _tourStepIndex == 2 ? 1 : 0.25;
        public double TourDot3 => _tourStepIndex == 3 ? 1 : 0.25;
        public double TourDot4 => _tourStepIndex == 4 ? 1 : 0.25;

        public void StartTourIfNeeded()
        {
            if (Properties.Settings.Default.TourDone || IsFlashing)
                return;
            _tourStepIndex = 0;
            TourVisibility = Visibility.Visible;
            RaiseTourChanged();
        }

        public void TourNext()
        {
            if (_tourVisibility != Visibility.Visible) return;
            if (_tourStepIndex >= TourTitles.Length - 1)
            {
                EndTour();
                return;
            }
            _tourStepIndex++;
            RaiseTourChanged();
        }

        public void TourEnd()
        {
            if (_tourVisibility != Visibility.Visible) return;
            EndTour();
        }

        /// <summary>SETTINGS · RESTART TOUR — show the walkthrough again on
        /// demand (does not touch the saved TourDone flag).</summary>
        public void RestartTour()
        {
            _tourStepIndex = 0;
            TourVisibility = Visibility.Visible;
            RaiseTourChanged();
        }

        /// <summary>The tab a tour step points at, or -1 to stay put.
        /// Tab order: ROM=0, ADDITIONAL FILES=1, DEVICE=2, LOGS=3, SETTINGS=4.</summary>
        public int TourShowMeTab
        {
            get
            {
                switch (_tourStepIndex)
                {
                    case 1: return 0;  // PICK YOUR ROM -> ROM tab
                    case 2: return 2;  // CONNECT THE PHONE -> DEVICE tab
                    case 3: return 0;  // FLASH -> ROM tab (the FLASH button lives there)
                    case 4: return 1;  // ROOT & AFTER-CARE -> ADDITIONAL FILES tab
                    default: return -1;
                }
            }
        }

        public Visibility TourShowMeVisibility =>
            TourShowMeTab >= 0 ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>SHOW ME: jump to the tab this step describes. Ends the
        /// tour — the tab is the explanation.</summary>
        public void TourShowMe()
        {
            var tab = TourShowMeTab;
            if (tab < 0) return;
            SelectedTabIndex = tab;
            EndTour();
        }

        private void EndTour()
        {
            TourVisibility = Visibility.Collapsed;
            try
            {
                Properties.Settings.Default.TourDone = true;
                Properties.Settings.Default.Save();
            }
            catch { /* settings storage failure must never block the app */ }
        }

        private void RaiseTourChanged()
        {
            OnPropertyChanged(nameof(TourTitle));
            OnPropertyChanged(nameof(TourBody));
            OnPropertyChanged(nameof(TourStepIndicator));
            OnPropertyChanged(nameof(TourNextCaption));
            OnPropertyChanged(nameof(TourVisibility));
            OnPropertyChanged(nameof(TourShowMeVisibility));
            OnPropertyChanged(nameof(TourDot0));
            OnPropertyChanged(nameof(TourDot1));
            OnPropertyChanged(nameof(TourDot2));
            OnPropertyChanged(nameof(TourDot3));
            OnPropertyChanged(nameof(TourDot4));
        }

        // ==================== Settings page (gear icon) ====================
        // One page for everything that is a preference rather than an
        // action. Values apply immediately (no Save button) — they persist
        // the same way the theme and expert mode always have.

        /// <summary>Sets the theme from the settings page chips.</summary>
        public void SetTheme(string name)
        {
            switch ((name ?? "").ToLowerInvariant())
            {
                case "dark": ThemeManager.Instance.CurrentTheme = ThemeManager.ThemeMode.Dark; break;
                case "light": ThemeManager.Instance.CurrentTheme = ThemeManager.ThemeMode.Light; break;
                case "oled": ThemeManager.Instance.CurrentTheme = ThemeManager.ThemeMode.Oled; break;
                case "auto": ThemeManager.Instance.CurrentTheme = ThemeManager.ThemeMode.Auto; break;
            }
        }

        // Getters reflect the live theme (refreshed on ThemeChanged); setters
        // route into SetTheme so the TwoWay IsChecked bindings on the settings
        // chips are legal — a read-only TwoWay source crashes at startup.
        public bool IsThemeDark
        {
            get => ThemeManager.Instance.CurrentTheme == ThemeManager.ThemeMode.Dark;
            set { if (value) SetTheme("Dark"); }
        }
        public bool IsThemeLight
        {
            get => ThemeManager.Instance.CurrentTheme == ThemeManager.ThemeMode.Light;
            set { if (value) SetTheme("Light"); }
        }
        public bool IsThemeOled
        {
            get => ThemeManager.Instance.CurrentTheme == ThemeManager.ThemeMode.Oled;
            set { if (value) SetTheme("Oled"); }
        }
        public bool IsThemeAuto
        {
            get => ThemeManager.Instance.CurrentTheme == ThemeManager.ThemeMode.Auto;
            set { if (value) SetTheme("Auto"); }
        }

        // Log retention: how many days of daily app-*.log files to keep.
        private int _logRetentionDays = 30;
        public int LogRetentionDays
        {
            get => _logRetentionDays;
            set
            {
                var clamped = Math.Max(7, Math.Min(365, value));
                if (!SetField(ref _logRetentionDays, clamped)) return;
                try
                {
                    Properties.Settings.Default.LogRetentionDays = clamped;
                    Properties.Settings.Default.Save();
                }
                catch (Exception ex)
                {
                    _logger.Debug("Failed to save log retention: {Message}", ex.Message);
                }
                LoggingService.Instance.PruneOldLogs(clamped);
            }
        }

        public string BackupDirDisplay => BackupDirForSerial(CurrentDeviceSerial);

        /// <summary>Theme-aware logo for the About card (dark vs light variant).</summary>
        public string AboutLogoPath
        {
            get
            {
                var dark = ThemeManager.Instance.CurrentTheme != ThemeManager.ThemeMode.Light;
                return dark ? "Assets/flasher-logo-on-dark-256.png" : "Assets/flasher-logo-on-light-256.png";
            }
        }

        // Reduce motion (A8): disables the code-driven entrances/pops. Style
        // pulses stay (they only run mid-flash); Windows' own "animate
        // controls" setting is honoured regardless.
        public bool ReduceMotion
        {
            get => Utilities.Motion.ReduceMotion;
            set
            {
                if (Utilities.Motion.ReduceMotion == value) return;
                Utilities.Motion.ReduceMotion = value;
                // U5: the XAML triggers read this one gate.
                OnPropertyChanged(nameof(MotionAllowed));
                try
                {
                    Properties.Settings.Default.ReduceMotion = value;
                    Properties.Settings.Default.Save();
                }
                catch (Exception ex)
                {
                    _logger.Debug("Failed to save reduce-motion: {Message}", ex.Message);
                }
            }
        }

        public string AppVersionDisplay
        {
            get
            {
                try { return System.Reflection.Assembly.GetExecutingAssembly().GetName().Version.ToString(); }
                catch { return "(unknown)"; }
            }
        }

        // ==================== Update checker (GitHub releases) ====================
        // Automatic check at most once a day (Settings.CheckUpdates), silent on
        // failure; the About card on the SETTINGS tab always offers CHECK NOW.
        // Privacy: the check is a plain GET to api.github.com — no device data,
        // no serials, no logs ever leave the machine.
        private string _updateStatusText;
        private bool _updateAvailable;
        private string _updateReleaseUrl;

        /// <summary>Auto-check toggle, persisted with the other user settings.</summary>
        public bool CheckUpdates
        {
            get { return Properties.Settings.Default.CheckUpdates; }
            set
            {
                if (Properties.Settings.Default.CheckUpdates == value) return;
                Properties.Settings.Default.CheckUpdates = value;
                try { Properties.Settings.Default.Save(); }
                catch (Exception ex) { _logger.Debug("Failed to save update-check setting: {Message}", ex.Message); }
                OnPropertyChanged(nameof(CheckUpdates));
            }
        }

        public string UpdateStatusText
        {
            get { return _updateStatusText; }
            private set { _updateStatusText = value; OnPropertyChanged(nameof(UpdateStatusText)); }
        }

        /// <summary>True only when a NEWER release was found — drives the
        /// OPEN RELEASES PAGE button in the About card.</summary>
        public bool UpdateAvailable
        {
            get { return _updateAvailable; }
            private set { _updateAvailable = value; OnPropertyChanged(nameof(UpdateAvailable)); OnPropertyChanged(nameof(UpdateAvailableVisibility)); }
        }

        public Visibility UpdateAvailableVisibility => _updateAvailable ? Visibility.Visible : Visibility.Collapsed;

        /// <summary>
        /// Run the GitHub release check. Manual runs always go online and
        /// surface failures in the status line; automatic runs are throttled
        /// to once per 24 h and stay silent when offline.
        /// </summary>
        public async System.Threading.Tasks.Task CheckForUpdatesAsync(bool manual)
        {
            if (!manual && !Properties.Settings.Default.CheckUpdates)
            {
                UpdateStatusText = "Automatic update checks are off — use CHECK FOR UPDATES to look manually.";
                return;
            }

            // Throttle: the automatic check runs at most once a day.
            if (!manual)
            {
                var last = Properties.Settings.Default.LastUpdateCheck;
                DateTime lastTime;
                if (DateTime.TryParse(last, out lastTime) &&
                    (DateTime.Now - lastTime).TotalHours < 24)
                {
                    return; // checked recently — nothing to do
                }
            }

            UpdateStatusText = "Checking for updates…";
            var info = await Services.UpdateChecker.FetchLatestAsync(System.Threading.CancellationToken.None).ConfigureAwait(true);
            if (info == null)
            {
                UpdateStatusText = manual
                    ? "Update check failed — no connection? The releases page is always up to date on GitHub."
                    : "Update check skipped (offline).";
                return;
            }

            try
            {
                Properties.Settings.Default.LastUpdateCheck = DateTime.Now.ToString("o");
                Properties.Settings.Default.Save();
            }
            catch (Exception ex) { _logger.Debug("Failed to save update-check stamp: {Message}", ex.Message); }

            if (Services.UpdateChecker.IsNewerVersion(info.LatestTag, AppVersionDisplay))
            {
                _updateReleaseUrl = string.IsNullOrEmpty(info.ReleaseUrl)
                    ? Services.UpdateChecker.ReleasesUrl : info.ReleaseUrl;
                _updateZipUrl = info.PortableZipUrl;
                _updateExeUrl = info.AllInOneExeUrl;
                UpdateAvailable = true;
                UpdateStatusText = "Update available: " + info.LatestTag + " — you are running v" + AppVersionDisplay + ".";
                Log("[Update] New release available: " + info.LatestTag + " — " + _updateReleaseUrl);
                OnPropertyChanged(nameof(UpdateDownloadEnabled));
                OnPropertyChanged(nameof(UpdateDownloadReason));
            }
            else
            {
                UpdateAvailable = false;
                UpdateStatusText = "Up to date — v" + AppVersionDisplay + " is the latest release.";
            }
        }

        // ==================== Single-exe migration nudge ====================
        // Users who unzipped an older release still have the old layout next
        // to the exe: toolsdb.exe, the loose dlls and the exe.config. The
        // all-in-one build needs none of them, and two SRFlasher exes in one
        // folder is a recipe for launching the stale one. One-time nudge.
        private static string MigrationFlagFile => System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "SRFlasher", "allinone-cleanup-nudged.flag");

        public bool IsLegacyZipLayout()
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            if (!Utilities.BundledTools.HasEmbeddedTools())
                return false; // an old pre-merge build running — it has no voice here
            return System.IO.File.Exists(System.IO.Path.Combine(baseDir, "tools", "adb.exe"))
                || System.IO.File.Exists(System.IO.Path.Combine(baseDir, "SRFlasher.exe.config"))
                || System.IO.File.Exists(System.IO.Path.Combine(baseDir, "SharpCompress.dll"));
        }

        /// <summary>Show the one-time old-layout cleanup nudge (UI thread).
        /// Returns without dialog when already nudged or not applicable.</summary>
        public void CheckLegacyLayoutNudge()
        {
            try
            {
                if (!IsLegacyZipLayout()) return;
                if (System.IO.File.Exists(MigrationFlagFile)) return;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(MigrationFlagFile));
                System.IO.File.WriteAllText(MigrationFlagFile, "nudged " + DateTime.Now.ToString("yyyy-MM-dd"));
                System.Windows.MessageBox.Show(
                    "This SR Flasher folder still has files from the old zip layout\n" +
                    "(tools folder, dlls, exe.config). The single-file exe needs none of them.\n\n" +
                    "Keep just the newest SRFlasher exe and delete the rest —\n" +
                    "two copies side by side makes it easy to launch the old one by mistake.",
                    "SR Flasher — old files cleanup", System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
                Log("[Update] Old zip-layout files detected next to the exe — cleanup nudge shown.");
            }
            catch { /* never block startup over a nudge */ }
        }

        /// <summary>Open the GitHub releases page in the browser (update row button).</summary>
        public void OpenReleasesPage()
        {
            var url = _updateAvailable && !string.IsNullOrEmpty(_updateReleaseUrl)
                ? _updateReleaseUrl : Services.UpdateChecker.ReleasesUrl;
            try
            {
                System.Diagnostics.Process.Start(url);
                Log("[Update] Opened releases page: " + url);
            }
            catch (Exception ex)
            {
                Log("[Update] Could not open the browser: " + ex.Message + " — the page is at " + url);
                ShowToast("Info", "Open in browser failed", "The releases page is at github.com/" + Services.UpdateChecker.RepoOwner + "/" + Services.UpdateChecker.RepoName + "/releases");
            }
        }

        // ==================== v1.2: self-update download ====================
        // SR Flasher cannot replace its own exe while running (Windows locks
        // it, and silently swapping the binary of a flashing tool would be
        // exactly the kind of magic nobody should trust). Instead: download
        // the portable zip of the new release into the Updates folder and
        // open it — unzip, run the new exe. Honest, inspectable.
        private bool _downloadingUpdate;
        private string _updateZipUrl;
        private string _updateExeUrl;

        public bool UpdateDownloadEnabled => UpdateAvailable && !_downloadingUpdate && !IsFlashing;
        public string UpdateDownloadReason
        {
            get
            {
                if (_downloadingUpdate) return "Download in progress";
                if (!UpdateAvailable) return "Run CHECK FOR UPDATES first";
                if (IsFlashing) return "An operation is in progress";
                return "Downloads the new release's standalone exe (or portable zip as fallback) — run the new exe, nothing to unzip";
            }
        }

        public async System.Threading.Tasks.Task DownloadUpdateAsync()
        {
            if (!UpdateDownloadEnabled) return;

            // The zip URL comes from the last check; if the running copy was
            // never checked, check now (also fills the release URL).
            if (string.IsNullOrEmpty(_updateZipUrl) && string.IsNullOrEmpty(_updateExeUrl))
            {
                UpdateStatusText = "Checking for updates…";
                var info = await Services.UpdateChecker.FetchLatestAsync(System.Threading.CancellationToken.None).ConfigureAwait(true);
                if (info == null)
                {
                    UpdateStatusText = "Update check failed — no connection?";
                    ShowToast("Info", "No connection", "Could not reach GitHub — the releases page is always available in a browser.");
                    return;
                }
                _updateReleaseUrl = string.IsNullOrEmpty(info.ReleaseUrl)
                    ? Services.UpdateChecker.ReleasesUrl : info.ReleaseUrl;
                _updateZipUrl = info.PortableZipUrl;
                _updateExeUrl = info.AllInOneExeUrl;
                UpdateAvailable = Services.UpdateChecker.IsNewerVersion(info.LatestTag, AppVersionDisplay);
                if (info.LatestTag != null)
                    UpdateStatusText = UpdateAvailable
                        ? "Update available: " + info.LatestTag + " — you are running v" + AppVersionDisplay + "."
                        : "Up to date — v" + AppVersionDisplay + " is the latest release.";
                if (!UpdateAvailable) return;
            }
            if (string.IsNullOrEmpty(_updateZipUrl) && string.IsNullOrEmpty(_updateExeUrl))
            {
                Log("[Update] The new release has no exe and no portable zip attached — opening the releases page.");
                OpenReleasesPage();
                return;
            }

            // Prefer the standalone all-in-one exe — one file, nothing to
            // unzip. Fall back to the portable zip for old releases.
            var useExe = !string.IsNullOrEmpty(_updateExeUrl);
            var tag = (_updateReleaseUrl ?? "").Split('/').LastOrDefault() ?? "update";
            // Land the new exe next to the running one when that folder is
            // writable (so the user runs it right beside the old copy);
            // otherwise use the Updates folder under Documents.
            string destDir;
            try
            {
                destDir = AppDomain.CurrentDomain.BaseDirectory;
                var probe = System.IO.Path.Combine(destDir, ".srf-write-test");
                System.IO.File.WriteAllText(probe, "x");
                System.IO.File.Delete(probe);
            }
            catch
            {
                destDir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                    "SRFlasher", "Updates");
            }
            Directory.CreateDirectory(destDir);
            var dest = System.IO.Path.Combine(destDir, useExe
                ? "SRFlasher_" + tag + "_AllInOne.exe"
                : "SRFlasher_" + tag + "_Portable.zip");

            // Keep the previous download as .old, so a failed re-download does
            // not destroy a copy that already worked.
            try
            {
                if (System.IO.File.Exists(dest))
                {
                    var previous = dest + ".old";
                    if (System.IO.File.Exists(previous)) System.IO.File.Delete(previous);
                    System.IO.File.Move(dest, previous);
                    Log("[Update] Previous download kept as " + System.IO.Path.GetFileName(previous) + ".");
                }
            }
            catch (Exception ex) { _logger.Debug("Keeping the previous download failed: {Message}", ex.Message); }

            _downloadingUpdate = true;
            OnPropertyChanged(nameof(UpdateDownloadEnabled));
            OnPropertyChanged(nameof(UpdateDownloadReason));
            try
            {
                Log("[Update] Downloading " + System.IO.Path.GetFileName(dest) + " ...");
                UpdateStatusText = "Downloading update… 0%";
                // The saved file's name follows useExe, so the URL must follow
                // it too: the exe asset is the .exe, and the zip is the zip.
                var downloadUrl = useExe ? _updateExeUrl : _updateZipUrl;
                // ABORT stops a slow download too (the same token the flash uses).
                var ok = await Services.UpdateChecker.DownloadFileAsync(downloadUrl, dest,
                    AbortToken,
                    p => UpdateStatusText = "Downloading update… " + p + "%").ConfigureAwait(true);
                if (ok)
                {
                    // Verify the published SHA-256 before calling it a good file.
                    string expected = null;
                    try
                    {
                        expected = await Services.UpdateChecker.FetchExpectedSha256Async(
                            _updateReleaseUrl, System.IO.Path.GetFileName(dest),
                            System.Threading.CancellationToken.None).ConfigureAwait(true);
                    }
                    catch { }
                    string actual = null;
                    try
                    {
                        using (var sha = System.Security.Cryptography.SHA256.Create())
                        using (var stream = System.IO.File.OpenRead(dest))
                            actual = BitConverter.ToString(sha.ComputeHash(stream)).Replace("-", "").ToLowerInvariant();
                    }
                    catch { }

                    if (!string.IsNullOrWhiteSpace(expected) &&
                        !string.Equals(expected, actual, StringComparison.OrdinalIgnoreCase))
                    {
                        try { System.IO.File.Delete(dest); } catch { }
                        UpdateStatusText = "Update download failed its checksum — the file was deleted.";
                        Log("[Update] SHA-256 mismatch: expected " + expected + ", got " + actual + ". File deleted.");
                        ShowToast("Error", "Update rejected",
                            "The downloaded file does not match the release checksum. Download it again from the releases page.");
                        return;
                    }
                    if (string.IsNullOrWhiteSpace(expected))
                        Log("[Update] The release publishes no SHA256SUMS entry for this file — length was checked, the hash could not be.");

                    UpdateStatusText = "Update downloaded — " + System.IO.Path.GetFileName(dest);
                    Log(useExe
                        ? "[✓] Update downloaded to " + dest + " — run the new exe (you can delete the old one once it works). " +
                          "Your settings, logs and backups stay where they are."
                        : "[✓] Update downloaded to " + dest + " — unzip it anywhere and run the new exe. " +
                          "Your settings, logs and backups stay where they are.");
                    NoteSessionBackup("Update downloaded: " + dest);
                    ShowToast("Success", "Update downloaded",
                        useExe
                            ? System.IO.Path.GetFileName(dest) + " is downloaded — run it. Nothing to unzip."
                            : System.IO.Path.GetFileName(dest) + " is in the Updates folder — unzip it and run the new exe.");
                    try
                    {
                        System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + dest + "\"");
                    }
                    catch (Exception ex) { _logger.Debug("Opening updates folder failed: {Message}", ex.Message); }
                }
                else
                {
                    UpdateStatusText = "Update download failed — no connection? The releases page has the zip.";
                    ShowToast("Error", "Download failed", "The download did not complete — the releases page has the zip.");
                }
            }
            finally
            {
                _downloadingUpdate = false;
                OnPropertyChanged(nameof(UpdateDownloadEnabled));
                OnPropertyChanged(nameof(UpdateDownloadReason));
            }
        }

        // ==================== 4.4: loose images inside the ROM zip ====================
        // Some packages (factory images, boot-chain zips, some custom ROMs)
        // ship images as loose files beside payload.bin — those are exactly
        // what Magisk needs to patch. Payload-only zips (RR-style) get an
        // honest "use a payload dumper" note instead of pretending.
        public ObservableCollection<string> RomLooseImages { get; private set; }

        public bool RomHasLooseBoot => RomLooseImages != null &&
            RomLooseImages.Any(n => n.EndsWith("/boot.img", StringComparison.OrdinalIgnoreCase) ||
                                    n.Equals("boot.img", StringComparison.OrdinalIgnoreCase));
        public Visibility RomLooseBootVisibility => RomHasLooseBoot
            ? Visibility.Visible : Visibility.Collapsed;
        public string RomLooseImagesText =>
            RomLooseImages == null || RomLooseImages.Count == 0
                ? string.Empty
                : "This package ships loose images: " + string.Join(", ", RomLooseImages.Select(n => System.IO.Path.GetFileName(n)));

        private async System.Threading.Tasks.Task ScanRomLooseImagesAsync(string romPath)
        {
            try
            {
                var found = await System.Threading.Tasks.Task.Run(() =>
                {
                    var names = new List<string>();
                    using (var archive = System.IO.Compression.ZipFile.OpenRead(romPath))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            var n = (entry.FullName ?? "").Replace('\\', '/');
                            if (!n.Contains('/')) // top-level only
                                names.Add(n);
                        }
                    }
                    return names;
                });
                RomLooseImages = new ObservableCollection<string>(found
                    .Where(n => n.EndsWith(".img", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(n => n)
                    .ToList());
            }
            catch (Exception ex)
            {
                _logger.Debug("Loose-image scan failed: {Message}", ex.Message);
                RomLooseImages = new ObservableCollection<string>();
            }
            OnPropertyChanged(nameof(RomHasLooseBoot));
            OnPropertyChanged(nameof(RomLooseBootVisibility));
            OnPropertyChanged(nameof(RomLooseImagesText));
        }

        /// <summary>
        /// Extracts the rootable boot-chain images (boot, init_boot,
        /// vendor_boot) from the selected package to Documents\SRFlasher\
        /// Extracted\<rom> — ready to patch in the root manager app.
        /// </summary>
        public async System.Threading.Tasks.Task ExtractBootImagesAsync()
        {
            if (string.IsNullOrWhiteSpace(SelectedFilePath) || !File.Exists(SelectedFilePath)) return;
            var romPath = SelectedFilePath;
            var outDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "SRFlasher", "Extracted",
                System.IO.Path.GetFileNameWithoutExtension(romPath));
            Directory.CreateDirectory(outDir);
            IsFlashing = true;
            try
            {
                var extracted = await System.Threading.Tasks.Task.Run(() =>
                {
                    var list = new List<string>();
                    using (var archive = System.IO.Compression.ZipFile.OpenRead(romPath))
                    {
                        foreach (var entry in archive.Entries)
                        {
                            var n = (entry.FullName ?? "").Replace('\\', '/');
                            if (n.Contains('/')) continue;
                            var baseName = System.IO.Path.GetFileName(n).ToLowerInvariant();
                            if (baseName != "boot.img" && baseName != "init_boot.img" && baseName != "vendor_boot.img")
                                continue;
                            var target = System.IO.Path.Combine(outDir, baseName);
                            using (var inStream = entry.Open())
                            using (var outStream = File.Create(target))
                                inStream.CopyTo(outStream);
                            list.Add(baseName);
                        }
                    }
                    return list;
                });
                if (extracted.Count == 0)
                {
                    Log("[Extract] This package carries no loose boot image — the boot image lives inside payload.bin. " +
                        "Extract it with a payload dumper, patch THAT file in your root manager app, then drop the result here.");
                    ShowToast("Info", "Nothing to extract",
                        "The boot image is inside payload.bin — use a payload dumper, then patch the extracted boot.img.");
                    return;
                }
                Log("[Extract] Extracted to " + outDir + ": " + string.Join(", ", extracted));
                Log("[Root] Next: install your root manager app (Magisk, KernelSU Next, APatch or BakaSU) " +
                    "on the phone and patch the extracted init_boot image (Manager -> Install -> Select and Patch a File — Android 13+ A/B: the root ramdisk lives in " +
                    "init_boot; no init_boot in the set means patch boot instead), then drop the patched .img " +
                    "on ADDITIONAL FILES.");
                ShowToast("Success", "Boot image extracted",
                    "Saved to " + outDir + " — patch init_boot (or boot if init_boot is absent) in your root manager app, " +
                    "then flash the patched image.");
            }
            catch (Exception ex)
            {
                Log("[Extract] Extraction failed: " + ex.Message);
                ShowToast("Error", "Extraction failed", ex.Message);
            }
            finally
            {
                IsFlashing = false;
                RefreshButtonStates();
            }
        }

        // ==================== 3.3: session report ====================
        private string _sessionRomFile;
        private readonly List<string> _sessionBackups = new List<string>();
        private string _lastSessionReport;

        // What a flash actually did, so the saved report can state it: dirty or
        // clean, and the partitions whose writes reported OK (stage 1 for a
        // payload ROM). Captured per flash, kept until the report is written.
        private string _sessionFlashType;
        private readonly List<string> _sessionPartitions = new List<string>();

        private void NoteSessionBackup(string description)
        {
            if (!string.IsNullOrWhiteSpace(description)) _sessionBackups.Add(description);
        }

        /// <summary>
        /// 3.2: one pasteable support bundle — app version, OS, device state,
        /// probe summary, backup inventory, last session report and the most
        /// recent log lines.
        /// </summary>
        public string BuildDiagnostics()
        {
            var sb = new StringBuilder();
            sb.AppendLine("=== SR Flasher diagnostics ===");
            try
            {
                sb.AppendLine("App version: " + System.Reflection.Assembly.GetExecutingAssembly().GetName().Version);
            }
            catch { }
            sb.AppendLine("OS: " + Environment.OSVersion.VersionString +
                (Environment.Is64BitOperatingSystem ? " (64-bit)" : ""));
            sb.AppendLine("Time: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine();
            sb.AppendLine("--- Device ---");
            // The diagnostics bundle is pasted in public forums, so the serial
            // is reduced to its last four characters here too.
            var serialForReport = CurrentDeviceSerial ?? string.Empty;
            if (serialForReport.Length > 4)
                serialForReport = "…" + serialForReport.Substring(serialForReport.Length - 4);
            sb.AppendLine("Mode: " + DeviceModeDisplay + "    Serial: " + serialForReport);
            sb.AppendLine("Active slot: " + _currentActiveSlot + "    Bootloader: " + _currentLockStatus);
            sb.AppendLine("Recovery probe: " + (string.IsNullOrWhiteSpace(RecoveryProbeSummary) ? "(n/a)" : RecoveryProbeSummary));
            sb.AppendLine();
            sb.AppendLine("--- Backups ---");
            sb.AppendLine("PC backup dir: " + BackupDirForSerial(CurrentDeviceSerial) +
                (RecoveryBackupExists ? "  (latest set: " + _recoveryBackupStamp + ")" : "  (none)"));
            if (_lastSessionReport != null)
            {
                sb.AppendLine();
                sb.AppendLine("--- Last session report ---");
                sb.Append(_lastSessionReport);
            }
            sb.AppendLine();
            sb.AppendLine("--- Log tail (last 200 lines) ---");
            try
            {
                var tail = FilteredLogs.Skip(Math.Max(0, FilteredLogs.Count - 200));
                foreach (var line in tail) sb.AppendLine(line);
            }
            catch (Exception ex)
            {
                sb.AppendLine("(log tail unavailable: " + ex.Message + ")");
            }
            return sb.ToString();
        }

        private string BuildSessionReport()
        {
            var sb = new StringBuilder();
            sb.AppendLine("SR Flasher — install session report");
            sb.AppendLine("Finished: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("ROM: " + (_sessionRomFile ?? "(unknown)"));
            // Reports are attached to public threads, so the saved file keeps
            // only the last four characters — the same rule as COPY REPORT.
            var reportSerial = CurrentDeviceSerial ?? string.Empty;
            if (reportSerial.Length > 4)
                reportSerial = "…" + reportSerial.Substring(reportSerial.Length - 4);
            sb.AppendLine("Device serial: " + reportSerial);
            sb.AppendLine("Mode: " + DeviceModeDisplay + "    Slot: " + _currentActiveSlot);
            if (!string.IsNullOrWhiteSpace(_sessionFlashType))
                sb.AppendLine("Flash type: " + _sessionFlashType);
            if (_sessionPartitions.Count > 0)
                sb.AppendLine("Partitions written: " + string.Join(", ", _sessionPartitions));
            if (!string.IsNullOrWhiteSpace(_preFlashFingerprint))
                sb.AppendLine("Fingerprint before: " + _preFlashFingerprint.Trim());
            if (!string.IsNullOrWhiteSpace(_lastFlashFingerprint))
                sb.AppendLine("Fingerprint after:  " + _lastFlashFingerprint.Trim());
            if (_flashStopwatch != null)
                sb.AppendLine("Duration: " + _flashStopwatch.Elapsed.ToString(@"hh\:mm\:ss"));
            sb.AppendLine("Backups taken this session: " +
                (_sessionBackups.Count == 0 ? "(none)" : ""));
            foreach (var b in _sessionBackups) sb.AppendLine("  - " + b);
            sb.AppendLine();
            sb.AppendLine("Stock recovery backups on the PC live under " + BackupDirForSerial(CurrentDeviceSerial));
            return sb.ToString();
        }

        /// <summary>
        /// Forum-ready Markdown report for XDA/Telegram/GitHub: device state,
        /// outcome counters and the recent log — serial redacted to its last
        /// four characters so it can be pasted publicly without leaking the
        /// full device identifier.
        /// </summary>
        public string BuildMarkdownReport()
        {
            var serial = CurrentDeviceSerial ?? "";
            var shortSerial = serial.Length > 4 ? "\u2025\u2025" + serial.Substring(serial.Length - 4) : serial;
            var sb = new StringBuilder();
            sb.AppendLine("## SR Flasher report");
            try { sb.AppendLine("- App: v" + System.Reflection.Assembly.GetExecutingAssembly().GetName().Version); } catch { }
            sb.AppendLine("- When: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"));
            sb.AppendLine("- Device: " + DeviceName + " (" + DeviceCodename + ")" +
                " \u00b7 mode " + DeviceModeDisplay +
                " \u00b7 bootloader " + _currentLockStatus +
                " \u00b7 slot " + _currentActiveSlot +
                " \u00b7 serial " + (string.IsNullOrWhiteSpace(shortSerial) ? "(none)" : shortSerial));
            sb.AppendLine("- ROM: " + (_sessionRomFile ?? "(none selected this run)"));
            if (!string.IsNullOrWhiteSpace(_sessionUpdatePackage))
                sb.AppendLine("- Update package: " + _sessionUpdatePackage);
            sb.AppendLine("- Errors: " + _errorCount + " \u00b7 Warnings: " + _warningCount +
                " (counted since the app started — press CLEAR LOGS to zero them)");
            if (_sessionBackups.Count > 0)
                sb.AppendLine("- Backups this session: " + string.Join(", ", _sessionBackups));
            sb.AppendLine();
            // The label has to describe what is actually printed: one entry can
            // carry several newlines (a whole tool output block), so counting
            // entries under-reported the excerpt ("last 80 lines" showed ~190).
            var tail = FilteredLogs.Skip(Math.Max(0, FilteredLogs.Count - 80)).ToList();
            var shownLines = tail.Sum(l => l.Split('\n').Length);
            sb.AppendLine("<details><summary>Log (last " + shownLines + " lines)</summary>");
            sb.AppendLine();
            sb.AppendLine("```text");
            try
            {
                foreach (var line in tail) sb.AppendLine(line);
            }
            catch (Exception ex)
            {
                sb.AppendLine("(log tail unavailable: " + ex.Message + ")");
            }
            sb.AppendLine("```");
            sb.AppendLine("</details>");
            return sb.ToString();
        }

        private void SaveSessionReport()
        {
            try
            {
                var report = BuildSessionReport();
                _lastSessionReport = report;
                var dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "SRFlasher", "Reports");
                Directory.CreateDirectory(dir);
                var file = System.IO.Path.Combine(dir, "session-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".txt");
                File.WriteAllText(file, report);
                Log("[Report] Session report saved: " + file);
            }
            catch (Exception ex)
            {
                Log("[Report] Could not save the session report: " + ex.Message);
            }
        }

        // Live abort token for CLI-side operations (twrp CLI, dd backups,
        // rescue erases). AbortFlash cancels + recreates the source.
        private CancellationToken AbortToken => _cts?.Token ?? CancellationToken.None;

        /// <summary>
        /// Validate and select a ROM file.
        /// </summary>
        public async Task<bool> ValidateAndSelectRomAsync(string filePath)
        {
            try
            {
                _logger.Information("Validating ROM file: {FilePath}", filePath);
                var validationResult = await _romValidator.ValidateAsync(filePath);

                if (!validationResult.IsValid)
                {
                    var errorMsg = string.Join("\n", validationResult.Errors);
                    Log($"[ERROR] ROM Validation Failed:\n{errorMsg}");
                    _logger.Error("ROM validation failed: {@Errors}", validationResult.Errors);
                    // The reason used to reach the log only, so picking a bad file
                    // on the ROM tab looked like nothing happened. Error toasts are
                    // sticky, so the reason stays on screen until it is dismissed.
                    ShowToast("Error", "ROM not accepted",
                        string.IsNullOrWhiteSpace(errorMsg)
                            ? "This file cannot be used as a ROM — the reason is on the LOGS tab."
                            : errorMsg);
                    return false;
                }

                if (validationResult.Warnings.Length > 0)
                {
                    Log($"[WARNING] {string.Join("\n", validationResult.Warnings)}");
                }

                SelectedFilePath = filePath;
                await ScanRomLooseImagesAsync(filePath);

                _romDeviceIdentifiers = validationResult.DeviceIdentifiers ?? new string[0];
                _romPlanPartitions = validationResult.PlanPartitions ?? new string[0];
                _romKind = validationResult.Kind;
                _romInstallMethod = validationResult.InstallMethod;
                _romKindDisplay = validationResult.KindDisplay ?? string.Empty;
                _romPlanNote = validationResult.PlanNote ?? string.Empty;
                RaiseRomGate();
                RefreshButtonStates();

                if (_romDeviceIdentifiers.Length > 0)
                {
                    Log($"[✓] Package targets {RomDeviceTargets} (from {validationResult.DeviceIdentifierSource})");
                }
                else
                {
                    Log("[WARNING] Package does not declare a device — verify it is built for this phone before flashing.");
                }

                // What the package is decides everything that follows, so state it
                // plainly — this is the line that used to be missing.
                Log($"[✓] Package type: {_romKindDisplay}");
                Log($"[Plan] {_romPlanNote}");
                if (_romPlanPartitions.Length > 0)
                    if (RomIsPayloadOta)
                        Log($"[Plan] Stage 1 writes {string.Join(", ", PayloadStage1Partitions)} — only the images " +
                            "the payload actually carries are flashed. The package's installer writes boot, init_boot, " +
                            "dtbo, vbmeta and the rest into the target slot.");
                    else if (_romPlanPartitions.Length > 0)
                        Log($"[Plan] Partitions this package can write over fastboot: {string.Join(", ", _romPlanPartitions)}");

                if (RomIsPayloadOta)
                {
                    Log("[Plan] Fastboot cannot write this package's images directly. Press INSTALL ROM — " +
                        "the boot chain is flashed first, then the package installs itself from recovery.");
                }
                else if (RomNeedsSideload)
                {
                    Log("[Plan] Fastboot cannot install this package. Use INSTALL FROM RECOVERY (SIDELOAD).");
                }
                else if (_romInstallMethod == RomInstallMethod.Unsupported)
                {
                    Log("[Plan] This package cannot be flashed by this app. Expert mode can still write its boot chain, if you know it is safe.");
                }

                var fsize = validationResult.FileInfo?.FileSize ?? 0;
                if (fsize > 0)
                    RomFileSizeDisplay = fsize >= 1024L * 1024 * 1024
                        ? $"{fsize / (double)(1024L * 1024 * 1024):0.0#} GB"
                        : $"{fsize / (double)(1024 * 1024):0.0#} MB";
                Log($"[✓] ROM validated successfully: {validationResult.FileInfo.FileName}");
                RomStepText = RomIsPayloadOta
                    ? $"STEP 2: '{Path.GetFileName(filePath)}' validated — click INSTALL ROM. The app reboots the device itself and installs in two stages."
                    : RomNeedsSideload
                        ? $"STEP 2: '{Path.GetFileName(filePath)}' installs from recovery — click INSTALL FROM RECOVERY below."
                        : _romInstallMethod == RomInstallMethod.Unsupported
                            ? $"STEP 2: '{Path.GetFileName(filePath)}' cannot be flashed here — see the notice above."
                            : $"STEP 2: '{Path.GetFileName(filePath)}' validated. Check the plan above, then click {FlashActionLabel}.";

                // A checksum file published next to the ROM is verified automatically;
                // without one, integrity simply shows as unverified.
                var expected = _romValidator.FindExpectedChecksum(filePath);
                if (expected != null)
                {
                    Log($"[Checksum] Found {Path.GetFileName(expected.SourcePath)} next to the ROM — verifying…");
                    await RunChecksumVerificationAsync(filePath, expected.Algorithm, expected.Hash,
                        Path.GetFileName(expected.SourcePath));
                }
                else
                {
                    SetRomIntegrity(ChecksumState.Unknown, "No checksum file next to it — integrity not verified");
                }

                return true;
            }
            catch (Exception ex)
            {
                _logger.Error("Error validating ROM: {Message}", ex.Message);
                Log($"[ERROR] {ex.Message}");
                ShowToast("Error", "ROM not accepted", ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Log a message to the UI and logging service.
        /// </summary>
        // C18: live severity counts shown on the filter chips
        private int _errorCount;
        private int _warningCount;

        // The package bound to the current APPLY UPDATE.ZIP / add-on operation,
        // so the report can name what was actually sent instead of saying
        // "no ROM selected" after a real sideload.
        private string _sessionUpdatePackage;
        public string ErrorsChipText => _errorCount > 0 ? $"ERRORS · {_errorCount}" : "ERRORS";
        public string WarningsChipText => _warningCount > 0 ? $"WARN · {_warningCount}" : "WARN";
        private void RaiseSeverityCounts()
        {
            OnPropertyChanged(nameof(ErrorsChipText));
            OnPropertyChanged(nameof(WarningsChipText));
        }

        public void Log(string message)
        {
            // FlashService events can arrive on the flash pipeline thread —
            // the anti-rollback consent await inside FlashService continues
            // off the UI thread (ConfigureAwait(false)). Bound collections
            // must only be touched on the Dispatcher thread, or WPF throws
            // "This type of CollectionView does not support changes to its
            // SourceCollection from a thread different from the Dispatcher
            // thread" — exactly the crash that aborted flashes right after
            // the consent dialog was accepted.
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
            {
                dispatcher.Invoke(() => LogOnDispatcher(message));
                return;
            }
            LogOnDispatcher(message);
        }

        private void LogOnDispatcher(string message)
        {
            var timestamp = DateTime.Now.ToString("HH:mm:ss");
            var logEntry = $"[{timestamp}] {message}";

            _logBuffer.Add(logEntry);
            LogMessages.Add(logEntry);
            _logger.Information(message);

            if (logEntry.Contains("[ERROR]"))
            {
                _errorCount++;
                RaiseSeverityCounts();
            }
            else if (logEntry.Contains("[WARN]") || logEntry.Contains("[WARNING]"))
            {
                _warningCount++;
                RaiseSeverityCounts();
            }

            // Append to the visible list only when the entry passes the active
            // filter, instead of clearing and refilling it for every line.
            if (MatchesFilter(logEntry))
                FilteredLogs.Add(logEntry);

            // Rolling buffer: drop the oldest entries one by one so the bound
            // collections are never rebuilt while the UI is watching them.
            while (_logBuffer.Count > MaxLogEntries)
            {
                var oldest = _logBuffer[0];
                _logBuffer.RemoveAt(0);
                LogMessages.Remove(oldest);
                FilteredLogs.Remove(oldest);
            }
        }

        /// <summary>
        /// Update progress bar value and text. The bar is set instantly so the
        /// fill always matches the percentage in the text — the old easing made
        /// the bar and the text disagree (two values at once).
        /// </summary>
        public void UpdateProgress(double value, string text = null)
        {
            value = Math.Max(0, Math.Min(100, value));
            _progressTarget = value;
            // Never jump: ease the bar toward the new target so streamed
            // percentages glide instead of stepping.
            StartProgressSmoothing();
            ProgressText = text ?? $"{Math.Round(value)}%";
            RefreshElapsedText();
            // Any run reaching 100 is finished: settle every phase chip to
            // Done so VERIFY/REBOOT are never stranded on Pending.
            if (value >= 100)
            {
                SetFlashPhase("Done", "Done", "Done", "Done", indeterminate: false);
                // Completion snaps: the glide must not undershoot 100.
                _progressSmoothTimer?.Stop();
                ProgressValue = 100;
            }
        }

        // Target value requested by the last progress event.
        private double _progressTarget;
        // Timer that eases ProgressValue toward _progressTarget (~30 fps).
        private DispatcherTimer _progressSmoothTimer;

        private void StartProgressSmoothing()
        {
            if (_progressSmoothTimer == null)
            {
                _progressSmoothTimer = new DispatcherTimer
                {
                    Interval = TimeSpan.FromMilliseconds(16)
                };
                _progressSmoothTimer.Tick += (s, e) =>
                {
                    var diff = _progressTarget - _progressValue;
                    if (Math.Abs(diff) < 0.15)
                    {
                        _progressSmoothTimer.Stop();
                        if (_progressValue != _progressTarget)
                            ProgressValue = _progressTarget;
                        return;
                    }
                    // Exponential ease-out: big gaps glide fast at first, then
                    // settle gently (22% of the remaining distance per tick).
                    ProgressValue = _progressValue + diff * 0.22;
                };
            }

            _progressSmoothTimer.Start();
        }

        // Stopwatch for the currently running long operation (flash, batch, sideload).
        private System.Diagnostics.Stopwatch _flashStopwatch;
        // 1-second ticker so the elapsed label runs continuously.
        private DispatcherTimer _elapsedTimer;
        private string _progressElapsed = string.Empty;

        public string ProgressElapsed
        {
            get => _progressElapsed;
            private set => SetField(ref _progressElapsed, value);
        }

        private void StartFlashStopwatch()
        {
            _flashStopwatch = System.Diagnostics.Stopwatch.StartNew();
            // The elapsed label must tick every second on its own — progress
            // events are bursty (long silences during reboots/sideload), so
            // updating it only on events makes the time jump.
            if (_elapsedTimer == null)
            {
                _elapsedTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
                _elapsedTimer.Tick += (s, e) => RefreshElapsedText();
            }
            RefreshElapsedText();
            _elapsedTimer.Start();
        }

        private void RefreshElapsedText()
        {
            if (_flashStopwatch == null)
            {
                ProgressElapsed = string.Empty;
                return;
            }
            ProgressElapsed = $"Elapsed {_flashStopwatch.Elapsed:hh\\:mm\\:ss}";
        }

        private void StopFlashStopwatch()
        {
            _elapsedTimer?.Stop();
            _flashStopwatch?.Stop();
            _flashStopwatch = null;
            ProgressElapsed = string.Empty;
        }

        // ==================== 4.1: device dashboard ====================
        /// <summary>One community-verified device chip on the DEVICE tab.</summary>
        public class VerifiedDeviceChip
        {
            public string Text { get; set; }
            public string Status { get; set; }
            public string Note { get; set; }
            public string MatchText { get; set; } = "";
            public System.Windows.Visibility MatchVisibility { get; set; }
                = System.Windows.Visibility.Collapsed;
        }

        public ObservableCollection<VerifiedDeviceChip> VerifiedDeviceChips { get; }
            = new ObservableCollection<VerifiedDeviceChip>();

        // The known-model chips are context for a phone in hand. Disconnected
        // they read as "this phone is connected", so they stay hidden until a
        // device is really there.
        public System.Windows.Visibility VerifiedDevicesVisibility
            => DeviceConnected && VerifiedDeviceChips.Count > 0
                ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;

        private void LoadVerifiedDevices()
        {
            foreach (var device in Utilities.VerifiedDevices.Load())
            {
                VerifiedDeviceChips.Add(new VerifiedDeviceChip
                {
                    Text = device.Name + " · " + device.Codename,
                    Status = string.IsNullOrEmpty(device.Status) ? "VERIFIED" : device.Status,
                    Note = string.IsNullOrEmpty(device.Note)
                        ? "Community-verified device"
                        : device.Note + (string.IsNullOrEmpty(device.By) ? "" : " — by " + device.By),
                });
            }
            OnPropertyChanged(nameof(VerifiedDevicesVisibility));
            RefreshVerifiedDeviceMatch();
        }

        private void RefreshVerifiedDeviceMatch()
        {
            var codename = (_deviceCodename ?? "").Trim();
            foreach (var chip in VerifiedDeviceChips)
            {
                var match = codename.Length > 0 &&
                            chip.Text.EndsWith("· " + codename, System.StringComparison.OrdinalIgnoreCase);
                chip.MatchText = match ? "THIS DEVICE ✓" : "";
                chip.MatchVisibility = match ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
            }
        }

        public class DeviceInfoRow
        {
            public string Label { get; set; }
            public string Value { get; set; }
        }

        public ObservableCollection<DeviceInfoRow> DeviceDashboard { get; private set; }

        // The dashboard read is passive (getprop/dumpsys only). It must never
        // raise IsFlashing: that flag drives the full-window FLASHING IN
        // PROGRESS overlay, the sidebar lock and the Close-button guard, so a
        // refresh covered the whole app and stayed up for as long as the reads
        // took — worst case through an unplug, when every call sat out its 8 s
        // timeout one after another.
        private bool _dashboardRefreshing;

        public bool DeviceDashboardRefreshEnabled => !IsFlashing && !_dashboardRefreshing && DeviceConnected && IsModeAdb;
        public string DeviceDashboardRefreshReason
        {
            get
            {
                if (IsFlashing) return "An operation is in progress";
                if (_dashboardRefreshing) return "Reading the device…";
                if (!DeviceConnected) return "No device connected";
                if (!IsModeAdb) return "Full details need ADB — reboot out of bootloader mode";
                return "Re-reads battery, fingerprint, encryption and storage state";
            }
        }

        private void AddDashboardRow(List<DeviceInfoRow> rows, string label, string value)
        {
            rows.Add(new DeviceInfoRow { Label = label, Value = string.IsNullOrWhiteSpace(value) ? "(unknown)" : value.Trim() });
        }

        /// <summary>
        /// One honest snapshot of everything known about the device — the
        /// visible source of truth behind every enable/disable reason.
        /// </summary>
        public async System.Threading.Tasks.Task RefreshDeviceDashboardAsync()
        {
            if (IsFlashing || _dashboardRefreshing) return;
            var serial = CurrentDeviceSerial;

            // No device at all: the page must show its NO DEVICE card. A table
            // of "(unknown)" rows read as a loaded page with broken data.
            if (!Utilities.DeviceStateRules.ShowDashboardRows(DeviceConnected))
            {
                if (DeviceDashboard == null || DeviceDashboard.Count > 0)
                {
                    DeviceDashboard = new ObservableCollection<DeviceInfoRow>();
                    OnPropertyChanged(nameof(DeviceDashboard));
                }
                return;
            }

            // Connected without an ADB session (bootloader/fastboot, sideload, or
            // a missing serial): keep the cached snapshot — those rows carry
            // real values (lock state, slot, anti-rollback) the user needs.
            if (!IsModeAdb || string.IsNullOrWhiteSpace(serial))
            {
                var mini = new List<DeviceInfoRow>();
                AddDashboardRow(mini, "Mode", DeviceModeDisplay);
                AddDashboardRow(mini, "Serial", serial);
                AddDashboardRow(mini, "Bootloader", _currentLockStatus);
                AddDashboardRow(mini, "Active slot", _currentActiveSlot);

                // v1.2: in fastboot the anti-rollback version is one getvar
                // away — show the standing hard-brick factor on the page.
                if (IsFastbootMode)
                {
                    var anti = await _flashService.QueryAntiRollbackAsync(serial, CancellationToken.None);
                    AddDashboardRow(mini, "Anti-rollback",
                        anti.HasValue ? anti.Value + (anti.Value > 0 ? " — ACTIVE: downgrades are permanently refused" : " — off (downgrades allowed)") : null);
                }
                else
                {
                    AddDashboardRow(mini, "Anti-rollback",
                        _flashService.LastKnownAntiVersion.HasValue
                            ? _flashService.LastKnownAntiVersion.Value + " (checked at the last flash)"
                            : "checked at flash time");
                }

                // The bootloader's own verdict on both slots — the one line that
                // explains "every write was OKAY and it still will not boot".
                if (IsFastbootMode)
                {
                    var slotHealth = await _flashService.QuerySlotHealthAsync(serial, CancellationToken.None);
                    AddDashboardRow(mini, "Slot health", slotHealth);
                }
                AddDashboardRow(mini, "Recovery probe",
                    string.IsNullOrWhiteSpace(RecoveryProbeSummary) ? null : RecoveryProbeSummary);
                AddDashboardRow(mini, "PC stock-recovery backup",
                    RecoveryBackupExists ? _recoveryBackupStamp + " (" + string.Join(", ", _recoveryBackupFiles.Keys) + ")" : "(none)");
                AddDashboardRow(mini, "PC critical backup",
                    string.IsNullOrEmpty(CriticalBackupStampDisplay) ? "(none)" : CriticalBackupStampDisplay);
                DeviceDashboard = new ObservableCollection<DeviceInfoRow>(mini);
                OnPropertyChanged(nameof(DeviceDashboard));
                return;
            }

            _dashboardRefreshing = true;
            RefreshButtonStates();
            try
            {
                var rows = new List<DeviceInfoRow>();
                var adb = ToolPathResolver.GetToolPath("adb");
                var token = CancellationToken.None;

                System.Func<string, System.Threading.Tasks.Task<string>> prop = async name =>
                    (await GetToolTextAsync(adb,
                        "-s \"" + serial + "\" shell getprop " + name,
                        TimeSpan.FromSeconds(8), token))?.Trim();

                AddDashboardRow(rows, "Mode", DeviceModeDisplay);
                AddDashboardRow(rows, "Serial", serial);
                AddDashboardRow(rows, "Active slot", _currentActiveSlot);
                AddDashboardRow(rows, "Bootloader", _currentLockStatus);

                var model = await prop("ro.product.model");
                AddDashboardRow(rows, "Model", model);

                var android = await prop("ro.build.version.release");
                var fingerprint = await prop("ro.build.fingerprint");
                AddDashboardRow(rows, "Android", android);
                AddDashboardRow(rows, "Fingerprint", fingerprint);

                var cryptoState = await prop("ro.crypto.state");
                var cryptoType = await prop("ro.crypto.type");
                AddDashboardRow(rows, "Encryption",
                    string.IsNullOrWhiteSpace(cryptoState) ? null : cryptoState + (string.IsNullOrWhiteSpace(cryptoType) ? "" : " / " + cryptoType));

                var battery = await GetToolTextAsync(adb,
                    "-s \"" + serial + "\" shell dumpsys battery",
                    TimeSpan.FromSeconds(8), token);
                if (!string.IsNullOrWhiteSpace(battery))
                {
                    string level = null, acPowered = null, usbPowered = null;
                    foreach (var line in battery.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        var t = line.Trim();
                        if (t.StartsWith("level:", StringComparison.OrdinalIgnoreCase))
                            level = t.Substring(6).Trim();
                        else if (t.StartsWith("AC powered:", StringComparison.OrdinalIgnoreCase))
                            acPowered = t.Substring(11).Trim();
                        else if (t.StartsWith("USB powered:", StringComparison.OrdinalIgnoreCase))
                            usbPowered = t.Substring(12).Trim();
                    }
                    var charging = (acPowered == "true" || usbPowered == "true") ? " — charging" : "";
                    AddDashboardRow(rows, "Battery", level != null ? level + "%" + charging : null);
                }

                var df = await GetToolTextAsync(adb,
                    "-s \"" + serial + "\" shell df -B1 /data",
                    TimeSpan.FromSeconds(8), token);
                if (!string.IsNullOrWhiteSpace(df))
                {
                    var dfLines = df.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    if (dfLines.Length >= 2)
                    {
                        var cols = dfLines[dfLines.Length - 1].Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
                        if (cols.Length >= 4 && long.TryParse(cols[3], out var freeBytes) && freeBytes > 0)
                            AddDashboardRow(rows, "Data free", (freeBytes / 1024 / 1024 / 1024.0).ToString("F1") + " GB");
                    }
                }

                AddDashboardRow(rows, "Anti-rollback",
                    _flashService.LastKnownAntiVersion.HasValue
                        ? _flashService.LastKnownAntiVersion.Value + " (checked at the last flash)"
                        : "checked at flash time");
                AddDashboardRow(rows, "Recovery probe",
                    string.IsNullOrWhiteSpace(RecoveryProbeSummary) ? null : RecoveryProbeSummary);
                AddDashboardRow(rows, "PC stock-recovery backup",
                    RecoveryBackupExists ? _recoveryBackupStamp + " (" + string.Join(", ", _recoveryBackupFiles.Keys) + ")" : "(none)");
                AddDashboardRow(rows, "PC critical backup",
                    string.IsNullOrEmpty(CriticalBackupStampDisplay) ? "(none)" : CriticalBackupStampDisplay);

                DeviceDashboard = new ObservableCollection<DeviceInfoRow>(rows);
                OnPropertyChanged(nameof(DeviceDashboard));
                Log("[Device] Dashboard refreshed (" + rows.Count + " rows).");
            }
            catch (Exception ex)
            {
                Log("[Device] Dashboard refresh failed: " + ex.Message);
            }
            finally
            {
                _dashboardRefreshing = false;
                RefreshButtonStates();
            }
        }

        /// <summary>
        /// Cleanup resources on shutdown.
        /// </summary>
        public void Shutdown()
        {
            _logger.Information("MainWindowViewModel shutting down");
            StopDeviceMonitoring();

            // Cancel single-flash, batch queue, and any running tool processes.
            _batchCts?.Cancel();
            _cts?.Cancel();
            _flashService.Cancel();

            _progressSmoothTimer?.Stop();
            _elapsedTimer?.Stop();
            StopSideloadRamp();

            _cts?.Dispose();
            // 2.5: a hung twrp install / sideload wait must not survive the
            // app. The adb SERVER is deliberately left alone.
            _processManager.KillChildren();
            _flashService.CleanTempExtractions();
            _logger.Flush();
        }

        /// <summary>
        /// Update filtered logs based on search term.
        /// </summary>
        private void UpdateFilteredLogs()
        {
            // Only runs when the search term changes, so a full rebuild here is fine.
            FilteredLogs.Clear();

            foreach (var log in LogMessages)
            {
                if (MatchesFilter(log))
                    FilteredLogs.Add(log);
            }
        }

        /// <summary>
        /// True when a log entry is visible under the current search term.
        /// </summary>
        private bool MatchesFilter(string entry)
        {
            var termOk = string.IsNullOrWhiteSpace(_logSearchTerm)
                || entry.IndexOf(_logSearchTerm, StringComparison.OrdinalIgnoreCase) >= 0;

            var levelOk = true;
            if (_logLevelFilter == "Errors")
                levelOk = entry.IndexOf("[ERROR]", StringComparison.OrdinalIgnoreCase) >= 0;
            else if (_logLevelFilter == "Warnings")
                levelOk = entry.IndexOf("[ERROR]", StringComparison.OrdinalIgnoreCase) >= 0
                       || entry.IndexOf("[WARNING]", StringComparison.OrdinalIgnoreCase) >= 0
                       || entry.IndexOf("[WARN]", StringComparison.OrdinalIgnoreCase) >= 0;
            else if (_logLevelFilter == "Steps")
                levelOk = IsFlashStepLine(entry);

            return termOk && levelOk;
        }

        /// <summary>
        /// Keywords that mark a line as one of the flash pipeline's own
        /// steps (the STEPS filter chip): partition writes, stage
        /// transitions, reboots, sideload progress and extraction.
        /// </summary>
        private static readonly string[] FlashStepMarkers =
        {
            "OKAY", "Writing '", "Sending '", "erasing", "erase ", "wipe",
            "[Stage", "Stage 1", "Stage 2", "sideload", "Sideload",
            "payload-dumper-go", "payload.bin", "slot", "SLOT",
            "reboot", "Reboot", "REBOOT", "[✓]", "reached fastboot",
            "bootloader lock", "set_active", "fastboot flash",
        };

        /// <summary>True when a log line is one of the pipeline's steps.</summary>
        private static bool IsFlashStepLine(string entry)
        {
            foreach (var marker in FlashStepMarkers)
            {
                if (entry.IndexOf(marker, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Clear all logs.
        /// </summary>
        public void ClearLogs()
        {
            LogMessages.Clear();
            _logBuffer.Clear();
            FilteredLogs.Clear();
            _errorCount = 0;
            _warningCount = 0;
            RaiseSeverityCounts();
            _logger.Information("Logs cleared by user");
        }

        #region User settings persistence

        /// <summary>
        /// Restore the partition checkboxes from the saved setting.
        /// </summary>
        private void LoadSavedPartitions()
        {
            // Default: ALL partitions selected (a full custom-ROM install).
            _chkDtbo = true;
            _chkInitBoot = true;
            _chkVendorBoot = true;
            _chkRecovery = true;
            _chkBoot = true;

            try
            {
                var saved = Properties.Settings.Default.SelectedPartitions;
                if (string.IsNullOrWhiteSpace(saved))
                {
                    // No saved preference yet — keep the all-selected default.
                    OnPropertyChanged(nameof(ChkDtbo));
                    OnPropertyChanged(nameof(ChkInitBoot));
                    OnPropertyChanged(nameof(ChkVendorBoot));
                    OnPropertyChanged(nameof(ChkRecovery));
                    OnPropertyChanged(nameof(ChkBoot));
                    SyncPartitionOptions();
                    RefreshButtonStates();
                    return;
                }

                var parts = saved.Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries)
                    .Select(p => p.Trim().ToLowerInvariant())
                    .ToList();

                _chkDtbo = parts.Contains("dtbo");
                _chkInitBoot = parts.Contains("init_boot");
                _chkVendorBoot = parts.Contains("vendor_boot");
                _chkRecovery = parts.Contains("recovery");
                _chkBoot = parts.Contains("boot");
            }
            catch (Exception ex)
            {
                _logger.Debug("Failed to load saved partitions: {Message}", ex.Message);
            }

            OnPropertyChanged(nameof(ChkDtbo));
            OnPropertyChanged(nameof(ChkInitBoot));
            OnPropertyChanged(nameof(ChkVendorBoot));
            OnPropertyChanged(nameof(ChkRecovery));
            OnPropertyChanged(nameof(ChkBoot));
            SyncPartitionOptions();
            RefreshButtonStates();
        }

        /// <summary>
        /// Persist the partition checkboxes (called on each checkbox change).
        /// </summary>
        private void SavePartitionsSetting()
        {
            try
            {
                Properties.Settings.Default.SelectedPartitions =
                    string.Join(",", GetSelectedPartitions());
                Properties.Settings.Default.Save();
            }
            catch (Exception ex)
            {
                _logger.Debug("Failed to save partition selection: {Message}", ex.Message);
            }
        }

        /// <summary>
        /// Restore the main window size and position from settings.
        /// </summary>
        /// <summary>
        /// A restored window must fit the work area. A window taller than the
        /// screen pushed the page's last button (INSTALL ROM) below it.
        /// </summary>
        public static double FitWindowDimension(double desired, double minimum, double maximum)
        {
            if (maximum < minimum) maximum = minimum;
            if (double.IsNaN(desired) || double.IsInfinity(desired)) desired = minimum;
            return Math.Max(minimum, Math.Min(desired, maximum));
        }

        /// <summary>
        /// Fit a window rectangle inside the work area, in whatever unit both
        /// rectangles share (the app calls it with physical pixels, because a
        /// saved 760 DIP size became 950 px at a 125% UI scale and hung off the
        /// bottom of an 864 px display).
        /// </summary>
        public static FittedWindowRect FitWindowRect(int left, int top, int width, int height,
            int workLeft, int workTop, int workWidth, int workHeight)
        {
            var w = Math.Min(width, workWidth);
            var h = Math.Min(height, workHeight);
            var x = Math.Max(workLeft, Math.Min(left, workLeft + workWidth - w));
            var y = Math.Max(workTop, Math.Min(top, workTop + workHeight - h));
            return new FittedWindowRect { Left = x, Top = y, Width = w, Height = h };
        }

        /// <summary>A window rectangle, in the unit its inputs used.</summary>
        public struct FittedWindowRect
        {
            public double Left;
            public double Top;
            public double Width;
            public double Height;
        }

        public void ApplySavedWindowBounds(Window window)
        {
            try
            {
                var s = Properties.Settings.Default;
                var work = SystemParameters.WorkArea;

                // Never bigger than the work area: the window footer and the
                // page's last button must stay on screen.
                var width = s.WindowWidth >= window.MinWidth ? s.WindowWidth : window.Width;
                var height = s.WindowHeight >= window.MinHeight ? s.WindowHeight : window.Height;
                window.Width = FitWindowDimension(width, window.MinWidth, work.Width - 8);
                window.Height = FitWindowDimension(height, window.MinHeight, work.Height - 8);

                if (s.WindowTop != 0 || s.WindowLeft != 0)
                {
                    // Only restore the position when it is still on a connected screen.
                    var virtualScreen = new Rect(
                        SystemParameters.VirtualScreenLeft,
                        SystemParameters.VirtualScreenTop,
                        SystemParameters.VirtualScreenWidth,
                        SystemParameters.VirtualScreenHeight);

                    if (virtualScreen.Contains(new Point(s.WindowLeft, s.WindowTop)))
                    {
                        window.Left = s.WindowLeft;
                        window.Top = s.WindowTop;
                    }
                }

                // Keep the whole window inside the work area, not just its
                // top-left corner.
                window.Left = FitWindowDimension(window.Left, work.Left, work.Right - window.Width);
                window.Top = FitWindowDimension(window.Top, work.Top, work.Bottom - window.Height);
            }
            catch (Exception ex)
            {
                _logger.Debug("Failed to restore window bounds: {Message}", ex.Message);
            }
        }

        /// <summary>
        /// Persist the main window size and position.
        /// </summary>
        public void SaveWindowBounds(double top, double left, double width, double height)
        {
            try
            {
                var s = Properties.Settings.Default;
                s.WindowTop = top;
                s.WindowLeft = left;
                s.WindowWidth = width;
                s.WindowHeight = height;
                s.Save();
            }
            catch (Exception ex)
            {
                _logger.Debug("Failed to save window bounds: {Message}", ex.Message);
            }
        }

        #endregion

        /// <summary>
        /// Refresh recent files list.
        /// </summary>
        // ==================== 3.4: ADDITIONAL FILES recents ====================
        public ObservableCollection<string> RecentAdditional { get; private set; }

        public Visibility RecentAdditionalVisibility =>
            RecentAdditional != null && RecentAdditional.Count > 0
                ? Visibility.Visible : Visibility.Collapsed;

        public void RefreshRecentAdditional()
        {
            try
            {
                if (RecentAdditional == null) return;
                RecentAdditional.Clear();
                foreach (var file in RecentFilesManager.Instance.GetRecentAdditional())
                    RecentAdditional.Add(file);
                OnPropertyChanged(nameof(RecentAdditionalVisibility));
            }
            catch (Exception ex)
            {
                _logger.Debug("RecentAdditional refresh failed: {Message}", ex.Message);
            }
        }

        public void RefreshRecentFiles()
        {
            RecentFiles.Clear();
            var recentList = RecentFilesManager.Instance.GetRecentFiles();
            foreach (var file in recentList)
            {
                RecentFiles.Add(file);
            }
            OnPropertyChanged(nameof(RecentFileDisplays));
        }

        // S4: the combo shows file names; the code-behind maps the index back to
        // the full path in RecentFiles.
        public System.Collections.Generic.IReadOnlyList<string> RecentFileDisplays
            => RecentFiles.Select(System.IO.Path.GetFileName).ToList();

        // S4: clear the recent list.
        public void ClearRecentFiles()
        {
            RecentFilesManager.Instance.ClearRecentFiles();
            RefreshRecentFiles();
        }

        /// <summary>
        /// Load a recent ROM file.
        /// </summary>
        public async Task<bool> LoadRecentFileAsync(string filePath)
        {
            var isValid = await ValidateAndSelectRomAsync(filePath);
            if (isValid)
            {
                RecentFilesManager.Instance.AddRecentFile(filePath);
            }
            return isValid;
        }

        #region Flashing operations

        /// <summary>
        /// Flash the selected ROM to the selected partitions.
        /// </summary>
        // Outcome of the last FlashRomAsync run, read by the payload two-stage
        // orchestrator to decide whether stage 2 may start.
        private bool _lastFlashFailed = false;

        // Cache key for the backup-folder scan (mode + serial). The 2 s monitor
        // tick used to enumerate the folders every time.
        private string _backupScanKey;

        // ==================== Tools status (sidebar) ====================
        private bool _toolAdbReady, _toolFastbootReady, _toolDumperReady;

        // Real version strings, so an old or mismatched adb/fastboot is visible
        // instead of only "FOUND".
        /// <summary>
        /// The sidebar's version line, built from the assembly version so it
        /// can never name a build this exe is not.
        /// </summary>
        public string AppVersionLabel => Utilities.AppVersionText.Current();

        private string _toolVersionsText = "Checking adb and fastboot versions…";
        public string ToolVersionsText
        {
            get => _toolVersionsText;
            private set => SetField(ref _toolVersionsText, value);
        }

        public async System.Threading.Tasks.Task CheckToolVersionsAsync()
        {
            try
            {
                var adb = ToolPathResolver.GetToolPath("adb");
                var fastboot = ToolPathResolver.GetToolPath("fastboot");
                var adbOut = await _processManager.GetOutputAsync(adb, "version", TimeSpan.FromSeconds(10));
                var fbOut = await _processManager.GetOutputAsync(fastboot, "--version", TimeSpan.FromSeconds(10));
                var adbLine = (adbOut ?? string.Empty).Split(new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                var fbLine = (fbOut ?? string.Empty).Split(new[] { '\r', '\n' },
                    StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
                ToolVersionsText = (string.IsNullOrWhiteSpace(adbLine) ? "adb: no answer" : adbLine.Trim()) +
                    "  ·  " + (string.IsNullOrWhiteSpace(fbLine) ? "fastboot: no answer" : fbLine.Trim());
                if (!string.IsNullOrWhiteSpace(Utilities.BundledTools.LastError))
                    ToolVersionsText += "\n⚠ " + Utilities.BundledTools.LastError;
                Log("[Tools] " + ToolVersionsText);
            }
            catch (Exception ex)
            {
                ToolVersionsText = "adb/fastboot version could not be read: " + ex.Message;
                _logger.Debug("Tool version check failed: {Message}", ex.Message);
            }
        }

        public bool ToolAdbReady { get => _toolAdbReady; private set => SetField(ref _toolAdbReady, value); }
        public bool ToolFastbootReady { get => _toolFastbootReady; private set => SetField(ref _toolFastbootReady, value); }
        public bool ToolDumperReady { get => _toolDumperReady; private set => SetField(ref _toolDumperReady, value); }

        private static bool ToolReady(string name)
        {
            try
            {
                var path = Services.ToolPathResolver.GetToolPath(name);
                return !string.IsNullOrWhiteSpace(path) && File.Exists(path);
            }
            catch { return false; }
        }

        public Visibility ToolAdbMissingVisibility => ToolAdbReady ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ToolFastbootMissingVisibility => ToolFastbootReady ? Visibility.Collapsed : Visibility.Visible;
        public Visibility ToolDumperMissingVisibility => ToolDumperReady ? Visibility.Collapsed : Visibility.Visible;

        public void RefreshToolStatus()
        {
            ToolAdbReady = ToolReady("adb");
            ToolFastbootReady = ToolReady("fastboot");
            ToolDumperReady = ToolReady("payload-dumper-go");
            OnPropertyChanged(nameof(ToolAdbMissingVisibility));
            OnPropertyChanged(nameof(ToolFastbootMissingVisibility));
            OnPropertyChanged(nameof(ToolDumperMissingVisibility));
        }

        // ==================== R5: data-driven partition list ====================
        public sealed class PartitionOption : System.ComponentModel.INotifyPropertyChanged
        {
            private bool _isSelected;
            public string Name { get; set; }
            public System.Action<bool> OnChanged { get; set; }
            public System.Collections.IList SyncGuardOwner { get; set; }

            public bool IsSelected
            {
                get => _isSelected;
                set
                {
                    if (_isSelected == value) return;
                    _isSelected = value;
                    System.ComponentModel.PropertyChangedEventHandler h = PropertyChanged;
                    h?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
                    if (SyncGuardOwner == null || !SyncGuardOwner.IsSynchronized)
                        OnChanged?.Invoke(value);
                }
            }

            /// <summary>Push a value from settings load without side effects.</summary>
            public void SyncFrom(bool value)
            {
                _isSelected = value;
                System.ComponentModel.PropertyChangedEventHandler h = PropertyChanged;
                h?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(IsSelected)));
            }

            public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
        }

        public System.Collections.ObjectModel.ObservableCollection<PartitionOption> PartitionOptions { get; }
            = new System.Collections.ObjectModel.ObservableCollection<PartitionOption>
            {
                new PartitionOption { Name = "boot" },
                new PartitionOption { Name = "init_boot" },
                new PartitionOption { Name = "vendor_boot" },
                new PartitionOption { Name = "dtbo" },
                new PartitionOption { Name = "recovery" },
            };

        private bool _partitionSyncing;
        public string PartitionSelectionCount => $"{PartitionOptions.Count(o => o.IsSelected)} of {PartitionOptions.Count} selected";

        private void WirePartitionOptions()
        {
            foreach (var opt in PartitionOptions)
            {
                opt.SyncGuardOwner = PartitionOptions;
                opt.OnChanged = value =>
                {
                    if (_partitionSyncing) return;
                    switch (opt.Name)
                    {
                        case "boot": _chkBoot = value; break;
                        case "init_boot": _chkInitBoot = value; break;
                        case "vendor_boot": _chkVendorBoot = value; break;
                        case "dtbo": _chkDtbo = value; break;
                        case "recovery": _chkRecovery = value; break;
                    }
                    SavePartitionsSetting();
                    RefreshButtonStates();
                    OnPropertyChanged(nameof(PartitionSelectionCount));
                    OnPropertyChanged(nameof(ChkBoot)); OnPropertyChanged(nameof(ChkInitBoot));
                    OnPropertyChanged(nameof(ChkVendorBoot)); OnPropertyChanged(nameof(ChkDtbo));
                    OnPropertyChanged(nameof(ChkRecovery));
                };
            }
        }

        private bool GetPartitionField(string name)
        {
            switch (name)
            {
                case "boot": return _chkBoot;
                case "init_boot": return _chkInitBoot;
                case "vendor_boot": return _chkVendorBoot;
                case "dtbo": return _chkDtbo;
                case "recovery": return _chkRecovery;
                default: return false;
            }
        }

        private void SyncPartitionOptions()
        {
            _partitionSyncing = true;
            foreach (var opt in PartitionOptions)
            {
                opt.SyncFrom(GetPartitionField(opt.Name));
            }
            _partitionSyncing = false;
            OnPropertyChanged(nameof(PartitionSelectionCount));
        }

        /// <summary>Select or clear every partition chip (ALL / NONE buttons).</summary>
        public void SetAllPartitions(bool selected)
        {
            _chkBoot = selected; _chkInitBoot = selected; _chkVendorBoot = selected;
            _chkDtbo = selected; _chkRecovery = selected;
            SyncPartitionOptions();
            SavePartitionsSetting();
            RefreshButtonStates();
            OnPropertyChanged(nameof(ChkBoot)); OnPropertyChanged(nameof(ChkInitBoot));
            OnPropertyChanged(nameof(ChkVendorBoot)); OnPropertyChanged(nameof(ChkDtbo));
            OnPropertyChanged(nameof(ChkRecovery));
        }

        // ==================== Flash phases (footer) ====================
        // Cross-tab outcome notices: success/info auto-dismiss after six
        // seconds, failures stay until dismissed, at most three visible.
        public sealed class ToastItem
        {
            public string Title { get; set; } = "";
            public string Message { get; set; } = "";
            public string Kind { get; set; } = "Info"; // Info | Success | Error
            public string Icon => Kind == "Error" ? "" : Kind == "Success" ? "" : "";
            public bool IsSticky => Kind == "Error";
            /// <summary>True once the exit animation started — guards double-dismiss.</summary>
            public bool Closing { get; set; }
        }

        public System.Collections.ObjectModel.ObservableCollection<ToastItem> Toasts { get; }
            = new System.Collections.ObjectModel.ObservableCollection<ToastItem>();

        public Visibility ToastsVisibility => Toasts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        private void RaiseToastsVisibility() => OnPropertyChanged(nameof(ToastsVisibility));

        /// <summary>Raised when a toast should leave — the view plays the exit
        /// animation and calls RemoveToast when it has finished (or at once
        /// when motion is disabled).</summary>
        public event Action<ToastItem> ToastCloseRequested;

        private void RequestToastClose(ToastItem item)
        {
            if (item == null || item.Closing) return;
            item.Closing = true;
            ToastCloseRequested?.Invoke(item);
        }

        /// <summary>Actually removes a toast from the list. Idempotent.</summary>
        public void RemoveToast(ToastItem item)
        {
            if (item == null) return;
            if (!Toasts.Remove(item)) return;
            RaiseToastsVisibility();
        }

        public void ShowToast(string kind, string title, string message)
        {
            try
            {
                while (Toasts.Count >= 3) Toasts.RemoveAt(0);
                var item = new ToastItem { Title = title, Message = message, Kind = kind };
                Toasts.Add(item);
                RaiseToastsVisibility();
                if (!item.IsSticky) _ = AutoDismissToastAsync(item);
            }
            catch { /* toasts must never take the operation down */ }
        }

        private async System.Threading.Tasks.Task AutoDismissToastAsync(ToastItem item)
        {
            try
            {
                await System.Threading.Tasks.Task.Delay(6000);
                RequestToastClose(item);
            }
            catch (Exception ex)
            {
                // Toast auto-removal must never take the flow down.
                _logger.Debug("Toast auto-dismiss failed: " + ex.Message);
            }
        }

        public void DismissToast(ToastItem item)
        {
            RequestToastClose(item);
        }

        public async Task FlashRomAsync()
        {
            if (IsFlashing)
            {
                Log("[Flash] A flash operation is already in progress.");
                return;
            }

            // A second INSTALL ROM while the payload session is between stages
            // (waiting for recovery/sideload) would re-flash the boot chain and
            // kick the phone out of the sideload it is already waiting in —
            // exactly the double-start that strands the user. Stage 2 applies
            // automatically; add-ons belong on ADDITIONAL FILES.
            if (_payloadSessionActive && (_payloadStage == 1 || _romInstallWaitingRecovery))
            {
                Log("[Flash] Stage 2 (ROM install) is already in progress — the package applies " +
                    "automatically once the phone is in sideload. Do not re-flash; add extra zips " +
                    "on ADDITIONAL FILES if needed.");
                ShowToast("Info", "Install already in progress",
                    "Stage 2 applies automatically — no need to press INSTALL ROM again.");
                return;
            }

            if (string.IsNullOrWhiteSpace(SelectedFilePath))
            {
                Log("[ERROR] No ROM file selected.");
                return;
            }

            // The fastboot path cannot install a recovery-only ZIP. The button is
            // disabled in Simple mode; re-check here so a stale UI or a
            // programmatic call cannot get past it. A payload ROM is allowed —
            // its two-stage install starts in fastboot.
            if (!_isExpertMode && RomFastbootNotApplicable)
            {
                Log("[ERROR] This package installs from recovery. Use INSTALL FROM RECOVERY (SIDELOAD).");
                return;
            }

            var partitions = GetFlashPartitions();
            if (partitions.Count == 0 && !RomFlashesWholePackage)
            {
                Log($"[ERROR] {_romPlanNote}");
                Log("[ERROR] No writable partition could be derived from this package.");
                return;
            }

            // The button is disabled in these states; re-check here so a
            // programmatic or stale-UI call cannot slip past the gate.
            if (RomDeviceMismatch)
            {
                Log($"[ERROR] Refusing to flash: package is built for {RomDeviceTargets}, " +
                    $"connected device is {DeviceCodename}.");
                return;
            }

            if (_romChecksumState == ChecksumState.Mismatch)
            {
                Log("[ERROR] Refusing to flash: the ROM does not match its published checksum. Re-download it.");
                return;
            }

            var context = new FlashContext
            {
                Serial = CurrentDeviceSerial,
                RomFilePath = SelectedFilePath,
                SelectedPartitions = partitions,
                WipeCache = true,
                RebootAfterFlash = true,
                TargetSlot = SlotChoice == "Auto" ? null : SlotChoice,
                DisableVerity = ChkVbmetaVerityOff,
                WipeData = ChkWipeDataBeforeFlash,

                // A clean flash erases userdata. Save the boot chain first
                // unless the SETTINGS switch is off.
                BackupBeforeWipe = BackupBeforeCleanFlash,
                BeforeWipeBackup = BackupBootChainBeforeWipeAsync,

                // Two-stage payload install: stage 1 always hands the device
                // to recovery. Partition flashes stay in fastboot so more
                // images can be written right away.
                PostFlashTarget = RomIsPayloadOta ? "recovery" : null,

                // Name the result for what it was: a boot-chain write is not a
                // ROM install, and the log is where people look afterwards. The
                // payload two-stage flow adds the recovery stage right after.
                SuccessMessage = RomIsPayloadOta
                    ? "Stage 1 complete — boot chain flashed, rebooting to recovery for the package install."
                    : RomFlashesWholePackage
                        ? "Firmware package installed successfully."
                        : $"Flashed {string.Join(", ", partitions)} successfully — this wrote the boot chain only; the ROM's system images were not installed."
            };

            // BATCH QUEUE is for the jobs the user added. A manual INSTALL ROM
            // has its own overlay and report, so it no longer pushes a row
            // that then sits there as Completed.
            RomFlashJob job = null;
            SetRomInstallWaitingRecovery(false);
            IsFlashing = true;
            StartFlashStopwatch();

            try
            {
                RomStepText = "STEP 3: Flashing — keep the device connected and do not unplug the cable.";
                SetFlashPhase("Active", "Pending", "Pending", "Pending", "WRITE");
                BeginFlashJournal($"Flashed {Path.GetFileName(SelectedFilePath)}");
                Journal($"Partitions: {string.Join(", ", partitions)}");
                Log($"[Flash] Starting flash of {Path.GetFileName(SelectedFilePath)} -> {string.Join(", ", partitions)}");
                _sessionFlashType = context.WipeData
                    ? "CLEAN — userdata + cache erased before flashing"
                    : "DIRTY — user data preserved";
                _sessionPartitions.Clear();
                // A package bound in an earlier operation must not appear in
                // this run's report as if it had been sent now.
                _sessionUpdatePackage = null;
                // F2: a run that stops early leaves its plan behind, so the
                // rest can be offered instead of the whole set written again.
                SaveUnfinishedPlan(partitions);
                var result = await _flashService.FlashRomAsync(context, _cts?.Token ?? CancellationToken.None);
                _lastFlashFailed = !result.Success;
                if (result.WrittenPartitions != null)
                    _sessionPartitions.AddRange(result.WrittenPartitions);

                if (result.Success)
                {
                    ClearUnfinishedPlan();
                    Log($"[✓] {result.Message}");
                    if (RomIsPayloadOta)
                    {
                        Log("[Plan] Stage 1 done — the boot chain is in place. Waiting for recovery, then the package installs itself.");
                    }
                    else if (RomNeedsSideload || _romKind == RomPackageKind.AddOnZip)
                    {
                        Log("[Plan] Reminder: this package's own installer did not run. The system images were not written.");
                    }
                    BatchOperationManager.Instance.UpdateJobStatus(job.Id, RomFlashJob.JobStatus.Completed, result.Message, 100);
                    OnPropertyChanged(nameof(QueueBadgeVisibility));
                    OnPropertyChanged(nameof(QueueBadgeText));
                    if (RomIsPayloadOta)
                    {
                        // Stage 1 of 2 only: the ROM itself is still not
                        // installed — do NOT announce completion here. The bar
                        // parks at 15% until the sideload stage streams the ROM.
                        // Without a payload session the monitor's stage-2
                        // auto-apply never fires and the bar parks at 15%.
                        BeginPayloadSession();
                        SetPayloadStage(1);  // overlay headline follows
                        Journal("Stage 1 complete — boot chain written.");
                        Journal("Stage 2 — waiting for recovery, then sideloading the same package.");
                        // The install is still running: keep the flashing
                        // footer visible through the reboot-to-recovery wait
                        // until the sideload session takes over.
                        SetRomInstallWaitingRecovery(true);
                        UpdateProgress(15, "Stage 1 complete — boot chain written");
                        // The write finished; the sideload install is the
                        // verify slice (15-90%) of the payload session.
                        SetFlashPhase("Done", "Done", "Active", "Pending", "WRITE");
                        RomStepText = "STEP 3: Stage 1 of 2 complete — the boot chain is written. The device is rebooting to RECOVERY to install the ROM — keep the cable connected. " +
                            "Note: the payload includes the ROM's own recovery, which replaces any custom recovery you had installed.";
                        AdditionalStepText = "Stage 2 (ROM install) starts automatically once the device reaches recovery.";
                        ShowToast("Info", "Stage 1 of 2 — boot chain written",
                            "Waiting for recovery, then the package installs automatically.");
                    }
                    else
                    {
                        UpdateProgress(100, "Flash complete");
                        Journal("Stage 1 complete — boot chain written.");
                        if (!IsExpertMode)
                        {
                            ShowAfterCarePanel("Flash complete",
                                "The device is doing what STEP 4 says. The exact partitions written are in the report below.");
                        }
                        ShowToast("Success", "Flash complete", "Package written. Follow STEP 4 below.");
                        RomStepText = "STEP 4: Flash complete — the device is still in fastboot. On the ADDITIONAL FILES tab add the .img and press FLASH IMAGE; for ZIPs use REBOOT TO RECOVERY first.";
                        AdditionalStepText = "Core flash complete — device still in fastboot: add the .img and FLASH IMAGE; for ZIPs reboot to recovery.";
                    }
                }
                else
                {
                    Log($"[ERROR] {result.Message}");
                    if (!string.IsNullOrWhiteSpace(result.TechnicalDetails))
                        Log($"    {result.TechnicalDetails}");
                    if (job != null)
                        BatchOperationManager.Instance.UpdateJobStatus(job.Id, RomFlashJob.JobStatus.Failed, result.Message);
                    UpdateProgress(0, "Flash failed");
                    SetRomInstallWaitingRecovery(false);
                    RomStepText = "Flash failed — see the LOGS tab for details, then retry.";
                    Journal("FAILED — see the LOGS tab.");
                    _lastFlashSummary = "Last flash FAILED — see the LOGS tab.";
                    // Failures are exactly when support needs the report.
                    SaveSessionReport();
                    UpdateStepTrail();
                    OnPropertyChanged(nameof(IdleFooterRight));
                    ShowToast("Error", "Flash failed", "Details in the LOGS tab. The device is still in fastboot.");
                    // F2: offer the rest of the plan, never run it unasked.
                    await OfferResumeAsync(context, partitions);
                }
            }
            catch (OperationCanceledException)
            {
                _lastFlashFailed = true;
                Log("[Flash] Cancelled by user.");
                if (job != null)
                    BatchOperationManager.Instance.UpdateJobStatus(job.Id, RomFlashJob.JobStatus.Cancelled, "Cancelled by user");
                UpdateProgress(0, "Cancelled");
                SetRomInstallWaitingRecovery(false);
                RomStepText = "Flash cancelled — check the device state before retrying.";
                _lastFlashSummary = "Last flash CANCELLED by user.";
                UpdateStepTrail();
                OnPropertyChanged(nameof(IdleFooterRight));
                ShowToast("Info", "Flash cancelled", "Check the device state before retrying.");
            }
            catch (Exception ex)
            {
                _lastFlashFailed = true;
                Log($"[ERROR] {ex.Message}");
                if (job != null)
                    BatchOperationManager.Instance.UpdateJobStatus(job.Id, RomFlashJob.JobStatus.Failed, ex.Message);
                UpdateProgress(0, "Flash error");
                // Same cleanup as the failure branch: a thrown exception used
                // to leave the footer "waiting for recovery" and a later
                // sideload could auto-apply a ROM that already failed.
                SetRomInstallWaitingRecovery(false);
                RomStepText = "Flash failed — see the LOGS tab for details, then retry.";
                _lastFlashSummary = "Last flash FAILED — see the LOGS tab.";
                SaveSessionReport();
                UpdateStepTrail();
                OnPropertyChanged(nameof(IdleFooterRight));
                ShowToast("Error", "Flash failed", $"Unexpected error — details in the LOGS tab.");
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
            }
        }

        /// <summary>
        /// The themed "RECOVERY BOOTED" guidance window: tells the user exactly
        /// what to tap on the phone. Non-modal (the wait loop keeps running) and
        /// it CLOSES ITSELF the moment the app detects sideload mode — see
        /// RaiseSideloadGuidanceClosed().
        /// </summary>
        private void ShowSideloadGuidance()
        {
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(
                new Action(() => SideloadGuidanceWindow.Show(this)));
        }

        /// <summary>
        /// Abort the currently running flash operation (or batch queue).
        /// </summary>
        public void AbortFlash()
        {
            if (!IsFlashing && !_payloadSessionActive && !_romInstallWaitingRecovery &&
                !_standaloneUpdatePending && _batchCts == null)
            {
                Log("[Flash] Nothing is running — ABORT does nothing.");
                ShowToast("Info", "Nothing to abort", "No flash or install is running.");
                return;
            }
            _flashService.Cancel();
            _batchCts?.Cancel();
            // End the stage-1 wait too: an abort during the reboot-to-recovery
            // stretch means the user no longer wants the automatic stage 2.
            if (_romInstallWaitingRecovery)
            {
                SetRomInstallWaitingRecovery(false);
                SetPayloadStage(0);
                Log("[Flash] Stage-2 install wait ended by user.");
            }
            // Cancel any in-flight CLI-side operation (twrp install/backup,
            // dd backup, rescue erase) and give future calls a fresh source.
            _cts?.Cancel();
            _cts = new CancellationTokenSource();
            if (_payloadSessionActive)
            {
                EndPayloadSession();
                UpdateProgress(0, "Install session ended");
                Log("[Flash] ROM install session ended by user.");
                ShowToast("Info", "Session ended",
                    "The install session was closed. The device may still be mid-install.");
            }
            if (_standaloneUpdatePending)
            {
                _showInstallCompleteResult = false;
                SetStandaloneUpdatePending(false, false);
                UpdateProgress(0, "Install check ended");
                Log("[Flash] Update boot/slot verification ended by user.");
                ShowToast("Info", "Verification ended",
                    "The app stopped waiting for the phone. The phone may still be finishing the update.");
            }
            Log("[Flash] Abort requested.");
        }

        /// <summary>
        /// Apply an update package via ADB sideload (device must be in sideload mode).
        /// </summary>
        /// <summary>
        /// Apply an update package via ADB sideload, handling mode transitions
        /// automatically:
        /// - already in sideload → flash directly;
        /// - in recovery → reboot into sideload, then flash;
        /// - in system (allowRebootChain) → reboot to recovery, then sideload, then flash.
        /// This covers the GAPPS / Magisk / kernel-zip workflow without any
        /// manual navigation on the device.
        /// </summary>
        public async Task<bool> SideloadUpdateAsync(string filePath, bool allowRebootChain = true)
        {
            // A new sideload owns the device from here — any leftover
            // slot-waiter from the previous payload install must not wake up
            // mid-transfer and reboot the phone (that killed a GApps sideload
            // at 47% on 08 Dec).
            CancelSlotWait("new sideload started");
            if (IsFlashing)
            {
                // Two detection paths can both see the phone reach sideload
                // within the same second — the first starts the transfer, this
                // second call is a no-op. Say so, instead of a scary refusal.
                Log("[Sideload] A sideload transfer is already running — this second detection is ignored. " +
                    "If the phone sits in sideload with NO transfer moving for over a minute, " +
                    "press ABORT, then INSTALL ROM again.");
                return false;
            }

            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            {
                Log($"[ERROR] Update package not found: {filePath}");
                return false;
            }

            // Safety net for recovery INSTALLER zips: pull the current stock
            // recovery to the PC before anything can replace it. Works in
            // recovery (dd) and fastboot (fetch); other modes skip with a
            // logged warning.
            var installerZip = System.IO.Path.GetFileName(filePath).ToLowerInvariant();
            var isRecoveryInstallerZip =
                System.IO.Path.GetExtension(filePath).Equals(".zip", StringComparison.OrdinalIgnoreCase) &&
                (installerZip.Contains("orangefox") || installerZip.Contains("twrp-installer"));
            if (isRecoveryInstallerZip)
            {
                var backedUp = await BackupStockRecoveryAutoAsync(CurrentDeviceSerial);
                if (!backedUp)
                    Log("[Backup] Proceeding without a stock recovery backup — keep this in mind if the new recovery fails to load.");
            }

            // Standalone ROM update (payload.bin ZIP on ADDITIONAL FILES):
            // snapshot the pre-install build/slot while the phone still answers
            // adb, and make the session report name this package. The boot chain
            // is not touched on this route; data stays.
            var zipHasPayload = false;
            var standaloneRomUpdate = !_payloadSessionActive && !isRecoveryInstallerZip &&
                _romValidator.TryCheckUpdatePackage(filePath, out _, out zipHasPayload) && zipHasPayload;
            if (standaloneRomUpdate)
            {
                _preFlashFingerprint = await GetDeviceFingerprintAsync(CurrentDeviceSerial);
                if (string.IsNullOrWhiteSpace(_preFlashFingerprint))
                    _preFlashFingerprint = _lastConnectedDetails?.Fingerprint;
                _preFlashSlot = await GetDeviceSlotAsync(CurrentDeviceSerial);
                if (string.IsNullOrWhiteSpace(_preFlashSlot))
                {
                    var knownSlot = NormalizeSlot(_currentActiveSlot);
                    if (knownSlot != null) _preFlashSlot = "_" + knownSlot;
                }
                _lastFlashFingerprint = null;
                _sessionRomFile = filePath;
                _sessionUpdatePackage = filePath;
                _sessionFlashType = "Dirty update (sideload, data kept)";
                _sessionPartitions.Clear();
                _sessionBackups.Clear();
                BeginFlashJournal("Update " + Path.GetFileName(filePath));
                Journal("Update package: " + Path.GetFileName(filePath) +
                    " — dirty sideload, no wipe, boot chain untouched.");
                Log("[Plan] Standalone ROM update — pre-install build and slot recorded; no wipe and no boot-chain write.");
            }

            // Lock the action before changing device mode so another flash/reboot
            // cannot start during the recovery → sideload transition.
            IsFlashing = true;
            StartFlashStopwatch();
            try
            {
                var ready = await EnsureSideloadModeAsync(allowRebootChain, isRecoveryInstallerZip);
                if (!ready)
                {
                    var reason = string.IsNullOrWhiteSpace(_lastSideloadEntryError)
                        ? "The phone did not enter sideload mode. Check the LOGS tab."
                        : _lastSideloadEntryError;
                    RomStepText = "STEP 4: sideload did not start — " + reason;
                    AdditionalStepText = "Sideload did not start — " + reason;
                    _lastFlashSummary = "Sideload did NOT start — see the LOGS tab.";
                    Journal("FAILED — sideload did not start: " + reason);
                    Log("[ERROR] Sideload did not start: " + reason);
                    ShowToast("Error", "Sideload did not start", reason);
                    return false;
                }

                AdditionalStepText = string.Empty;
                Log($"[Sideload] Applying {Path.GetFileName(filePath)}...");
                // Every sideload shows the transfer ramp — standalone flows
                // used to leave the bar frozen (the ramp was payload-only).
                StartSideloadRamp(filePath);
                if (!_payloadSessionActive || _payloadStage != 2)
                    SetFlashPhase("Done", "Active", "Pending", "Pending", "WRITE");
                var result = await _flashService.SideloadAsync(
                    CurrentDeviceSerial, filePath, _cts?.Token ?? CancellationToken.None,
                    // The transfer's real percentage drives the bar even when no
                    // payload session is open (standalone zips), where the
                    // progress remap in OnFlashProgress does not run.
                    pct => _sideloadRampStreamedPct = pct);
                StopSideloadRamp();
                Log(result.Success ? $"[✓] {result.Message}" : $"[ERROR] {result.Message}");
                if (!result.Success && !string.IsNullOrWhiteSpace(result.TechnicalDetails))
                    Log($"    {result.TechnicalDetails}");
                if (!result.Success)
                {
                    // A failed transfer used to reach the log only; the banner
                    // kept saying "Installing …".
                    var failText = FailureDetail(result.Message, result.TechnicalDetails);
                    RomStepText = "STEP 4: sideload failed — " + failText + " Nothing else will be applied.";
                    AdditionalStepText = "Sideload failed — " + failText;
                    _lastFlashSummary = "Sideload failed — " + failText;
                    ShowToast("Error", "Sideload failed", failText);
                }
                // Remember the outcome of a stage-1 attempt: the adb link can
                // drop right as the package finishes (the device reboots),
                // which adb reports as an error even on success.
                _sideloadAttemptFailed = !result.Success && _payloadSessionActive && _payloadStage == 1;
                if (_sideloadAttemptFailed)
                {
                    // Say the honest thing up front: "connection reset" here
                    // is usually the device dropping the link AS IT REBOOTS
                    // with the package applied — not a failed install. The
                    // monitor confirms the real outcome (fingerprint/slot)
                    // as soon as the phone comes back.
                    Log("[Plan] The adb link dropped mid-transfer — this often happens as the device reboots " +
                        "right after applying the package. Watching for the phone to come back; the real " +
                        "outcome (installed or not) is confirmed automatically.");
                }
                if (result.Success)
                {
                    if (_payloadSessionActive && _payloadStage == 1)
                    {
                        // DELIVERED, not installed. adb has proved only that the
                        // phone took every byte; the recovery applies the package
                        // and switches the slot afterwards, and says so only on
                        // its own screen. Two Clover installs were called "ROM
                        // installed" at this point and then bootlooped, so 90%
                        // now states exactly what is known.
                        SetPayloadStage(2);  // overlay headline follows
                        UpdateProgress(90, "PACKAGE DELIVERED — INSTALLER RUNNING");
                        // The installer on the phone owns the next slice.
                        SetFlashPhase("Done", "Done", "Done", "Active", "WRITE");
                        // The ROM tab is done the moment the package is delivered:
                        // add-ons, reboots and completion all live on the
                        // ADDITIONAL FILES tab, so switch there regardless of
                        // the after-flash choice.
                        _additionalFilesSwitched = true;
                        SelectedTabIndex = 1;
                        Log("[Plan] Package delivered (90%) — switching to the ADDITIONAL FILES tab. The phone's " +
                            "installer applies it now; the ROM counts as installed when the system boots.");
                        RefreshButtonStates();
                        RomStepText = "STEP 4: package delivered — 90%. The phone's installer is applying it and switches " +
                            "the slot itself. To flash GAPPS or other zips: add the ZIP on the ADDITIONAL FILES tab, then press " +
                            "APPLY UPDATE.ZIP (SIDELOAD). The install reaches 100% only when the system boots.";
                        AdditionalStepText = "Package delivered (90%) — the installer runs on the phone. Flash zips via " +
                            "APPLY UPDATE.ZIP (SIDELOAD); the session completes when the system boots.";
                        ShowToast("Success", "Package delivered",
                            "The phone is applying it now. The install completes when the system boots.");
                        // Queued on the dispatcher like every other dialog: the
                        // flash flag is still set, so a direct Show would block
                        // ABORT and could cross threads.
                        var deliveredOwner = System.Windows.Application.Current?.MainWindow;
                        _ = deliveredOwner?.Dispatcher.InvokeAsync(() => Dialogs.ConfirmDialog.Show(
                            deliveredOwner,
                            "PACKAGE DELIVERED",
                            "The package is on the phone. Its installer is applying it now and switches the slot\n" +
                            "itself — the app reports the install as done only when the system is up.\n\n" +
                            "Before the first boot you can:\n" +
                            "•  flash add-on zips (GAPPS etc.) now on the ADDITIONAL FILES tab by rebooting to recovery on the device.\n" +
                            "•  or REBOOT TO SYSTEM for the first boot.",
                            "OK", null, danger: false));

                        // The installer finishes on the phone and can leave it in
                        // the bootloader; without this the session sat at 90%
                        // waiting for a system that was never going to boot itself.
                        _ = EnsurePayloadSlotActiveAsync();
                    }
                    else if (_payloadSessionActive && _payloadStage == 2)
                    {
                        // An add-on zip (GAPPS etc.) is applied: exactly 95%.
                        SetPayloadStage(3);  // overlay headline follows
                        UpdateProgress(95, "GAPPS applied — 95%");
                        RomStepText = "STEP 4: Add-on package applied — 95%. The device is rebooting. " +
                            "The install completes at 100% as soon as the system is up.";
                        AdditionalStepText = "Add-on applied (95%) — the session completes when the system boots.";
                        ShowToast("Success", "Package applied",
                            "The add-on zip is applied. The install completes when the system boots.");
                    }
                    else
                    {
                        // A session that never recorded the stage-1 mark (older
                        // build, interrupted resume) still has to complete on
                        // boot: mark the ROM as delivered instead of stranding the
                        // bar at 90%.
                        if (_payloadSessionActive && _payloadStage == 0)
                            SetPayloadStage(2);  // overlay headline follows
                        // Settle the bar: the ramp stops holding "SIDELOADING…"
                        // and the phase chips show the transfer completed.
                        // adb only proves DELIVERY; the phone's installer and
                        // boot decide "applied"/"installed".
                        UpdateProgress(90, "PACKAGE DELIVERED — INSTALLER RUNNING");
                        SetFlashPhase("Done", "Done", "Done", "Active", "WRITE");
                        // Standalone sideload: a recovery installer zip lands
                        // in the NEW recovery; TWRP/OrangeFox stay in their
                        // menu after a sideload instead of rebooting.
                        var customRecoveryRunning = !string.IsNullOrEmpty(RecoveryProbeKind) &&
                            RecoveryProbeKind != "Stock recovery" && RecoveryProbeKind != "Unknown";
                        if (AdditionalZipIsRecoveryInstaller)
                        {
                            var installedRecovery = Utilities.AdditionalFileRules.RecoveryInstallerDisplayName(filePath);
                            AdditionalStepText = "Recovery installer delivered — use REBOOT TO RECOVERY to boot into the custom recovery.";
                            RomStepText = "STEP 4: Recovery installer delivered — press REBOOT TO RECOVERY; the device boots into the freshly installed custom recovery.";
                            ShowToast("Success", "Recovery installer delivered",
                                "The installer zip was delivered — REBOOT TO RECOVERY enters the new recovery.");

                            // Prompt the reboot right here: the sideload left the
                            // device in its recovery menu, so one confirmation
                            // finishes the whole install.
                            var rebootNow = await System.Windows.Application.Current?.Dispatcher.InvokeAsync(() =>
                                Dialogs.ConfirmDialog.Show(
                                    System.Windows.Application.Current?.MainWindow,
                                    "REBOOT TO RECOVERY?",
                                    "!!" + installedRecovery + " installer was applied.\n\n" +
                                    "The custom recovery is now installed on the device.\n" +
                                    "Reboot into it now?",
                                    "REBOOT TO RECOVERY", "STAY HERE", danger: false));
                            if (rebootNow)
                            {
                                Log("[Recovery] Rebooting into the freshly installed recovery...");
                                UpdateProgress(96, "REBOOTING TO RECOVERY…");
                                if (await RebootToRecoveryWithAuthRetryAsync())
                                {
                                    UpdateProgress(100, "CUSTOM RECOVERY INSTALLED");
                                    SetFlashPhase("Done", "Done", "Done", "Done", "WRITE", indeterminate: false);
                                    Log("[✓] The device is booting into " + installedRecovery + ". The recovery probe will identify it on arrival.");
                                    ShowToast("Success", "Rebooting to recovery",
                                        "The device boots into the freshly installed " + installedRecovery + ".");
                                }
                                else
                                {
                                    Log("[Recovery] The reboot did not complete — REBOOT TO RECOVERY is still available on the ADDITIONAL FILES tab.");
                                }
                            }
                            else
                            {
                                Log("[Recovery] Staying in the current recovery menu — use REBOOT TO RECOVERY when ready.");
                            }
                        }
                        else if (standaloneRomUpdate)
                        {
                            // Standalone ROM update: wait for the phone to boot,
                            // check the active slot, read the new build back and
                            // save the report before showing 100%.
                            _installCompletedAfterBoot = false;
                            _bootWithoutAdbPolls = 0;
                            SetStandaloneUpdatePending(true, true);
                            _lastFlashSummary = "Update delivered — waiting for the phone to boot";
                            AdditionalStepText = "Package delivered (90%) — the installer is applying it. Keep the cable " +
                                "connected; the app confirms the active slot, boot and ROM build at 100%.";
                            RomStepText = "STEP 4: update package delivered — the installer is applying it and switching " +
                                "the slot. The app reports INSTALL COMPLETE after the phone boots and the build reads back.";
                            ShowToast("Info", "Package delivered",
                                "The phone is applying the update now. The app confirms the boot, slot and build when it comes back.");
                            Journal("Package delivered (90%) — installer applying; waiting for boot, slot and build confirmation.");
                            RefreshButtonStates();
                        }
                        else
                        {
                            if (customRecoveryRunning)
                            {
                                AdditionalStepText = "ZIP delivered — TWRP/OrangeFox stays in its menu. Flash more zips (INSTALL RECOVERY ZIP / twrp install), or press FINISH & REBOOT when done.";
                                RomStepText = "STEP 4: ZIP delivered. The custom recovery does not reboot on its own — flash more add-ons or press FINISH & REBOOT.";
                                ShowToast("Success", "ZIP delivered",
                                    "The custom recovery stays in its menu — flash more zips or press FINISH & REBOOT.");
                            }
                            else
                            {
                                AdditionalStepText = "Package delivered — the device reboots itself after sideload. " +
                                    "Leave it plugged in; the first boot after an install can take several minutes.";
                                RomStepText = "STEP 4: Package delivered — the device is rebooting on its own. " +
                                    "The ADDITIONAL FILES recovery actions re-enable only if the device returns to recovery.";
                                ShowToast("Success", "Package delivered", "The device is rebooting itself — wait for the first boot.");
                            }
                        }
                    }
                }

                return result.Success;
            }
            finally
            {
                StopSideloadRamp();
                IsFlashing = false;
                StopFlashStopwatch();
            }
        }

        /// <summary>
        /// Drive the device into sideload mode from wherever it currently is.
        /// Returns false (with guidance logged) when the transition is not possible.
        /// </summary>
        private static string FailureDetail(string message, string technical)
        {
            var text = (message ?? string.Empty).Trim();
            var detail = (technical ?? string.Empty).Trim();
            if (detail.Length == 0) return text;
            if (text.IndexOf(detail, StringComparison.OrdinalIgnoreCase) >= 0) return text;
            return text.Length == 0 ? detail : text + " (" + detail + ")";
        }

        private void SetSideloadEntryError(string message, string technical = null)
        {
            _lastSideloadEntryError = FailureDetail(message, technical);
        }

        /// <summary>
        /// Fresh mode check after a wait or a failed reboot: the phone may have
        /// entered sideload while the app was still waiting for recovery, so
        /// sending `adb reboot sideload` again closes the link (error: closed).
        /// </summary>
        private async Task<bool> IsPhoneInSideloadNowAsync(string why)
        {
            try
            {
                var fresh = await _flashService.DetectModeAsync(
                    CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);
                if (Utilities.DeviceStateRules.IsSideloadMode(fresh))
                {
                    Log("[Sideload] " + why + " — the phone is already in sideload mode; starting the transfer without another reboot.");
                    return true;
                }
            }
            catch { /* fall through to the caller's failure path */ }
            return false;
        }

        private async Task<bool> EnsureSideloadModeAsync(bool allowRebootChain, bool guided = false)
        {
            _lastSideloadEntryError = null;
            // The monitor cache can lag the real device by seconds (it polls on
            // a timer) — right after "Device reached Sideload mode" the cache
            // may still say recovery/fastboot and refuse a valid install. Ask
            // the device fresh, then fall back to the cached value.
            DeviceMode mode;
            try
            {
                var fresh = await _flashService.DetectModeAsync(
                    CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);
                mode = MapDetectedMode(fresh);
                if (mode == DeviceMode.Disconnected)
                    mode = _currentPhoneMode;
            }
            catch
            {
                mode = _currentPhoneMode;
            }

            if (mode == DeviceMode.Sideload)
                return true;

            if (mode == DeviceMode.AdbRecovery ||
                (mode == DeviceMode.AdbSystem && allowRebootChain))
            {
                if (mode == DeviceMode.AdbSystem)
                {
                    Log("[Sideload] Device is booted into the ROM — rebooting to recovery first...");
                    var rec = await _flashService.RebootViaAdbAsync(
                        CurrentDeviceSerial, "recovery", _cts?.Token ?? CancellationToken.None);
                    if (!rec.Success)
                    {
                        if (await IsPhoneInSideloadNowAsync("adb reboot recovery did not answer")) return true;
                        var recDetail = FailureDetail(rec.Message, rec.TechnicalDetails);
                        Log($"[ERROR] Reboot to recovery failed: {recDetail}");
                        SetSideloadEntryError("Could not reboot to recovery: " + recDetail);
                        return false;
                    }
                    if (!await WaitForSideloadChainModeAsync(DeviceMode.AdbRecovery)) return false;
                }

                // The wait above accepts a phone that went straight to sideload.
                // Re-check the real mode before deciding to send another reboot.
                if (await IsPhoneInSideloadNowAsync("Recovery is ready")) return true;

                if (guided)
                {
                    // Recovery-installer zips (OrangeFox/TWRP): the package is
                    // applied through the recovery menu itself — the user taps
                    // Apply update → Apply update via ADB, the phone enters
                    // sideload-wait on its own, and the transfer starts here.
                    return await WaitForGuidedSideloadAsync();
                }

                Log("[Sideload] Rebooting recovery into sideload mode...");
                var res = await _flashService.RebootViaAdbAsync(
                    CurrentDeviceSerial, "sideload", _cts?.Token ?? CancellationToken.None);
                if (!res.Success)
                {
                    // error: closed on this command usually means the phone was
                    // ALREADY in sideload when adb closed the link. Trust the
                    // fresh mode check instead of failing the operation.
                    if (await IsPhoneInSideloadNowAsync("adb reboot sideload did not answer")) return true;
                    var resDetail = FailureDetail(res.Message, res.TechnicalDetails);
                    Log($"[ERROR] Entering sideload failed: {resDetail}");
                    SetSideloadEntryError("Could not enter sideload mode: " + resDetail);
                    return false;
                }
                return await WaitForSideloadChainModeAsync(DeviceMode.Sideload);
            }

            if (IsFastbootMode && allowRebootChain)
            {
                if (IsRecoveryImg(_recoveryFilePath))
                {
                    Log("[Sideload] Device is in fastboot and a recovery .img is selected — booting it temporarily first...");
                    var boot = await _flashService.BootRecoveryImageAsync(
                        CurrentDeviceSerial, _recoveryFilePath, _cts?.Token ?? CancellationToken.None);
                    if (!boot.Success)
                    {
                        var bootDetail = FailureDetail(boot.Message, boot.TechnicalDetails);
                        Log($"[ERROR] Booting recovery failed: {bootDetail}");
                        SetSideloadEntryError("Could not boot the recovery image: " + bootDetail);
                        return false;
                    }
                }
                else
                {
                    Log("[Sideload] Device is in fastboot — requesting reboot to recovery...");
                    var reboot = await _flashService.RebootAsync(
                        CurrentDeviceSerial, "recovery", _cts?.Token ?? CancellationToken.None);
                    if (!reboot.Success)
                    {
                        var rebootDetail = FailureDetail(reboot.Message, reboot.TechnicalDetails);
                        Log($"[ERROR] Reboot to recovery failed: {rebootDetail}");
                        SetSideloadEntryError("Could not reboot to recovery: " + rebootDetail);
                        return false;
                    }
                }

                if (!await WaitForSideloadChainModeAsync(DeviceMode.AdbRecovery)) return false;
                if (await IsPhoneInSideloadNowAsync("Recovery is ready")) return true;
                if (guided)
                    return await WaitForGuidedSideloadAsync();
                Log("[Sideload] Recovery detected — requesting sideload mode...");
                var enter = await _flashService.RebootViaAdbAsync(
                    CurrentDeviceSerial, "sideload", _cts?.Token ?? CancellationToken.None);
                if (!enter.Success)
                {
                    if (await IsPhoneInSideloadNowAsync("adb reboot sideload did not answer")) return true;
                    var enterDetail = FailureDetail(enter.Message, enter.TechnicalDetails);
                    Log($"[ERROR] Entering sideload failed: {enterDetail}");
                    SetSideloadEntryError("Could not enter sideload mode: " + enterDetail);
                    return false;
                }
                return await WaitForSideloadChainModeAsync(DeviceMode.Sideload);
            }

            var modeError = "The phone is in " + mode + ", not in sideload or recovery. " +
                "Boot recovery, open 'Apply update from ADB', and retry.";
            Log("[ERROR] " + modeError);
            SetSideloadEntryError(modeError);
            return false;
        }

        /// <summary>
        /// Poll the device mode until it reaches the expected state (the reboot
        /// takes a few seconds). Times out after ~40 seconds.
        /// </summary>
        /// <summary>
        /// Guided sideload for recovery-installer zips: show the phone-side
        /// steps (Apply update → Apply update via ADB), then poll until the
        /// phone enters sideload-wait on its own — the transfer starts
        /// automatically. Cancels via the dialog's button or AbortToken;
        /// times out after 4 minutes with an honest log.
        /// </summary>
        private async Task<bool> WaitForGuidedSideloadAsync()
        {
            Log("[Sideload] On the phone: 'Apply update' → 'Apply update via ADB'. Waiting for the phone...");
            // Show the wait on the progress panel too — a frozen bar while the
            // user navigates the phone reads as a hung app.
            UpdateProgress(2, "WAITING FOR PHONE — tap 'Apply update via ADB'…");
            SetFlashPhase("Active", "Pending", "Pending", "Pending", "WRITE");
            var app = System.Windows.Application.Current;
            Dialogs.SideloadGuideDialog dlg = null;
            if (app != null)
                dlg = await app.Dispatcher.InvokeAsync(() =>
                    Dialogs.SideloadGuideDialog.Show(app.MainWindow));
            try
            {
                bool unauthorizedHintShown = false;
                // SetStatus touches WPF objects — always marshal to the UI
                // thread. Calling it directly from this background continuation
                // throws and silently kills the whole wait.
                System.Action<string> status = text =>
                {
                    if (dlg == null) return;
                    if (app != null) app.Dispatcher.InvokeAsync(() => dlg.SetStatus(text));
                    else dlg.SetStatus(text);
                };
                var deadline = DateTime.UtcNow.AddMinutes(4);
                var lastWaitLog = DateTime.UtcNow;
                while (DateTime.UtcNow < deadline)
                {
                    if (dlg != null && dlg.Cancelled)
                    {
                        Log("[Sideload] Guided sideload cancelled — nothing was written; the phone stays in recovery.");
                        return false;
                    }
                    if (_cts?.Token.IsCancellationRequested == true)
                    {
                        Log("[Sideload] Operation aborted — nothing was written; the phone stays in recovery.");
                        return false;
                    }

                    await Task.Delay(1500);
                    string detected;
                    try
                    {
                        detected = await _flashService.DetectModeAsync(
                            CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);
                    }
                    catch (OperationCanceledException)
                    {
                        Log("[Sideload] Wait cancelled — nothing was written.");
                        return false;
                    }
                    catch
                    {
                        // Transient adb hiccups (mode transitions restart the
                        // daemon) — keep polling, but say so in the log.
                        if ((DateTime.UtcNow - lastWaitLog).TotalSeconds >= 30)
                        {
                            lastWaitLog = DateTime.UtcNow;
                            Log("[Sideload] Still waiting — adb is not answering right now; keep the cable connected.");
                        }
                        continue;
                    }

                    if (detected == "Unauthorized")
                    {
                        if (!unauthorizedHintShown)
                        {
                            unauthorizedHintShown = true;
                            Log("[Sideload] Device is connected but not authorized — accept the USB debugging prompt on the device screen.");
                        }
                        status("Accept the USB debugging prompt on the phone");
                        continue;
                    }

                    if (MapDetectedMode(detected) == DeviceMode.Sideload)
                    {
                        Log("[Sideload] Phone is waiting for the transfer — sideloading automatically...");
                        status("Phone is ready — starting the transfer...");
                        await Task.Delay(600);   // let the user see the status flip
                        return true;
                    }

                    var left = (int)Math.Ceiling((deadline - DateTime.UtcNow).TotalSeconds);
                    status("Waiting for the phone — tap 'Apply update via ADB' on it (" + left + "s)");
                    if ((DateTime.UtcNow - lastWaitLog).TotalSeconds >= 30)
                    {
                        lastWaitLog = DateTime.UtcNow;
                        Log("[Sideload] Still waiting for the phone to enter sideload (" + left + "s left)...");
                    }
                }
                Log("[ERROR] The phone did not enter sideload mode within 4 minutes. " +
                    "Nothing was written; the phone stays in recovery — retry when ready.");
                return false;
            }
            finally
            {
                if (app != null && dlg != null)
                    await app.Dispatcher.InvokeAsync(() => dlg.Close());
            }
        }

        /// <summary>True when the phone has finished booting into its system
        /// (sys.boot_completed=1) — used before declaring a recovery
        /// unreachable, so a mid-transition adbd does not trigger it.</summary>
        private async Task<bool> IsSystemFullyBootedAsync()
        {
            try
            {
                var adb = ToolPathResolver.GetToolPath("adb");
                var output = await GetToolTextAsync(adb,
                    "-s \"" + CurrentDeviceSerial + "\" shell getprop sys.boot_completed",
                    TimeSpan.FromSeconds(10), AbortToken);
                return (output ?? string.Empty).Trim().Contains("1");
            }
            catch { return false; }
        }

        // PowerShell needs about a second just to start, so the media-device
        // probe must not run on every poll: a six-minute wait would keep a
        // process running the whole time. One probe per 15 s is enough for a
        // boot, and a probe that is still running answers with its own last
        // result instead of starting a second one.
        private static readonly TimeSpan MediaProbeMinInterval = TimeSpan.FromSeconds(15);
        private DateTime _lastMediaProbeUtc = DateTime.MinValue;
        private bool _lastMediaProbeResult;
        private bool _mediaProbeRunning;

        /// <summary>True when the phone left adb and fastboot but Windows still
        /// lists it as a media device (MTP). Only a booted Android exposes MTP,
        /// so this is the boot signal left when USB debugging is off.</summary>
        private async Task<bool> IsPhoneUpWithoutAdbAsync()
        {
            if (_mediaProbeRunning) return _lastMediaProbeResult;
            if (DateTime.UtcNow - _lastMediaProbeUtc < MediaProbeMinInterval)
                return _lastMediaProbeResult;
            _mediaProbeRunning = true;
            try
            {
                _lastMediaProbeResult = await _flashService.IsPhoneUpAsMediaDeviceAsync(
                    CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);
                return _lastMediaProbeResult;
            }
            catch
            {
                // A probe that could not run proves nothing: drop a stale "true"
                // so the next poll asks again instead of completing on old news.
                _lastMediaProbeResult = false;
                return false;
            }
            finally
            {
                _lastMediaProbeUtc = DateTime.UtcNow;
                _mediaProbeRunning = false;
            }
        }

        /// <summary>
        /// End a payload install at 100% when the phone booted with USB debugging
        /// off. The ROM cannot be read back (no adb), so the log says exactly
        /// what was seen and what could not be checked.
        /// </summary>
        private void CompleteInstallAfterBootWithoutAdb()
        {
            if (_installCompletedAfterBoot) return;
            _installCompletedAfterBoot = true;
            Log("[Plan] The phone booted: it answers neither adb nor fastboot, and Windows lists it as a media " +
                "device (MTP) — the USB mode only a booted Android exposes. A fresh install has USB debugging " +
                "off, so the ROM name cannot be read back; the install completes at 100% on the boot signal alone.");
            _showInstallCompleteResult = true;
            UpdateProgress(100, "System is up — install complete");
            RomStepText = "STEP 4: Install complete — the phone booted the new system. USB debugging is off, so the " +
                "app could not read the ROM name; turn it on to let the app check the ROM next time.";
            AdditionalStepText = "Install complete (100%) — the phone is up. USB debugging is off, so the ROM check is skipped.";
            Journal("System booted — install complete (100%, USB debugging off).");
            ShowToast("Success", "Install complete",
                "The ROM is installed and the phone booted. Turn on USB debugging to let the app verify the ROM.");
            EndPayloadSession();
            RefreshButtonStates();
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                Dialogs.ConfirmDialog.Show(
                    System.Windows.Application.Current?.MainWindow,
                    "INSTALL COMPLETE",
                    "The ROM is installed and the phone booted.\n\n" +
                    "USB debugging is off, so the app could not read the ROM build number. Turn it on " +
                    "(Settings \u2192 About phone \u2192 tap Build number 7 times \u2192 Developer options \u2192 " +
                    "USB debugging) and the app checks the ROM when the phone connects again.",
                    "OK", null, danger: false)));
        }

        /// <summary>
        /// End a payload install at 100% when the phone booted into its system and
        /// adb answers. USB debugging is ON in this case, so the ROM is read back
        /// and named — the text must not say it is off.
        /// </summary>
        private async Task CompleteInstallAfterBootWithAdbAsync()
        {
            if (_installCompletedAfterBoot || (!_payloadSessionActive && !_standaloneUpdatePending)) return;
            _installCompletedAfterBoot = true;

            var serial = CurrentDeviceSerial;
            var fingerprint = await GetDeviceFingerprintAsync(serial);
            var romIdentity = await GetDeviceRomIdentityAsync(serial);
            var finalSlot = await GetDeviceSlotAsync(serial);
            var romName = string.IsNullOrWhiteSpace(romIdentity)
                ? "no ROM name (the props do not name one)"
                : "'" + romIdentity.Trim() + "'";
            var fingerprintText = string.IsNullOrWhiteSpace(fingerprint)
                ? "no build fingerprint answered"
                : "build fingerprint " + fingerprint.Trim();
            var slotText = string.IsNullOrWhiteSpace(finalSlot)
                ? "active slot did not answer"
                : "active slot " + finalSlot.Trim();

            Log("[Plan] The phone booted its system and adb answers, so USB debugging is ON. The ROM reads back as " +
                romName + " — " + fingerprintText + ", " + slotText + ".");
            if (_standaloneRomUpdate)
            {
                var slotNote = Utilities.DeviceStateRules.SlotTransitionNote(_preFlashSlot, finalSlot);
                if (!string.IsNullOrWhiteSpace(slotNote))
                {
                    if (slotNote.StartsWith("Active slot is still", StringComparison.OrdinalIgnoreCase))
                        Log("[WARNING] [Slot] " + slotNote);
                    else
                        Log("[Slot] ✓ " + slotNote);
                }
            }

            if (!string.IsNullOrWhiteSpace(fingerprint))
                _lastFlashFingerprint = fingerprint.Trim();
            var finalSlotNorm = NormalizeSlot(finalSlot);
            if (finalSlotNorm != null) _currentActiveSlot = finalSlotNorm;
            _showInstallCompleteResult = true;
            SaveSessionReport();
            UpdateProgress(100, "System is up — install complete");
            RomStepText = "STEP 4: Install complete — the system booted and adb answered. The ROM reports " +
                romName + ".";
            AdditionalStepText = "Install complete (100%) — the phone is up and the ROM reads back as " +
                romName + (string.IsNullOrWhiteSpace(finalSlot) ? "." : ", active slot " + finalSlot.Trim() + ".");
            Journal("System booted — install complete (100%, ROM read back over adb).");
            ShowToast("Success", "Install complete",
                "The ROM is installed and the system is up (" + fingerprintText + ").");
            EndPayloadSession();
            RefreshButtonStates();
            System.Windows.Application.Current?.Dispatcher.BeginInvoke(new Action(() =>
                Dialogs.ConfirmDialog.Show(
                    System.Windows.Application.Current?.MainWindow,
                    "INSTALL COMPLETE",
                    "The ROM is installed and the system booted successfully.\n\n" +
                    "The ROM reports: " + romName +
                    (string.IsNullOrWhiteSpace(fingerprint) ? string.Empty : "\nBuild fingerprint: " + fingerprint.Trim()) +
                    (string.IsNullOrWhiteSpace(finalSlot) ? string.Empty : "\nActive slot: " + finalSlot.Trim()),
                    "OK", null, danger: false)));
        }

        private async Task<bool> WaitForSideloadChainModeAsync(DeviceMode expected, int iterations = 60)
        {
            bool unauthorizedHintShown = false;
            bool sawUnauthorized = false;
            var lastProgressLog = DateTime.UtcNow;
            var lastDetected = "no device";
            var sawReboot = false;
            var systemAfterReboot = 0;
            for (int i = 0; i < iterations; i++)
            {
                await Task.Delay(1500);
                var detected = await _flashService.DetectModeAsync(
                    CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);
                if (!string.IsNullOrWhiteSpace(detected)) lastDetected = detected;

                // Recovery adb needs an RSA authorization prompt on the device
                // screen — that state must not read as "disconnected", or the
                // user never learns the device is fine and just needs a tap.
                if (detected == "Unauthorized")
                {
                    sawUnauthorized = true;
                    if (!unauthorizedHintShown)
                    {
                        unauthorizedHintShown = true;
                        Log("[Sideload] Device is connected but not authorized — accept the USB debugging prompt on the device screen to continue.");
                        Log("[Sideload] If no prompt appears: LEAVE 'Apply from ADB' (back one screen) and enter it again. " +
                            "Re-entering kicks the recovery's adb into sideload mode, which needs no authorization — " +
                            "the transfer then starts on its own.");
                        // Show the instruction on screen, not only in the log.
                        AdditionalStepText = Utilities.DeviceStateRules.SideloadUnauthorizedStepText;
                        RomStepText = "STEP 4: " + Utilities.DeviceStateRules.SideloadUnauthorizedStepText;
                        UpdateProgress(2, "WAITING FOR PHONE — accept the USB debugging prompt…");
                        ShowToast("Info", "Authorize USB debugging",
                            Utilities.DeviceStateRules.SideloadUnauthorizedGuidance);
                    }
                    if ((DateTime.UtcNow - lastProgressLog).TotalSeconds >= 30)
                    {
                        lastProgressLog = DateTime.UtcNow;
                        Log("[Sideload] Still waiting for authorization (accept the prompt on the phone). " +
                            "No prompt? Leave 'Apply from ADB' and re-enter it.");
                    }
                    continue;
                }

                var mapped = MapDetectedMode(detected);

                // A ROM whose recovery has no adb boots straight back into the
                // system after 'adb reboot recovery'. Detect that instead of
                // polling for 90 seconds: the sideload can never start.
                // The counter is CONSECUTIVE (reset on any other mode) and the
                // verdict waits for sys.boot_completed=1, so a lingering adbd
                // during a slow recovery transition cannot abort a good run.
                if (mapped == DeviceMode.Disconnected)
                    sawReboot = true;
                var backInSystem = expected == DeviceMode.AdbRecovery && sawReboot && mapped == DeviceMode.AdbSystem;
                if (backInSystem)
                {
                    systemAfterReboot++;
                    if (systemAfterReboot >= 4 && await IsSystemFullyBootedAsync())
                    {
                        var noRecoveryMessage = "The phone rebooted back into the ROM instead of recovery — this build has no " +
                            "adb-capable recovery, so a sideload cannot start. Boot or flash a custom recovery " +
                            "(TWRP/OrangeFox), then retry. Nothing was written.";
                        Log("[ERROR] " + noRecoveryMessage);
                        _lastSideloadEntryError = noRecoveryMessage;
                        return false;
                    }
                }
                else
                {
                    systemAfterReboot = 0;
                }

                if (mapped == expected)
                {
                    Log($"[Sideload] Device reached {expected} mode.");
                    return true;
                }
                // The user may have gone straight through the recovery menu to
                // 'Apply update via ADB' — the phone then reports sideload
                // while we are still waiting for recovery. Sideloading works
                // from there, so treat it as success instead of timing out.
                if (expected == DeviceMode.AdbRecovery && mapped == DeviceMode.Sideload)
                {
                    Log("[Sideload] Phone already entered sideload mode — applying the package.");
                    return true;
                }
                if ((DateTime.UtcNow - lastProgressLog).TotalSeconds >= 30)
                {
                    lastProgressLog = DateTime.UtcNow;
                    Log("[Sideload] Waiting for the device to reach " + expected + " mode...");
                }
            }
            var timeoutMessage = Utilities.DeviceStateRules.SideloadTimeoutMessage(
                expected.ToString(), lastDetected, sawUnauthorized);
            Log("[ERROR] " + timeoutMessage);
            _lastSideloadEntryError = timeoutMessage;
            return false;
        }

        /// <summary>
        /// Map a FlashService mode string to the ViewModel DeviceMode enum.
        /// </summary>
        private DeviceMode MapDetectedMode(string detected)
        {
            switch (detected)
            {
                case "Fastboot": return DeviceMode.Fastboot;
                case "FastbootD": return DeviceMode.FastbootD;
                case "AdbSystem": return DeviceMode.AdbSystem;
                case "AdbRecovery": return DeviceMode.AdbRecovery;
                case "AdbRecoveryNoShell": return DeviceMode.AdbRecoveryNoShell;
                case "Sideload": return DeviceMode.Sideload;
                case "Unauthorized": return DeviceMode.Unauthorized;
                case "Edl": return DeviceMode.Edl;
                default: return DeviceMode.Disconnected;
            }
        }

        /// <summary>
        /// Two-stage payload ROM install:
        ///   Stage 1 — flash the boot-chain images from the payload over fastboot,
        ///             then reboot to recovery (FlashRomAsync, recovery handoff).
        ///   Stage 2 — wait for the device to reach recovery, then sideload the
        ///             same package so its own installer writes system, vendor
        ///             and product.
        /// </summary>
        public async Task InstallPayloadRomAsync()
        {
            if (IsFlashing)
            {
                Log("[ROM] A flash operation is already in progress.");
                return;
            }

            if (!RomIsPayloadOta || string.IsNullOrWhiteSpace(SelectedFilePath))
            {
                Log("[ROM] This flow is only for payload ROM packages.");
                return;
            }

            Log("[Plan] Two-stage install starting: fastboot boot chain, then recovery install of the package.");

            // Snapshot the current build fingerprint so a dropped sideload
            // link can be resolved automatically after the reboot.
            _preFlashFingerprint = await GetDeviceFingerprintAsync(CurrentDeviceSerial);
            if (string.IsNullOrWhiteSpace(_preFlashFingerprint))
            {
                // Starting from the bootloader: adb cannot read the fingerprint,
                // but the last adb session already did. Without this the
                // post-boot comparison was declared inconclusive before the
                // install had even begun.
                _preFlashFingerprint = _lastConnectedDetails?.Fingerprint;
                if (!string.IsNullOrWhiteSpace(_preFlashFingerprint))
                    Log("[Plan] Pre-install build fingerprint taken from the last adb connection (the phone is in the bootloader now).");
            }
            _preFlashSlot = await GetDeviceSlotAsync(CurrentDeviceSerial);
            if (string.IsNullOrWhiteSpace(_preFlashSlot))
            {
                // Starting from the bootloader: adb getprop is not available, but
                // the bootloader answers the slot question itself. Without it the
                // slot this payload will install to is unknown and the switch
                // that has to be checked afterwards cannot be verified.
                var fbSlot = await _flashService.QueryActiveSlotAsync(
                    CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);
                if (fbSlot == "A" || fbSlot == "B")
                    _preFlashSlot = "_" + fbSlot.ToLowerInvariant();
            }
            Log("[Plan] Pre-install active slot: '" + (_preFlashSlot ?? "?") + "'.");

            // A payload OTA always writes the slot that is INACTIVE right now.
            // Name it, and name the trap: if that slot cannot boot, the bootloader
            // falls back to this one, which by then carries the new boot chain
            // over the previous ROM's system.
            var preSlotName = (_preFlashSlot ?? string.Empty).Trim().TrimStart('_').ToLowerInvariant();
            if (preSlotName == "a" || preSlotName == "b")
            {
                var installSlotName = preSlotName == "a" ? "b" : "a";
                Log("[Plan] This package installs to slot " + installSlotName.ToUpperInvariant() +
                    " — the inactive one. Slot " + preSlotName.ToUpperInvariant() + " keeps the ROM running now.");
                Log("[WARNING] If slot " + installSlotName.ToUpperInvariant() + " cannot boot, the bootloader falls back to slot " +
                    preSlotName.ToUpperInvariant() + ", whose system is the PREVIOUS ROM while its boot chain is this package's — " +
                    "that combination cannot boot either. A logo loop after a 'successful' install is usually this: use " +
                    "'fastboot --set-active=" + preSlotName + "' or reinstall, do not wipe.");
            }

            Log(!string.IsNullOrWhiteSpace(_preFlashFingerprint)
                ? "[Plan] Pre-install build fingerprint: " + _preFlashFingerprint
                : "[Plan] Pre-install build fingerprint unavailable - the post-reboot check will be inconclusive.");

            // Stage 1 writes only vendor_boot and recovery now, so the recovery
            // runs whatever kernel this slot already has. A package built on a
            // different ROM base can hand that recovery vendor modules that do
            // not match the kernel: the recovery never starts and the phone
            // answers only fastboot. Warn BEFORE the wipe, because that is the
            // moment the user expects a fresh start, not a phone with no recovery.
            string packagePostBuild = null;
            try { packagePostBuild = _romValidator.ReadZipFacts(SelectedFilePath)?.PostBuild; }
            catch { /* an unreadable metadata is 'unknown', never a warning */ }

            // Two comparisons, because a custom ROM usually keeps the stock build
            // fingerprint: the base catches a new Android release or OS build,
            // the ROM name catches RR -> Clover on the SAME base.
            var phoneBuildId = await GetDeviceRomIdentityAsync(CurrentDeviceSerial);
            var baseVerdict = DeviceStateRules.RomBaseDiffers(_preFlashFingerprint, packagePostBuild);
            var familyVerdict = DeviceStateRules.RomFamiliesDiffer(phoneBuildId, SelectedFilePath);
            if (baseVerdict == true || familyVerdict == true)
            {
                var phoneBase = DeviceStateRules.FingerprintBase(_preFlashFingerprint) ?? "unknown base";
                var packageBase = DeviceStateRules.FingerprintBase(packagePostBuild) ?? "unknown base";
                var phoneRom = string.IsNullOrWhiteSpace(phoneBuildId) ? "unknown build" : phoneBuildId.Trim();
                var packageRom = Path.GetFileNameWithoutExtension(SelectedFilePath);

                Log("[WARNING] Different ROM from the one on the phone: the phone runs '" + phoneRom + "' (" + phoneBase +
                    "), this package is '" + packageRom + "' (" + packageBase + "). Stage 1 writes only vendor_boot " +
                    "and recovery, so the recovery runs the KERNEL ALREADY ON THE PHONE; if this package's vendor " +
                    "modules do not match that kernel, the recovery will not start and only fastboot will answer. " +
                    "If that happens, flash boot and init_boot from this package over fastboot and boot the recovery " +
                    "again — no data is touched either way.");

                if (ChkWipeDataBeforeFlash)
                {
                    var proceed = Dialogs.ConfirmDialog.Show(
                        System.Windows.Application.Current?.MainWindow,
                        (familyVerdict == true ? "DIFFERENT ROM" : "DIFFERENT ROM BASE") + " — CLEAN FLASH",
                        "The phone runs:\n  " + phoneRom + "\n  " + phoneBase + "\n\n" +
                        "This package is:\n  " + packageRom + "\n  " + packageBase + "\n\n" +
                        "A clean flash now writes only vendor_boot and recovery, so the recovery uses the kernel that " +
                        "is already on the phone. If this package's vendor modules do not match that kernel, the " +
                        "recovery will not start and the phone will answer only fastboot. No data is touched at that " +
                        "point, but the install stops until boot and init_boot are flashed too.\n\n" +
                        "Continue with the clean flash?",
                        "CONTINUE", "CANCEL", danger: true);
                    if (!proceed)
                    {
                        Log("[ROM] Cancelled before the clean flash — the package is not the ROM the phone runs. " +
                            "Nothing was wiped and nothing was written.");
                        return;
                    }
                    Log("[ROM] Continuing the clean flash across ROMs — accepted after the warning.");
                }
            }
            else if (baseVerdict == null && familyVerdict == null)
            {
                Log("[Plan] ROM base check skipped — neither the phone's build id nor the package's post-build " +
                    "could be read, so no comparison is possible.");
            }

            BeginFlashJournal($"Two-stage install of {Path.GetFileName(SelectedFilePath)}");

            // The session starts HERE so stage 1's partition flashes occupy the
            // 0-15% slice of the whole install (progress contract:
            // partitions 0-15, ROM sideload 15-90, add-on 90-95, boot 100).
            BeginPayloadSession();

            // Stage 1: the existing pipeline (reboots from ADB to bootloader
            // itself, extracts the payload images, flashes them, reboots to
            // recovery). It also runs the device-mismatch and checksum gates.
            await FlashRomAsync();

            // A failed or cancelled stage 1 leaves the device wherever it was;
            // do not continue into recovery handoff.
            if (_lastFlashFailed) return;

            // Stage 2 begins: the footer and progress bar stay up for the whole
            // session (60% now, 90% when the ROM is applied, 100% at boot).
            BeginPayloadSession();

            // Recovery adb often needs an RSA authorization the user must tap,
            // but sideload mode never requires it — so the recovery wait is
            // skipped and the user is told to enter sideload themselves.
            RomStepText = "STEP 3: Boot chain written. On the DEVICE screen choose: Apply update → Apply from ADB. " +
                          "The app detects sideload and installs the ROM automatically — stay on this tab.";
            AdditionalStepText = "Waiting for sideload mode — choose 'Apply update from ADB' on the device. No time limit.";
            Log("[Plan] Stage 2 — waiting for the device to enter sideload " +
                "(on the device: Apply update → Apply from ADB)...");

            // One-click guidance: as soon as the device reaches recovery, WAIT
            // before popping the instruction dialog. A quick user reaches for
            // the phone and taps 'Apply update → Apply from ADB' within
            // seconds — a popup firing on top of what they just did is noise
            // (seen live 08 Dec). Only a device that sits in recovery for
            // ~20 s WITHOUT entering sideload is plausibly lost and earns the
            // dialog. The banner already carries the same instruction.
            int recoveryDwellMs = 0;
            bool guidanceShown = false;
            for (int i = 0; i < 40; i++)
            {
                await Task.Delay(1500);
                var det = await _flashService.DetectModeAsync(
                    CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);
                if (det == "Sideload") { RaiseSideloadGuidanceClosed(); break; } // already in sideload
                if (det == "AdbRecovery" || det == "Unauthorized")
                {
                    recoveryDwellMs += 1500;
                    if (!guidanceShown && recoveryDwellMs >= 20000)
                    {
                        guidanceShown = true;
                        Log("[Plan] Recovery has been waiting 20 s — showing the on-device instruction dialog.");
                        ShowSideloadGuidance();
                    }
                }
                else recoveryDwellMs = 0;
            }

            if (!await WaitForSideloadChainModeAsync(DeviceMode.Sideload, iterations: 160))
            {
                // Not a dead end: the session stays open and the monitor applies
                // the ROM automatically whenever the user enters sideload.
                Log("[Plan] Still waiting for sideload — on the DEVICE screen choose: Apply update → Apply from ADB. " +
                    "The ROM installs automatically the moment sideload is detected.");
                Journal("Stage 2 — waiting for the user to enter 'Apply update from ADB'.");
                RomStepText = "STEP 3: Waiting for sideload — on the DEVICE screen choose: Apply update → Apply from ADB. " +
                    "The ROM installs automatically as soon as sideload is detected.";
                AdditionalStepText = "Waiting for sideload mode (no time limit) — pick 'Apply update from ADB' on the device.";
                return;
            }

            // Stage 2: the device is in sideload — apply the same package. Its
            // result sets the 90% stage-2 banner (see SideloadUpdateAsync).
            Log("[Sideload] Sideload detected — installing the ROM package...");
            RaiseSideloadGuidanceClosed(); // auto-close the guidance dialog
            await SideloadUpdateAsync(SelectedFilePath, allowRebootChain: false);
            Journal("Stage 2 — sideload handed off to the package's own installer.");
        }

        /// <summary>
        /// Install the selected ROM package through recovery (adb sideload), which
        /// is the only route that writes a payload ROM's system images. With the
        /// clean-install chip ticked, userdata is erased in fastboot first.
        /// </summary>
        public async Task InstallSelectedRomViaSideloadAsync()
        {
            if (IsFlashing)
            {
                Log("[ROM] A flash operation is already in progress.");
                return;
            }

            if (string.IsNullOrWhiteSpace(SelectedFilePath) || !File.Exists(SelectedFilePath))
            {
                Log("[ERROR] No ROM package selected.");
                return;
            }

            if (!RomNeedsSideload)
            {
                Log("[ROM] This package does not install from recovery.");
                return;
            }

            if (RomDeviceMismatch)
            {
                Log($"[ERROR] Refusing to install: package is built for {RomDeviceTargets}, " +
                    $"connected device is {DeviceCodename}.");
                return;
            }

            if (_romChecksumState == ChecksumState.Mismatch)
            {
                Log("[ERROR] Refusing to install: the ROM does not match its published checksum. Re-download it.");
                return;
            }

            // A clean install has to happen in fastboot before the recovery handoff,
            // because recovery owns the device once sideload starts.
            if (ChkWipeDataBeforeFlash)
            {
                IsFlashing = true;
                StartFlashStopwatch();
                try
                {
                    RomStepText = "STEP 3: Erasing user data (clean install) before the recovery install…";
                    UpdateProgress(8, "Erasing user data…");

                    if (!await EnsureFastbootAsync())
                    {
                        RomStepText = "Clean install stopped at the wipe step — nothing was installed.";
                        return;
                    }

                    Log("[Wipe] CLEAN INSTALL requested — erasing userdata and cache before the recovery install...");
                    var wipe = await _flashService.FactoryWipeAsync(
                        CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);

                    if (!wipe.Success)
                    {
                        Log($"[ERROR] Wipe failed: {wipe.Message}");
                        RomStepText = "Clean install failed at the wipe step — nothing was installed.";
                        return;
                    }

                    Log("[✓] User data erased.");
                    UpdateProgress(15, "User data erased");
                }
                finally
                {
                    IsFlashing = false;
                    StopFlashStopwatch();
                }
            }

            RomStepText = $"STEP 3: Installing {Path.GetFileName(SelectedFilePath)} from recovery — keep the cable connected.";
            AdditionalStepText = "A ROM install is running through recovery/sideload.";
            Log($"[ROM] Installing {Path.GetFileName(SelectedFilePath)} through recovery (adb sideload)...");

            var applied = await SideloadUpdateAsync(SelectedFilePath, allowRebootChain: true);
            RomStepText = applied
                ? "STEP 4: ROM installed through recovery. Reboot to system (ADDITIONAL FILES → FINISH & REBOOT) and check that it boots."
                : "ROM install did not complete — check the LOGS tab. The phone stays in recovery, so it can be retried.";
        }

        /// <summary>
        /// Get the device into fastboot (the factory wipe and the post-sideload
        /// slot check both need it), rebooting it there when it is only
        /// reachable over ADB.
        /// </summary>
        private async Task<bool> EnsureFastbootAsync()
        {
            var token = _cts?.Token ?? CancellationToken.None;
            var mode = await _flashService.DetectModeAsync(CurrentDeviceSerial, token);

            if (mode == "Fastboot" || mode == "FastbootD")
                return true;

            if (mode == "AdbSystem" || mode == "AdbRecovery" || mode == "Sideload")
            {
                Log("[Bootloader] Rebooting the device to the bootloader...");
                var res = await _flashService.RebootToBootloaderAsync(CurrentDeviceSerial, token);
                if (!res.Success)
                {
                    Log($"[ERROR] Reboot to bootloader failed: {res.Message}");
                    return false;
                }

                for (int i = 0; i < 20; i++)
                {
                    await Task.Delay(1500);
                    var detected = await _flashService.DetectModeAsync(CurrentDeviceSerial, token);
                    if (detected == "Fastboot" || detected == "FastbootD")
                    {
                        Log("[Bootloader] Device reached fastboot mode.");
                        return true;
                    }
                }

                Log("[ERROR] Device did not reach fastboot mode within 30 seconds.");
                return false;
            }

            Log("[Bootloader] Device is not reachable — connect it over ADB or fastboot and retry.");
            return false;
        }

        /// <summary>
        /// Whitelist for partition names derived from additional image files.
        /// </summary>
        private static readonly Regex SafePartitionRegex =
            new Regex("^[A-Za-z0-9_]+$", RegexOptions.Compiled);

        /// <summary>
        /// Flash additional image files via fastboot. Each file is flashed to
        /// the partition matching its file name (e.g. boot.img -> boot).
        /// </summary>
        // ==================== P1: what the last additional flash wrote ====================
        public System.Collections.ObjectModel.ObservableCollection<string> AdditionalLastMapping { get; }
            = new System.Collections.ObjectModel.ObservableCollection<string>();
        public Visibility AdditionalLastMappingVisibility
            => AdditionalLastMapping.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        private void RaiseAdditionalMapping()
        {
            OnPropertyChanged(nameof(AdditionalLastMappingVisibility));
            OnPropertyChanged(nameof(AdditionalMappingHeadline));
        }
        public string AdditionalMappingHeadline
            => AdditionalLastMapping.Count > 1 ? $"{AdditionalLastMapping.Count} IMAGES FLASHED" : "IMAGE FLASHED";

        public async Task FlashAdditionalFilesAsync(IEnumerable<string> filePaths)
        {
            if (IsFlashing)
            {
                Log("[Files] A flash operation is already in progress.");
                return;
            }

            var images = new List<KeyValuePair<string, string>>();
            foreach (var path in filePaths ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                {
                    Log($"[ERROR] Additional file not found: {path}");
                    return;
                }

                // The same header rule the single-file FLASH IMAGE path uses:
                // magisk_patched_boot.img targets boot, not a partition named
                // after the file.
                var partition = Utilities.AdditionalFileRules.GuessPartitionImage(path);
                if (string.IsNullOrWhiteSpace(partition) || !SafePartitionRegex.IsMatch(partition))
                {
                    Log($"[ERROR] Cannot derive a valid partition name from '{Path.GetFileName(path)}'. " +
                        "Rename the file to match the partition (e.g. boot.img). ");
                    return;
                }

                images.Add(new KeyValuePair<string, string>(partition, path));
            }

            if (images.Count == 0)
            {
                Log("[Files] No additional files to flash.");
                return;
            }

            // Only the boot chain is written freely. Any other name needs a
            // typed confirmation that names the partition, so a dropped
            // persist.img or bootloader.img cannot go in by accident.
            var unusual = images.Select(i => i.Key)
                .Where(Utilities.AdditionalFilePartitionRules.NeedsTypedConfirm)
                .Distinct().ToList();
            if (unusual.Count > 0)
            {
                var word = Utilities.AdditionalFilePartitionRules.ConfirmWord(unusual);
                var approved = Dialogs.ConfirmDialog.Show(
                    System.Windows.Application.Current?.MainWindow,
                    "WRITE OUTSIDE THE BOOT CHAIN",
                    Utilities.AdditionalFilePartitionRules.ConfirmMessage(unusual),
                    "WRITE " + word.ToUpperInvariant(), "CANCEL", danger: true, requireText: word);
                if (!approved)
                {
                    Log("[Files] Cancelled at the partition confirmation — nothing was written.");
                    return;
                }
            }

            // Record the mapping for the transparency chips on the ADDITIONAL FILES tab.
            AdditionalLastMapping.Clear();
            foreach (var img in images)
                AdditionalLastMapping.Add($"{System.IO.Path.GetFileName(img.Value)}  →  {img.Key}");
            RaiseAdditionalMapping();

            IsFlashing = true;
            StartFlashStopwatch();
            try
            {
                // One-press chain: reach bootloader automatically instead of
                // sending the user to REBOOT TO BOOTLOADER and back.
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — check the LOGS tab.");
                    return;
                }

                var token = _cts?.Token ?? CancellationToken.None;
                for (int i = 0; i < images.Count; i++)
                {
                    var partition = images[i].Key;
                    var imagePath = images[i].Value;
                    UpdateProgress((double)i / images.Count * 100, $"[{partition}] Flashing ({i + 1}/{images.Count})...");
                    Log($"[Files] Flashing {Path.GetFileName(imagePath)} -> {partition}");

                    var result = await _flashService.FlashPartitionAsync(CurrentDeviceSerial, partition, imagePath, null, token);
                    if (!result.Success)
                    {
                        Log($"[ERROR] {result.Message}");
                        if (!string.IsNullOrWhiteSpace(result.TechnicalDetails))
                            Log($"    {result.TechnicalDetails}");
                        AdditionalStepText = $"Additional flash failed on '{partition}' — check the LOGS tab.";
                        UpdateProgress(0, "Additional flash failed");
                        return;
                    }
                }

                UpdateProgress(100, "Additional files flashed");
                AdditionalStepText = "Additional files flashed successfully — you can wipe cache or finish & reboot.";
                Log("[✓] All additional files flashed successfully.");
            }
            catch (OperationCanceledException)
            {
                Log("[Files] Cancelled by user.");
                UpdateProgress(0, "Cancelled");
                AdditionalStepText = "Additional flash cancelled.";
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
            }
        }

        /// <summary>
        /// Move a queued batch job up (-1) or down (+1) in the queue.
        /// </summary>
        public void MoveJobInBatch(int jobId, int direction)
        {
            if (!BatchOperationManager.Instance.MoveJob(jobId, direction))
                Log($"[Batch] Job {jobId} cannot be moved (running or already at the edge).");
        }

        /// <summary>
        /// Process all queued batch ROM jobs sequentially.
        /// </summary>
        public async Task ProcessBatchQueueAsync()
        {
            if (IsFlashing)
            {
                Log("[Batch] A flash operation is already in progress.");
                return;
            }

            var pending = BatchOperationManager.Instance.GetNextPendingJob();
            if (pending == null)
            {
                Log("[Batch] No queued jobs to process.");
                return;
            }

            // Battery pre-flight for the whole queue (only possible over ADB;
            // once flashing starts the device moves to fastboot where it cannot
            // be queried).
            var adbMode = _currentPhoneMode == DeviceMode.AdbSystem ||
                          _currentPhoneMode == DeviceMode.AdbRecovery ||
                          _currentPhoneMode == DeviceMode.Sideload;
            if (adbMode)
            {
                var batteryLevel = await _flashService.GetBatteryLevelAsync(
                    CurrentDeviceSerial, CancellationToken.None);
                if (batteryLevel.HasValue && batteryLevel.Value < BatteryThreshold)
                {
                    Log($"[Batch] Battery too low to start the queue: {batteryLevel.Value}% " +
                        $"(minimum {BatteryThreshold}%). Charge the device and try again.");
                    return;
                }
            }

            // A clean install in the queue erases userdata. One confirmation for
            // the whole queue means a queued wipe cannot run unconfirmed later.
            var wipeJobs = BatchOperationManager.Instance.JobQueue
                .Where(j => j.Status == RomFlashJob.JobStatus.Queued && j.WipeData).ToList();
            if (wipeJobs.Count > 0)
            {
                var proceed = Dialogs.ConfirmDialog.Show(
                    System.Windows.Application.Current?.MainWindow,
                    "CLEAN INSTALL IN THE QUEUE",
                    wipeJobs.Count + " queued job(s) erase userdata before they flash:\n" +
                    string.Join("\n", wipeJobs.Select(j => "• " + j.RomFileName)) +
                    "\n\n" + Utilities.WipeConfirmation.DataLossLine +
                    "\nThis one confirmation covers the whole queue.",
                    "START AND ERASE", "CANCEL", danger: true,
                    requireText: Utilities.WipeConfirmation.Word);
                if (!proceed)
                {
                    Log("[Batch] Queue start cancelled at the clean-install confirmation.");
                    return;
                }
            }

            IsFlashing = true;
            _batchCts = new CancellationTokenSource();
            StartFlashStopwatch();
            try
            {
                await BatchOperationManager.Instance.ProcessQueueAsync(
                    async (job, ct) =>
                    {
                        // Re-check the mode before every job: a reboot or a cable
                        // pull between jobs must not let the next write start in
                        // the wrong mode.
                        if (_currentPhoneMode != DeviceMode.Fastboot &&
                            _currentPhoneMode != DeviceMode.FastbootD)
                        {
                            Log($"[Batch] Pausing before job {job.Id}: the phone is in " +
                                $"{DeviceModeDisplay}, not fastboot. Put it in fastboot and start the queue again.");
                            ShowToast("Warning", "Queue paused",
                                "The phone left fastboot. Connect it in fastboot, then start the queue again.");
                            _batchCts?.Cancel();
                            return false;
                        }

                        // A job flashes exactly the partitions recorded when it was
                        // queued. Entries that recorded none are refused rather than
                        // filled in from the current UI, so the queue can never flash
                        // a set the UI does not show.
                        var partitions = job.SelectedPartitions ?? new List<string>();
                        if (partitions.Count == 0)
                        {
                            Log($"[Batch] Job {job.Id} has no recorded partitions — remove and re-add it. Skipping.");
                            return false;
                        }

                        // A package whose images live inside a payload.bin installs
                        // itself from recovery. Writing its boot chain here would
                        // report a success that did not install a ROM, so refuse it.
                        if (_romValidator.ReadZipFacts(job.RomFilePath).HasPayloadBin)
                        {
                            Log($"[Batch] Refusing job {job.Id}: {job.RomFileName} is a payload ROM — " +
                                "it installs from recovery, not over fastboot. Remove it from the queue and use " +
                                "INSTALL FROM RECOVERY on the ROM tab.");
                            return false;
                        }

                        // Never flash a package built for another phone: that is the
                        // one mistake fastboot cannot recover from. Jobs queued
                        // before this check existed carry no identifiers and pass.
                        var jobDevices = job.DeviceIdentifiers ?? new string[0];
                        if (jobDevices.Length > 0 && !string.IsNullOrWhiteSpace(DeviceCodename) &&
                            !RomValidator.MatchesDevice(jobDevices, DeviceCodename))
                        {
                            Log($"[Batch] Refusing job {job.Id}: package is built for " +
                                $"{string.Join(", ", jobDevices)}, connected device is {DeviceCodename}. Stopping the queue.");
                            _batchCts?.Cancel();
                            return false;
                        }

                        // A reboot takes the device out of fastboot, so a job's
                        // post-flash destination is honoured only when nothing is
                        // left to flash after it.
                        var stillQueued = BatchOperationManager.Instance.GetQueuedJobCount();
                        var postFlash = stillQueued == 0 ? job.PostFlashTarget : null;

                        // Record the decision so the row keeps telling the truth
                        // after later jobs finish.
                        job.PostFlashApplied = !string.IsNullOrWhiteSpace(postFlash);
                        if (stillQueued > 0 && !string.IsNullOrWhiteSpace(job.PostFlashTarget))
                        {
                            Log($"[Batch] Job {job.Id}: staying in fastboot instead of rebooting to " +
                                $"{job.PostFlashTarget} — {stillQueued} job(s) still queued.");
                        }

                        Log($"[Batch] Starting job {job.Id}: {job.RomFileName} -> {string.Join(", ", partitions)}");
                        var context = new FlashContext
                        {
                            Serial = CurrentDeviceSerial,
                            RomFilePath = job.RomFilePath,
                            SelectedPartitions = partitions,
                            WipeCache = true,
                            RebootAfterFlash = true,
                            // Replay the options captured when the job was queued.
                            TargetSlot = job.TargetSlot,
                            DisableVerity = job.DisableVerity,
                            WipeData = job.WipeData,
                            PostFlashTarget = postFlash,
                            BackupBeforeWipe = BackupBeforeCleanFlash,
                            BeforeWipeBackup = BackupBootChainBeforeWipeAsync
                        };

                        var result = await _flashService.FlashRomAsync(context, ct);
                        if (result.Success)
                            Log($"[Batch] Job {job.Id} completed: {result.Message}");
                        else
                            Log($"[Batch] Job {job.Id} failed: {result.Message}");
                        return result.Success;
                    },
                    _batchCts.Token);
            }
            finally
            {
                IsFlashing = false;
                StopFlashStopwatch();
                _batchCts?.Dispose();
                _batchCts = null;
            }
        }

        /// <summary>
        /// Abort an in-progress batch queue.
        /// </summary>
        public void AbortBatch()
        {
            _batchCts?.Cancel();
            Log("[Batch] Abort requested.");
        }

        /// <summary>
        /// Reboot the connected device to the bootloader.
        /// </summary>
        public async Task RebootToBootloaderAsync()
        {
            if (IsFlashing)
            {
                Log("[Reboot] Another operation is running — wait for it to finish, then reboot to the bootloader.");
                return;
            }
            SetBusyOverlayTitle("REBOOTING TO BOOTLOADER");
            IsFlashing = true;
            try
            {
                var result = await _flashService.RebootToBootloaderAsync(CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);
                Log(result.Success ? $"[✓] {result.Message}" : $"[ERROR] {result.Message}");
                if (result.Success)
                {
                    // Do not claim a mode the phone has not reached.
                    RomStepText = "Waiting for the phone to report the bootloader...";
                    var reached = await WaitForSideloadChainModeAsync(DeviceMode.Fastboot);
                    RomStepText = reached
                        ? "The phone is in the bootloader."
                        : "The phone did not report the bootloader — check its screen and the LOGS tab.";
                    Log(reached ? "[✓] The phone answered in fastboot." :
                        "[ERROR] The phone did not answer in fastboot after the reboot.");
                }
            }
            finally
            {
                IsFlashing = false;
            }
        }

        /// <summary>
        /// Reboot the connected device to recovery.
        /// Uses fastboot when the device is in fastboot mode, adb otherwise.
        /// </summary>
        public async Task RebootToRecoveryAsync()
        {
            if (IsFlashing)
            {
                Log("[Reboot] Another operation is running — wait for it to finish, then reboot to recovery.");
                return;
            }
            SetBusyOverlayTitle("REBOOTING TO RECOVERY");
            IsFlashing = true;
            try
            {
                var result = IsFastbootMode
                    ? await _flashService.RebootAsync(CurrentDeviceSerial, "recovery", _cts?.Token ?? CancellationToken.None)
                    : await _flashService.RebootViaAdbAsync(CurrentDeviceSerial, "recovery", _cts?.Token ?? CancellationToken.None);
                Log(result.Success ? $"[✓] {result.Message}" : $"[ERROR] {result.Message}");
                if (result.Success)
                {
                    RomStepText = "Waiting for the phone to report recovery...";
                    var reached = await WaitForSideloadChainModeAsync(DeviceMode.AdbRecovery);
                    RomStepText = reached
                        ? "The phone is in recovery."
                        : "The phone did not report recovery — check its screen and the LOGS tab.";
                    Log(reached ? "[✓] The phone answered in recovery." :
                        "[ERROR] The phone did not answer in recovery after the reboot.");
                }
            }
            finally
            {
                IsFlashing = false;
            }
        }

        /// <summary>
        /// Wipe the cache partition. Requires the device to be in fastboot mode.
        /// </summary>
        public async Task WipeCacheAsync()
        {
            if (IsFlashing)
            {
                Log("[Cache] Another operation is running — wait for it to finish, then wipe cache.");
                return;
            }
            if (_currentPhoneMode == DeviceMode.AdbRecovery && RecoveryInRecoveryMode)
            {
                SetBusyOverlayTitle("WIPING CACHE");
                IsFlashing = true;
                try
                {
                    Log("[Cache] Wiping cache and dalvik via the twrp CLI...");
                    // Two separate calls: '&&' is not a shell here, so adb would
                    // forward it as remote text and the dalvik wipe never ran.
                    var adbTool = ToolPathResolver.GetToolPath("adb");
                    var cacheOut = await GetToolTextAsync(adbTool,
                        "-s \"" + CurrentDeviceSerial + "\" shell twrp wipe cache",
                        TimeSpan.FromMinutes(5), AbortToken);
                    var dalvikOut = await GetToolTextAsync(adbTool,
                        "-s \"" + CurrentDeviceSerial + "\" shell twrp wipe dalvik",
                        TimeSpan.FromMinutes(5), AbortToken);
                    var output = (cacheOut ?? "") + Environment.NewLine + (dalvikOut ?? "");
                    var oLower = output.ToLowerInvariant();
                    var failed = oLower.Contains("failed") || output.Contains("E:") ||
                        string.IsNullOrWhiteSpace(cacheOut) || string.IsNullOrWhiteSpace(dalvikOut);
                    Log(!string.IsNullOrWhiteSpace(output) ? output.Trim() : "[Cache] (no CLI output)");
                    if (!failed)
                        Log("[✓] Cache and dalvik wiped via the twrp CLI.");
                    else
                        ShowToast("Error", "Wipe failed", "The twrp CLI reported a problem — check the log.");
                }
                finally
                {
                    IsFlashing = false;
                }
                return;
            }
            if (_busyOverlayTitle == null)
                SetBusyOverlayTitle("WIPING CACHE");
            IsFlashing = true;
            try
            {
                // One-press chain: reach bootloader automatically instead of
                // asking for a manual REBOOT TO BOOTLOADER first.
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — check the LOGS tab.");
                    return;
                }
                var result = await _flashService.WipeCacheAsync(CurrentDeviceSerial, _cts?.Token ?? CancellationToken.None);
                Log(result.Success ? $"[✓] {result.Message}" : $"[ERROR] {result.Message}");
            }
            finally
            {
                IsFlashing = false;
            }
        }

        /// <summary>
        /// Finish the session and reboot to system.
        /// Uses fastboot when the device is in fastboot mode, adb otherwise.
        /// </summary>
        public async Task FinishAndRebootAsync()
        {
            if (IsFlashing)
            {
                Log("[Finish] Another operation is running — wait for it to finish, then reboot to the system.");
                return;
            }
            SetBusyOverlayTitle("REBOOTING TO SYSTEM");
            // In a TWRP/OrangeFox recovery the twrp CLI does the reboot —
            // TWRP itself never reboots on its own.
            if (_currentPhoneMode == DeviceMode.AdbRecovery && RecoveryInRecoveryMode)
            {
                SetBusyOverlayTitle("REBOOTING TO SYSTEM");
                IsFlashing = true;
                try
                {
                    Log("[Finish] Rebooting to system via the twrp CLI...");
                    var output = await GetToolTextAsync(
                        ToolPathResolver.GetToolPath("adb"),
                        "-s \"" + CurrentDeviceSerial + "\" shell twrp reboot system",
                        TimeSpan.FromSeconds(30), AbortToken);
                    Log(!string.IsNullOrWhiteSpace(output) ? output.Trim() : "[Finish] (no CLI output)");
                    Log("[✓] Reboot requested — the monitor completes the session when the system is up.");
                }
                finally
                {
                    IsFlashing = false;
                }
                return;
            }
            // In sideload the recovery is busy holding the ADB sideload link —
            // the twrp CLI may not respond; a plain adb reboot works from there.
            if (_currentPhoneMode == DeviceMode.Sideload)
                Log("[Finish] Leaving sideload — rebooting to system via adb...");
            SetBusyOverlayTitle("REBOOTING TO SYSTEM");
            IsFlashing = true;
            try
            {
                // A stock recovery may hold ADB unauthorized until the user
                // accepts its prompt — retry while they do.
                for (int attempt = 1; ; attempt++)
                {
                    FlashResult result;
                    if (IsFastbootMode)
                        result = await _flashService.RebootAsync(CurrentDeviceSerial, "system", _cts?.Token ?? CancellationToken.None);
                    else
                        result = await _flashService.RebootViaAdbAsync(CurrentDeviceSerial, "system", _cts?.Token ?? CancellationToken.None);
                    var lower = (result.Message ?? "").ToLowerInvariant();
                    var unauthorized = !result.Success &&
                        (lower.Contains("unauthorized") || lower.Contains("not authorized"));
                    if (!unauthorized || attempt >= 3)
                    {
                        Log(result.Success ? $"[✓] {result.Message}"
                            : $"[ERROR] {result.Message}" + (unauthorized
                                ? " — accept the debugging prompt on the phone screen, then try REBOOT TO SYSTEM again."
                                : ""));
                        break;
                    }
                    Log("[Finish] The recovery's ADB is not authorized — accept the prompt on the phone screen. Retrying in 10 seconds (" + attempt + " of 3)...");
                    await System.Threading.Tasks.Task.Delay(10000, AbortToken);
                }
            }
            finally
            {
                IsFlashing = false;
            }
        }

        #endregion

        /// <summary>
        /// Reboot an ADB-connected device into sideload mode (recovery → Apply
        /// update from ADB), so APPLY UPDATE.ZIP (SIDELOAD) becomes usable.
        /// </summary>
        public async Task EnterSideloadModeAsync()
        {
            if (IsFlashing)
            {
                Log("[Sideload] Another operation is running — wait for it to finish, then enter sideload.");
                return;
            }
            if (!IsModeAdb)
            {
                Log("[Sideload] Entering sideload requires a device in ADB mode (system/recovery/sideload).");
                return;
            }

            SetBusyOverlayTitle("ENTERING SIDELOAD MODE");
            IsFlashing = true;
            try
            {
                var result = await _flashService.RebootViaAdbAsync(CurrentDeviceSerial, "sideload",
                    _cts?.Token ?? CancellationToken.None);
                Log(result.Success ? $"[✓] {result.Message}" : $"[ERROR] {result.Message}");
                if (result.Success)
                {
                    RomStepText = "Device is entering sideload mode — waiting for the phone to report it...";
                    // Do not announce a mode the phone has not reached.
                    var reached = await WaitForSideloadChainModeAsync(DeviceMode.Sideload);
                    RomStepText = reached
                        ? "Device is in sideload mode — use APPLY UPDATE.ZIP (SIDELOAD) on the ADDITIONAL FILES tab."
                        : "The phone did not report sideload mode. Check its screen and the LOGS tab.";
                }
            }
            finally
            {
                IsFlashing = false;
            }
        }

        /// <summary>
        /// Full factory wipe (fastboot -w): erases userdata + cache.
        /// The caller (code-behind) is responsible for the confirmation dialog.
        /// </summary>
        public async Task FactoryWipeAsync()
        {
            if (IsFlashing)
            {
                Log("[Wipe] Another operation is running — wait for it to finish, then wipe data.");
                return;
            }
            // In a TWRP/OrangeFox recovery: FORMAT DATA via the CLI — stronger
            // than fastboot -w: it also removes encryption keys and the
            // screen lock (needed when a locked /data blocks everything).
            if (_currentPhoneMode == DeviceMode.AdbRecovery && RecoveryInRecoveryMode)
            {
                SetBusyOverlayTitle("WIPING DATA");
                IsFlashing = true;
                RomStepText = "Formatting data via the twrp CLI — EVERYTHING is being erased, including encryption keys...";
                try
                {
                    Log("[Wipe] twrp format data — erases userdata AND encryption keys / screen lock.");
                    var output = await GetToolTextAsync(
                        ToolPathResolver.GetToolPath("adb"),
                        "-s \"" + CurrentDeviceSerial + "\" shell twrp format data",
                        TimeSpan.FromMinutes(10), AbortToken);
                    var text = (output ?? string.Empty).Trim();
                    var failed = Utilities.TwrpFormatOutcome.Failed(text);
                    // No output is NOT success: the twrp CLI may not have run at
                    // all. Only a clean answer counts as formatted.
                    var confirmed = Utilities.TwrpFormatOutcome.Confirmed(text);
                    Log(text.Length > 0 ? text : "[Wipe] (no CLI output)");
                    if (confirmed)
                    {
                        Log("[✓] Data formatted. Wipe cache/dalvik too, then REBOOT TO SYSTEM and set the phone up fresh.");
                        ShowToast("Success", "Data formatted",
                            "Encryption keys removed — the phone boots unencrypted until the ROM re-encrypts.");
                    }
                    else if (failed)
                        ShowToast("Error", "Format failed", "The twrp CLI reported a problem — check the log.");
                    else
                    {
                        Log("[Wipe] The twrp CLI printed nothing — the format is NOT confirmed.");
                        ShowToast("Error", "Format not confirmed",
                            "The twrp CLI gave no answer. Check the LOGS tab, then format data again if the phone still shows the old data.");
                    }
                }
                finally
                {
                    IsFlashing = false;
                }
                return;
            }
            SetBusyOverlayTitle("WIPING DATA");
            IsFlashing = true;
            RomStepText = "Factory wipe in progress — userdata and cache are being erased...";
            try
            {
                // One-press chain: reach bootloader automatically instead of
                // asking for a manual REBOOT TO BOOTLOADER first.
                if (!IsFastbootMode && !await EnsureFastbootAsync())
                {
                    ShowToast("Error", "No fastboot device", "Could not reach the bootloader — check the LOGS tab.");
                    RomStepText = "Factory wipe stopped — the bootloader was not reachable.";
                    return;
                }
                var result = await _flashService.FactoryWipeAsync(CurrentDeviceSerial,
                    _cts?.Token ?? CancellationToken.None);
                Log(result.Success ? $"[✓] {result.Message}" : $"[ERROR] {result.Message}");
                if (result.Success && !string.IsNullOrWhiteSpace(result.TechnicalDetails))
                    Log($"    {result.TechnicalDetails}");
                RomStepText = result.Success
                    ? "Factory wipe complete — the device is ready for a different ROM family (e.g. AOSP <-> HyperOS)."
                    : "Factory wipe failed — check the LOGS tab for details.";
            }
            finally
            {
                IsFlashing = false;
            }
        }

        // ==================== Guided cross-ROM recipes (R4) ====================
        private string _selectedRecipe = "None";
        public string SelectedRecipe
        {
            get => _selectedRecipe;
            set
            {
                if (SetField(ref _selectedRecipe, value))
                {
                    RecipeText = BuildRecipeText(value);
                }
            }
        }

        private string _recipeText = "";
        public string RecipeText
        {
            get => _recipeText;
            private set => SetField(ref _recipeText, value);
        }

        public static readonly string[] RecipeChoices =
        {
            "None", "AOSP → HyperOS/MIUI", "HyperOS/MIUI → AOSP", "Install a custom recovery"
        };

        private string BuildRecipeText(string recipe)
        {
            switch (recipe)
            {
                case "AOSP → HyperOS/MIUI":
                    return "AOSP → HyperOS/MIUI:\n" +
                        "1. Tick 'wipe data before flash' (CLEAN install) — MIUI/HyperOS needs a clean data partition.\n" +
                        "2. Select the HyperOS fastboot .tgz package (TARGET SLOT / VBMETA DISABLE VERITY as needed) and FLASH.\n" +
                        "3. Check ANTI-ROLLBACK in the device card — flashing older firmware than the anti version is irreversible.\n" +
                        "4. If the ROM boots, install TWRP/OrangeFox via CUSTOM RECOVERY if you still want it.";

                case "HyperOS/MIUI → AOSP":
                    return "HyperOS/MIUI → AOSP:\n" +
                        "1. Tick 'wipe data before flash' (CLEAN install) — custom ROMs need a clean data partition.\n" +
                        "2. Select the AOSP ROM zip (payload.bin), pick partitions, tick VBMETA DISABLE VERITY (anti-bootloop), then FLASH.\n" +
                        "3. To sideload extras: install/boot TWRP via CUSTOM RECOVERY, reboot to recovery, ENTER SIDELOAD MODE, then APPLY UPDATE.ZIP (SIDELOAD).\n" +
                        "4. FINISH & REBOOT when done.";

                case "Install a custom recovery":
                    return "Install a custom recovery (TWRP / OrangeFox):\n" +
                        "1. Select the recovery .img below.\n" +
                        "2. BOOT RECOVERY to test it temporarily, or FLASH RECOVERY to install permanently.\n" +
                        "3. Reboot to recovery → choose 'Apply update from ADB'.\n" +
                        "4. ENTER SIDELOAD MODE here, then APPLY UPDATE.ZIP (SIDELOAD) on the Additional Files tab.";

                default:
                    return "";
            }
        }

        /// <summary>
        /// Queue the ROM that is selected on the ROM tab. The partitions, slot,
        /// verity and clean-install choice are snapshotted at this moment.
        /// </summary>
        public void AddSelectedRomToBatch()
        {
            if (string.IsNullOrWhiteSpace(SelectedFilePath) || !System.IO.File.Exists(SelectedFilePath))
            {
                Log("[Batch] Select a ROM package on the ROM tab first.");
                ShowToast("Warning", "No ROM selected",
                    "Choose a ROM package on the ROM tab, then add it to the queue.");
                return;
            }

            AddJobToBatch(SelectedFilePath);
            ShowToast("Success", "Added to queue",
                System.IO.Path.GetFileName(SelectedFilePath) + " is queued with the settings shown now.");
        }

        /// <summary>
        /// Add a ROM to the batch queue with the partitions currently selected in the UI.
        /// </summary>
        public void AddJobToBatch(string romFilePath)
        {
            var job = BatchOperationManager.Instance.AddJob(romFilePath, GetSelectedPartitions(),
                SlotChoice == "Auto" ? null : SlotChoice, ChkVbmetaVerityOff,
                ChkWipeDataBeforeFlash, null, _romDeviceIdentifiers);
            if (job != null)
            {
                Log($"[Batch] Queued {job.RomFileName} (job {job.Id}) with " +
                    (job.SelectedPartitions?.Count ?? 0) + " partition(s).");
            }
        }

        /// <summary>
        /// Removes one queued job by id (running jobs are refused by the manager).
        /// </summary>
        public void RemoveJobFromBatch(int jobId)
        {
            BatchOperationManager.Instance.RemoveJob(jobId);
            Log($"[Batch] Job {jobId} removed from the queue.");
        }

        /// <summary>
        /// Clears completed/failed/cancelled jobs from the queue.
        /// </summary>
        public void ClearCompletedBatchJobs()
        {
            BatchOperationManager.Instance.ClearCompleted();
            Log("[Batch] Completed jobs cleared from the queue.");
        }
    }
}
