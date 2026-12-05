using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using BrownDustX;
using BrownDustX.HarmonyPatches;
using BrownDustX.Tools;
using Cysharp.Threading.Tasks;
using HarmonyLib;
using Spine;
using Spine.Unity;
using UnityEngine;
using Bdx = BrownDustX.BrownDustX;
using SpineAnimationState = Spine.AnimationState;

namespace BdxQol
{
    // Live mod reload QoL. BDX already watches BrownDustX/mods and reloads changed folders, but:
    //  1. every reload pops a blocking "Reloading mods. Please wait..." modal plus a fixed 1 s wait;
    //  2. a folder that appears by rename (bd2mm syncs into ".name.partial" then renames) is recorded as its
    //     PARENT dir, and the incremental rescan only re-adds recorded folders, so new mods were picked up only
    //     if some later file event (e.g. Defender scanning) happened to touch them;
    //  3. BDX swaps spine data only when a skeleton initializes, so whatever is on screen keeps the old mod
    //     (and a removed mod stays until the asset is unloaded, since BDX never keeps the originals).
    // This file fixes all three without touching BDX itself.
    internal static class LiveReload
    {
        static ConfigEntry<bool> silentReload, fixFolderEvents, refreshActive;

        // Per SkeletonDataAsset: the game's original data (captured before BDX first overwrites it) and the mod
        // folder currently applied to it (null = original).
        class AssetState
        {
            public TextAsset json;
            public AtlasAssetBase[] atlas;
            public float mix;
            public string applied;
        }
        static readonly ConditionalWeakTable<SkeletonDataAsset, AssetState> states = new ConditionalWeakTable<SkeletonDataAsset, AssetState>();
        static readonly List<WeakReference<SkeletonDataAsset>> tracked = new List<WeakReference<SkeletonDataAsset>>();

        static bool silentPending;
        static bool wasRunning;
        static bool refreshing;

        internal static void Init(ConfigFile cfg)
        {
            const string sec = "Live Reload";
            silentReload = cfg.Bind(sec, "Silent reload", true, "Hide BDX's blocking \"Reloading mods. Please wait...\" popup (and its 1 s wait) when mods change while the game runs. Error/conflict popups still show.");
            fixFolderEvents = cfg.Bind(sec, "Detect renamed/new mod folders", true, "Make BDX rescan a mod folder that appears by rename or copy (how bd2mm syncs), not only folders whose files change.");
            refreshActive = cfg.Bind(sec, "Refresh on-screen characters", true, "After a live reload, rebuild characters/scenes currently on screen whose mod was added, changed or removed, keeping the current animation.");

            var h = Plugin.Harmony;
            Try("watcher folder fix", () => h.Patch(AccessTools.Method(typeof(Bdx), nameof(Bdx.StartGetModsCoroutine)),
                prefix: new HarmonyMethod(typeof(LiveReload), nameof(StartGetModsPrefix))));
            Try("silent reload modal", () => h.Patch(AccessTools.Method(typeof(Modal), nameof(Modal.Show),
                    new[] { typeof(string), typeof(string), typeof(Action), typeof(string), typeof(Texture2D), typeof(TextAnchor), typeof(float?) }),
                prefix: new HarmonyMethod(typeof(LiveReload), nameof(ModalShowPrefix))));
            Try("silent reload delay", () =>
            {
                var sm = AccessTools.FirstInner(typeof(ModManager), t => t.Name.StartsWith("<GetMods>"));
                h.Patch(AccessTools.Method(sm, "MoveNext"), transpiler: new HarmonyMethod(typeof(LiveReload), nameof(GetModsTranspiler)));
            });
            Try("spine data tracking", () => h.Patch(AccessTools.Method(typeof(SpineReplacer), nameof(SpineReplacer.ReplaceSpineData)),
                prefix: new HarmonyMethod(typeof(LiveReload), nameof(ReplaceSpineDataPrefix)),
                postfix: new HarmonyMethod(typeof(LiveReload), nameof(ReplaceSpineDataPostfix))));
            Try("apply safety net", () => h.Patch(AccessTools.Method(typeof(SpineAnimationState), nameof(SpineAnimationState.Apply), new[] { typeof(Skeleton) }),
                finalizer: new HarmonyMethod(typeof(LiveReload), nameof(ApplyFinalizer))));
        }

        // Safety net, armed only once a live refresh has happened: an animation built for a skeleton's previous
        // data (some reference we did not reset) indexes past the new skeleton's slots/bones. Unhandled, the game's
        // exception handler shuts the game down; here it costs one skipped frame of that skeleton.
        static bool refreshedOnce;
        static int swallowed;
        static Exception ApplyFinalizer(Exception __exception)
        {
            if (__exception is IndexOutOfRangeException && refreshedOnce)
            {
                if (swallowed++ == 0) Plugin.Log.LogWarning($"[LiveReload] stale animation applied to a refreshed skeleton (suppressed): {__exception.StackTrace}");
                return null;
            }
            return __exception;
        }

        // AnimationReferenceAssets (Timeline Spine clips in cutscenes, etc.) cache the Spine.Animation of the
        // SkeletonData they first saw. After a swap that animation belongs to the old skeleton: its slot/bone
        // indices hide or misplace parts and can run past the new skeleton's arrays (game-ending exception).
        static int ClearAnimationRefs(SkeletonDataAsset a)
        {
            int n = 0;
            foreach (var r in Resources.FindObjectsOfTypeAll<AnimationReferenceAsset>())
                if (r != null && r.SkeletonDataAsset == a) { r.Clear(); n++; }
            return n;
        }

        static void Try(string what, Action a)
        {
            try { a(); }
            catch (Exception e) { Plugin.Log.LogError($"[LiveReload] patch '{what}' failed: {e}"); }
        }

        // ---------- 2. watcher: record the folder itself, not just its parent ----------

        static void StartGetModsPrefix(bool fromWatcher, FileSystemEventArgs e)
        {
            if (fromWatcher && !SpineModConverter.IsRunning) ReloadHud.SignalDetect();
            if (!fromWatcher || e == null || !fixFolderEvents.Value) return;
            try
            {
                lock (Bdx.WatcherModifiedDirectories)
                {
                    if (!string.IsNullOrEmpty(e.FullPath) && (e.ChangeType == WatcherChangeTypes.Deleted || Directory.Exists(e.FullPath)))
                        Bdx.WatcherModifiedDirectories.Add(e.FullPath);
                    if (e is RenamedEventArgs r && !string.IsNullOrEmpty(r.OldFullPath))
                        Bdx.WatcherModifiedDirectories.Add(r.OldFullPath);
                }
            }
            catch { }
        }

        // ---------- 1. silent reload ----------

        static bool ModalShowPrefix(string msg, ref Modal __result)
        {
            if (msg == null) return true;
            foreach (var pair in ModManager.LoadingModsMessage.Values)
            {
                if (pair.Length > 1 && pair[1] == msg)
                {
                    ReloadHud.Loading(CountModFolders(ModManager.ModifiedDirectories));
                    if (!silentReload.Value) return true;
                    // GetMods only calls Close() on it. An inactive object never runs Awake/OnGUI, so nothing is drawn
                    // and the UI blocker is never set.
                    var go = new GameObject("BDXQoL-SilentReload");
                    go.SetActive(false);
                    __result = go.AddComponent<Modal>();
                    silentPending = true;
                    return false;
                }
            }
            return true;
        }

        // GetMods does `yield return new WaitForSecondsRealtime(1f)` right after showing the modal (to let it draw).
        static IEnumerable<CodeInstruction> GetModsTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = instructions.ToList();
            var ctor = AccessTools.Constructor(typeof(WaitForSecondsRealtime), new[] { typeof(float) });
            int hits = 0;
            for (int i = 0; i + 1 < list.Count; i++)
            {
                if (list[i].opcode == OpCodes.Ldc_R4 && list[i].operand is float f && f == 1f
                    && list[i + 1].opcode == OpCodes.Newobj && Equals(list[i + 1].operand, ctor))
                {
                    list[i] = new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(LiveReload), nameof(ModalDelay))).MoveLabelsFrom(list[i]);
                    hits++;
                }
            }
            if (hits != 1) Plugin.Log.LogWarning($"[LiveReload] GetMods 1s wait: expected 1 match, got {hits}");
            return list;
        }

        static float ModalDelay()
        {
            if (!silentPending) return 1f;
            silentPending = false;
            return 0f;
        }

        // ---------- 3. refresh what is on screen ----------

        static string KeyOf(SkeletonDataAsset a)
        {
            // same key derivation as SpineReplacer.ReplaceSpineData (including its odd no-underscore case)
            string n = a.name;
            int i = n.LastIndexOf('_');
            if (i == -1) i = n.Length - 1;
            return n.Substring(0, i).ToLower();
        }

        static string DesiredFolder(string key)
        {
            if (!Conf.ModsEnabled) return null;
            return ModManager.LoadedModfileDatas.ContainsKey(key) && ModManager.LoadedMods.TryGetValue(key, out var f) ? f : null;
        }

        static void ReplaceSpineDataPrefix(SkeletonDataAsset skeletonDataAsset)
        {
            if (skeletonDataAsset == null || states.TryGetValue(skeletonDataAsset, out _)) return;
            states.Add(skeletonDataAsset, new AssetState { json = skeletonDataAsset.skeletonJSON, atlas = skeletonDataAsset.atlasAssets, mix = skeletonDataAsset.defaultMix });
            lock (tracked) tracked.Add(new WeakReference<SkeletonDataAsset>(skeletonDataAsset));
        }

        static void ReplaceSpineDataPostfix(SkeletonDataAsset skeletonDataAsset)
        {
            if (skeletonDataAsset == null || !states.TryGetValue(skeletonDataAsset, out var st)) return;
            string key = KeyOf(skeletonDataAsset);
            st.applied = DesiredFolder(key) != null && ModManager.LoadedModsData.TryGetValue(key, out var md) && md != null ? DesiredFolder(key) : null;
        }

        static void Restore(SkeletonDataAsset a, AssetState st)
        {
            a.skeletonJSON = st.json;
            a.atlasAssets = st.atlas;
            a.defaultMix = st.mix;
            a.Clear();
            ClearAnimationRefs(a);
            st.applied = null;
            refreshedOnce = true;
        }

        // Mod folders loaded before this reload cycle (for the HUD's added/removed/updated summary).
        static HashSet<string> before;

        static HashSet<string> LoadedFolders() => new HashSet<string>(ModManager.LoadedMods.Values, StringComparer.OrdinalIgnoreCase);

        internal static void Tick()
        {
            if (ReloadHud.ConsumeDetect())
            {
                if (before == null) before = LoadedFolders();
                ReloadHud.Detected();
            }
            bool running = Bdx.IsModCoroutineRunning;
            if (wasRunning && !running)
            {
                // Only watcher-triggered reloads leave entries here; the startup load leaves it empty.
                var modified = new HashSet<string>(ModManager.ModifiedDirectories, StringComparer.OrdinalIgnoreCase);
                if (modified.Count > 0)
                {
                    string summary = Summary(modified);
                    if (refreshActive.Value && !refreshing) UniTask.Void(() => Refresh(modified, summary));
                    else ReloadHud.Done(summary);
                }
            }
            wasRunning = running;
        }

        // Changed mod folders, without bd2mm's ".x.partial" temp dirs and without parents of other entries.
        static readonly char[] Seps = { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };

        static int CountModFolders(IEnumerable<string> dirs)
        {
            var list = dirs.Where(d => !Path.GetFileName(d.TrimEnd(Seps)).StartsWith(".")).ToList();
            return list.Count(d => !list.Any(o => o.Length > d.Length && o.StartsWith(d.TrimEnd(Seps) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)));
        }

        static string Summary(HashSet<string> modified)
        {
            var after = LoadedFolders();
            var old = before ?? after;
            before = null;
            var added = after.Where(f => !old.Contains(f)).ToList();
            var removed = old.Where(f => !after.Contains(f)).ToList();
            int updated = after.Count(f => old.Contains(f) && Touched(f, modified));
            if (added.Count == 1 && removed.Count <= 1 && updated == 0) return (removed.Count == 1 ? "Swapped to " : "Added ") + ReloadHud.ModName(added[0]);
            if (added.Count == 0 && removed.Count == 1 && updated == 0) return "Removed " + ReloadHud.ModName(removed[0]);
            var parts = new List<string>();
            if (added.Count > 0) parts.Add($"+{added.Count} added");
            if (removed.Count > 0) parts.Add($"−{removed.Count} removed");
            if (updated > 0) parts.Add($"{updated} updated");
            return parts.Count > 0 ? string.Join(" · ", parts) : "No mod changes";
        }

        static bool Touched(string folder, HashSet<string> modified)
        {
            if (folder == null) return false;
            string prefix = folder.TrimEnd('\\', '/') + Path.DirectorySeparatorChar;
            foreach (var d in modified)
                if (string.Equals(d, folder, StringComparison.OrdinalIgnoreCase) || d.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        static async UniTaskVoid Refresh(HashSet<string> modified, string summary)
        {
            refreshing = true;
            try
            {
                // Which tracked assets now need different data?
                var changed = new List<(SkeletonDataAsset asset, AssetState st, string key, string want)>();
                lock (tracked)
                {
                    tracked.RemoveAll(w => !w.TryGetTarget(out var a) || a == null);
                    foreach (var w in tracked)
                    {
                        if (!w.TryGetTarget(out var a) || a == null || !states.TryGetValue(a, out var st)) continue;
                        string key = KeyOf(a), want = DesiredFolder(key);
                        if (!string.Equals(want, st.applied, StringComparison.OrdinalIgnoreCase) || Touched(want, modified) || Touched(st.applied, modified))
                            changed.Add((a, st, key, want));
                    }
                }
                if (changed.Count == 0) { ReloadHud.Done(summary); return; }

                // Scene components using those assets, INCLUDING inactive ones: a cutscene holds several skeletons
                // on one asset (cut_A, cut_B, loop) and only the current part is active. An inactive one that
                // already built its skeleton would keep the old mod when the cutscene switches to it, because
                // nothing re-initializes a valid skeleton. Prefab assets (no valid scene) are skipped.
                var users = new Dictionary<SkeletonDataAsset, List<Component>>();
                foreach (var g in Resources.FindObjectsOfTypeAll<SkeletonGraphic>())
                    if (g != null && g.gameObject.scene.IsValid()) AddUser(users, g.skeletonDataAsset, g);
                foreach (var r in Resources.FindObjectsOfTypeAll<SkeletonRenderer>())
                    if (r != null && r.gameObject.scene.IsValid()) AddUser(users, r.skeletonDataAsset, r);

                int onScreen = changed.Count(c => users.ContainsKey(c.asset)), done = 0;
                foreach (var (asset, st, key, want) in changed)
                {
                    // Back to the game's data; an asset not on screen gets the new mod from BDX on its next load.
                    Restore(asset, st);
                    if (!users.TryGetValue(asset, out var comps)) continue;
                    ReloadHud.Applying(want, ++done, onScreen);
                    if (want != null && SpineReplacer.PrepareModsData(key, out var task, out var modName))
                        await SpineReplacer.ApplyWhenReady(key, modName, task); // decodes textures off the main thread
                    if (Bdx.IsModCoroutineRunning) return; // another reload started; its own refresh will redo this
                    // BDX 2.40.16.4+ skips cutscene mods when the owner is an _FX_ object; hand it the same kind of
                    // owner BDX would see, preferring a non-FX user so the mod lands if any real user exists.
                    var owner = comps.FirstOrDefault(x => x != null && !x.name.Contains("_FX_")) ?? comps.FirstOrDefault(x => x != null);
                    SpineReplacer.ReplaceSpineData(asset, owner != null ? owner.gameObject : null);
                    asset.Clear();
                    int refs = ClearAnimationRefs(asset);
                    int active = 0, inactive = 0;
                    foreach (var c in comps)
                    {
                        if (c == null) continue;
                        // never-initialized ones (no skeleton yet) build from the new data on their own
                        if (c is SkeletonGraphic sg ? !sg.IsValid : c is SkeletonRenderer sr && !sr.valid) continue;
                        Reinit(c);
                        if (c.gameObject.activeInHierarchy) active++; else inactive++;
                    }
                    Plugin.Log.LogInfo($"[LiveReload] refreshed {asset.name} ({active} active, {inactive} inactive, {refs} anim refs: {string.Join(", ", comps.Where(x => x != null).Select(x => x.name).Distinct())}) -> {(st.applied == null ? "original" : ModManager.GetShortPath(st.applied))}");
                }
                ReloadHud.Done(done > 0 ? $"{summary} · {done} on screen" : summary);
            }
            catch (Exception e) { Plugin.Log.LogError($"[LiveReload] refresh failed: {e}"); ReloadHud.Failed("Refresh error, see LogOutput.log"); }
            finally { refreshing = false; }
        }

        static void AddUser(Dictionary<SkeletonDataAsset, List<Component>> users, SkeletonDataAsset a, Component c)
        {
            if (a == null) return;
            if (!users.TryGetValue(a, out var l)) users[a] = l = new List<Component>();
            l.Add(c);
        }

        static readonly FieldInfo[] stateEvents = typeof(SpineAnimationState)
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .Where(f => typeof(Delegate).IsAssignableFrom(f.FieldType)).ToArray();

        struct TrackSnap { public int index; public string anim; public bool loop; public float time, timeScale, alpha; }

        // Rebuild the component from the (new) asset data, keeping what is playing, skin, flip, and the game's
        // AnimationState event subscribers (the game hooks Complete/Event for touch reactions, loops, voices).
        static void Reinit(Component c)
        {
            try
            {
                var anim = c as IAnimationStateComponent;
                SpineAnimationState old = anim?.AnimationState;
                var snaps = new List<TrackSnap>();
                float stateScale = 1f;
                if (old != null)
                {
                    stateScale = old.TimeScale;
                    var tracks = old.Tracks;
                    for (int i = 0; i < tracks.Count; i++)
                    {
                        var te = tracks.Items[i];
                        if (te?.Animation == null) continue;
                        snaps.Add(new TrackSnap { index = i, anim = te.Animation.Name, loop = te.Loop, time = te.TrackTime, timeScale = te.TimeScale, alpha = te.Alpha });
                    }
                }
                Skeleton oldSk = (c as ISkeletonComponent)?.Skeleton;
                float sx = oldSk?.ScaleX ?? 1f, sy = oldSk?.ScaleY ?? 1f;
                string skin = oldSk?.Skin?.Name;

                if (c is SkeletonGraphic g) g.Initialize(true);
                else if (c is SkeletonRenderer r) r.Initialize(true);

                Skeleton sk = (c as ISkeletonComponent)?.Skeleton;
                if (sk != null)
                {
                    sk.ScaleX = sx; sk.ScaleY = sy;
                    if (skin != null && skin != "default" && sk.Data.FindSkin(skin) != null) { sk.SetSkin(skin); sk.SetSlotsToSetupPose(); }
                }
                SpineAnimationState ns = anim?.AnimationState;
                if (ns == null || old == null || ReferenceEquals(ns, old)) return;
                foreach (var f in stateEvents) f.SetValue(ns, f.GetValue(old));
                ns.TimeScale = stateScale;
                if (snaps.Count == 0 || sk == null) return;
                bool any = false;
                foreach (var s in snaps)
                {
                    var a = sk.Data.FindAnimation(s.anim);
                    if (a == null) continue;
                    if (!any) { ns.ClearTracks(); any = true; }
                    var e = ns.SetAnimation(s.index, a, s.loop);
                    e.TrackTime = s.time;
                    e.TimeScale = s.timeScale;
                    e.Alpha = s.alpha;
                }
            }
            catch (Exception e) { Plugin.Log.LogWarning($"[LiveReload] reinit {c?.name} failed: {e.Message}"); }
        }
    }
}
