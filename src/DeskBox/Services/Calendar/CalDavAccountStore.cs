using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using DeskBox.Platform;

namespace DeskBox.Services.Calendar;

/// <summary>
/// CalDAV account for the Glance calendar. Password never lands in
/// <c>settings.json</c> (that file is mirrored by the cloud backup transport);
/// it is stored DPAPI-encrypted in its own file under the data directory.
/// </summary>
public sealed record CalDavAccountSettings
{
    public string ServerUrl { get; init; } = string.Empty;

    public string Username { get; init; } = string.Empty;

    public string CalendarPath { get; init; } = "/yuyu/personal/";

    public string ConflictPath { get; init; } = "/yuyu/conflicts/";

    /// <summary>SHA-256 of the server certificate (trust on first use, then pin).</summary>
    public string CertFingerprint { get; init; } = string.Empty;

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(ServerUrl)
        && !string.IsNullOrWhiteSpace(Username);

    public string NormalizedBaseUrl =>
        string.IsNullOrWhiteSpace(ServerUrl) ? string.Empty : ServerUrl.TrimEnd('/');

    public string NormalizedCalendarPath =>
        "/" + (CalendarPath ?? "/yuyu/personal/").Trim('/') + "/";

    public string NormalizedConflictPath =>
        "/" + (ConflictPath ?? "/yuyu/conflicts/").Trim('/') + "/";
}

[JsonSourceGenerationOptions(
    GenerationMode = JsonSourceGenerationMode.Metadata,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    WriteIndented = true)]
[JsonSerializable(typeof(CalDavAccountSettings))]
internal sealed partial class CalDavAccountJsonContext : JsonSerializerContext;

/// <summary>Reads/writes the account document plus the DPAPI-protected password.</summary>
public sealed class CalDavAccountStore
{
    private readonly string _directory;

    public CalDavAccountStore(string? dataDirectory = null)
    {
        _directory = Path.Combine(
            string.IsNullOrWhiteSpace(dataDirectory)
                ? DeskBoxDataPathService.Current.DataDirectory
                : dataDirectory,
            "calendar");
    }

    public string AccountFilePath => Path.Combine(_directory, "account.json");

    public string PasswordFilePath => Path.Combine(_directory, "password.bin");

    public CalDavAccountSettings Load()
    {
        try
        {
            if (!File.Exists(AccountFilePath))
            {
                return new CalDavAccountSettings();
            }

            string json = File.ReadAllText(AccountFilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize(json, CalDavAccountJsonContext.Default.CalDavAccountSettings)
                ?? new CalDavAccountSettings();
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return new CalDavAccountSettings();
        }
    }

    public void Save(CalDavAccountSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Directory.CreateDirectory(_directory);
        string json = JsonSerializer.Serialize(settings, CalDavAccountJsonContext.Default.CalDavAccountSettings);
        WriteAtomic(AccountFilePath, json);
    }

    public string ReadPassword()
    {
        try
        {
            if (!File.Exists(PasswordFilePath))
            {
                return string.Empty;
            }

            string protectedBase64 = File.ReadAllText(PasswordFilePath, Encoding.UTF8).Trim();
            return string.IsNullOrEmpty(protectedBase64)
                ? string.Empty
                : DpapiSecretProtector.UnprotectBase64ToUtf8(protectedBase64);
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or UnauthorizedAccessException)
        {
            return string.Empty;
        }
    }

    public void SavePassword(string password)
    {
        Directory.CreateDirectory(_directory);
        string protectedBase64 = string.IsNullOrEmpty(password)
            ? string.Empty
            : DpapiSecretProtector.ProtectUtf8ToBase64(password);
        WriteAtomic(PasswordFilePath, protectedBase64);
    }

    private static void WriteAtomic(string path, string content)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, content, new UTF8Encoding(false));
        File.Move(temp, path, overwrite: true);
    }
}
