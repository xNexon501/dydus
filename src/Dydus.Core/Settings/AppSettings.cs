using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using Dydus.Core.Drivers;
using Dydus.Core.Gpu;

namespace Dydus.Core.Settings;

[JsonConverter(typeof(UiLanguageConverter))]
public enum UiLanguage
{
    /// <summary>The language Windows is in when DYDUŚ has it, English otherwise.</summary>
    Windows,

    English,

    Polish,

    Russian,
}

public static class UiLanguages
{
    /// <summary>
    /// The language to show for this setting: never <see cref="UiLanguage.Windows"/>, for that one
    /// <paramref name="windowsLanguage"/> decides.
    /// </summary>
    public static UiLanguage Shown(this UiLanguage setting, CultureInfo windowsLanguage)
    {
        ArgumentNullException.ThrowIfNull(windowsLanguage);
        return setting != UiLanguage.Windows ? setting : windowsLanguage.TwoLetterISOLanguageName switch
        {
            "pl" => UiLanguage.Polish,
            "ru" => UiLanguage.Russian,
            _ => UiLanguage.English,
        };
    }
}

/// <summary>
/// A language this version does not know is read as <see cref="UiLanguage.Windows"/>. WHY: it was chosen in a newer DYDUŚ on the same
/// PC (the installed and the portable one share the file), and the ignored updates must not be lost because of it.
/// </summary>
internal sealed class UiLanguageConverter : JsonConverter<UiLanguage>
{
    public override UiLanguage Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var language = reader.TokenType switch
        {
            JsonTokenType.String => Enum.TryParse(reader.GetString(), ignoreCase: true, out UiLanguage named) ? named : UiLanguage.Windows,
            JsonTokenType.Number => reader.TryGetInt32(out int number) ? (UiLanguage)number : UiLanguage.Windows,
            _ => throw new JsonException("The language is neither a name nor a number."),
        };
        return Enum.IsDefined(language) ? language : UiLanguage.Windows;
    }

    public override void Write(Utf8JsonWriter writer, UiLanguage value, JsonSerializerOptions options)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteStringValue(value.ToString());
    }
}

/// <summary>An update the user does not want offered: every update for a device, or one offered version on it.</summary>
/// <param name="DeviceInstanceId">The device the rule is for.</param>
/// <param name="DeviceName">Shown in the settings list, also when the device is gone.</param>
/// <param name="Version">Null: every update for the device. Otherwise only an offer with exactly this version.</param>
public sealed record IgnoredUpdate(string DeviceInstanceId, string DeviceName, string? Version)
{
    public bool Matches(DeviceUpdateCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);

        // WHY only a rule for the whole device: a version rule is about the driver, and an add-on has versions of its own.
        if (check.MissingAddons.Count > 0)
        {
            return Version is null && SameDevice(check.Device.InstanceId);
        }

        return check.Best is { } best
            ? Matches(check.Device.InstanceId, best.Candidate.Version.ToString())
            : Version is null && SameDevice(check.Device.InstanceId);
    }

    /// <summary>Whether the rule hides <paramref name="version"/> offered for the device <paramref name="deviceInstanceId"/>.</summary>
    public bool Matches(string deviceInstanceId, string version) =>
        SameDevice(deviceInstanceId) && (Version is null || Version == version);

    private bool SameDevice(string deviceInstanceId) =>
        string.Equals(deviceInstanceId, DeviceInstanceId, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// <paramref name="rules"/> with <paramref name="rule"/> added. A rule for the whole device replaces the device's
    /// version rules (they say less); a rule that is already covered is not added and the same list is returned.
    /// </summary>
    public static IReadOnlyList<IgnoredUpdate> Add(IReadOnlyList<IgnoredUpdate> rules, IgnoredUpdate rule)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(rule);
        if (rules.Any(r => r.SameDevice(rule.DeviceInstanceId) && (r.Version is null || r.Version == rule.Version)))
        {
            return rules;
        }

        var rest = rule.Version is null ? rules.Where(r => !r.SameDevice(rule.DeviceInstanceId)) : rules;
        return [.. rest, rule];
    }

    /// <summary><paramref name="rules"/> without <paramref name="rule"/> (device compared without case).</summary>
    public static IReadOnlyList<IgnoredUpdate> Remove(IReadOnlyList<IgnoredUpdate> rules, IgnoredUpdate rule)
    {
        ArgumentNullException.ThrowIfNull(rules);
        ArgumentNullException.ThrowIfNull(rule);
        return [.. rules.Where(r => !(r.SameDevice(rule.DeviceInstanceId) && r.Version == rule.Version))];
    }
}

/// <summary>Settings shared by the app and the CLI.</summary>
/// <param name="SelectStorageDrivers">
/// Storage controller updates are selected like the others (by default, by "Select all" and by a CLI update
/// without a device list). Off by default: a wrong storage driver can stop Windows from starting.
/// </param>
/// <param name="NvidiaChannel">NVIDIA release channel on the Graphics card tab: Game Ready or Studio.</param>
/// <param name="AmdChannel">AMD release channel on the Graphics card tab: Recommended or Optional.</param>
/// <param name="BackgroundOfferAnswered">
/// The results screen's "Check for updates in the background?" bar was answered (Turn on, No thanks or closed), so it
/// is not shown again. Missing in files written before it existed (= not answered).
/// </param>
/// <param name="InstallOfferAnswered">
/// The portable app's bar offering the installed form was answered (No thanks or closed). WHY apart from
/// <paramref name="BackgroundOfferAnswered"/>: both forms share this file, and declining the install must not hide the
/// installed app's background check offer later.
/// </param>
/// <param name="NvidiaOptions">What is ticked under "Advanced options" of NVIDIA cards. Missing = nothing.</param>
/// <param name="AmdOptions">The same for AMD cards.</param>
/// <param name="UpdatingTo">The version an update of DYDUŚ was started to; the next start says what came of it and clears it.</param>
/// <param name="ClosedRelease">The version whose "is available" line in the results was closed: only a newer one is shown again.</param>
public sealed record AppSettings(
    int SchemaVersion,
    UiLanguage Language,
    bool SelectStorageDrivers,
    IReadOnlyList<IgnoredUpdate> Ignored,
    GpuChannel NvidiaChannel = GpuChannel.GameReady,
    GpuChannel AmdChannel = GpuChannel.Recommended,
    bool BackgroundOfferAnswered = false,
    bool InstallOfferAnswered = false,
    IReadOnlyList<GpuOption>? NvidiaOptions = null,
    IReadOnlyList<GpuOption>? AmdOptions = null,
    string? UpdatingTo = null,
    string? ClosedRelease = null)
{
    public const int CurrentSchemaVersion = 1;

    /// <summary>WHY a limit: the file is read by an elevated process; a huge file is not ours.</summary>
    public const long MaxFileBytes = 1024 * 1024;

    private static readonly SettingsJsonContext _context = new(new JsonSerializerOptions(SettingsJsonContext.Default.Options)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });

    public static AppSettings Default { get; } = new(CurrentSchemaVersion, UiLanguage.Windows, false, []);

    /// <summary>The rule that hides this update, or null. Only updates can be ignored.</summary>
    public IgnoredUpdate? IgnoreRuleFor(DeviceUpdateCheck check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return check is { Status: UpdateStatus.UpdateAvailable, Best: not null }
            ? Ignored.FirstOrDefault(r => r.Matches(check))
            : null;
    }

    /// <summary>
    /// Adds <paramref name="rule"/>. A rule for the whole device replaces the device's version rules (they say less);
    /// a version rule is not added when the whole device is already ignored.
    /// </summary>
    public AppSettings Ignore(IgnoredUpdate rule)
    {
        var rules = IgnoredUpdate.Add(Ignored, rule);
        return ReferenceEquals(rules, Ignored) ? this : this with { Ignored = rules };
    }

    public AppSettings StopIgnoring(IgnoredUpdate rule) => this with { Ignored = IgnoredUpdate.Remove(Ignored, rule) };

    /// <summary>The advanced options chosen for <paramref name="vendor"/>'s graphics cards.</summary>
    public IReadOnlyList<GpuOption> OptionsFor(GpuVendor vendor) =>
        GpuOptions.Chosen(vendor, vendor == GpuVendor.Nvidia ? NvidiaOptions : AmdOptions);

    /// <summary>
    /// These settings with <paramref name="option"/> ticked or not for <paramref name="vendor"/>'s graphics cards. A setting
    /// of the whole PC is one tick for all of them. WHY: an update takes back what is not ticked, so the other card's would.
    /// </summary>
    public AppSettings WithOption(GpuVendor vendor, GpuOption option, bool chosen)
    {
        bool everywhere = GpuOptions.For(GpuVendor.Nvidia).Contains(option) && GpuOptions.For(GpuVendor.Amd).Contains(option)
            && GpuSetting.Of(option)?.Place == GpuSettingPlace.Machine;
        return this with
        {
            NvidiaOptions = everywhere || vendor == GpuVendor.Nvidia ? Next(GpuVendor.Nvidia) : NvidiaOptions,
            AmdOptions = everywhere || vendor == GpuVendor.Amd ? Next(GpuVendor.Amd) : AmdOptions,
        };

        IReadOnlyList<GpuOption> Next(GpuVendor v)
        {
            var others = OptionsFor(v).Where(o => o != option);
            return GpuOptions.Chosen(v, chosen ? others.Append(option) : others);
        }
    }

    public string Serialize() => JsonSerializer.Serialize(this, _context.AppSettings);

    public static AppSettings Deserialize(string json)
    {
        var settings = JsonSerializer.Deserialize(json, _context.AppSettings) ?? throw new InvalidDataException("The settings file is empty.");
        if (settings.SchemaVersion != CurrentSchemaVersion)
        {
            throw new InvalidDataException($"Unsupported settings schema version {settings.SchemaVersion}.");
        }

        if (settings.NvidiaChannel is not (GpuChannel.GameReady or GpuChannel.Studio)
            || settings.AmdChannel is not (GpuChannel.Recommended or GpuChannel.Optional)
            || (settings.NvidiaOptions ?? []).Concat(settings.AmdOptions ?? []).Any(o => !Enum.IsDefined(o))
            || settings.Ignored is null
            || settings.Ignored.Any(r => string.IsNullOrEmpty(r?.DeviceInstanceId)))
        {
            throw new InvalidDataException("The settings file has invalid values.");
        }

        return settings;
    }

    /// <summary>The settings in <paramref name="path"/>, or the defaults when the file doesn't exist yet.</summary>
    public static AppSettings Load(string path)
    {
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            return Default;
        }

        return info.Length > MaxFileBytes
            ? throw new InvalidDataException($"'{path}' is larger than {MaxFileBytes} bytes, not a settings file.")
            : Deserialize(File.ReadAllText(path));
    }

    /// <summary>Writes to a temporary file next to <paramref name="path"/> and replaces it, so a crash never leaves half a file.</summary>
    public void Save(string path)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, Serialize());
        File.Move(temp, path, overwrite: true);
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    NewLine = "\n",
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    UseStringEnumConverter = true)]
[JsonSerializable(typeof(AppSettings))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
