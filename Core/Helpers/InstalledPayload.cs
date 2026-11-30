using System.Security.Cryptography;
using System.Text.Json;

namespace OpenStreamMS.Core.Helpers;

internal static class InstalledPayload
{
    private const string InventoryName = "installer-files.json";
    private const int MaxInventoryBytes = 1024 * 1024;

    internal static void Verify(string root) => ProcessInventory(root, processFile: null);

    internal static void CheckUpgrade(string root, string incomingInventory)
    {
        var installed = ProcessInventory(root, processFile: null);
        using var stream = OpenFile(incomingInventory);
        foreach (var (relative, _) in ReadInventory(stream))
        {
            if (installed.ContainsKey(relative)) continue;
            string target = CheckRestorePath(root, relative);
            try
            {
                File.GetAttributes(target);
            }
            catch (FileNotFoundException)
            {
                continue;
            }
            catch (DirectoryNotFoundException)
            {
                continue;
            }
            throw new IOException("The upgrade would overwrite an untracked file: " + relative);
        }
    }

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
            ProcessInventory(root, (file, relative) => CopyVerifiedFile(file, Path.Combine(temporary, relative)));
            Verify(temporary);
            Directory.Move(temporary, destination);
        }
        finally
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, recursive: true);
        }
    }

    internal static void Restore(string snapshot, string destination)
    {
        snapshot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot));
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (snapshot.Equals(destination, StringComparison.OrdinalIgnoreCase) ||
            snapshot.StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith(snapshot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The installation and its snapshot must be separate directories.");

        RequireDirectoryChain(destination);
        // Verify every source file and check every existing destination before writing.
        ProcessInventory(snapshot, (_, relative) => CheckRestorePath(destination, relative));
        ProcessInventory(snapshot, (file, relative) =>
        {
            string target = CheckRestorePath(destination, relative);
            string temporary = Path.Combine(Path.GetDirectoryName(target)!,
                ".openstreamms-restore-" + Guid.NewGuid().ToString("N"));
            try
            {
                CopyVerifiedFile(file, temporary);
                File.Move(temporary, target, overwrite: true);
            }
            finally
            {
                File.Delete(temporary);
            }
        });
        Verify(destination);
    }

    private static string CheckRestorePath(string root, string relative)
    {
        string entry = root;
        string[] segments = relative.Split(Path.DirectorySeparatorChar);
        for (int i = 0; i < segments.Length; i++)
        {
            entry = Path.Combine(entry, segments[i]);
            try
            {
                RequireEntry(entry, directory: i < segments.Length - 1);
            }
            catch (FileNotFoundException)
            {
                // A new target file or directory is allowed when its ancestors are safe.
            }
            catch (DirectoryNotFoundException)
            {
                // Earlier missing segments will be created by the copy.
            }
        }
        return entry;
    }

    private static Dictionary<string, string> ProcessInventory(string root, Action<FileStream, string>? processFile)
    {
        root = Path.GetFullPath(root);
        RequireDirectoryChain(root);

        using var stream = OpenFile(Path.Combine(root, InventoryName));
        var files = ReadInventory(stream);
        foreach (var (relative, digest) in files)
        {
            string entry = root;
            string[] segments = relative.Split(Path.DirectorySeparatorChar);
            for (int i = 0; i < segments.Length; i++)
            {
                entry = Path.Combine(entry, segments[i]);
                RequireEntry(entry, directory: i < segments.Length - 1);
            }

            using var input = OpenFile(entry);
            if (!Convert.ToHexString(SHA256.HashData(input)).Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new IOException("Installed file differs from its inventory: " + relative);
            processFile?.Invoke(input, relative);
        }
        processFile?.Invoke(stream, InventoryName);
        return files;
    }

    private static Dictionary<string, string> ReadInventory(FileStream stream)
    {
        if (stream.Length is < 1 or > MaxInventoryBytes)
            throw new IOException("Invalid installer file inventory length.");
        using var document = JsonDocument.Parse(stream, new JsonDocumentOptions { MaxDepth = 8 });
        var inventory = document.RootElement;
        if (!inventory.TryGetProperty("schemaVersion", out var version) || version.GetInt32() != 1 ||
            !inventory.TryGetProperty("files", out var files) || files.GetArrayLength() is < 2 or > 4096)
            throw new IOException("Unsupported installer file inventory.");

        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.EnumerateArray())
        {
            string relative = file.GetProperty("path").GetString() ?? "";
            string digest = file.GetProperty("sha256").GetString() ?? "";
            if (relative.Equals(InventoryName, StringComparison.OrdinalIgnoreCase) ||
                relative.Equals("service.config.json", StringComparison.OrdinalIgnoreCase) ||
                digest.Length != 64 || !digest.All(Uri.IsHexDigit))
                throw new IOException("Invalid installer file inventory entry.");

            string[] segments = relative.Split('/');
            if (segments.Any(segment => segment.Length == 0 || segment.EndsWith('.') || segment.EndsWith(' ') ||
                segment.Contains('\\') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
                throw new IOException("Invalid installer file path.");

            if (!entries.TryAdd(Path.Combine(segments), digest))
                throw new IOException("Duplicate installer file inventory entry.");
        }
        if (!entries.ContainsKey("OpenStreamMS.exe") || !entries.ContainsKey("OpenStreamMS.dll"))
            throw new IOException("The installer file inventory omits the application.");
        return entries;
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
