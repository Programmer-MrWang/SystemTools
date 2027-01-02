using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using KaldiNativeFbankSharp;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Vosk;

namespace SystemTools.VoskWorker;

internal interface ISpeechRecognitionModel : IDisposable
{
    IRecognitionSession CreateSession();
}

internal interface IRecognitionSession : IDisposable
{
    bool HasPendingSegments => false;
    WorkerMessage? AcceptAudio(byte[] audio);
    bool TryBeginPartialRecognition();
    Task<string?> GetPartialTextAsync();
    Task<string?> RecognizeNextSegmentAsync() => Task.FromResult<string?>(null);
    void DiscardPendingSegments() { }
    Task<string> GetFinalTextAsync();
}

internal static class SpeechRecognitionModelFactory
{
    private const string MarkerFileName = "copyright.txt";
    private const string MarkerPrefix = "Officially certified by SystemTools";

    public static ISpeechRecognitionModel Load(string modelDirectory)
    {
        var markerPath = Path.Combine(modelDirectory, MarkerFileName);
        if (!File.Exists(markerPath))
        {
            throw new InvalidDataException($"Model certificate is missing: {markerPath}");
        }

        var marker = File.ReadAllText(markerPath).Trim();
        if (!marker.StartsWith(MarkerPrefix, StringComparison.Ordinal))
        {
            throw new InvalidDataException("The model certificate is invalid.");
        }

        var modelName = marker[MarkerPrefix.Length..].Trim().TrimStart('-', ':', '\uFF1A').Trim();
        if (modelName.Contains("SenseVoice", StringComparison.OrdinalIgnoreCase))
        {
            return new SenseVoiceRecognitionModel(modelDirectory);
        }

        if (modelName.Contains("Vosk", StringComparison.OrdinalIgnoreCase))
        {
            return new VoskRecognitionModel(modelDirectory);
        }

        if (LooksLikeSenseVoiceModel(modelDirectory))
        {
            return new SenseVoiceRecognitionModel(modelDirectory);
        }

        if (LooksLikeVoskModel(modelDirectory))
        {
            return new VoskRecognitionModel(modelDirectory);
        }

        throw new NotSupportedException(
            string.IsNullOrWhiteSpace(modelName)
                ? "Unable to determine the speech recognition model type."
                : $"Unsupported speech recognition model: {modelName}");
    }

    private static bool LooksLikeSenseVoiceModel(string path) =>
        File.Exists(Path.Combine(path, "model_quant.onnx")) &&
        File.Exists(Path.Combine(path, "am.mvn")) &&
        File.Exists(Path.Combine(path, "tokens.json"));

    private static bool LooksLikeVoskModel(string path) =>
        Directory.Exists(Path.Combine(path, "am")) &&
        Directory.Exists(Path.Combine(path, "conf")) &&
        Directory.Exists(Path.Combine(path, "graph"));
}

internal sealed class VoskRecognitionModel : ISpeechRecognitionModel
{
    private readonly Model _model;

    public VoskRecognitionModel(string modelDirectory)
    {
        Vosk.Vosk.SetLogLevel(-1);
        _model = new Model(modelDirectory);
    }

    public IRecognitionSession CreateSession() => new VoskRecognitionSession(_model);

    public void Dispose() => _model.Dispose();

    private sealed class VoskRecognitionSession(Model model) : IRecognitionSession
    {
        private readonly VoskRecognizer _recognizer = new(model, 16000);
        private string _lastPartial = string.Empty;
        private bool _disposed;

        public WorkerMessage? AcceptAudio(byte[] audio)
        {
            if (_disposed)
            {
                return null;
            }

            if (_recognizer.AcceptWaveform(audio, audio.Length))
            {
                var text = ReadText(_recognizer.Result(), "text");
                _lastPartial = string.Empty;
                return string.IsNullOrWhiteSpace(text)
                    ? null
                    : new WorkerMessage("final", text, null);
            }

            var partial = ReadText(_recognizer.PartialResult(), "partial");
            if (string.IsNullOrWhiteSpace(partial) ||
                string.Equals(partial, _lastPartial, StringComparison.Ordinal))
            {
                return null;
            }

            _lastPartial = partial;
            return new WorkerMessage("partial", partial, null);
        }

        public bool TryBeginPartialRecognition() => false;

        public Task<string?> GetPartialTextAsync() => Task.FromResult<string?>(null);

        public Task<string> GetFinalTextAsync() => Task.FromResult(
            _disposed ? string.Empty : ReadText(_recognizer.FinalResult(), "text"));

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _recognizer.Dispose();
        }

        private static string ReadText(string json, string propertyName)
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty(propertyName, out var value)
                ? value.GetString() ?? string.Empty
                : string.Empty;
        }
    }
}

internal sealed class SenseVoiceRecognitionModel : ISpeechRecognitionModel
{
    private const int FeatureDimension = 560;
    private const int LanguageAuto = 0;
    private const int TextNormalizationWithItn = 14;
    private readonly InferenceSession _session;
    private readonly string[] _tokens;
    private readonly float[] _addShift;
    private readonly float[] _rescale;
    private readonly SemaphoreSlim _inferenceLock = new(1, 1);
    private volatile bool _disposed;

    public SenseVoiceRecognitionModel(string modelDirectory)
    {
        var modelPath = RequireFile(modelDirectory, "model_quant.onnx");
        var cmvnPath = RequireFile(modelDirectory, "am.mvn");
        var tokensPath = RequireFile(modelDirectory, "tokens.json");

        (_addShift, _rescale) = ReadCmvn(cmvnPath);
        _tokens = JsonSerializer.Deserialize<string[]>(File.ReadAllText(tokensPath))
                  ?? throw new InvalidDataException("tokens.json is invalid.");

        using var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1
        };
        _session = new InferenceSession(modelPath, options);
    }

    public IRecognitionSession CreateSession()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        return new SenseVoiceRecognitionSession(this);
    }

    internal async Task<string> RecognizeAsync(float[] features, int frameCount)
    {
        if (frameCount <= 0)
        {
            return string.Empty;
        }

        var lfrFeatures = ApplyLfrAndCmvn(features, frameCount);
        var lfrFrameCount = lfrFeatures.Length / FeatureDimension;
        if (lfrFrameCount == 0)
        {
            return string.Empty;
        }

        await _inferenceLock.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            var inputs = new List<NamedOnnxValue>
            {
                NamedOnnxValue.CreateFromTensor(
                    "speech",
                    new DenseTensor<float>(
                        lfrFeatures,
                        new[] { 1, lfrFrameCount, FeatureDimension })),
                NamedOnnxValue.CreateFromTensor(
                    "speech_lengths",
                    new DenseTensor<int>(new[] { lfrFrameCount }, new[] { 1 })),
                NamedOnnxValue.CreateFromTensor(
                    "language",
                    new DenseTensor<int>(new[] { LanguageAuto }, new[] { 1 })),
                NamedOnnxValue.CreateFromTensor(
                    "textnorm",
                    new DenseTensor<int>(new[] { TextNormalizationWithItn }, new[] { 1 }))
            };

            using var outputs = _session.Run(inputs);
            var logits = outputs.First(x => x.Name == "ctc_logits").AsTensor<float>();
            var outputLengths = outputs.First(x => x.Name == "encoder_out_lens").AsTensor<int>();
            return DecodeCtc(logits, outputLengths.FirstOrDefault());
        }
        finally
        {
            _inferenceLock.Release();
        }
    }

    private float[] ApplyLfrAndCmvn(float[] features, int frameCount)
    {
        const int melBins = 80;
        const int lfrWindow = 7;
        const int lfrStride = 6;
        const int leftPadding = 3;
        var outputFrames = (frameCount + lfrStride - 1) / lfrStride;
        var output = new float[outputFrames * FeatureDimension];

        for (var outputFrame = 0; outputFrame < outputFrames; outputFrame++)
        {
            for (var windowFrame = 0; windowFrame < lfrWindow; windowFrame++)
            {
                var sourceFrame = outputFrame * lfrStride + windowFrame - leftPadding;
                sourceFrame = Math.Clamp(sourceFrame, 0, frameCount - 1);
                var sourceOffset = sourceFrame * melBins;
                var destinationOffset = outputFrame * FeatureDimension + windowFrame * melBins;
                Array.Copy(features, sourceOffset, output, destinationOffset, melBins);
            }

            var frameOffset = outputFrame * FeatureDimension;
            for (var dimension = 0; dimension < FeatureDimension; dimension++)
            {
                output[frameOffset + dimension] =
                    (output[frameOffset + dimension] + _addShift[dimension]) * _rescale[dimension];
            }
        }

        return output;
    }

    private string DecodeCtc(Tensor<float> logits, int outputLength)
    {
        var dimensions = logits.Dimensions.ToArray();
        if (dimensions.Length != 3 || dimensions[0] != 1)
        {
            throw new InvalidDataException("Unexpected ctc_logits shape.");
        }

        var timeSteps = Math.Min(outputLength, dimensions[1]);
        var vocabularySize = dimensions[2];
        var data = logits.ToArray();
        var pieces = new List<string>();
        var previousToken = -1;

        for (var time = 0; time < timeSteps; time++)
        {
            var offset = time * vocabularySize;
            var bestToken = 0;
            var bestScore = data[offset];
            for (var token = 1; token < vocabularySize; token++)
            {
                var score = data[offset + token];
                if (score > bestScore)
                {
                    bestScore = score;
                    bestToken = token;
                }
            }

            if (bestToken != previousToken && bestToken != 0 && bestToken < _tokens.Length)
            {
                var piece = _tokens[bestToken];
                if (!IsControlToken(piece))
                {
                    pieces.Add(piece);
                }
            }

            previousToken = bestToken;
        }

        var text = string.Concat(pieces).Replace('\u2581', ' ').Trim();
        return Regex.Replace(text, @"\s+", " ");
    }

    private static bool IsControlToken(string token) =>
        token is "<unk>" or "<s>" or "</s>" ||
        (token.StartsWith("<|", StringComparison.Ordinal) &&
         token.EndsWith("|>", StringComparison.Ordinal));

    private static (float[] AddShift, float[] Rescale) ReadCmvn(string path)
    {
        var content = File.ReadAllText(path);
        var addShift = ReadCmvnVector(content, "AddShift");
        var rescale = ReadCmvnVector(content, "Rescale");
        if (addShift.Length != FeatureDimension || rescale.Length != FeatureDimension)
        {
            throw new InvalidDataException("am.mvn must contain 560-dimensional CMVN vectors.");
        }

        return (addShift, rescale);
    }

    private static float[] ReadCmvnVector(string content, string section)
    {
        var match = Regex.Match(
            content,
            $@"<{section}>.*?\[(?<values>.*?)\]",
            RegexOptions.Singleline | RegexOptions.CultureInvariant);
        if (!match.Success)
        {
            throw new InvalidDataException($"am.mvn does not contain {section}.");
        }

        return match.Groups["values"].Value
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)
            .Select(value => float.Parse(value, CultureInfo.InvariantCulture))
            .ToArray();
    }

    private static string RequireFile(string directory, string fileName)
    {
        var path = Path.Combine(directory, fileName);
        return File.Exists(path)
            ? path
            : throw new FileNotFoundException($"SenseVoice model file is missing: {fileName}", path);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        // Queued calls must observe disposal after acquiring the gate. The semaphore
        // has no wait handle and is left for GC so late waiters can release it safely.
        _inferenceLock.Wait();
        try
        {
            if (_disposed) return;
            _disposed = true;
            _session.Dispose();
        }
        finally
        {
            _inferenceLock.Release();
        }
    }

    internal sealed class SenseVoiceRecognitionSession : IRecognitionSession
    {
        internal const int SampleRate = 16000;
        internal const int MelBins = 80;
        internal const int SpeechLevelThreshold = 450;
        private const int MinimumPartialSamples = SampleRate / 2;
        private const int PartialIntervalSamples = SampleRate;
        private const int DefaultMinNaturalSegmentSamples = SampleRate * 3;
        private const int DefaultNaturalSilenceSamples = (int)(SampleRate * 1.2);
        private const int DefaultSoftMaxSegmentSamples = SampleRate * 15;
        private const int DefaultSoftSilenceSamples = (int)(SampleRate * 0.35);
        private const int DefaultHardMaxSegmentSamples = SampleRate * 20;
        private const int DefaultHardSplitLookbackSamples = (int)(SampleRate * 1.5);
        private const int MaxPendingSegments = 16;

        private readonly Func<float[], int, Task<string>> _recognizeAsync;
        private readonly int _minNaturalSegmentSamples;
        private readonly int _naturalSilenceSamples;
        private readonly int _softMaxSegmentSamples;
        private readonly int _softSilenceSamples;
        private readonly int _hardMaxSegmentSamples;
        private readonly int _hardSplitLookbackSamples;
        private readonly object _syncRoot = new();
        private readonly List<float> _features = [];
        private readonly List<AudioCheckpoint> _checkpoints = [];
        private readonly Queue<SealedSegment> _pendingSegments = new();
        private OnlineFbank _fbank = CreateFbank();
        private int _segmentSampleCount;
        private int _segmentSilenceSamples;
        private int _lastPartialSampleCount;
        private int _activeSegmentId;
        private int _partialRecognitionRunning;
        private bool _segmentHasSpeech;
        private bool _inputFinished;
        private bool _disposed;

        public SenseVoiceRecognitionSession(SenseVoiceRecognitionModel model)
            : this(model.RecognizeAsync)
        {
        }

        internal SenseVoiceRecognitionSession(
            Func<float[], int, Task<string>> recognizeAsync,
            int minNaturalSegmentSamples = DefaultMinNaturalSegmentSamples,
            int naturalSilenceSamples = DefaultNaturalSilenceSamples,
            int softMaxSegmentSamples = DefaultSoftMaxSegmentSamples,
            int softSilenceSamples = DefaultSoftSilenceSamples,
            int hardMaxSegmentSamples = DefaultHardMaxSegmentSamples,
            int hardSplitLookbackSamples = DefaultHardSplitLookbackSamples)
        {
            _recognizeAsync = recognizeAsync;
            _minNaturalSegmentSamples = minNaturalSegmentSamples;
            _naturalSilenceSamples = naturalSilenceSamples;
            _softMaxSegmentSamples = softMaxSegmentSamples;
            _softSilenceSamples = softSilenceSamples;
            _hardMaxSegmentSamples = hardMaxSegmentSamples;
            _hardSplitLookbackSamples = hardSplitLookbackSamples;
        }

        public bool HasPendingSegments
        {
            get
            {
                lock (_syncRoot)
                {
                    return !_disposed && _pendingSegments.Count > 0;
                }
            }
        }

        internal int CurrentFeatureFrameCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _features.Count / MelBins;
                }
            }
        }

        internal int ActiveSegmentId
        {
            get
            {
                lock (_syncRoot)
                {
                    return _activeSegmentId;
                }
            }
        }

        internal int PendingSegmentCount
        {
            get
            {
                lock (_syncRoot)
                {
                    return _pendingSegments.Count;
                }
            }
        }

        public WorkerMessage? AcceptAudio(byte[] audio)
        {
            lock (_syncRoot)
            {
                if (_disposed || _inputFinished)
                {
                    return null;
                }

                var sampleCount = audio.Length / sizeof(short);
                if (sampleCount == 0)
                {
                    return null;
                }

                var samples = new float[sampleCount];
                double squaredSum = 0;
                for (var i = 0; i < sampleCount; i++)
                {
                    var pcmSample = BitConverter.ToInt16(audio, i * sizeof(short));
                    samples[i] = pcmSample;
                    squaredSum += (double)pcmSample * pcmSample;
                }

                var rms = Math.Sqrt(squaredSum / sampleCount);
                _segmentSampleCount += sampleCount;
                if (rms >= SpeechLevelThreshold)
                {
                    _segmentHasSpeech = true;
                    _segmentSilenceSamples = 0;
                }
                else
                {
                    _segmentSilenceSamples += sampleCount;
                }

                _features.AddRange(_fbank.GetFbank(samples));
                _checkpoints.Add(new AudioCheckpoint(_features.Count, _segmentSampleCount, rms));

                EvaluateSegmentationLocked();
                return null;
            }
        }

        public bool TryBeginPartialRecognition()
        {
            lock (_syncRoot)
            {
                if (_disposed || _inputFinished ||
                    !_segmentHasSpeech ||
                    _segmentSampleCount < MinimumPartialSamples ||
                    _segmentSampleCount - _lastPartialSampleCount < PartialIntervalSamples ||
                    Interlocked.CompareExchange(ref _partialRecognitionRunning, 1, 0) != 0)
                {
                    return false;
                }

                _lastPartialSampleCount = _segmentSampleCount;
                return true;
            }
        }

        public async Task<string?> GetPartialTextAsync()
        {
            try
            {
                var (features, frameCount, segmentId) = SnapshotFeatures(final: false);
                if (frameCount <= 0)
                {
                    return null;
                }

                var text = await _recognizeAsync(features, frameCount);
                lock (_syncRoot)
                {
                    if (_disposed || _inputFinished || segmentId != _activeSegmentId)
                    {
                        return null;
                    }
                }

                return text;
            }
            finally
            {
                Interlocked.Exchange(ref _partialRecognitionRunning, 0);
            }
        }

        public async Task<string?> RecognizeNextSegmentAsync()
        {
            SealedSegment segment;
            lock (_syncRoot)
            {
                if (_disposed || _pendingSegments.Count == 0)
                {
                    return null;
                }

                segment = _pendingSegments.Dequeue();
            }

            if (segment.FrameCount <= 0)
            {
                return string.Empty;
            }

            return await _recognizeAsync(segment.Features, segment.FrameCount);
        }

        public void DiscardPendingSegments()
        {
            lock (_syncRoot)
            {
                _pendingSegments.Clear();
            }
        }

        public Task<string> GetFinalTextAsync()
        {
            var (features, frameCount, _) = SnapshotFeatures(final: true);
            return frameCount <= 0
                ? Task.FromResult(string.Empty)
                : _recognizeAsync(features, frameCount);
        }

        internal (float[] Features, int FrameCount, int SegmentId) SnapshotFeaturesForTest(bool final) =>
            SnapshotFeatures(final);

        private (float[] Features, int FrameCount, int SegmentId) SnapshotFeatures(bool final)
        {
            lock (_syncRoot)
            {
                if (_disposed)
                {
                    return ([], 0, _activeSegmentId);
                }

                if (final && !_inputFinished)
                {
                    _inputFinished = true;
                    _fbank.InputFinished();
                    _features.AddRange(_fbank.GetFbank([]));
                }

                if (!_segmentHasSpeech || _features.Count < MelBins)
                {
                    return ([], 0, _activeSegmentId);
                }

                return (_features.ToArray(), _features.Count / MelBins, _activeSegmentId);
            }
        }

        private void EvaluateSegmentationLocked()
        {
            if (!_segmentHasSpeech)
            {
                if (_segmentSampleCount >= _hardMaxSegmentSamples)
                {
                    // Pure silence: discard buffered features without spending ONNX inference.
                    ResetSegmentBufferLocked(preserveTail: [], remainingSampleCount: 0, hasSpeech: false);
                }

                return;
            }

            var naturalPauseReached = _segmentSampleCount >= _minNaturalSegmentSamples &&
                                      _segmentSilenceSamples >= _naturalSilenceSamples;
            var softLimitPauseReached = _segmentSampleCount >= _softMaxSegmentSamples &&
                                        _segmentSilenceSamples >= _softSilenceSamples;
            if (naturalPauseReached || softLimitPauseReached)
            {
                FlushAndSealEntireSegmentLocked();
                return;
            }

            if (_segmentSampleCount >= _hardMaxSegmentSamples)
            {
                SplitAtLowestEnergyBoundaryLocked();
            }
        }

        private void FlushAndSealEntireSegmentLocked()
        {
            _fbank.InputFinished();
            _features.AddRange(_fbank.GetFbank([]));

            if (_features.Count >= MelBins)
            {
                EnqueueSegmentLocked(_features.ToArray());
            }

            ResetSegmentBufferLocked(preserveTail: [], remainingSampleCount: 0, hasSpeech: false);
        }

        private void SplitAtLowestEnergyBoundaryLocked()
        {
            var lookbackStart = Math.Max(0, _segmentSampleCount - _hardSplitLookbackSamples);
            AudioCheckpoint? bestCheckpoint = null;

            for (var i = 0; i < _checkpoints.Count; i++)
            {
                var checkpoint = _checkpoints[i];
                if (checkpoint.SampleCount < lookbackStart ||
                    checkpoint.FeatureOffset <= 0 ||
                    checkpoint.FeatureOffset >= _features.Count)
                {
                    continue;
                }

                if (bestCheckpoint is null || checkpoint.Rms < bestCheckpoint.Value.Rms)
                {
                    bestCheckpoint = checkpoint;
                }
            }

            if (bestCheckpoint is null)
            {
                FlushAndSealEntireSegmentLocked();
                return;
            }

            var splitOffset = bestCheckpoint.Value.FeatureOffset;
            var sealedFeatures = new float[splitOffset];
            _features.CopyTo(0, sealedFeatures, 0, splitOffset);
            var tailLength = _features.Count - splitOffset;
            var tailFeatures = new float[tailLength];
            _features.CopyTo(splitOffset, tailFeatures, 0, tailLength);

            if (sealedFeatures.Length >= MelBins)
            {
                EnqueueSegmentLocked(sealedFeatures);
            }

            var remainingSamples = Math.Max(0, _segmentSampleCount - bestCheckpoint.Value.SampleCount);
            ResetSegmentBufferLocked(
                preserveTail: tailFeatures,
                remainingSampleCount: remainingSamples,
                hasSpeech: true);
        }

        private void EnqueueSegmentLocked(float[] features)
        {
            if (_pendingSegments.Count >= MaxPendingSegments)
            {
                throw new InvalidOperationException("语音识别积压过多，请稍后重试或使用较小的模型。");
            }

            _pendingSegments.Enqueue(new SealedSegment(features, features.Length / MelBins));
        }

        private void ResetSegmentBufferLocked(
            float[] preserveTail,
            int remainingSampleCount,
            bool hasSpeech)
        {
            _fbank.Dispose();
            _fbank = CreateFbank();
            _features.Clear();
            if (preserveTail.Length > 0)
            {
                _features.AddRange(preserveTail);
            }

            _checkpoints.Clear();
            _segmentSampleCount = remainingSampleCount;
            _segmentSilenceSamples = 0;
            _lastPartialSampleCount = 0;
            _segmentHasSpeech = hasSpeech;
            _activeSegmentId++;
        }

        private static OnlineFbank CreateFbank() => new(
            dither: 0,
            snip_edges: true,
            sample_rate: SampleRate,
            num_bins: MelBins,
            frame_shift: 10,
            frame_length: 25,
            energy_floor: 0,
            debug_mel: false,
            window_type: "hamming");

        public void Dispose()
        {
            lock (_syncRoot)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                _fbank.Dispose();
                _features.Clear();
                _checkpoints.Clear();
                _pendingSegments.Clear();
            }
        }

        private readonly record struct AudioCheckpoint(int FeatureOffset, int SampleCount, double Rms);

        private readonly record struct SealedSegment(float[] Features, int FrameCount);
    }
}

internal sealed record WorkerMessage(
    string Type,
    string? Text = null,
    string? Message = null,
    double? Level = null);
