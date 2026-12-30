using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace VoiceInput;

/// <summary>Keeps the API key encrypted with Windows DPAPI, readable only by the same Windows account.</summary>
public static class KeyStore
{
    public static string FilePath { get; set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "VoiceInput", "key.dat");

    public static string? Load()
    {
        try
        {
            return File.Exists(FilePath)
                ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(FilePath), null, DataProtectionScope.CurrentUser))
                : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Log.Write($"讀不到已記住的金鑰：{error.Message}");
            return null;
        }
    }

    public static bool Save(string apiKey)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllBytes(FilePath,
                ProtectedData.Protect(Encoding.UTF8.GetBytes(apiKey.Trim()), null, DataProtectionScope.CurrentUser));
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException)
        {
            Log.Write($"無法記住金鑰：{error.Message}");
            return false;
        }
    }

    public static bool Delete()
    {
        try
        {
            File.Delete(FilePath);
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
}
