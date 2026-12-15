using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace BmTools;

// Формат v1 одинаков в четырёх независимо собираемых репозиториях.
public sealed record BmToolsProfile(string BaseAddress, string ReadKey, string ActionKey)
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("BM-Tools.Interceptor.v1");
    private static string Location => Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "BM-Tools", "interceptor.dat");
    public static bool Exists => OperatingSystem.IsWindows() && File.Exists(Location);

    private void Validate()
    {
        static bool ValidKey(string key) => key is { Length: >= 32 and <= 4096 }
            && !key.Any(c => c < 33 || c > 126);
        if (!Uri.TryCreate(BaseAddress, UriKind.Absolute, out var u) || !u.IsLoopback ||
            u.Scheme is not ("http" or "https") || u.AbsolutePath != "/" ||
            u.Query.Length != 0 || u.Fragment.Length != 0 || u.UserInfo.Length != 0 ||
            !ValidKey(ReadKey) || ActionKey is null ||
            (ActionKey.Length != 0 && (!ValidKey(ActionKey) || ReadKey == ActionKey)))
            throw new InvalidDataException("Проверьте адрес и ключи в настройках Интерцептора.");
    }

    public override string ToString() => "BM Tools • Interceptor";

    public static BmToolsProfile Load() => LoadFrom(Location);

    internal static BmToolsProfile LoadFrom(string path)
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(path))
            throw new InvalidDataException("Откройте настройки Интерцептора и нажмите «Сохранить профиль».");
        try
        {
            if (new FileInfo(path).Length > 65536) throw new InvalidDataException("Повреждён профиль Интерцептора.");
            var raw = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser);
            try
            {
                var profile = JsonSerializer.Deserialize<BmToolsProfile>(raw)
                    ?? throw new InvalidDataException("Пустой профиль Интерцептора.");
                profile.Validate();
                return profile;
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or UnauthorizedAccessException)
        {
            throw new InvalidDataException("Не удалось прочитать профиль. Сохраните его заново под текущей учётной записью Windows.", ex);
        }
    }

    public void Save() => SaveTo(Location);

    internal void SaveTo(string path)
    {
        if (!OperatingSystem.IsWindows()) throw new InvalidDataException("Для защиты ключей требуется Windows.");
        Validate();
        var raw = JsonSerializer.SerializeToUtf8Bytes(this);
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(temp, ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser));
            File.Move(temp, path, true);
        }
        catch (Exception ex) when (ex is CryptographicException or UnauthorizedAccessException)
        {
            throw new IOException("Не удалось сохранить профиль Интерцептора для текущего пользователя Windows.", ex);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(raw);
            if (File.Exists(temp)) File.Delete(temp);
        }
    }
}
