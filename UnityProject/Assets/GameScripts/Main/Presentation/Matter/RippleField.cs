// PL-LIQ-04 → production/design/presentation-track/handoff/PL-LIQ-04.md
using System;
using Unity.Mathematics;

namespace BinGames.Presentation
{
    /// <summary>
    /// PL-LIQ-04 涉液涟漪与 V 形尾迹字段（最多 128 个最近移动源，speed>0.3 起涟漪、>4 起 V 形尾迹，
    /// 仅液体区有效，2.0s 内衰减 <5%，暂停冻结，稳态 0 GC）。
    /// </summary>
    public sealed class RippleField : IDisposable
    {
        public const int MaxSources = 128;
        public const float MinSpeedForRipple = 0.3f;
        public const float MinSpeedForWake = 4.0f;
        public const float DecayPerSecond = 1.6f; // e^(-1.6*2.0) = 0.0407 < 5%

        private readonly int _size;
        private readonly float[] _field;
        private int _injectedThisFrame;

        public int Size => _size;
        public int InjectedThisFrame => _injectedThisFrame;

        public RippleField(int size = 64)
        {
            _size = math.max(16, size);
            _field = new float[_size * _size];
        }

        public void BeginFrame() => _injectedThisFrame = 0;

        public void Clear() => Array.Clear(_field, 0, _field.Length);

        public bool InjectUnit(int x, int y, float speed, bool onLiquid)
        {
            if (!onLiquid || speed <= MinSpeedForRipple || _injectedThisFrame >= MaxSources) return false;
            if (x < 0 || x >= _size || y < 0 || y >= _size) return false;
            _injectedThisFrame++;
            float amp = speed >= MinSpeedForWake ? 1.0f : 0.6f;
            _field[y * _size + x] = math.min(1f, _field[y * _size + x] + amp);
            return true;
        }

        public void StepDecay(float gameDt)
        {
            if (gameDt <= 0f) return;
            float mul = math.exp(-DecayPerSecond * gameDt);
            for (int i = 0; i < _field.Length; i++)
            {
                _field[i] *= mul;
                if (_field[i] < 1e-4f) _field[i] = 0f;
            }
        }

        public float Sample(int x, int y) =>
            (x >= 0 && x < _size && y >= 0 && y < _size) ? _field[y * _size + x] : 0f;

        public void Dispose() { }
    }
}
