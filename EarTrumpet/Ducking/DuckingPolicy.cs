using System;

namespace EarTrumpet.Ducking
{
    /// <summary>
    /// Defaults, limits and small pure helpers for automatic ducking.
    /// Nothing here touches Windows, so it can be exercised from a plain unit test.
    /// </summary>
    public static class DuckingPolicy
    {
        /// <summary>Executable (without extension) that triggers ducking out of the box.</summary>
        public const string DefaultTriggerExeName = "telegram";

        public const int DefaultLevelPercent = 20;
        public const int MinLevelPercent = 0;
        public const int MaxLevelPercent = 100;

        public const int DefaultThresholdPercent = 3;
        public const int MinThresholdPercent = 1;
        public const int MaxThresholdPercent = 50;

        public const int DefaultMinDurationMs = 600;
        public const int MinMinDurationMs = 100;
        public const int MaxMinDurationMs = 3000;

        public const int DefaultReleaseDelayMs = 1500;
        public const int MinReleaseDelayMs = 200;
        public const int MaxReleaseDelayMs = 10000;

        public const int DefaultFadeMs = 250;
        public const int MinFadeMs = 0;
        public const int MaxFadeMs = 2000;

        /// <summary>
        /// Two volumes closer than this are treated as equal. Session volumes go through a
        /// float (and, with the logarithmic scale, a curve) round trip, so exact equality
        /// would report phantom user changes.
        /// </summary>
        public const float VolumeTolerance = 0.015f;

        /// <summary>Poll period while a trigger app has an audio session.</summary>
        public const int FastPollMs = 75;

        /// <summary>Poll period while no trigger app is producing a session.</summary>
        public const int SlowPollMs = 500;

        /// <summary>Poll period while the feature is off but old volumes still wait to be restored.</summary>
        public const int IdlePollMs = 1000;

        /// <summary>Fade step period; the fade timer only runs while a fade is pending.</summary>
        public const int FadeStepMs = 16;

        /// <summary>Saved volumes of apps that never came back are forgotten after this long.</summary>
        public static readonly TimeSpan OrphanLifetime = TimeSpan.FromDays(7);

        public static int ClampLevelPercent(int value) => Clamp(value, MinLevelPercent, MaxLevelPercent);
        public static int ClampThresholdPercent(int value) => Clamp(value, MinThresholdPercent, MaxThresholdPercent);
        public static int ClampMinDurationMs(int value) => Clamp(value, MinMinDurationMs, MaxMinDurationMs);
        public static int ClampReleaseDelayMs(int value) => Clamp(value, MinReleaseDelayMs, MaxReleaseDelayMs);
        public static int ClampFadeMs(int value) => Clamp(value, MinFadeMs, MaxFadeMs);

        /// <summary>The volume a session is ducked to: <paramref name="levelPercent"/>% of its own volume.</summary>
        public static float DuckedVolume(float originalVolume, int levelPercent)
        {
            return Clamp01(originalVolume * ClampLevelPercent(levelPercent) / 100f);
        }

        public static float Interpolate(float start, float end, double progress)
        {
            progress = Math.Max(0.0, Math.Min(1.0, progress));
            // Smoothstep keeps both ends of the fade gentle, which sounds less abrupt
            // than a linear ramp at the short durations used here.
            var eased = progress * progress * (3 - (2 * progress));
            return Clamp01((float)(start + ((end - start) * eased)));
        }

        public static bool AreClose(float a, float b)
        {
            return Math.Abs(a - b) <= VolumeTolerance;
        }

        /// <summary>
        /// Lower-case executable name without extension or path, the key used for
        /// app rules and for matching sessions across restarts.
        /// </summary>
        public static string NormalizeExeName(string exeName)
        {
            return Logic.AppIdentity.NormalizeExeName(exeName).ToLowerInvariant();
        }

        private static int Clamp(int value, int min, int max)
        {
            return Math.Max(min, Math.Min(max, value));
        }

        private static float Clamp01(float value)
        {
            if (float.IsNaN(value))
            {
                return 0f;
            }

            return Math.Max(0f, Math.Min(1f, value));
        }
    }
}
