using CommunityToolkit.Mvvm.ComponentModel;
using System;
using System.Text.Json.Serialization;
using SystemTools.Services;

namespace SystemTools.Settings;

public class FaceRecognitionSettings : ObservableObject
{
    private string? _faceTemplate;
    private string? _modelId;
    private double _similarityThreshold = FaceRecognitionService.DefaultSimilarityThreshold;
    private string _statusMessage = string.Empty;
    private string _captureButtonText = "捕获并保存人脸";
    private string _cameraPlaceholderText = "正在准备摄像头画面";
    private string _cameraBadgeText = "摄像头已连接";
    private string _backupPasswordTipText = string.Empty;
    private bool _hasError;
    private bool _canRetry;
    private bool _cameraReady;
    private bool _hasBackupPassword;
    private bool _isMirrorPreview = true;
    private bool _faceDetected;
    private bool _canSetDefaultCamera;
    private bool _operating;
    private bool _operationFinished;

    /// <summary>
    /// 已录入的人脸特征（Base64 编码的 128 维 float 向量）
    /// </summary>
    public string? FaceTemplate
    {
        get => _faceTemplate;
        set
        {
            if (SetProperty(ref _faceTemplate, value))
            {
                OnPropertyChanged(nameof(IsLegacyTemplate));
                OnPropertyChanged(nameof(HasTemplate));
            }
        }
    }

    /// <summary>
    /// 生成当前特征向量所使用的模型标识；旧版 Dlib 模板该字段为空。
    /// </summary>
    public string? ModelId
    {
        get => _modelId;
        set
        {
            if (SetProperty(ref _modelId, value))
            {
                OnPropertyChanged(nameof(IsLegacyTemplate));
            }
        }
    }

    /// <summary>
    /// SFace 余弦相似度阈值（越大越严格，范围 0.25–0.70）。
    /// </summary>
    public double SimilarityThreshold
    {
        get => _similarityThreshold;
        set
        {
            var clamped = FaceRecognitionService.ClampSimilarityThreshold(value);
            if (Math.Abs(clamped - _similarityThreshold) >= 0.0001)
            {
                SetProperty(ref _similarityThreshold, clamped);
            }
        }
    }

    /// <summary>
    /// 保留旧版 Dlib 欧氏距离阈值字段以兼容历史凭据反序列化；新版 SFace 不再使用此字段。
    /// </summary>
    public double Threshold { get; set; } = 0.5;

    [JsonIgnore]
    public bool HasTemplate => !string.IsNullOrWhiteSpace(_faceTemplate);

    [JsonIgnore]
    public bool IsLegacyTemplate =>
        !string.IsNullOrWhiteSpace(_faceTemplate) &&
        !string.Equals(_modelId, FaceRecognitionService.CurrentModelId, StringComparison.Ordinal);

    [JsonIgnore]
    public string StatusMessage
    {
        get => _statusMessage;
        set => SetProperty(ref _statusMessage, value);
    }

    [JsonIgnore]
    public string CaptureButtonText
    {
        get => _captureButtonText;
        set => SetProperty(ref _captureButtonText, value);
    }

    [JsonIgnore]
    public string CameraPlaceholderText
    {
        get => _cameraPlaceholderText;
        set => SetProperty(ref _cameraPlaceholderText, value);
    }

    [JsonIgnore]
    public string CameraBadgeText
    {
        get => _cameraBadgeText;
        set => SetProperty(ref _cameraBadgeText, value);
    }

    [JsonIgnore]
    public bool HasError
    {
        get => _hasError;
        set => SetProperty(ref _hasError, value);
    }

    [JsonIgnore]
    public bool CanRetry
    {
        get => _canRetry;
        set => SetProperty(ref _canRetry, value);
    }

    [JsonIgnore]
    public bool CameraReady
    {
        get => _cameraReady;
        set => SetProperty(ref _cameraReady, value);
    }

    [JsonIgnore]
    public bool HasBackupPassword
    {
        get => _hasBackupPassword;
        set => SetProperty(ref _hasBackupPassword, value);
    }

    [JsonIgnore]
    public string BackupPasswordTipText
    {
        get => _backupPasswordTipText;
        set => SetProperty(ref _backupPasswordTipText, value);
    }

    [JsonIgnore]
    public bool IsMirrorPreview
    {
        get => _isMirrorPreview;
        set => SetProperty(ref _isMirrorPreview, value);
    }

    [JsonIgnore]
    public bool FaceDetected
    {
        get => _faceDetected;
        set => SetProperty(ref _faceDetected, value);
    }

    [JsonIgnore]
    public bool CanSetDefaultCamera
    {
        get => _canSetDefaultCamera;
        set => SetProperty(ref _canSetDefaultCamera, value);
    }

    [JsonIgnore]
    public bool Operating
    {
        get => _operating;
        set => SetProperty(ref _operating, value);
    }

    [JsonIgnore]
    public bool OperationFinished
    {
        get => _operationFinished;
        set => SetProperty(ref _operationFinished, value);
    }
}
