using MegaCrit.Sts2.Core.Entities.Multiplayer;
using MegaCrit.Sts2.Core.Modding;
using MegaCrit.Sts2.Core.Multiplayer;
using MegaCrit.Sts2.Core.Platform;
using WorkshopModSync;

var count = 0;
void Check(bool value, string name)
{
    if (!value) throw new InvalidOperationException("FAILED: " + name);
    Console.WriteLine("PASS " + name);
    count++;
}
static ModManifest Manifest(string id, bool gameplay = false, string version = "1.0.0", string[]? dependencies = null)
    => new() { id = id, version = version, affectsGameplay = gameplay, minGameVersion = "0.111.1",
        dependencies = dependencies?.Select(d => new ModDependency(d, "1.0.0")).ToList() };
static RoomMods BuildRoom(params string[] remote) => new(new ConnectionFailureExtraInfo
{
    localInfo = new PeerVersionInfo { gameplayAffectingMods = ["Root-0.9.0", "Extra-2.0.0"] },
    remoteInfo = new PeerVersionInfo { gameplayAffectingMods = remote.ToList() }
}, ["Root", "Engine", "Shared", "SteamOnly"]);

var room = BuildRoom("Root-1.0.0");
var root = room.GetMissing("Root-1.0.0")!;
var map = new Dictionary<string, ulong> { ["Root"]=1, ["Engine"]=2, ["Shared"]=3, ["SteamOnly"]=4 };
RoomSync Sync(Fake source, string version="0.115.0", Mod[]? local=null)
    => new(room, local ?? [], map, source, version, _ => {}, (ids, origin) =>
        NextLaunch.Apply(source.Settings, ids, origin));
async Task Reject(Fake fake, string name, string version="0.115.0")
{
    try { await Sync(fake, version).EnsureAsync(root, default); }
    catch (SyncIssue) { Check(!fake.Activated.Contains(1UL) && !fake.Settings.ModList.Any(m=>m.Id=="Root"), name); return; }
    throw new InvalidOperationException("Expected rejection: " + name);
}

Check(GameBuild.Identify(PlatformBranch.None, "v0.111.1").Branch == PlatformBranch.Production, "stable version");
Check(GameBuild.Identify(PlatformBranch.None, "v0.115.0").Branch == PlatformBranch.PublicBeta, "beta version");
Check(GameBuild.Identify(PlatformBranch.Production, "v0.115.0").Branch == PlatformBranch.Production, "Steam takes priority");
Check(GameBuild.Identify(PlatformBranch.None, "0.140.0").Branch == PlatformBranch.None, "unknown version");
static bool Allows(PlatformBranch branch, uint count, params (string, string)[] ranges)
{
    try { SteamWorkshop.RequireBranch(branch, count, ranges); return true; }
    catch (SyncIssue e) when (e.Incompatible) { return false; }
}
Check(!Allows(PlatformBranch.Production, 1, ("public-beta","public-beta")), "beta only blocked on stable");
Check(!Allows(PlatformBranch.PublicBeta, 1, ("public","public")), "stable only blocked on beta");
Check(Allows(PlatformBranch.PublicBeta, 2, ("public","public"), ("public-beta","public-beta")), "both branches supported");
Check(Allows(PlatformBranch.Production, 1, ("public","public")), "stable item matches");
Check(Allows(PlatformBranch.PublicBeta, 1, ("public-beta","public-beta")), "beta item matches");
Check(!Allows(PlatformBranch.Production, 2, ("public","public")), "partial range list refused");
Check(!Allows(PlatformBranch.None, 0), "unrecognized branch refused");
Check(Allows(PlatformBranch.PublicBeta, 0), "Workshop declares no branch restriction");
Check(room.Extra.SequenceEqual(["Extra-2.0.0"]), "update versus extra");
Check(ModRequirement.Parse("Repo-2-Core-1.2.0-beta", true, ["Repo-2-Core"])?.ExactVersion == "1.2.0-beta", "complex ID");
Check(ModRequirement.Parse("../bad-1.0.0", true, []) == null, "unsafe ID");
Check(ModRequirement.MeetsVersion("v3.4.9", "3.4.5"), "prefixed version");
var valid = new Fake();
valid.Add(1, Manifest("Root",true, dependencies:["Engine","Shared"]), [2,4]);
valid.Add(2, Manifest("Engine",dependencies:["Shared"]));
valid.Add(3, Manifest("Shared"));
valid.Add(4, Manifest("SteamOnly"), [3]);
var sync = Sync(valid);
await sync.EnsureAsync(root, default);
await sync.EnsureAsync(root, default);
Check(valid.Activated.SequenceEqual(new ulong[]{3,2,4,1}), "manifest + Steam dependencies, nested, deduplicated, dependency first");
Check(valid.Settings.ModList.Select(m=>m.Id).SequenceEqual(["Shared","Engine","SteamOnly","Root"])
    && valid.Settings.ModList.All(m=>m.Source == ModSource.SteamWorkshop && m.IsEnabled),
    "all four enabled once including indirect dependencies");
var cycle = new Fake();
cycle.Add(1, Manifest("Root",true), [2]);
cycle.Add(2, Manifest("Engine", dependencies:["Root"]));
await Reject(cycle, "mixed cycle");
var outdated = new Fake();
outdated.Add(1, Manifest("Root",true,"0.9.0"));
await Reject(outdated, "stale workshop build");
var oldDep = new Fake();
oldDep.Add(1, Manifest("Root",true, dependencies:["Engine"]));
oldDep.Add(2, Manifest("Engine",false,"0.9.0"));
await Reject(oldDep, "dependency too old");
var extra = new Fake();
extra.Add(1, Manifest("Root",true), [4]);
extra.Add(4, Manifest("SteamOnly",true));
await Reject(extra, "unrequested gameplay mod");
var missing = new Fake();
missing.Add(1, Manifest("Root",true) with {hasDll=true});
await Reject(missing, "incomplete package");
var newer = new Fake();
newer.Add(1, Manifest("Root",true) with {minGameVersion="0.115.0"});
await Reject(newer, "beta-only package on stable", "0.111.1");
var bundled = new Fake();
bundled.Add(1, Manifest("Root",true,dependencies:["Engine"]), bundled:Manifest("Engine"));
await Sync(bundled).EnsureAsync(root,default);
Check(bundled.Activated.Count == 1, "bundled dependency");
var disabled = new Fake();
disabled.Add(1, Manifest("Root",true));
try
{
    await Sync(disabled,local:[new Mod {path="", state=ModLoadState.Disabled,manifest=Manifest("Root",true)}])
        .EnsureAsync(root,default);
    throw new Exception("disabled");
}
catch (SyncIssue) { Check(disabled.Activated.Count == 0, "disabled mod"); }
var reenable = new Fake();
reenable.Settings.ModList.AddRange([
    new SettingsSaveMod { Id="Unrelated", Source=ModSource.SteamWorkshop, IsEnabled=false },
    new SettingsSaveMod { Id="Root", Source=ModSource.ModsDirectory, IsEnabled=false },
    new SettingsSaveMod { Id="Root", Source=ModSource.SteamWorkshop, IsEnabled=false },
    new SettingsSaveMod { Id="Engine", Source=ModSource.SteamWorkshop, IsEnabled=false }
]);
reenable.Add(1,Manifest("Root",true,dependencies:["Engine"]));
reenable.Add(2,Manifest("Engine"));
await Sync(reenable,local:[
    new Mod {path="", state=ModLoadState.Disabled, modSource=ModSource.SteamWorkshop, workshopId=1, manifest=Manifest("Root",true)},
    new Mod {path="", state=ModLoadState.Disabled, modSource=ModSource.SteamWorkshop, workshopId=2, manifest=Manifest("Engine")}
]).EnsureAsync(root, default);
Check(reenable.Settings.ModList.Select(m=>m.IsEnabled).SequenceEqual([false,false,true,true]),
    "only validated Workshop copies re-enabled");
Check(!NextLaunch.Apply(reenable.Settings, ["Root","Engine"], ModSource.SteamWorkshop),"no duplicate setting on retry");
var denied = new ModSettings();
try { NextLaunch.Apply(denied,["Root"],ModSource.SteamWorkshop); throw new Exception("No permission"); }
catch(SyncIssue) {Check(!denied.PlayerAgreedToModLoading && denied.ModList.Count==0,"no bypass of game mod consent");}
var interrupted = new Fake { Interrupt = true };
interrupted.Add(1,Manifest("Root",true));
try { await Sync(interrupted).EnsureAsync(root,default); throw new Exception("Unsubscribed"); }
catch(SyncIssue) { Check(interrupted.Settings.ModList.Count==0,"subscription failure never enables"); }
var localBuild = new Fake();
localBuild.Add(1,Manifest("Root",true),source:ModSource.ModsDirectory);
await Sync(localBuild).EnsureAsync(root,default);
Check(localBuild.Settings.ModList.Single() is { Id:"Root", Source:ModSource.ModsDirectory,IsEnabled:true },"local fallback uses local enable flag");
#if CHECK_WORKSHOP
SubscriptionWatch.Begin(room);
SubscriptionWatch.Expect(room,1,root);
SubscriptionWatch.Expect(room,2,null);
string? Watch(ulong id, ModManifest mf, ModLoadState state = ModLoadState.AddedAtRuntime)
    => SubscriptionWatch.Match(new Mod {path="",state=state, modSource=ModSource.SteamWorkshop,
        workshopId=id,manifest=mf},"0.111.1");
Check(Watch(1,Manifest("Root",true))=="Root" && Watch(2,Manifest("Engine"))=="Engine","Workshop runtime installs only");
Check(Watch(1,Manifest("Root",true,"0.9.0"))==null && Watch(1,Manifest("Wrong",true))==null,"reject stale Workshop version or wrong ID");
Check(Watch(1,Manifest("Root",true) with {minGameVersion="0.115.0"})==null,"reject Workshop game incompatibility");
Check(Watch(1,Manifest("Root",true), ModLoadState.Disabled)==null && Watch(3,Manifest("Engine"))==null,
    "ignore unrelated installations and earlier disabled copies");
Check(Watch(2,Manifest("Extra",true))==null,"ignore unrequested gameplay dependency");
SubscriptionWatch.Begin(BuildRoom("Different-1.0.0"));
SubscriptionWatch.Expect(room,1,root);
Check(Watch(1,Manifest("Root",true))==null,"discard stale lobby watch");
#endif
var acf = """
"AppWorkshop" { "WorkshopItemDetails" { "33" { "manifest" "11" "timeupdated" "100"
 "latest_manifest" "42" "latest_timeupdated" "250" "author_snapshots" {
 "0" { "manifest" "11" "timeupdated" "100" "game_branch_min" "public-beta" "game_branch_max" "public-beta" }
 "1" { "manifest" "42" "timeupdated" "200" "game_branch_min" "public-beta" "game_branch_max" "public-beta" } } } } }
""";
Check(BranchSnapshot.Select(acf,33,"public-beta",250) == 42, "newer same-branch snapshot");
Check(BranchSnapshot.Select(acf,33,"public",250) == 0, "reject cross-branch snapshot");
Check(BranchSnapshot.Select(acf,33,"public-beta",260) == 0, "reject stale catalog");
Check(BranchSnapshot.Select(acf,34,"public-beta",250) == 0, "reject different item");
Check(BranchSnapshot.Select(acf[..^4],33,"public-beta",250) == 0, "reject truncated catalog");

if (args.Length == 4 && args[0] == "--check-cache")
{
    // Offline integration test. The executable must not exist: this test only reads an existing depot.
    var path = Path.GetFullPath(args[1]);
    var target = new ModRequirement("TheShame","2.1.5",true);
    var item = ulong.Parse(args[2]);
    var bytes = ulong.Parse(args[3]);
    var emptyGame = Directory.CreateTempSubdirectory("sync-qa-").FullName;
    var stub = Path.Combine(path, "no-process.test");
    if (File.Exists(stub) || !Directory.Exists(Path.Combine(path,"steamapps","content","app_2868840","depot_2868840")))
        throw new InvalidOperationException("Expected an offline depot.");
    var staged = await BranchSnapshot.StageAsync(emptyGame, stub, item, bytes, target, default);
    Check(staged?.Mods.Count == 1 && staged.Source == ModSource.ModsDirectory && target.Matches(staged.Mods[0].Manifest), "manifest and file digests");
    await staged!.Activate(default);
    var result = PackageMod.Read(new FileInfo(Path.Combine(emptyGame, "mods",target.Id,target.Id+".json")));
    Check(result != null && target.Matches(result.Manifest) && result.HasPayload(), "verified local installation");
    await staged.Activate(default);
    Check(Directory.GetDirectories(Path.Combine(emptyGame, "mods")).Length == 1, "idempotent install");
    Directory.Delete(emptyGame,true);
}
Console.WriteLine($"{count} checks passed.");

internal sealed class Fake : IWorkshop
{
    private readonly Dictionary<ulong, StagedPackage> _source = [];
    internal ModSettings Settings { get; } = new() { PlayerAgreedToModLoading = true };
    internal bool Interrupt { get; init; }
    internal List<ulong> Activated { get; } = [];
    internal void Add(ulong id, ModManifest mod, ulong[]? children=null, ModManifest? bundled=null,
        ModSource source=ModSource.SteamWorkshop)
    {
        List<PackageMod> list = [new(mod, "unavailable")];
        if (bundled != null) list.Add(new(bundled,"unavailable"));
        _source[id] = new StagedPackage(list, token => {
            if (Interrupt) throw new SyncIssue("Subscription failed");
            Activated.Add(id); return Task.CompletedTask; }, children,source);
    }
    public Task<ulong> FindAsync(string id, CancellationToken token) => Task.FromResult(0UL);
    public Task<StagedPackage> StageAsync(ulong id, ModRequirement? target, CancellationToken token)
        => Task.FromResult(_source[id]);
}
