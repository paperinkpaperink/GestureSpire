using System.Diagnostics;
using System.Numerics;
using Windows.AI.MachineLearning;
using Windows.Storage;
using Windows.Storage.Streams;

namespace GestureSpire.Vision;

public enum TrackerDevice
{
    Cpu,
    Gpu,
}

public sealed class TrackingStats
{
    public bool UsedPalmDetector;
    public float PalmScore;
    public float HandConfidence;
    public float PalmMs;
    public float HandMs;
    public int LostFrames;
    public float RawPalmMax;
    public int Candidates;
}

/// <summary>
/// Two-stage hand tracker running Windows ML (ONNX Runtime) sessions on the MediaPipe palm detector
/// and hand landmark models. Not thread-safe: call ProcessAsync from a single processing loop.
/// </summary>
public sealed class HandTracker : IDisposable
{
    private static readonly long[] PalmShape = { 1, PalmDetector.InputSize, PalmDetector.InputSize, 3 };
    private static readonly long[] HandShape = { 1, HandLandmarkEstimator.InputSize, HandLandmarkEstimator.InputSize, 3 };

    private readonly LearningModel _palmModel;
    private readonly LearningModel _handModel;
    private readonly LearningModelSession _palmSession;
    private readonly LearningModelSession _handSession;
    private readonly string _palmInputName;
    private readonly string _handInputName;

    private readonly float[] _palmInput = new float[PalmDetector.InputSize * PalmDetector.InputSize * 3];
    private readonly float[] _handInput = new float[HandLandmarkEstimator.InputSize * HandLandmarkEstimator.InputSize * 3];
    private readonly float[] _palmReg = new float[PalmDetector.AnchorCount * PalmDetector.RegressorSize];
    private readonly float[] _palmScores = new float[PalmDetector.AnchorCount];
    private readonly float[] _handLandmarks = new float[63];
    private readonly float[] _handWorld = new float[63];
    private float _handConfidence;
    private float _handHandedness;
    private readonly List<PalmDetection> _detections = new(4);
    private readonly PalmDetection _trackCrop = new();
    private readonly HandPrediction _prediction = new();
    private readonly HandPrediction _candidatePrediction = new();

    private bool _tracking;
    private float _nextX1, _nextY1, _nextX2, _nextY2;
    private int _lostFrames;
    private long _frameIndex;

    public float PalmThreshold { get; set; } = 0.35f;
    public float HandConfidenceThreshold { get; set; } = 0.5f;
    public int LostFramesBeforeStop { get; set; } = 2;
    public int MaxPalmCandidates { get; set; } = 3;

    public TrackingStats Stats { get; } = new();

    /// <summary>Optional debug hook receiving the 224x224x3 hand input tensor just before inference.</summary>
    public Action<float[]>? DebugHandInput;

    private HandTracker(LearningModel palmModel, LearningModel handModel, TrackerDevice device)
    {
        _palmModel = palmModel;
        _handModel = handModel;
        _palmInputName = palmModel.InputFeatures[0].Name;
        _handInputName = handModel.InputFeatures[0].Name;
        var kind = device == TrackerDevice.Gpu ? LearningModelDeviceKind.DirectX : LearningModelDeviceKind.Cpu;
        _palmSession = new LearningModelSession(palmModel, new LearningModelDevice(kind));
        _handSession = new LearningModelSession(handModel, new LearningModelDevice(kind));
    }

    public static async Task<HandTracker> CreateFromFilesAsync(string palmModelPath, string handModelPath, TrackerDevice device = TrackerDevice.Cpu)
    {
        var palmFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(palmModelPath));
        var handFile = await StorageFile.GetFileFromPathAsync(Path.GetFullPath(handModelPath));
        var palmModel = await LearningModel.LoadFromStorageFileAsync(palmFile);
        var handModel = await LearningModel.LoadFromStorageFileAsync(handFile);
        return new HandTracker(palmModel, handModel, device);
    }

    public static async Task<HandTracker> CreateFromBytesAsync(byte[] palmModelBytes, byte[] handModelBytes, TrackerDevice device = TrackerDevice.Cpu)
    {
        var palmModel = await LoadModelFromBytesAsync(palmModelBytes);
        var handModel = await LoadModelFromBytesAsync(handModelBytes);
        return new HandTracker(palmModel, handModel, device);
    }

    private static async Task<LearningModel> LoadModelFromBytesAsync(byte[] modelBytes)
    {
        using var stream = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
        {
            writer.WriteBytes(modelBytes);
            await writer.StoreAsync();
            await writer.FlushAsync();
            writer.DetachStream();
        }
        stream.Seek(0);
        var reference = RandomAccessStreamReference.CreateFromStream(stream);
        return await LearningModel.LoadFromStreamAsync(reference);
    }

    public void ResetTracking()
    {
        _tracking = false;
        _lostFrames = 0;
    }

    /// <summary>
    /// Processes one mirrored BGRA frame. Returns the reusable prediction object when a hand is found, otherwise null.
    /// The returned object is overwritten by the next call.
    /// </summary>
    public async Task<HandPrediction?> ProcessAsync(byte[] mirroredBgra, int width, int height)
    {
        _frameIndex++;
        Stats.UsedPalmDetector = false;
        Stats.PalmScore = 0;
        Stats.HandConfidence = 0;
        Stats.PalmMs = 0;
        Stats.HandMs = 0;
        Stats.Candidates = 0;
        Stats.RawPalmMax = 0;

        // Fast path: hand was tracked recently, so reuse the crop predicted by the previous landmarks.
        if (_tracking)
        {
            long swTrack = Stopwatch.GetTimestamp();
            var crop = MakeTrackCrop();
            bool ok = await RunHandAsync(mirroredBgra, width, height, crop, _candidatePrediction);
            Stats.HandMs = (float)Stopwatch.GetElapsedTime(swTrack).TotalMilliseconds;
            if (ok && _candidatePrediction.Valid && _candidatePrediction.Confidence >= HandConfidenceThreshold)
            {
                Accept(_candidatePrediction, 0f);
                return _prediction;
            }
        }

        // Full pass: run the palm detector and try the hand landmark model on each plausible palm box.
        long swPalm = Stopwatch.GetTimestamp();
        Stats.UsedPalmDetector = true;
        PalmDetector.PrepareInput(mirroredBgra, width, height, _palmInput, out float padX, out float padY);
        bool palmOk = await RunPalmAsync();
        Stats.PalmMs = (float)Stopwatch.GetElapsedTime(swPalm).TotalMilliseconds;
        if (!palmOk)
        {
            return Fail();
        }

        float rawMax = float.MinValue;
        for (int i = 0; i < _palmScores.Length; i++)
        {
            if (_palmScores[i] > rawMax) rawMax = _palmScores[i];
        }
        Stats.RawPalmMax = rawMax;

        int count = PalmDetector.Decode(_palmReg, _palmScores, padX, padY, width, height, _detections, PalmThreshold, 0.3f, Math.Max(1, MaxPalmCandidates));
        Stats.Candidates = count;

        HandPrediction? best = null;
        float bestConf = 0;
        float bestPalmScore = 0;
        long swHand = Stopwatch.GetTimestamp();
        for (int i = 0; i < count; i++)
        {
            bool ok = await RunHandAsync(mirroredBgra, width, height, _detections[i], _candidatePrediction);
            if (!ok || !_candidatePrediction.Valid || _candidatePrediction.Confidence < HandConfidenceThreshold)
            {
                continue;
            }
            if (best == null || _candidatePrediction.Confidence > bestConf)
            {
                CopyPrediction(_candidatePrediction, _prediction);
                best = _prediction;
                bestConf = _prediction.Confidence;
                bestPalmScore = _detections[i].Score;
            }
            if (bestConf >= 0.92f)
            {
                break; // confident enough; no need to evaluate further candidates
            }
        }
        Stats.HandMs += (float)Stopwatch.GetElapsedTime(swHand).TotalMilliseconds;

        if (best != null)
        {
            Stats.PalmScore = bestPalmScore;
            Accept(best, bestPalmScore);
            return _prediction;
        }
        return Fail();
    }

    private HandPrediction Fail()
    {
        _lostFrames++;
        Stats.LostFrames = _lostFrames;
        if (_lostFrames >= LostFramesBeforeStop)
        {
            _tracking = false;
            _lostFrames = 0;
        }
        return null!;
    }

    private void Accept(HandPrediction pred, float palmScore)
    {
        if (!ReferenceEquals(pred, _prediction))
        {
            CopyPrediction(pred, _prediction);
        }
        _tracking = true;
        _lostFrames = 0;
        _nextX1 = _prediction.NextX1;
        _nextY1 = _prediction.NextY1;
        _nextX2 = _prediction.NextX2;
        _nextY2 = _prediction.NextY2;
        Stats.PalmScore = palmScore;
        Stats.HandConfidence = _prediction.Confidence;
        Stats.LostFrames = 0;
    }

    private static void CopyPrediction(HandPrediction src, HandPrediction dst)
    {
        dst.Valid = src.Valid;
        dst.Confidence = src.Confidence;
        dst.Handedness = src.Handedness;
        Array.Copy(src.Image, dst.Image, 21);
        Array.Copy(src.World, dst.World, 21);
        dst.NextX1 = src.NextX1;
        dst.NextY1 = src.NextY1;
        dst.NextX2 = src.NextX2;
        dst.NextY2 = src.NextY2;
        dst.BoxX1 = src.BoxX1;
        dst.BoxY1 = src.BoxY1;
        dst.BoxX2 = src.BoxX2;
        dst.BoxY2 = src.BoxY2;
    }

    private async Task<bool> RunHandAsync(byte[] frame, int width, int height, PalmDetection crop, HandPrediction dst)
    {
        bool prepared = HandLandmarkEstimator.PrepareInput(frame, width, height, crop, _handInput, out var ctx);
        Stats.HandConfidence = 0;
        if (!prepared)
        {
            dst.Valid = false;
            return false;
        }
        DebugHandInput?.Invoke(_handInput);
        bool ran = await RunHandAsync();
        if (!ran)
        {
            dst.Valid = false;
            return false;
        }
        HandLandmarkEstimator.Postprocess(_handLandmarks, _handWorld, _handConfidence, _handHandedness, ctx, dst);
        if (dst.Valid)
        {
            Stats.HandConfidence = Math.Max(Stats.HandConfidence, dst.Confidence);
        }
        return dst.Valid;
    }

    private PalmDetection MakeTrackCrop()
    {
        _trackCrop.Score = 1f;
        _trackCrop.X1 = _nextX1;
        _trackCrop.Y1 = _nextY1;
        _trackCrop.X2 = _nextX2;
        _trackCrop.Y2 = _nextY2;
        // Synthesize the 7 palm landmarks from the previous hand landmarks so the landmark-model
        // preprocessing (orientation from [0] -> [2], box from all 7) works on the tracked crop.
        // Palm order: wrist, index MCP, middle MCP, ring MCP, pinky MCP, thumb CMC, thumb MCP.
        int[] map = { 0, 5, 9, 13, 17, 1, 2 };
        for (int k = 0; k < 7; k++)
        {
            var p = _prediction.Image[map[k]];
            _trackCrop.Landmarks[k] = new Vector2(p.X, p.Y);
        }
        return _trackCrop;
    }

    private async Task<bool> RunPalmAsync()
    {
        var binding = new LearningModelBinding(_palmSession);
        binding.Bind(_palmInputName, TensorFloat.CreateFromArray(PalmShape, _palmInput));
        var result = await _palmSession.EvaluateAsync(binding, "palm");
        return CopyOutput(result, "Identity", _palmReg) && CopyOutput(result, "Identity_1", _palmScores);
    }

    private async Task<bool> RunHandAsync()
    {
        var binding = new LearningModelBinding(_handSession);
        binding.Bind(_handInputName, TensorFloat.CreateFromArray(HandShape, _handInput));
        var result = await _handSession.EvaluateAsync(binding, "hand");
        if (!CopyOutput(result, "Identity", _handLandmarks) || !CopyOutput(result, "Identity_3", _handWorld))
        {
            return false;
        }
        if (!CopyOutput(result, "Identity_1", out _handConfidence))
        {
            return false;
        }
        CopyOutput(result, "Identity_2", out _handHandedness);
        return true;
    }

    private static bool CopyOutput(LearningModelEvaluationResult result, string name, float[] dst)
    {
        if (result.Outputs == null || !result.Outputs.TryGetValue(name, out object? value) || value is not TensorFloat tf)
        {
            return false;
        }
        var view = tf.GetAsVectorView();
        int n = Math.Min(dst.Length, view.Count);
        for (int i = 0; i < n; i++)
        {
            dst[i] = view[i];
        }
        return n > 0;
    }

    private static bool CopyOutput(LearningModelEvaluationResult result, string name, out float value)
    {
        value = 0;
        if (result.Outputs == null || !result.Outputs.TryGetValue(name, out object? obj) || obj is not TensorFloat tf)
        {
            return false;
        }
        var view = tf.GetAsVectorView();
        if (view.Count == 0)
        {
            return false;
        }
        value = view[0];
        return true;
    }

    public void Dispose()
    {
        _handSession.Dispose();
        _palmSession.Dispose();
        _handModel.Dispose();
        _palmModel.Dispose();
    }
}
