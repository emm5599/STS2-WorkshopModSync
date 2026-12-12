using System.Text.Json;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer.Transport.Steam;
using MegaCrit.Sts2.Core.Platform;
using Steamworks;
using static WorkshopModSync.SyncText;

namespace WorkshopModSync;

internal sealed record WorkshopListing(SteamUGCDetails_t Item, IReadOnlyList<ulong> Children);

internal sealed partial class SteamWorkshop
{
    private static readonly AppId_t AppId = new(2868840);
    private static readonly TimeSpan QueryTimeout = TimeSpan.FromSeconds(20);
    public async Task<ulong> FindAsync(string modId, CancellationToken token)
    {
        var candidates = new HashSet<ulong>();
        var normalizedId = NormalizeTitle(modId);
        const int maxPages = 4;
        for (uint page = 1; page <= maxPages; page++)
        {
            token.ThrowIfCancellationRequested();
            var query = SteamUGC.CreateQueryAllUGCRequest(
                EUGCQuery.k_EUGCQuery_RankedByTextSearch, EUGCMatchingUGCType.k_EUGCMatchingUGCType_Items,
                AppId, AppId, page);
            try
            {
                SteamUGC.SetSearchText(query, modId);
                SteamUGC.SetReturnMetadata(query, true);
                SteamUGC.SetReturnKeyValueTags(query, true);
                var response = await QueryAsync(query, token);
                for (uint index = 0; index < response.m_unNumResultsReturned; index++)
                {
                    if (SteamUGC.GetQueryUGCResult(query, index, out var item)
                        && ValidItem(item, allowSubscribed: true)
                        && (string.Equals(item.m_rgchTitle.Trim(), modId, StringComparison.OrdinalIgnoreCase)
                            || (normalizedId.Length >= 4 && NormalizeTitle(item.m_rgchTitle) == normalizedId)
                            || DeclaresModId(query, index, modId)))
                    {
                        candidates.Add(item.m_nPublishedFileId.m_PublishedFileId);
                    }
                }

                if (candidates.Count > 1)
                {
                    throw new SyncIssue(Text("有多个工坊条目精确匹配，需要指定工坊编号。",
                        "Several Workshop listings match. Add their intended Workshop ID to the local mapping."));
                }

                if (response.m_unNumResultsReturned < 50 || page * 50 >= response.m_unTotalMatchingResults)
                {
                    return candidates.SingleOrDefault();
                }
            }
            finally
            {
                Release(query);
            }
        }

        throw new SyncIssue(
            Text("工坊搜索结果过多且没有精确匹配，需要指定工坊编号。",
            "Too many Workshop search results. Add the intended Workshop ID to the local mapping."));
    }

    private static string NormalizeTitle(string title) =>
        string.Concat(title.Where(char.IsLetterOrDigit)).ToUpperInvariant();

    internal static async Task<WorkshopListing> CheckWorkshopItemAsync(PublishedFileId_t itemId, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var query = SteamUGC.CreateQueryUGCDetailsRequest([itemId], 1);
        try
        {
            if (query == UGCQueryHandle_t.Invalid || !SteamUGC.SetReturnChildren(query, true))
            {
                throw new SyncIssue(Text("Steam 无法查询前置模组。", "Steam cannot query dependencies."));
            }

            var response = await QueryAsync(query, token);
            if (response.m_unNumResultsReturned != 1
                || !SteamUGC.GetQueryUGCResult(query, 0, out var item)
                || item.m_nPublishedFileId != itemId || !ValidItem(item, allowSubscribed: true))
            {
                throw new SyncIssue(Text($"工坊条目 {itemId} 不可用。", $"Workshop item {itemId} is unavailable."));
            }

            var branches = new List<(string MinBranch, string MaxBranch)>();
            var count = SteamUGC.GetNumSupportedGameVersions(query, 0);
            for (uint index = 0; index < count; index++)
            {
                if (SteamUGC.GetSupportedGameVersionData(query, 0, index, out var min, out var max, 256))
                {
                    branches.Add((min, max));
                }
            }

            RequireBranch(GameBuild.Current().Branch, count, branches);

            if (item.m_unNumChildren > 100)
            {
                throw new SyncIssue(Text("条目的前置过多，请在工坊确认。", "Too many dependencies. Check the Workshop page."));
            }

            var children = new PublishedFileId_t[item.m_unNumChildren];
            if (children.Length != 0 && !SteamUGC.GetQueryUGCChildren(query, 0, children, item.m_unNumChildren))
            {
                throw new SyncIssue(Text("无法读取工坊前置列表。", "Could not read the Workshop dependencies."));
            }

            return new(item, children.Select(c => c.m_PublishedFileId).Where(id => id != 0).Distinct().ToArray());
        }
        finally
        {
            Release(query);
        }
    }

    internal static void RequireBranch(PlatformBranch current, uint reported,
        IReadOnlyList<(string MinBranch, string MaxBranch)> ranges)
    {
        if (reported != ranges.Count || current == PlatformBranch.None)
            throw new SyncIssue(Text("无法确认游戏分支，已跳过。", "Cannot verify the game branch. Skipped."), true);
        // An item with no declared ranges is unrestricted by Steam. The local edition
        // checks min_game_version in the delivered manifest before subscribing.
        if (reported == 0 || ModManager.EvaluateBranchSupport(current, ranges).IsSupported) return;
        if (ranges.All(r => r.MinBranch == "public" && r.MaxBranch == "public"))
            throw new SyncIssue(Text("仅支持正式版，已跳过。", "Stable only. Skipped."), true);
        if (ranges.All(r => r.MinBranch == "public-beta" && r.MaxBranch == "public-beta"))
            throw new SyncIssue(Text("仅支持测试版，已跳过。", "Public beta only. Skipped."), true);
        throw new SyncIssue(Text("此模组不支持当前分支，已跳过。", "Incompatible game branch. Skipped."), true);
    }

    private static async Task<SteamUGCQueryCompleted_t> QueryAsync(UGCQueryHandle_t query, CancellationToken token)
    {
        if (query == UGCQueryHandle_t.Invalid)
        {
            throw new SyncIssue(Text("Steam 无法创建工坊查询。", "Steam could not create the Workshop query."));
        }

        using var call = new SteamCallResult<SteamUGCQueryCompleted_t>(SteamUGC.SendQueryUGCRequest(query));
        var result = await call.Task.WaitAsync(QueryTimeout, token);
        if (result.m_eResult != EResult.k_EResultOK)
        {
            throw new SyncIssue(Text($"工坊查询失败（{result.m_eResult}）。",
                $"Workshop lookup failed ({result.m_eResult})."));
        }

        return result;
    }

    private static void Release(UGCQueryHandle_t query)
    {
        if (query != UGCQueryHandle_t.Invalid)
        {
            SteamUGC.ReleaseQueryUGCRequest(query);
        }
    }

    private static bool ValidItem(SteamUGCDetails_t item, bool allowSubscribed) =>
        item.m_eResult == EResult.k_EResultOK && item.m_nConsumerAppID == AppId
        && !item.m_bBanned
        && (item.m_eFileType is EWorkshopFileType.k_EWorkshopFileTypeCommunity
            or EWorkshopFileType.k_EWorkshopFileTypeGameManagedItem)
        && (item.m_eVisibility is ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityPublic
            or ERemoteStoragePublishedFileVisibility.k_ERemoteStoragePublishedFileVisibilityUnlisted
            || (allowSubscribed && (State(item.m_nPublishedFileId) & EItemState.k_EItemStateSubscribed) != 0));

    private static bool DeclaresModId(UGCQueryHandle_t query, uint index, string modId)
    {
        if (SteamUGC.GetQueryUGCKeyValueTag(query, index, "mod_id", out var declared, 512) && declared == modId)
        {
            return true;
        }

        if (!SteamUGC.GetQueryUGCMetadata(query, index, out var metadata, 8192)
            || !metadata.TrimStart().StartsWith('{'))
        {
            return false;
        }

        try
        {
            using var document = JsonDocument.Parse(metadata);
            return document.RootElement.TryGetProperty("id", out var value)
                && value.ValueKind == JsonValueKind.String && value.GetString() == modId;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static EItemState State(PublishedFileId_t id) => (EItemState)SteamUGC.GetItemState(id);

}
