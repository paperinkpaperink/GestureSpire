using MegaCrit.Sts2.Core.Logging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace GestureSpire.Runtime;

/// <summary>
/// Webcam capture through WinRT MediaCapture, keeping only the latest CPU-side BGRA frame.
/// Frame data arrives on a WinRT thread pool thread; consumers copy the snapshot out under a lock.
/// </summary>
internal sealed class CameraSource : IDisposable
{
    private readonly object _lock = new();
    private readonly SemaphoreSlim _frameSignal = new(0, 1);
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private byte[] _latest = Array.Empty<byte>();
    private int _width;
    private int _height;
    private long _sequence;
    private int _arrivals;
    private byte[] _scratch = Array.Empty<byte>();
    private bool _disposed;

    public int Width { get { lock (_lock) return _width; } }
    public int Height { get { lock (_lock) return _height; } }
    public long Sequence { get { lock (_lock) return _sequence; } }
    public int Arrivals => Volatile.Read(ref _arrivals);

    public async Task StartAsync()
    {
        var groups = await MediaFrameSourceGroup.FindAllAsync();
        if (groups.Count == 0)
        {
            throw new InvalidOperationException("No camera devices found");
        }

        Exception? lastError = null;
        MediaCapture? capture = null;
        MediaFrameSource? source = null;
        foreach (var group in groups)
        {
            MediaCapture? candidate = null;
            try
            {
                var settings = new MediaCaptureInitializationSettings
                {
                    SourceGroup = group,
                    SharingMode = MediaCaptureSharingMode.ExclusiveControl,
                    MemoryPreference = MediaCaptureMemoryPreference.Cpu,
                    StreamingCaptureMode = StreamingCaptureMode.Video,
                };
                candidate = new MediaCapture();
                await candidate.InitializeAsync(settings);
                MediaFrameSource? color = null;
                foreach (var s in candidate.FrameSources.Values)
                {
                    if (s.Info?.SourceKind == MediaFrameSourceKind.Color)
                    {
                        color = s;
                        break;
                    }
                }
                if (color == null)
                {
                    candidate.Dispose();
                    continue;
                }
                capture = candidate;
                source = color;
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                candidate?.Dispose();
            }
        }

        if (capture == null || source == null)
        {
            throw new InvalidOperationException("No usable color camera", lastError);
        }

        _capture = capture;
        LogCameraFormats(source);
        try
        {
            // Prefer an explicit 640x360 (or nearest) format at >= 24 fps; otherwise keep the default format.
            MediaFrameFormat? best = null;
            float bestScore = float.NegativeInfinity;
            foreach (var f in source.SupportedFormats)
            {
                var vf = f.VideoFormat;
                if (vf == null)
                {
                    continue;
                }
                float fps = f.FrameRate != null && f.FrameRate.Denominator > 0 ? (float)f.FrameRate.Numerator / f.FrameRate.Denominator : 0f;
                int w = (int)vf.Width;
                int h = (int)vf.Height;
                if (fps < 24f || w < 320 || h < 180 || w > 1280)
                {
                    continue;
                }
                float score = fps - MathF.Abs(w - 640) * 0.05f - MathF.Abs(h - 360) * 0.08f;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = f;
                }
            }
            if (best != null)
            {
                await source.SetFormatAsync(best);
                Log.Info($"[GestureSpire] camera format set: {best.VideoFormat?.Width}x{best.VideoFormat?.Height} @ {FormatFps(best)}");
            }
        }
        catch (Exception ex)
        {
            Log.Warn($"[GestureSpire] camera format selection skipped: {ex.Message}");
        }

        _reader = await capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
        _reader.FrameArrived += OnFrameArrived;
        var status = await _reader.StartAsync();
        if (status != MediaFrameReaderStartStatus.Success)
        {
            throw new InvalidOperationException($"Camera frame reader failed to start: {status}");
        }
        var cf = source.CurrentFormat;
        Log.Info($"[GestureSpire] camera reader started: {cf?.VideoFormat?.Width}x{cf?.VideoFormat?.Height} @ {FormatFps(cf)} subtype={cf?.Subtype}");
    }

    private static float FormatFps(MediaFrameFormat? f)
    {
        return f?.FrameRate != null && f.FrameRate.Denominator > 0 ? (float)f.FrameRate.Numerator / f.FrameRate.Denominator : 0f;
    }

    private static void LogCameraFormats(MediaFrameSource source)
    {
        try
        {
            var parts = new List<string>();
            foreach (var f in source.SupportedFormats)
            {
                parts.Add($"{f.VideoFormat?.Width}x{f.VideoFormat?.Height}@{FormatFps(f):F0}");
            }
            Log.Info($"[GestureSpire] camera formats ({parts.Count}): {string.Join(", ", parts)}");
        }
        catch
        {
            // Diagnostics only.
        }
    }

    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        try
        {
            using var frame = sender.TryAcquireLatestFrame();
            var bitmap = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (bitmap == null)
            {
                return;
            }
            using (bitmap)
            {
                int w = bitmap.PixelWidth;
                int h = bitmap.PixelHeight;
                int size = w * h * 4;
                if (size <= 0)
                {
                    return;
                }
                if (_scratch.Length != size)
                {
                    _scratch = new byte[size];
                }
                var buffer = new Windows.Storage.Streams.Buffer((uint)size);
                bitmap.CopyToBuffer(buffer);
                buffer.Length = (uint)size;
                using (var reader = DataReader.FromBuffer(buffer))
                {
                    reader.ReadBytes(_scratch);
                }
                Interlocked.Increment(ref _arrivals);
                lock (_lock)
                {
                    if (_disposed)
                    {
                        return;
                    }
                    if (_latest.Length != size)
                    {
                        _latest = new byte[size];
                    }
                    System.Buffer.BlockCopy(_scratch, 0, _latest, 0, size);
                    _width = w;
                    _height = h;
                    _sequence++;
                }
                try
                {
                    _frameSignal.Release();
                }
                catch (SemaphoreFullException)
                {
                    // A frame is already pending; the consumer only needs to know "something new arrived".
                }
            }
        }
        catch
        {
            // A dropped frame is harmless; the next one arrives shortly.
        }
    }

    /// <summary>Waits until a frame newer than <paramref name="lastSequence"/> has arrived (or the timeout elapses).
    /// Replaces polling with a short sleep so the processing loop is not slowed down by the OS timer granularity.</summary>
    public async Task WaitForNextFrameAsync(long lastSequence, int timeoutMs, CancellationToken ct)
    {
        if (Sequence != lastSequence)
        {
            return;
        }
        try
        {
            await _frameSignal.WaitAsync(timeoutMs, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Shutdown.
        }
    }

    /// <summary>Copies the newest frame into <paramref name="dst"/> (resized when needed).</summary>
    public bool TryCopyLatest(ref byte[] dst, out int width, out int height, out long sequence)
    {
        lock (_lock)
        {
            width = _width;
            height = _height;
            sequence = _sequence;
            int size = _latest.Length;
            if (size == 0)
            {
                return false;
            }
            if (dst.Length != size)
            {
                dst = new byte[size];
            }
            System.Buffer.BlockCopy(_latest, 0, dst, 0, size);
            return true;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
        }
        try
        {
            if (_reader != null)
            {
                _reader.FrameArrived -= OnFrameArrived;
                _reader.StopAsync().AsTask().Wait(1000);
                _reader.Dispose();
                _reader = null;
            }
            _capture?.Dispose();
            _capture = null;
        }
        catch
        {
            // Best effort shutdown.
        }
    }
}
