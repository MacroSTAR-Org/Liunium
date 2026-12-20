using Xunit;

namespace TinadecCore.Api.Tests;

/// <summary>
/// Skips tests that require the external desktop monorepo's GraphSeedPack manifest
/// when running inside the standalone Liunium kernel repository.
/// </summary>
public sealed class GraphSeedPackFactAttribute : FactAttribute
{
    private const string ManifestRelativePath = "apps/desktop/src/agentPacks/GraphSeedPack/manifest.json";

    public GraphSeedPackFactAttribute()
    {
        if (!HasFileInAncestors(ManifestRelativePath))
        {
            Skip = $"Requires external monorepo asset '{ManifestRelativePath}'.";
        }
    }

    internal static bool HasFileInAncestors(string relativePath)
    {
        var segments = relativePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine([dir.FullName, .. segments]))) return true;
        }
        return false;
    }
}

/// <summary>
/// Skips tests that spawn the external TinadecTools apphost binary when it is not
/// co-located with the standalone Liunium kernel test output.
/// </summary>
public sealed class TinadecToolsBinaryFactAttribute : FactAttribute
{
    public TinadecToolsBinaryFactAttribute()
    {
        var exeName = OperatingSystem.IsWindows() ? "TinadecTools.exe" : "TinadecTools";
        var path = Path.Combine(AppContext.BaseDirectory, exeName);
        if (!File.Exists(path))
        {
            Skip = $"Requires external '{exeName}' apphost binary at {path}.";
        }
    }
}
