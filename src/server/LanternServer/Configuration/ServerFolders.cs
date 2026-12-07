using System.Security.Cryptography;
using System.Text;

namespace LanternServer.Configuration;

/// <summary>
/// The folders LanternServer uses when nothing names one. Each belongs to one install: never a fixed
/// name in a folder other logins on the machine can write (the machine's temp folders, or a folder
/// straight under C:\).
/// </summary>
internal static class ServerFolders
{
    internal static string DefaultGameUserDir => Path.Combine(AppContext.BaseDirectory, "data", "userdir");

    internal static string DefaultSaveDir => Path.Combine(AppContext.BaseDirectory, "data", "saves");

    /// <summary>
    /// Where request bodies are spooled: the running account's own profile, one folder for each install.
    /// With no profile, the install's own data folder.
    /// </summary>
    internal static string UploadDir(string installDir, string profileDir)
    {
        if (string.IsNullOrWhiteSpace(profileDir))
            return Path.Combine(installDir, "data", "uploads");

        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(installDir)).ToUpperInvariant())))[..16];
        return Path.Combine(profileDir, "Lantern", "uploads", key);
    }

    internal static string CurrentUploadDir() => UploadDir(AppContext.BaseDirectory,
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify));
}
