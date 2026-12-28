// PL-MAT-03 → production/design/presentation-track/handoff/PL-MAT-03.md
using BinGames.Presentation;
using UnityEngine;

namespace GameLogic.View.Presentation
{
    /// <summary>
    /// PL-MAT-03 建造体积网点幽灵视图（合法绿 / 非法红+斜纹+叉+原因形状，0.06s 格间平滑吸附）。
    /// </summary>
    public sealed class BuildGhostView
    {
        public const float SnapDurationSeconds = 0.06f;

        private Vector3 _currentPos;
        private Vector3 _targetPos;
        private float _snapElapsed = SnapDurationSeconds;
        private bool _isLegal = true;
        private int _illegalCellCount;

        public Vector3 CurrentPos => _currentPos;
        public bool IsLegal => _isLegal;
        public int IllegalCellCount => _illegalCellCount;
        public bool HasStripes => !_isLegal;
        public bool ShowCross => !_isLegal;
        public bool Enabled { get; set; }

        public void SetPreview(Vector3 cellPos, bool isLegal, int illegalCellCount)
        {
            if ((cellPos - _targetPos).sqrMagnitude > 1e-6f)
            {
                _targetPos = cellPos;
                _snapElapsed = 0f;
            }
            _isLegal = isLegal;
            _illegalCellCount = isLegal ? 0 : Mathf.Max(0, illegalCellCount);
        }

        public void Step(float realDt)
        {
            if (!Enabled) return;
            _snapElapsed = Mathf.Min(SnapDurationSeconds, _snapElapsed + Mathf.Max(0f, realDt));
            float t = SnapDurationSeconds > 0f ? _snapElapsed / SnapDurationSeconds : 1f;
            _currentPos = Vector3.Lerp(_currentPos, _targetPos, t);
        }
    }
}
