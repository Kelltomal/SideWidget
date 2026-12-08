using System.IO.Compression;
using System.Text.Json;

namespace SideWidget.Infrastructure;

public static partial class DistributionArchive
{
    const string AppPrefix = "App/";

    // The target ZIP has already passed the distribution verifier. The previous manifest
    // controls only which files can be left out; clients verify every restored file.
    public static void CreatePortableDelta(string targetArchive, string previousArchive, string updateArchive)
    {
        using var target = ZipFile.OpenRead(targetArchive);
        var next = ReadPortableZipManifest(target);
        var before = ReadPreviousPortableManifest(previousArchive);
        var old = before.Files.ToDictionary(file => file.Path, StringComparer.Ordinal);
        var changed = next.Files.Where(file => !old.TryGetValue(file.Path, out var existing) || existing != file)
            .Select(file => AppPrefix + file.Path).ToHashSet(StringComparer.Ordinal);
        changed.Add("SideWidget.exe");
        changed.Add(AppPrefix + ManifestName);
        var temporary = updateArchive + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            using (var update = ZipFile.Open(temporary, ZipArchiveMode.Create))
            {
                foreach (var name in changed.Order(StringComparer.Ordinal))
                {
                    var item = target.GetEntry(name) ?? throw new InvalidDataException("Missing release file: " + name);
                    using var source = item.Open();
                    using var destination = update.CreateEntry(name, CompressionLevel.Optimal).Open();
                    source.CopyTo(destination);
                }
            }
            File.Move(temporary, updateArchive);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    public static void ExportPortableInventory(string archive, string destination)
    {
        using var zip = ZipFile.OpenRead(archive);
        using var output = new FileStream(destination, FileMode.CreateNew);
        JsonSerializer.Serialize(output, ReadPortableZipManifest(zip), Json);
    }

    static DistributionManifest ReadPreviousPortableManifest(string path)
    {
        if (Path.GetExtension(path).Equals(".json", StringComparison.OrdinalIgnoreCase))
        {
            using var stream = File.OpenRead(path);
            return ReadPortableUpdateManifest(stream);
        }
        using var zip = ZipFile.OpenRead(path);
        return ReadPortableZipManifest(zip);
    }

    static DistributionManifest ReadPortableZipManifest(ZipArchive zip)
    {
        var item = zip.GetEntry(AppPrefix + ManifestName) ?? zip.GetEntry(ManifestName)
            ?? throw new InvalidDataException("Missing Portable manifest in release ZIP.");
        if (item.Length > 4 * 1024 * 1024) throw new InvalidDataException("Oversized Portable manifest.");
        using var stream = item.Open();
        return ReadPortableUpdateManifest(stream);
    }

    static DistributionManifest ReadPortableUpdateManifest(Stream stream)
    {
        if (stream.CanSeek && stream.Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Oversized Portable manifest.");
        var manifest = JsonSerializer.Deserialize<DistributionManifest>(stream, Json);
        if (manifest is not { FormatVersion: 2, Variant: null, Files.Length: > 0 })
            throw new InvalidDataException("Expected a complete Portable release manifest.");
        return manifest;
    }

    internal static void ReusePortableFiles(string currentApplication, string newApplication, CancellationToken token)
    {
        var sourceRoot = Root(currentApplication);
        var targetRoot = Root(newApplication);
        var manifest = ReadManifest(targetRoot);
        if (manifest is not { FormatVersion: 2, Variant: null, Files.Length: > 0 })
            throw new InvalidDataException("Expected a Portable update manifest.");
        foreach (var file in manifest.Files)
        {
            token.ThrowIfCancellationRequested();
            if (file is null || string.IsNullOrWhiteSpace(file.Path) || !IsDistributionFile(file.Path) ||
                file.Path.Equals(ManifestName, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("Unexpected file in Portable update.");
            var target = ResolvePath(targetRoot, file.Path);
            if (File.Exists(target)) continue;
            var source = SafePath(sourceRoot, file.Path);
            if (new FileInfo(source).Length != file.Size)
                throw new InvalidDataException("The existing Portable file differs: " + file.Path);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(source, target);
        }
    }
}