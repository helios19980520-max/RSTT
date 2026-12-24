using RSTT.App.Infrastructure;
using RSTT.Core.Models;

namespace RSTT.App.ViewModels;

/// <summary>One speech model on the Models page. It is kept while its state changes.</summary>
public sealed class ModelCard(ModelInformation information) : ObservableObject
{
    public const string InstalledGroup = "Installed";
    public const string AvailableGroup = "Available to download";
    public const string LaterGroup = "Planned";

    private ModelInformation _information = information;
    private bool _isDefault;
    private bool _isDownloading;
    private double _progress;
    private string _progressText = string.Empty;

    public ModelInformation Information => _information;

    public string Id => _information.Id;

    public string FullName => _information.DisplayName;

    public string Name => _information.Descriptor is { ShortName.Length: > 0 } descriptor
        ? descriptor.ShortName
        : _information.DisplayName;

    public string Publisher => _information.Descriptor?.Publisher.Split('·')[0].Trim() ?? string.Empty;

    public string Description => _information.Description;

    public string Languages => _information.Descriptor?.LanguageDescription ?? string.Empty;

    public string License => _information.Descriptor?.License ?? string.Empty;

    public string PageUrl => _information.Descriptor?.SourceUrl ?? string.Empty;

    public string Size => _information.DownloadSizeBytes <= 0 ? "Not published yet" : ByteSize.Format(_information.DownloadSizeBytes);

    public string Style => _information.Descriptor?.StreamingMode is
        SpeechStreamingMode.NativeStreaming or SpeechStreamingMode.BufferedStreaming
            ? "Word by word, while people speak"
            : "Phrase by phrase, after a short pause";

    public string RunsOn => _information.Descriptor?.CudaSupported == true ? "CPU or NVIDIA GPU" : "CPU";

    public bool IsInstalled => _information.IsInstalled && _information.Availability == ModelAvailability.Ready;

    public bool IsActive => IsInstalled && _information.IsActive;

    public bool IsRecommended => _information.IsRecommended;

    public bool IsDefault => _isDefault && IsInstalled;

    public bool IsPreview => _information.Descriptor?.IntegrationStatus == ModelIntegrationStatus.Preview;

    public bool CanUse => IsInstalled && !_information.IsActive;

    public bool CanDownload => !IsInstalled && !IsDownloading &&
        _information.Descriptor?.IntegrationStatus is ModelIntegrationStatus.Available or ModelIntegrationStatus.Preview;

    public bool CanBeDefault => IsInstalled && !_isDefault;

    public string Group => IsInstalled
        ? InstalledGroup
        : _information.Descriptor?.IntegrationStatus is ModelIntegrationStatus.Available or ModelIntegrationStatus.Preview
            ? AvailableGroup
            : LaterGroup;

    public int GroupOrder => Group switch { InstalledGroup => 0, AvailableGroup => 1, _ => 2 };

    public bool IsDownloading
    {
        get => _isDownloading;
        set
        {
            if (SetProperty(ref _isDownloading, value))
            {
                OnPropertyChanged(nameof(CanDownload));
            }
        }
    }

    public double Progress
    {
        get => _progress;
        set => SetProperty(ref _progress, Math.Clamp(value, 0, 100));
    }

    /// <summary>What the current or last download did.</summary>
    public string ProgressText
    {
        get => _progressText;
        set => SetProperty(ref _progressText, value);
    }

    /// <summary>Takes over a new state. Returns whether the card moves to another group.</summary>
    public bool Update(ModelInformation information, bool isDefault)
    {
        var group = Group;
        if (_information == information && _isDefault == isDefault)
        {
            return false;
        }

        _information = information;
        _isDefault = isDefault;
        OnPropertyChanged(string.Empty);
        return group != Group;
    }
}
