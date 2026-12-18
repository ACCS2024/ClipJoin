using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipJoin.Services;

public class AppSettings
{
    public const string DefaultModel = "deepseek-v3";

    // Users choose their own service before any API request can be sent.
    public string ApiEndpoint { get; set; } = "";
    [JsonIgnore]
    public string ApiKey { get; set; } = "";
    public string Model { get; set; } = DefaultModel;
    public bool CompressCovers { get; set; } = true;
    public bool KeepSourceSizes { get; set; } = true;
    public int MaxConcurrentGroups { get; set; }
    public ConflictResolution DefaultConflictResolution { get; set; } = ConflictResolution.Ask;

    private static readonly string SettingsFile = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "ClipJoin", "settings.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    // A conflict preference can be saved even if a different Windows user protected the key.
    private string? _unreadableKey;
    private string? _originalEndpoint;
    private bool _corruptFile;
    private bool _readFailed;
    public string? LoadWarning { get; private set; }

    public static AppSettings Load() => Load(SettingsFile);

    internal static AppSettings Load(string filePath)
    {
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(filePath));
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new JsonException();

            string? ReadString(string name) =>
                root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString()?.Trim() : null;

            var settings = new AppSettings
            {
                ApiEndpoint = ReadString(nameof(ApiEndpoint)) ?? "",
                Model = ReadString(nameof(Model)) is { Length: > 0 } model ? model : DefaultModel
            };
            if (root.TryGetProperty(nameof(CompressCovers), out var compress) && compress.ValueKind == JsonValueKind.False)
                settings.CompressCovers = false;
            if (root.TryGetProperty(nameof(KeepSourceSizes), out var keepSizes) && keepSizes.ValueKind == JsonValueKind.False)
                settings.KeepSourceSizes = false;
            if (root.TryGetProperty(nameof(MaxConcurrentGroups), out var groups) &&
                groups.ValueKind == JsonValueKind.Number && groups.TryGetInt32(out int count) && count is 1 or 2)
                settings.MaxConcurrentGroups = count;
            if (root.TryGetProperty(nameof(DefaultConflictResolution), out var resolution)
                && resolution.ValueKind is JsonValueKind.Number or JsonValueKind.String
                && !resolution.ToString().Contains(',')
                && Enum.TryParse<ConflictResolution>(resolution.ToString(), true, out var choice)
                && Enum.IsDefined(choice))
                settings.DefaultConflictResolution = choice;

            if (ReadString("ProtectedApiKey") is { Length: > 0 } encoded)
            {
                try
                {
                    if (!OperatingSystem.IsWindows())
                        throw new PlatformNotSupportedException();
                    var bytes = ProtectedData.Unprotect(Convert.FromBase64String(encoded), null, DataProtectionScope.CurrentUser);
                    settings.ApiKey = Encoding.UTF8.GetString(bytes);
                }
                catch (Exception ex) when (ex is CryptographicException or FormatException or PlatformNotSupportedException)
                {
                    settings._unreadableKey = encoded;
                    settings._originalEndpoint = settings.ApiEndpoint;
                    settings.LoadWarning = "无法读取已保存的 API Key。留空可保留原密钥，输入新密钥可替换。";
                }
            }
            else
            {
                // Migrate older settings on the next successful save.
                settings.ApiKey = ReadString(nameof(ApiKey)) ?? "";
            }
            return settings;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new AppSettings();
        }
        catch (JsonException)
        {
            return new AppSettings { _corruptFile = true, LoadWarning = "配置文件格式异常，已使用默认设置。保存时会备份原文件。" };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new AppSettings { _readFailed = true, LoadWarning = $"无法读取配置文件，暂时无法保存设置。{ex.Message}" };
        }
    }

    public void Save() => Save(SettingsFile);

    internal void Save(string filePath)
    {
        if (_readFailed)
            throw new IOException(LoadWarning);

        var protectedKey = _unreadableKey;
        if (!string.IsNullOrWhiteSpace(ApiKey))
        {
            if (!OperatingSystem.IsWindows())
                throw new PlatformNotSupportedException("请在 Windows 上保存 API Key。");
            protectedKey = Convert.ToBase64String(ProtectedData.Protect(
                Encoding.UTF8.GetBytes(ApiKey), null, DataProtectionScope.CurrentUser));
        }
        else if (_unreadableKey != null && ApiEndpoint != _originalEndpoint)
        {
            throw new InvalidOperationException("原密钥无法读取，请在更改 API 端点时输入新密钥。");
        }

        var json = JsonSerializer.Serialize(new
        {
            ApiEndpoint,
            ProtectedApiKey = protectedKey,
            Model,
            CompressCovers,
            KeepSourceSizes,
            MaxConcurrentGroups,
            DefaultConflictResolution = DefaultConflictResolution.ToString()
        }, JsonOptions);

        var directory = Path.GetDirectoryName(Path.GetFullPath(filePath))!;
        Directory.CreateDirectory(directory);
        var temp = Path.Combine(directory, Path.GetRandomFileName());
        try
        {
            File.WriteAllText(temp, json);
            if (_corruptFile && File.Exists(filePath))
                File.Replace(temp, filePath, filePath + $".{Guid.NewGuid():N}.bak");
            else
                File.Move(temp, filePath, overwrite: true);

            _corruptFile = false;
            if (!string.IsNullOrWhiteSpace(ApiKey))
                _unreadableKey = null;
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
    }

    public bool IsConfigured => GetAiValidationError() == null;

    public string? GetAiValidationError()
    {
        if (!Uri.TryCreate(ApiEndpoint, UriKind.Absolute, out var endpoint)
            || (endpoint.Scheme != Uri.UriSchemeHttps && endpoint.Scheme != Uri.UriSchemeHttp)
            || endpoint.Host.Length == 0 || endpoint.UserInfo.Length > 0 || endpoint.Fragment.Length > 0)
            return "请填写完整的 HTTP 或 HTTPS API 端点。";
        if (string.IsNullOrWhiteSpace(ApiKey))
            return "请填写 API Key。";
        if (ApiKey.Any(c => c < '!' || c > '~'))
            return "API Key 含空格或无效字符，请检查输入。";
        if (string.IsNullOrWhiteSpace(Model))
            return "请填写模型名称。";
        return null;
    }
}
