# 联机mod同步 · 本地版

**AI制作**，适用于《杀戮尖塔 2》Windows Steam 版。加入房间遇到「模组不匹配」时，客户端会自动比较房主所需的玩法模组，查找 Steam 创意工坊条目并检查前置。房主无需安装本工具。

[下载本地版 v1.2.0](https://github.com/emm5599/STS2-WorkshopModSync/releases/download/v1.2.0/WorkshopModSync-local-v1.2.0.zip) · [查看所有版本](https://github.com/emm5599/STS2-WorkshopModSync/releases) · [Steam 创意工坊版](https://steamcommunity.com/sharedfiles/filedetails/?id=3855121390)

## 两版有什么区别

两个版本都能识别游戏正式版和测试版。**只装其中一个**，两者共用模组 ID `WorkshopModSync`。已在正式版 `0.111.1` 与测试版 `0.115.0` 验证加载及不匹配弹窗。

| 功能 | Steam 创意工坊版 | GitHub 本地版 |
| --- | --- | --- |
| 比对房主和本机的玩法模组 | 自动 | 自动 |
| 游戏分支 | 显示当前分支，提示不兼容条目 | 下载前检查各个条目，跳过明确不兼容的版本 |
| 缺失模组 | 逐项打开工坊页面，由玩家订阅 | 自动下载，校验通过后订阅 |
| 下载后启用 | 玩家订阅后，游戏在本次匹配的 30 分钟内检测到对应的新安装时，自动启用与要求相符的条目 | 安装成功后自动启用匹配的模组和必需前置，等所有项目完成再重启一次 |
| 必需前置 | 按工坊「必需物品」列出可查到的缺项 | 同时检查工坊和包内清单，递归处理依赖 |
| Steam 反复给旧包 | 显示本机与房主版本，无法指定下载包 | 条件满足时尝试同分支新版，核验后作为本地模组安装 |
| 对电脑的操作 | 读取模组信息和 Steam 元数据，点击后打开 Steam 页面，通过游戏保存启用状态 | 还会读取 Steam 工坊记录，通过 Steam 获取文件，必要时写入游戏 mods 目录 |

工坊版遵循 [Mega Crit 创意工坊模组规则](https://megacrit.com/sts2-mod-rules/)。本仓库发布的是具备额外本地权限的独立版本。

## 安装和使用

1. 退出游戏。如果已订阅「联机mod同步」工坊版，请先取消该工具的订阅。
2. 下载上方带有 `local` 的 ZIP。解压到游戏目录的 `mods` 下，确保有 `mods/WorkshopModSync/WorkshopModSync.json` 和同目录的 DLL。
3. 从 Steam 启动，在 Modding 中确认「联机mod同步（本地版）」已启用。无需 BaseLib 或 RitsuLib。
4. 加入房间。发生模组不匹配时，等待弹窗显示全部校验并启用。所有缺失项和前置处理完成后，完全退出游戏，重新启动一次，再进房即可。无需每装一个就重启。
5. 如果还有待处理项，请先查看提示。多出的玩法模组、被手动停用的本地副本或重复安装需要自行核对。工具只对匹配成功的模组及前置保存启用状态，不会强制切换游戏分支、绕过联机校验或重启游戏。

**只在信任的房间使用自动下载。** 第三方模组可能包含会在下次启动运行的 DLL。工坊编号、文件和版本匹配不能证明代码安全。工具不会从房主给出的任意网址获取文件。没有唯一匹配的条目，或发现额外的玩法模组时会停止相应安装。

## 版本一直比房主旧怎么办

Steam 的正式版分支为 `public`，测试版为 `public-beta`。Steam 的分支记录优先于版本号。工具在找不到分支记录时只根据已验证的版本号推断。分支未知或提供的支持范围不完整时会停止匹配。作者没有填写分支限制时，仍会检查下载包的最低游戏版本。

如果 Steam 交付旧包，本地版会检查 Steam 记录的作者发布历史。仅当最新记录明确属于当前分支、时间更新、来源可确认，且没有同 ID 的手动副本时，才会调用本机正在使用的 Steam 客户端请求该清单。校验包括 Steam 清单中每个文件的摘要、模组 ID、版本、最低游戏版本和必需前置。特殊安装只支持单模组、平铺且文件齐全的标准包。不会覆盖已有本地文件。已装工坊旧包时可在 Modding 中停用旧副本。

如果作者尚未发布或撤回了所需版本，Steam 缺少可用记录，或包结构不受支持，请让房主和队友统一到都能取得的版本。工具不会把旧版冒充成新版。非游戏内 ModMismatch 报错不会触发自动同步。

## 自定义工坊编号

如果模组 ID 和工坊标题不一致、搜索到多个同名条目或搜索没有结果，可手动建立映射。下次进房时会重新读取。文件路径为

```text
%APPDATA%\SlayTheSpire2\steam\<SteamID>\mod_data\workshopmodsync-88be295d926d389c\workshop-items.json
```

例如

```json
{
  "TheShame": 3830644624,
  "STS2-RitsuLib": 3747602295
}
```

只填写你核对过的工坊编号。游戏日志位于 `%APPDATA%\SlayTheSpire2\logs\godot.log`，搜索 `[WorkshopModSync]` 可查看处理详情。

## 编译与测试

需要 .NET 9 或更新的 SDK，以及你自己安装的游戏。示例使用 PowerShell，将路径换成本机游戏目录。

```powershell
$game = 'D:\SteamLibrary\steamapps\common\Slay the Spire 2'
dotnet build .\WorkshopModSync.csproj -c Release "-p:Sts2Path=$game"
dotnet run --project .\Tests\SyncChecks.csproj -c Release "-p:Sts2Path=$game"
```

输出在 `bin/Release/net9.0`。只需本项目的 DLL 和 JSON。默认测试使用模拟工坊，不改变订阅。仓库和安装包均不包含游戏文件或其他模组。
