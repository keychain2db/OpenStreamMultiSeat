using System.Security.Cryptography;
using System.Text.Json;

namespace OpenStreamMS.Core.Helpers;

/// <summary>Only the independently built Apollo payload may be used as a streaming host.
/// The package manifest is trusted installation data, not a signature or proof of reproducibility.</summary>
internal static class ApolloPayload
{
    internal const string UpstreamCommit = "adc5c5a0bd80831ce495434bb16aee2cd4175fb8";
    internal const string CompanionCommit = "28771717eecd9f84ebf113b642837d1db3618b49";
    internal const string CompanionTree = "1dd6afbb4dc1cca57ae059ecdef9d7300edfbb5f";
    // Review metadata must explicitly identify the patched companion contract.
    internal const string IntegrationContract = "remoteidd-v3-primary-admission-v2-display-binding-v3-freshness-v1-restricted-pairing";
    internal const string ManifestName = "apollo-payload.json";
    // Apollo's upstream executable is still named sunshine.exe.
    internal const string ExecutableName = "sunshine.exe";
    internal static string Root => Path.Combine(AppContext.BaseDirectory, "Apollo");
    internal static string ExecutablePath => Path.Combine(Root, ExecutableName);

    internal static bool IsPayloadPath(string path)
    {
        if (string.IsNullOrEmpty(path) || path.Contains('\\') || path.Contains(':') ||
            path.Split('/').Any(p => p.Length == 0 || p == "." || p == ".." ||
                p.EndsWith('.') || p.EndsWith(' ') || p.Any(c => c < 32 || "<>\"|?*".Contains(c))))
            return false;
        if (path.StartsWith("assets/", StringComparison.OrdinalIgnoreCase))
            return !new[] { ".exe", ".dll", ".sys", ".bat", ".cmd", ".ps1", ".msi", ".inf" }
                .Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);
        if (path.Contains('/')) return false;
        return path == ExecutableName || path == "LICENSE" || path == "NOTICE" ||
            path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith("-LICENSE.txt", StringComparison.OrdinalIgnoreCase);
    }

    internal static IReadOnlyDictionary<string, string> ValidateTemplate(string root)
    {
        var directory = new DirectoryInfo(root);
        for (DirectoryInfo? ancestor = directory; ancestor != null; ancestor = ancestor.Parent)
            if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Apollo payload path contains a reparse point.");
        var manifest = Path.Combine(root, ManifestName);
        if ((File.GetAttributes(manifest) & FileAttributes.ReparsePoint) != 0 || new FileInfo(manifest).Length > 4 * 1024 * 1024)
            throw new IOException("Invalid Apollo payload manifest.");
        using var json = JsonDocument.Parse(File.ReadAllText(manifest));
        if (json.RootElement.GetProperty("upstreamCommit").GetString() != UpstreamCommit)
            throw new InvalidDataException("Apollo payload is not from the pinned upstream baseline.");
        if (!json.RootElement.TryGetProperty("companionCommit", out var companionCommit) ||
            companionCommit.ValueKind != JsonValueKind.String || companionCommit.GetString() != CompanionCommit)
            throw new InvalidDataException("Apollo payload is not from the pinned companion commit.");
        if (!json.RootElement.TryGetProperty("companionTree", out var companionTree) ||
            companionTree.ValueKind != JsonValueKind.String || companionTree.GetString() != CompanionTree)
            throw new InvalidDataException("Apollo payload is not from the pinned companion tree.");
        if (!json.RootElement.TryGetProperty("integrationContract", out var contract) ||
            contract.ValueKind != JsonValueKind.String || contract.GetString() != IntegrationContract)
            throw new InvalidDataException("Apollo payload does not declare the required companion integration contract.");
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in json.RootElement.GetProperty("files").EnumerateObject())
        {
            var hash = entry.Value.GetString();
            if (!IsPayloadPath(entry.Name) || hash is null || hash.Length != 64 || !hash.All(Uri.IsHexDigit) ||
                !files.TryAdd(entry.Name, hash))
                throw new InvalidDataException("Invalid or duplicate Apollo payload entry.");
        }
        if (!files.ContainsKey(ExecutableName) || !files.ContainsKey("LICENSE") ||
            !files.ContainsKey("assets/apps.json") || !files.Keys.Any(x => x.StartsWith("assets/web/", StringComparison.Ordinal)))
            throw new InvalidDataException("Incomplete Apollo payload.");
        ValidateFiles(root, files, instance: false);
        return files;
    }

    internal static void ValidateFiles(string root, IReadOnlyDictionary<string, string> files, bool instance)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(DirectoryInfo directory)
        {
            if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Apollo payload directory is a reparse point.");
            foreach (var entry in directory.EnumerateFileSystemInfos())
            {
                var rel = Path.GetRelativePath(root, entry.FullName).Replace('\\', '/');
                if ((entry.Attributes & FileAttributes.ReparsePoint) != 0)
                    throw new IOException("Apollo payload entry is a reparse point.");
                if (instance && rel.Equals("config", StringComparison.OrdinalIgnoreCase) && entry is DirectoryInfo)
                    continue;
                if (entry is DirectoryInfo sub) { Visit(sub); continue; }
                if (rel == ManifestName) continue;
                if (!files.TryGetValue(rel, out var expected) || !seen.Add(rel))
                    throw new InvalidDataException("Unexpected Apollo payload file: " + rel);
                using var stream = new FileStream(entry.FullName, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (!Convert.ToHexString(SHA256.HashData(stream)).Equals(expected, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Apollo payload hash mismatch: " + rel);
            }
        }
        Visit(new DirectoryInfo(root));
        if (seen.Count != files.Count) throw new InvalidDataException("Apollo payload is missing files.");
    }
}
