using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Platform;
using Microsoft.Win32;
using Steamworks;
using static WorkshopModSync.SyncText;

namespace WorkshopModSync;

internal static partial class WorkshopIndex
{
    // Public 0.111.1 predates ModStorage. Keep the existing account-scoped mapping location.
    static partial void LoadOverrides(Dictionary<string, ulong> index)
    {
        if (!MegaCrit.Sts2.Core.Platform.Steam.SteamInitializer.Initialized) return;
        try
        {
            var path = Path.Combine(Godot.OS.GetUserDataDir(), "steam", SteamUser.GetSteamID().ToString(),
                "mod_data", "workshopmodsync-88be295d926d389c", "workshop-items.json");
            if (new FileInfo(path) is not { Exists: true, Length: > 0 and <= 262144 }) return;
            var overrides = JsonSerializer.Deserialize<Dictionary<string, ulong>>(File.ReadAllText(path));
            if (overrides == null) return;
            foreach (var (id, workshopId) in overrides)
                if (ModRequirement.ValidId(id) && workshopId != 0) index[id] = workshopId;
        }
        catch (Exception error) { Log.Warn($"[{Plugin.Id}] workshop-items.json: {error.Message}"); }
    }
}

// Local build only. Never take a depot, build number, file path or URL from a lobby.
internal static class BranchSnapshot
{
    private const string App = "2868840";

    internal static async Task<StagedPackage?> TryStageAsync(ulong item, SteamUGCDetails_t details,
        PackageMod installed, ModRequirement target, Action<string>? progress, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows() || details.m_ulTotalFilesSize == 0
            || details.m_ulTotalFilesSize > 2_147_483_648 || details.m_nPublishedFileId.m_PublishedFileId != item)
            return null;

        var branch = GameBuild.Current().Branch;
        if (branch is not (PlatformBranch.PublicBeta or PlatformBranch.Production)) return null;
        var folder = new DirectoryInfo(installed.Folder);
        while (folder != null && folder.Name != item.ToString(CultureInfo.InvariantCulture)) folder = folder.Parent;
        var workshop = folder?.Parent?.Parent?.Parent;
        if (folder?.Parent?.Name != App || folder.Parent.Parent?.Name != "content" || workshop?.Name != "workshop")
            return null;
        var acf = Path.Combine(workshop.FullName, "appworkshop_" + App + ".acf");
        if (new FileInfo(acf) is not { Exists: true, Length: < 16777216 }) return null;
        var gid = Select(await File.ReadAllTextAsync(acf, token), item, branch.ToName(), details.m_rtimeUpdated);
        if (gid == 0) return null;

        var exe = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam", "SteamExe", null) as string;
        if (string.IsNullOrWhiteSpace(exe) || !Path.IsPathFullyQualified(exe)
            || !string.Equals(Path.GetFileName(exe), "steam.exe", StringComparison.OrdinalIgnoreCase)) return null;
        exe = Path.GetFullPath(exe);
        var running = false;
        foreach (var process in Process.GetProcessesByName("steam"))
        {
            using (process)
            {
                try { running |= string.Equals(process.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase); }
                catch (Exception) { /* Ignore inaccessible processes. */ }
            }
        }
        if (!running) return null;

        var game = Path.GetDirectoryName(Godot.OS.GetExecutablePath())!;
        progress?.Invoke(Text($"Steam 返回旧版，正在核对 {branch.ToName()} 新版…",
            $"Steam supplied an older build. Checking {branch.ToName()}…"));
        Log.Info($"[{Plugin.Id}] Checking Steam item {item}, branch {branch.ToName()}, manifest {gid}.");
        return await StageAsync(game, exe, gid, details.m_ulTotalFilesSize, target, token);
    }

    // Parse only Steam's local numeric entries and exact, single-branch author snapshots.
    internal static ulong Select(string acf, ulong item, string branch, uint updated)
    {
        if (branch is not ("public" or "public-beta")) return 0;
        var fields = new Dictionary<string, string>(StringComparer.Ordinal);
        var stack = new List<string>();
        string? key = null;
        var prefix = "AppWorkshop/WorkshopItemDetails/" + item + "/";
        foreach (Match t in Regex.Matches(acf, "\"([^\"\\r\\n]*)\"|[{}]", RegexOptions.CultureInvariant))
        {
            if (t.Value == "{")
            {
                if (key == null || stack.Count > 12 || key.Contains('/')) return 0;
                stack.Add(key);
                key = null;
            }
            else if (t.Value == "}")
            {
                if (stack.Count == 0 || key != null) return 0;
                stack.RemoveAt(stack.Count - 1);
            }
            else if (key == null) key = t.Groups[1].Value;
            else
            {
                var path = string.Join("/", stack) + "/" + key;
                if (path.StartsWith(prefix, StringComparison.Ordinal) && !fields.TryAdd(path[prefix.Length..], t.Groups[1].Value))
                    return 0;
                key = null;
            }
        }
        if (stack.Count > 0 || key != null || !ulong.TryParse(fields.GetValueOrDefault("latest_manifest"), out var latest)
            || latest == 0 || !ulong.TryParse(fields.GetValueOrDefault("manifest"), out var active) || active == latest
            || !uint.TryParse(fields.GetValueOrDefault("latest_timeupdated"), out var recorded) || recorded != updated
            || !uint.TryParse(fields.GetValueOrDefault("timeupdated"), out var oldTime)) return 0;

        foreach (var (path, value) in fields)
        {
            if (!path.StartsWith("author_snapshots/", StringComparison.Ordinal) || !path.EndsWith("/manifest", StringComparison.Ordinal)
                || value != latest.ToString(CultureInfo.InvariantCulture)) continue;
            var p = path[..^"manifest".Length];
            if (fields.GetValueOrDefault(p + "game_branch_min") == branch
                && fields.GetValueOrDefault(p + "game_branch_max") == branch
                && uint.TryParse(fields.GetValueOrDefault(p + "timeupdated"), out var date)
                && date > oldTime && date <= updated) return latest;
        }
        return 0;
    }

    internal static async Task<StagedPackage?> StageAsync(string game, string steamExe, ulong gid, ulong bytes,
        ModRequirement target, CancellationToken token)
    {
        var steam = Path.GetDirectoryName(steamExe)!;
        var work = Path.Combine(steam, "steamapps", "content", "app_" + App);
        var depot = Path.Combine(work, "depot_" + App);
        var patch = Path.Combine(work, $"state_{App}_{App}.patch");
        var cache = Path.Combine(work, "WorkshopModSync-" + gid);
        var manifest = Path.Combine(steam, "depotcache", $"{App}_{gid}.manifest");
        bool ours = false;
        var source = Directory.Exists(cache) ? cache : depot;
        if (source == depot && !Directory.Exists(depot))
        {
            if (File.Exists(patch)) return null;
            var start = new ProcessStartInfo(steamExe)
            {
                UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = steam
            };
            foreach (var arg in new[] { "-silent", "+download_depot", App, App, gid.ToString(CultureInfo.InvariantCulture) })
                start.ArgumentList.Add(arg);
            token.ThrowIfCancellationRequested();
            using var process = Process.Start(start);
            if (process == null) return null;
            ours = true;
            var clock = Stopwatch.StartNew();
            while (clock.Elapsed < TimeSpan.FromMinutes(5))
            {
                await Task.Delay(750, token);
                if (File.Exists(manifest) && !File.Exists(patch) && Directory.Exists(depot)
                    && (ulong)new DirectoryInfo(depot).EnumerateFiles().Sum(f => f.Length) == bytes) break;
            }
        }

        if (!Directory.Exists(source) || !File.Exists(manifest) || (source == depot && File.Exists(patch)))
            return null;
        var files = await Task.Run(() => DepotFiles.Read(manifest, gid, bytes), token);
        if (!await VerifyAsync(source, files, token)) return null;
        var json = files.Keys.SingleOrDefault(n => n == target.Id + ".json");
        if (json == null || files.Keys.Count(n => n.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) != 1)
            return null;
        var package = PackageMod.Read(new FileInfo(Path.Combine(source, json)));
        if (package == null || !target.Matches(package.Manifest) || !package.HasPayload()) return null;
        var expected = new HashSet<string>(StringComparer.Ordinal) { json };
        if (package.Manifest.hasPck) expected.Add(target.Id + ".pck");
        if (package.Manifest.hasDll) expected.Add(target.Id + ".dll");
        expected.UnionWith(package.ExtraDlls ?? []);
        expected.UnionWith(package.ExtraPcks ?? []);
        if (!expected.SetEquals(files.Keys)) return null;
        if (ours)
        {
            Directory.Move(depot, cache);
            source = cache;
            package = package with { Folder = cache };
        }
        return new StagedPackage([package], ct => InstallAsync(game, source, target.Id, files, ct),
            Source: ModSource.ModsDirectory);
    }

    private static async Task<bool> VerifyAsync(string path, Dictionary<string, byte[]> files, CancellationToken token)
    {
        var dir = new DirectoryInfo(path);
        if ((dir.Attributes & FileAttributes.ReparsePoint) != 0 || dir.GetFileSystemInfos().Length != files.Count)
            return false;
        foreach (var (name, sha1) in files)
        {
            var file = new FileInfo(Path.Combine(path, name));
            if (!file.Exists || file.Length == 0 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
                return false;
            await using var stream = file.OpenRead();
            if (!sha1.SequenceEqual(await SHA1.HashDataAsync(stream, token))) return false;
        }
        return true;
    }

    private static async Task InstallAsync(string game, string source, string id, Dictionary<string, byte[]> files,
        CancellationToken token)
    {
        var mods = Path.Combine(game, "mods");
        var dest = Path.Combine(mods, id);
        if (!ModRequirement.ValidId(id) || id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || id.TrimEnd(' ', '.') != id)
            throw new InvalidDataException();
        if (Directory.Exists(dest))
        {
            if (await VerifyAsync(dest, files, token)) return;
            throw new SyncIssue(Text("已有同名本地目录，请先检查旧版。", "Check the existing local mod folder."));
        }
        var staging = Path.Combine(game, ".WorkshopModSync-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            foreach (var name in files.Keys)
            {
                await using var input = File.OpenRead(Path.Combine(source, name));
                await using var output = new FileStream(Path.Combine(staging, name), FileMode.CreateNew, FileAccess.Write);
                await input.CopyToAsync(output, token);
            }
            if (!await VerifyAsync(staging, files, token)) throw new InvalidDataException("Steam file hash mismatch");
            token.ThrowIfCancellationRequested();
            Directory.CreateDirectory(mods);
            Directory.Move(staging, dest);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                foreach (var name in files.Keys) File.Delete(Path.Combine(staging, name));
                Directory.Delete(staging);
            }
        }
    }
}

// The Steam client stores a length-delimited protobuf payload and metadata in depotcache.
// We only accept flat, fully named files. SHA-1 is the digest Steam supplies for each file.
internal static class DepotFiles
{
    internal static Dictionary<string, byte[]> Read(string path, ulong gid, ulong expectedSize)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        byte[] Section(uint magic)
        {
            if (reader.ReadUInt32() != magic) throw new InvalidDataException();
            var length = reader.ReadInt32();
            if (length is < 1 or > 16777216) throw new InvalidDataException();
            var data = reader.ReadBytes(length);
            if (data.Length != length) throw new EndOfStreamException();
            return data;
        }
        var payload = Section(0x71F617D0);
        var meta = Fields(Section(0x1F4812BE)).ToDictionary(f => f.Key, f => f.Value);
        if (meta[1] != 2868840 || meta[2] != gid || meta[5] != expectedSize) throw new InvalidDataException();
        var files = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        ulong sum = 0;
        foreach (var row in Fields(payload))
        {
            if (row.Key != 1 || files.Count >= 64) throw new InvalidDataException();
            var f = Fields(row.Data).Where(x => x.Key is 1 or 2 or 5).ToDictionary(x => x.Key);
            var name = Encoding.UTF8.GetString(f[1].Data);
            if (!ModRequirement.ValidId(name) || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
                || name.TrimEnd(' ', '.') != name || f[5].Data.Length != 20 || !files.TryAdd(name, f[5].Data))
                throw new InvalidDataException();
            sum = checked(sum + f[2].Value);
        }
        if (sum != expectedSize) throw new InvalidDataException();
        return files;
    }

    private static IEnumerable<(int Key, ulong Value, byte[] Data)> Fields(byte[] buffer)
    {
        using var stream = new MemoryStream(buffer);
        using var input = new BinaryReader(stream);
        while (stream.Position < stream.Length)
        {
            var tag = input.Read7BitEncodedInt();
            if ((tag & 7) == 0)
                yield return (tag >> 3, unchecked((ulong)input.Read7BitEncodedInt64()), []);
            else if ((tag & 7) == 2)
            {
                var length = input.Read7BitEncodedInt();
                if (length < 0 || length > stream.Length - stream.Position) throw new InvalidDataException();
                yield return (tag >> 3, 0, input.ReadBytes(length));
            }
            else throw new InvalidDataException();
        }
    }
}
