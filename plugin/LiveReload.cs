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
    // Live mod reload QoL, one thing only: characters already on screen pick up a mod change right away.
    // BDX watches BrownDustX/mods and reloads changed folders itself (new, renamed and deleted folders included),
    // with its "Reloading mods" popup, which stays: it is there on purpose so nothing is clicked mid-reload.
    // What BDX leaves to the game: spine data is swapped only when a skeleton initializes, so whatever is on
    // screen keeps the old mod until the game unloads it (browse a few characters, or switch cassette).
    // After BDX's reload finishes, this rebuilds the on-screen users of a changed asset.
    //
    // Removing a mod needs the game's original data back. BDX overwrites the references and keeps nothing, and
    // the game frees unused assets quickly, so the originals are held here (strongly, see `held`) while a mod is
    // applied, and checked before use. If they are gone anyway, the character is left alone: it updates the
    // normal way (an earlier version restored freed data and the character vanished, e.g. Blade's cutscene).
    internal static class LiveReload
    {
        static ConfigEntry<bool> refreshActive;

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
        // Strong references to the originals of assets that currently have a mod applied. ConditionalWeakTable
        // values are only held by dependent handles, which Unity's unused-asset scan does not follow, so without
        // this the game unloaded them and a later restore pointed the skeleton at destroyed data.
        static readonly Dictionary<AssetState, WeakReference<SkeletonDataAsset>> held = new Dictionary<AssetState, WeakReference<SkeletonDataAsset>>();

        static bool wasRunning;
        static bool refreshing;

        internal static void Init(ConfigFile cfg)
        {
            const string sec = "Live Reload";
            refreshActive = cfg.Bind(sec, "Refresh on-screen characters", true, "After a live reload, rebuild characters/scenes currently on screen whose mod was added, changed or removed, keeping the current animation.");

            var h = Plugin.Harmony;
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

        // ---------- refresh what is on screen ----------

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
            Hold(skeletonDataAsset, st);
        }

        static void Hold(SkeletonDataAsset a, AssetState st)
        {
            lock (held)
            {
                if (st.applied != null) held[st] = new WeakReference<SkeletonDataAsset>(a);
                else held.Remove(st);
                // drop originals of assets the game has destroyed
                foreach (var dead in held.Where(p => !p.Value.TryGetTarget(out var x) || x == null).Select(p => p.Key).ToList())
                    held.Remove(dead);
            }
        }

        /// The game's original data is still usable (not unloaded/destroyed).
        static bool OriginalsAlive(AssetState st)
        {
            if (st.json == null || st.atlas == null || st.atlas.Length == 0) return false;
            foreach (var atlas in st.atlas)
            {
                if (atlas == null) return false;
                foreach (var m in atlas.Materials)
                    if (m == null || m.mainTexture == null) return false;
            }
            return true;
        }

        static void Restore(SkeletonDataAsset a, AssetState st)
        {
            a.skeletonJSON = st.json;
            a.atlasAssets = st.atlas;
            a.defaultMix = st.mix;
            a.Clear();
            ClearAnimationRefs(a);
            st.applied = null;
            Hold(a, st);
            refreshedOnce = true;
        }

        internal static void Tick()
        {
            bool running = Bdx.IsModCoroutineRunning;
            if (wasRunning && !running)
            {
                // Only watcher-triggered reloads leave entries here; the startup load leaves it empty.
                var modified = new HashSet<string>(ModManager.ModifiedDirectories, StringComparer.OrdinalIgnoreCase);
                if (modified.Count > 0 && refreshActive.Value && !refreshing)
                    UniTask.Void(() => Refresh(modified));
            }
            wasRunning = running;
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

        static async UniTaskVoid Refresh(HashSet<string> modified)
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
                if (changed.Count == 0) return;

                // Scene components using those assets, INCLUDING inactive ones: a cutscene holds several skeletons
                // on one asset (cut_A, cut_B, loop) and only the current part is active. An inactive one that
                // already built its skeleton would keep the old mod when the cutscene switches to it, because
                // nothing re-initializes a valid skeleton. Prefab assets (no valid scene) are skipped.
                var users = new Dictionary<SkeletonDataAsset, List<Component>>();
                foreach (var g in Resources.FindObjectsOfTypeAll<SkeletonGraphic>())
                    if (g != null && g.gameObject.scene.IsValid()) AddUser(users, g.skeletonDataAsset, g);
                foreach (var r in Resources.FindObjectsOfTypeAll<SkeletonRenderer>())
                    if (r != null && r.gameObject.scene.IsValid()) AddUser(users, r.skeletonDataAsset, r);

                int done = 0, skipped = 0;
                foreach (var (asset, st, key, want) in changed)
                {
                    // Without the game's original data we cannot rebuild it correctly (a removed mod would leave
                    // a skeleton on destroyed data = invisible). Leave it: the game reloads it the normal way.
                    if (!OriginalsAlive(st))
                    {
                        skipped++;
                        Plugin.Log.LogInfo($"[LiveReload] {asset.name}: original data already unloaded, leaving it to the game (browse other characters or switch cassette)");
                        continue;
                    }
                    // Back to the game's data; an asset not on screen gets the new mod from BDX on its next load.
                    Restore(asset, st);
                    if (!users.TryGetValue(asset, out var comps)) continue;
                    done++;
                    if (want != null && SpineReplacer.PrepareModsData(key, out var task, out var modName))
                        await SpineReplacer.ApplyWhenReady(key, modName, task); // decodes textures off the main thread
                    if (Bdx.IsModCoroutineRunning) return; // another reload started; its own refresh will redo this
                    // BDX 2.40.16.4+ skips cutscene mods when the owner is an _FX_ object; hand it the same kind of
                    // owner BDX would see, preferring a non-FX user so the mod lands if any real user exists.
                    var owner = comps.FirstOrDefault(x => x != null && !x.name.Contains("_FX_")) ?? comps.FirstOrDefault(x => x != null);
                    SpineReplacer.ReplaceSpineData(asset, owner != null ? owner.gameObject : null);
                    Hold(asset, st);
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
                Plugin.Log.LogInfo($"[LiveReload] refreshed {done} on screen, {skipped} left to the game");
            }
            catch (Exception e) { Plugin.Log.LogError($"[LiveReload] refresh failed: {e}"); }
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
