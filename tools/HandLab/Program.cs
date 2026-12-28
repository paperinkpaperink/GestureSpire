using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.Numerics;
using System.Text;
using GestureSpire.Gesture;
using GestureSpire.Vision;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using Windows.Storage.Streams;

namespace HandLab;

internal static class Program
{
    private static readonly (int A, int B)[] Connections =
    {
        (0, 1), (1, 2), (2, 3), (3, 4),
        (0, 5), (5, 6), (6, 7), (7, 8),
        (5, 9), (9, 10), (10, 11), (11, 12),
        (9, 13), (13, 14), (14, 15), (15, 16),
        (13, 17), (17, 18), (18, 19), (19, 20), (0, 17),
    };

    private static async Task<int> Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        double seconds = 15;
        string modelsDir = @"C:\Users\steven\AppData\Local\Temp\opencode\handmodels";
        string outPath = Path.Combine(Path.GetTempPath(), "handlab_out.png");
        string? rawDir = null;
        string? csvPath = null;
        int saveEvery = 20;
        int processFps = 30;
        string? imagePath = null;
        string? replayDir = null;
        string? dumpBinPath = null;
        string? replayDumpPath = null;
        float? replayFirst = null, replayRepeat = null;
        bool replaySummary = false, replayNudgeDebug = false, replayWhy = false, replayEndTurn = false, replayArm = false;
        float imageScale = 1f;
        string? landmarksOut = null;
        var device = TrackerDevice.Cpu;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--image": imagePath = args[++i]; break;
                case "--replay": replayDir = args[++i]; break;
                case "--dump-bin": dumpBinPath = args[++i]; break;
                case "--replay-dump": replayDumpPath = args[++i]; break;
                case "--replay-first": replayFirst = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--replay-repeat": replayRepeat = float.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture); break;
                case "--replay-summary": replaySummary = true; break;
                case "--replay-nudge-debug": replayNudgeDebug = true; break;
                case "--replay-why": replayWhy = true; break;
                case "--replay-endturn": replayEndTurn = true; break;
                case "--replay-arm": replayArm = true; break;
                case "--image-scale": imageScale = float.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--landmarks-out": landmarksOut = args[++i]; break;
                case "--seconds": seconds = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
                case "--models": modelsDir = args[++i]; break;
                case "--out": outPath = args[++i]; break;
                case "--raw-dir": rawDir = args[++i]; break;
                case "--csv": csvPath = args[++i]; break;
                case "--save-every": saveEvery = int.Parse(args[++i]); break;
                case "--fps": processFps = int.Parse(args[++i]); break;
                case "--device": device = args[++i].Equals("gpu", StringComparison.OrdinalIgnoreCase) ? TrackerDevice.Gpu : TrackerDevice.Cpu; break;
            }
        }

        if (replayDumpPath != null)
        {
            return RunGestureReplay(replayDumpPath, replayFirst, replayRepeat, replaySummary, replayNudgeDebug, replayWhy, replayEndTurn, replayArm);
        }

        Console.WriteLine($"Loading models from {modelsDir} ({device})...");
        using var tracker = await HandTracker.CreateFromFilesAsync(
            Path.Combine(modelsDir, "palm_detection_mediapipe_2023feb.onnx"),
            Path.Combine(modelsDir, "handpose_estimation_mediapipe_2023feb.onnx"), device);
        if (replayDir != null)
        {
            await RunReplayAsync(tracker, replayDir, outPath, rawDir);
            return 0;
        }
        if (imagePath != null)
        {
            await RunImageAsync(tracker, imagePath, imageScale, outPath, rawDir, landmarksOut);
            return 0;
        }
        Console.WriteLine("Models loaded. Opening camera...");
        var camera = new LiveCamera();
        await camera.StartAsync();
        for (int wait = 0; wait < 300 && camera.Width == 0; wait++) await Task.Delay(10);
        Console.WriteLine($"Camera started {camera.Width}x{camera.Height} after {camera.FrameArrivals} arrivals");

        var swTotal = Stopwatch.StartNew();
        var swLog = Stopwatch.StartNew();
        int frames = 0, processed = 0, foundFrames = 0, saved = 0;
        long lastSeq = -1;
        var mirrored = new byte[1920 * 1080 * 4];
        var raw = new byte[1920 * 1080 * 4];
        using var csv = csvPath != null ? new StreamWriter(csvPath, false, Encoding.UTF8) : null;
        csv?.WriteLine("frame,found,conf,pinch2d,pinch3d,ext,thumbIndex,palmSize,handedness,totalMs");
        using var dump = dumpBinPath != null ? new BinaryWriter(File.Create(dumpBinPath)) : null;
        double captureStart = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        double nextAllowed = 0;
        double totalProcessMs = 0;

        while (swTotal.Elapsed.TotalSeconds < seconds)
        {
            if (!camera.TryGetLatest(mirrored, raw, out int w, out int h, out long seq) || seq == lastSeq)
            {
                await Task.Delay(2);
                continue;
            }
            lastSeq = seq;
            double now = swTotal.Elapsed.TotalSeconds;
            if (now < nextAllowed)
            {
                continue;
            }
            nextAllowed = now + 1.0 / Math.Max(1, processFps);
            frames++;
            var sw = Stopwatch.StartNew();
            var hand = await tracker.ProcessAsync(mirrored, w, h);
            sw.Stop();
            totalProcessMs += sw.Elapsed.TotalMilliseconds;
            processed++;

            float pinch2d = float.NaN, pinch3d = float.NaN, palmSize = 0;
            int extMask = 0;
            if (dump != null)
            {
                dump.Write(processed);
                dump.Write(((Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency) - captureStart));
                dump.Write(hand != null);
                dump.Write((float)(hand?.Confidence ?? 0));
                dump.Write((float)(hand?.Handedness ?? 0));
                for (int i = 0; i < 21; i++)
                {
                    var p = hand != null ? hand.Image[i] : default;
                    dump.Write(p.X); dump.Write(p.Y); dump.Write(p.Z);
                }
                for (int i = 0; i < 21; i++)
                {
                    var p = hand != null ? hand.World[i] : default;
                    dump.Write(p.X); dump.Write(p.Y); dump.Write(p.Z);
                }
                dump.Write(w);
                dump.Write(h);
            }
            if (hand != null)
            {
                foundFrames++;
                var m = HandMetrics.From(hand);
                pinch2d = m.Pinch2D;
                pinch3d = m.Pinch3D;
                extMask = m.ExtendedMask;
                palmSize = m.PalmSize;
                csv?.WriteLine($"{processed},{1},{hand.Confidence:F3},{pinch2d:F4},{pinch3d:F4},{extMask},{m.ThumbIndexDistance:F1},{palmSize:F1},{hand.Handedness:F3},{sw.Elapsed.TotalMilliseconds:F1}");
            }
            else
            {
                csv?.WriteLine($"{processed},0,,{pinch2d},{pinch3d},,,,,{sw.Elapsed.TotalMilliseconds:F1}");
            }

            if (processed == 1 || processed % 10 == 0 || swLog.ElapsedMilliseconds > 1000)
            {
                swLog.Restart();
                string extra = hand != null ? $"pinch2d={pinch2d:F3} pinch3d={pinch3d:F3} ext={extMask:X2} palm={palmSize:F1} conf={hand.Confidence:F2}" : "no hand";
                Console.WriteLine($"[{swTotal.Elapsed.TotalSeconds,5:F1}s] frames={frames} found={foundFrames}/{processed} proc={sw.Elapsed.TotalMilliseconds:F1}ms avg={totalProcessMs / Math.Max(1, processed):F1}ms tracks={tracker.Stats.UsedPalmDetector} palm={tracker.Stats.PalmMs:F1} hand={tracker.Stats.HandMs:F1} lost={tracker.Stats.LostFrames} {extra}");
            }

            bool shouldSave = hand != null && (processed == 1 || processed % saveEvery == 0 || tracker.Stats.UsedPalmDetector && foundFrames % 5 == 0);
            if (hand != null && rawDir != null && csv != null && shouldSave)
            {
                Directory.CreateDirectory(rawDir);
                var rawCopy = new byte[w * h * 4];
                camera.TryGetLatest(mirrored, rawCopy, out _, out _, out _);
                File.WriteAllBytes(Path.Combine(rawDir, $"frame_{processed:D5}.bgra"), rawCopy);
            }
            if (hand != null && (processed == 1 || processed % saveEvery == 0))
            {
                SaveAnnotated(outPath, mirrored, w, h, hand, tracker.Stats);
                saved++;
            }
            if (processed == 10 && hand == null)
            {
                using var snap = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
                var sd = snap.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, snap.PixelFormat);
                System.Runtime.InteropServices.Marshal.Copy(mirrored, 0, sd.Scan0, w * h * 4);
                snap.UnlockBits(sd);
                snap.Save(outPath + ".plain.png", System.Drawing.Imaging.ImageFormat.Png);
            }
        }

        Console.WriteLine($"Done: frames={frames} processed={processed} found={foundFrames} avgProc={totalProcessMs / Math.Max(1, processed):F1}ms saved={saved}");
        await camera.StopAsync();
        return 0;
    }

    private static int RunGestureReplay(string path, float? firstMs, float? repeatMs, bool summary, bool nudgeDebug, bool why, bool endTurn, bool armAtStart)
    {
        var settings = new GestureSettings();
        if (firstMs.HasValue) settings.DirectionFirstDelayMs = firstMs.Value;
        if (repeatMs.HasValue) settings.DirectionRepeatMs = repeatMs.Value;
        var controller = new GestureController();
        controller.Configure(settings);
        using var fs = File.OpenRead(path);
        using var br = new BinaryReader(fs);
        var pred = new HandPrediction();
        long total = 0, found = 0;
        var lastStable = GesturePose.None;
        var lastEvents = new List<ControlEvent>();
        while (fs.Position < fs.Length)
        {
            total++;
            int frame = br.ReadInt32();
            double t = br.ReadDouble();
            bool hasHand = br.ReadBoolean();
            float conf = br.ReadSingle();
            float handed = br.ReadSingle();
            for (int i = 0; i < 21; i++) pred.Image[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            for (int i = 0; i < 21; i++) pred.World[i] = new Vector3(br.ReadSingle(), br.ReadSingle(), br.ReadSingle());
            int w = br.ReadInt32();
            int h = br.ReadInt32();
            pred.Valid = hasHand;
            pred.Confidence = conf;
            pred.Handedness = handed;
            controller.OpenPalmReady = endTurn;
            if (armAtStart && controller.State == ControlState.Disarmed)
            {
                controller.ArmManually(t);
            }
            var events = controller.Update(t, hasHand, hasHand ? pred : null, w, h);
            lastEvents = events.ToList();
            if (hasHand) found++;
            if (why)
            {
                var lf = controller.LastFeatures;
                Console.WriteLine($"WHY {t,6:F2}s f{frame,5} raw={controller.RawPose,-8} stable={controller.StablePose,-8} pt={controller.IsPointing,-5} reason='{controller.RawReason}' | reach {lf.Index.Reach:F2} {lf.Middle.Reach:F2} {lf.Ring.Reach:F2} {lf.Pinky.Reach:F2} | pip {lf.Index.PipDeg:F0} {lf.Middle.PipDeg:F0} {lf.Ring.PipDeg:F0} {lf.Pinky.PipDeg:F0} | dip {lf.Index.DipDeg:F0} {lf.Middle.DipDeg:F0} {lf.Ring.DipDeg:F0} {lf.Pinky.DipDeg:F0} | spread {lf.SpreadDeg:F0} gap {lf.TipGapRatio:F2} lat {lf.TipLateralRatio:F2} thumb {lf.ThumbExtended} curl {lf.IndexCurled} pinch {lf.Pinch2D:F2}/{lf.Pinch3D:F2} conf {lf.Confidence:F2}");
            }
            if (nudgeDebug && hasHand)
            {
                var stp = controller.Stepper;
                Console.WriteLine($"DBG {t,6:F2}s f{frame,5} pose={controller.StablePose,-8} pt={controller.IsPointing,-5} dir={stp.Direction,-5} prog={stp.StepProgress:F2} smooth=({stp.SmoothedDir.X:F2},{stp.SmoothedDir.Y:F2}) finger=({controller.LastFeatures.IndexDirPx.X:F1},{controller.LastFeatures.IndexDirPx.Y:F1})");
            }
            if (controller.StablePose != lastStable)
            {
                lastStable = controller.StablePose;
                if (!summary)
                {
                    Console.WriteLine($"{t,6:F2}s f{frame,5} stable {lastStable,-8} raw {controller.RawPose,-8} conf={controller.LastConfidence:F2} {controller.State,-8}");
                }
                else if (lastStable is not (GesturePose.None or GesturePose.Unknown))
                {
                    Console.WriteLine($"  {t,6:F2}s stable {lastStable,-8} {controller.State,-8}");
                }
            }
            foreach (var e in lastEvents)
            {
                Console.WriteLine($"{(summary ? "  " : "")}{t,6:F2}s f{frame,5}     EVENT {e.Action,-8} {e.Detail}");
            }
        }
        Console.WriteLine($"done frames={total} found={found} state={controller.State} first={settings.DirectionFirstDelayMs:F0}ms repeat={settings.DirectionRepeatMs:F0}ms");
        return 0;
    }

    private static async Task RunReplayAsync(HandTracker tracker, string dir, string outPath, string? annotatedDir)
    {
        var files = Directory.GetFiles(dir, "frame_*.bgra").OrderBy(f => f, StringComparer.Ordinal).ToList();
        Console.WriteLine($"Replay {files.Count} frames from {dir}");
        int found = 0;
        var swAll = Stopwatch.StartNew();
        foreach (var f in files)
        {
            var raw = File.ReadAllBytes(f);
            int w = 640, h = raw.Length / (640 * 4);
            var sw = Stopwatch.StartNew();
            var hand = await tracker.ProcessAsync(raw, w, h);
            sw.Stop();
            if (hand != null)
            {
                found++;
                var m = HandMetrics.From(hand);
                Console.WriteLine($"  {Path.GetFileName(f)}: FOUND conf={hand.Confidence:F2} palmScore={tracker.Stats.PalmScore:F2} usedPalm={tracker.Stats.UsedPalmDetector} cand={tracker.Stats.Candidates} ms={sw.ElapsedMilliseconds} (palm {tracker.Stats.PalmMs:F0}, hand {tracker.Stats.HandMs:F0}) ext=0x{m.ExtendedMask:X2} pinch2d={m.Pinch2D:F2} pinch3d={m.Pinch3D:F2} palm={m.PalmSize:F0}");
                if (annotatedDir != null)
                {
                    Directory.CreateDirectory(annotatedDir);
                    SaveAnnotated(Path.Combine(annotatedDir, Path.GetFileNameWithoutExtension(f) + ".png"), raw, w, h, hand, tracker.Stats);
                }
            }
            else
            {
                Console.WriteLine($"  {Path.GetFileName(f)}: none  usedPalm={tracker.Stats.UsedPalmDetector} cand={tracker.Stats.Candidates} rawMax={tracker.Stats.RawPalmMax:F2} ms={sw.ElapsedMilliseconds} (palm {tracker.Stats.PalmMs:F0}, hand {tracker.Stats.HandMs:F0}) lost={tracker.Stats.LostFrames}");
            }
        }
        Console.WriteLine($"Replay done: found {found}/{files.Count} in {swAll.ElapsedMilliseconds}ms");
    }

    private static async Task RunImageAsync(HandTracker tracker, string imagePath, float scale, string outPath, string? rawDir, string? landmarksOut)
    {
        using var src = new Bitmap(imagePath);
        int w = Math.Max(2, (int)(src.Width * scale));
        int h = Math.Max(2, (int)(src.Height * scale));
        using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.DrawImage(src, 0, 0, w, h);
        }
        var raw = new byte[w * h * 4];
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.ReadOnly, bmp.PixelFormat);
        for (int y = 0; y < h; y++)
        {
            System.Runtime.InteropServices.Marshal.Copy(data.Scan0 + y * data.Stride, raw, y * w * 4, w * 4);
        }
        bmp.UnlockBits(data);
        var mirrored = new byte[raw.Length];
        ImageOps.MirrorBgra(raw, w, h, w * 4, mirrored);
        if (rawDir != null)
        {
            Directory.CreateDirectory(rawDir);
            File.WriteAllBytes(Path.Combine(rawDir, "frame.bgra"), mirrored);
            var palmInput = new float[PalmDetector.InputSize * PalmDetector.InputSize * 3];
            PalmDetector.PrepareInput(mirrored, w, h, palmInput, out float dbgPadX, out float dbgPadY);
            var bytes = new byte[palmInput.Length * 4];
            System.Buffer.BlockCopy(palmInput, 0, bytes, 0, bytes.Length);
            File.WriteAllBytes(Path.Combine(rawDir, "palm_input.f32"), bytes);
            File.WriteAllText(Path.Combine(rawDir, "palm_meta.txt"), $"{w} {h} {dbgPadX} {dbgPadY}");
        }
        if (rawDir != null)
        {
            tracker.DebugHandInput = t =>
            {
                Directory.CreateDirectory(rawDir);
                var bytes = new byte[t.Length * 4];
                System.Buffer.BlockCopy(t, 0, bytes, 0, bytes.Length);
                File.WriteAllBytes(Path.Combine(rawDir, "hand_input.f32"), bytes);
            };
        }
        var sw = Stopwatch.StartNew();
        var hand = await tracker.ProcessAsync(mirrored, w, h);
        sw.Stop();
        Console.WriteLine($"image {w}x{h} proc={sw.ElapsedMilliseconds}ms palm={tracker.Stats.PalmMs:F1}ms hand={tracker.Stats.HandMs:F1}ms usedPalm={tracker.Stats.UsedPalmDetector} palmScore={tracker.Stats.PalmScore:F3} rawMax={tracker.Stats.RawPalmMax:F3} handConf={tracker.Stats.HandConfidence:F3} found={hand != null}");
        if (hand == null)
        {
            File.WriteAllText(outPath + ".txt", "not found");
            return;
        }
        var m = HandMetrics.From(hand);
        Console.WriteLine($"pinch2d={m.Pinch2D:F4} pinch3d={m.Pinch3D:F4} ext=0x{m.ExtendedMask:X2} palm={m.PalmSize:F1} thumbIndex={m.ThumbIndexDistance:F1} handed={hand.Handedness:F3}");
        var sb = new StringBuilder();
        for (int i = 0; i < 21; i++)
        {
            var p = hand.Image[i];
            sb.AppendLine($"{i},{p.X:F3},{p.Y:F3},{p.Z:F3}");
            Console.WriteLine($"  {i,2}: ({p.X,7:F2}, {p.Y,7:F2}, {p.Z,6:F2})");
        }
        if (landmarksOut != null)
        {
            File.WriteAllText(landmarksOut, sb.ToString());
        }
        SaveAnnotated(outPath, mirrored, w, h, hand, tracker.Stats);
        Console.WriteLine($"saved {outPath}");
    }

    private static void SaveAnnotated(string path, byte[] bgra, int w, int h, HandPrediction hand, TrackingStats stats)
    {
        using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var data = bmp.LockBits(new Rectangle(0, 0, w, h), System.Drawing.Imaging.ImageLockMode.WriteOnly, bmp.PixelFormat);
        System.Runtime.InteropServices.Marshal.Copy(bgra, 0, data.Scan0, w * h * 4);
        bmp.UnlockBits(data);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var bone = new Pen(Color.FromArgb(220, 0, 230, 255), 2f);
        using var joint = new SolidBrush(Color.FromArgb(255, 255, 200, 0));
        foreach (var (a, b) in Connections)
        {
            g.DrawLine(bone, hand.Image[a].X, hand.Image[a].Y, hand.Image[b].X, hand.Image[b].Y);
        }
        for (int i = 0; i < 21; i++)
        {
            var p = hand.Image[i];
            float r = i is 4 or 8 ? 6f : 3.5f;
            Brush brush = joint;
            if (i == 4) brush = new SolidBrush(Color.FromArgb(255, 60, 130, 255));
            else if (i == 8) brush = new SolidBrush(Color.FromArgb(255, 255, 60, 60));
            g.FillEllipse(brush, p.X - r, p.Y - r, r * 2, r * 2);
            if (!ReferenceEquals(brush, joint)) brush.Dispose();
            g.DrawString(i.ToString(), SystemFonts.DefaultFont, Brushes.White, p.X + 4, p.Y - 12);
        }
        var m = HandMetrics.From(hand);
        string label = $"conf={hand.Confidence:F2} pinch2d={m.Pinch2D:F2} pinch3d={m.Pinch3D:F2} palm={m.PalmSize:F0}px ext={m.ExtendedMask:X2} handed={hand.Handedness:F2} palmMs={stats.PalmMs:F1} handMs={stats.HandMs:F1}";
        g.FillRectangle(new SolidBrush(Color.FromArgb(170, 0, 0, 0)), 8, 8, 640, 44);
        g.DrawString(label, SystemFonts.DefaultFont, Brushes.White, 12, 12);
        bmp.Save(path, System.Drawing.Imaging.ImageFormat.Png);
        g.Dispose();
    }
}

internal readonly record struct HandMetrics(float Pinch2D, float Pinch3D, int ExtendedMask, float ThumbIndexDistance, float PalmSize)
{
    public static HandMetrics From(HandPrediction hand)
    {
        Vector2 P(int i) => new(hand.Image[i].X, hand.Image[i].Y);
        float d2(int a, int b) => Vector2.Distance(P(a), P(b));
        float wristToMiddleMcp = d2(0, 9);
        float palm = MathF.Max(1f, wristToMiddleMcp);
        float thumbIndex = d2(4, 8);
        float pinch2d = thumbIndex / palm;

        float wd43 = Vector3.Distance(hand.World[4], hand.World[8]);
        float wpalm = MathF.Max(1e-4f, Vector3.Distance(hand.World[0], hand.World[9]));
        float pinch3d = wd43 / wpalm;

        int mask = 0;
        // Thumb: tip 4 extended if it is farther from index MCP (5) than IP (3) is.
        if (d2(4, 5) > d2(3, 5) * 1.15f) mask |= 1;
        // Fingers: tip farther from wrist than PIP joint.
        if (d2(8, 0) > d2(6, 0) * 1.12f) mask |= 2;
        if (d2(12, 0) > d2(10, 0) * 1.12f) mask |= 4;
        if (d2(16, 0) > d2(14, 0) * 1.12f) mask |= 8;
        if (d2(20, 0) > d2(18, 0) * 1.12f) mask |= 16;
        return new HandMetrics(pinch2d, pinch3d, mask, thumbIndex, palm);
    }
}

internal sealed class LiveCamera
{
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private readonly object _lock = new();
    private byte[] _latest = Array.Empty<byte>();
    private int _width, _height;
    private long _seq;
    private byte[] _scratch = Array.Empty<byte>();

    public int Width { get { lock (_lock) return _width; } }
    public int Height { get { lock (_lock) return _height; } }
    public int FrameArrivals { get; private set; }

    public async Task StartAsync()
    {
        var groups = await MediaFrameSourceGroup.FindAllAsync();
        if (groups.Count == 0) throw new InvalidOperationException("No camera found");
        var settings = new MediaCaptureInitializationSettings
        {
            SourceGroup = groups[0],
            SharingMode = MediaCaptureSharingMode.ExclusiveControl,
            MemoryPreference = MediaCaptureMemoryPreference.Cpu,
            StreamingCaptureMode = StreamingCaptureMode.Video,
        };
        _capture = new MediaCapture();
        await _capture.InitializeAsync(settings);
        var source = _capture.FrameSources.Values.First(s => s.Info.SourceKind == MediaFrameSourceKind.Color);
        _reader = await _capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
        _reader.FrameArrived += OnFrame;
        var status = await _reader.StartAsync();
        if (status != MediaFrameReaderStartStatus.Success) throw new InvalidOperationException($"Frame reader failed: {status}");
    }

    private void OnFrame(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        FrameArrivals++;
        using var frame = sender.TryAcquireLatestFrame();
        var sb = frame?.VideoMediaFrame?.SoftwareBitmap;
        if (sb == null) return;
        using (sb)
        {
            int w = sb.PixelWidth, h = sb.PixelHeight;
            int size = w * h * 4;
            if (_scratch.Length != size) _scratch = new byte[size];
            var buffer = new Windows.Storage.Streams.Buffer((uint)size);
            sb.CopyToBuffer(buffer);
            buffer.Length = (uint)size;
            using var reader = DataReader.FromBuffer(buffer);
            reader.ReadBytes(_scratch);
            lock (_lock)
            {
                if (_latest.Length != size) _latest = new byte[size];
                System.Buffer.BlockCopy(_scratch, 0, _latest, 0, size);
                _width = w;
                _height = h;
                _seq++;
            }
        }
    }

    public bool TryGetLatest(byte[] mirroredDst, byte[] rawDst, out int w, out int h, out long seq)
    {
        lock (_lock)
        {
            w = _width;
            h = _height;
            seq = _seq;
            if (_latest.Length == 0 || _latest.Length > mirroredDst.Length || _latest.Length > rawDst.Length)
            {
                return false;
            }
            System.Buffer.BlockCopy(_latest, 0, rawDst, 0, _latest.Length);
        }
        // The raw copy above is overwritten; mirror from the raw snapshot held by caller via private copy.
        // To keep the API simple and correct we mirror from our own latest buffer instead.
        return MirrorLatest(mirroredDst, w, h, seq);
    }

    private bool MirrorLatest(byte[] dst, int w, int h, long seq)
    {
        lock (_lock)
        {
            if (_latest.Length == 0) return false;
            ImageOps.MirrorBgra(_latest, _width, _height, _width * 4, dst);
            return _seq == seq;
        }
    }

    public async Task StopAsync()
    {
        if (_reader != null)
        {
            _reader.FrameArrived -= OnFrame;
            try { await _reader.StopAsync(); } catch { }
        }
        _reader?.Dispose();
        _capture?.Dispose();
    }
}


