using BepInEx;
using BepInEx.Logging;
using HarmonyLib;

namespace BdxQol
{
    // Our own QoL additions on top of BrownDustX. Each feature lives in its own file with its Harmony
    // patches and config entries; BDX itself stays unmodified so its updates drop in.
    [BepInPlugin(Guid, "BDX QoL", Version)]
    [BepInDependency("lynesth.bd2.browndustx", BepInDependency.DependencyFlags.HardDependency)]
    public class Plugin : BaseUnityPlugin
    {
        public const string Guid = "finix.bd2.bdxqol";
        public const string Version = "0.5.1";

        internal static ManualLogSource Log;
        internal static Harmony Harmony;

        void Awake()
        {
            Log = Logger;
            Harmony = new Harmony(Guid);
            LiveReload.Init(Config);
            ReloadHud.Init(Config);
            Diag.Init(Config);
            AssetDump.Init(Config);
            Log.LogInfo($"BDX QoL {Version} loaded");
        }

        void Update()
        {
            LiveReload.Tick();
            Diag.Tick();
            AssetDump.Tick();
            ReloadHud.Tick();
        }

        void OnDestroy() => Harmony?.UnpatchSelf();
    }
}
