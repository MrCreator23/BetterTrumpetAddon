using EarTrumpet.Interop.MMDeviceAPI;
using Microsoft.Win32;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace EarTrumpet.Ducking
{
    /// <summary>
    /// Watches Windows' own communications ducking (Sound control panel → Communications).
    /// While a call stream is open Windows may already lower other apps; ducking on top of
    /// that would stack the two reductions, so the service holds off while this reports active.
    /// Uses the existing IAudioSessionManager2 / IAudioVolumeDuckNotification interop.
    /// </summary>
    internal sealed class WindowsCommunicationDuckingMonitor : IAudioVolumeDuckNotification
    {
        // HKCU\Software\Microsoft\Multimedia\Audio\UserDuckingPreference:
        // 0 mute, 1 reduce by 80% (default when missing), 2 reduce by 50%, 3 do nothing.
        private const string PreferenceKey = @"Software\Microsoft\Multimedia\Audio";
        private const string PreferenceValue = "UserDuckingPreference";
        private const int DoNothingPreference = 3;

        private readonly object _sync = new object();
        private readonly HashSet<string> _communicationSessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<IAudioSessionManager2> _managers = new List<IAudioSessionManager2>();
        private bool _isStarted;

        /// <summary>True while Windows reports an open communications stream and is set to duck.</summary>
        public bool IsWindowsDuckingActive
        {
            get
            {
                lock (_sync)
                {
                    if (_communicationSessions.Count == 0)
                    {
                        return false;
                    }
                }

                return ReadUserPreference() != DoNothingPreference;
            }
        }

        public void Start()
        {
            if (_isStarted)
            {
                return;
            }

            _isStarted = true;
            Register();
        }

        public void Stop()
        {
            if (!_isStarted)
            {
                return;
            }

            _isStarted = false;
            Unregister();
            lock (_sync)
            {
                _communicationSessions.Clear();
            }
        }

        /// <summary>Re-registers on every active render endpoint, e.g. after a device was plugged in.</summary>
        public void Refresh()
        {
            if (!_isStarted)
            {
                return;
            }

            Unregister();
            Register();
        }

        private void Register()
        {
            IMMDeviceEnumerator enumerator = null;
            try
            {
                enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                var devices = enumerator.EnumAudioEndpoints(EDataFlow.eRender, DeviceState.ACTIVE);
                var count = devices.GetCount();
                for (uint i = 0; i < count; i++)
                {
                    try
                    {
                        var device = devices.Item(i);
                        var manager = device.Activate<IAudioSessionManager2>();
                        // A null session id subscribes to every ducking notification on the endpoint.
                        manager.RegisterDuckNotification(null, this);
                        _managers.Add(manager);
                    }
                    catch (Exception ex)
                    {
                        Trace.WriteLine($"WindowsCommunicationDuckingMonitor register failed: {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"WindowsCommunicationDuckingMonitor enumerate failed: {ex.Message}");
            }
            finally
            {
                if (enumerator != null)
                {
                    Marshal.ReleaseComObject(enumerator);
                }
            }
        }

        private void Unregister()
        {
            foreach (var manager in _managers)
            {
                try
                {
                    manager.UnregisterDuckNotification(this);
                }
                catch (Exception ex)
                {
                    Trace.WriteLine($"WindowsCommunicationDuckingMonitor unregister failed: {ex.Message}");
                }
            }

            _managers.Clear();
        }

        private static int ReadUserPreference()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(PreferenceKey))
                {
                    var value = key?.GetValue(PreferenceValue);
                    return value is int preference ? preference : 1;
                }
            }
            catch
            {
                return 1;
            }
        }

        void IAudioVolumeDuckNotification.OnVolumeDuckNotification(string sessionID, uint countCommunicationSessions)
        {
            lock (_sync)
            {
                _communicationSessions.Add(sessionID ?? "");
            }

            Trace.WriteLine($"WindowsCommunicationDuckingMonitor duck ({countCommunicationSessions} communication sessions)");
        }

        void IAudioVolumeDuckNotification.OnVolumeUnduckNotification(string sessionID)
        {
            lock (_sync)
            {
                _communicationSessions.Remove(sessionID ?? "");
            }

            Trace.WriteLine("WindowsCommunicationDuckingMonitor unduck");
        }
    }
}
