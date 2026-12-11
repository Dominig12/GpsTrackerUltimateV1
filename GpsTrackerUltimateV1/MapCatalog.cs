using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace GpsTrackerUltimateV1;

public sealed record MapAssignment(int Z, string? Dme, string Dmm, string? Exe, int Layer);

public sealed record MapConfiguration(string? ProjectDme, string? RendererPath,
    int[] Sectors, MapAssignment[] Assignments);

public static class MapCatalog
{
    public const int DefaultSector = 1;
    private const int AdditionalSectors = 15;
    private const int LegacyProjectSector = 5;
    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "GpsTrackerUltimate", "maps.json");

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static MapConfiguration Load(string? path = null)
    {
        path ??= DefaultPath;
        if (!File.Exists(path))
            return FromLegacy([], path);

        using var document = JsonDocument.Parse(File.ReadAllText(path));
        if (document.RootElement.ValueKind == JsonValueKind.Array)
            return FromLegacy(document.RootElement.Deserialize<MapAssignment[]>(JsonOptions) ?? [], path);

        var catalog = document.RootElement.Deserialize<MapConfiguration>(JsonOptions)
            ?? throw new JsonException("Ожидался объект конфигурации карт.");
        var assignments = NormalizeAssignments(catalog.Assignments, path);
        var sectors = catalog.Sectors is null
            ? SeedSectors(assignments)
            : NormalizeSectors(catalog.Sectors, assignments);
        return new(ResolvePath(catalog.ProjectDme, path), ResolvePath(catalog.RendererPath, path), sectors, assignments);
    }

    private static MapConfiguration FromLegacy(MapAssignment[] entries, string path)
    {
        var assignments = NormalizeAssignments(entries, path);
        var preferredOrder = assignments.OrderBy(x => x.Z != LegacyProjectSector).ToArray();
        string? dme = preferredOrder.Select(x => x.Dme).FirstOrDefault(x => x is not null);
        string? executable = preferredOrder.Select(x => x.Exe).FirstOrDefault(x => x is not null);
        var migrated = assignments.Select(x => x with
        {
            Dme = string.Equals(x.Dme, dme, StringComparison.OrdinalIgnoreCase) ? null : x.Dme,
            Exe = string.Equals(x.Exe, executable, StringComparison.OrdinalIgnoreCase) ? null : x.Exe,
        }).ToArray();
        return new(dme, executable, SeedSectors(migrated), migrated);
    }

    private static MapAssignment[] NormalizeAssignments(MapAssignment[]? entries, string path) =>
        (entries ?? []).Where(x => x is not null && x.Z > 0 && x.Layer > 0 && !string.IsNullOrWhiteSpace(x.Dmm))
            .GroupBy(x => x.Z).Select(g => g.Last()).OrderBy(x => x.Z)
            .Select(x => x with
            {
                Dme = ResolvePath(x.Dme, path),
                Dmm = ResolvePath(x.Dmm, path)!,
                Exe = ResolvePath(x.Exe, path),
            }).ToArray();

    private static int[] SeedSectors(MapAssignment[] assignments)
    {
        var sectors = assignments.Select(x => x.Z).ToHashSet();
        int remaining = AdditionalSectors + (sectors.Count == 0 ? 1 : 0);
        for (int z = DefaultSector; remaining > 0; z++)
        {
            if (sectors.Add(z))
                remaining--;
        }
        return sectors.Order().ToArray();
    }

    private static int[] NormalizeSectors(int[] sectors, MapAssignment[] assignments) =>
        sectors.Where(z => z > 0).Append(DefaultSector).Union(assignments.Select(x => x.Z))
            .Order().ToArray();

    private static string? ResolvePath(string? value, string catalog) =>
        string.IsNullOrWhiteSpace(value)
            ? null
            : Path.IsPathFullyQualified(value) ? value : Path.GetFullPath(value, Path.GetDirectoryName(Path.GetFullPath(catalog))!);

    public static void Save(MapConfiguration configuration, string? path = null)
    {
        path ??= DefaultPath;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var assignments = NormalizeAssignments(configuration.Assignments, path);
        var toSave = configuration with
        {
            Sectors = NormalizeSectors(configuration.Sectors, assignments),
            Assignments = assignments,
        };
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(toSave, JsonOptions));
            File.Move(temporary, path, true);
        }
        finally
        {
            if (File.Exists(temporary))
                File.Delete(temporary);
        }
    }
}
