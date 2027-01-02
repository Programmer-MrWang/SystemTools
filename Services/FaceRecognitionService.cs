using OpenCvSharp;
using OpenCvSharp.Dnn;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using SystemTools.Shared;

namespace SystemTools.Services;

public enum FaceExtractStatus
{
    Success,
    NotInitialized,
    NoFace,
    MultipleFaces,
    FaceTooSmall,
    Error
}

public sealed record FaceBox(int X, int Y, int Width, int Height, int FrameWidth, int FrameHeight);

public sealed record FaceExtractResult(
    FaceExtractStatus Status,
    float[]? Encoding,
    FaceBox? PrimaryFace,
    int FaceCount,
    float Confidence = 0f,
    string? ErrorMessage = null);

public class FaceRecognitionService : IDisposable
{
    public const string CurrentModelId = DependencyPaths.FaceModelVersionId;
    public const int EmbeddingDimension = 128;
    public const double DefaultSimilarityThreshold = 0.38;
    public const double MinSimilarityThreshold = 0.25;
    public const double MaxSimilarityThreshold = 0.70;

    private const int MaxDetectionSide = 640;
    private const int AlignedFaceSize = 112;
    private const int MinimumFacePixelFloor = 48;
    private const double MinimumFaceFrameRatio = 0.10;

    private static readonly int[] YuNetStrides = [8, 16, 32];
    private static readonly string[] YuNetOutputNames =
    [
        "cls_8", "cls_16", "cls_32",
        "obj_8", "obj_16", "obj_32",
        "bbox_8", "bbox_16", "bbox_32",
        "kps_8", "kps_16", "kps_32"
    ];

    // OpenCV FaceRecognizerSF (ArcFace/SFace) 标准 112x112 5 点对齐参考坐标。
    // 使用纯 BCL 元组存储，避免插件加载期（Plugin.Initialize 之前）CLR 提前解析 OpenCvSharp 值类型。
    private static readonly (float X, float Y)[] StandardLandmarks112 =
    [
        (38.2946f, 51.6963f), // 画面左侧眼睛
        (73.5318f, 51.5014f), // 画面右侧眼睛
        (56.0252f, 71.7366f), // 鼻尖
        (41.5493f, 92.3655f), // 画面左侧嘴角
        (70.7299f, 92.2041f)  // 画面右侧嘴角
    ];

    private readonly object _nativeLock = new();
    private readonly string _modelDir;
    private Net? _detectorNet;
    private Net? _recognizerNet;
    private bool _isInitialized;

    public string? LastError { get; private set; }

    public FaceRecognitionService(string dependencyRoot)
    {
        _modelDir = Path.Combine(dependencyRoot, "Models");
    }

    public bool IsModelAvailable
    {
        get
        {
            var detectorPath = Path.Combine(_modelDir, DependencyPaths.FaceDetectionModelFileName);
            var recognizerPath = Path.Combine(_modelDir, DependencyPaths.FaceRecognitionModelFileName);
            return FileHasMinSize(detectorPath, DependencyPaths.MinFaceDetectionModelBytes) &&
                   FileHasMinSize(recognizerPath, DependencyPaths.MinFaceRecognitionModelBytes);
        }
    }

    public bool Initialize()
    {
        lock (_nativeLock)
        {
            if (_isInitialized) return true;
            if (!IsModelAvailable)
            {
                LastError = "缺少完整的 YuNet 或 SFace ONNX 模型文件。";
                return false;
            }

            // Assembly resolution can fail before execution reaches InitializeCore's
            // try block. Leave the engine inactive so the repair UI remains usable.
            try { return InitializeCore(); }
            catch (Exception ex) when (ex is FileNotFoundException or FileLoadException or BadImageFormatException or TypeLoadException)
            {
                LastError = "人脸识别依赖不可用，请重新下载或导入模型包。";
                System.Diagnostics.Debug.WriteLine(ex.Message);
                return false;
            }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private bool InitializeCore()
    {
        LastError = null;
        try
        {
            var detectorPath = Path.Combine(_modelDir, DependencyPaths.FaceDetectionModelFileName);
            var recognizerPath = Path.Combine(_modelDir, DependencyPaths.FaceRecognitionModelFileName);

            // 以字节数组反序列化 ONNX 模型，避免 Windows 中文/非 ASCII 路径问题。
            var detectorBytes = FaceDependencyInstaller.ReadVerifiedModel(detectorPath);
            var recognizerBytes = FaceDependencyInstaller.ReadVerifiedModel(recognizerPath);

            _detectorNet = CvDnn.ReadNetFromOnnx(detectorBytes);
            _recognizerNet = CvDnn.ReadNetFromOnnx(recognizerBytes);

            if (_detectorNet == null || _recognizerNet == null || _detectorNet.Empty() || _recognizerNet.Empty())
            {
                LastError = "ONNX 模型加载为空。";
                DisposeNativeObjects();
                return false;
            }

            _detectorNet.SetPreferableBackend(Backend.OPENCV);
            _detectorNet.SetPreferableTarget(Target.CPU);
            _recognizerNet.SetPreferableBackend(Backend.OPENCV);
            _recognizerNet.SetPreferableTarget(Target.CPU);

            _isInitialized = true;
            return true;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            System.Diagnostics.Debug.WriteLine($"[SystemTools] YuNet/SFace 初始化失败: {ex.Message}");
            DisposeNativeObjects();
            return false;
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public FaceExtractResult ExtractFace(
        Mat bgrFrame,
        bool rejectMultipleFaces = false,
        float scoreThreshold = 0.75f,
        float nmsThreshold = 0.30f)
    {
        lock (_nativeLock)
        {
            return ExtractFaceCore(bgrFrame, rejectMultipleFaces, scoreThreshold, nmsThreshold);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    public float[]? ExtractEmbeddingFromAligned112(Mat alignedBgr112)
    {
        lock (_nativeLock)
        {
            if (!_isInitialized || _recognizerNet == null || alignedBgr112.Empty())
            {
                return null;
            }

            return ExtractEmbeddingCore(alignedBgr112);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private FaceExtractResult ExtractFaceCore(
        Mat bgrFrame,
        bool rejectMultipleFaces,
        float scoreThreshold,
        float nmsThreshold)
    {
        if (!_isInitialized || _detectorNet == null || _recognizerNet == null)
        {
            return new FaceExtractResult(FaceExtractStatus.NotInitialized, null, null, 0,
                ErrorMessage: "人脸识别引擎尚未初始化。");
        }

        if (bgrFrame.Empty() || bgrFrame.Width <= 0 || bgrFrame.Height <= 0)
        {
            return new FaceExtractResult(FaceExtractStatus.Error, null, null, 0,
                ErrorMessage: "输入画面为空。");
        }

        try
        {
            var detections = DetectFacesCore(bgrFrame, scoreThreshold, nmsThreshold);
            if (detections.Count == 0)
            {
                return new FaceExtractResult(FaceExtractStatus.NoFace, null, null, 0);
            }

            var primary = detections
                .OrderByDescending(d => d.Width * d.Height)
                .First();

            var primaryBox = ToClampedFaceBox(primary.X, primary.Y, primary.Width, primary.Height, bgrFrame.Width, bgrFrame.Height);

            if (rejectMultipleFaces && detections.Count > 1)
            {
                return new FaceExtractResult(
                    FaceExtractStatus.MultipleFaces,
                    null,
                    primaryBox,
                    detections.Count,
                    primary.Score);
            }

            var minRequiredSize = Math.Max(
                MinimumFacePixelFloor,
                (int)Math.Round(Math.Min(bgrFrame.Width, bgrFrame.Height) * MinimumFaceFrameRatio));
            if (Math.Min(primaryBox.Width, primaryBox.Height) < minRequiredSize)
            {
                return new FaceExtractResult(
                    FaceExtractStatus.FaceTooSmall,
                    null,
                    primaryBox,
                    detections.Count,
                    primary.Score);
            }

            using var aligned = AlignFace112(bgrFrame, primary);
            var embedding = ExtractEmbeddingCore(aligned);
            if (embedding == null)
            {
                return new FaceExtractResult(
                    FaceExtractStatus.Error,
                    null,
                    primaryBox,
                    detections.Count,
                    primary.Score,
                    "特征向量提取失败。");
            }

            return new FaceExtractResult(
                FaceExtractStatus.Success,
                embedding,
                primaryBox,
                detections.Count,
                primary.Score);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SystemTools] 人脸检测/特征提取异常: {ex.Message}");
            return new FaceExtractResult(FaceExtractStatus.Error, null, null, 0, ErrorMessage: ex.Message);
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private List<DetectedFace> DetectFacesCore(Mat bgrFrame, float scoreThreshold, float nmsThreshold)
    {
        var origW = bgrFrame.Width;
        var origH = bgrFrame.Height;
        var maxSide = Math.Max(origW, origH);
        var scale = maxSide > MaxDetectionSide ? (float)MaxDetectionSide / maxSide : 1.0f;

        Mat? resized = null;
        Mat? padded = null;
        Mat? blob = null;
        Mat[] outputs = new Mat[YuNetOutputNames.Length];
        for (var i = 0; i < outputs.Length; i++)
        {
            outputs[i] = new Mat();
        }

        try
        {
            Mat inputForPad;
            if (scale < 0.999f)
            {
                var targetW = Math.Max(1, (int)Math.Round(origW * scale));
                var targetH = Math.Max(1, (int)Math.Round(origH * scale));
                resized = new Mat();
                Cv2.Resize(bgrFrame, resized, new Size(targetW, targetH), 0, 0, InterpolationFlags.Linear);
                inputForPad = resized;
            }
            else
            {
                inputForPad = bgrFrame;
            }

            var detectW = inputForPad.Width;
            var detectH = inputForPad.Height;
            var padW = ((detectW - 1) / 32 + 1) * 32;
            var padH = ((detectH - 1) / 32 + 1) * 32;

            Mat detectorInput;
            if (padW != detectW || padH != detectH)
            {
                padded = new Mat();
                Cv2.CopyMakeBorder(
                    inputForPad,
                    padded,
                    0,
                    padH - detectH,
                    0,
                    padW - detectW,
                    BorderTypes.Constant,
                    Scalar.All(0));
                detectorInput = padded;
            }
            else
            {
                detectorInput = inputForPad;
            }

            // YuNet 要求输入为 BGR（swapRB: false），尺寸为 32 的倍数。
            blob = CvDnn.BlobFromImage(detectorInput, 1.0, new Size(padW, padH), Scalar.All(0), swapRB: false, crop: false);
            _detectorNet!.SetInput(blob);
            _detectorNet.Forward(outputs, YuNetOutputNames);

            var candidateRects = new List<Rect2d>();
            var candidateScores = new List<float>();
            var candidateLandmarks = new List<(float X, float Y)[]>();
            var invScale = 1.0f / scale;

            for (var sIdx = 0; sIdx < YuNetStrides.Length; sIdx++)
            {
                var stride = YuNetStrides[sIdx];
                var cols = padW / stride;
                var rows = padH / stride;
                var cellCount = rows * cols;

                var clsData = CopyToFloatArray(outputs[sIdx]);
                var objData = CopyToFloatArray(outputs[sIdx + YuNetStrides.Length]);
                var bboxData = CopyToFloatArray(outputs[sIdx + YuNetStrides.Length * 2]);
                var kpsData = CopyToFloatArray(outputs[sIdx + YuNetStrides.Length * 3]);

                if (clsData.Length < cellCount ||
                    objData.Length < cellCount ||
                    bboxData.Length < cellCount * 4 ||
                    kpsData.Length < cellCount * 10)
                {
                    continue;
                }

                for (var r = 0; r < rows; r++)
                {
                    for (var c = 0; c < cols; c++)
                    {
                        var idx = r * cols + c;
                        var clsScore = Math.Clamp(clsData[idx], 0f, 1f);
                        var objScore = Math.Clamp(objData[idx], 0f, 1f);
                        var score = MathF.Sqrt(clsScore * objScore);
                        if (!float.IsFinite(score) || score < scoreThreshold)
                        {
                            continue;
                        }

                        var bOffset = idx * 4;
                        var dw = Math.Clamp(bboxData[bOffset + 2], -10f, 10f);
                        var dh = Math.Clamp(bboxData[bOffset + 3], -10f, 10f);
                        var cx = (c + bboxData[bOffset + 0]) * stride;
                        var cy = (r + bboxData[bOffset + 1]) * stride;
                        var bw = MathF.Exp(dw) * stride;
                        var bh = MathF.Exp(dh) * stride;

                        var x = (cx - bw * 0.5f) * invScale;
                        var y = (cy - bh * 0.5f) * invScale;
                        var w = bw * invScale;
                        var h = bh * invScale;
                        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(w) || !float.IsFinite(h) || w <= 1f || h <= 1f)
                        {
                            continue;
                        }

                        var landmarks = new (float X, float Y)[5];
                        var kOffset = idx * 10;
                        var validLandmarks = true;
                        for (var k = 0; k < 5; k++)
                        {
                            var lx = (kpsData[kOffset + k * 2] + c) * stride * invScale;
                            var ly = (kpsData[kOffset + k * 2 + 1] + r) * stride * invScale;
                            if (!float.IsFinite(lx) || !float.IsFinite(ly))
                            {
                                validLandmarks = false;
                                break;
                            }

                            landmarks[k] = (lx, ly);
                        }

                        if (!validLandmarks)
                        {
                            continue;
                        }

                        candidateRects.Add(new Rect2d(x, y, w, h));
                        candidateScores.Add(score);
                        candidateLandmarks.Add(landmarks);
                    }
                }
            }

            if (candidateRects.Count == 0)
            {
                return [];
            }

            CvDnn.NMSBoxes(candidateRects, candidateScores, scoreThreshold, nmsThreshold, out var keepIndices);
            var results = new List<DetectedFace>(keepIndices.Length);
            foreach (var keep in keepIndices)
            {
                if (keep >= 0 && keep < candidateRects.Count)
                {
                    var rect = candidateRects[keep];
                    results.Add(new DetectedFace(
                        rect.X,
                        rect.Y,
                        rect.Width,
                        rect.Height,
                        candidateScores[keep],
                        candidateLandmarks[keep]));
                }
            }

            return results;
        }
        finally
        {
            foreach (var output in outputs)
            {
                output.Dispose();
            }

            blob?.Dispose();
            padded?.Dispose();
            resized?.Dispose();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static Mat AlignFace112(Mat bgrFrame, DetectedFace face)
    {
        // LINQ would emit static Func<..., Point2f> fields on a compiler-generated type.
        var srcPoints = new Point2f[StandardLandmarks112.Length];
        var dstPoints = new Point2f[StandardLandmarks112.Length];
        for (var i = 0; i < srcPoints.Length; i++)
        {
            var source = face.Landmarks[i];
            var target = StandardLandmarks112[i];
            srcPoints[i] = new Point2f(source.X, source.Y);
            dstPoints[i] = new Point2f(target.X, target.Y);
        }
        using var srcMat = Mat.FromArray(srcPoints);
        using var dstMat = Mat.FromArray(dstPoints);
        using var inliers = new Mat();
        using var affine = Cv2.EstimateAffinePartial2D(
            srcMat,
            dstMat,
            inliers,
            RobustEstimationAlgorithms.LMEDS);

        if (affine != null && !affine.Empty())
        {
            var aligned = new Mat();
            Cv2.WarpAffine(
                bgrFrame,
                aligned,
                affine,
                new Size(AlignedFaceSize, AlignedFaceSize),
                InterpolationFlags.Linear,
                BorderTypes.Constant,
                Scalar.All(0));
            return aligned;
        }

        // 兜底：若仿射矩阵求解失败，退化为检测框裁剪并缩放至 112x112。
        var clamped = ToClampedFaceBox(face.X, face.Y, face.Width, face.Height, bgrFrame.Width, bgrFrame.Height);
        var roi = new Rect(
            Math.Max(0, clamped.X),
            Math.Max(0, clamped.Y),
            Math.Max(1, clamped.Width),
            Math.Max(1, clamped.Height));
        using var cropped = new Mat(bgrFrame, roi);
        var fallback = new Mat();
        Cv2.Resize(cropped, fallback, new Size(AlignedFaceSize, AlignedFaceSize), 0, 0, InterpolationFlags.Linear);
        return fallback;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private float[]? ExtractEmbeddingCore(Mat alignedBgr112)
    {
        // SFace 要求输入为 112x112 RGB（swapRB: true），不做像素缩放。
        using var blob = CvDnn.BlobFromImage(
            alignedBgr112,
            1.0,
            new Size(AlignedFaceSize, AlignedFaceSize),
            Scalar.All(0),
            swapRB: true,
            crop: false);
        _recognizerNet!.SetInput(blob);
        using var featureMat = _recognizerNet.Forward();

        var raw = CopyToFloatArray(featureMat);
        if (raw.Length != EmbeddingDimension)
        {
            return null;
        }

        double sumSq = 0;
        for (var i = 0; i < raw.Length; i++)
        {
            if (!float.IsFinite(raw[i]))
            {
                return null;
            }

            sumSq += (double)raw[i] * raw[i];
        }

        var norm = Math.Sqrt(sumSq);
        if (norm < 1e-12 || !double.IsFinite(norm))
        {
            return null;
        }

        var normalized = new float[EmbeddingDimension];
        for (var i = 0; i < EmbeddingDimension; i++)
        {
            normalized[i] = (float)(raw[i] / norm);
        }

        return normalized;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static float[] CopyToFloatArray(Mat mat)
    {
        if (mat.Empty())
        {
            return [];
        }

        var total = (int)mat.Total();
        if (total <= 0)
        {
            return [];
        }

        Mat source = mat;
        Mat? tempFloat = null;
        Mat? tempContinuous = null;
        try
        {
            if (source.Depth() != MatType.CV_32F)
            {
                tempFloat = new Mat();
                source.ConvertTo(tempFloat, MatType.CV_32F);
                source = tempFloat;
            }

            if (!source.IsContinuous())
            {
                tempContinuous = source.Clone();
                source = tempContinuous;
            }

            var result = new float[total];
            Marshal.Copy(source.Data, result, 0, total);
            return result;
        }
        finally
        {
            tempContinuous?.Dispose();
            tempFloat?.Dispose();
        }
    }

    private static FaceBox ToClampedFaceBox(double x, double y, double width, double height, int frameWidth, int frameHeight)
    {
        var x1 = Math.Clamp((int)Math.Round(x), 0, Math.Max(0, frameWidth - 1));
        var y1 = Math.Clamp((int)Math.Round(y), 0, Math.Max(0, frameHeight - 1));
        var x2 = Math.Clamp((int)Math.Round(x + width), x1 + 1, frameWidth);
        var y2 = Math.Clamp((int)Math.Round(y + height), y1 + 1, frameHeight);
        return new FaceBox(x1, y1, Math.Max(1, x2 - x1), Math.Max(1, y2 - y1), frameWidth, frameHeight);
    }

    public static double ClampSimilarityThreshold(double value) =>
        Math.Clamp(double.IsFinite(value) ? value : DefaultSimilarityThreshold, MinSimilarityThreshold, MaxSimilarityThreshold);

    public static double ComputeCosineSimilarity(float[] a, float[] b)
    {
        if (a.Length != EmbeddingDimension || b.Length != EmbeddingDimension)
        {
            return -1.0;
        }

        double dot = 0;
        double normASq = 0;
        double normBSq = 0;
        for (var i = 0; i < EmbeddingDimension; i++)
        {
            var va = a[i];
            var vb = b[i];
            if (!float.IsFinite(va) || !float.IsFinite(vb))
            {
                return -1.0;
            }

            dot += (double)va * vb;
            normASq += (double)va * va;
            normBSq += (double)vb * vb;
        }

        var denom = Math.Sqrt(normASq * normBSq);
        if (denom < 1e-12 || !double.IsFinite(denom))
        {
            return -1.0;
        }

        return Math.Clamp(dot / denom, -1.0, 1.0);
    }

    public string EncodeToString(float[] encoding)
    {
        if (encoding.Length != EmbeddingDimension)
        {
            throw new ArgumentException($"人脸特征向量长度必须为 {EmbeddingDimension}。", nameof(encoding));
        }

        var bytes = new byte[EmbeddingDimension * sizeof(float)];
        Buffer.BlockCopy(encoding, 0, bytes, 0, bytes.Length);
        return Convert.ToBase64String(bytes);
    }

    public float[]? DecodeFromString(string? str)
    {
        if (string.IsNullOrWhiteSpace(str))
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(str);
            if (bytes.Length != EmbeddingDimension * sizeof(float))
            {
                return null;
            }

            var result = new float[EmbeddingDimension];
            Buffer.BlockCopy(bytes, 0, result, 0, bytes.Length);

            double normSq = 0;
            for (var i = 0; i < EmbeddingDimension; i++)
            {
                if (!float.IsFinite(result[i]))
                {
                    return null;
                }

                normSq += (double)result[i] * result[i];
            }

            return normSq >= 1e-12 ? result : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool FileHasMinSize(string path, long minBytes)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        try
        {
            return new FileInfo(path).Length >= minBytes;
        }
        catch
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_nativeLock)
        {
            if (_isInitialized) DisposeNativeObjects();
        }

        GC.SuppressFinalize(this);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void DisposeNativeObjects()
    {
        _detectorNet?.Dispose();
        _recognizerNet?.Dispose();
        _detectorNet = null;
        _recognizerNet = null;
        _isInitialized = false;
    }

    // 使用纯 BCL 字段，避免 PluginService.InitializePlugins 枚举 ExportedTypes 时触发 OpenCvSharp 提前加载。
    private sealed record DetectedFace(
        double X,
        double Y,
        double Width,
        double Height,
        float Score,
        (float X, float Y)[] Landmarks);
}
