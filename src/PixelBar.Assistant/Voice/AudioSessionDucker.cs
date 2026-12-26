using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace PixelBar.Assistant.Voice;

/// <summary>
/// Smoothly lowers other Windows applications' audio session volume (NetEase Cloud Music,
/// QQ Music, Bilibili, Chrome, Spotify, games) while the smart speaker is listening or speaking,
/// and restores every session back to its exact original volume afterwards.
/// </summary>
public sealed class AudioSessionDucker : IDisposable
{
    private readonly object _lock = new();
    private readonly List<(AudioSessionControl Session, float OriginalVolume)> _ducked = new();
    private readonly int _ownPid = Environment.ProcessId;
    private bool _isDucked;

    public void Duck(float duckFactor = 0.18f)
    {
        duckFactor = Math.Clamp(duckFactor, 0.05f, 0.8f);
        lock (_lock)
        {
            if (_isDucked) return;
            _ducked.Clear();
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                using var device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                var sessions = device.AudioSessionManager.Sessions;
                for (int i = 0; i < sessions.Count; i++)
                {
                    var s = sessions[i];
                    try
                    {
                        if ((int)s.GetProcessID == _ownPid) continue;
                        if (s.State != AudioSessionState.AudioSessionStateActive) continue;
                        var vol = s.SimpleAudioVolume;
                        if (vol.Mute) continue;
                        float orig = vol.Volume;
                        if (orig <= 0.02f) continue;
                        vol.Volume = Math.Clamp(orig * duckFactor, 0.02f, orig);
                        _ducked.Add((s, orig));
                    }
                    catch
                    {
                        // Ignore protected/system sessions
                    }
                }
                _isDucked = true;
            }
            catch
            {
                // Best-effort ducking
            }
        }
    }

    public void Restore()
    {
        lock (_lock)
        {
            if (!_isDucked) return;
            _isDucked = false;
            foreach (var (session, orig) in _ducked)
            {
                try
                {
                    session.SimpleAudioVolume.Volume = orig;
                }
                catch { }
                finally
                {
                    try { session.Dispose(); } catch { }
                }
            }
            _ducked.Clear();
        }
    }

    public void Dispose() => Restore();
}
