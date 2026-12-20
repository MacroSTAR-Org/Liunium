using System.Text.RegularExpressions;
using TinadecCore.Abstractions.Ports;
using TinadecCore.Contracts.Dtos;

namespace TinadecCore.Skills;

/// <summary>
/// Pure local skill package helpers retained from <c>ExternalCliDiscoveryService</c>
/// so local directory and inline SKILL.md installation stay intact after removing
/// remote market and external CLI discovery.
/// </summary>
internal static partial class SkillPackageHelpers
{
    private const int MaxSkillAssets = 256;
    private const long MaxSkillPackageBytes = 16L * 1024 * 1024;

    [GeneratedRegex(@"^---\r?\n[\s\S]*?\r?\n---(?:\r?\n|$)", RegexOptions.CultureInvariant)]
    private static partial Regex FrontmatterBlockRegex();

    internal static Dictionary<string, string> ReadSkillAssets(string skillDir)
    {
        var files = new Dictionary<string, string>(StringComparer.Ordinal);
        long totalBytes = 0;
        var pending = new Stack<string>();
        pending.Push(skillDir);

        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                throw new ToolSettingsException("skill_assets_symlink", "Skill packages cannot contain symbolic links.");

            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (name is ".git" or "node_modules") continue;
                pending.Push(sub);
            }

            foreach (var file in Directory.EnumerateFiles(dir))
            {
                if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                    throw new ToolSettingsException("skill_assets_symlink", "Skill packages cannot contain symbolic links.");
                if (!WorkspaceSkillDiscovery.IsContained(skillDir, file))
                    throw new ToolSettingsException("skill_path_escape", "Skill asset escapes directory root.");

                var relative = Path.GetRelativePath(skillDir, file).Replace('\\', '/');
                if (string.Equals(relative, "SKILL.md", StringComparison.OrdinalIgnoreCase)) continue;
                if (files.Count >= MaxSkillAssets)
                    throw new ToolSettingsException("skill_package_budget", "Skill packages are limited to 256 files.");

                var bytes = File.ReadAllBytes(file);
                totalBytes += bytes.LongLength;
                if (totalBytes > MaxSkillPackageBytes)
                    throw new ToolSettingsException("skill_package_budget", "Skill packages are limited to 16 MiB.");
                files[relative] = Convert.ToBase64String(bytes);
            }
        }

        return files;
    }

    public static string NormalizeSkillName(string raw)
    {
        var cleaned = Regex.Replace((raw ?? string.Empty).Trim().ToLowerInvariant(), @"[^a-z0-9\-]+", "-").Trim('-');
        if (cleaned.Length == 0) cleaned = "imported-skill";
        if (cleaned.Length > 64) cleaned = cleaned[..64].TrimEnd('-');
        return cleaned;
    }

    internal static string EnsureSkillFrontmatter(string rawContent, string name, string? fallbackDescription)
    {
        if (WorkspaceSkillPolicy.TryRead(rawContent, name, WorkspaceSkillPolicy.RelativePathFor(name), out _, out _))
            return rawContent;

        var desc = (fallbackDescription ?? $"Imported skill {name}").Replace("\"", "'", StringComparison.Ordinal).Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();
        if (desc.Length == 0) desc = $"Imported skill {name}";

        var body = rawContent;
        if (rawContent.TrimStart().StartsWith("---", StringComparison.Ordinal))
        {
            var match = FrontmatterBlockRegex().Match(rawContent);
            if (match.Success)
                body = rawContent[(match.Index + match.Length)..].TrimStart('\r', '\n');
        }

        return $"---\nname: {name}\ndescription: \"{desc}\"\n---\n\n{body}";
    }
}
