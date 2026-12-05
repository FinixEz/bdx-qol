using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using BepInEx;
using BepInEx.Configuration;
using TMPro;
using UnityEngine;

namespace BdxQol
{
    // Debug: hotkey exports what the game's UI is built from, so our own UI can reuse it:
    //   BepInEx/bdxqol-dump/fonts.txt    TMP font assets + their material presets
    //   BepInEx/bdxqol-dump/sprites.txt  every loaded sprite (name, size, 9-slice border, texture)
    //   BepInEx/bdxqol-dump/png/*.png    9-sliced sprites (panels, frames, pills) as images
    internal static class AssetDump
    {
        static ConfigEntry<KeyboardShortcut> key;
        static string Dir => Path.Combine(Paths.BepInExRootPath, "bdxqol-dump");

        internal static void Init(ConfigFile cfg)
        {
            key = cfg.Bind("Debug", "Dump UI assets", new KeyboardShortcut(KeyCode.F11), "Export the game's loaded UI fonts and 9-sliced sprites to BepInEx/bdxqol-dump.");
        }

        internal static void Tick()
        {
            if (key.Value.IsDown()) Dump();
        }

        static string Safe(string s)
        {
            foreach (var c in Path.GetInvalidFileNameChars()) s = s.Replace(c, '_');
            return s.Length > 80 ? s.Substring(0, 80) : s;
        }

        static void Dump()
        {
            try
            {
                Directory.CreateDirectory(Path.Combine(Dir, "png"));
                var sb = new StringBuilder();
                foreach (var f in Resources.FindObjectsOfTypeAll<TMP_FontAsset>().OrderBy(f => f.name))
                    sb.AppendLine($"{f.name}\tfamily={f.faceInfo.familyName}\tstyle={f.faceInfo.styleName}\tglyphs={f.glyphTable?.Count}\tmat={f.material?.name}\tfallbacks={string.Join(",", f.fallbackFontAssetTable?.Select(x => x?.name) ?? new string[0])}");
                sb.AppendLine("\n# materials using TMP shaders");
                foreach (var m in Resources.FindObjectsOfTypeAll<Material>().Where(m => m.shader != null && m.shader.name.Contains("TextMeshPro")).Select(m => $"{m.name}\t{m.shader.name}").Distinct().OrderBy(x => x))
                    sb.AppendLine(m);
                File.WriteAllText(Path.Combine(Dir, "fonts.txt"), sb.ToString());

                var sprites = Resources.FindObjectsOfTypeAll<Sprite>().Where(s => s != null && s.texture != null).ToList();
                sb.Clear();
                sb.AppendLine("name\tw\th\tborder(l,b,r,t)\ttexture\ttexW\ttexH");
                foreach (var s in sprites.OrderBy(s => s.name))
                    sb.AppendLine($"{s.name}\t{s.rect.width:F0}\t{s.rect.height:F0}\t{s.border}\t{s.texture.name}\t{s.texture.width}\t{s.texture.height}");
                File.WriteAllText(Path.Combine(Dir, "sprites.txt"), sb.ToString());

                // Export the 9-sliced ones: those are the UI's stretchable panels/frames/buttons.
                int n = 0;
                var seen = new HashSet<string>();
                foreach (var s in sprites.Where(s => s.border != Vector4.zero && s.rect.width <= 1024 && s.rect.height <= 1024))
                {
                    if (!seen.Add(s.name + "|" + s.texture.name)) continue;
                    if (Export(s, Path.Combine(Dir, "png", Safe(s.name) + ".png"))) n++;
                    if (n >= 600) break;
                }
                Plugin.Log.LogInfo($"[AssetDump] {Resources.FindObjectsOfTypeAll<TMP_FontAsset>().Length} fonts, {sprites.Count} sprites, {n} 9-sliced exported -> {Dir}");
            }
            catch (Exception e) { Plugin.Log.LogError($"[AssetDump] failed: {e}"); }
        }

        // Sprite textures from bundles are not CPU-readable: blit the atlas to a RenderTexture and read the rect back.
        static bool Export(Sprite s, string path)
        {
            RenderTexture rt = null, prev = RenderTexture.active;
            Texture2D outTex = null;
            try
            {
                var tex = s.texture;
                rt = RenderTexture.GetTemporary(tex.width, tex.height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
                Graphics.Blit(tex, rt);
                RenderTexture.active = rt;
                var r = s.textureRect;
                outTex = new Texture2D((int)r.width, (int)r.height, TextureFormat.RGBA32, false);
                outTex.ReadPixels(new Rect(r.x, r.y, r.width, r.height), 0, 0);
                outTex.Apply();
                File.WriteAllBytes(path, outTex.EncodeToPNG());
                return true;
            }
            catch { return false; }
            finally
            {
                RenderTexture.active = prev;
                if (rt != null) RenderTexture.ReleaseTemporary(rt);
                if (outTex != null) UnityEngine.Object.Destroy(outTex);
            }
        }
    }
}
