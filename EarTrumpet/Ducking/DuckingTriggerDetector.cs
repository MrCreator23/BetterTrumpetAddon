namespace EarTrumpet.Ducking
{
    /// <summary>
    /// Turns a stream of peak-meter samples into a stable "trigger is playing" signal.
    ///
    /// Attack: the level must stay above the threshold for <c>minDurationMs</c>, so short
    /// notification sounds never start ducking. Gaps shorter than <see cref="GapToleranceMs"/>
    /// (pauses between words) do not restart the attack timer.
    /// Release: the signal turns off only after the level has stayed below the threshold
    /// for <c>releaseDelayMs</c>.
    /// </summary>
    public sealed class DuckingTriggerDetector
    {
        public const int GapToleranceMs = 250;

        private bool _isActive;
        private bool _isAttacking;
        private long _aboveSinceMs;
        private long _lastAboveMs;

        public bool IsActive => _isActive;

        /// <param name="peak">Peak level 0..1 of the loudest trigger session.</param>
        /// <param name="nowMs">Monotonic time in milliseconds.</param>
        public bool Update(float peak, long nowMs, float threshold, int minDurationMs, int releaseDelayMs)
        {
            var isAbove = peak >= threshold;
            if (isAbove)
            {
                if (!_isActive && !_isAttacking)
                {
                    _isAttacking = true;
                    _aboveSinceMs = nowMs;
                }

                _lastAboveMs = nowMs;
            }

            if (_isActive)
            {
                if (!isAbove && nowMs - _lastAboveMs >= releaseDelayMs)
                {
                    _isActive = false;
                    _isAttacking = false;
                }

                return _isActive;
            }

            if (_isAttacking)
            {
                if (!isAbove && nowMs - _lastAboveMs > GapToleranceMs)
                {
                    // The sound stopped before it lasted long enough: a notification, not speech.
                    _isAttacking = false;
                }
                else if (isAbove && nowMs - _aboveSinceMs >= minDurationMs)
                {
                    _isActive = true;
                    _isAttacking = false;
                }
            }

            return _isActive;
        }

        public void Reset()
        {
            _isActive = false;
            _isAttacking = false;
        }
    }
}
