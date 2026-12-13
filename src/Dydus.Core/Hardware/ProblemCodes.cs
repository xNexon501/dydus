namespace Dydus.Core.Hardware;

/// <summary>
/// Device Manager problem codes (<c>CM_PROB_*</c>). Source: Microsoft Learn, "Device Manager error messages".
/// </summary>
public static class ProblemCodes
{
    public const uint RestartRequired = 14;

    public const uint Disabled = 22;

    public const uint FailedInstall = 28;

    public const uint DisabledInFirmware = 29;

    /// <summary>CM_PROB_NEED_CLASS_CONFIG: Windows is still setting up the device's class configuration (passes by itself).</summary>
    public const uint NeedClassConfig = 56;

    private static readonly Dictionary<uint, string> _descriptions = new()
    {
        [1] = "device is not configured correctly",
        [3] = "out of memory",
        [9] = "invalid data",
        [10] = "device cannot start",
        [12] = "not enough free resources",
        [14] = "restart required",
        [16] = "cannot identify all resources",
        [18] = "reinstall the drivers",
        [19] = "registry configuration is incomplete or damaged",
        [21] = "device is being removed",
        [22] = "device is disabled",
        [24] = "device is not present or not working",
        [28] = "drivers are not installed",
        [29] = "disabled in firmware",
        [31] = "driver could not be loaded",
        [32] = "driver service is disabled",
        [33] = "cannot determine required resources",
        [34] = "cannot determine settings",
        [35] = "firmware does not describe the device",
        [36] = "IRQ translation failed",
        [37] = "driver returned a failure",
        [38] = "previous driver instance is still loaded",
        [39] = "driver is corrupted or missing",
        [40] = "driver service registry key is invalid",
        [41] = "driver loaded but device not found",
        [42] = "duplicate device",
        [43] = "device reported a problem",
        [44] = "device was shut down by an application or service",
        [45] = "device is not connected",
        [46] = "Windows is shutting down",
        [47] = "prepared for safe removal",
        [48] = "driver is blocked",
        [49] = "system registry is too large",
        [50] = "cannot apply all properties",
        [51] = "waiting on another device",
        [52] = "driver signature cannot be verified",
        [53] = "reserved by the kernel debugger",
        [54] = "device is being reset",
        [55] = "console is locked",
        [56] = "waiting for class configuration",
        [57] = "guest assignment failed",
    };

    /// <summary>
    /// Codes whose fix, per Microsoft Learn's per-code pages ("CM_PROB_..."), is to install, update or reinstall the
    /// driver: 1, 10, 18, 28, 31, 37, 39, 40, 48, 52 (checked 2026-11-29). Not 22 (enable the device), 41 or 43
    /// (reinstall the device), 45 (not connected) and the rest (resources, restart, hardware).
    /// WHY a list and not "any problem code": a disabled or unplugged device must not show up as "missing a driver".
    /// </summary>
    private static readonly HashSet<uint> _driverProblems = [1, 10, 18, 28, 31, 37, 39, 40, 48, 52];

    /// <summary>The device's problem is fixed by a (new) driver.</summary>
    public static bool IsDriverProblem(uint? code) => code is { } c && _driverProblems.Contains(c);

    /// <summary>
    /// The device does not work. WHY not any code: a disabled device is the user's choice, and a needed restart or the
    /// class configuration pass; none of them says anything about the driver.
    /// </summary>
    public static bool MeansNotWorking(uint? code) => code is not (null or Disabled or RestartRequired or NeedClassConfig);

    /// <summary>e.g. "Code 28: drivers are not installed".</summary>
    public static string Describe(uint code) =>
        _descriptions.TryGetValue(code, out var text) ? $"Code {code}: {text}" : $"Code {code}";
}
