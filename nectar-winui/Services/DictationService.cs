using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Nectar.WinUI.Services;

/// <summary>
/// Pure PCM/WAV encoding and normalized RMS audio-level helpers for Push-to-Talk Island Dictation.
/// </summary>
public static class DictationAudioMath
{
    public const int SampleRateHz = 16000;
    public const short Channels = 1;
    public const short BitsPerSample = 16;

    /// <summary>
    /// Computes a normalized [0.0..1.0] visual amplitude from 16-bit signed PCM samples
    /// for driving the Island's 180Hz monochrome waveform.
    /// </summary>
    public static double ComputeNormalizedRms(ReadOnlySpan<byte> pcm16Le)
    {
        int sampleCount = pcm16Le.Length / 2;
        if (sampleCount == 0) return 0.0;

        double sumSq = 0.0;
        for (int i = 0; i < sampleCount; i++)
        {
            short s = (short)(pcm16Le[i * 2] | (pcm16Le[(i * 2) + 1] << 8));
            double norm = s / 32768.0;
            sumSq += norm * norm;
        }

        double rms = Math.Sqrt(sumSq / sampleCount);
        // Gentle perceptual boost so normal speech sits comfortably in [0.15..0.95]
        return Math.Clamp(Math.Sqrt(rms * 3.5), 0.0, 1.0);
    }

    /// <summary>
    /// Wraps raw 16kHz 16-bit mono PCM bytes in a standard 44-byte RIFF/WAVE container.
    /// </summary>
    public static byte[] BuildWavBytes(ReadOnlySpan<byte> pcm16Le)
    {
        int dataLen = pcm16Le.Length;
        int byteRate = SampleRateHz * Channels * (BitsPerSample / 8);
        short blockAlign = (short)(Channels * (BitsPerSample / 8));
        byte[] wav = new byte[44 + dataLen];

        using var ms = new MemoryStream(wav);
        using var bw = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true);
        bw.Write("RIFF"u8);
        bw.Write(36 + dataLen);
        bw.Write("WAVE"u8);
        bw.Write("fmt "u8);
        bw.Write(16); // PCM chunk size
        bw.Write((short)1); // PCM format
        bw.Write(Channels);
        bw.Write(SampleRateHz);
        bw.Write(byteRate);
        bw.Write(blockAlign);
        bw.Write(BitsPerSample);
        bw.Write("data"u8);
        bw.Write(dataLen);
        pcm16Le.CopyTo(wav.AsSpan(44));
        return wav;
    }

    public static string NormalizeEndpoint(string? configuredUrl)
    {
        return TryNormalizeLocalEndpoint(configuredUrl, out string normalized)
            ? normalized
            : "http://127.0.0.1:8178/inference";
    }

    public static bool TryNormalizeLocalEndpoint(string? configuredUrl, out string normalized)
    {
        string raw = string.IsNullOrWhiteSpace(configuredUrl)
            ? "http://127.0.0.1:8178/inference"
            : configuredUrl.Trim().TrimEnd('/');
        if (Uri.TryCreate(raw, UriKind.Absolute, out var uri)
            && (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            && uri.IsLoopback)
        {
            normalized = uri.AbsoluteUri.TrimEnd('/');
            return true;
        }
        normalized = string.Empty;
        return false;
    }
}

/// <summary>
/// Local-first Push-to-Talk Island Dictation service (whisper.cpp / Parakeet local HTTP server).
/// Captures 16kHz mono PCM directly via winmm.dll waveIn with zero external NuGet dependencies,
/// emits live monochrome waveform amplitude events, and posts WAV audio to the local STT server.
/// </summary>
public sealed class DictationService : IDisposable
{
    private const int BufferCount = 3;
    private const int BufferBytes = 3200; // 100ms @ 16kHz 16-bit mono
    private const uint CALLBACK_FUNCTION = 0x00030000;
    private const uint WIM_DATA = 0x3C0;

    private readonly object _sync = new();
    private readonly HttpClient _http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromSeconds(15) };
    private MemoryStream? _pcmBuffer;
    private IntPtr _hWaveIn;
    private WaveInProc? _callback;
    private GCHandle _callbackPin;
    private readonly List<(GCHandle DataPin, IntPtr HeaderPtr)> _buffers = [];
    private volatile bool _isRecording;
    private volatile bool _disposed;

    public string EndpointUrl { get; set; } = "http://127.0.0.1:8178/inference";
    public bool IsRecording => _isRecording;

    public event EventHandler<double>? AmplitudeChanged;
    public event EventHandler<string>? StatusChanged;

    public bool StartRecording()
    {
        lock (_sync)
        {
            if (_disposed || _isRecording) return false;

            _pcmBuffer = new MemoryStream(64 * 1024);
            _callback = OnWaveInCallback;
            _callbackPin = GCHandle.Alloc(_callback);

            var fmt = new WAVEFORMATEX
            {
                wFormatTag = 1,
                nChannels = DictationAudioMath.Channels,
                nSamplesPerSec = DictationAudioMath.SampleRateHz,
                wBitsPerSample = DictationAudioMath.BitsPerSample,
                nBlockAlign = (short)(DictationAudioMath.Channels * (DictationAudioMath.BitsPerSample / 8)),
                nAvgBytesPerSec = DictationAudioMath.SampleRateHz * DictationAudioMath.Channels * (DictationAudioMath.BitsPerSample / 8)
            };

            int res = waveInOpen(out _hWaveIn, unchecked((uint)-1), ref fmt, _callback, IntPtr.Zero, CALLBACK_FUNCTION);
            if (res != 0 || _hWaveIn == IntPtr.Zero)
            {
                CleanupCaptureLocked();
                StatusChanged?.Invoke(this, "Microphone unavailable");
                return false;
            }

            _isRecording = true;
            for (int i = 0; i < BufferCount; i++)
            {
                byte[] data = new byte[BufferBytes];
                var dataPin = GCHandle.Alloc(data, GCHandleType.Pinned);
                var hdr = new WAVEHDR
                {
                    lpData = dataPin.AddrOfPinnedObject(),
                    dwBufferLength = (uint)BufferBytes
                };
                IntPtr hdrPtr = Marshal.AllocHGlobal(Marshal.SizeOf<WAVEHDR>());
                Marshal.StructureToPtr(hdr, hdrPtr, false);
                waveInPrepareHeader(_hWaveIn, hdrPtr, (uint)Marshal.SizeOf<WAVEHDR>());
                waveInAddBuffer(_hWaveIn, hdrPtr, (uint)Marshal.SizeOf<WAVEHDR>());
                _buffers.Add((dataPin, hdrPtr));
            }

            waveInStart(_hWaveIn);
            StatusChanged?.Invoke(this, "Listening...");
            return true;
        }
    }

    public async Task<(bool Ok, string TextOrError)> StopAndTranscribeAsync(CancellationToken ct = default)
    {
        IntPtr hWaveToStop;
        lock (_sync)
        {
            if (!_isRecording) return (false, "Not recording");
            _isRecording = false;
            hWaveToStop = _hWaveIn;
        }

        // Stop & reset OUTSIDE _sync to avoid deadlocking with OnWaveInCallback on the WinMM driver thread.
        if (hWaveToStop != IntPtr.Zero)
        {
            try { waveInStop(hWaveToStop); } catch { }
            try { waveInReset(hWaveToStop); } catch { }
        }

        byte[] pcm;
        lock (_sync)
        {
            pcm = _pcmBuffer?.ToArray() ?? Array.Empty<byte>();
            CleanupCaptureLocked();
        }

        AmplitudeChanged?.Invoke(this, 0.0);
        if (pcm.Length < 1600)
        {
            return (false, "Recording too short");
        }

        StatusChanged?.Invoke(this, "Transcribing...");
        try
        {
            byte[] wav = DictationAudioMath.BuildWavBytes(pcm);
            if (!DictationAudioMath.TryNormalizeLocalEndpoint(EndpointUrl, out string url))
            {
                return (false, "Local STT endpoint must be a loopback http/https URL");
            }
            using var form = new MultipartFormDataContent();
            using var fileContent = new ByteArrayContent(wav);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(fileContent, "file", "dictation.wav");
            form.Add(new StringContent("json"), "response_format");

            using var resp = await _http.PostAsync(url, form, ct);
            if (!resp.IsSuccessStatusCode)
            {
                return (false, $"Local STT server returned HTTP {(int)resp.StatusCode} ({url})");
            }

            string body = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(body);
            string? text = doc.RootElement.TryGetProperty("text", out var tEl) ? tEl.GetString()?.Trim() : null;
            if (string.IsNullOrWhiteSpace(text))
            {
                return (false, "No speech recognized");
            }

            StatusChanged?.Invoke(this, "Transcribed");
            return (true, text);
        }
        catch (Exception ex)
        {
            return (false, $"Local Whisper/Parakeet unreachable ({DictationAudioMath.NormalizeEndpoint(EndpointUrl)}): {ex.Message}");
        }
    }

    private void OnWaveInCallback(IntPtr hwi, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2)
    {
        if (uMsg != WIM_DATA || !_isRecording || dwParam1 == IntPtr.Zero) return;
        try
        {
            var hdr = Marshal.PtrToStructure<WAVEHDR>(dwParam1);
            int recorded = (int)hdr.dwBytesRecorded;
            if (recorded > 0 && hdr.lpData != IntPtr.Zero)
            {
                byte[] chunk = new byte[recorded];
                Marshal.Copy(hdr.lpData, chunk, 0, recorded);
                lock (_sync)
                {
                    if (_isRecording && _pcmBuffer is not null && _pcmBuffer.Length < 2 * 1024 * 1024)
                    {
                        _pcmBuffer.Write(chunk, 0, chunk.Length);
                    }
                }
                double rms = DictationAudioMath.ComputeNormalizedRms(chunk);
                AmplitudeChanged?.Invoke(this, rms);
            }
            lock (_sync)
            {
                if (_isRecording && _hWaveIn != IntPtr.Zero)
                {
                    waveInAddBuffer(_hWaveIn, dwParam1, (uint)Marshal.SizeOf<WAVEHDR>());
                }
            }
        }
        catch { }
    }

    private void CleanupCaptureLocked()
    {
        bool allClosed = true;
        if (_hWaveIn != IntPtr.Zero)
        {
            var remaining = new List<(GCHandle DataPin, IntPtr HeaderPtr)>();
            foreach (var item in _buffers)
            {
                int unprep = -1;
                try { unprep = waveInUnprepareHeader(_hWaveIn, item.HeaderPtr, (uint)Marshal.SizeOf<WAVEHDR>()); } catch { }
                if (unprep == 0)
                {
                    try { Marshal.FreeHGlobal(item.HeaderPtr); } catch { }
                    if (item.DataPin.IsAllocated) item.DataPin.Free();
                }
                else
                {
                    allClosed = false;
                    remaining.Add(item);
                }
            }
            _buffers.Clear();
            _buffers.AddRange(remaining);

            int closeRes = -1;
            try { closeRes = waveInClose(_hWaveIn); } catch { }
            if (closeRes == 0)
            {
                _hWaveIn = IntPtr.Zero;
            }
            else
            {
                allClosed = false;
            }
        }
        if (allClosed)
        {
            if (_callbackPin.IsAllocated) _callbackPin.Free();
            _callback = null;
        }
        _pcmBuffer?.Dispose();
        _pcmBuffer = null;
    }

    public void Dispose()
    {
        IntPtr hWaveToStop;
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _isRecording = false;
            hWaveToStop = _hWaveIn;
        }
        if (hWaveToStop != IntPtr.Zero)
        {
            try { waveInStop(hWaveToStop); } catch { }
            try { waveInReset(hWaveToStop); } catch { }
        }
        lock (_sync)
        {
            CleanupCaptureLocked();
        }
        _http.Dispose();
    }

    private delegate void WaveInProc(IntPtr hwi, uint uMsg, IntPtr dwInstance, IntPtr dwParam1, IntPtr dwParam2);

    [StructLayout(LayoutKind.Sequential)]
    private struct WAVEFORMATEX
    {
        public short wFormatTag;
        public short nChannels;
        public int nSamplesPerSec;
        public int nAvgBytesPerSec;
        public short nBlockAlign;
        public short wBitsPerSample;
        public short cbSize;
    }

    [StructLayout(LayoutKind.Sequential)]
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

    [DllImport("winmm.dll")]
    private static extern int waveInOpen(out IntPtr hWaveIn, uint uDeviceID, ref WAVEFORMATEX lpFormat, WaveInProc dwCallback, IntPtr dwInstance, uint fdwOpen);

    [DllImport("winmm.dll")]
    private static extern int waveInPrepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern int waveInUnprepareHeader(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern int waveInAddBuffer(IntPtr hWaveIn, IntPtr lpWaveInHdr, uint uSize);

    [DllImport("winmm.dll")]
    private static extern int waveInStart(IntPtr hWaveIn);

    [DllImport("winmm.dll")]
    private static extern int waveInStop(IntPtr hWaveIn);

    [DllImport("winmm.dll")]
    private static extern int waveInReset(IntPtr hWaveIn);

    [DllImport("winmm.dll")]
    private static extern int waveInClose(IntPtr hWaveIn);
}
