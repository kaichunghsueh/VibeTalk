using System.IO;
using System.Text.Json;

namespace VoiceInput;

/// <summary>Choices that are not secret. API keys belong in <see cref="KeyStore"/>.</summary>
public sealed record AppSettings(string Service = "gemini", string AzureRegion = "", string AzureCleanupModel = "")
{
    private static string FilePath => Path.Combine(KeyStore.Folder, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            return File.Exists(FilePath) ? JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath)) ?? new() : new();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            Log.Write($"讀不到設定，改用預設值：{error.Message}");
            return new();
        }
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(KeyStore.Folder);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Write($"無法儲存設定：{error.Message}");
        }
    }
}
