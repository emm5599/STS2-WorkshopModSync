using System.Text.Json;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Transport.Steam;
using MegaCrit.Sts2.Core.Platform;
using Steamworks;
using static WorkshopModSync.SyncText;

namespace WorkshopModSync;

internal interface IWorkshop
{
    Task<ulong> FindAsync(string modId, CancellationToken token);
    Task<StagedPackage> StageAsync(ulong id, ModRequirement? target, CancellationToken token);
}

internal sealed record StagedPackage(IReadOnlyList<PackageMod> Mods, Func<CancellationToken, Task> Activate,
    IReadOnlyList<ulong>? Children = null, ModSource Source = ModSource.SteamWorkshop);

internal sealed record PackageMod(ModManifest Manifest, string Folder)
{
    internal bool HasPayload()
    {
        // The stable build has no extraDlls/extraPcks fields. Read the optional names from JSON instead.
        var dlls = ExtraDlls ?? [];
        var pcks = ExtraPcks ?? [];
        return (!Manifest.hasDll || HasFile(Manifest.id + ".dll", ".dll"))
            && (!Manifest.hasPck || HasFile(Manifest.id + ".pck", ".pck"))
            && dlls.All(name => HasFile(name, ".dll"))
            && pcks.All(name => HasFile(name, ".pck"));
    }

    internal string[]? ExtraDlls { get; init; }
    internal string[]? ExtraPcks { get; init; }

    internal static PackageMod? Read(FileInfo file)
    {
        if (file.Length is <= 0 or > 262144 || (file.Attributes & FileAttributes.ReparsePoint) != 0)
            return null;
        using var stream = file.OpenRead();
        var manifest = ModManifest.ReadFromStream(stream, out _);
        if (manifest == null || !ModRequirement.ValidId(manifest.id)) return null;
        stream.Position = 0;
        using var json = JsonDocument.Parse(stream);
        string[]? Extra(string key) => json.RootElement.TryGetProperty(key, out var value)
            ? value.Deserialize<string[]>() : null;
        return new PackageMod(manifest, file.DirectoryName!)
        {
            ExtraDlls = Extra("extra_dlls"), ExtraPcks = Extra("extra_pcks")
        };
    }

    private bool HasFile(string name, string extension)
    {
        if (!ModRequirement.ValidId(name) || !name.EndsWith(extension, StringComparison.Ordinal))
        {
            return false;
        }

        var file = new FileInfo(Path.Combine(Folder, name));
        return file.Exists && file.Length > 0 && (file.Attributes & FileAttributes.ReparsePoint) == 0;
    }
}

internal sealed partial class SteamWorkshop : IWorkshop
{
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromMinutes(5);
    private const EItemState Busy = EItemState.k_EItemStateDownloading | EItemState.k_EItemStateDownloadPending;

    internal Action<string>? Progress { get; init; }

    public async Task<StagedPackage> StageAsync(
        ulong id, ModRequirement? target, CancellationToken token)
    {
        var handle = new PublishedFileId_t(id);
        var details = await CheckWorkshopItemAsync(handle, token);
        var state = State(handle);
        if ((state & EItemState.k_EItemStateInstalled) != 0
            && (state & (Busy | EItemState.k_EItemStateNeedsUpdate)) == 0)
        {
            var cached = ReadInstalled(handle);
            if (cached.Any(mod => (target?.Matches(mod.Manifest) ?? true) && mod.HasPayload()))
            {
                return new(cached, ct => SubscribeAsync(id, ct), details.Children);
            }
        }

        var completion = new TaskCompletionSource<EResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var callback = Callback<DownloadItemResult_t>.Create(result =>
        {
            if (result.m_unAppID == AppId && result.m_nPublishedFileId == handle)
            {
                completion.TrySetResult(result.m_eResult);
            }
        });

        token.ThrowIfCancellationRequested();
        if (!SteamUGC.DownloadItem(handle, bHighPriority: false) && (State(handle) & Busy) == 0)
        {
            throw new SyncIssue(Text("Steam 拒绝了下载请求。", "Steam did not accept the download request."));
        }

        EResult outcome;
        try
        {
            outcome = await completion.Task.WaitAsync(DownloadTimeout, token);
        }
        catch (TimeoutException)
        {
            throw new SyncIssue(Text("等待下载超时，可在 Steam 的下载页面查看进度。",
                "The download wait timed out. Check the Downloads page in Steam."));
        }

        if (outcome != EResult.k_EResultOK)
        {
            throw new SyncIssue(Text($"Steam 下载失败（{outcome}）。", $"Steam download failed ({outcome})."));
        }

        var downloaded = ReadInstalled(handle);
        if (target != null && downloaded.Count == 1 && downloaded[0].Manifest is { } delivered
            && delivered.id == target.Id && delivered.affectsGameplay == target.Gameplay
            && ModRequirement.CompareVersions(delivered.version, target.ExactVersion ?? target.MinVersion) < 0
            && !ModManager.Mods.Any(m => m.modSource == ModSource.ModsDirectory && m.manifest?.id == target.Id)
            && OperatingSystem.IsWindows())
        {
            var next = await BranchSnapshot.TryStageAsync(id, details.Item, downloaded[0], target, Progress, token);
            if (next != null)
            {
                return next with { Children = details.Children };
            }
        }

        return new(downloaded, ct => SubscribeAsync(id, ct), details.Children);
    }

    private static async Task SubscribeAsync(ulong id, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var handle = new PublishedFileId_t(id);
        if ((State(handle) & EItemState.k_EItemStateSubscribed) != 0)
        {
            return;
        }

        using var call = new SteamCallResult<RemoteStorageSubscribePublishedFileResult_t>(
            SteamUGC.SubscribeItem(handle));
        var result = await call.Task.WaitAsync(QueryTimeout, token);
        if (result.m_eResult != EResult.k_EResultOK || result.m_nPublishedFileId != handle)
        {
            throw new SyncIssue(Text($"Steam 订阅失败（{result.m_eResult}）。",
                $"Steam subscription failed ({result.m_eResult})."));
        }
    }

    private static IReadOnlyList<PackageMod> ReadInstalled(PublishedFileId_t id)
    {
        if (!SteamUGC.GetItemInstallInfo(id, out _, out var path, 4096, out _)
            || !Path.IsPathFullyQualified(path) || !Directory.Exists(path))
        {
            return [];
        }

        var mods = new List<PackageMod>();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            MaxRecursionDepth = 16,
            AttributesToSkip = FileAttributes.Hidden | FileAttributes.ReparsePoint,
            IgnoreInaccessible = false
        };
        foreach (var file in new DirectoryInfo(path).EnumerateFiles("*.json", options))
        {
            if (file.Extension != ".json" || file.Length > 262_144)
            {
                continue;
            }

            try
            {
                if (PackageMod.Read(file) is { } mod)
                {
                    mods.Add(mod);
                }
            }
            catch (JsonException)
            {
                // Workshop packages can contain data JSON alongside their manifests.
            }
            catch (InvalidOperationException)
            {
                // A JSON array or primitive is not a mod manifest.
            }
        }

        return mods;
    }
}
