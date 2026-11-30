using System.Security.Cryptography;
using System.Text.Json;

namespace OpenStreamMS.Core.Helpers;

internal static class InstalledPayload
{
    private const string InventoryName = "installer-files.json";
    private const string IncomingInventoryName = "upgrade-incoming.json";
    private const string UpgradeTargetName = "upgrade-target.txt";
    private const string UpgradeUninstallName = "upgrade-uninstall.txt";
    private const int MaxInventoryBytes = 1024 * 1024;
    private const int MaxInventoryFiles = 4096;
    private const long MaxLegacyPayloadBytes = 4L * 1024 * 1024 * 1024;

    private sealed record LegacyFile(string RelativePath, string FullPath, string Sha256);

    internal static void Verify(string root) => ProcessInventory(root, processFile: null);

    internal static void CheckUpgrade(string root, string incomingInventory)
    {
        var installed = ProcessInventory(root, processFile: null);
        using var stream = OpenFile(incomingInventory);
        CheckUpgradePaths(root, installed, ReadInventory(stream));
    }

    private static void CheckUpgradePaths(string root, Dictionary<string, string> installed,
        Dictionary<string, string> incoming)
    {
        foreach (string relative in incoming.Keys)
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

    internal static void Snapshot(string root, string destination, string? incomingInventory = null,
        string? uninstallRegistration = null)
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
            var installed = ProcessInventory(root, (file, relative) =>
                CopyVerifiedFile(file, Path.Combine(temporary, relative)));
            if (incomingInventory is not null)
            {
                using var stream = OpenFile(incomingInventory);
                CheckUpgradePaths(root, installed, ReadInventory(stream));
                CopyVerifiedFile(stream, Path.Combine(temporary, IncomingInventoryName));
                WriteSnapshotRecord(temporary, UpgradeTargetName, root);
                string uninstallerState = ReadUninstallerState(root, uninstallRegistration);
                if (uninstallRegistration is not null &&
                    (!uninstallerState.Contains(".exe ", StringComparison.Ordinal) ||
                        !uninstallerState.Contains(".dat ", StringComparison.Ordinal)))
                    throw new IOException("The existing Inno Setup uninstaller files could not be verified.");
                WriteSnapshotRecord(temporary, UpgradeUninstallName, uninstallerState);
                if (uninstallRegistration is not null &&
                    !uninstallerState.Equals(ReadUninstallerState(root, uninstallRegistration), StringComparison.Ordinal))
                    throw new IOException("The existing uninstall metadata changed while saving the upgrade snapshot.");
            }
            Verify(temporary);
            Directory.Move(temporary, destination);
        }
        finally
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, recursive: true);
        }
    }

    internal static void SnapshotLegacy(string root, string destination, string incomingInventory,
        string? uninstallRegistration = null)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        string? parent = Path.GetDirectoryName(destination);
        if (parent is null || destination.Equals(root, StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("Choose a snapshot destination outside the installed application.");
        if (File.Exists(Path.Combine(root, InventoryName)))
            throw new IOException("A legacy snapshot cannot replace an existing installer inventory.");

        RequireDirectoryChain(parent);
        RequireDirectoryChain(root);
        if (File.Exists(destination) || Directory.Exists(destination))
            throw new IOException("The snapshot destination already exists.");

        string uninstallerState = ReadUninstallerState(root, uninstallRegistration);
        if (uninstallRegistration is not null &&
            (!uninstallerState.Contains(".exe ", StringComparison.Ordinal) ||
                !uninstallerState.Contains(".dat ", StringComparison.Ordinal)))
            throw new IOException("The existing Inno Setup uninstaller files could not be verified.");

        List<LegacyFile> files = ReadLegacyFiles(root);
        using var incomingStream = OpenFile(incomingInventory);
        var incoming = ReadInventory(incomingStream);
        var installed = files.ToDictionary(file => Path.Combine(file.RelativePath.Split('/')),
            file => file.Sha256, StringComparer.OrdinalIgnoreCase);
        CheckUpgradePaths(root, installed, incoming);

        string temporary = Path.Combine(parent, ".openstreamms-snapshot-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(temporary);
        try
        {
            foreach (LegacyFile file in files)
            {
                string target = Path.Combine(temporary, Path.Combine(file.RelativePath.Split('/')));
                using var source = OpenFile(file.FullPath);
                CopyVerifiedFile(source, target);
            }

            using var inventoryStream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(inventoryStream))
            {
                writer.WriteStartObject();
                writer.WriteNumber("schemaVersion", 1);
                writer.WriteStartArray("files");
                foreach (LegacyFile file in files)
                {
                    writer.WriteStartObject();
                    writer.WriteString("path", file.RelativePath);
                    writer.WriteString("sha256", file.Sha256);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WriteEndObject();
            }
            byte[] inventory = inventoryStream.ToArray();
            using (var output = new FileStream(Path.Combine(temporary, InventoryName),
                FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                output.Write(inventory);
                output.Flush(flushToDisk: true);
            }
            using (var stream = OpenFile(incomingInventory))
                CopyVerifiedFile(stream, Path.Combine(temporary, IncomingInventoryName));
            WriteSnapshotRecord(temporary, UpgradeTargetName, root);
            WriteSnapshotRecord(temporary, UpgradeUninstallName, uninstallerState);
            Verify(temporary);
            if (uninstallRegistration is not null &&
                !uninstallerState.Equals(ReadUninstallerState(root, uninstallRegistration), StringComparison.Ordinal))
                throw new IOException("The existing uninstall metadata changed while saving the upgrade snapshot.");
            Directory.Move(temporary, destination);
        }
        finally
        {
            if (Directory.Exists(temporary))
                Directory.Delete(temporary, recursive: true);
        }
    }

    private static List<LegacyFile> ReadLegacyFiles(string root)
    {
        var result = new List<LegacyFile>();
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(root));
        long totalBytes = 0;
        bool hasExecutable = false;
        bool hasAssembly = false;
        while (pending.TryPop(out DirectoryInfo? directory))
        {
            foreach (FileSystemInfo entry in directory.EnumerateFileSystemInfos())
            {
                FileAttributes attributes = File.GetAttributes(entry.FullName);
                if ((attributes & (FileAttributes.ReparsePoint | FileAttributes.Device)) != 0)
                    throw new IOException("Refusing an unsafe entry in the legacy application directory: " + entry.FullName);
                if (attributes.HasFlag(FileAttributes.Directory))
                {
                    pending.Push(new DirectoryInfo(entry.FullName));
                    continue;
                }
                if (entry is not FileInfo)
                    throw new IOException("Refusing a non-regular legacy application entry: " + entry.FullName);

                string relative = Path.GetRelativePath(root, entry.FullName).Replace(Path.DirectorySeparatorChar, '/');
                string[] segments = ValidateInventoryPath(relative);
                string name = segments[^1];
                if (relative.Equals("service.config.json", StringComparison.OrdinalIgnoreCase) ||
                    (segments.Length == 1 && name.StartsWith("openstream", StringComparison.OrdinalIgnoreCase) &&
                        name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) ||
                    (segments.Length == 1 && IsInnoUninstallerFile(name)))
                    continue;

                if (result.Count >= MaxInventoryFiles)
                    throw new IOException("The legacy application contains too many files to snapshot safely.");
                var info = new FileInfo(entry.FullName);
                if (info.Length > MaxLegacyPayloadBytes - totalBytes)
                    throw new IOException("The legacy application exceeds the safe rollback snapshot size limit.");
                totalBytes += info.Length;
                using var input = OpenFile(entry.FullName);
                string digest = Convert.ToHexString(SHA256.HashData(input));
                result.Add(new LegacyFile(relative, entry.FullName, digest));
                if (relative.Equals("OpenStreamMS.exe", StringComparison.OrdinalIgnoreCase)) hasExecutable = true;
                if (relative.Equals("OpenStreamMS.dll", StringComparison.OrdinalIgnoreCase)) hasAssembly = true;
            }
        }
        if (!hasExecutable || !hasAssembly)
            throw new IOException("The legacy application is missing OpenStreamMS.exe or OpenStreamMS.dll.");
        result.Sort((left, right) => StringComparer.Ordinal.Compare(left.RelativePath, right.RelativePath));
        return result;
    }

    internal static void Restore(string snapshot, string destination, bool reconcileUpgrade = false)
    {
        snapshot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(snapshot));
        destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (snapshot.Equals(destination, StringComparison.OrdinalIgnoreCase) ||
            snapshot.StartsWith(destination + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith(snapshot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new IOException("The installation and its snapshot must be separate directories.");

        RequireDirectoryChain(destination);
        // Verify every source file and check every existing destination before writing.
        var installed = ProcessInventory(snapshot, (_, relative) => CheckRestorePath(destination, relative));
        var introduced = new List<(string Relative, string Digest)>();
        if (reconcileUpgrade)
        {
            using var targetRecord = OpenFile(Path.Combine(snapshot, UpgradeTargetName));
            if (targetRecord.Length is < 1 or > 131072)
                throw new IOException("Invalid snapshot application path.");
            using var reader = new StreamReader(targetRecord);
            if (!reader.ReadToEnd().Equals(destination, StringComparison.OrdinalIgnoreCase))
                throw new IOException("The upgrade snapshot belongs to a different application directory.");
            using var stream = OpenFile(Path.Combine(snapshot, IncomingInventoryName));
            foreach (var (relative, digest) in ReadInventory(stream))
            {
                if (installed.ContainsKey(relative)) continue;
                string target = CheckRestorePath(destination, relative);
                if (IsIntroducedFile(target, digest))
                    introduced.Add((relative, digest));
            }
        }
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
        foreach (var (relative, digest) in introduced)
        {
            string target = CheckRestorePath(destination, relative);
            if (IsIntroducedFile(target, digest))
                File.Delete(target);
        }
        Verify(destination);
    }

    internal static void RequireUpgradeTarget(string snapshot, string destination)
    {
        if (!ReadSnapshotRecord(snapshot, UpgradeTargetName).Equals(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination)), StringComparison.OrdinalIgnoreCase))
            throw new IOException("The upgrade snapshot belongs to a different application directory.");
    }

    internal static void VerifyUpgradePayload(string snapshot, string destination)
    {
        RequireUpgradeTarget(snapshot, destination);
        using var expected = OpenFile(Path.Combine(snapshot, IncomingInventoryName));
        var expectedFiles = ReadInventory(expected);
        var actualFiles = ProcessInventory(destination, processFile: null);
        if (expectedFiles.Count != actualFiles.Count || expectedFiles.Any(entry =>
            !actualFiles.TryGetValue(entry.Key, out string? digest) ||
            !digest.Equals(entry.Value, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("The installed payload does not match the pending upgrade inventory.");
    }

    internal static void RetireUpgradeSnapshot(string snapshot, string destination)
    {
        RequireUpgradeTarget(snapshot, destination);
        string retired = Path.Combine(Path.GetDirectoryName(snapshot)!,
            "Retired-" + Guid.NewGuid().ToString("N"));
        // Remove the pending name atomically before recursively deleting its contents.
        Directory.Move(snapshot, retired);
        try
        {
            Directory.Delete(retired, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Console.Error.WriteLine("Could not remove the retired upgrade snapshot: " + ex.Message);
        }
    }

    internal static void RequireUnchangedUninstallerFiles(string snapshot, string destination,
        string? uninstallRegistration = null)
    {
        RequireUpgradeTarget(snapshot, destination);
        string original = ReadSnapshotRecord(snapshot, UpgradeUninstallName);
        if (!original.Contains(".exe ", StringComparison.Ordinal) ||
            !original.Contains(".dat ", StringComparison.Ordinal) ||
            !original.Equals(ReadUninstallerState(destination, uninstallRegistration), StringComparison.Ordinal))
            throw new IOException("Could not establish that the original uninstall metadata is unchanged.");
    }

    private static string ReadUninstallerState(string root, string? uninstallRegistration)
    {
        RequireDirectoryChain(root);
        var files = new List<string>();
        foreach (string path in Directory.EnumerateFileSystemEntries(root, "unins*"))
        {
            string name = Path.GetFileName(path).ToLowerInvariant();
            if (!IsInnoUninstallerFile(name)) continue;
            using var file = OpenFile(path);
            files.Add(name + " " + Convert.ToHexString(SHA256.HashData(file)));
        }
        files.Sort(StringComparer.Ordinal);
        if (uninstallRegistration is not null)
            files.Add("registry " + uninstallRegistration);
        return string.Join('\n', files);
    }

    private static void WriteSnapshotRecord(string snapshot, string name, string value)
    {
        using var record = new FileStream(Path.Combine(snapshot, name), FileMode.CreateNew,
            FileAccess.Write, FileShare.None);
        record.Write(System.Text.Encoding.UTF8.GetBytes(value));
        record.Flush(flushToDisk: true);
    }

    private static string ReadSnapshotRecord(string snapshot, string name)
    {
        using var record = OpenFile(Path.Combine(snapshot, name));
        if (record.Length > 262144)
            throw new IOException("Invalid upgrade snapshot metadata length.");
        using var reader = new StreamReader(record);
        return reader.ReadToEnd();
    }

    private static bool IsIntroducedFile(string target, string digest)
    {
        try
        {
            using var input = OpenFile(target);
            if (!Convert.ToHexString(SHA256.HashData(input)).Equals(digest, StringComparison.OrdinalIgnoreCase))
                throw new IOException("An incoming file differs from the upgrade inventory: " + target);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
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
            !inventory.TryGetProperty("files", out var files) || files.GetArrayLength() is < 2 or > MaxInventoryFiles)
            throw new IOException("Unsupported installer file inventory.");

        var entries = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in files.EnumerateArray())
        {
            string relative = file.GetProperty("path").GetString() ?? "";
            string digest = file.GetProperty("sha256").GetString() ?? "";
            if (relative.Equals(InventoryName, StringComparison.OrdinalIgnoreCase) ||
                relative.Equals(IncomingInventoryName, StringComparison.OrdinalIgnoreCase) ||
                relative.Equals(UpgradeTargetName, StringComparison.OrdinalIgnoreCase) ||
                relative.Equals(UpgradeUninstallName, StringComparison.OrdinalIgnoreCase) ||
                relative.Equals("service.config.json", StringComparison.OrdinalIgnoreCase) ||
                digest.Length != 64 || !digest.All(Uri.IsHexDigit))
                throw new IOException("Invalid installer file inventory entry.");

            string[] segments = ValidateInventoryPath(relative);

            if (!entries.TryAdd(Path.Combine(segments), digest))
                throw new IOException("Duplicate installer file inventory entry.");
        }
        if (!entries.ContainsKey("OpenStreamMS.exe") || !entries.ContainsKey("OpenStreamMS.dll"))
            throw new IOException("The installer file inventory omits the application.");
        return entries;
    }

    private static string[] ValidateInventoryPath(string relative)
    {
        string[] segments = relative.Split('/');
        if (segments.Any(segment => segment.Length == 0 || segment is "." or ".." ||
            segment.EndsWith('.') || segment.EndsWith(' ') ||
            segment.Contains('\\') || segment.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0))
            throw new IOException("Invalid installer file path.");
        return segments;
    }

    private static bool IsInnoUninstallerFile(string name) =>
        name.Length == 12 && name.StartsWith("unins", StringComparison.Ordinal) &&
        char.IsAsciiDigit(name[5]) && char.IsAsciiDigit(name[6]) && char.IsAsciiDigit(name[7]) &&
        name[8..] is ".dat" or ".exe" or ".msg";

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
