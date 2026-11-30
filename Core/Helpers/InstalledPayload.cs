using System.Security.Cryptography;
using System.Text.Json;

namespace OpenStreamMS.Core.Helpers;

internal static class InstalledPayload
{
    private const string InventoryName = "installer-files.json";
    private const int MaxInventoryBytes = 1024 * 1024;

    internal static void Verify(string root) => ProcessInventory(root, snapshot: null);

    internal static void Snapshot(string root, string destination)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        string? parent = Path.GetDirectoryName(destination);
        if (parent is null || destination.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a snapshot destination outside the installed application.");

        RequireDirectoryChain(parent);
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("The snapshot destination already exists.");

        string temporary = Path.Combine(parent, ".openstreamms-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            ProcessInventory(root, temporary);
            Verify(temporary);
            Directory.Move(temporary, destination);
        }
        finally
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, recursive: true);
        }
    }

    private static void ProcessInventory(string root, string? snapshot)
    {
        root = Path.GetFullPath(root);
        RequireDirectoryChain(root);

        using var stream = OpenFile(Path.Combine(root, InventoryName));
        if (stream.Length is < 1 or > MaxInventoryBytes)
            throw new IOException("Invalid installer file inventory length.");
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
        var inventory = document.RootElement;
        if (!inventory.TryGetProperty("schemaVersion", out var version) || version.GetInt32() != 1 ||
            !inventory.TryGetProperty("files", out var files) || files.GetArrayLength() is < 2 or > 4096)
            throw new IOException("Unsupported installer file inventory.");

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.EnumerateArray())
        {
            string relative = file.GetProperty("path").GetString() ?? "";
            string digest = file.GetProperty("sha256").GetString() ?? "";
            if (!seen.Add(relative) ||
                relative.Equals(InventoryName, StringComparison.OrdinalIgnoreCase) ||
                relative.Equals("service.config.json", StringComparison.OrdinalIgnoreCase) ||
                digest.Length != 64 || !digest.All(Uri.IsHexDigit))
                throw new IOException("Invalid installer file inventory entry.");

            string[] segments = relative.Split('/');
            if (segments.Any(segment => segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.Contains('\\') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new IOException("Invalid installer file path.");

            string entry = root;
            for (int i = 0; i < segments.Length; i++)
            {
                entry = Path.Combine(entry, segments[i]);
                RequireEntry(entry, directory: i < segments.Length - 1);
            }

            using var input = OpenFile(entry);
            if (!Convert.ToHexString(SHA256.HashData(input)).Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Installed file differs from its inventory: " + relative);
            if (snapshot is not null) CopyVerifiedFile(input, Path.Combine(snapshot, Path.Combine(segments)));
        }
        if (!seen.Contains("OpenStreamMS.exe") || !seen.Contains("OpenStreamMS.dll"))
            throw new IOException("The installer file inventory omits the application.");
        if (snapshot is not null) CopyVerifiedFile(stream, Path.Combine(snapshot, InventoryName));
    }

    private static void CopyVerifiedFile(FileStream source, string destination)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        using var copy = new FileStream(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.Position = 0;
        source.CopyTo(copy);
        copy.Flush(flushToDisk: true);
    }

    private static void RequireDirectoryChain(string root)
    {
        for (var directory = new DirectoryInfo(root); directory is not null; directory = directory.Parent)
            RequireEntry(directory.FullName, directory: true);
    }

    private static FileStream OpenFile(string path)
    {
        RequireEntry(path, directory: false);
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    private static void RequireEntry(string path, bool directory)
    {
        var attributes = File.GetAttributes(path);
        if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0 ||
            attributes.HasFlag(FileAttributes.Directory) != directory)
            throw new IOException("Unexpected entry in the installed application path: " + path);
    }
}
