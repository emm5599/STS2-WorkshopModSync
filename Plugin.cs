using Godot;
using HarmonyLib;
using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Localization;
using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Nodes.CommonUi;
using MegaCrit.Sts2.Core.Platform.Steam;
using static WorkshopModSync.SyncText;

namespace WorkshopModSync;

[ModInitializer(nameof(Initialize))]
internal static class Plugin
{
    internal const string Id = "WorkshopModSync";
    private static readonly SemaphoreSlim DownloadQueue = new(1);
    private static readonly Dictionary<string, Job> ActiveJobs = new(StringComparer.Ordinal);

    public static void Initialize()
    {
        new Harmony("local.sts2.workshopmodsync").PatchAll(typeof(Plugin).Assembly);
        Log.Info($"[{Id}] Ready at multiplayer mod-mismatch popup.");
    }

    [HarmonyPatch(typeof(NErrorPopup), nameof(NErrorPopup.Create), typeof(NetErrorInfo))]
    private static class ModMismatchPopup
    {
        private static void Postfix(NetErrorInfo info, NErrorPopup? __result)
        {
            if (__result is { } popup && info.GetReason() == NetError.ModMismatch
                && info.ConnectionExtraInfo is { localIsHost: false } mismatch)
            {
                popup.Ready += () => InitializePopup(popup, info, mismatch);
            }
        }
    }

    private static void InitializePopup(NErrorPopup popup, NetErrorInfo info, ConnectionFailureExtraInfo mismatch)
    {
        try
        {
            var vertical = popup.GetNode<NVerticalPopup>("VerticalPopup");
            var title = GameBuild.Current().Label;
            Log.Info($"[{Id}] Comparing room requirements for {title}.");
            var original = NErrorPopup.LocStringFromNetError(info, out _).GetFormattedText();
            var local = ModManager.Mods.ToArray();
            var mappings = WorkshopIndex.Load();
            var seenIds = mappings.Keys.Concat(local.Select(mod => mod.manifest?.id)
                .OfType<string>().Where(ModRequirement.ValidId));
            var room = new RoomMods(mismatch, seenIds);
            var extra = room.Extra.ToArray();
            var extraNote = extra.Length > 0
                ? "\n" + Text("本机多出的玩法模组请在模组管理器停用后重启。",
                    "Disable the extra gameplay mods in the mod manager and restart.")
                : "";

            void Update(string status)
            {
                if (GodotObject.IsInstanceValid(vertical) && vertical.IsInsideTree())
                {
                    vertical.SetText(title, original + "\n\n" + status + extraNote);
                }
            }

            if (room.Missing.Count == 0)
            {
                Update(Text("房主所需的模组已齐全。", "All of the room's required mods are present."));
                return;
            }

            if (!SteamInitializer.Initialized)
            {
                Update(Text("Steam 当前不可用，无法下载工坊模组。",
                    "Steam is unavailable. Start the game through Steam to download Workshop mods."));
                return;
            }

            var key = room.JobKey;
            if (ActiveJobs.TryGetValue(key, out var current))
            {
                Attach(current, Update, popup);
                return;
            }

            var job = new Job();
            ActiveJobs.Add(key, job);
            Attach(job, Update, popup);
            _ = RunAsync(job, key, room, local, mappings);
        }
        catch (Exception error)
        {
            Log.Warn($"[{Id}] Could not start mod sync: {error}");
        }
    }

    private static void Attach(Job job, Action<string> update, Node popup)
    {
        job.Changed += update;
        popup.TreeExiting += () => job.Changed -= update;
        update(job.Status);
    }

    private static async Task RunAsync(Job job, string key, RoomMods room, IReadOnlyList<Mod> local,
        IReadOnlyDictionary<string, ulong> mappings)
    {
        var token = SteamInitializer.DisconnectToken;
        var ready = 0;
        var failures = new List<string>();
        var count = room.Missing.Count;
        try
        {
            await DownloadQueue.WaitAsync(token);
            try
            {
                void ShowProgress(string status) => job.Publish($"{ready + failures.Count + 1}/{count}  {status}");
                var sync = new RoomSync(room, local, mappings, new SteamWorkshop { Progress = ShowProgress },
                    GameBuild.Current().Version, ShowProgress, NextLaunch.Enable);
                foreach (var wireName in room.Missing)
                {
                    try
                    {
                        var target = room.GetMissing(wireName) ?? throw new SyncIssue(
                            Text("无法识别模组 ID 与版本。", "The mod ID and version could not be identified."));
                        await sync.EnsureAsync(target, token);
                        ready++;
                        Log.Info($"[{Id}] Verified {Display(wireName)} for the next launch.");
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        var reason = error switch
                        {
                            SyncIssue => error.Message,
                            TimeoutException => Text("Steam 请求超时。", "The Steam request timed out."),
                            _ => Text("工坊请求出错，详情见游戏日志。", "The Workshop request failed. See the game log.")
                        };
                        failures.Add($"{Display(wireName)} · {reason}");
                        Log.Warn($"[{Id}] {Display(wireName)}: {error}");
                    }
                }
            }
            finally
            {
                DownloadQueue.Release();
            }

            var summary = ready == count
                ? Text($"已校验并启用 {ready}/{count} 个模组及所需前置，重启一次游戏后再进房。",
                    $"Verified and enabled {ready}/{count} mods and their prerequisites. Restart once to rejoin.")
                : Text($"已校验并启用 {ready}/{count} 个模组，仍有 {failures.Count} 项待处理。",
                    $"Verified and enabled {ready}/{count} mods. {failures.Count} still need attention.");
            var details = failures.Count switch
            {
                0 => "",
                1 => "\n" + failures[0],
                _ => "\n" + failures[0] + "\n" + Text("其余详情见游戏日志。", "See the game log for the remaining items.")
            };
            job.Publish(summary + details);
        }
        catch (OperationCanceledException)
        {
            job.Publish(Text("Steam 已断开，同步暂停。", "Steam disconnected. Sync has stopped."));
        }
        catch (Exception error)
        {
            Log.Warn($"[{Id}] Mod sync failed: {error}");
            job.Publish(Text("同步未完成，详情见游戏日志。", "Sync did not complete. See the game log."));
        }
        finally
        {
            ActiveJobs.Remove(key);
        }
    }

    private sealed class Job
    {
        internal string Status { get; private set; } =
            Text("正在排队同步工坊模组…", "Waiting to sync Workshop mods…");

        internal event Action<string>? Changed;

        internal void Publish(string status)
        {
            Status = status;
            Changed?.Invoke(status);
        }
    }
}
