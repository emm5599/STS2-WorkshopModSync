using MegaCrit.Sts2.Core.Logging;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Saves;
using static WorkshopModSync.SyncText;

namespace WorkshopModSync;

// Set next-launch preferences through the game. Never load new code into the running game.
internal static class NextLaunch
{
    internal static void Enable(string[] ids, ModSource source)
    {
        var manager = SaveManager.Instance;
        if (manager.SettingsSave.ModSettings is not { } settings)
            throw new SyncIssue(Text("游戏未提供模组设置，请在 Modding 中启用。",
                "Mod settings unavailable. Enable the mod in Modding."));
        if (!Apply(settings, ids, source)) return;
        manager.SaveSettings();
        Log.Info($"[{Plugin.Id}] Enabled for next launch ({source}): {string.Join(", ", ids)}.");
    }

    internal static bool Apply(ModSettings settings, string[] ids, ModSource source)
    {
        if (!settings.PlayerAgreedToModLoading || source is not (ModSource.SteamWorkshop or ModSource.ModsDirectory)
            || ids.Any(id => !ModRequirement.ValidId(id) || id == Plugin.Id))
            throw new SyncIssue(Text("无法安全启用这些模组，请检查 Modding。", "Check mod permissions in Modding."));

        var changed = false;
        foreach (var id in ids.Distinct(StringComparer.Ordinal))
        {
            // IsModDisabled checks the pair (ID, source). Do not enable the other copy of the same ID.
            var found = false;
            foreach (var saved in settings.ModList)
            {
                if (saved.Id != id || saved.Source != source) continue;
                found = true;
                if (saved.IsEnabled) continue;
                saved.IsEnabled = true;
                changed = true;
            }
            if (found) continue;
            settings.ModList.Add(new SettingsSaveMod { Id = id, Source = source, IsEnabled = true });
            changed = true;
        }
        return changed;
    }
}
