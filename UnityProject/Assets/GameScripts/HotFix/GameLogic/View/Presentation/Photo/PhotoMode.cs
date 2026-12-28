// PL-CAM-04 → production/design/presentation-track/handoff/PL-CAM-04.md
using System;
using System.Collections.Generic;
using System.IO;
using GameLogic.Core;
using UnityEngine;
using UnityEngine.UIElements;

namespace GameLogic.View.Presentation
{
    public interface IPhotoPostEffect
    {
        void Apply(float focusDistance, float aperture);
        void Restore();
    }

    /// <summary>
    /// PL-CAM-04 拍照模式（承接 FG-ART-12）：隐藏全部 UIDocument、冻结时钟、夹紧自由镜头、
    /// 退出完整恢复状态；截图仅保存至 persistentDataPath/Screenshots/（不污染 Assets）。
    /// </summary>
    public sealed class PhotoMode
    {
        private readonly Dictionary<UIDocument, DisplayStyle> _savedUi = new Dictionary<UIDocument, DisplayStyle>(16);
        private bool _active;
        private bool _savedPaused;
        private Vector3 _savedCamPos;
        private Quaternion _savedCamRot;
        private float _savedOrthoSize;
        private Camera _cam;

        public bool Active => _active;
        public string LastError { get; private set; }
        public Vector3 MinBounds { get; set; } = new Vector3(-256f, 2f, -256f);
        public Vector3 MaxBounds { get; set; } = new Vector3(256f, 120f, 256f);

        public void Enter(Camera camera)
        {
            if (_active) return;
            _active = true;
            LastError = null;
            _cam = camera;
            _savedPaused = PresentationHostBridge.ReadGamePaused();
            PresentationHostBridge.SetGamePaused(true);
            if (_cam != null)
            {
                _savedCamPos = _cam.transform.position;
                _savedCamRot = _cam.transform.rotation;
                _savedOrthoSize = _cam.orthographicSize;
            }
            _savedUi.Clear();
            UIDocument[] docs = UnityEngine.Object.FindObjectsByType<UIDocument>(FindObjectsSortMode.None);
            for (int i = 0; i < docs.Length; i++)
            {
                VisualElement root = docs[i]?.rootVisualElement;
                if (root == null) continue;
                _savedUi[docs[i]] = root.style.display.value;
                root.style.display = DisplayStyle.None;
            }
        }

        public Vector3 ClampCameraPosition(Vector3 pos, float terrainHeight)
        {
            pos.x = Mathf.Clamp(pos.x, MinBounds.x, MaxBounds.x);
            pos.y = Mathf.Clamp(pos.y, Mathf.Max(MinBounds.y, terrainHeight + 1.5f), MaxBounds.y);
            pos.z = Mathf.Clamp(pos.z, MinBounds.z, MaxBounds.z);
            return pos;
        }

        public void Exit()
        {
            if (!_active) return;
            _active = false;
            PresentationHostBridge.SetGamePaused(_savedPaused);
            if (_cam != null)
            {
                _cam.transform.position = _savedCamPos;
                _cam.transform.rotation = _savedCamRot;
                _cam.orthographicSize = _savedOrthoSize;
            }
            foreach (KeyValuePair<UIDocument, DisplayStyle> kv in _savedUi)
            {
                if (kv.Key != null && kv.Key.rootVisualElement != null)
                {
                    kv.Key.rootVisualElement.style.display = kv.Value;
                }
            }
            _savedUi.Clear();
            _cam = null;
        }

        public bool TrySaveScreenshotPath(string fileName, out string fullPath)
        {
            fullPath = null;
            try
            {
                string dir = Path.Combine(Application.persistentDataPath, "Screenshots");
                Directory.CreateDirectory(dir);
                fullPath = Path.Combine(dir, string.IsNullOrEmpty(fileName) ? "photo.png" : fileName);
                LastError = null;
                return true;
            }
            catch (Exception e)
            {
                LastError = e.Message;
                return false;
            }
        }
    }
}
