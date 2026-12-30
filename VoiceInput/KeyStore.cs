using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace VoiceInput;

/// <summary>Keeps each service's API key encrypted with Windows DPAPI, readable only by the same Windows account.</summary>
public static class KeyStore
{
    public static string Folder { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoiceInput");

    public static string? Load(string service)
    {
        try
        {
            var path = PathFor(service);
            return File.Exists(path)
                ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser))
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Log.Write($"讀不到已記住的金鑰：{error.Message}");
            return null;
        }
    }

    public static bool Save(string service, string apiKey)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllBytes(PathFor(service),
                ProtectedData.Protect(Encoding.UTF8.GetBytes(apiKey.Trim()), null, DataProtectionScope.CurrentUser));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Log.Write($"無法記住金鑰：{error.Message}");
            return false;
        }
    }

    public static bool Delete(string service)
    {
        try
        {
            File.Delete(PathFor(service));
            return true;
        }
        catch (DirectoryNotFoundException)
        {
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Write($"無法刪除已記住的金鑰：{error.Message}");
            return false;
        }
    }

    // Gemini was the only service before there was a choice, so its key keeps the original file name.
    private static string PathFor(string service) =>
        Path.Combine(Folder, service == "gemini" ? "key.dat" : $"key-{service}.dat");
}
