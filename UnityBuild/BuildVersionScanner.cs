using System;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace UnityBuild;

internal static class BuildVersionScanner
{
    private static readonly Regex PlayerName = new(@"_v([0-9]+\.[0-9]+\.[0-9]+)\.exe$", RegexOptions.IgnoreCase);
    private static readonly Regex PackageName = new(@"^v[0-9]+\.[0-9]+\.[0-9]+(-development)?$", RegexOptions.IgnoreCase);

    internal static string? NextVersion(string output)
    {
        Version? highest = null;
        var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var entry in new DirectoryInfo(output).EnumerateFileSystemInfos("*", options))
        {
            try
            {
                var exe = entry is DirectoryInfo folder ? PackagedPlayer(folder) : entry as FileInfo;
                if (exe == null || !exe.Extension.Equals(".exe", StringComparison.OrdinalIgnoreCase)) continue;
                var version = PlayerVersion(exe);
                if (version != null && (highest == null || version > highest)) highest = version;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                // A build in progress may have an incomplete manifest or a locked player.
                Debug.WriteLine(ex.Message);
            }
        }

        return highest == null || highest.Build == int.MaxValue
            ? null : new Version(highest.Major, highest.Minor, highest.Build + 1).ToString();
    }

    // BuildAutomation writes a package at the output root. Resolve its exact player
    // from the receipt without scanning subdirectories or counting empty version folders.
    private static FileInfo? PackagedPlayer(DirectoryInfo folder)
    {
        if (!PackageName.IsMatch(folder.Name)) return null;
        string receipt = Path.Combine(folder.FullName, "version.json");
        if (!File.Exists(receipt)) return null;
        using var file = File.OpenRead(receipt);
        var build = JsonSerializer.Deserialize<BuildReceipt>(file);
        if (string.IsNullOrWhiteSpace(build?.buildName) || string.IsNullOrWhiteSpace(build.version)) return null;
        string name = $"{build.buildName}_v{build.version}.exe";
        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !PlayerName.IsMatch(name)) return null;
        var exe = new FileInfo(Path.Combine(folder.FullName, name));
        return exe.Exists && !exe.Attributes.HasFlag(FileAttributes.ReparsePoint) ? exe : null;
    }

    private sealed record BuildReceipt(string? buildName, string? version);

    private static Version? PlayerVersion(FileInfo exe)
    {
        var match = PlayerName.Match(exe.Name);
        if (!match.Success && !Directory.Exists(Path.ChangeExtension(exe.FullName, null) + "_Data"))
            return null;

        // Unity's stock Windows player reports the engine (e.g. 6000.6.10f1)
        // in its version resource. BuildAutomation puts the game version in the EXE name.
        var info = FileVersionInfo.GetVersionInfo(exe.FullName);
        if (!string.IsNullOrWhiteSpace(info.ProductVersion) &&
            Version.TryParse(info.ProductVersion.Trim().TrimStart('v', 'V'), out var product) && product.Build >= 0)
            return product;
        if (match.Success && Version.TryParse(match.Groups[1].Value, out var named)) return named;
        return string.IsNullOrWhiteSpace(info.ProductVersion) &&
            Version.TryParse(info.FileVersion, out var file) && file.Build >= 0 ? file : null;
    }
}
