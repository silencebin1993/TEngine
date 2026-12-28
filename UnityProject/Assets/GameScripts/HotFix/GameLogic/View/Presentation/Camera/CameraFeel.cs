// PL-CAM-01 → production/design/presentation-track/handoff/PL-CAM-01.md
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    public struct CameraBookmark
    {
        public bool Valid;
        public float2 Focus;
        public float OrthoSize;
    }

    /// <summary>
    /// PL-CAM-01 RTS 相机手感（平滑缩放、光标中心缩放偏移、平移惯性、4 槽按地点书签）。
    /// 不改 _strategyOrthographicSize 目标值语义，保证溢出手势与既有自检 100% 兼容。
    /// </summary>
    public sealed class CameraFeel
    {
        public const float DefaultZoomLambda = 18f;
        public const float DefaultPanHalfLife = 0.08f;
        public const int BookmarkCount = 4;

        private float _displayOrtho = 28f;
        private float2 _panVelocity;
        private readonly Dictionary<string, CameraBookmark[]> _bookmarks = new Dictionary<string, CameraBookmark[]>();

        public float ZoomLambda { get; set; } = DefaultZoomLambda;
        public float PanHalfLife { get; set; } = DefaultPanHalfLife;
        public float DisplayOrtho => _displayOrtho;
        public float2 PanVelocity => _panVelocity;

        public void Reset(float orthoSize)
        {
            _displayOrtho = orthoSize;
            _panVelocity = float2.zero;
        }

        public float StepZoom(float targetOrtho, float dt)
        {
            if (dt <= 0f) return _displayOrtho;
            float t = 1f - math.exp(-ZoomLambda * dt);
            _displayOrtho = math.lerp(_displayOrtho, targetOrtho, math.clamp(t, 0f, 1f));
            return _displayOrtho;
        }

        public float2 StepPanInertia(float2 inputVelocity, bool hasInput, bool edgeOrFollow, float dt)
        {
            if (edgeOrFollow)
            {
                _panVelocity = float2.zero;
                return inputVelocity;
            }
            if (hasInput)
            {
                _panVelocity = inputVelocity;
                return _panVelocity;
            }
            if (dt <= 0f) return _panVelocity;
            float decay = math.exp(-math.LN2 * dt / math.max(0.005f, PanHalfLife));
            _panVelocity *= decay;
            if (math.lengthsq(_panVelocity) < 1e-4f) _panVelocity = float2.zero;
            return _panVelocity;
        }

        public void SaveBookmark(string siteId, int slot, float2 focus, float orthoSize)
        {
            if (string.IsNullOrEmpty(siteId) || slot < 0 || slot >= BookmarkCount) return;
            if (!_bookmarks.TryGetValue(siteId, out CameraBookmark[] arr))
            {
                arr = new CameraBookmark[BookmarkCount];
                _bookmarks[siteId] = arr;
            }
            arr[slot] = new CameraBookmark { Valid = true, Focus = focus, OrthoSize = orthoSize };
        }

        public bool TryGetBookmark(string siteId, int slot, out CameraBookmark bookmark)
        {
            bookmark = default;
            if (string.IsNullOrEmpty(siteId) || slot < 0 || slot >= BookmarkCount) return false;
            if (_bookmarks.TryGetValue(siteId, out CameraBookmark[] arr) && arr[slot].Valid)
            {
                bookmark = arr[slot];
                return true;
            }
            return false;
        }
    }
}
