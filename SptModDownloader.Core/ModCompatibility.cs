using System.Diagnostics;

namespace SptModDownloader.Core;

/// <summary>
/// The checks SPT and BepInEx make when loading mods, done ahead of time from the dll metadata:
/// the SPT version range of server mods, dependencies (present, and in the accepted version range),
/// incompatibilities, and the same plugin installed twice.
/// </summary>
public static class ModCompatibility
{
    /// <summary>One mod dll found on disk.</summary>
    public sealed record InstalledDll(ScanSide Side, string Item, DllInfo Info);

    /// <summary>SPT's version, from SPTarkov.Server.Core.dll ("4.1.6-RELEASE+…" gives "4.1.6").</summary>
    public static string? SptVersion(SptInstall spt)
    {
        var core = Path.Combine(spt.ServerDir, "SPTarkov.Server.Core.dll");
        if (!File.Exists(core))
        {
            return null;
        }

        var info = FileVersionInfo.GetVersionInfo(core);
        return SemVer.Parse(info.ProductVersion ?? info.FileVersion) is { } v ? $"{v.Major}.{v.Minor}.{v.Patch}" : null;
    }

    /// <summary>Every mod dll in BepInEx\plugins (including SPT's own client plugins) and user\mods.</summary>
    public static List<InstalledDll> FindInstalled(SptInstall spt)
    {
        var result = new List<InstalledDll>();
        void Add(ScanSide side, string dir)
        {
            if (!Directory.Exists(dir))
            {
                return;
            }

            foreach (var dll in Directory.EnumerateFiles(dir, "*.dll", SearchOption.AllDirectories))
            {
                if (DllMetadata.Read(dll) is { IsMod: true, Guid: not null } info)
                {
                    var relative = Path.GetRelativePath(dir, dll);
                    var top = relative.Split(Path.DirectorySeparatorChar)[0];
                    result.Add(new InstalledDll(side, Path.GetRelativePath(spt.Root, Path.Combine(dir, top)), info));
                }
            }
        }

        Add(ScanSide.Client, Path.Combine(spt.Root, "BepInEx", "plugins"));
        Add(ScanSide.Server, Path.Combine(spt.ServerDir, "user", "mods"));
        return result;
    }

    /// <summary>
    /// Version on disk per GUID, for matching sp-mod.com GUIDs. Each dll GUID also answers for its shorter
    /// forms ("com.chazut.orbit.server" for "com.chazut.orbit"); exact GUIDs win over shortened ones.
    /// </summary>
    public static Dictionary<string, string> GuidVersions(IEnumerable<InstalledDll> installed)
    {
        var dlls = installed.ToList();
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var dll in dlls)
        {
            map.TryAdd(dll.Info.Guid!.Trim(), dll.Info.Version ?? "?");
        }

        foreach (var dll in dlls)
        {
            var g = dll.Info.Guid!.Trim();
            while (g.Count(c => c == '.') >= 2)
            {
                g = g[..g.LastIndexOf('.')];
                map.TryAdd(g, dll.Info.Version ?? "?");
            }
        }

        return map;
    }

    /// <summary>Problems per item (the top-level plugin or mod folder they are in).</summary>
    public static Dictionary<string, List<string>> Check(
        IReadOnlyList<InstalledDll> installed, string? sptVersion, Func<string, string?> nameForGuid)
    {
        var problems = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        void Report(string item, string problem)
        {
            if (!problems.TryGetValue(item, out var list))
            {
                problems[item] = list = [];
            }

            if (!list.Contains(problem))
            {
                list.Add(problem);
            }
        }

        var byGuid = installed
            .GroupBy(d => (d.Side, Guid: d.Info.Guid!.ToLowerInvariant()))
            .ToDictionary(g => g.Key, g => g.ToList());
        string Name(string guid, ScanSide side) =>
            nameForGuid(guid) ?? byGuid.GetValueOrDefault((side, guid.ToLowerInvariant()))?.First().Info.Name ?? guid;

        foreach (var dll in installed)
        {
            var info = dll.Info;

            if (dll.Side == ScanSide.Server && info.SptVersion is { } range && sptVersion is not null &&
                SemVer.Satisfies(sptVersion, range) == false)
            {
                Report(dll.Item, $"{info.Name} is made for SPT {range}; this is SPT {sptVersion}");
            }

            foreach (var dep in info.Deps)
            {
                var found = byGuid.GetValueOrDefault((dll.Side, dep.Guid.ToLowerInvariant()));
                if (found is null)
                {
                    if (dep.Hard)
                    {
                        var label = Name(dep.Guid, dll.Side);
                        Report(dll.Item, $"{info.Name} needs {label}{(dep.Range is null ? "" : $" {dep.Range}")}{(label == dep.Guid ? "" : $" ({dep.Guid})")}, which is not installed");
                    }

                    continue;
                }

                var version = found[0].Info.Version;
                var ok = dep.Range is null ? true
                    : dep.IsMinimum ? SemVer.Compare(version, dep.Range) is not < 0
                    : SemVer.Satisfies(version, dep.Range) is not false;
                if (!ok)
                {
                    Report(dll.Item, $"{info.Name} needs {Name(dep.Guid, dll.Side)} {(dep.IsMinimum ? $"{dep.Range} or newer" : dep.Range)}; {version} is installed");
                }
            }

            foreach (var guid in info.Incompatible)
            {
                if (byGuid.GetValueOrDefault((dll.Side, guid.ToLowerInvariant())) is { } other)
                {
                    Report(dll.Item, $"{info.Name} does not work together with {Name(guid, dll.Side)}, which is installed ({other[0].Item})");
                }
            }
        }

        // The same plugin twice: BepInEx / SPT load only one, often an old copy left behind.
        foreach (var ((side, guid), copies) in byGuid)
        {
            var items = copies.Select(c => c.Item).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (items.Count > 1)
            {
                foreach (var item in items)
                {
                    Report(item, $"{copies[0].Info.Name} ({guid}) is installed {items.Count} times: " +
                        string.Join(", ", copies.Select(c => $"{c.Item} {c.Info.Version}")));
                }
            }
        }

        return problems;
    }
}
