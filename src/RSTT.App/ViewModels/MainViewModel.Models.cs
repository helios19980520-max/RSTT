using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows.Data;
using RSTT.App.Infrastructure;
using RSTT.Core.Models;
using RSTT.Core.State;

namespace RSTT.App.ViewModels;

/// <summary>The model catalogue: finding, downloading, choosing and deleting speech models.</summary>
public sealed partial class MainViewModel
{
    private CancellationTokenSource? _modelDownloadCancellation;
    private string _modelSearchText = string.Empty;
    private string _selectedModelFilter = "All";
    private bool _isDownloadingModel;
    private bool _isUpdatingModels;

    public ObservableCollection<ModelCard> Models { get; } = [];

    public ObservableCollection<ModelCard> InstalledModels { get; } = [];

    public ICollectionView ModelsView { get; private set; } = null!;

    public AsyncRelayCommand DownloadModelCommand { get; private set; } = null!;

    public AsyncRelayCommand UseModelCommand { get; private set; } = null!;

    public AsyncRelayCommand SetDefaultModelCommand { get; private set; } = null!;

    public AsyncRelayCommand CheckModelCommand { get; private set; } = null!;

    public AsyncRelayCommand DeleteModelCommand { get; private set; } = null!;

    public RelayCommand PauseDownloadCommand { get; private set; } = null!;

    public RelayCommand OpenModelsFolderCommand { get; private set; } = null!;

    public IReadOnlyList<string> ModelFilters { get; } = ["All", "Installed", "Live", "Multilingual", "GPU"];

    public string ModelSearchText
    {
        get => _modelSearchText;
        set
        {
            if (SetProperty(ref _modelSearchText, value))
            {
                RefreshModelsView();
            }
        }
    }

    public string SelectedModelFilter
    {
        get => _selectedModelFilter;
        set
        {
            if (value is not null && SetProperty(ref _selectedModelFilter, value))
            {
                RefreshModelsView();
            }
        }
    }

    public bool HasMatchingModels => !ModelsView.IsEmpty;

    /// <summary>The model that is loaded, or will be as soon as RSTT listens.</summary>
    public ModelCard? ActiveModel => Models.FirstOrDefault(model => model.IsActive);

    /// <summary>Lets the Dashboard list switch between installed models.</summary>
    public string? ActiveModelId
    {
        get => ActiveModel?.Id;
        set
        {
            // The list control clears its selection while the list is being rebuilt.
            if (value is null || _isUpdatingModels || value == ActiveModelId ||
                InstalledModels.FirstOrDefault(model => model.Id == value) is not { } model)
            {
                return;
            }

            UseModelCommand.Execute(model);
        }
    }

    public bool ShowOnboarding => ActiveModel is null && !IsDownloadingModel;

    public string ModelStorageText
    {
        get
        {
            var used = InstalledModels.Sum(model => model.Information.InstalledSizeBytes);
            var installed = InstalledModels.Count == 1 ? "1 model installed" : $"{InstalledModels.Count} models installed";
            return InstalledModels.Count == 0
                ? $"No model installed yet · {FreeSpaceText()}"
                : $"{installed} · {ByteSize.Format(used)} used · {FreeSpaceText()}";
        }
    }

    public bool IsDownloadingModel
    {
        get => _isDownloadingModel;
        private set
        {
            if (SetProperty(ref _isDownloadingModel, value))
            {
                RaiseModelProperties();
            }
        }
    }

    private void InitializeModels()
    {
        DownloadModelCommand = new AsyncRelayCommand(
            parameter => DownloadModelAsync((ModelCard)parameter!), () => !IsDownloadingModel, ReportCommandFailure);
        UseModelCommand = new AsyncRelayCommand(
            parameter => UseModelAsync((ModelCard)parameter!), () => !IsDownloadingModel, ReportCommandFailure);
        SetDefaultModelCommand = new AsyncRelayCommand(
            parameter => SetDefaultModelAsync((ModelCard)parameter!), () => !IsDownloadingModel, ReportCommandFailure);
        CheckModelCommand = new AsyncRelayCommand(
            parameter => CheckModelAsync((ModelCard)parameter!), () => !IsDownloadingModel, ReportCommandFailure);
        DeleteModelCommand = new AsyncRelayCommand(
            parameter => DeleteModelAsync((ModelCard)parameter!), () => !IsDownloadingModel, ReportCommandFailure);
        PauseDownloadCommand = new RelayCommand(
            () => _modelDownloadCancellation?.Cancel(), () => IsDownloadingModel);
        OpenModelsFolderCommand = new RelayCommand(() => OpenFolder(_paths.ModelsDirectory));

        ModelsView = CollectionViewSource.GetDefaultView(Models);
        ModelsView.Filter = item => MatchesSearch((ModelCard)item);
        ModelsView.SortDescriptions.Add(new SortDescription(nameof(ModelCard.GroupOrder), ListSortDirection.Ascending));
        ModelsView.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ModelCard.Group)));
    }

    private void RefreshModels()
    {
        var moved = false;
        foreach (var information in _modelManager.GetAvailableModels())
        {
            var isDefault = string.Equals(
                information.Id, _settings.Current.DefaultModelId, StringComparison.OrdinalIgnoreCase);
            var card = Models.FirstOrDefault(model => model.Id == information.Id);
            if (card is null)
            {
                card = new ModelCard(information);
                card.Update(information, isDefault);
                Models.Add(card);
                moved = true;
            }
            else
            {
                moved |= card.Update(information, isDefault);
            }
        }

        if (moved)
        {
            _isUpdatingModels = true;
            InstalledModels.Clear();
            foreach (var model in Models.Where(model => model.IsInstalled))
            {
                InstalledModels.Add(model);
            }

            _isUpdatingModels = false;
            RefreshModelsView();
        }

        RaiseModelProperties();
    }

    private void RefreshModelsView()
    {
        ModelsView.Refresh();
        OnPropertyChanged(nameof(HasMatchingModels));
    }

    private bool MatchesSearch(ModelCard model)
    {
        var search = ModelSearchText.Trim();
        var descriptor = model.Information.Descriptor;
        var matches = search.Length == 0 ||
            new[] { model.FullName, model.Name, model.Description, model.Languages, model.Publisher, descriptor?.Family }
                .Any(text => text?.Contains(search, StringComparison.CurrentCultureIgnoreCase) == true);
        return matches && SelectedModelFilter switch
        {
            "Installed" => model.IsInstalled,
            "Live" => descriptor?.StreamingMode is
                SpeechStreamingMode.NativeStreaming or SpeechStreamingMode.BufferedStreaming,
            "Multilingual" => descriptor?.Languages.Count > 2,
            "GPU" => descriptor?.CudaSupported == true,
            _ => true,
        };
    }

    private async Task DownloadModelAsync(ModelCard model)
    {
        if (IsDownloadingModel)
        {
            return;
        }

        IsDownloadingModel = true;
        model.IsDownloading = true;
        model.Progress = 0;
        model.ProgressText = "Preparing the download…";
        ActionMessage = $"Downloading {model.Name}.";
        _modelDownloadCancellation?.Dispose();
        _modelDownloadCancellation = new CancellationTokenSource();

        // A working model keeps listening while another one downloads. Only a session
        // that has nothing to run yet is shown as downloading.
        var stateBeforeDownload = _applicationState.Current;
        var showDownloadState = stateBeforeDownload.State is
            ApplicationState.Initializing or ApplicationState.ModelMissing or ApplicationState.Error;
        if (showDownloadState)
        {
            _applicationState.TransitionTo(ApplicationState.ModelDownloading, "Downloading local speech model…");
        }

        var progress = new Progress<ModelDownloadProgress>(update =>
        {
            if (!model.IsDownloading)
            {
                return;
            }

            model.Progress = update.Percentage;
            var rate = update.BytesPerSecond <= 0
                ? string.Empty
                : $" · {update.BytesPerSecond / 1024d / 1024d:N1} MB/s";
            var eta = update.Eta is null
                ? string.Empty
                : $" · {FormatDuration(update.Eta.Value)} left";
            model.ProgressText = update.TotalBytes <= 0
                ? update.Message
                : $"{ByteSize.Format(update.BytesReceived)} of {ByteSize.Format(update.TotalBytes)}{rate}{eta}";
        });

        try
        {
            await _modelManager.DownloadAsync(model.Id, progress, _modelDownloadCancellation.Token).ConfigureAwait(true);
            await _modelManager.SelectAsync(model.Id, _modelDownloadCancellation.Token).ConfigureAwait(true);
            RefreshModels();
            model.ProgressText = string.Empty;
            var resume = _coordinator.IsListening;
            await _coordinator.ReloadModelAsync().ConfigureAwait(true);
            if (resume)
            {
                await _coordinator.StartAsync().ConfigureAwait(true);
            }

            ActionMessage = $"{model.Name} is installed and ready.";
            Page = AppPage.Dashboard;
        }
        catch (OperationCanceledException)
        {
            model.ProgressText = "Download paused. Press Download to continue.";
            RestoreStateAfterDownload("Model download paused");
            ActionMessage = "The download is paused. What was already downloaded is kept.";
        }
        catch (Exception)
        {
            model.ProgressText = "The download failed. Press Download to try again.";
            RestoreStateAfterDownload("Model download failed");
            throw;
        }
        finally
        {
            model.IsDownloading = false;
            IsDownloadingModel = false;
            _modelDownloadCancellation?.Dispose();
            _modelDownloadCancellation = null;
            RefreshModels();
        }

        void RestoreStateAfterDownload(string missingModelMessage)
        {
            // A failed reload after the download has already reported its own state.
            if (_applicationState.Current.State != ApplicationState.ModelDownloading)
            {
                return;
            }

            if (stateBeforeDownload.State == ApplicationState.Error)
            {
                _applicationState.TransitionTo(
                    ApplicationState.Error,
                    stateBeforeDownload.StatusMessage,
                    stateBeforeDownload.Error);
            }
            else
            {
                _applicationState.TransitionTo(ApplicationState.ModelMissing, missingModelMessage);
            }
        }
    }

    private async Task UseModelAsync(ModelCard model)
    {
        try
        {
            if (!model.CanUse)
            {
                return;
            }

            var restart = IsListening;
            if (restart)
            {
                if (!ConfirmationWindow.Ask(
                        $"Switch to {model.Name}?",
                        "RSTT finishes the current words, loads the other model, and then continues listening.",
                        "Switch"))
                {
                    return;
                }

                await _coordinator.StopAsync().ConfigureAwait(true);
            }

            ActionMessage = $"Loading {model.Name}…";
            await _modelManager.SelectAsync(model.Id).ConfigureAwait(true);
            await _coordinator.ReloadModelAsync().ConfigureAwait(true);
            if (restart)
            {
                await _coordinator.StartAsync().ConfigureAwait(true);
            }

            ActionMessage = $"{model.Name} is now in use.";
        }
        finally
        {
            // Also shows the previous model again when the switch was cancelled or failed.
            RefreshModels();
        }
    }

    private async Task SetDefaultModelAsync(ModelCard model)
    {
        await _modelManager.SetDefaultAsync(model.Id).ConfigureAwait(true);
        RefreshModels();
        ActionMessage = $"RSTT will start with {model.Name} from now on.";
    }

    private async Task CheckModelAsync(ModelCard model)
    {
        RefreshModels();
        if (!model.IsInstalled)
        {
            await DownloadModelAsync(model).ConfigureAwait(true);
            return;
        }

        if (model.IsActive)
        {
            var resume = IsListening;
            await _coordinator.ReloadModelAsync().ConfigureAwait(true);
            if (resume)
            {
                await _coordinator.StartAsync().ConfigureAwait(true);
            }
        }

        ActionMessage = $"The files of {model.Name} are complete.";
    }

    private async Task DeleteModelAsync(ModelCard model)
    {
        if (!model.IsInstalled ||
            !ConfirmationWindow.Ask(
                $"Delete {model.Name}?",
                $"This removes {model.Size} of model files from this PC. You can download the model again later.",
                "Delete",
                isDestructive: true))
        {
            return;
        }

        var deletingActiveModel = model.IsActive;
        if (deletingActiveModel)
        {
            await _coordinator.UnloadModelAsync().ConfigureAwait(true);
        }

        await _modelManager.DeleteAsync(model.Id).ConfigureAwait(true);
        RefreshModels();
        var fallback = deletingActiveModel ? InstalledModels.FirstOrDefault() : null;
        if (fallback is not null)
        {
            await _modelManager.SelectAsync(fallback.Id).ConfigureAwait(true);
            await _coordinator.ReloadModelAsync().ConfigureAwait(true);
            RefreshModels();
        }

        ActionMessage = fallback is null
            ? $"{model.Name} was deleted."
            : $"{model.Name} was deleted. RSTT now uses {fallback.Name}.";
    }

    private void OnModelChanged(object? sender, ModelInformation model) =>
        System.Windows.Application.Current.Dispatcher.BeginInvoke(RefreshModels);

    private void RaiseModelProperties()
    {
        OnPropertyChanged(nameof(ActiveModel));
        OnPropertyChanged(nameof(ActiveModelId));
        OnPropertyChanged(nameof(ShowOnboarding));
        OnPropertyChanged(nameof(ModelStorageText));
        DownloadModelCommand.RaiseCanExecuteChanged();
        UseModelCommand.RaiseCanExecuteChanged();
        SetDefaultModelCommand.RaiseCanExecuteChanged();
        CheckModelCommand.RaiseCanExecuteChanged();
        DeleteModelCommand.RaiseCanExecuteChanged();
        PauseDownloadCommand.RaiseCanExecuteChanged();
        StartStopCommand.RaiseCanExecuteChanged();
        TestAudioCommand.RaiseCanExecuteChanged();
    }

    private string FreeSpaceText()
    {
        try
        {
            var drive = new DriveInfo(Path.GetPathRoot(Path.GetFullPath(_paths.ModelsDirectory))!);
            return $"{ByteSize.Format(drive.AvailableFreeSpace)} free on {drive.Name.TrimEnd('\\')}";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return "free space unknown";
        }
    }
}
