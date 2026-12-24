using Dydus.Core.Logging;

namespace Dydus.Core.Tests.Logging;

public class WindowsInstallLogTests
{
    /// <summary>As Windows 11 wrote it, with made-up device and folder names.</summary>
    private const string Refused = """
        >>>  [Device Install (UpdateDriverForPlugAndPlayDevices) - USB\VID_1234&PID_0001]
        >>>  Section start 2026/12/20 20:35:25.934
              cmd: "C:\Users\Anna Nowak\Downloads\dydus.exe"
             ndv: INF path: C:\Users\Anna Nowak\AppData\Local\Temp\x\net.inf
             ndv: Install flags: 0x00000004
             dvs: {Driver Setup Update Device: USB\VID_1234&PID_0001\00E04C239987} 20:35:25.988
             dvs:      {Driver Setup Import Driver Package: C:\ProgramData\Dydus\work\x\net.inf} 20:35:25.957
             utl:      {Select Drivers - USB\VID_1234&PID_0001\00E04C239987} 20:35:25.988
             utl:                Driver INF     - oem18.inf (C:\Windows\System32\DriverStore\FileRepository\net.inf_amd64_f93f517114dadc45\net.inf)
             utl:                Driver Rank    - 00FF0000
             utl:                Signer Score   - WHQL (0D000005)
             dvi:                Parent Device: BTHENUM\{00001101-0000-1000-8000-00805f9b34fb}_LOCALMFG&0000\7&1574e544&0&A1B2C3D4E5F6_0000000D
             dvi:                Service binary: SYSTEM32\DRIVERS\bthmodem.sys
        !    dvs:           No better matching drivers found for device 'USB\VID_1234&PID_0001\00E04C239987'.
        <<<  Section end 2026/12/20 20:35:26.208
        <<<  [Exit status: FAILURE(0x00000103)]
        """;

    private static string Section(string title, string status, params string[] body) =>
        string.Join("\r\n", [$">>>  [{title}]", ">>>  Section start 2026/12/20 20:35:25.934", .. body, "<<<  Section end 2026/12/20 20:35:26.208", $"<<<  [Exit status: {status}]", "", ""]);

    [Fact]
    public void AFailedInstall_IsKept_WithoutWhatNamesThePcOrItsUser()
    {
        string text = WindowsInstallLog.Pick(Refused);

        Assert.StartsWith(@">>>  [Device Install (UpdateDriverForPlugAndPlayDevices) - USB\VID_1234&PID_0001]", text, StringComparison.Ordinal);
        Assert.EndsWith("<<<  [Exit status: FAILURE(0x00000103)]", text, StringComparison.Ordinal);
        Assert.Contains(@"No better matching drivers found for device 'USB\VID_1234&PID_0001\...'.", text, StringComparison.Ordinal);
        Assert.Contains(@"INF path: %USERPROFILE%\AppData\Local\Temp\x\net.inf", text, StringComparison.Ordinal);
        Assert.Contains(@"(C:\Windows\System32\DriverStore\FileRepository\net.inf_amd64_f93f517114dadc45\net.inf)", text, StringComparison.Ordinal);
        Assert.Contains(@"SYSTEM32\DRIVERS\bthmodem.sys", text, StringComparison.Ordinal);
        Assert.Contains(@"Parent Device: BTHENUM\{00001101-0000-1000-8000-00805f9b34fb}_LOCALMFG&0000\...", text, StringComparison.Ordinal);
        Assert.DoesNotContain("Anna", text, StringComparison.Ordinal);
        Assert.DoesNotContain("cmd:", text, StringComparison.Ordinal);
        Assert.DoesNotContain("00E04C239987", text, StringComparison.Ordinal);
        Assert.DoesNotContain("A1B2C3D4E5F6", text, StringComparison.Ordinal);
    }

    [Fact]
    public void OnlyTheSectionsThatFailed()
    {
        string text = WindowsInstallLog.Pick(
            Section("Copy Driver Package - a.inf", "SUCCESS")
            + Section("Device Install (DiInstallDriver) - b.inf", "SUCCESS", "!    dvi: a warning")
            + Section("Device Install (DiInstallDriver) - c.inf", "FAILURE(0xe0000235)")
            + Section("Device Install (Hardware initiated) - d", "SUCCESS", "!!!  dvi: Device not started: Device has problem: 0x34: CM_PROB_UNSIGNED_DRIVER."));

        Assert.DoesNotContain("a.inf", text, StringComparison.Ordinal);
        Assert.DoesNotContain("b.inf", text, StringComparison.Ordinal);
        Assert.Contains("c.inf", text, StringComparison.Ordinal);
        Assert.Contains("CM_PROB_UNSIGNED_DRIVER", text, StringComparison.Ordinal);
    }

    /// <summary>Windows can say "installed" and keep the old driver; then only a warning tells why.</summary>
    [Fact]
    public void NothingFailed_TheInstallsWithAWarning()
    {
        string text = WindowsInstallLog.Pick(
            Section("Delete Device - x", "SUCCESS", "!    dvi: not this one")
            + Section("Device Install (DiInstallDriver) - b.inf", "SUCCESS", "!    dvi: a warning")
            + Section("Device Install (DiInstallDriver) - c.inf", "SUCCESS"));

        Assert.Contains("b.inf", text, StringComparison.Ordinal);
        Assert.DoesNotContain("c.inf", text, StringComparison.Ordinal);
        Assert.DoesNotContain("not this one", text, StringComparison.Ordinal);
    }

    [Fact]
    public void ASectionThatWasCutOff_CountsAsFailed() =>
        Assert.Contains("c.inf", WindowsInstallLog.Pick(">>>  [Device Install (DiInstallDriver) - c.inf]\r\n     dvi: working\r\n"), StringComparison.Ordinal);

    [Fact]
    public void ALongSection_KeepsItsStartItsEndAndItsWarnings()
    {
        string[] body = [.. Enumerable.Range(0, 500).Select(i => i == 100 ? "!    flq: file missing" : $"     dvi: line {i}")];

        string[] lines = WindowsInstallLog.Pick(Section("Device Install (DiInstallDriver) - c.inf", "FAILURE(0x00000002)", body)).Split('\n');

        Assert.Equal("     dvi: line 3", lines[5]);
        Assert.Equal(["...", "!    flq: file missing", "..."], lines[6..9]);
        Assert.Equal("     dvi: line 499", lines[^3]);
        Assert.Equal(6 + 3 + 30, lines.Length);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[Device Install Log]\r\n     OS Version = 10.0.26300\r\n")]
    public void NothingAboutAnInstall_IsEmpty(string text) => Assert.Equal("", WindowsInstallLog.Pick(text));
}
