using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using BmTools;

namespace GpsTrackerUltimateV1;

internal sealed record SavedConnection(string Endpoint, string ReadKey, string ActionKey)
{
    public override string ToString() => "Интерцептор";

    public Uri Validate()
    {
        static bool ValidKey(string key) => key is { Length: >= 32 and <= 4096 } && key.All(c => c is >= '!' and <= '~');
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) || !uri.IsLoopback ||
            uri.Scheme is not ("http" or "https") || uri.AbsolutePath != "/" ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            throw new InvalidOperationException("Укажите локальный HTTP(S) адрес Интерцептора без пути.");
        if (!ValidKey(ReadKey))
            throw new InvalidOperationException("Укажите ключ чтения длиной от 32 символов.");
        if (ActionKey is null || (ActionKey.Length > 0 && (!ValidKey(ActionKey) || ActionKey == ReadKey)))
            throw new InvalidOperationException("Проверьте ключ действий или оставьте поле пустым для чтения.");
        return uri;
    }
}

internal sealed record ConsoleCalibrationKey(string Endpoint, string SourceId, string SessionId, string StreamId, long Generation)
{
    public static ConsoleCalibrationKey? From(Uri? endpoint, CapturedWindow? window) =>
        endpoint is not null && window is not null
            ? new(endpoint.AbsoluteUri, window.Identity.SourceId, window.Identity.SessionId, window.Identity.StreamId, window.Generation)
            : null;
}

internal sealed record SavedCalibration(ConsoleCalibrationKey Console, Point3 Origin, Calibration Offsets);

internal static class TrackerPreferences
{
    private static readonly string DirectoryPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GpsTrackerUltimate");

    public static bool IsManaged => Environment.GetEnvironmentVariable("BM_TOOLS_MANAGED") == "1";

    public static SavedConnection? LoadConnection(string? path = null)
    {
        if (path is null && IsManaged)
        {
            var managed = new SavedConnection(Environment.GetEnvironmentVariable("BM_TOOLS_ENDPOINT") ?? "",
                Environment.GetEnvironmentVariable("BM_TOOLS_READ_KEY") ?? "",
                Environment.GetEnvironmentVariable("BM_TOOLS_ACTION_KEY") ?? "");
            managed.Validate();
            return managed;
        }
        bool useProfile = path is null;
        path ??= Path.Combine(DirectoryPath, "connection.dat");
        if (!File.Exists(path))
        {
            if (useProfile && BmToolsProfile.Exists)
            {
                var profile = BmToolsProfile.Load();
                return new(profile.BaseAddress, profile.ReadKey, profile.ActionKey);
            }
            return null;
        }
        byte[] clear = ProtectedData.Unprotect(File.ReadAllBytes(path), null, DataProtectionScope.CurrentUser);
        try { return JsonSerializer.Deserialize<SavedConnection>(clear); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public static void SaveConnection(SavedConnection settings, string? path = null)
    {
        if (path is null && IsManaged)
            throw new InvalidOperationException("Подключением управляет Интерцептор.");
        path ??= Path.Combine(DirectoryPath, "connection.dat");
        byte[] clear = JsonSerializer.SerializeToUtf8Bytes(settings);
        try { WriteAtomic(path, ProtectedData.Protect(clear, null, DataProtectionScope.CurrentUser)); }
        finally { CryptographicOperations.ZeroMemory(clear); }
    }

    public static Dictionary<ConsoleCalibrationKey, SavedCalibration> LoadCalibrations(string? path = null)
    {
        path ??= Path.Combine(DirectoryPath, "calibrations.json");
        if (!File.Exists(path)) return [];
        var entries = JsonSerializer.Deserialize<SavedCalibration[]>(File.ReadAllBytes(path)) ?? [];
        // Old snapshots keyed only by slot cannot prove they belong to the same window.
        return entries.Where(x => x?.Console is { Generation: > 0, StreamId.Length: > 0 })
            .GroupBy(x => x.Console).ToDictionary(group => group.Key, group => group.Last());
    }

    public static void SaveCalibrations(IEnumerable<SavedCalibration> settings, string? path = null) =>
        WriteAtomic(path ?? Path.Combine(DirectoryPath, "calibrations.json"), JsonSerializer.SerializeToUtf8Bytes(settings));

    private static void WriteAtomic(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllBytes(temporary, bytes);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}

