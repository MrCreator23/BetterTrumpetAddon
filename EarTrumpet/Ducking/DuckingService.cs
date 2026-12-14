using EarTrumpet.DataModel.Audio;
using EarTrumpet.DataModel.Storage;
using EarTrumpet.DataModel.WindowsAudio.Internal;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Linq;
using System.Windows.Threading;

namespace EarTrumpet.Ducking
{
    /// <summary>
    /// Automatic ducking: while a trigger app (an app rule with "Triggers ducking", Telegram
    /// by default) is audibly playing, every other app session is faded down to a share of its
    /// own volume, and faded back once the trigger has been quiet for a while.
    ///
    /// Built on the existing audio model: sessions come from <see cref="IAudioDeviceManager"/>,
    /// levels from the session peak meters, and writes go through
    /// <see cref="IAutomaticVolumeWrite"/> so they never land in the undo history.
    /// Like FocusLostService, timers run only while there is something to do.
    /// </summary>
    public sealed class DuckingService
    {
        /// <summary>The running instance, for the CLI and the settings window.</summary>
        public static DuckingService Current { get; private set; }

        private readonly IAudioDeviceManager _deviceManager;
        private readonly AppSettings _settings;
        private readonly ISettingsBag _settingsBag = StorageFactory.GetSettings();
        private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
        private readonly DispatcherTimer _pollTimer;
        private readonly DispatcherTimer _fadeTimer;
        private readonly DuckingTriggerDetector _detector = new DuckingTriggerDetector();
        private readonly DuckingSupervisor _supervisor = new DuckingSupervisor();
        private readonly DuckingStateStore _store = new DuckingStateStore();
        private readonly WindowsCommunicationDuckingMonitor _windowsMonitor = new WindowsCommunicationDuckingMonitor();
        private readonly Dictionary<string, IAudioDeviceSession> _liveSessions = new Dictionary<string, IAudioDeviceSession>(StringComparer.Ordinal);
        private readonly Dictionary<string, FadeOperation> _fades = new Dictionary<string, FadeOperation>(StringComparer.Ordinal);
        private readonly Stopwatch _clock = Stopwatch.StartNew();
        private readonly int _ownProcessId = Environment.ProcessId;

        // Settings are cached and refreshed from SettingChanged, never read on every poll.
        private bool _isEnabled;
        private int _levelPercent;
        private float _threshold;
        private int _minDurationMs;
        private int _releaseDelayMs;
        private int _fadeMs;
        private bool _deferToWindows;
        private bool _includeSystemSounds;
        private HashSet<string> _triggers = new HashSet<string>(StringComparer.Ordinal);
        private HashSet<string> _exempt = new HashSet<string>(StringComparer.Ordinal);
        private volatile bool _rulesDirty = true;

        private bool _isStarted;
        private bool _wasDucking;
        private bool _wasTriggerActive;
        private float _lastPeak;
        private int _savedVersion = -1;
        private int _savedEntryCount;
        private long _lastSaveMs;

        public DuckingService(IAudioDeviceManager deviceManager, AppSettings settings)
        {
            _deviceManager = deviceManager;
            _settings = settings;
            _pollTimer = new DispatcherTimer(DispatcherPriority.Background, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(DuckingPolicy.SlowPollMs),
            };
            _pollTimer.Tick += (_, __) => Poll();
            _fadeTimer = new DispatcherTimer(DispatcherPriority.Render, _dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(DuckingPolicy.FadeStepMs),
            };
            _fadeTimer.Tick += (_, __) => AdvanceFades();
        }

        public bool IsEnabled => _isEnabled;

        /// <summary>True while other apps are ducked (or being faded down).</summary>
        public bool IsDucking => _wasDucking;

        public bool IsTriggerPlaying => _wasTriggerActive;

        public bool IsWindowsDuckingActive => _windowsMonitor.IsWindowsDuckingActive;

        public int DuckedSessionCount => _supervisor.DuckedCount;

        public float LastTriggerPeak => _lastPeak;

        public IReadOnlyCollection<string> TriggerExeNames => _triggers;

        public void Start()
        {
            if (_isStarted)
            {
                return;
            }

            _isStarted = true;
            Current = this;

            ReadSettings();
            SeedDefaultTrigger(_settings);
            RefreshRules();

            // Volumes a previous run could not give back (crash, kill, power loss).
            var leftover = _store.Load();
            if (leftover != null && !leftover.IsEmpty)
            {
                Trace.WriteLine($"Ducking: restoring {leftover.Entries?.Count ?? 0} sessions and {leftover.Orphans?.Count ?? 0} saved volumes from {_store.FilePath}");
                _supervisor.ImportState(leftover, DateTime.UtcNow);
            }

            _settingsBag.SettingChanged += OnSettingChanged;
            _settings.AppRulesChanged += OnAppRulesChanged;
            _deviceManager.Devices.CollectionChanged += OnDevicesChanged;
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            UpdateWindowsMonitor();
            UpdatePollTimer(triggerSessionPresent: false);

            // Look at the sessions right away so leftover volumes are fixed without delay.
            _dispatcher.BeginInvoke((Action)Poll, DispatcherPriority.Background);
        }

        public void Stop()
        {
            if (!_isStarted)
            {
                return;
            }

            _isStarted = false;
            _settingsBag.SettingChanged -= OnSettingChanged;
            _settings.AppRulesChanged -= OnAppRulesChanged;
            _deviceManager.Devices.CollectionChanged -= OnDevicesChanged;
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
            _pollTimer.Stop();
            _fadeTimer.Stop();
            _fades.Clear();

            // Shutdown must never leave an app ducked: write the originals back now, no fade.
            RestoreImmediately();
            _windowsMonitor.Stop();

            if (Current == this)
            {
                Current = null;
            }
        }

        /// <summary>Turns the feature on or off (used by the CLI).</summary>
        public void SetEnabled(bool enabled)
        {
            _settings.UseDucking = enabled;
        }

        private void OnSettingChanged(object sender, string key)
        {
            if (key == null || !(key == "UseDucking" || key.StartsWith("Ducking", StringComparison.Ordinal)))
            {
                return;
            }

            _dispatcher.BeginInvoke((Action)(() =>
            {
                if (!_isStarted)
                {
                    return;
                }

                ReadSettings();
                SeedDefaultTrigger(_settings);
                UpdateWindowsMonitor();
                // Run at least one poll: enabling starts listening, disabling restores volumes.
                if (!_pollTimer.IsEnabled)
                {
                    _pollTimer.Start();
                }
            }));
        }

        private void OnAppRulesChanged()
        {
            _rulesDirty = true;
        }

        private void OnDevicesChanged(object sender, NotifyCollectionChangedEventArgs e)
        {
            _windowsMonitor.Refresh();
        }

        private void OnUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            // Best effort only; the state file covers whatever this cannot do.
            try
            {
                RestoreImmediately();
            }
            catch
            {
            }
        }

        private void ReadSettings()
        {
            _isEnabled = _settings.UseDucking;
            _levelPercent = _settings.DuckingLevelPercent;
            _threshold = _settings.DuckingThresholdPercent / 100f;
            _minDurationMs = _settings.DuckingMinDurationMs;
            _releaseDelayMs = _settings.DuckingReleaseDelayMs;
            _fadeMs = _settings.DuckingFadeMs;
            _deferToWindows = _settings.DuckingDeferToWindows;
            _includeSystemSounds = _settings.DuckingIncludeSystemSounds;
        }

        /// <summary>
        /// The first time ducking is switched on, adds Telegram as a trigger app rule unless
        /// the user already picked triggers. Runs once, so removing the rule later sticks.
        /// </summary>
        public static void SeedDefaultTrigger(AppSettings settings)
        {
            if (settings == null || !settings.UseDucking || settings.DuckingDefaultsSeeded)
            {
                return;
            }

            if (!settings.GetAppRules().Any(rule => rule.DuckingTrigger))
            {
                settings.SetAppDuckingTrigger(DuckingPolicy.DefaultTriggerExeName, true, "Telegram");
            }

            settings.DuckingDefaultsSeeded = true;
        }

        private void RefreshRules()
        {
            _rulesDirty = false;
            var rules = _settings.GetAppRules();
            _triggers = new HashSet<string>(
                rules.Where(rule => rule.DuckingTrigger).Select(rule => DuckingPolicy.NormalizeExeName(rule.ExeName)),
                StringComparer.Ordinal);

            // Locked and keep-muted apps are left alone too: the rule would fight the fade.
            _exempt = new HashSet<string>(
                rules.Where(rule => rule.DuckingExempt || rule.HardMuted || rule.VolumeMode == AppSettings.VolumeRuleMode.Lock)
                     .Select(rule => DuckingPolicy.NormalizeExeName(rule.ExeName)),
                StringComparer.Ordinal);
        }

        private void UpdateWindowsMonitor()
        {
            if (_isEnabled && _deferToWindows)
            {
                _windowsMonitor.Start();
            }
            else
            {
                _windowsMonitor.Stop();
            }
        }

        private void UpdatePollTimer(bool triggerSessionPresent)
        {
            if (!_isStarted || (!_isEnabled && !_supervisor.HasState && _fades.Count == 0))
            {
                _pollTimer.Stop();
                return;
            }

            int intervalMs;
            if (!_isEnabled)
            {
                intervalMs = DuckingPolicy.IdlePollMs;
            }
            else if (triggerSessionPresent || _detector.IsActive || _supervisor.HasState)
            {
                intervalMs = DuckingPolicy.FastPollMs;
            }
            else
            {
                intervalMs = DuckingPolicy.SlowPollMs;
            }

            var interval = TimeSpan.FromMilliseconds(intervalMs);
            if (_pollTimer.Interval != interval)
            {
                _pollTimer.Interval = interval;
            }

            if (!_pollTimer.IsEnabled)
            {
                _pollTimer.Start();
            }
        }

        private void Poll()
        {
            if (!_isStarted)
            {
                return;
            }

            var triggerSessionPresent = false;
            try
            {
                if (_rulesDirty)
                {
                    RefreshRules();
                }

                var sessions = new List<DuckingSessionSnapshot>();
                var peak = 0f;
                _liveSessions.Clear();

                foreach (var device in _deviceManager.Devices.ToArray())
                {
                    if (device?.Groups == null)
                    {
                        continue;
                    }

                    foreach (var group in device.Groups.ToArray())
                    {
                        if (group == null || string.IsNullOrEmpty(group.Id))
                        {
                            continue;
                        }

                        var exeName = DuckingPolicy.NormalizeExeName(group.ExeName);
                        if (_triggers.Contains(exeName))
                        {
                            // Trigger apps are measured, never ducked.
                            triggerSessionPresent = true;
                            if (_isEnabled)
                            {
                                peak = Math.Max(peak, ReadPeak(group));
                            }

                            continue;
                        }

                        var key = device.Id + "\u001f" + group.Id;
                        _liveSessions[key] = group;
                        var canDuck =
                            !_exempt.Contains(exeName) &&
                            group.ProcessId != _ownProcessId &&
                            (_includeSystemSounds || !group.IsSystemSoundsSession);
                        sessions.Add(new DuckingSessionSnapshot(key, device.Id, exeName, group.Volume, group.IsMuted, canDuck));
                    }
                }

                _lastPeak = peak;
                var triggerActive = _isEnabled &&
                    _detector.Update(peak, _clock.ElapsedMilliseconds, _threshold, _minDurationMs, _releaseDelayMs);
                if (!_isEnabled)
                {
                    _detector.Reset();
                }

                var windowsDucking = triggerActive && _deferToWindows && _windowsMonitor.IsWindowsDuckingActive;
                var shouldDuck = triggerActive && !windowsDucking;

                LogTransitions(triggerActive, shouldDuck, windowsDucking, peak);

                var adjustments = _supervisor.Update(sessions, shouldDuck, _levelPercent, DateTime.UtcNow);
                foreach (var adjustment in adjustments)
                {
                    if (_liveSessions.TryGetValue(adjustment.Key, out var session))
                    {
                        QueueFade(adjustment.Key, session, adjustment.TargetVolume);
                    }
                }

                // A fade must never outlive its session.
                foreach (var staleKey in _fades.Keys.Where(key => !_liveSessions.ContainsKey(key)).ToList())
                {
                    _fades.Remove(staleKey);
                }

                SaveStateIfNeeded(force: false);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Ducking: poll failed: {ex.Message}");
            }

            UpdatePollTimer(triggerSessionPresent);
        }

        private static float ReadPeak(IAudioDeviceSession session)
        {
            try
            {
                if (session is IAudioDeviceSessionInternal meter)
                {
                    meter.UpdatePeakValueBackground();
                }

                return Math.Max(session.PeakValue1, session.PeakValue2);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"Ducking: peak read failed: {ex.Message}");
                return 0f;
            }
        }

        private void LogTransitions(bool triggerActive, bool shouldDuck, bool windowsDucking, float peak)
        {
            if (triggerActive != _wasTriggerActive)
            {
                Trace.WriteLine(triggerActive
                    ? $"Ducking: trigger playing (peak {peak:F3})"
                    : "Ducking: trigger quiet");
                _wasTriggerActive = triggerActive;
            }

            if (shouldDuck != _wasDucking)
            {
                Trace.WriteLine(shouldDuck
                    ? $"Ducking: ducking other apps to {_levelPercent}%"
                    : windowsDucking
                        ? "Ducking: Windows communications ducking is active, restoring and holding off"
                        : "Ducking: restoring other apps");
                _wasDucking = shouldDuck;
            }
        }

        private void QueueFade(string key, IAudioDeviceSession session, float target)
        {
            if (_fades.TryGetValue(key, out var existing) && DuckingPolicy.AreClose(existing.End, target))
            {
                return;
            }

            _fades.Remove(key);
            var start = session.Volume;
            if (_fadeMs <= 0 || DuckingPolicy.AreClose(start, target))
            {
                Write(key, session, target);
                return;
            }

            _fades[key] = new FadeOperation
            {
                Session = session,
                Start = start,
                End = target,
                StartedMs = _clock.ElapsedMilliseconds,
                DurationMs = _fadeMs,
            };

            if (!_fadeTimer.IsEnabled)
            {
                _fadeTimer.Start();
            }
        }

        private void AdvanceFades()
        {
            if (_fades.Count == 0)
            {
                _fadeTimer.Stop();
                SaveStateIfNeeded(force: true);
                return;
            }

            var now = _clock.ElapsedMilliseconds;
            foreach (var pair in _fades.ToList())
            {
                var operation = pair.Value;
                var progress = (now - operation.StartedMs) / (double)operation.DurationMs;
                if (progress >= 1.0)
                {
                    _fades.Remove(pair.Key);
                    Write(pair.Key, operation.Session, operation.End);
                }
                else
                {
                    Write(pair.Key, operation.Session, DuckingPolicy.Interpolate(operation.Start, operation.End, progress));
                }
            }
        }

        private void Write(string key, IAudioDeviceSession session, float volume)
        {
            try
            {
                if (session is IAutomaticVolumeWrite automatic)
                {
                    automatic.SetVolumeAutomatically(volume);
                }
                else
                {
                    session.Volume = volume;
                }

                // Read back what the session really holds (log scale / float rounding),
                // so the next poll does not mistake our own write for the user's.
                _supervisor.NoteWritten(key, session.Volume);
            }
            catch (Exception ex)
            {
                _fades.Remove(key);
                Trace.WriteLine($"Ducking: volume write failed: {ex.Message}");
            }
        }

        private void RestoreImmediately()
        {
            foreach (var adjustment in _supervisor.RestoreAllNow())
            {
                if (_liveSessions.TryGetValue(adjustment.Key, out var session))
                {
                    try
                    {
                        if (session is IAutomaticVolumeWrite automatic)
                        {
                            automatic.SetVolumeAutomatically(adjustment.TargetVolume);
                        }
                        else
                        {
                            session.Volume = adjustment.TargetVolume;
                        }

                        _supervisor.NoteWritten(adjustment.Key, adjustment.TargetVolume);
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"Ducking: restore on exit failed: {ex.Message}");
                    }
                }
            }

            // Anything that could not be written stays on disk for the next start.
            var state = _supervisor.ExportState();
            state.Entries.RemoveAll(entry => DuckingPolicy.AreClose(entry.Expected, entry.Original));
            _store.Save(state);
            _supervisor.ForgetEntries();
            _wasDucking = false;
        }

        // Fade steps change the state every 16 ms; the file only needs to follow the
        // important moments (an app ducked or released) plus a periodic catch-up.
        private void SaveStateIfNeeded(bool force)
        {
            if (_supervisor.Version == _savedVersion)
            {
                return;
            }

            var now = _clock.ElapsedMilliseconds;
            var state = _supervisor.ExportState();
            var entryCount = state.Entries.Count;
            if (!force && entryCount == _savedEntryCount && _fades.Count > 0 && now - _lastSaveMs < 1000)
            {
                return;
            }

            _store.Save(state);
            _savedVersion = _supervisor.Version;
            _savedEntryCount = entryCount;
            _lastSaveMs = now;
        }

        private sealed class FadeOperation
        {
            public IAudioDeviceSession Session { get; set; }
            public float Start { get; set; }
            public float End { get; set; }
            public long StartedMs { get; set; }
            public int DurationMs { get; set; }
        }
    }
}
