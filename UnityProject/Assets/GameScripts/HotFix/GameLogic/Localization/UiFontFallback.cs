using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.TextCore.Text;

namespace GameLogic.Localization
{
    /// <summary>
    /// FG15-UX-03（FGR-SYS-090“字体覆盖完整的中日韩字符集，并有后备字体”）：主字体是动态的 Noto Sans SC（文本表里的字全部有字形，自检 J 段核），
    /// 玩家自己输入的文字（机器名、蓝图名）可能有它没有的日文假名 / 韩文 / 生僻字 / 符号——给共享 PanelTextSettings 挂一串系统字体做后备。
    /// 后备字体运行时按系统字体创建（不打进包、不改资产文件）；编辑器里退出 Play 时摘掉并销毁运行时字体对象，不把僵尸引用留在资产上。
    /// </summary>
    public static class UiFontFallback
    {
        private const string FallbackNamePrefix = "OsFallback ";

        /// <summary>按顺序尝试的系统字体族（Windows 优先，其余平台的同类字体随后）；本机没有的跳过。</summary>
        public static readonly string[] OsFamilies =
        {
            "Microsoft YaHei", "Yu Gothic", "Malgun Gothic", "Segoe UI Symbol",
            "PingFang SC", "Hiragino Sans", "Apple SD Gothic Neo", "Noto Sans CJK SC", "Noto Sans CJK JP", "Noto Sans CJK KR",
        };

        private static readonly List<FontAsset> Created = new List<FontAsset>();
        private static readonly List<TextSettings> Patched = new List<TextSettings>();
        private static bool _quitHooked;
#if UNITY_EDITOR
        private static bool _playModeHooked;

        [UnityEditor.InitializeOnLoadMethod]
        private static void HookEditorPlayMode()
        {
            if (_playModeHooked)
            {
                return;
            }
            _playModeHooked = true;
            UnityEditor.EditorApplication.playModeStateChanged -= OnPlayModeStateChanged;
            UnityEditor.EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        private static void OnPlayModeStateChanged(UnityEditor.PlayModeStateChange change)
        {
            if (change == UnityEditor.PlayModeStateChange.ExitingPlayMode ||
                change == UnityEditor.PlayModeStateChange.EnteredEditMode)
            {
                Restore();
            }
        }
#endif

        private static bool IsHealthy(FontAsset f)
        {
            if (f == null || f.material == null)
            {
                return false;
            }
            Texture2D[] atlases = f.atlasTextures;
            if (atlases != null)
            {
                for (int i = 0; i < atlases.Length; i++)
                {
                    if (atlases[i] == null)
                    {
                        return false;
                    }
                }
            }
            return true;
        }

        private static bool IsBrokenOrOrphanFallback(FontAsset f)
        {
            if (!IsHealthy(f))
            {
                return true;
            }
            if (f.name != null && f.name.StartsWith(FallbackNamePrefix, StringComparison.Ordinal) && !Created.Contains(f))
            {
                return true;
            }
            return false;
        }

        private static void Sanitize(TextSettings settings)
        {
            if (settings?.fallbackFontAssets == null)
            {
                return;
            }
            for (int i = settings.fallbackFontAssets.Count - 1; i >= 0; i--)
            {
                if (IsBrokenOrOrphanFallback(settings.fallbackFontAssets[i]))
                {
                    settings.fallbackFontAssets.RemoveAt(i);
                }
            }
        }

        private static void MarkDontSave(FontAsset f)
        {
            f.hideFlags = HideFlags.DontSave;
            if (f.material != null)
            {
                f.material.hideFlags = HideFlags.DontSave;
            }
            Texture2D[] atlases = f.atlasTextures;
            if (atlases != null)
            {
                for (int i = 0; i < atlases.Length; i++)
                {
                    if (atlases[i] != null)
                    {
                        atlases[i].hideFlags = HideFlags.DontSave;
                    }
                }
            }
        }

        private static void DestroyRuntimeFont(FontAsset f)
        {
            if (f == null)
            {
                return;
            }
            Material mat = f.material;
            Texture2D[] atlases = f.atlasTextures;
            if (atlases != null)
            {
                for (int i = 0; i < atlases.Length; i++)
                {
                    Texture2D tex = atlases[i];
                    if (tex != null && (tex.hideFlags & HideFlags.DontSave) != 0)
                    {
                        UnityEngine.Object.DestroyImmediate(tex);
                    }
                }
            }
            if (mat != null && (mat.hideFlags & HideFlags.DontSave) != 0)
            {
                UnityEngine.Object.DestroyImmediate(mat);
            }
            UnityEngine.Object.DestroyImmediate(f);
        }

        /// <summary>给文本设置补上系统后备字体（已补过的不重复补）。返回本次新挂上的个数。</summary>
        public static int Ensure(TextSettings settings)
        {
            if (settings == null)
            {
                return 0;
            }
#if UNITY_EDITOR
            HookEditorPlayMode();
#endif
            settings.fallbackFontAssets ??= new List<FontAsset>();

            // 先清理上次 PlayMode 残留或损坏的 Created 条目，以及资产上的空项 / 损坏项 / 孤儿 OsFallback 项。
            for (int i = Created.Count - 1; i >= 0; i--)
            {
                if (!IsHealthy(Created[i]))
                {
                    DestroyRuntimeFont(Created[i]);
                    Created.RemoveAt(i);
                }
            }
            Sanitize(settings);

            if (Patched.Contains(settings) && Created.Count > 0)
            {
                bool allPresent = true;
                for (int i = 0; i < Created.Count; i++)
                {
                    if (!settings.fallbackFontAssets.Contains(Created[i]))
                    {
                        allPresent = false;
                        break;
                    }
                }
                if (allPresent)
                {
                    return 0;
                }
            }

            if (Created.Count == 0)
            {
                foreach (string family in OsFamilies)
                {
                    FontAsset f = FontAsset.CreateFontAsset(family, "Regular");
                    if (f != null && IsHealthy(f))
                    {
                        f.name = FallbackNamePrefix + family;
                        MarkDontSave(f);
                        Created.Add(f);
                    }
                    else if (f != null)
                    {
                        DestroyRuntimeFont(f);
                    }
                }
            }
            int added = 0;
            foreach (FontAsset f in Created)
            {
                if (!settings.fallbackFontAssets.Contains(f))
                {
                    settings.fallbackFontAssets.Add(f);
                    added++;
                }
            }
            if (!Patched.Contains(settings))
            {
                Patched.Add(settings);
            }
            if (!_quitHooked && Application.isPlaying)
            {
                _quitHooked = true;
                Application.quitting -= Restore;
                Application.quitting += Restore;
            }
            return added;
        }

        /// <summary>把挂上的后备字体从各文本设置里摘掉并销毁运行时对象（编辑器退出 Play / 自检收尾）。</summary>
        public static void Restore()
        {
            for (int i = 0; i < Patched.Count; i++)
            {
                TextSettings s = Patched[i];
                if (s != null && s.fallbackFontAssets != null)
                {
                    for (int j = s.fallbackFontAssets.Count - 1; j >= 0; j--)
                    {
                        FontAsset f = s.fallbackFontAssets[j];
                        if (f == null || Created.Contains(f) || IsBrokenOrOrphanFallback(f)
                            || (f.name != null && f.name.StartsWith(FallbackNamePrefix, StringComparison.Ordinal)))
                        {
                            s.fallbackFontAssets.RemoveAt(j);
                        }
                    }
                }
            }
            Patched.Clear();

            for (int i = 0; i < Created.Count; i++)
            {
                DestroyRuntimeFont(Created[i]);
            }
            Created.Clear();

            if (_quitHooked)
            {
                Application.quitting -= Restore;
                _quitHooked = false;
            }
        }
    }
}
