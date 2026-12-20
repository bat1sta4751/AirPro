using System.Runtime.InteropServices;
using AirPro.Core.Diagnostics;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace AirPro.Media.Audio;

/// <summary>
/// Ultra-low-latency Windows WASAPI shared-mode audio output for AirPlay audio streams.
/// Queries the Windows default audio endpoint's native mix sample rate (e.g. 48kHz / 44.1kHz / 96kHz)
/// and resamples AirPlay's 44.1kHz stereo float PCM in real time so audio works reliably on every
/// Windows sound card, USB headset, and HDMI monitor without format mismatch errors.
/// </summary>
public sealed class WasapiAudioPlayer : IDisposable
{
    private const int SourceSampleRate = 44100;

    private readonly object _lock = new();
    private MMDevice? _device;
    private WasapiPlayer? _wasapiPlayer;
    private BufferedWaveProvider? _buffer;
    private int _outputSampleRate = 48000;
    private int _outputChannels = 2;
    private float _volume = 1.0f;
    private bool _muted;
    private int _latencyMs = 35;
    private bool _started;
    private float _lastL;
    private float _lastR;
    private double _resamplePhase;
    private byte[] _scratchOut = Array.Empty<byte>();

    public double Volume
    {
        get => _volume;
        set => _volume = (float)Math.Clamp(value, 0.0, 1.0);
    }

    public bool Muted
    {
        get => _muted;
        set => _muted = value;
    }

    public bool IsRunning => _started;

    public void Start(int latencyMs = 35)
    {
        lock (_lock)
        {
            StopInternal();
            _latencyMs = Math.Clamp(latencyMs, 15, 150);
            _resamplePhase = 0;
            _lastL = 0;
            _lastR = 0;

            try
            {
                using var enumerator = new MMDeviceEnumerator();
                _device = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                _wasapiPlayer = new WasapiPlayerBuilder()
                    .WithDevice(_device)
                    .WithSharedMode()
                    .WithEventSync()
                    .WithLatency(_latencyMs)
                    .Build();

                var mix = _wasapiPlayer.OutputWaveFormat;
                _outputSampleRate = mix.SampleRate > 0 ? mix.SampleRate : 48000;
                _outputChannels = Math.Max(2, mix.Channels);

                var outFormat = WaveFormat.CreateIeeeFloatWaveFormat(_outputSampleRate, _outputChannels);
                var bufferDuration = TimeSpan.FromMilliseconds(Math.Max(300, _latencyMs * 5));
                _buffer = new BufferedWaveProvider(outFormat, bufferDuration)
                {
                    DiscardOnBufferOverflow = true,
                    ReadFully = true
                };

                _wasapiPlayer.Init(_buffer);
                _wasapiPlayer.Play();
                _started = true;
                AirProLogger.Info("WASAPI", $"Audio output started on '{_device.FriendlyName}' ({_outputSampleRate}Hz {_outputChannels}ch float, {_latencyMs}ms latency).");
            }
            catch (Exception ex)
            {
                AirProLogger.Warn("WASAPI", $"Failed to start WASAPI output: {ex.Message}");
                StopInternal();
            }
        }
    }

    public void SubmitPcm(float[] interleavedStereo44100) =>
        SubmitPcm(interleavedStereo44100.AsSpan());

    public void SubmitPcm(ReadOnlySpan<float> interleavedStereo44100)
    {
        if (!_started || _buffer == null || interleavedStereo44100.Length < 2)
            return;

        lock (_lock)
        {
            if (!_started || _buffer == null) return;

            double maxBufferedMs = Math.Max(110, _latencyMs * 3.5);
            if (_buffer.BufferedDuration.TotalMilliseconds > maxBufferedMs)
                _buffer.ClearBuffer();

            float gain = _muted ? 0f : _volume;
            int srcFrames = interleavedStereo44100.Length / 2;

            if (_outputSampleRate == SourceSampleRate && _outputChannels == 2)
            {
                int byteLen = interleavedStereo44100.Length * sizeof(float);
                if (_scratchOut.Length < byteLen)
                    _scratchOut = new byte[Math.Max(byteLen, 16384)];

                var dst = MemoryMarshal.Cast<byte, float>(_scratchOut.AsSpan(0, byteLen));
                for (int i = 0; i < interleavedStereo44100.Length; i++)
                    dst[i] = interleavedStereo44100[i] * gain;
                _buffer.AddSamples(_scratchOut, 0, byteLen);
                return;
            }

            // Linear interpolation resample from 44100Hz stereo -> device native sampleRate & channels
            double step = (double)SourceSampleRate / _outputSampleRate;
            int maxOutFrames = (int)Math.Ceiling((srcFrames - _resamplePhase) / step) + 2;
            int neededBytes = Math.Max(1, maxOutFrames) * _outputChannels * sizeof(float);
            if (_scratchOut.Length < neededBytes)
                _scratchOut = new byte[Math.Max(neededBytes, 16384)];

            var outFloats = MemoryMarshal.Cast<byte, float>(_scratchOut.AsSpan(0, neededBytes));
            if (_outputChannels > 2)
                outFloats.Clear();

            int outCount = 0;
            double pos = _resamplePhase;
            float lastL = _lastL;
            float lastR = _lastR;
            int outCh = _outputChannels;

            while (pos < srcFrames)
            {
                int idx = (int)pos;
                float frac = (float)(pos - idx);

                float l0 = idx == 0 ? lastL : interleavedStereo44100[(idx - 1) * 2];
                float r0 = idx == 0 ? lastR : interleavedStereo44100[(idx - 1) * 2 + 1];
                float l1 = interleavedStereo44100[idx * 2];
                float r1 = interleavedStereo44100[idx * 2 + 1];

                float l = (l0 + (l1 - l0) * frac) * gain;
                float r = (r0 + (r1 - r0) * frac) * gain;

                int baseOff = outCount * outCh;
                outFloats[baseOff] = l;
                outFloats[baseOff + 1] = r;
                outCount++;
                pos += step;
            }

            _resamplePhase = pos - srcFrames;
            _lastL = interleavedStereo44100[(srcFrames - 1) * 2];
            _lastR = interleavedStereo44100[(srcFrames - 1) * 2 + 1];

            if (outCount > 0)
                _buffer.AddSamples(_scratchOut, 0, outCount * outCh * sizeof(float));
        }
    }

    public void Stop()
    {
        lock (_lock)
        {
            StopInternal();
        }
    }

    private void StopInternal()
    {
        _started = false;
        try { _wasapiPlayer?.Stop(); } catch { }
        try { _wasapiPlayer?.Dispose(); } catch { }
        _wasapiPlayer = null;
        try { _device?.Dispose(); } catch { }
        _device = null;
        _buffer = null;
    }

    public void Dispose() => Stop();
}
