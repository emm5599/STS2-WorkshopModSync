using MegaCrit.Sts2.Core.Modding;
using static WorkshopModSync.SyncText;

namespace WorkshopModSync;

internal sealed class RoomSync(
    RoomMods room,
    IReadOnlyList<Mod> local,
    IReadOnlyDictionary<string, ulong> mappings,
    IWorkshop workshop,
    string? gameVersion,
    Action<string> progress,
    Action<string[], ModSource> enable)
{
    private readonly Dictionary<string, ModManifest> _verified = new(StringComparer.Ordinal);
    private readonly HashSet<ulong> _visiting = [];
    private readonly HashSet<ulong> _activated = [];

    internal async Task EnsureAsync(ModRequirement target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if ((_verified.TryGetValue(target.Id, out var verified) && target.Matches(verified))
            || local.Any(mod => mod.state == ModLoadState.Loaded && mod.manifest is { } manifest
                && target.Matches(manifest)))
        {
            return;
        }

        if (_verified.ContainsKey(target.Id))
            throw new SyncIssue(Text("前置模组的版本要求冲突。", "Conflicting dependency versions."));

        CheckInstalled(target);
        progress(Text($"正在匹配 {Display(target.WireName)}…", $"Finding {Display(target.WireName)}…"));
        var itemId = await WorkshopIndex.ResolveAsync(target.Id, mappings, local, workshop.FindAsync, token);
        await EnsureItemAsync(itemId, target, token);
    }

    private async Task EnsureItemAsync(ulong itemId, ModRequirement? target, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var label = target == null ? Text($"工坊前置 {itemId}", $"Workshop dependency {itemId}") : Display(target.WireName);
        if (_activated.Contains(itemId))
        {
            if (target != null && (!_verified.TryGetValue(target.Id, out var found) || !target.Matches(found)))
                throw new SyncIssue(Text("工坊前置不符合版本要求。", "The Workshop dependency has an incompatible version."));
            return;
        }
        if (_visiting.Count >= 32 || _activated.Count >= 80)
            throw new SyncIssue(Text("前置过多，请在工坊检查依赖。", "Check the dependency list on Steam."));
        if (!_visiting.Add(itemId))
        {
            throw new SyncIssue(Text($"模组前置形成循环（{label}）。",
                $"Circular mod dependency involving {label}."));
        }

        try
        {
            progress(Text($"Steam 正在获取并校验 {label}…", $"Steam is fetching and verifying {label}…"));
            var package = await workshop.StageAsync(itemId, target, token);
            var bundled = ValidatePackage(target, package, itemId);

            foreach (var child in package.Children ?? [])
            {
                if (_activated.Contains(child)) continue;
                var declared = bundled.Values.SelectMany(m => m.dependencies ?? [])
                    .Where(d => d?.id != null && mappings.GetValueOrDefault(d.id) == child)
                    .Select(d => room.GetDependency(d)).FirstOrDefault();
                var installed = local.Where(m => m.workshopId == child).ToArray();
                if (declared != null && local.Any(m => m.state == ModLoadState.Loaded && m.manifest is { } mf
                    && declared.Matches(mf))) continue;
                if (installed.Any(m => m.state == ModLoadState.Loaded && m.manifest is { } mft
                    && (declared?.Matches(mft) ?? true))) continue;
                if (declared != null) CheckInstalled(declared);
                await EnsureItemAsync(child, declared, token);
            }

            foreach (var dependency in bundled.Values.SelectMany(manifest => manifest.dependencies ?? []))
            {
                if (!ModRequirement.ValidId(dependency?.id))
                {
                    throw new SyncIssue(Text("前置模组的 ID 无效。", "Invalid dependency ID."));
                }

                var required = room.GetDependency(dependency!);
                if (bundled.TryGetValue(required.Id, out var included))
                {
                    if (!required.Matches(included))
                    {
                        throw new SyncIssue(Text($"安装包内的前置版本不匹配（{Display(required.WireName)}）。",
                            $"The bundled dependency does not match {Display(required.WireName)}."));
                    }

                    continue;
                }

                try
                {
                    await EnsureAsync(required, token);
                }
                catch (SyncIssue issue)
                {
                    throw new SyncIssue(Text($"缺少前置 {Display(required.WireName)}。{issue.Message}",
                        $"Required dependency {Display(required.WireName)}: {issue.Message}"));
                }
            }

            token.ThrowIfCancellationRequested();
            await package.Activate(token);
            enable(bundled.Keys.ToArray(), package.Source);
            _activated.Add(itemId);
            foreach (var manifest in bundled.Values)
            {
                _verified[manifest.id!] = manifest;
            }
        }
        finally
        {
            _visiting.Remove(itemId);
        }
    }

    private void CheckInstalled(ModRequirement target)
    {
        foreach (var mod in local.Where(mod => mod.manifest?.id == target.Id))
        {
            var manifest = mod.manifest!;
            if (mod.state == ModLoadState.Disabled && mod.modSource != ModSource.SteamWorkshop
                && target.Matches(manifest))
            {
                throw new SyncIssue(Text("所需版本已安装，请在模组管理器启用后重启。",
                    "The required version is installed. Enable it in the mod manager and restart."));
            }

            if (mod.state != ModLoadState.Loaded || target.ExactVersion is not { } exact)
            {
                continue;
            }

            var comparison = ModRequirement.CompareVersions(manifest.version, exact);
            if (mod.modSource == ModSource.ModsDirectory && comparison is null or >= 0)
            {
                throw new SyncIssue(Text("本地手动安装的版本会覆盖工坊版，请在模组管理器处理后重试。",
                    "A manually installed copy would take precedence. Resolve it in the mod manager and retry."));
            }

            if (comparison > 0)
            {
                throw new SyncIssue(Text($"本机已有 {Display(manifest.version ?? "")}，工坊会按游戏分支提供版本，无法指定旧版。",
                    $"Version {Display(manifest.version ?? "")} is installed. Workshop selects the branch build and cannot request an older version."));
            }
        }
    }

    private Dictionary<string, ModManifest> ValidatePackage(ModRequirement? target, StagedPackage staged, ulong item)
    {
        var package = staged.Mods;
        if (package.Count == 0)
            throw new SyncIssue(Text("工坊包没有可用的模组清单。", "No mod manifest found in the Workshop item."));
        if (target != null && !package.Any(mod => target.Matches(mod.Manifest)))
        {
            var delivered = package.FirstOrDefault(mod => mod.Manifest.id == target.Id)?.Manifest;
            throw delivered is null
                ? new SyncIssue(Text("下载包的模组 ID 与房间要求不符。", "The package did not contain the required mod ID."))
                : new SyncIssue(Text($"工坊目前提供 {Display(delivered.version ?? "无版本号")}，房间需要 {Display(target.ExactVersion ?? target.MinVersion ?? target.Id)}。",
                    $"Steam supplied {Display(delivered.version ?? "an unversioned build")}; the room requires {Display(target.ExactVersion ?? target.MinVersion ?? target.Id)}."));
        }

        var bundled = new Dictionary<string, ModManifest>(StringComparer.Ordinal);
        foreach (var mod in package)
        {
            var manifest = mod.Manifest;
            if (!ModRequirement.ValidId(manifest.id) || manifest.id == Plugin.Id ||
                local.Any(m => m.manifest?.id == manifest.id && m.modSource == staged.Source
                    && (staged.Source == ModSource.ModsDirectory || m.workshopId != item)))
                throw new SyncIssue(Text("有同 ID 的其他副本，请先在 Modding 核对。",
                    "Resolve the other copy of this mod ID in Modding first."));
            if (manifest.id != target?.Id && target != null && !manifest.affectsGameplay
                && !package.Any(p => p.Manifest.dependencies?.Any(d => d?.id == manifest.id) == true)
                && local.Any(m => m.state == ModLoadState.Disabled && m.manifest?.id == manifest.id
                    && m.modSource == staged.Source))
                throw new SyncIssue(Text("包中含有被手动停用的附加模组，请先在 Modding 核对。",
                    "A bundled optional mod was manually disabled. Check Modding first."));
            if (!bundled.TryAdd(manifest.id!, manifest))
            {
                throw new SyncIssue(Text("工坊包中有同 ID 的多个副本。", "The Workshop package contains duplicate mod IDs."));
            }

            if (manifest.affectsGameplay && !room.HostGameplay.Contains(ModRequirement.NameOf(manifest)))
            {
                throw new SyncIssue(Text($"安装包还包含房主未启用的玩法模组 {Display(ModRequirement.NameOf(manifest))}。",
                    $"The package also contains {Display(ModRequirement.NameOf(manifest))}, which the room does not use."));
            }

            if (!mod.HasPayload() || !ModRequirement.MeetsVersion(gameVersion, manifest.minGameVersion)
                || ((mod.ExtraDlls?.Length > 0 || mod.ExtraPcks?.Length > 0)
                    && ModRequirement.CompareVersions(gameVersion, "0.115.0") < 0))
            {
                throw new SyncIssue(Text("安装包缺少文件或要求更新的游戏版本。",
                    "The package is incomplete or requires a newer game version."));
            }
        }

        return bundled;
    }
}
