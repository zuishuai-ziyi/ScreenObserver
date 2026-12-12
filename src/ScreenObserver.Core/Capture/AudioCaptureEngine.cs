using NAudio.CoreAudioApi;
using NAudio.Wave;
using ScreenObserver.Core.Encoding;
using ScreenObserver.Core.Logging;

namespace ScreenObserver.Core.Capture;

/// <summary>One block of PCM s16le audio handed to the encoder.</summary>
public sealed class AudioChunk
{
    public required byte[] Data { get; init; }
    public required int Length { get; init; }
    public required int SampleRate { get; init; }
    public required int Channels { get; init; }
    public required long TimestampQpc { get; init; }
}

/// <summary>
/// System loopback (WASAPI) + microphone (WaveIn) capture (PLN-001 §3.4).
/// Chunks are copied before handoff — NAudio reuses its buffers.
/// </summary>
public sealed class AudioCaptureEngine : IDisposable
{
    public event Action<AudioChunk>? SystemAudio;
    public event Action<AudioChunk>? MicAudio;
    public event Action<string>? AudioFailure;

    private readonly object _lock = new();
    private WasapiLoopbackCapture? _system;
    private WaveInEvent? _mic;
    private bool _stopping;
    private bool _disposed;

    /// <summary>Actual capture format of the running loopback stream (set once started).</summary>
    public AudioSourceFormat? SystemFormat { get; private set; }
    /// <summary>Actual capture format of the running mic stream (set once started).</summary>
    public AudioSourceFormat? MicFormat { get; private set; }

    /// <summary>Start system-sound loopback capture. Returns false when the mix format is unsupported.</summary>
    public bool StartSystem()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (_system != null) return true;
            try
            {
                var capture = new WasapiLoopbackCapture();
                var format = capture.WaveFormat;
                if (format.Encoding != WaveFormatEncoding.IeeeFloat || format.BitsPerSample != 32)
                {
                    // unexpected mix format — feed silence-free s16 passthrough is not possible
                    capture.Dispose();
                    OnFailure("audio: unsupported loopback mix format " + format);
                    return false;
                }

                var channels = format.Channels;
                var rate = format.SampleRate;
                capture.DataAvailable += (s, e) =>
                {
                    if (e.BytesRecorded <= 0) return;
                    var chunk = ConvertFloatToS16(e.Buffer, e.BytesRecorded, rate, channels);
                    if (chunk != null) SystemAudio?.Invoke(chunk);
                };
                capture.RecordingStopped += OnSystemStopped;
                _system = capture;
                SystemFormat = new AudioSourceFormat(rate, channels);
                _stopping = false; // fresh start: spontaneous restarts allowed again
                capture.StartRecording();
                return true;
            }
            catch (Exception ex)
            {
                OnFailure("audio: loopback start failed: " + ex.Message);
                return false;
            }
        }
    }

    private void OnSystemStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception != null)
        {
            OnFailure("audio: loopback stopped: " + e.Exception.Message);
            return;
        }
        if (_stopping) return; // intentional teardown in progress — do not restart

        // Device removed or default endpoint switched. This handler runs on the
        // capture thread that is exiting, so never dispose/restart in place: the
        // dead capture is owned by whoever nulls _system under the lock, and the
        // restart happens off this thread.
        var dead = sender as WasapiLoopbackCapture;
        lock (_lock)
        {
            if (!ReferenceEquals(_system, sender)) return; // someone else owns it
            _system = null;
        }
        Task.Run(() =>
        {
            try { dead?.Dispose(); } catch { }
            try { StartSystem(); }
            catch (Exception ex)
            {
                OnFailure("audio: loopback restart failed: " + ex.Message);
            }
        });
    }

    /// <summary>Start microphone capture at 48kHz/16bit/mono. Returns false when the device cannot open.</summary>
    public bool StartMic()
    {
        lock (_lock)
        {
            if (_disposed) return false;
            if (_mic != null) return true;
            try
            {
                var mic = new WaveInEvent
                {
                    WaveFormat = new WaveFormat(48000, 16, 1),
                    BufferMilliseconds = 50,
                    NumberOfBuffers = 3,
                };
                var format = mic.WaveFormat;
                mic.DataAvailable += (s, e) =>
                {
                    if (e.BytesRecorded <= 0) return;
                    var data = new byte[e.BytesRecorded];
                    Buffer.BlockCopy(e.Buffer, 0, data, 0, e.BytesRecorded);
                    MicAudio?.Invoke(new AudioChunk
                    {
                        Data = data,
                        Length = e.BytesRecorded,
                        SampleRate = format.SampleRate,
                        Channels = format.Channels,
                        TimestampQpc = Qpc.Now(),
                    });
                };
                mic.RecordingStopped += (s, e) =>
                {
                    if (e.Exception != null) OnFailure("audio: mic stopped: " + e.Exception.Message);
                };
                _mic = mic;
                MicFormat = new AudioSourceFormat(format.SampleRate, format.Channels);
                mic.StartRecording();
                return true;
            }
            catch (Exception ex)
            {
                OnFailure("audio: mic start failed: " + ex.Message);
                return false;
            }
        }
    }

    private static AudioChunk? ConvertFloatToS16(byte[] source, int byteCount, int rate, int channels)
    {
        var sampleCount = byteCount / 4;
        var data = new byte[sampleCount * 2];
        unsafe
        {
            fixed (byte* src = source)
            fixed (byte* dst = data)
            {
                var floats = (float*)src;
                var shorts = (short*)dst;
                for (var i = 0; i < sampleCount; i++)
                {
                    var v = floats[i];
                    if (v > 1f) v = 1f;
                    else if (v < -1f) v = -1f;
                    shorts[i] = (short)(v * 32767f);
                }
            }
        }
        return new AudioChunk
        {
            Data = data,
            Length = data.Length,
            SampleRate = rate,
            Channels = channels,
            TimestampQpc = Qpc.Now(),
        };
    }

    private void OnFailure(string reason)
    {
        Log.Warn(reason);
        AudioFailure?.Invoke(reason);
    }

    /// <summary>Stop both sources (segment pause/close). Formats are cleared so the next start re-probes.</summary>
    public void Stop()
    {
        StopSources();
    }

    public void Dispose()
    {
        _disposed = true;
        StopSources();
    }

    /// <summary>
    /// Stop and tear down both sources. The NAudio capture thread fires
    /// RecordingStopped on its way out, whose handler takes _lock, and Dispose()
    /// joins that same thread — so teardown must happen OUTSIDE the lock or the
    /// caller deadlocks (NAudio WasapiCapture captureThread.Join under lock).
    /// </summary>
    private void StopSources()
    {
        WasapiLoopbackCapture? system;
        WaveInEvent? mic;
        lock (_lock)
        {
            _stopping = true;
            system = _system;
            mic = _mic;
            _system = null;
            _mic = null;
            SystemFormat = null;
            MicFormat = null;
        }
        if (system != null)
        {
            try { system.StopRecording(); } catch { }
            try { system.Dispose(); } catch { }
        }
        if (mic != null)
        {
            try { mic.StopRecording(); } catch { }
            try { mic.Dispose(); } catch { }
        }
    }
}
