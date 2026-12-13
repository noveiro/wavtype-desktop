using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WavType;

/// <summary>
/// Native Win32 <c>winmm.dll</c> audio capture (16 kHz mono 16-bit PCM) and non-blocking feedback sound player.
/// Zero third-party native DLLs — fully compatible with Windows 11 Smart App Control.
/// </summary>
public sealed class AudioEngine : IDisposable
{
    public const int CaptureSampleRate = 16_000;
    public const short CaptureChannels = 1;
    public const short CaptureBitsPerSample = 16;
    public const int CaptureBytesPerSecond = CaptureSampleRate * CaptureChannels * (CaptureBitsPerSample / 8);

    private const int FeedbackSampleRate = 44_100;
    private const int CaptureBufferCount = 12;
    private const int CaptureBufferMs = 50; // 50ms chunks = 1600 bytes for crisp stop/edit granularity
    private const int CaptureBufferBytes = (CaptureBytesPerSecond * CaptureBufferMs) / 1000;

    private const uint WAVE_MAPPER = 0xFFFF_FFFF;
    private const ushort WAVE_FORMAT_PCM = 1;
    private const uint CALLBACK_EVENT = 0x0005_0000;
    private const uint MMSYSERR_NOERROR = 0;
    private const uint MMSYSERR_BADDEVICEID = 2;
    private const uint MMSYSERR_NODRIVER = 6;
    private const uint WHDR_DONE = 0x0000_0001;
    private const uint WHDR_PREPARED = 0x0000_0002;

    private readonly object _stateLock = new();
    private readonly object _bufferLock = new();
    private readonly MemoryStream _mainPcm = new(65_536);
    private readonly MemoryStream _editPcm = new(32_768);

    private CaptureSession? _activeSession;
    private bool _isRecording;
    private bool _isEditing;
    private bool _disposed;

    private static readonly Lazy<DecodedWav?> CachedCancelWav = new(LoadEmbeddedCancelWav);

    public event Action<string>? ErrorOccurred;

    public bool IsRecording
    {
        get
        {
            lock (_stateLock)
            {
                return _isRecording;
            }
        }
    }

    public bool IsEditingSegment
    {
        get
        {
            lock (_bufferLock)
            {
                return _isEditing;
            }
        }
    }

    /// <summary>
    /// Enumerates Windows audio capture devices via <c>winmm.dll</c>, always placing "default" first.
    /// </summary>
    public static List<AudioDeviceInfo> ListInputDevices()
    {
        var list = new List<AudioDeviceInfo>
        {
            new("default", "Default System Microphone", true)
        };

        try
        {
            uint count = waveInGetNumDevs();
            var usedIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "default" };
            uint capsSize = (uint)Marshal.SizeOf<WAVEINCAPSW>();

            for (uint i = 0; i < count; i++)
            {
                uint res = waveInGetDevCapsW((IntPtr)i, out var caps, capsSize);
                if (res != MMSYSERR_NOERROR)
                {
                    continue;
                }

                var name = (caps.szPname ?? string.Empty).Trim();
                if (name.Length == 0)
                {
                    name = $"Microphone {i + 1}";
                }

                var id = usedIds.Contains(name) ? $"{name} (#{i + 1})" : name;
                usedIds.Add(id);
                list.Add(new AudioDeviceInfo(id, name, false));
            }
        }
        catch (Exception ex)
        {
            LogService.Log($"[AUDIO] Failed to enumerate capture devices: {ex.Message}");
        }

        return list;
    }

    /// <summary>
    /// Maps a saved <c>selectedDeviceId</c> (including "default", device name/id, or numeric index) to a WinMM waveIn device ID.
    /// Falls back to <c>WAVE_MAPPER</c> when the configured device is not present.
    /// </summary>
    public static uint ResolveWaveInDeviceId(string? deviceId, IReadOnlyList<AudioDeviceInfo> devices)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return WAVE_MAPPER;
        }

        var trimmed = deviceId.Trim();
        if (trimmed.Equals("default", StringComparison.OrdinalIgnoreCase))
        {
            return WAVE_MAPPER;
        }

        // Exact ID match (skip index 0 which is the synthetic "default" entry)
        for (int i = 1; i < devices.Count; i++)
        {
            if (devices[i].Id.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return (uint)(i - 1);
            }
        }

        // Exact Name match
        for (int i = 1; i < devices.Count; i++)
        {
            if (devices[i].Name.Equals(trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return (uint)(i - 1);
            }
        }

        // Explicit numeric or "winmm:<index>" ID
        var numericCandidate = trimmed.StartsWith("winmm:", StringComparison.OrdinalIgnoreCase)
            ? trimmed["winmm:".Length..]
            : trimmed;
        if (uint.TryParse(numericCandidate, out uint idx) && idx < (uint)Math.Max(0, devices.Count - 1))
        {
            return idx;
        }

        return WAVE_MAPPER;
    }

    /// <summary>
    /// Begins native 16 kHz mono 16-bit PCM capture immediately (~10–25 ms).
    /// Throws <see cref="TranscriptionException"/> with <see cref="FailureCode.MicError"/> if capture cannot open.
    /// </summary>
    public void Start(string? deviceId = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        lock (_stateLock)
        {
            if (_isRecording)
            {
                return;
            }

            lock (_bufferLock)
            {
                _mainPcm.SetLength(0);
                _editPcm.SetLength(0);
                _isEditing = false;
            }

            var devices = ListInputDevices();
            uint waveDeviceId = ResolveWaveInDeviceId(deviceId, devices);
            var session = OpenCaptureSession(waveDeviceId);

            _activeSession = session;
            _isRecording = true;
            session.StartThread();
        }
    }

    /// <summary>
    /// Stops recording, flushes remaining PCM buffers, releases the microphone, and returns a 16 kHz mono 16-bit WAV.
    /// Throws <see cref="TranscriptionException"/> (<see cref="FailureCode.MicError"/>) if zero samples were captured.
    /// </summary>
    public byte[] Stop()
    {
        CaptureSession? session;
        lock (_stateLock)
        {
            if (!_isRecording && _activeSession is null)
            {
                throw new TranscriptionException(
                    FailureCode.MicError,
                    "No audio samples captured. Microphone might be blocked, silent, or disabled.");
            }

            _isRecording = false;
            session = _activeSession;
            _activeSession = null;
        }

        if (session is not null)
        {
            session.StopAndJoin(cancel: false);
        }

        byte[] pcmBytes;
        lock (_bufferLock)
        {
            _isEditing = false;
            _editPcm.SetLength(0);
            pcmBytes = _mainPcm.ToArray();
            _mainPcm.SetLength(0);
        }

        if (pcmBytes.Length == 0)
        {
            throw new TranscriptionException(
                FailureCode.MicError,
                "No audio samples captured. Microphone might be blocked, silent, or disabled.");
        }

        return BuildWavFromPcm16(pcmBytes, CaptureSampleRate, CaptureChannels, CaptureBitsPerSample);
    }

    /// <summary>
    /// Immediately aborts recording, releases the microphone handle, and discards all captured buffers.
    /// Guaranteed NEVER to throw or raise <see cref="ErrorOccurred"/>, even when 0 samples were captured or when idle.
    /// </summary>
    public void Cancel()
    {
        CaptureSession? session;
        lock (_stateLock)
        {
            _isRecording = false;
            session = _activeSession;
            _activeSession = null;
        }

        if (session is not null)
        {
            try
            {
                session.StopAndJoin(cancel: true);
            }
            catch (Exception ex)
            {
                LogService.Log($"[AUDIO] Ignored error during cancel cleanup: {ex.Message}");
            }
        }

        lock (_bufferLock)
        {
            _isEditing = false;
            _mainPcm.SetLength(0);
            _editPcm.SetLength(0);
        }
    }

    /// <summary>
    /// Diverts incoming captured audio into a dedicated Shift-hold edit segment buffer.
    /// </summary>
    public void StartEditSegment()
    {
        lock (_bufferLock)
        {
            _editPcm.SetLength(0);
            _isEditing = true;
        }
    }

    /// <summary>
    /// Ends the active Shift-hold edit segment and returns its 16 kHz mono 16-bit WAV bytes,
    /// or <c>null</c> if no edit audio samples were captured.
    /// </summary>
    public byte[]? StopEditSegment()
    {
        byte[] editPcmBytes;
        lock (_bufferLock)
        {
            _isEditing = false;
            if (_editPcm.Length == 0)
            {
                return null;
            }
            editPcmBytes = _editPcm.ToArray();
            _editPcm.SetLength(0);
        }

        return BuildWavFromPcm16(editPcmBytes, CaptureSampleRate, CaptureChannels, CaptureBitsPerSample);
    }

    /// <summary>
    /// Appends raw 16 kHz mono 16-bit PCM bytes through the exact main/edit routing pipeline.
    /// Used internally by the capture loop and exposed for deterministic unit testing without a hardware microphone.
    /// </summary>
    public void AppendCapturedPcm(ReadOnlySpan<byte> pcmBytes)
    {
        if (pcmBytes.IsEmpty)
        {
            return;
        }

        lock (_bufferLock)
        {
            if (_isEditing)
            {
                _editPcm.Write(pcmBytes);
            }
            else
            {
                _mainPcm.Write(pcmBytes);
            }
        }
    }

    /// <summary>
    /// Plays a non-blocking feedback chime or embedded cancel WAV via <c>winmm.dll</c> <c>waveOut</c>, scaled by <paramref name="volumePct"/> (0–100).
    /// Returns immediately without blocking the caller thread and always releases native audio handles.
    /// </summary>
    public static void PlayFeedback(FeedbackSound sound, int volumePct)
    {
        int clampedVolume = Math.Clamp(volumePct, 0, 100);
        if (clampedVolume == 0)
        {
            return;
        }

        Task.Run(() =>
        {
            try
            {
                DecodedWav? audio = sound == FeedbackSound.Cancel
                    ? GetScaledCancelAudio(clampedVolume)
                    : new DecodedWav(
                        FeedbackSampleRate,
                        1,
                        16,
                        SynthesizeFeedbackPcm16(sound, clampedVolume, FeedbackSampleRate));

                if (audio is null || audio.PcmBytes.Length == 0)
                {
                    return;
                }

                PlayPcmBlocking(audio.PcmBytes, audio.SampleRate, audio.Channels, audio.BitsPerSample);
            }
            catch (Exception ex)
            {
                LogService.Log($"[AUDIO] Failed to play feedback sound '{sound}': {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Wraps raw PCM bytes in a canonical 44-byte RIFF/WAVE header (default 16 kHz, mono, 16-bit PCM).
    /// </summary>
    public static byte[] BuildWavFromPcm16(
        ReadOnlySpan<byte> pcmBytes,
        int sampleRate = CaptureSampleRate,
        short channels = CaptureChannels,
        short bitsPerSample = CaptureBitsPerSample)
    {
        int dataLength = pcmBytes.Length;
        short blockAlign = (short)(channels * (bitsPerSample / 8));
        int byteRate = sampleRate * blockAlign;
        var wav = new byte[44 + dataLength];

        Encoding.ASCII.GetBytes("RIFF", wav.AsSpan(0, 4));
        BitConverter.TryWriteBytes(wav.AsSpan(4, 4), (uint)(36 + dataLength));
        Encoding.ASCII.GetBytes("WAVE", wav.AsSpan(8, 4));
        Encoding.ASCII.GetBytes("fmt ", wav.AsSpan(12, 4));
        BitConverter.TryWriteBytes(wav.AsSpan(16, 4), 16u);
        BitConverter.TryWriteBytes(wav.AsSpan(20, 2), WAVE_FORMAT_PCM);
        BitConverter.TryWriteBytes(wav.AsSpan(22, 2), (ushort)channels);
        BitConverter.TryWriteBytes(wav.AsSpan(24, 4), (uint)sampleRate);
        BitConverter.TryWriteBytes(wav.AsSpan(28, 4), (uint)byteRate);
        BitConverter.TryWriteBytes(wav.AsSpan(32, 2), (ushort)blockAlign);
        BitConverter.TryWriteBytes(wav.AsSpan(34, 2), (ushort)bitsPerSample);
        Encoding.ASCII.GetBytes("data", wav.AsSpan(36, 4));
        BitConverter.TryWriteBytes(wav.AsSpan(40, 4), (uint)dataLength);

        if (dataLength > 0)
        {
            pcmBytes.CopyTo(wav.AsSpan(44));
        }

        return wav;
    }

    /// <summary>
    /// Synthesizes 16-bit mono PCM samples for WavType's feedback chimes, matching <c>audio-recorder.html</c>:
    /// Start = 880 Hz sine (0.15s); Stop = 660 Hz -> 523.25 Hz double sine chirp;
    /// Success = C6 (1046.5) -> E6 (1318.51) -> G6 (1567.98) ascending triad;
    /// Error = 180 Hz sawtooth buzz (0.35s).
    /// </summary>
    public static byte[] SynthesizeFeedbackPcm16(FeedbackSound sound, int volumePct, int sampleRate = FeedbackSampleRate)
    {
        int clampedVolume = Math.Clamp(volumePct, 0, 100);
        if (clampedVolume == 0)
        {
            return Array.Empty<byte>();
        }

        if (sound == FeedbackSound.Cancel)
        {
            var cancelAudio = GetScaledCancelAudio(clampedVolume);
            return cancelAudio?.PcmBytes ?? Array.Empty<byte>();
        }

        double volMultiplier = clampedVolume / 100.0;
        double totalDurationSeconds = sound switch
        {
            FeedbackSound.Start => 0.15,
            FeedbackSound.Stop => 0.21,
            FeedbackSound.Success => 0.24,
            FeedbackSound.Error => 0.35,
            _ => 0.0
        };

        int sampleCount = (int)Math.Ceiling(totalDurationSeconds * sampleRate);
        if (sampleCount <= 0)
        {
            return Array.Empty<byte>();
        }

        var mix = new double[sampleCount];

        switch (sound)
        {
            case FeedbackSound.Start:
                AddTone(mix, sampleRate, freqHz: 880.0, startSec: 0.0, durSec: 0.15, peakGain: 0.08 * volMultiplier, sawtooth: false);
                break;

            case FeedbackSound.Stop:
                AddTone(mix, sampleRate, freqHz: 660.0, startSec: 0.0, durSec: 0.08, peakGain: 0.06 * volMultiplier, sawtooth: false);
                AddTone(mix, sampleRate, freqHz: 523.25, startSec: 0.09, durSec: 0.12, peakGain: 0.06 * volMultiplier, sawtooth: false);
                break;

            case FeedbackSound.Success:
                AddTone(mix, sampleRate, freqHz: 1046.50, startSec: 0.0, durSec: 0.06, peakGain: 0.05 * volMultiplier, sawtooth: false);
                AddTone(mix, sampleRate, freqHz: 1318.51, startSec: 0.06, durSec: 0.06, peakGain: 0.05 * volMultiplier, sawtooth: false);
                AddTone(mix, sampleRate, freqHz: 1567.98, startSec: 0.12, durSec: 0.12, peakGain: 0.05 * volMultiplier, sawtooth: false);
                break;

            case FeedbackSound.Error:
                AddTone(mix, sampleRate, freqHz: 180.0, startSec: 0.0, durSec: 0.35, peakGain: 0.08 * volMultiplier, sawtooth: true);
                break;
        }

        var pcm = new byte[sampleCount * 2];
        for (int i = 0; i < sampleCount; i++)
        {
            double clamped = Math.Clamp(mix[i], -1.0, 1.0);
            short sample = clamped < 0
                ? (short)Math.Round(clamped * 32768.0)
                : (short)Math.Round(clamped * 32767.0);
            BitConverter.TryWriteBytes(pcm.AsSpan(i * 2, 2), sample);
        }

        return pcm;
    }

    /// <summary>
    /// Decodes a standard PCM RIFF/WAVE payload (handling arbitrary metadata chunks before <c>data</c>).
    /// </summary>
    public static DecodedWav? DecodePcmWav(ReadOnlySpan<byte> wavBytes)
    {
        if (wavBytes.Length < 44)
        {
            return null;
        }

        if (!wavBytes[..4].SequenceEqual("RIFF"u8) || !wavBytes.Slice(8, 4).SequenceEqual("WAVE"u8))
        {
            return null;
        }

        int offset = 12;
        ushort audioFormat = 0;
        short channels = 0;
        int sampleRate = 0;
        short bitsPerSample = 0;
        byte[]? dataBytes = null;

        while (offset + 8 <= wavBytes.Length)
        {
            var chunkId = wavBytes.Slice(offset, 4);
            uint chunkSize = BitConverter.ToUInt32(wavBytes.Slice(offset + 4, 4));
            int payloadStart = offset + 8;
            int available = Math.Min((int)Math.Min(chunkSize, int.MaxValue), wavBytes.Length - payloadStart);
            if (available < 0)
            {
                break;
            }

            if (chunkId.SequenceEqual("fmt "u8) && available >= 16)
            {
                audioFormat = BitConverter.ToUInt16(wavBytes.Slice(payloadStart, 2));
                channels = (short)BitConverter.ToUInt16(wavBytes.Slice(payloadStart + 2, 2));
                sampleRate = (int)BitConverter.ToUInt32(wavBytes.Slice(payloadStart + 4, 4));
                bitsPerSample = (short)BitConverter.ToUInt16(wavBytes.Slice(payloadStart + 14, 2));
            }
            else if (chunkId.SequenceEqual("data"u8))
            {
                dataBytes = wavBytes.Slice(payloadStart, available).ToArray();
            }

            long nextOffset = (long)payloadStart + chunkSize + (chunkSize & 1u);
            if (nextOffset <= offset || nextOffset > wavBytes.Length)
            {
                break;
            }
            offset = (int)nextOffset;
        }

        if (audioFormat != WAVE_FORMAT_PCM || channels <= 0 || sampleRate <= 0 || bitsPerSample != 16 || dataBytes is null)
        {
            return null;
        }

        return new DecodedWav(sampleRate, channels, bitsPerSample, dataBytes);
    }

    /// <summary>
    /// Scales a 16-bit signed little-endian PCM byte buffer by <paramref name="volumePct"/> (0–100).
    /// </summary>
    public static byte[] ScalePcm16(ReadOnlySpan<byte> pcmBytes, int volumePct)
    {
        int clamped = Math.Clamp(volumePct, 0, 100);
        if (clamped == 0 || pcmBytes.Length < 2)
        {
            return new byte[pcmBytes.Length];
        }

        if (clamped == 100)
        {
            return pcmBytes.ToArray();
        }

        double factor = clamped / 100.0;
        var scaled = new byte[pcmBytes.Length];
        int sampleCount = pcmBytes.Length / 2;
        for (int i = 0; i < sampleCount; i++)
        {
            short s = BitConverter.ToInt16(pcmBytes.Slice(i * 2, 2));
            int v = (int)Math.Round(s * factor);
            short outSample = (short)Math.Clamp(v, short.MinValue, short.MaxValue);
            BitConverter.TryWriteBytes(scaled.AsSpan(i * 2, 2), outSample);
        }

        return scaled;
    }

    private static void AddTone(
        double[] buffer,
        int sampleRate,
        double freqHz,
        double startSec,
        double durSec,
        double peakGain,
        bool sawtooth)
    {
        if (peakGain <= 0.0 || durSec <= 0.0)
        {
            return;
        }

        int startIdx = Math.Max(0, (int)Math.Round(startSec * sampleRate));
        int length = Math.Max(1, (int)Math.Round(durSec * sampleRate));
        int endIdx = Math.Min(buffer.Length, startIdx + length);

        // Web Audio exponentialRampToValueAtTime(0.001, start + dur)
        const double endGain = 0.001;
        double effectiveStartGain = Math.Max(peakGain, endGain);
        double fadeSamples = Math.Min(sampleRate * 0.002, length * 0.15); // 2ms anti-click ramp

        for (int i = startIdx; i < endIdx; i++)
        {
            int local = i - startIdx;
            double t = local / (double)sampleRate;
            double progress = Math.Clamp(t / durSec, 0.0, 1.0);

            double env = peakGain <= endGain
                ? peakGain * (1.0 - progress)
                : effectiveStartGain * Math.Pow(endGain / effectiveStartGain, progress);

            if (fadeSamples > 1.0)
            {
                if (local < fadeSamples)
                {
                    env *= local / fadeSamples;
                }
                else if (local > length - fadeSamples)
                {
                    env *= Math.Max(0.0, (length - local) / fadeSamples);
                }
            }

            double sample;
            if (sawtooth)
            {
                double phase = (freqHz * t) % 1.0;
                sample = (2.0 * phase) - 1.0;
            }
            else
            {
                sample = Math.Sin(2.0 * Math.PI * freqHz * t);
            }

            buffer[i] += sample * env;
        }
    }

    private static DecodedWav? LoadEmbeddedCancelWav()
    {
        try
        {
            var raw = AppConstants.ReadEmbeddedAssetBytes(AppConstants.CancelSoundResourceName);
            if (raw.Length == 0)
            {
                return null;
            }
            return DecodePcmWav(raw);
        }
        catch (Exception ex)
        {
            LogService.Log($"[AUDIO] Failed to decode embedded cancelled.wav: {ex.Message}");
            return null;
        }
    }

    private static DecodedWav? GetScaledCancelAudio(int volumePct)
    {
        var decoded = CachedCancelWav.Value;
        if (decoded is null)
        {
            return null;
        }

        var scaled = ScalePcm16(decoded.PcmBytes, volumePct);
        return decoded with { PcmBytes = scaled };
    }

    private static void PlayPcmBlocking(byte[] pcmBytes, int sampleRate, short channels, short bitsPerSample)
    {
        if (pcmBytes.Length == 0)
        {
            return;
        }

        var format = CreatePcmFormat(sampleRate, channels, bitsPerSample);
        using var doneEvent = new AutoResetEvent(false);
        IntPtr hWaveOut = IntPtr.Zero;
        GCHandle pcmPin = default;
        IntPtr hdrPtr = IntPtr.Zero;
        bool prepared = false;

        try
        {
            uint openRes = waveOutOpen(
                out hWaveOut,
                WAVE_MAPPER,
                ref format,
                doneEvent.SafeWaitHandle.DangerousGetHandle(),
                IntPtr.Zero,
                CALLBACK_EVENT);

            if (openRes != MMSYSERR_NOERROR || hWaveOut == IntPtr.Zero)
            {
                return;
            }

            pcmPin = GCHandle.Alloc(pcmBytes, GCHandleType.Pinned);
            int hdrSize = Marshal.SizeOf<WAVEHDR>();
            hdrPtr = Marshal.AllocHGlobal(hdrSize);

            var hdr = new WAVEHDR
            {
                lpData = pcmPin.AddrOfPinnedObject(),
                dwBufferLength = (uint)pcmBytes.Length,
                dwBytesRecorded = 0,
                dwUser = IntPtr.Zero,
                dwFlags = 0,
                dwLoops = 0,
                lpNext = IntPtr.Zero,
                reserved = IntPtr.Zero
            };
            Marshal.StructureToPtr(hdr, hdrPtr, false);

            uint prepRes = waveOutPrepareHeader(hWaveOut, hdrPtr, (uint)hdrSize);
            if (prepRes != MMSYSERR_NOERROR)
            {
                return;
            }
            prepared = true;

            doneEvent.Reset();
            uint writeRes = waveOutWrite(hWaveOut, hdrPtr, (uint)hdrSize);
            if (writeRes != MMSYSERR_NOERROR)
            {
                return;
            }

            double bytesPerSec = Math.Max(1.0, format.nAvgBytesPerSec);
            int expectedMs = (int)Math.Ceiling((pcmBytes.Length / bytesPerSec) * 1000.0);
            long deadline = Environment.TickCount64 + expectedMs + 2_000;

            while (Environment.TickCount64 < deadline)
            {
                var currentHdr = Marshal.PtrToStructure<WAVEHDR>(hdrPtr);
                if ((currentHdr.dwFlags & WHDR_DONE) != 0)
                {
                    break;
                }

                int remaining = (int)Math.Clamp(deadline - Environment.TickCount64, 1, 250);
                doneEvent.WaitOne(remaining);
            }
        }
        finally
        {
            if (hWaveOut != IntPtr.Zero)
            {
                if (prepared && hdrPtr != IntPtr.Zero)
                {
                    var currentHdr = Marshal.PtrToStructure<WAVEHDR>(hdrPtr);
                    if ((currentHdr.dwFlags & WHDR_DONE) == 0)
                    {
                        waveOutReset(hWaveOut);
                    }
                    waveOutUnprepareHeader(hWaveOut, hdrPtr, (uint)Marshal.SizeOf<WAVEHDR>());
                }
                waveOutClose(hWaveOut);
            }

            if (hdrPtr != IntPtr.Zero)
            {
                Marshal.FreeHGlobal(hdrPtr);
            }

            if (pcmPin.IsAllocated)
            {
                pcmPin.Free();
            }
        }
    }

    private CaptureSession OpenCaptureSession(uint requestedDeviceId)
    {
        var format = CreatePcmFormat(CaptureSampleRate, CaptureChannels, CaptureBitsPerSample);
        var dataEvent = new AutoResetEvent(false);
        var stopEvent = new ManualResetEventSlim(false);
        IntPtr hWaveIn = IntPtr.Zero;

        uint openRes = waveInOpen(
            out hWaveIn,
            requestedDeviceId,
            ref format,
            dataEvent.SafeWaitHandle.DangerousGetHandle(),
            IntPtr.Zero,
            CALLBACK_EVENT);

        // If a saved non-default device was unplugged, fall back cleanly to WAVE_MAPPER (matches { ideal: deviceId }).
        if (openRes != MMSYSERR_NOERROR &&
            requestedDeviceId != WAVE_MAPPER &&
            (openRes == MMSYSERR_BADDEVICEID || openRes == MMSYSERR_NODRIVER))
        {
            LogService.Log($"[AUDIO] Configured device {requestedDeviceId} unavailable (err={openRes}); falling back to default microphone.");
            openRes = waveInOpen(
                out hWaveIn,
                WAVE_MAPPER,
                ref format,
                dataEvent.SafeWaitHandle.DangerousGetHandle(),
                IntPtr.Zero,
                CALLBACK_EVENT);
        }

        if (openRes != MMSYSERR_NOERROR || hWaveIn == IntPtr.Zero)
        {
            dataEvent.Dispose();
            stopEvent.Dispose();
            throw new TranscriptionException(
                FailureCode.MicError,
                $"waveInOpen failed (error code {openRes}).");
        }

        var session = new CaptureSession(this, hWaveIn, dataEvent, stopEvent);
        try
        {
            session.PrepareAndStart();
            return session;
        }
        catch
        {
            session.AbortBeforeThreadStart();
            throw;
        }
    }

    private void RaiseRuntimeError(string message, CaptureSession sourceSession)
    {
        LogService.Log($"[AUDIO] Runtime capture error: {message}");
        lock (_stateLock)
        {
            if (ReferenceEquals(_activeSession, sourceSession))
            {
                _isRecording = false;
            }
        }
        try
        {
            ErrorOccurred?.Invoke(message);
        }
        catch
        {
            // Never let subscriber exceptions crash the capture thread.
        }
    }

    private static WAVEFORMATEX CreatePcmFormat(int sampleRate, short channels, short bitsPerSample)
    {
        ushort blockAlign = (ushort)(channels * (bitsPerSample / 8));
        return new WAVEFORMATEX
        {
            wFormatTag = WAVE_FORMAT_PCM,
            nChannels = (ushort)channels,
            nSamplesPerSec = (uint)sampleRate,
            nAvgBytesPerSec = (uint)(sampleRate * blockAlign),
            nBlockAlign = blockAlign,
            wBitsPerSample = (ushort)bitsPerSample,
            cbSize = 0
        };
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        Cancel();
        ErrorOccurred = null;
        _mainPcm.Dispose();
        _editPcm.Dispose();
    }

    public sealed record DecodedWav(int SampleRate, short Channels, short BitsPerSample, byte[] PcmBytes);

    private sealed class CaptureSession
    {
        private readonly AudioEngine _owner;
        private readonly IntPtr _hWaveIn;
        private readonly AutoResetEvent _dataEvent;
        private readonly ManualResetEventSlim _stopEvent;
        private readonly BufferSlot[] _slots = new BufferSlot[CaptureBufferCount];
        private readonly int _hdrSize = Marshal.SizeOf<WAVEHDR>();

        private readonly object _eventLock = new();
        private Thread? _thread;
        private volatile bool _stopRequested;
        private volatile bool _cancelRequested;
        private bool _cleanedUp;
        private bool _eventsDisposed;

        public CaptureSession(AudioEngine owner, IntPtr hWaveIn, AutoResetEvent dataEvent, ManualResetEventSlim stopEvent)
        {
            _owner = owner;
            _hWaveIn = hWaveIn;
            _dataEvent = dataEvent;
            _stopEvent = stopEvent;
        }

        public void PrepareAndStart()
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                var managed = new byte[CaptureBufferBytes];
                var pin = GCHandle.Alloc(managed, GCHandleType.Pinned);
                var hdrPtr = Marshal.AllocHGlobal(_hdrSize);

                var hdr = new WAVEHDR
                {
                    lpData = pin.AddrOfPinnedObject(),
                    dwBufferLength = (uint)managed.Length,
                    dwBytesRecorded = 0,
                    dwUser = (IntPtr)i,
                    dwFlags = 0,
                    dwLoops = 0,
                    lpNext = IntPtr.Zero,
                    reserved = IntPtr.Zero
                };
                Marshal.StructureToPtr(hdr, hdrPtr, false);

                _slots[i] = new BufferSlot(managed, pin, hdrPtr);

                uint prepRes = waveInPrepareHeader(_hWaveIn, hdrPtr, (uint)_hdrSize);
                if (prepRes != MMSYSERR_NOERROR)
                {
                    throw new TranscriptionException(
                        FailureCode.MicError,
                        $"waveInPrepareHeader failed (error code {prepRes}).");
                }
                _slots[i].Prepared = true;

                uint addRes = waveInAddBuffer(_hWaveIn, hdrPtr, (uint)_hdrSize);
                if (addRes != MMSYSERR_NOERROR)
                {
                    throw new TranscriptionException(
                        FailureCode.MicError,
                        $"waveInAddBuffer failed (error code {addRes}).");
                }
            }

            uint startRes = waveInStart(_hWaveIn);
            if (startRes != MMSYSERR_NOERROR)
            {
                throw new TranscriptionException(
                    FailureCode.MicError,
                    $"waveInStart failed (error code {startRes}).");
            }
        }

        public void StartThread()
        {
            _thread = new Thread(RunLoop)
            {
                Name = "WavType-WaveIn",
                IsBackground = true,
                Priority = ThreadPriority.AboveNormal
            };
            _thread.Start();
        }

        public void StopAndJoin(bool cancel)
        {
            if (cancel)
            {
                _cancelRequested = true;
            }
            _stopRequested = true;
            lock (_eventLock)
            {
                if (!_eventsDisposed)
                {
                    _stopEvent.Set();
                }
            }

            if (_thread is not null && _thread.IsAlive && Thread.CurrentThread != _thread)
            {
                _thread.Join(TimeSpan.FromSeconds(2));
            }
        }

        public void AbortBeforeThreadStart()
        {
            _cancelRequested = true;
            _stopRequested = true;
            CleanupResources();
        }

        private void RunLoop()
        {
            var waitHandles = new WaitHandle[] { _dataEvent, _stopEvent.WaitHandle };
            try
            {
                while (!_stopRequested)
                {
                    WaitHandle.WaitAny(waitHandles, 100);
                    DrainCompletedBuffers(resubmit: !_stopRequested);
                }
            }
            catch (Exception ex)
            {
                if (!_cancelRequested)
                {
                    _owner.RaiseRuntimeError($"Audio capture loop error: {ex.Message}", this);
                }
            }
            finally
            {
                CleanupResources();
            }
        }

        private void DrainCompletedBuffers(bool resubmit)
        {
            for (int i = 0; i < _slots.Length; i++)
            {
                var slot = _slots[i];
                if (slot is null || slot.HeaderPtr == IntPtr.Zero)
                {
                    continue;
                }

                var hdr = Marshal.PtrToStructure<WAVEHDR>(slot.HeaderPtr);
                if ((hdr.dwFlags & WHDR_DONE) == 0)
                {
                    continue;
                }

                if (!_cancelRequested && hdr.dwBytesRecorded > 0)
                {
                    int count = (int)Math.Min(hdr.dwBytesRecorded, (uint)slot.Buffer.Length);
                    _owner.AppendCapturedPcm(slot.Buffer.AsSpan(0, count));
                }

                if (resubmit && !_stopRequested)
                {
                    hdr.dwBytesRecorded = 0;
                    hdr.dwFlags &= ~WHDR_DONE;
                    Marshal.StructureToPtr(hdr, slot.HeaderPtr, false);

                    uint addRes = waveInAddBuffer(_hWaveIn, slot.HeaderPtr, (uint)_hdrSize);
                    if (addRes != MMSYSERR_NOERROR && !_stopRequested && !_cancelRequested)
                    {
                        _stopRequested = true;
                        _owner.RaiseRuntimeError($"Microphone disconnected or stopped responding (error code {addRes}).", this);
                        return;
                    }
                }
            }
        }

        private void CleanupResources()
        {
            if (_cleanedUp)
            {
                return;
            }
            _cleanedUp = true;

            try
            {
                // waveInReset stops capture and immediately returns all queued buffers (including the active partial buffer).
                waveInReset(_hWaveIn);

                if (!_cancelRequested)
                {
                    DrainCompletedBuffers(resubmit: false);
                }

                for (int i = 0; i < _slots.Length; i++)
                {
                    var slot = _slots[i];
                    if (slot is null)
                    {
                        continue;
                    }
                    if (slot.Prepared && slot.HeaderPtr != IntPtr.Zero)
                    {
                        waveInUnprepareHeader(_hWaveIn, slot.HeaderPtr, (uint)_hdrSize);
                        slot.Prepared = false;
                    }
                }

                waveInClose(_hWaveIn);
            }
            catch (Exception ex)
            {
                LogService.Log($"[AUDIO] waveIn cleanup exception: {ex.Message}");
            }
            finally
            {
                for (int i = 0; i < _slots.Length; i++)
                {
                    var slot = _slots[i];
                    if (slot is null)
                    {
                        continue;
                    }
                    if (slot.HeaderPtr != IntPtr.Zero)
                    {
                        Marshal.FreeHGlobal(slot.HeaderPtr);
                        slot.HeaderPtr = IntPtr.Zero;
                    }
                    if (slot.Pin.IsAllocated)
                    {
                        slot.Pin.Free();
                    }
                    _slots[i] = null!;
                }

                lock (_eventLock)
                {
                    if (!_eventsDisposed)
                    {
                        _eventsDisposed = true;
                        _dataEvent.Dispose();
                        _stopEvent.Dispose();
                    }
                }
            }
        }

        private sealed class BufferSlot
        {
            public byte[] Buffer { get; }
            public GCHandle Pin { get; }
            public IntPtr HeaderPtr { get; set; }
            public bool Prepared { get; set; }

            public BufferSlot(byte[] buffer, GCHandle pin, IntPtr headerPtr)
            {
                Buffer = buffer;
                Pin = pin;
                HeaderPtr = headerPtr;
            }
        }
    }

    #region WinMM P/Invoke

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEFORMATEX
    {
        public ushort wFormatTag;
        public ushort nChannels;
        public uint nSamplesPerSec;
        public uint nAvgBytesPerSec;
        public ushort nBlockAlign;
        public ushort wBitsPerSample;
        public ushort cbSize;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct WAVEHDR
    {
        public IntPtr lpData;
        public uint dwBufferLength;
        public uint dwBytesRecorded;
        public IntPtr dwUser;
        public uint dwFlags;
        public uint dwLoops;
        public IntPtr lpNext;
        public IntPtr reserved;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1, CharSet = CharSet.Unicode)]
    private struct WAVEINCAPSW
    {
        public ushort wMid;
        public ushort wPid;
        public uint vDriverVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szPname;
        public uint dwFormats;
        public ushort wChannels;
        public ushort wReserved1;
    }

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveInGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, SetLastError = false)]
    private static extern uint waveInGetDevCapsW(IntPtr uDeviceID, out WAVEINCAPSW pwic, uint cbwic);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveInOpen(
        out IntPtr phwi,
        uint uDeviceID,
        ref WAVEFORMATEX pwfx,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveInPrepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveInUnprepareHeader(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveInAddBuffer(IntPtr hwi, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveInStart(IntPtr hwi);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveInReset(IntPtr hwi);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveInClose(IntPtr hwi);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveOutOpen(
        out IntPtr phwo,
        uint uDeviceID,
        ref WAVEFORMATEX pwfx,
        IntPtr dwCallback,
        IntPtr dwInstance,
        uint fdwOpen);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveOutPrepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveOutUnprepareHeader(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveOutWrite(IntPtr hwo, IntPtr pwh, uint cbwh);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveOutReset(IntPtr hwo);

    [DllImport("winmm.dll", SetLastError = false)]
    private static extern uint waveOutClose(IntPtr hwo);

    #endregion
}
