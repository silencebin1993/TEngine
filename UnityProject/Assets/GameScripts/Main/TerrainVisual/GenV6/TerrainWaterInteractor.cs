using UnityEngine;

namespace BinGames.TerrainVisual.GenV6
{
    /// <summary>
    /// 通用涉水交互组件，可挂载于机甲、车辆、船只、测试石球等任意物体。
    /// 物体靠近水面移动时持续向 TerrainWaterInteractSystem 注入平滑推波与尾迹白沫，
    /// 静止时仅发出极轻微的呼吸涟漪。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class TerrainWaterInteractor : MonoBehaviour
    {
        [Tooltip("涉水扰动影响半径（米）")]
        public float Radius = 1.4f;

        [Tooltip("推波扰动强度")]
        public float Strength = 0.55f;

        [Tooltip("尾迹白沫强度")]
        public float FoamStrength = 0.65f;

        [Tooltip("与水面高度差在此范围内时触发涉水交互（米）")]
        public float DepthTolerance = 1.8f;

        [Tooltip("可选覆盖水面高度 Y；保持 NaN 则自动跟随 TerrainWaterInteractSystem.WaterLevelY")]
        public float WaterLevelOverride = float.NaN;

        private Vector3 _prevPos;
        private bool _hasPrevPos;
        private float _idleRippleTimer;

        private const float MovingSpeedThreshold = 0.15f;
        private const float MaxValidSpeed = 30.0f;
        private const float IdleRippleIntervalSec = 1.05f;

        private void OnEnable()
        {
            _prevPos = transform.position;
            _hasPrevPos = true;
            _idleRippleTimer = 0f;
            TerrainWaterInteractSystem.RegisterInteractor(this);
        }

        private void OnDisable()
        {
            _hasPrevPos = false;
            TerrainWaterInteractSystem.UnregisterInteractor(this);
        }

        /// <summary>
        /// 由 TerrainWaterInteractSystem 按固定步长调用，避免多余 Update 开销并保证与模拟同步。
        /// </summary>
        internal void SampleAndPush(float dt)
        {
            Vector3 curPos = transform.position;
            if (!_hasPrevPos || dt <= 1e-5f)
            {
                _prevPos = curPos;
                _hasPrevPos = true;
                return;
            }

            Vector3 velocity = (curPos - _prevPos) / dt;
            _prevPos = curPos;

            float waterY = float.IsNaN(WaterLevelOverride)
                ? TerrainWaterInteractSystem.WaterLevelY
                : WaterLevelOverride;

            if (Mathf.Abs(curPos.y - waterY) > Mathf.Max(DepthTolerance, 0.05f))
            {
                _idleRippleTimer = 0f;
                return;
            }

            Vector3 worldAtWater = new Vector3(curPos.x, waterY, curPos.z);
            float horizSpeed = new Vector2(velocity.x, velocity.z).magnitude;

            if (horizSpeed > MovingSpeedThreshold && horizSpeed <= MaxValidSpeed)
            {
                _idleRippleTimer = 0f;
                float speedScale = Mathf.Lerp(0.38f, 1.0f, Mathf.Clamp01(horizSpeed / 3.5f));
                TerrainWaterInteractSystem.PushImpulse(
                    worldAtWater,
                    Mathf.Max(Radius, 0.2f),
                    Strength * speedScale,
                    FoamStrength * speedScale,
                    velocity);
            }
            else if (horizSpeed <= MovingSpeedThreshold)
            {
                _idleRippleTimer += dt;
                if (_idleRippleTimer >= IdleRippleIntervalSec)
                {
                    _idleRippleTimer = 0f;
                    TerrainWaterInteractSystem.PushImpulse(
                        worldAtWater,
                        Mathf.Max(Radius * 0.85f, 0.2f),
                        Strength * 0.12f,
                        FoamStrength * 0.08f,
                        Vector3.zero);
                }
            }
        }
    }
}
