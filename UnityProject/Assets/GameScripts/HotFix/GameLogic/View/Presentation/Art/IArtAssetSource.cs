using System;
using System.Collections.Generic;
using Cysharp.Threading.Tasks;
using TEngine;
using UnityEngine;
#if UNITY_EDITOR
using System.IO;
using UnityEditor;
#endif

namespace GameLogic.View.Presentation.Art
{
    /// <summary>运行时美术资源加载源抽象，严格维护引用计数与句柄归零卸载（PL-ART-01）。</summary>
    public interface IArtAssetSource
    {
        UniTask<GameObject> LoadPrefabAsync(string location);
        UniTask<Texture2D> LoadTextureAsync(string location);
        UniTask<TextAsset> LoadTextAsync(string location);
        UniTask<Mesh> LoadMeshAsync(string location);
        UniTask<Material> LoadMaterialAsync(string location);
        void Release(UnityEngine.Object asset);
        int ActiveHandleCount { get; }
        int GetRefCount(string location);
    }

    /// <summary>正式运行时资源源：走 YooAsset / GameModule.Resource，同地址引用计数归零才调用 UnloadAsset。</summary>
    public sealed class YooArtAssetSource : IArtAssetSource
    {
        private readonly Dictionary<string, int> _refCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, UnityEngine.Object> _cachedAssets = new Dictionary<string, UnityEngine.Object>(StringComparer.Ordinal);
        private readonly Dictionary<int, string> _instanceToLocation = new Dictionary<int, string>();
        private readonly HashSet<string> _loggedFailures = new HashSet<string>(StringComparer.Ordinal);
        private int _activeHandleCount;
#if UNITY_EDITOR
        private EditorArtAssetSource _editorFallback;
#endif

        public int ActiveHandleCount => _activeHandleCount
#if UNITY_EDITOR
            + (_editorFallback != null ? _editorFallback.ActiveHandleCount : 0)
#endif
            ;

        public int GetRefCount(string location)
        {
            if (string.IsNullOrEmpty(location))
            {
                return 0;
            }

            int count = _refCounts.TryGetValue(location, out int c) ? c : 0;
#if UNITY_EDITOR
            if (_editorFallback != null)
            {
                count += _editorFallback.GetRefCount(location);
            }
#endif
            return count;
        }

        public UniTask<GameObject> LoadPrefabAsync(string location) => LoadInternalAsync<GameObject>(location);

        public UniTask<Texture2D> LoadTextureAsync(string location) => LoadInternalAsync<Texture2D>(location);

        public UniTask<TextAsset> LoadTextAsync(string location) => LoadInternalAsync<TextAsset>(location);

        public UniTask<Mesh> LoadMeshAsync(string location) => LoadInternalAsync<Mesh>(location);

        public UniTask<Material> LoadMaterialAsync(string location) => LoadInternalAsync<Material>(location);

        private async UniTask<T> LoadInternalAsync<T>(string location) where T : UnityEngine.Object
        {
            if (string.IsNullOrEmpty(location))
            {
                return null;
            }

            if (_cachedAssets.TryGetValue(location, out UnityEngine.Object existing) && existing is T existingTyped && existing != null)
            {
                IncrementRef(location);
                return existingTyped;
            }

            T loaded = null;
            IResourceModule resource = null;
            try
            {
                resource = GameModule.Resource;
                if (resource != null)
                {
                    loaded = await resource.LoadAssetAsync<T>(location);
                }
            }
            catch (Exception ex)
            {
                if (_loggedFailures.Add(location))
                {
                    Debug.LogError($"[YooArtAssetSource] 资源加载异常 location='{location}' type={typeof(T).Name}: {ex.Message}");
                }
                loaded = null;
            }

#if UNITY_EDITOR
            if (loaded == null && (!Application.isPlaying || resource == null))
            {
                _editorFallback ??= new EditorArtAssetSource();
                if (typeof(T) == typeof(GameObject))
                {
                    return (await _editorFallback.LoadPrefabAsync(location)) as T;
                }
                if (typeof(T) == typeof(Texture2D))
                {
                    return (await _editorFallback.LoadTextureAsync(location)) as T;
                }
                if (typeof(T) == typeof(TextAsset))
                {
                    return (await _editorFallback.LoadTextAsync(location)) as T;
                }
                if (typeof(T) == typeof(Mesh))
                {
                    return (await _editorFallback.LoadMeshAsync(location)) as T;
                }
                if (typeof(T) == typeof(Material))
                {
                    return (await _editorFallback.LoadMaterialAsync(location)) as T;
                }
                return null;
            }
#endif

            if (loaded == null)
            {
                if (_loggedFailures.Add(location))
                {
                    Debug.LogWarning($"[YooArtAssetSource] 资源未找到或返回空 location='{location}' type={typeof(T).Name} resourceNull={resource == null} isPlaying={Application.isPlaying}");
                }
                return null;
            }

            _loggedFailures.Remove(location);

            // 并发加载同地址：若先到者已入缓存，立即退回重复引用并复用缓存对象。
            if (_cachedAssets.TryGetValue(location, out UnityEngine.Object raced) && raced is T racedTyped && raced != null)
            {
                if (!ReferenceEquals(raced, loaded))
                {
                    try
                    {
                        GameModule.Resource?.UnloadAsset(loaded);
                    }
                    catch (Exception)
                    {
                    }
                }

                IncrementRef(location);
                return racedTyped;
            }

            _cachedAssets[location] = loaded;
            _instanceToLocation[loaded.GetInstanceID()] = location;
            _refCounts[location] = 1;
            _activeHandleCount++;
            return loaded;
        }

        public void Release(UnityEngine.Object asset)
        {
            if (asset == null)
            {
                return;
            }

            int id = asset.GetInstanceID();
            if (!_instanceToLocation.TryGetValue(id, out string location))
            {
#if UNITY_EDITOR
                _editorFallback?.Release(asset);
#endif
                return;
            }

            if (!_refCounts.TryGetValue(location, out int count))
            {
                _instanceToLocation.Remove(id);
                return;
            }

            count--;
            _activeHandleCount = Mathf.Max(0, _activeHandleCount - 1);
            if (count > 0)
            {
                _refCounts[location] = count;
                return;
            }

            _refCounts.Remove(location);
            _instanceToLocation.Remove(id);
            _cachedAssets.Remove(location);

            try
            {
                GameModule.Resource?.UnloadAsset(asset);
            }
            catch (Exception)
            {
            }
        }

        private void IncrementRef(string location)
        {
            _refCounts.TryGetValue(location, out int count);
            _refCounts[location] = count + 1;
            _activeHandleCount++;
        }
    }

#if UNITY_EDITOR
    /// <summary>编辑期与自动化自检资源源：按 YooAsset 同名规则扫描 Assets/GameRes/Raw/ 并严格维持引用计数。</summary>
    public sealed class EditorArtAssetSource : IArtAssetSource
    {
        public const string RawRoot = "Assets/GameRes/Raw";

        private readonly Dictionary<string, int> _refCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<string, UnityEngine.Object> _cachedAssets = new Dictionary<string, UnityEngine.Object>(StringComparer.Ordinal);
        private readonly Dictionary<int, string> _instanceToLocation = new Dictionary<int, string>();
        private readonly Dictionary<string, string> _overrides = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> _forcedFailures = new HashSet<string>(StringComparer.Ordinal);

        private Dictionary<string, string> _prefabIndex;
        private Dictionary<string, string> _textureIndex;
        private Dictionary<string, string> _textIndex;
        private Dictionary<string, string> _meshIndex;
        private Dictionary<string, string> _materialIndex;
        private int _activeHandleCount;

        /// <summary>测试钩子：在返回资源前等待（用于验证异步加载途中销毁/切区防复活）。</summary>
        public Func<string, UniTask> AsyncHook { get; set; }

        public int ActiveHandleCount => _activeHandleCount;

        public int GetRefCount(string location)
        {
            if (string.IsNullOrEmpty(location))
            {
                return 0;
            }

            return _refCounts.TryGetValue(location, out int count) ? count : 0;
        }

        public void RegisterOverride(string location, string assetPath)
        {
            if (!string.IsNullOrEmpty(location) && !string.IsNullOrEmpty(assetPath))
            {
                _overrides[location] = assetPath;
            }
        }

        public void ForceFail(string location)
        {
            if (!string.IsNullOrEmpty(location))
            {
                _forcedFailures.Add(location);
            }
        }

        public void ClearOverrides()
        {
            _overrides.Clear();
            _forcedFailures.Clear();
            AsyncHook = null;
        }

        public void InvalidateIndex()
        {
            _prefabIndex = null;
            _textureIndex = null;
            _textIndex = null;
            _meshIndex = null;
            _materialIndex = null;
        }

        public void ResetTracking()
        {
            _refCounts.Clear();
            _cachedAssets.Clear();
            _instanceToLocation.Clear();
            _activeHandleCount = 0;
        }

        public UniTask<GameObject> LoadPrefabAsync(string location) => LoadInternalAsync<GameObject>(location);

        public UniTask<Texture2D> LoadTextureAsync(string location) => LoadInternalAsync<Texture2D>(location);

        public UniTask<TextAsset> LoadTextAsync(string location) => LoadInternalAsync<TextAsset>(location);

        public UniTask<Mesh> LoadMeshAsync(string location) => LoadInternalAsync<Mesh>(location);

        public UniTask<Material> LoadMaterialAsync(string location) => LoadInternalAsync<Material>(location);

        private async UniTask<T> LoadInternalAsync<T>(string location) where T : UnityEngine.Object
        {
            if (string.IsNullOrEmpty(location))
            {
                return null;
            }

            if (AsyncHook != null)
            {
                await AsyncHook(location);
            }

            if (_forcedFailures.Contains(location))
            {
                return null;
            }

            if (_cachedAssets.TryGetValue(location, out UnityEngine.Object existing) && existing is T existingTyped && existing != null)
            {
                IncrementRef(location);
                return existingTyped;
            }

            string path = ResolvePath<T>(location);
            if (string.IsNullOrEmpty(path))
            {
                return null;
            }

            T loaded = AssetDatabase.LoadAssetAtPath<T>(path);
            if (loaded == null)
            {
                return null;
            }

            _cachedAssets[location] = loaded;
            _instanceToLocation[loaded.GetInstanceID()] = location;
            _refCounts.TryGetValue(location, out int prev);
            _refCounts[location] = prev + 1;
            _activeHandleCount++;
            return loaded;
        }

        public void Release(UnityEngine.Object asset)
        {
            if (asset == null)
            {
                return;
            }

            int id = asset.GetInstanceID();
            if (!_instanceToLocation.TryGetValue(id, out string location))
            {
                return;
            }

            if (!_refCounts.TryGetValue(location, out int count))
            {
                _instanceToLocation.Remove(id);
                return;
            }

            count--;
            _activeHandleCount = Mathf.Max(0, _activeHandleCount - 1);
            if (count > 0)
            {
                _refCounts[location] = count;
                return;
            }

            _refCounts.Remove(location);
            _instanceToLocation.Remove(id);
            _cachedAssets.Remove(location);
        }

        private string ResolvePath<T>(string location) where T : UnityEngine.Object
        {
            if (_overrides.TryGetValue(location, out string customPath))
            {
                return customPath;
            }

            if (location.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
            {
                return location;
            }

            Dictionary<string, string> index;
            if (typeof(T) == typeof(GameObject))
            {
                _prefabIndex ??= BuildIndex("t:Prefab", ".prefab");
                index = _prefabIndex;
            }
            else if (typeof(T) == typeof(Texture2D))
            {
                _textureIndex ??= BuildIndex("t:Texture2D", ".png");
                index = _textureIndex;
            }
            else if (typeof(T) == typeof(TextAsset))
            {
                _textIndex ??= BuildIndex("t:TextAsset", ".json");
                index = _textIndex;
            }
            else if (typeof(T) == typeof(Mesh))
            {
                _meshIndex ??= BuildIndex("t:Mesh", ".asset");
                index = _meshIndex;
            }
            else if (typeof(T) == typeof(Material))
            {
                _materialIndex ??= BuildIndex("t:Material", ".mat");
                index = _materialIndex;
            }
            else
            {
                return null;
            }

            return index.TryGetValue(location, out string path) ? path : null;
        }

        private static Dictionary<string, string> BuildIndex(string filter, string preferredExt)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            string[] guids = AssetDatabase.FindAssets(filter, new[] { RawRoot });
            for (int i = 0; i < guids.Length; i++)
            {
                string path = AssetDatabase.GUIDToAssetPath(guids[i]);
                if (string.IsNullOrEmpty(path))
                {
                    continue;
                }

                string key = Path.GetFileNameWithoutExtension(path);
                if (string.IsNullOrEmpty(key))
                {
                    continue;
                }

                if (!result.TryGetValue(key, out string existing))
                {
                    result[key] = path;
                }
                else if (path.EndsWith(preferredExt, StringComparison.OrdinalIgnoreCase)
                         && !existing.EndsWith(preferredExt, StringComparison.OrdinalIgnoreCase))
                {
                    result[key] = path;
                }
            }

            return result;
        }

        private void IncrementRef(string location)
        {
            _refCounts.TryGetValue(location, out int count);
            _refCounts[location] = count + 1;
            _activeHandleCount++;
        }
    }
#endif
}
