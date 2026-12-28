#if DEBUG
using System.Globalization;
using System.Text;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;
using Dydus.Core.Hardware;
using Dydus.Core.History;
using Dydus.Core.Settings;
using Dydus.Engine;
using Dydus.Sources;
using Dydus.Sources.Intel;
using Dydus.Sources.MicrosoftCatalog;
using Dydus.Sources.Oem;

namespace Dydus.App;

/// <summary>The made-up PCs of the preview mode. Names, versions and dates are typical ones, not a real PC's.</summary>
internal static partial class Preview
{
    private const string Catalog = "Microsoft Update Catalog";
    private const string WindowsUpdate = DriverCandidate.WindowsUpdateSourceName;

    /// <summary>How a device's install ends when not simply installed.</summary>
    private sealed record Ending(InstallResult Result, string? Message);

    private sealed record Row(Device Device)
    {
        public DriverCandidate? Newer { get; init; }

        /// <summary>What the other sources have when <see cref="Newer"/> comes from Windows Update.</summary>
        public DriverCandidate? Others { get; init; }

        /// <summary>A source has drivers for it, none newer.</summary>
        public bool Current { get; init; }

        public bool Storage { get; init; }

        /// <summary>The catalog was too busy for it.</summary>
        public bool Pending { get; init; }

        public string? Error { get; init; }

        /// <summary>The ID the offer matches, when another device has it too.</summary>
        public string? SharedId { get; init; }

        public Ending? Ending { get; init; }
    }

    private sealed record Card(Device Device, GpuDriverOffer? Offer, GpuUpdateState? State)
    {
        /// <summary>Windows' version of the offered driver.</summary>
        public string? NewVersion { get; init; }

        public string? AmdVersion { get; init; }

        /// <summary>AMD's build of the installed driver.</summary>
        public string? AmdBuild { get; init; }

        /// <summary>The attempt that showed the offer is no update for the card.</summary>
        public HistoryEntry? Earlier { get; init; }

        public string? Error { get; init; }

        public Ending? Ending { get; init; }
    }

    private sealed record Pc(SystemInfo System, IReadOnlyList<Row> Rows, IReadOnlyList<Card> Cards)
    {
        public string? WindowsUpdateError { get; init; }

        /// <summary>What the results say about sources that gave nothing.</summary>
        public IReadOnlyList<SourceFailure> Failures { get; init; } = [];

        public bool Offline { get; init; }

        public bool Laptop { get; init; }

        /// <summary>The PC maker whose catalog the check reads.</summary>
        public string? Maker { get; init; }

        public AcerPack? AcerPack { get; init; }

        public RealtekLanRelease? Realtek { get; init; }

        /// <summary>The other devices of the graphics cards' packages.</summary>
        public IReadOnlyList<Device> CardParts { get; init; } = [];

        public IReadOnlyList<HistoryEntry> History { get; init; } = [];

        public IReadOnlyList<IgnoredUpdate> Ignored { get; init; } = [];
    }

    private static Pc? Pcs(string name) => name switch
    {
        "new-pc" => NewPc(),
        "laptop" => LaptopPc(),
        "asus" => AsusPc(),
        "intel" => IntelPc(),
        "up-to-date" => UpToDatePc(),
        "nothing-new" => UpToDatePc() with { Cards = [] },
        "offline" => OfflinePc(),
        "failures" => FailuresPc(),
        "cards" => CardsPc(),
        "twins" => TwinsPc(newerTwin: false),
        "twins-refused" => TwinsPc(newerTwin: true),
        "nvidia-twins" => TwoNvidiaPc(oneFile: true),
        "nvidia-mixed" => TwoNvidiaPc(oneFile: false),
        _ => null,
    };

    private static SystemInfo Machine(string maker, string model) => new()
    {
        OsVersion = "10.0.26100",
        OsBuild = 26100,
        OsDisplayVersion = "24H2",
        OsEdition = "Core",
        Architecture = "X64",
        SystemManufacturer = maker,
        SystemProductName = model,
    };

    private static Device Dev(string name, string className, string id, string? version = null, string? date = null, string? provider = null, uint? problem = null) => new()
    {
        InstanceId = $@"{id}\{Convert.ToHexString(Encoding.UTF8.GetBytes(name))[..8]}",
        FriendlyName = name,
        ClassName = className,
        ClassDescription = className,
        ClassGuid = className switch
        {
            "Net" => RealtekLan.NetClass,
            "Bluetooth" => new Guid("e0cbf06c-cd8b-4647-bb8a-263b43f0f974"),
            "Display" => new Guid("4d36e968-e325-11ce-bfc1-08002be10318"),
            "MEDIA" => new Guid("4d36e96c-e325-11ce-bfc1-08002be10318"),
            "SCSIAdapter" => new Guid("4d36e97b-e325-11ce-bfc1-08002be10318"),
            "HDC" => new Guid("4d36e96a-e325-11ce-bfc1-08002be10318"),
            "USB" => new Guid("36fc9e60-c465-11cf-8056-444553540000"),
            "System" => new Guid("4d36e97d-e325-11ce-bfc1-08002be10318"),
            "Camera" => new Guid("ca3e7ab9-b4c3-4ae6-8251-579ef933890f"),
            "HIDClass" or "Mouse" => new Guid("745a17a0-74d3-11d0-b6fe-00a0c90f57da"),
            "Biometric" => new Guid("53d29ef7-377c-4d14-864b-eb3a85769359"),
            _ => null,
        },
        HardwareIds = [id],
        ProblemCode = problem,
        Driver = version is null ? null : new InstalledDriver { Version = version, Date = Day(date!), Provider = provider, InfPath = provider == "Microsoft" ? "display.inf" : "oem12.inf", MatchingDeviceId = id },
    };

    /// <summary>A device on the driver Windows has for any device of the kind (<paramref name="generalId"/>).</summary>
    private static Device OnGeneralDriver(string name, string className, string id, string generalId, string inf) =>
        Dev(name, className, id) with
        {
            CompatibleIds = [generalId],
            Driver = new InstalledDriver { Version = "10.0.26100.9818", Date = Day("2026-10-25"), Provider = "Microsoft", InfPath = inf, MatchingDeviceId = generalId },
        };

    /// <param name="setupClass">The class in the title, as Microsoft writes it ("Intel - Net - 24.40.0.4").</param>
    private static DriverCandidate New(string version, string date, string provider, string source, double megabytes, string setupClass = "System") => new()
    {
        Source = source,
        Id = "0f3c9a52-7c1d-4f0e-9a55-2d1c6b7e8f90",
        Title = $"{provider} - {setupClass} - {version}",
        Version = DriverVersion.ParseOrNull(version)!.Value,
        Date = Day(date),
        Provider = provider,

        // WHY none for Windows Update: it doesn't say how big a driver is.
        SizeBytes = source == WindowsUpdate ? null : (long)(megabytes * 1024 * 1024),
    };

    /// <summary>The devices most PCs have that no source has a driver for; they only count in the summary.</summary>
    private static IEnumerable<Row> Plain(int count, int pending = 0) =>
        Enumerable.Range(1, count).Select(i => new Row(Dev(
            string.Create(CultureInfo.InvariantCulture, $"HID-compliant device {i}"), "HIDClass", string.Create(CultureInfo.InvariantCulture, $@"HID\VID_046D&PID_C5{i:00}"), "10.0.26100.1150", "2006-06-21", "Microsoft"))
        {
            Pending = i > count - pending,
        });

    private static IEnumerable<Row> UpToDateRows() =>
    [
        new(Dev("Intel(R) Management Engine Interface #1", "System", @"PCI\VEN_8086&DEV_7A68", "2433.6.3.0", "2026-08-14", "Intel")) { Current = true },
        new(Dev("Intel(R) Serial IO I2C Host Controller - 7A4C", "System", @"PCI\VEN_8086&DEV_7A4C", "30.100.2417.30", "2026-04-22", "Intel Corporation")) { Current = true },
        new(Dev("Intel(R) Wireless Bluetooth(R)", "Bluetooth", @"USB\VID_8087&PID_0033", "24.10.0.4", "2026-10-02", "Intel Corporation")) { Current = true },
        new(Dev("Logitech G HUB Virtual Bus Enumerator", "System", @"LGHUBDevice\VID_046D&PID_C547", "2026.3.1.0", "2026-03-01", "Logitech")) { Current = true },
        new(Dev("Samsung NVMe Controller", "SCSIAdapter", @"PCI\VEN_144D&DEV_A80C", "3.3.0.2003", "2025-12-03", "Samsung Electronics Co., Ltd")) { Current = true, Storage = true },
        new(Dev("Xbox Controller", "HIDClass", @"USB\VID_045E&PID_0B12", "10.0.26100.4202", "2025-06-01", "Microsoft")) { Current = true },
    ];

    private static Device Gpu(string name, string id, string? version, string? date, string? provider, uint? problem = null) =>
        Dev(name, "Display", id, version, date, provider, problem);

    private static GpuDriverOffer Nvidia(string version, string date) => new()
    {
        Vendor = GpuVendor.Nvidia,
        Channel = GpuChannel.GameReady,
        Title = "GeForce Game Ready Driver",
        Version = version,
        Date = Day(date),
        DownloadUrl = new Uri($"https://us.download.nvidia.com/Windows/{version}/{version}-desktop-win10-win11-64bit-international-dch-whql.exe"),
        SizeBytes = 988L << 20,
        ReleaseNotesUrl = new Uri("https://us.download.nvidia.com/Windows/release-notes.pdf"),
        IsWhql = true,
    };

    /// <summary>A desktop right after a fresh Windows: missing drivers, a card on Windows' own driver, one restart, one refusal.</summary>
    private static Pc NewPc() => new(
        Machine("Gigabyte Technology Co., Ltd.", "Z790 AORUS ELITE AX"),
        [
            new(Dev("Network Controller", "", @"PCI\VEN_8086&DEV_7A70&SUBSYS_00948086", problem: 28)) { Newer = New("23.160.0.4", "2026-09-15", "Intel", WindowsUpdate, 41.3, "Net") },
            new(Dev("PCI Simple Communications Controller", "", @"PCI\VEN_8086&DEV_7A68&SUBSYS_50011458", problem: 28)) { Newer = New("2433.6.3.0", "2026-08-14", "Intel", WindowsUpdate, 1.2) },
            new(Dev("SM Bus Controller", "", @"PCI\VEN_8086&DEV_7A23&SUBSYS_50011458", problem: 28)) { Newer = New("10.1.45.9", "1968-07-18", "INTEL", Catalog, 0.1) },
            new(Dev("PCI Data Acquisition and Signal Processing Controller", "", @"PCI\VEN_8086&DEV_A74F", problem: 28)) { Newer = New("3.5.0.2148", "2026-02-11", "Intel Corporation", Catalog, 3.4) },
            new(OnGeneralDriver("High Definition Audio Device", "MEDIA", @"HDAUDIO\FUNC_01&VEN_10EC&DEV_1220&SUBSYS_1458A0D0", @"HDAUDIO\FUNC_01", "hdaudio.inf")) { Newer = New("6.0.9844.1", "2026-08-12", "Realtek Semiconductor Corp.", WindowsUpdate, 62.7) },
            new(Dev("Intel(R) Ethernet Controller (3) I225-V", "Net", @"PCI\VEN_8086&DEV_15F3&SUBSYS_E0001458", "1.1.3.28", "2022-07-12", "Intel"))
            {
                Newer = New("2.1.5.7", "2026-05-06", "Intel", WindowsUpdate, 0.7),
                Others = New("2.1.4.3", "2024-10-21", "Intel", Catalog, 0.7),
                Ending = new Ending(InstallResult.Installed, "Windows reports a problem with the device now (Code 10: device cannot start). Restart Windows; if the problem stays, roll back this update"),
            },
            new(Dev("Intel(R) PCI Express Root Port #1 - 7A38", "System", @"PCI\VEN_8086&DEV_7A38", "10.0.26100.1150", "2006-06-21", "Microsoft"))
            {
                Newer = New("10.1.45.9", "1968-07-18", "INTEL", Catalog, 0.1),
                Ending = new Ending(InstallResult.RebootRequired, Updater.RestartReason),
            },
            new(Dev("ASMedia USB 3.20 eXtensible Host Controller", "USB", @"PCI\VEN_1B21&DEV_3242", "1.16.61.1", "2020-05-13", "ASMedia Technology Inc"))
            {
                Newer = New("1.16.65.3", "2025-11-20", "ASMedia Technology Inc", Catalog, 0.4),
                Ending = new Ending(InstallResult.KeptCurrent, "Windows ranked the new driver as not better and kept the current one"),
            },
            new(Dev("Logitech BRIO", "Camera", @"USB\VID_046D&PID_085E&MI_00", "1.2.31.0", "2019-04-02", "Logitech"))
            {
                Newer = New("1.3.89.0", "2024-03-05", "Logitech", Catalog, 12.6),
                Ending = new Ending(InstallResult.Failed, "no INF in the package lists USB\\VID_046D&PID_085E&MI_00 for this system"),
            },
            new(Dev("Standard SATA AHCI Controller", "HDC", @"PCI\VEN_8086&DEV_7A62", "10.0.26100.1150", "2006-06-21", "Microsoft")) { Newer = New("20.2.6.1025", "2026-06-30", "Intel Corporation", Catalog, 2.1), Storage = true },
            new(Dev("Unknown device", "", @"ACPI\MSFT0101", problem: 28)),
            .. UpToDateRows().Skip(2),
            .. Plain(84, pending: 14),
        ],
        [
            new(Gpu("Microsoft Basic Display Adapter", @"PCI\VEN_10DE&DEV_2786&SUBSYS_40E51458&REV_A1", "10.0.26100.1", "2006-06-21", "Microsoft"), Nvidia("621.47", "2026-12-09"), GpuUpdateState.NotInstalled) { NewVersion = "32.0.16.2147" },
        ])
    {
        CardParts = [Dev("High Definition Audio Controller", "System", @"PCI\VEN_10DE&DEV_22BC", "10.0.26100.1", "2006-06-21", "Microsoft")],
    };

    /// <summary>A laptop with everything at once: each notice, a failed source, failed devices, two cards, a long history.</summary>
    private static Pc LaptopPc()
    {
        var wifi = Dev("MediaTek Wi-Fi 6E MT7922 (RZ616) 160MHz Wireless LAN Card", "Net", @"PCI\VEN_14C3&DEV_0616", "3.3.0.633", "2022-11-01", "MediaTek, Inc.");
        var audio = Dev("Realtek High Definition Audio", "MEDIA", @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0256", "6.0.9427.1", "2022-10-11", "Realtek Semiconductor Corp.");
        var dock = Dev("USB Audio Device", "MEDIA", @"USB\VID_0BDA&PID_4014&MI_00", "6.3.9600.2352", "2023-02-07", "Realtek Semiconductor Corp.");
        var headset = Dev("USB Audio Device (Dock)", "MEDIA", @"USB\VID_0BDA&PID_4014&REV_0001", "6.3.9600.2352", "2023-02-07", "Realtek Semiconductor Corp.") with { CompatibleIds = [@"USB\VID_0BDA&PID_4014&MI_00"] };
        var fingerprint = Dev("Goodix MOC Fingerprint", "Biometric", @"USB\VID_27C6&PID_639C", "3.12804.0.230", "2023-04-20", "Goodix");
        var touchpad = Dev("Synaptics HID TouchPad", "Mouse", @"ACPI\SYNA30A1", "19.5.31.35", "2021-06-30", "Synaptics");
        var nvidia = Gpu("NVIDIA GeForce RTX 3050 Laptop GPU", @"PCI\VEN_10DE&DEV_25A2&SUBSYS_15741025&REV_A1", "30.0.15.1169", "2022-03-07", "Acer Incorporated");
        var intel = Gpu("Intel(R) Iris(R) Xe Graphics", @"PCI\VEN_8086&DEV_46A6&SUBSYS_15741025&REV_0C", "31.0.101.5186", "2024-01-19", "Intel Corporation");
        return new Pc(
            Machine("Acer", "Aspire A715-51G"),
            [
                new(wifi) { Newer = New("3.5.0.1458", "2026-07-02", "MediaTek, Inc.", Catalog, 4.9) },
                new(audio) { Newer = New("6.0.9844.1", "2026-08-12", "Realtek Semiconductor Corp.", Catalog, 62.7) with { ReleaseNotes = new Uri("https://ftp.hp.com/pub/softpaq/sp174501-175000/sp174856.html") } },
                new(dock) { Newer = New("6.4.0.2430", "2025-06-18", "Realtek Semiconductor Corp.", Catalog, 8.8), SharedId = @"USB\VID_0BDA&PID_4014&MI_00" },
                new(headset),
                new(fingerprint) { Newer = New("3.12804.0.260", "2025-01-09", "Goodix", Catalog, 2.2) },
                new(touchpad) { Newer = New("19.5.35.53", "2023-10-12", "Synaptics", Catalog, 31.0), Ending = new Ending(InstallResult.RebootRequired, Updater.RestartReason) },
                new(Dev("Intel RST VMD Controller 467F", "SCSIAdapter", @"PCI\VEN_8086&DEV_467F", "19.5.0.1037", "2022-06-22", "Intel Corporation")) { Newer = New("20.2.6.1025", "2026-06-30", "Intel Corporation", Catalog, 2.1), Storage = true },
                new(Dev("Realtek PCIe GbE Family Controller", "Net", @"PCI\VEN_10EC&DEV_8168&SUBSYS_15741025", "10.57.107.2022", "2022-01-07", "Realtek")) { Current = true },
                new(Dev("Intel(R) Smart Sound Technology BUS", "System", @"PCI\VEN_8086&DEV_51C8")) { Error = "the catalog answered with an error page (HTTP 503)" },
                new(Dev("Multimedia Controller", "", @"PCI\VEN_8086&DEV_51CB", problem: 28)) { Error = "the catalog answered with an error page (HTTP 503)" },
                new(Dev("Unknown device", "", @"ACPI\ACER0001", problem: 28)) { Pending = true },
                .. UpToDateRows().Take(3),
                .. Plain(97, pending: 22),
            ],
            [
                new(nvidia, Nvidia("621.47", "2026-12-09"), GpuUpdateState.NoVendorDriver),
                new(intel, new GpuDriverOffer { Vendor = GpuVendor.Intel, Channel = GpuChannel.Whql, Title = "Intel(R) Iris(R) Xe Graphics", Version = "32.0.101.6913", Date = Day("2026-06-04"), SizeBytes = 611L << 20 }, GpuUpdateState.UpdateAvailable) { NewVersion = "32.0.101.6913" },
            ])
        {
            Laptop = true,
            WindowsUpdateError = "Windows Update search failed: 0x80240438",
            Failures = [new(DriverCandidate.WindowsUpdateSourceName, SourceProblem.NoAnswer) { Technical = "Windows Update search failed (0x80240438)\nCOMException (0x80240438): The endpoint could not be reached." }],
            Maker = AcerCatalog.SourceName,
            AcerPack = new AcerPack("Aspire A715-51G", Day("2023-05-11"), "22H2", new Uri("https://global-download.acer.com/preview.cab"), new byte[16], "preview.cab"),
            Realtek = new RealtekLanRelease(RealtekLanFamily.Ndis, "10.80.50", 80, Day("2026-10-05")),
            CardParts = [Dev("NVIDIA High Definition Audio", "MEDIA", @"HDAUDIO\FUNC_01&VEN_10DE&DEV_00A0", "1.3.39.3", "2022-02-04", "NVIDIA Corporation")],
            Ignored = [new IgnoredUpdate(fingerprint.InstanceId, fingerprint.DisplayName, null)],
            History =
            [
                Past("20261014-181200-1", "2026-10-14 18:12", wifi, "3.3.0.602", "3.3.0.633", InstallResult.Installed),
                Past("20261014-181200-2", "2026-10-14 18:13", audio, "6.0.9411.1", "6.0.9427.1", InstallResult.Installed),
                Past("20261014-181200-3", "2026-10-14 18:14", fingerprint, "3.12804.0.230", "3.12804.0.260", InstallResult.KeptCurrent, "Windows ranked the new driver as not better and kept the current one"),
                Past("20261120-202100-1", "2026-11-20 20:21", intel, "31.0.101.5186", "32.0.101.6881", InstallResult.Installed),
                Past("20261120-204500-1", "2026-11-20 20:45", intel, "32.0.101.6881", "31.0.101.5186", InstallResult.RolledBack) with { Source = Rollback.SourcePrefix + "20261120-202100-1", BackupFolder = null },
                .. LongRun(),

                // Windows put the older one back since.
                Past("20261128-193000-1", "2026-11-28 19:30", touchpad, "19.5.31.35", "19.5.35.53", InstallResult.Installed),
                Past("20261201-094000-1", "2026-12-01 09:40", dock, "6.3.9600.2352", "6.4.0.2430", InstallResult.Failed, "the download timed out"),
                Past("20261201-094000-2", "2026-12-01 09:41", wifi, "3.3.0.633", "3.4.1.1002", InstallResult.Failed, Updater.CancelledReason),
            ],
        };
    }

    /// <summary>A laptop with drivers from its maker, from Intel's own list and from the catalog.</summary>
    private static Pc AsusPc()
    {
        const string Asus = AsusCatalog.SourceName;
        var intel = New("24.90.0.3", "2026-12-08", "Intel", IntelDriverList.SourceName, 68.7, "Bluetooth") with
        {
            Id = "932829",
            Title = "Intel\u00ae Wireless Bluetooth\u00ae Drivers for Windows\u00ae 10 and Windows 11",
            ReleaseNotes = new Uri("https://www.intel.com/content/www/us/en/download/18649/932829/intel-wireless-bluetooth-drivers-for-windows-10-and-windows-11.html"),
        };
        return new Pc(
            Machine("ASUSTeK COMPUTER INC.", "Zenbook 14 UX3405MA"),
            [
                new(Dev("Intel(R) Wireless Bluetooth(R)", "Bluetooth", @"USB\VID_8087&PID_0033", "24.30.1.1", "2026-03-04", "Intel Corporation")) { Newer = intel },
                new(Dev("Intel(R) Wi-Fi 6E AX211 160MHz", "Net", @"PCI\VEN_8086&DEV_7E40&SUBSYS_00948086", "24.30.1.1", "2026-03-03", "Intel")) { Newer = New("24.90.0.3", "2026-10-25", "Intel", Catalog, 23.4, "Net") },
                new(Dev("ASUS Precision Touchpad", "Mouse", @"HID\ASCE1200&COL02", "16.0.0.31", "2024-08-22", "ASUS")) { Newer = New("16.0.0.41", "2025-11-26", "ASUS", Asus, 5.8) with { Title = "ASUS Precision TouchPad Driver" } },
                new(Dev("ASUS System Control Interface v3", "System", @"ACPI\ASUS2018", "3.1.38.0", "2025-02-11", "ASUS")) { Newer = New("3.1.75.0", "2026-12-02", "ASUS", Asus, 16.9) with { Title = "ASUS System Control Interface v3" } },
                new(Dev("Realtek(R) Audio", "MEDIA", @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0294&SUBSYS_10431E63", "6.0.9629.1", "2024-01-16", "Realtek Semiconductor Corp.")) { Newer = New("6.0.9780.1", "2024-12-10", "Realtek Semiconductor Corp.", Asus, 228.5) with { Title = "Realtek Audio Driver" } },
                .. UpToDateRows().Take(2),
                .. Plain(88),
            ],
            [])
        {
            Laptop = true,
            Maker = Asus,
        };
    }

    /// <summary>A laptop whose graphics, NPU and Bluetooth drivers come from Intel's own list.</summary>
    private static Pc IntelPc()
    {
        static DriverCandidate FromIntel(string version, string date, double megabytes, string cls, string title) =>
            New(version, date, "Intel", IntelDriverList.SourceName, megabytes, cls) with { Title = title, DateIsRelease = true };
        var graphics = Gpu("Intel(R) Arc(TM) Graphics", @"PCI\VEN_8086&DEV_7D55&REV_08", "32.0.101.6078", "2024-09-13", "Intel Corporation");
        return new Pc(
            Machine("LG Electronics", "17Z90S"),
            [
                new(Dev("Intel(R) AI Boost", "ComputeAccelerator", @"PCI\VEN_8086&DEV_7D1D&REV_04", "32.0.100.3104", "2024-10-25", "Intel Corporation")) { Newer = FromIntel("32.0.100.5600", "2026-11-19", 95.9, "ComputeAccelerator", "Intel\u00ae NPU Driver") },
                new(Dev("Intel(R) Wireless Bluetooth(R)", "Bluetooth", @"USB\VID_8087&PID_0033", "24.30.1.1", "2026-03-04", "Intel Corporation")) { Newer = FromIntel("24.90.0.3", "2026-12-08", 68.7, "Bluetooth", "Intel\u00ae Wireless Bluetooth\u00ae Drivers for Windows\u00ae 10 and Windows 11") },
                new(Dev("Realtek(R) Audio", "MEDIA", @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0298", "6.0.9629.1", "2024-01-16", "Realtek Semiconductor Corp.")) { Newer = New("6.0.9844.1", "2026-08-12", "Realtek Semiconductor Corp.", Catalog, 62.7) },
                .. UpToDateRows().Take(2),
                .. Plain(91),
            ],
            [
                new(graphics, new GpuDriverOffer { Vendor = GpuVendor.Intel, Channel = GpuChannel.Whql, Title = "Intel\u00ae Arc\u2122 Graphics", Version = "32.0.101.9261", Date = Day("2026-12-11"), SizeBytes = 901_207_632, ReleaseNotesUrl = new Uri("https://www.intel.com/content/www/us/en/download/785597/934965/intel-arc-graphics-windows.html") }, GpuUpdateState.UpdateAvailable) { NewVersion = "32.0.101.9261" },
            ])
        {
            Laptop = true,
        };
    }

    /// <summary>A run of nine drivers, as written by this version (with its run ID), the last ones cancelled.</summary>
    private static IEnumerable<HistoryEntry> LongRun()
    {
        const string Run = "20261125-181200-1";
        (string Name, string Class, string? From, string To, InstallResult Result, string? Message)[] rows =
        [
            ("Network Controller", "Net", null, "24.40.0.4", InstallResult.Installed, null),
            ("Intel(R) Wireless Bluetooth(R)", "Bluetooth", "24.40.0.3", "24.80.0.2", InstallResult.Installed, null),
            ("Intel(R) Serial IO GPIO Host Controller", "System", "30.100.2129.8", "30.100.2417.30", InstallResult.Installed, null),
            ("Intel(R) Serial IO I2C Host Controller", "System", "30.100.2129.8", "30.100.2417.30", InstallResult.Installed, null),
            ("Realtek High Definition Audio", "MEDIA", "6.0.9427.1", "6.0.9701.1", InstallResult.Failed, "no INF in the package lists HDAUDIO\\FUNC_01 for this system"),
            ("Intel(R) Management Engine Interface", "System", "2306.4.3.0", "2433.6.3.0", InstallResult.KeptCurrent, "Windows ranked the new driver as not better and kept the current one"),
            ("USB Audio Device", "MEDIA", "1.2.3.4", "1.3.0.1", InstallResult.Installed, GpuUpdaterProblem),
            ("Integrated Camera", "Camera", "10.0.22000.20315", "10.0.26100.20411", InstallResult.Failed, Updater.CancelledReason),
            ("ELAN Input Device", "HIDClass", "26.1.0.4", "26.8.1.2", InstallResult.Failed, Updater.CancelledReason),
        ];
        return rows.Select((r, i) =>
        {
            var entry = Past($"20261125-181200-{i + 1}", $"2026-11-25 18:{12 + i}", Dev(r.Name, r.Class, $@"PCI\PREVIEW&{i}", r.From, "2025-06-10"), r.From ?? "", r.To, r.Result, r.Message) with { Run = Run };
            return r.From is null
                ? entry with { Old = new HistoryDriver(null, null, null, null), New = entry.New with { Provider = "Intel Corporation" }, Kind = nameof(DeviceKind.Network) }
                : entry;
        });
    }

    private const string GpuUpdaterProblem = "Windows reports a problem with the device now (Code 10, the device cannot start). Restart Windows; if the problem stays, roll back this update";

    private static HistoryEntry Past(string id, string time, Device device, string from, string to, InstallResult result, string? message = null) => new(
        id,
        new DateTimeOffset(DateTime.ParseExact(time, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)),
        device.InstanceId,
        device.DisplayName,
        device.HardwareIds[0],
        new HistoryDriver(from, device.Driver?.Date, device.Driver?.Provider, "oem7.inf"),
        new HistoryDriver(to, device.Driver?.Date, device.Driver?.Provider, "oem12.inf"),
        id,
        $"{Catalog} 0f3c9a52-7c1d-4f0e-9a55-2d1c6b7e8f90",
        result,
        message,
        result == InstallResult.Installed ? 31 : null);

    /// <summary>Nothing to update in the list, but a new graphics driver.</summary>
    private static Pc UpToDatePc() => new(
        Machine("Micro-Star International Co., Ltd.", "MS-7D75"),
        [.. UpToDateRows(), .. Plain(71)],
        [new(Gpu("NVIDIA GeForce RTX 4070", @"PCI\VEN_10DE&DEV_2786&SUBSYS_40E51458&REV_A1", "32.0.16.2140", "2026-11-18", "NVIDIA"), Nvidia("621.47", "2026-12-09"), GpuUpdateState.UpdateAvailable)
        {
            NewVersion = "32.0.16.2147",
            Ending = new Ending(InstallResult.RebootRequired, Updater.RestartReason),
        }])
    {
        CardParts = [Dev("NVIDIA High Definition Audio", "MEDIA", @"HDAUDIO\FUNC_01&VEN_10DE&DEV_00A5", "1.4.2.6", "2026-01-10", "NVIDIA Corporation")],
    };

    /// <summary>Every state a graphics card can have, for the Graphics card tab. No real PC has all of these.</summary>
    private static Pc CardsPc()
    {
        static GpuDriverOffer Intel(string version, string date) =>
            new() { Vendor = GpuVendor.Intel, Channel = GpuChannel.Whql, Title = "Intel(R) Graphics", Version = version, Date = Day(date), SizeBytes = 611L << 20 };

        var refused = Gpu("AMD Radeon RX 7600M XT", @"PCI\VEN_1002&DEV_7480", "32.0.21025.1024", "2026-09-03", "Advanced Micro Devices, Inc.");
        return new Pc(
            Machine("ASUSTeK COMPUTER INC.", "ROG STRIX"),
            [.. UpToDateRows(), .. Plain(40)],
            [
                new(Gpu("Microsoft Basic Display Adapter", @"PCI\VEN_10DE&DEV_2786&SUBSYS_40E51458", "10.0.26100.1", "2006-06-21", "Microsoft"), Nvidia("621.47", "2026-12-09"), GpuUpdateState.NotInstalled) { NewVersion = "32.0.16.2147" },
                new(Gpu("AMD Radeon RX 6800 XT", @"PCI\VEN_1002&DEV_73BF", "32.0.21030.2001", "2026-10-07", "Advanced Micro Devices, Inc."), Amd("26.11.2", "2026-11-17"), GpuUpdateState.UpdateAvailable) { NewVersion = "32.0.21045.29003", AmdVersion = "26.10.1" },
                new(Gpu("NVIDIA GeForce RTX 4070", @"PCI\VEN_10DE&DEV_2786&SUBSYS_88E21043", "32.0.16.2147", "2026-12-09", "NVIDIA"), Nvidia("621.47", "2026-12-09"), GpuUpdateState.UpToDate),
                new(Gpu("NVIDIA GeForce RTX 4060", @"PCI\VEN_10DE&DEV_2882", "32.0.16.2147", "2026-12-09", "NVIDIA", problem: 43), Nvidia("621.47", "2026-12-09"), GpuUpdateState.UpToDate),
                new(Gpu("NVIDIA GeForce RTX 3050 Laptop GPU", @"PCI\VEN_10DE&DEV_25A2", "30.0.15.1169", "2022-03-07", "Acer Incorporated"), Nvidia("621.47", "2026-12-09"), GpuUpdateState.NoVendorDriver),
                new(refused, Amd("26.11.1", "2026-11-05"), GpuUpdateState.NotAnUpdateForThisCard) { AmdVersion = "26.8.2", Earlier = Past("20261210-181200-1", "2026-12-10 18:12", refused, "32.0.21025.1024", "32.0.21045.1001", InstallResult.KeptCurrent) },
                new(Gpu("Intel(R) UHD Graphics 770", @"PCI\VEN_8086&DEV_4680", "32.0.101.6913", "2026-06-04", "Intel Corporation"), Intel("32.0.101.6913", "2026-06-04"), GpuUpdateState.UpToDate),
                new(Gpu("Intel(R) Arc(TM) A370M Graphics", @"PCI\VEN_8086&DEV_5693", "32.0.101.6325", "2026-01-11", "Intel Corporation"), Intel("32.0.101.6913", "2026-06-04"), GpuUpdateState.CardSpecificDriver),
                new(Gpu("Intel(R) HD Graphics 4600", @"PCI\VEN_8086&DEV_0412", "20.19.15.5171", "2020-10-19", "Intel Corporation"), null, null),
                new(Gpu("NVIDIA GeForce GTX 750", @"PCI\VEN_10DE&DEV_1381", "32.0.15.8180", "2025-11-18", "NVIDIA"), null, null),
                new(Gpu("AMD Radeon RX 9070 XT", @"PCI\VEN_1002&DEV_7550", "32.0.21045.29003", "2026-11-17", "Advanced Micro Devices, Inc."), Amd("26.11.2", "2026-11-25") with { InternalBuild = "25.10.46.01-261120a" }, GpuUpdateState.UpdateAvailable) { NewVersion = "32.0.21046.1001", AmdVersion = "26.11.2", AmdBuild = "25.10.45.29-261112a" },
                new(Gpu("AMD Radeon RX 580", @"PCI\VEN_1002&DEV_67DF", "31.0.21921.1000", "2026-03-02", "Advanced Micro Devices, Inc."), Amd("26.11.2", "2026-11-17"), GpuUpdateState.Unknown),
                new(Gpu("NVIDIA GeForce RTX 5080", @"PCI\VEN_10DE&DEV_2C02", "32.0.16.2140", "2026-11-18", "NVIDIA"), null, null) { Error = "the vendor did not answer (HTTP 503)" },
            ])
        {
            Laptop = true,
            History =
            [
                AmdPast("20261020-200000-1", "2026-10-20 20:00", "32.0.21025.1024", "26.8.2", "32.0.21030.2001", "26.10.1"),
                AmdPast("20251202-211500-1", "2025-12-02 21:15", "32.0.21030.2001", "26.10.1", "32.0.21030.2009", "26.10.1"),
            ],
        };

        static HistoryEntry AmdPast(string id, string time, string from, string fromRelease, string to, string toRelease)
        {
            var entry = Past(id, time, Gpu("AMD Radeon RX 6800 XT", @"PCI\VEN_1002&DEV_73BF", from, "2026-10-07", "Advanced Micro Devices, Inc."), from, to, InstallResult.Installed);
            return entry with { Old = entry.Old with { Release = fromRelease }, New = entry.New with { Release = toRelease }, Source = "AMD Software: Adrenalin Edition " + toRelease };
        }
    }

    /// <summary>Two AMD cards of one model from different brands: one tick and one download for both.</summary>
    /// <param name="newerTwin">One of them has a newer driver than the offered one, so neither gets it.</param>
    private static Pc TwinsPc(bool newerTwin)
    {
        var offer = Amd("26.11.2", "2026-11-25") with { InternalBuild = "25.10.46.01-261120a" };
        static Device Twin(string board, string version, string date) =>
            Gpu("AMD Radeon RX 6800 XT", $@"PCI\VEN_1002&DEV_73BF&SUBSYS_{board}&REV_C1", version, date, "Advanced Micro Devices, Inc.");
        return new Pc(
            Machine("ASUSTeK COMPUTER INC.", "ROG STRIX"),
            [.. UpToDateRows(), .. Plain(40)],
            [
                new(Twin("0E3A1002", "32.0.21030.2001", "2026-10-07"), offer, GpuUpdateState.UpdateAvailable) { NewVersion = "32.0.21046.1001", AmdVersion = "26.10.1", AmdBuild = "25.10.30.02-261002a" },
                newerTwin
                    ? new(Twin("23991EAE", "32.0.21050.1001", "2026-12-15"), offer, GpuUpdateState.UpToDate) { AmdVersion = "26.12.1", AmdBuild = "25.20.01.01-261210a" }
                    : new(Twin("23991EAE", "32.0.21025.1024", "2026-09-03"), offer, GpuUpdateState.UpdateAvailable) { NewVersion = "32.0.21046.1001", AmdVersion = "26.8.2", AmdBuild = "25.10.25.01-260820a" },
            ]);
    }

    /// <summary>Two NVIDIA cards: one tick and one download for both, or, when NVIDIA has an older branch for one of them, a button for each.</summary>
    private static Pc TwoNvidiaPc(bool oneFile) => new(
        Machine("ASUSTeK COMPUTER INC.", "ROG STRIX"),
        [.. UpToDateRows(), .. Plain(40)],
        [
            new(Gpu("NVIDIA GeForce RTX 4070", @"PCI\VEN_10DE&DEV_2786&SUBSYS_40E51458&REV_A1", "32.0.16.2140", "2026-11-18", "NVIDIA"), Nvidia("621.47", "2026-12-09"), GpuUpdateState.UpdateAvailable) { NewVersion = "32.0.16.2147" },
            oneFile
                ? new(Gpu("NVIDIA GeForce RTX 3060", @"PCI\VEN_10DE&DEV_2504&SUBSYS_88771043&REV_A1", "32.0.16.2140", "2026-11-18", "NVIDIA"), Nvidia("621.47", "2026-12-09"), GpuUpdateState.UpdateAvailable) { NewVersion = "32.0.16.2147" }
                : new(Gpu("NVIDIA GeForce GTX 1060 6GB", @"PCI\VEN_10DE&DEV_1C03&SUBSYS_61633842&REV_A1", "32.0.15.8180", "2025-11-18", "NVIDIA"), Nvidia("582.28", "2026-10-13"), GpuUpdateState.UpdateAvailable) { NewVersion = "32.0.15.8228" },
        ]);

    private static GpuDriverOffer Amd(string version, string date) => new()
    {
        Vendor = GpuVendor.Amd,
        Channel = GpuChannel.Recommended,
        Title = "AMD Software: Adrenalin Edition",
        Version = version,
        Date = Day(date),
        DownloadUrl = new Uri("https://drivers.amd.com/drivers/preview.exe"),
        SizeBytes = 872L << 20,
        ReleaseNotesUrl = new Uri("https://www.amd.com/en/resources/support-articles/release-notes/preview.html"),
    };

    /// <summary>Internet, and several sources that gave nothing, each for another reason; no update from the others.</summary>
    private static Pc FailuresPc()
    {
        var pc = NewPc();
        return pc with
        {
            Maker = DellCatalog.SourceName,
            Failures =
            [
                new(DriverCandidate.WindowsUpdateSourceName, SourceProblem.TurnedOff) { Technical = "Windows Update search failed (0x80070422)\nCOMException (0x80070422): The service cannot be started, either because it is disabled or because it has no enabled devices associated with it." },
                new(DellCatalog.SourceName, SourceProblem.NoAnswer) { Technical = "Download failed: https://downloads.dell.com/catalog/CatalogIndexPC.cab\nHttpRequestException: No such host is known. (downloads.dell.com:443)" },
                new(MicrosoftUpdateCatalogSource.SourceName, SourceProblem.ServerError, 4) { Technical = "Microsoft Update Catalog answered 500 for https://www.catalog.update.microsoft.com/Search.aspx?q=PCI%5CVEN_8086" },
                new(IntelDriverList.SourceName, SourceProblem.Unreadable) { Technical = "Intel's driver list has an unexpected format: 'S' is an invalid start of a value." },
            ],
            Rows = [.. pc.Rows.Select(r => new Row(r.Device) { Current = true })],
            Cards = [.. pc.Cards.Select(c => c with { Offer = null, State = null, Error = "NVIDIA answered 503 for https://gfwsl.geforce.com/services_toolkit" })],
        };
    }

    /// <summary>No internet: every source fails.</summary>
    private static Pc OfflinePc()
    {
        const string NoHost = "No such host is known. (www.catalog.update.microsoft.com:443)";
        var pc = NewPc();
        return pc with
        {
            Offline = true,
            WindowsUpdateError = "Windows Update search failed: 0x8024402C",
            Rows = [.. pc.Rows.Select(r => new Row(r.Device) { Error = NoHost })],
            Cards = [.. pc.Cards.Select(c => c with { Offer = null, State = null, Error = "No such host is known. (gfwsl.geforce.com:443)" })],
        };
    }
}
#endif
