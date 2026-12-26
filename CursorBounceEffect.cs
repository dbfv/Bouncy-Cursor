using System;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace BounceCursor
{
    public class CursorBounceEffect
    {
        private CursorKind _activeKind = CursorKind.None;
        private DispatcherTimer? _timer;
        private DateTime _phaseStart;
        private double _scale = 1.0;

        private const double ShrinkScale = 0.8;
        private static readonly TimeSpan PressDuration = TimeSpan.FromMilliseconds(150);
        private static readonly TimeSpan ReleaseDuration = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan HoldInterval = TimeSpan.FromMilliseconds(30);

        private readonly QuadraticEase _pressEase = new() { EasingMode = EasingMode.EaseOut };
        private readonly ElasticEase _releaseEase = new() { Oscillations = 1, Springiness = 4, EasingMode = EasingMode.EaseOut };

        public void OnPress()
        {
            var kind = CursorAnimator.GetActiveCursorKind();
            if (kind == CursorKind.None) return; // chỉ xử lý Arrow / Hand
            if (_activeKind != CursorKind.None && _activeKind != kind)
            {
                // Still bouncing another cursor: put that one back first.
                CursorAnimator.RestoreAll();
                _scale = 1.0;
            }
            _activeKind = kind;
            CursorAnimator.RefreshSettings();
            StartPhase(ShrinkScale, PressDuration, _pressEase, StartHold);
        }

        public void OnRelease()
        {
            if (_activeKind == CursorKind.None) return;
            StartPhase(1.0, ReleaseDuration, _releaseEase, () =>
            {
                CursorAnimator.RestoreAll();
                _activeKind = CursorKind.None;
                _scale = 1.0;
            });
        }

        // While the button stays down (e.g. dragging to another monitor), keep the image matched to
        // the monitor and window the pointer is on. ApplyScale is cheap if nothing changed.
        private void StartHold()
        {
            _timer = new DispatcherTimer { Interval = HoldInterval };
            _timer.Tick += (_, _) => CursorAnimator.ApplyScale(_activeKind, ShrinkScale);
            _timer.Start();
        }

        private void StartPhase(double to, TimeSpan duration, IEasingFunction ease, Action? onDone)
        {
            _timer?.Stop();
            double from = _scale; // continue from the current size, so fast clicks do not jump
            _phaseStart = DateTime.Now;
            _timer = new DispatcherTimer(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(16) };
            _timer.Tick += (_, _) =>
            {
                double t = Math.Min(1.0, (DateTime.Now - _phaseStart).TotalMilliseconds / duration.TotalMilliseconds);
                double eased = ease.Ease(t);
                _scale = from + (to - from) * eased;
                CursorAnimator.ApplyScale(_activeKind, _scale);

                if (t >= 1.0)
                {
                    _timer!.Stop();
                    onDone?.Invoke();
                }
            };
            _timer.Start();
        }
    }
}