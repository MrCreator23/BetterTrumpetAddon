using System;
using System.Collections.Generic;
using System.Linq;

namespace EarTrumpet.Ducking
{
    /// <summary>One app's audio session on one device, as seen on a poll.</summary>
    public sealed class DuckingSessionSnapshot
    {
        public DuckingSessionSnapshot(string key, string deviceId, string exeName, float volume, bool isMuted, bool canDuck)
        {
            Key = key;
            DeviceId = deviceId ?? "";
            ExeName = DuckingPolicy.NormalizeExeName(exeName);
            Volume = volume;
            IsMuted = isMuted;
            CanDuck = canDuck;
        }

        /// <summary>Stable for the lifetime of the session: device id + session group id.</summary>
        public string Key { get; }
        public string DeviceId { get; }
        public string ExeName { get; }
        public float Volume { get; }
        public bool IsMuted { get; }

        /// <summary>False for trigger apps, exempt apps, locked or hard-muted apps, system sounds.</summary>
        public bool CanDuck { get; }
    }

    /// <summary>A volume the service should fade a session to.</summary>
    public readonly struct DuckingAdjustment
    {
        public DuckingAdjustment(string key, float targetVolume)
        {
            Key = key;
            TargetVolume = targetVolume;
        }

        public string Key { get; }
        public float TargetVolume { get; }
    }

    /// <summary>A live session whose volume this module changed.</summary>
    public sealed class DuckedEntry
    {
        public string Key { get; set; }
        public string DeviceId { get; set; }
        public string ExeName { get; set; }

        /// <summary>The volume to give back.</summary>
        public float Original { get; set; }

        /// <summary>The volume the session should have right now if nobody else touched it.</summary>
        public float Expected { get; set; }

        /// <summary>The volume the current fade is heading to.</summary>
        public float Target { get; set; }

        public bool IsRestoring { get; set; }
    }

    /// <summary>
    /// A ducked volume whose session disappeared (the app closed, or BetterTrumpet itself
    /// exited without restoring). Windows remembers per-app volume, so the app comes back
    /// at the ducked level; it is recognised by device + exe and the original is restored.
    /// </summary>
    public sealed class DuckingOrphan
    {
        public string DeviceId { get; set; }
        public string ExeName { get; set; }
        public float Original { get; set; }
        public float Expected { get; set; }
        public DateTime SavedUtc { get; set; }
    }

    /// <summary>What is written to disk so a crash never leaves an app ducked.</summary>
    public sealed class DuckingState
    {
        public List<DuckedEntry> Entries { get; set; } = new List<DuckedEntry>();
        public List<DuckingOrphan> Orphans { get; set; } = new List<DuckingOrphan>();

        public bool IsEmpty => (Entries == null || Entries.Count == 0) && (Orphans == null || Orphans.Count == 0);
    }

    /// <summary>
    /// The ducking state machine. It decides which session goes to which volume and
    /// remembers the originals; the service only reads sessions and performs the fades.
    /// Pure logic, no Windows calls.
    /// </summary>
    public sealed class DuckingSupervisor
    {
        private readonly Dictionary<string, DuckedEntry> _entries = new Dictionary<string, DuckedEntry>(StringComparer.Ordinal);
        private readonly List<DuckingOrphan> _orphans = new List<DuckingOrphan>();

        // Sessions the user moved by hand during the current ducking episode. They are not
        // ducked again until the trigger goes quiet, otherwise the user's change would be
        // undone on the very next poll.
        private readonly HashSet<string> _overridden = new HashSet<string>(StringComparer.Ordinal);

        /// <summary>Increments whenever the persisted state changes.</summary>
        public int Version { get; private set; }

        public bool HasState => _entries.Count > 0 || _orphans.Count > 0;

        public int DuckedCount => _entries.Values.Count(entry => !entry.IsRestoring);

        public IReadOnlyList<DuckingAdjustment> Update(
            IReadOnlyList<DuckingSessionSnapshot> sessions,
            bool shouldDuck,
            int levelPercent,
            DateTime nowUtc)
        {
            var adjustments = new List<DuckingAdjustment>();
            sessions = sessions ?? Array.Empty<DuckingSessionSnapshot>();
            var liveKeys = new HashSet<string>(StringComparer.Ordinal);

            foreach (var session in sessions)
            {
                if (session == null || string.IsNullOrEmpty(session.Key))
                {
                    continue;
                }

                liveKeys.Add(session.Key);

                if (_entries.TryGetValue(session.Key, out var entry))
                {
                    UpdateTrackedSession(session, entry, shouldDuck, levelPercent, adjustments);
                }
                else
                {
                    UpdateUntrackedSession(session, shouldDuck, levelPercent, adjustments);
                }
            }

            // Sessions that vanished keep their originals as orphans.
            foreach (var key in _entries.Keys.Where(key => !liveKeys.Contains(key)).ToList())
            {
                var entry = _entries[key];
                _entries.Remove(key);
                if (!DuckingPolicy.AreClose(entry.Expected, entry.Original))
                {
                    AddOrphan(entry.DeviceId, entry.ExeName, entry.Original, entry.Expected, nowUtc);
                }

                Version++;
            }

            if (_orphans.RemoveAll(orphan => nowUtc - orphan.SavedUtc > DuckingPolicy.OrphanLifetime) > 0)
            {
                Version++;
            }

            if (!shouldDuck)
            {
                _overridden.Clear();
            }
            else
            {
                _overridden.RemoveWhere(key => !liveKeys.Contains(key));
            }

            return adjustments;
        }

        /// <summary>Called by the service after every volume write, including each fade step.</summary>
        public void NoteWritten(string key, float volume)
        {
            if (key != null && _entries.TryGetValue(key, out var entry))
            {
                entry.Expected = volume;
                Version++;
            }
        }

        /// <summary>Restore targets for every live tracked session, used on shutdown.</summary>
        public IReadOnlyList<DuckingAdjustment> RestoreAllNow()
        {
            var result = _entries.Values
                .Where(entry => !DuckingPolicy.AreClose(entry.Expected, entry.Original))
                .Select(entry => new DuckingAdjustment(entry.Key, entry.Original))
                .ToList();
            foreach (var entry in _entries.Values)
            {
                entry.IsRestoring = true;
                entry.Target = entry.Original;
            }

            return result;
        }

        /// <summary>Forgets live entries after they were restored synchronously.</summary>
        public void ForgetEntries()
        {
            if (_entries.Count > 0)
            {
                _entries.Clear();
                Version++;
            }

            _overridden.Clear();
        }

        public DuckingState ExportState()
        {
            return new DuckingState
            {
                Entries = _entries.Values.Select(entry => new DuckedEntry
                {
                    Key = entry.Key,
                    DeviceId = entry.DeviceId,
                    ExeName = entry.ExeName,
                    Original = entry.Original,
                    Expected = entry.Expected,
                    Target = entry.Target,
                    IsRestoring = entry.IsRestoring,
                }).ToList(),
                Orphans = _orphans.Select(orphan => new DuckingOrphan
                {
                    DeviceId = orphan.DeviceId,
                    ExeName = orphan.ExeName,
                    Original = orphan.Original,
                    Expected = orphan.Expected,
                    SavedUtc = orphan.SavedUtc,
                }).ToList(),
            };
        }

        /// <summary>
        /// Loads what a previous run left on disk. Session keys do not survive a restart,
        /// so every saved entry becomes an orphan matched by device + exe.
        /// </summary>
        public void ImportState(DuckingState state, DateTime nowUtc)
        {
            if (state == null)
            {
                return;
            }

            foreach (var entry in state.Entries ?? new List<DuckedEntry>())
            {
                if (entry != null && !DuckingPolicy.AreClose(entry.Expected, entry.Original))
                {
                    AddOrphan(entry.DeviceId, entry.ExeName, entry.Original, entry.Expected, nowUtc);
                }
            }

            foreach (var orphan in state.Orphans ?? new List<DuckingOrphan>())
            {
                if (orphan != null)
                {
                    AddOrphan(orphan.DeviceId, orphan.ExeName, orphan.Original, orphan.Expected, orphan.SavedUtc);
                }
            }

            Version++;
        }

        private void UpdateTrackedSession(
            DuckingSessionSnapshot session,
            DuckedEntry entry,
            bool shouldDuck,
            int levelPercent,
            List<DuckingAdjustment> adjustments)
        {
            if (!DuckingPolicy.AreClose(session.Volume, entry.Expected))
            {
                // Someone else (normally the user, with a slider) changed the volume.
                // Their value wins: stop managing this session and never restore over it.
                _entries.Remove(session.Key);
                if (shouldDuck)
                {
                    _overridden.Add(session.Key);
                }

                Version++;
                return;
            }

            float target;
            if (shouldDuck && session.CanDuck)
            {
                entry.IsRestoring = false;
                target = DuckingPolicy.DuckedVolume(entry.Original, levelPercent);
            }
            else
            {
                if (entry.IsRestoring && DuckingPolicy.AreClose(entry.Expected, entry.Original))
                {
                    // Restore finished.
                    _entries.Remove(session.Key);
                    Version++;
                    return;
                }

                entry.IsRestoring = true;
                target = entry.Original;
            }

            if (!DuckingPolicy.AreClose(entry.Target, target))
            {
                entry.Target = target;
                adjustments.Add(new DuckingAdjustment(session.Key, target));
                Version++;
            }
        }

        private void UpdateUntrackedSession(
            DuckingSessionSnapshot session,
            bool shouldDuck,
            int levelPercent,
            List<DuckingAdjustment> adjustments)
        {
            var orphan = FindOrphan(session);

            if (shouldDuck)
            {
                if (!session.CanDuck || session.IsMuted || _overridden.Contains(session.Key))
                {
                    return;
                }

                var original = session.Volume;
                if (orphan != null)
                {
                    // The app relaunched while still remembering our ducked volume.
                    original = orphan.Original;
                    _orphans.Remove(orphan);
                }

                if (original <= 0f)
                {
                    return;
                }

                Track(session, original, DuckingPolicy.DuckedVolume(original, levelPercent), isRestoring: false, adjustments);
                return;
            }

            if (orphan != null)
            {
                _orphans.Remove(orphan);
                Track(session, orphan.Original, orphan.Original, isRestoring: true, adjustments);
            }
        }

        private void Track(DuckingSessionSnapshot session, float original, float target, bool isRestoring, List<DuckingAdjustment> adjustments)
        {
            _entries[session.Key] = new DuckedEntry
            {
                Key = session.Key,
                DeviceId = session.DeviceId,
                ExeName = session.ExeName,
                Original = original,
                Expected = session.Volume,
                Target = target,
                IsRestoring = isRestoring,
            };

            if (!DuckingPolicy.AreClose(session.Volume, target))
            {
                adjustments.Add(new DuckingAdjustment(session.Key, target));
            }

            Version++;
        }

        // Only an app that still sits at the volume we left it at is ours to fix; if it
        // is anywhere else, the user (or the app) has set a volume since.
        private DuckingOrphan FindOrphan(DuckingSessionSnapshot session)
        {
            if (_orphans.Count == 0)
            {
                return null;
            }

            return _orphans.FirstOrDefault(orphan =>
                string.Equals(orphan.DeviceId, session.DeviceId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(orphan.ExeName, session.ExeName, StringComparison.Ordinal) &&
                DuckingPolicy.AreClose(orphan.Expected, session.Volume));
        }

        private void AddOrphan(string deviceId, string exeName, float original, float expected, DateTime savedUtc)
        {
            if (string.IsNullOrEmpty(exeName))
            {
                return;
            }

            // One orphan per device + exe: the newest wins, its original is the one to restore.
            _orphans.RemoveAll(orphan =>
                string.Equals(orphan.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(orphan.ExeName, exeName, StringComparison.Ordinal));
            _orphans.Add(new DuckingOrphan
            {
                DeviceId = deviceId ?? "",
                ExeName = exeName,
                Original = original,
                Expected = expected,
                SavedUtc = savedUtc,
            });
        }
    }
}
