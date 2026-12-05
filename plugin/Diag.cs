using System;
using System.Linq;
using System.Text;
using BepInEx.Configuration;
using Spine;
using Spine.Unity;
using UnityEngine;

namespace BdxQol
{
    // Debug: hotkey dumps every SkeletonGraphic in loaded scenes (active and inactive) to the BepInEx log,
    // to compare a live-refreshed scene against a freshly loaded one.
    internal static class Diag
    {
        static ConfigEntry<KeyboardShortcut> key;

        internal static void Init(ConfigFile cfg)
        {
            key = cfg.Bind("Debug", "Dump spine objects", new KeyboardShortcut(KeyCode.F9), "Write the state of every spine object in the scene to LogOutput.log.");
        }

        internal static void Tick()
        {
            if (key.Value.IsDown()) Dump();
        }

        static string PathOf(Transform t)
        {
            var sb = new StringBuilder(t.name);
            for (var p = t.parent; p != null; p = p.parent) sb.Insert(0, p.name + "/");
            return sb.ToString();
        }

        static void Dump()
        {
            try
            {
                var sb = new StringBuilder("[Diag] spine dump\n");
                foreach (var g in Resources.FindObjectsOfTypeAll<SkeletonGraphic>())
                {
                    if (g == null || !g.gameObject.scene.IsValid()) continue;
                    var a = g.skeletonDataAsset;
                    var sk = g.IsValid ? g.Skeleton : null;
                    var cur = a != null ? a.GetSkeletonData(true) : null;
                    sb.Append($"- {PathOf(g.transform)}\n");
                    sb.Append($"    active={g.gameObject.activeInHierarchy} enabled={g.enabled} valid={g.IsValid} asset={a?.name} pages={a?.atlasAssets?.Length} json={a?.skeletonJSON?.name}\n");
                    sb.Append($"    skelDataIsCurrent={(sk != null && ReferenceEquals(sk.Data, cur))} skin={sk?.Skin?.Name} start={g.startingAnimation} loop={g.startingLoop} color={g.color} mat={g.material?.name} mainTex={g.mainTexture?.name}\n");
                    sb.Append($"    multiCR={g.allowMultipleCanvasRenderers} canvasRenderers={g.canvasRenderers.Count} (active {g.canvasRenderers.Count(c => c != null && c.gameObject.activeSelf)}) texOverride={g.CustomTextureOverride.Count} matOverride={g.CustomMaterialOverride.Count} separators={g.separatorSlots.Count}\n");
                    sb.Append($"    pos={g.transform.localPosition} scale={g.transform.localScale} parentScale={g.transform.parent?.localScale}\n");
                    if (sk != null)
                    {
                        int slots = sk.Slots.Count, empty = 0;
                        foreach (var s in sk.Slots) if (s.Attachment == null) empty++;
                        sb.Append($"    slots={slots} emptySlots={empty} bones={sk.Bones.Count}\n");
                    }
                    var st = g.AnimationStateIfValid();
                    if (st != null)
                        for (int i = 0; i < st.Tracks.Count; i++)
                        {
                            var te = st.Tracks.Items[i];
                            if (te != null) sb.Append($"    track{i}: {te.Animation?.Name} t={te.TrackTime:F2} loop={te.Loop} alpha={te.Alpha:F2} animIsCurrent={(cur != null && ReferenceEquals(cur.FindAnimation(te.Animation?.Name ?? ""), te.Animation))}\n");
                        }
                    for (int i = 0; i < g.canvasRenderers.Count; i++)
                    {
                        var cr = g.canvasRenderers[i];
                        if (cr == null) continue;
                        sb.Append($"    cr{i}: {cr.name} active={cr.gameObject.activeSelf} mats={cr.materialCount} tex={(cr.materialCount > 0 ? cr.GetMaterial(0)?.mainTexture?.name : "-")}\n");
                    }
                    foreach (var c in g.GetComponents<Component>())
                        if (c != null && !(c is Transform) && !(c is SkeletonGraphic) && !(c is CanvasRenderer)) sb.Append($"    comp: {c.GetType().Name}\n");
                }
                Plugin.Log.LogInfo(sb.ToString());
            }
            catch (Exception e) { Plugin.Log.LogError($"[Diag] dump failed: {e}"); }
        }

        static Spine.AnimationState AnimationStateIfValid(this SkeletonGraphic g) => g.IsValid ? g.AnimationState : null;
    }
}
