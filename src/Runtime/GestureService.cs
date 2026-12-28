using System.Diagnostics;
using System.Numerics;
using GestureSpire.Vision;
using MegaCrit.Sts2.Core.Logging;

namespace GestureSpire.Runtime;

/// <summary>One processed camera frame (a snapshot handed from the worker loop to the main thread).</summary>
public sealed class HandSample
{
    public double Time;
    public bool Found;
    public int FrameWidth;
    public int FrameHeight;
    public float Confidence;
    public float Handedness;
    public float ProcessMs;
    public readonly Vector3[] Image = new Vector3[21];
    public readonly Vector3[] World = new Vector3[21];
}

/// <summary>
/// Background pipeline: camera capture -> mirror -> hand tracker -> latest sample.
/// Runs entirely on worker threads; the Godot main thread polls <see cref="TryTakeLatest"/>.
/// </summary>
internal sealed class GestureService : IDisposable
{
    private readonly CameraSource _camera = new();
    private readonly object _lock = new();
    private HandTracker? _tracker;
    private CancellationTokenSource? _cts;
    private Task? _loopTask;
    private HandSample? _pending;
    private byte[] _raw = Array.Empty<byte>();
    private byte[] _mirrored = Array.Empty<byte>();

    private volatile string _phase = "starting camera";
    private volatile string? _error;
    private volatile bool _ready;
    private volatile bool _disposed;
    private volatile bool _mirror = true;
    private volatile int _frameWidth;
    private volatile int _frameHeight;
    private long _processedFrames;
    private long _foundFrames;
    private float _fps;
    private float _camFps;
    private float _avgMs;

    public bool Ready => _ready;
    public string? Error => _error;
    public string Phase => _phase;
    public bool Mirror { get => _mirror; set => _mirror = value; }
    public int FrameWidth => _frameWidth;
    public int FrameHeight => _frameHeight;
    public long ProcessedFrames => Interlocked.Read(ref _processedFrames);
    public long FoundFrames => Interlocked.Read(ref _foundFrames);
    public float Fps => _fps;
    public float CamFps => _camFps;
    public float AvgMs => _avgMs;

    public void SetError(string message)
    {
        _error = message;
        _phase = "error";
    }

    public async Task StartAsync(byte[] palmModelBytes, byte[] handModelBytes)
    {
        try
        {
            _phase = "opening camera";
            await _camera.StartAsync().ConfigureAwait(false);
            _phase = "loading models";
            var tracker = await HandTracker.CreateFromBytesAsync(palmModelBytes, handModelBytes, TrackerDevice.Cpu).ConfigureAwait(false);
            tracker.LostFramesBeforeStop = 2;
            if (_disposed)
            {
                // Disposed while starting up (e.g. the user disabled gesture control): clean up.
                tracker.Dispose();
                _camera.Dispose();
                return;
            }
            _tracker = tracker;
            _phase = "running";
            _cts = new CancellationTokenSource();
            var token = _cts.Token;
            _loopTask = Task.Run(() => LoopAsync(token));
            _ready = true;
            Log.Info($"[GestureSpire] service ready: camera {_camera.Width}x{_camera.Height}");
        }
        catch (Exception ex)
        {
            _error = ex.Message;
            _phase = "error";
            Log.Error($"[GestureSpire] service start failed: {ex}");
        }
    }

    private async Task LoopAsync(CancellationToken ct)
    {
        var tracker = _tracker!;
        long lastSeq = -1;
        double windowStart = Now();
        int windowFrames = 0;
        int windowArrivals = _camera.Arrivals;
        double windowMs = 0;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                long seen = _camera.Sequence;
                if (seen == 0 || seen == lastSeq || !_camera.TryCopyLatest(ref _raw, out int w, out int h, out long seq))
                {
                    await _camera.WaitForNextFrameAsync(lastSeq, 50, ct).ConfigureAwait(false);
                    continue;
                }
                lastSeq = seq;
                int size = w * h * 4;
                if (_mirrored.Length != size)
                {
                    _mirrored = new byte[size];
                }
                if (_mirror)
                {
                    ImageOps.MirrorBgra(_raw, w, h, w * 4, _mirrored);
                }
                else
                {
                    System.Buffer.BlockCopy(_raw, 0, _mirrored, 0, size);
                }

                long sw = Stopwatch.GetTimestamp();
                var pred = await tracker.ProcessAsync(_mirrored, w, h).ConfigureAwait(false);
                double ms = Stopwatch.GetElapsedTime(sw).TotalMilliseconds;
                double now = Now();

                var sample = new HandSample
                {
                    Time = now,
                    Found = pred != null,
                    FrameWidth = w,
                    FrameHeight = h,
                    ProcessMs = (float)ms,
                };
                if (pred != null)
                {
                    sample.Confidence = pred.Confidence;
                    sample.Handedness = pred.Handedness;
                    Array.Copy(pred.Image, sample.Image, 21);
                    Array.Copy(pred.World, sample.World, 21);
                }
                lock (_lock)
                {
                    _pending = sample;
                }
                _frameWidth = w;
                _frameHeight = h;
                Interlocked.Increment(ref _processedFrames);
                if (pred != null)
                {
                    Interlocked.Increment(ref _foundFrames);
                }

                windowFrames++;
                windowMs += ms;
                double span = now - windowStart;
                if (span >= 1.0)
                {
                    _fps = (float)(windowFrames / span);
                    _avgMs = (float)(windowMs / Math.Max(1, windowFrames));
                    int arrivals = _camera.Arrivals;
                    _camFps = (float)((arrivals - windowArrivals) / span);
                    windowArrivals = arrivals;
                    windowFrames = 0;
                    windowMs = 0;
                    windowStart = now;
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                _error = ex.Message;
                Log.Error($"[GestureSpire] processing loop error: {ex}");
                try
                {
                    await Task.Delay(200, ct).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
            }
        }
    }

    public bool TryTakeLatest(out HandSample sample)
    {
        lock (_lock)
        {
            if (_pending == null)
            {
                sample = null!;
                return false;
            }
            sample = _pending;
            _pending = null;
            return true;
        }
    }

    public void DrainLatest()
    {
        lock (_lock)
        {
            _pending = null;
        }
    }

    public static double Now() => Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;

    public void Dispose()
    {
        _disposed = true;
        _ready = false;
        try
        {
            _cts?.Cancel();
            _loopTask?.Wait(1500);
        }
        catch
        {
            // Best effort shutdown.
        }
        try
        {
            _camera.Dispose();
        }
        catch
        {
            // Best effort shutdown.
        }
        try
        {
            _tracker?.Dispose();
        }
        catch
        {
            // Best effort shutdown.
        }
        _loopTask = null;
        _tracker = null;
    }
}
