using System.Text.Json;
using System.Text.RegularExpressions;
using MegaCrit.Sts2.Core.Debug;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Platform;
using MegaCrit.Sts2.Core.Platform.Steam;
using Steamworks;

namespace WorkshopModSync;

internal readonly record struct GameBuild(PlatformBranch Branch, string Version)
{
    internal static GameBuild Current()
    {
        var version = ReleaseInfoManager.Instance.ReleaseInfo?.Version ?? "?";
        var detected = SteamInitializer.Initialized ? PlatformUtil.GetPlatformBranch() : PlatformBranch.None;
        if (SteamInitializer.Initialized && SteamApps.GetCurrentBetaName(out var beta, 128))
            detected = PlatformBranchExtensions.FromName(beta) ?? detected;
        return Identify(detected, version);
    }

    internal static GameBuild Identify(PlatformBranch branch, string version)
    {
        var raw = version.Trim().TrimStart('v', 'V');
        if (branch == PlatformBranch.None)
            branch = raw switch
            {
                "0.111.1" => PlatformBranch.Production,
                "0.115.0" => PlatformBranch.PublicBeta,
                _ => PlatformBranch.None
            };
        return new(branch, raw);
    }

    internal string Label => (Branch switch
    {
        PlatformBranch.Production => SyncText.Text("正式版", "Stable"),
        PlatformBranch.PublicBeta => SyncText.Text("测试版", "Public beta"),
        PlatformBranch.None => SyncText.Text("未知分支", "Unknown branch"),
        _ => Branch.ToString()
    }) + " " + SyncText.Display(Version);
}

internal sealed class SyncIssue(string message, bool incompatible = false) : Exception(message)
{
    internal bool Incompatible { get; } = incompatible;
}

internal static class SyncText
{
    internal static string Text(string chinese, string english) =>
        LocManager.Instance?.Language is "zhs" or "zht" ? chinese : english;

    internal static string Display(string text)
    {
        var safe = string.Concat(text.Where(character => !char.IsControl(character)))
            .Replace('[', '［').Replace(']', '］');
        return safe.Length <= 100 ? safe : safe[..97] + "...";
    }
}

internal sealed record ModRequirement(
    string Id, string? ExactVersion, bool Gameplay, string? MinVersion = null)
{
    private static readonly Regex VersionSuffix =
        new(@"^(.+?)-([vV]?[0-9][0-9A-Za-z.+_-]*|)$", RegexOptions.CultureInvariant);

    internal string WireName => ExactVersion is null ? Id : $"{Id}-{ExactVersion}";

    internal static ModRequirement? Parse(string name, bool gameplay, IEnumerable<string> knownIds)
    {
        if (string.IsNullOrEmpty(name) || name.Length > 256 || name.Any(char.IsControl))
        {
            return null;
        }

        var match = VersionSuffix.Match(name);
        var knownId = knownIds.FirstOrDefault(id => id.Length >= match.Groups[1].Length
            && name.StartsWith(id + "-", StringComparison.Ordinal));
        if (knownId is not null)
        {
            return new ModRequirement(knownId, name[(knownId.Length + 1)..], gameplay);
        }

        return match.Success && ValidId(match.Groups[1].Value)
            ? new ModRequirement(match.Groups[1].Value, match.Groups[2].Value, gameplay)
            : null;
    }

    internal bool Matches(ModManifest manifest) =>
        manifest.id == Id
        && manifest.affectsGameplay == Gameplay
        && (ExactVersion is null || ExactVersion == (manifest.version ?? ""))
        && MeetsVersion(manifest.version, MinVersion);

    internal static bool MeetsVersion(string? version, string? minimum) =>
        string.IsNullOrEmpty(minimum) || CompareVersions(version, minimum) is >= 0;

    internal static int? CompareVersions(string? version, string? other) =>
        SemanticVersion.TryFromString(version ?? "", out var actual)
        && SemanticVersion.TryFromString(other ?? "", out var required) && actual is not null
            ? actual.CompareTo(required)
            : null;

    internal static bool ValidId(string? id) =>
        !string.IsNullOrWhiteSpace(id) && id is not "." and not ".."
        && id.IndexOfAny(['/', '\\', ':']) < 0 && !id.Any(char.IsControl);

    internal static string NameOf(ModManifest manifest) => $"{manifest.id}-{manifest.version}";
}

internal sealed class RoomMods
{
    private readonly string[] _missing;
    private readonly string[] _extra;
    private readonly string[] _knownIds;

    internal RoomMods(ConnectionFailureExtraInfo info, IEnumerable<string> knownIds)
    {
        _missing = info.GetMissingModsOnLocal(nonGameplay: false).ToArray();
        _extra = info.GetMissingModsOnRemote(nonGameplay: false).ToArray();
        HostGameplay = new HashSet<string>(info.remoteInfo.gameplayAffectingMods ?? [], StringComparer.Ordinal);
        _knownIds = knownIds.Distinct(StringComparer.Ordinal).OrderByDescending(id => id.Length).ToArray();
    }

    internal IReadOnlyList<string> Missing => _missing;
    internal IReadOnlySet<string> HostGameplay { get; }

    internal string JobKey => JsonSerializer.Serialize(new[]
    {
        HostGameplay.Order(StringComparer.Ordinal).ToArray(),
        _missing.Order(StringComparer.Ordinal).ToArray(),
        _extra.Order(StringComparer.Ordinal).ToArray()
    });

    internal ModRequirement? GetMissing(string wireName) => ModRequirement.Parse(wireName, true, _knownIds);

    internal IEnumerable<string> Extra
    {
        get
        {
            var updating = _missing.Select(GetMissing).OfType<ModRequirement>().Select(mod => mod.Id)
                .ToHashSet(StringComparer.Ordinal);
            return _extra.Where(name => GetMissing(name) is not { } mod || !updating.Contains(mod.Id));
        }
    }

    internal ModRequirement GetDependency(ModDependency dependency)
    {
        var ids = _knownIds.Contains(dependency.id, StringComparer.Ordinal)
            ? _knownIds
            : _knownIds.Append(dependency.id).OrderByDescending(id => id.Length).ToArray();
        var match = HostGameplay.Select(name => ModRequirement.Parse(name, true, ids))
            .FirstOrDefault(mod => mod?.Id == dependency.id);
        return match is null
            ? new ModRequirement(dependency.id, null, false, dependency.minVersion)
            : match with { MinVersion = dependency.minVersion };
    }
}

internal static partial class WorkshopIndex
{
    private static readonly Dictionary<string, ulong> Known = new(StringComparer.Ordinal)
    {
        ["AutoAnthony"] = 3786611028,
        ["QuickRestart"] = 3737322022,
        ["BaseLib"] = 3737335127,
        ["BaseLibCompatibilityHelper"] = 3737335127,
        ["Chaos_XC_necrobinder01"] = 3747788291,
        ["CombatSolver"] = 3790899961,
        ["HextechRunes"] = 3747501308,
        ["HextechRunesSponsorPack"] = 3749708876,
        ["Mesugaki"] = 3748603697,
        ["RegentFX"] = 3747497501,
        ["STS2-MultiplayerLimitBreak"] = 3747606832,
        ["STS2-RitsuLib"] = 3747602295,
        ["STS2_Things"] = 3747607944,
        ["TheShame"] = 3830644624,
        ["TreasureVault"] = 3826727225
    };

    internal static Dictionary<string, ulong> Load()
    {
        var index = new Dictionary<string, ulong>(Known, StringComparer.Ordinal);
        LoadOverrides(index);
        return index;
    }

    static partial void LoadOverrides(Dictionary<string, ulong> index);

    internal static async Task<ulong> ResolveAsync(string id, IReadOnlyDictionary<string, ulong> mappings,
        IReadOnlyList<Mod> local, Func<string, CancellationToken, Task<ulong>> search, CancellationToken token)
    {
        if (mappings.TryGetValue(id, out var mapped))
        {
            return mapped;
        }

        var installed = local.Where(mod => mod.manifest?.id == id && mod.workshopId.HasValue)
            .Select(mod => mod.workshopId!.Value).Distinct().ToArray();
        if (installed.Length > 1)
        {
            throw new SyncIssue(SyncText.Text("有多个同 ID 的工坊条目，需要指定工坊编号。",
                "Multiple listings use this ID. Specify the intended Workshop ID."));
        }

        var result = installed.Length == 1 ? installed[0] : await search(id, token);
        return result != 0 ? result : throw new SyncIssue(SyncText.Text(
            "没有找到可确认的工坊条目。", "No exact Workshop listing found."));
    }
}
