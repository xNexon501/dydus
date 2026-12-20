using System.Diagnostics;
using Dydus.Core.Hardware;
using Dydus.Windows.Trust;

namespace Dydus.Windows;

/// <summary>
/// NVIDIA's own switch for Ansel: <c>NvCamera\NvCameraEnable.exe</c> in the installed driver. Its usage text (621.47):
/// <c>NvCameraEnable {|on|off|...}</c>; without an argument it prints the state, 1 or 0. WHY the tool and not its values in
/// the registry: they are not documented. Needs an elevated process.
/// </summary>
public static class AnselTool
{
    /// <summary>It only changes a setting, so anything near this long is stuck.</summary>
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(20);

    /// <summary>Whether Ansel is on.</summary>
    /// <exception cref="IOException">The tool is not there, is not NVIDIA's, or gave no clear answer.</exception>
    public static bool IsOn(Device card)
    {
        var (code, output) = Run(card, null);
        return ParseState(code, output)
            ?? throw new IOException($"NVIDIA's tool did not say whether Ansel is on (code {code}{(output.Length > 0 ? $": {output}" : "")})");
    }

    /// <summary>Turns Ansel on or off. WHY no result: only <see cref="IsOn"/> afterwards tells; the tool ended with 0 in a VM where it changed nothing.</summary>
    /// <exception cref="IOException">See <see cref="IsOn"/>.</exception>
    public static void Set(Device card, bool on) => Run(card, on ? "on" : "off");

    internal static bool? ParseState(int exitCode, string output) => (exitCode, output) switch
    {
        (0, "1") => true,
        (0, "0") => false,
        _ => null,
    };

    private static (int Code, string Output) Run(Device card, string? argument)
    {
        string tool = Find(card);
        var start = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            WorkingDirectory = Path.GetDirectoryName(tool)!,
        };
        if (argument is not null)
        {
            start.ArgumentList.Add(argument);
        }

        try
        {
            using var process = Process.Start(start) ?? throw new IOException("NVIDIA's tool for Ansel did not start");
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(_timeout))
            {
                process.Kill(entireProcessTree: true);
                throw new IOException("NVIDIA's tool for Ansel did not answer");
            }

            string text = output.Wait(_timeout) ? output.Result.Trim() : "";
            return (process.ExitCode, text.Length > 200 ? text[..200] : text);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new IOException($"NVIDIA's tool for Ansel could not be run: {ex.Message}", ex);
        }
    }

    /// <summary>The tool next to the card's installed driver, its signature checked: it runs with admin rights.</summary>
    private static string Find(Device card)
    {
        ArgumentNullException.ThrowIfNull(card);
        string folder;
        try
        {
            folder = card.Driver?.InfPath is { } inf ? Path.GetDirectoryName(DriverBackup.DriverStoreInf(inf))! : throw new IOException("the card has no driver");
        }
        catch (System.ComponentModel.Win32Exception ex)
        {
            throw new IOException(ex.Message, ex);
        }

        string tool = Path.Combine(folder, "NvCamera", "NvCameraEnable.exe");
        if (!File.Exists(tool))
        {
            throw new IOException("this driver has no Ansel");
        }

        var signature = SignatureVerifier.VerifyFile(tool);
        return !signature.IsTrusted ? throw new IOException($"the signature of NVIDIA's tool for Ansel is {signature.Describe()}")
            : ExpectedSigner.Nvidia.Mismatch(signature.Chain) is { } mismatch ? throw new IOException($"the tool for Ansel is not signed by NVIDIA: {mismatch}")
            : tool;
    }
}
