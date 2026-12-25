using System.Collections.ObjectModel;
using RSTT.App.Infrastructure;
using RSTT.App.Services;
using RSTT.Core.Abstractions;
using RSTT.Core.Models;

namespace RSTT.App.ViewModels;

/// <summary>The sound RSTT listens to.</summary>
public sealed partial class MainViewModel
{
    private AudioDevice? _selectedAudioDevice;
    private AudioDevice? _capturedDevice;
    private bool _isUpdatingDevices;
    private bool _isTestingAudio;
    private double _audioLevel;
    private double _audioPeak;

    public ObservableCollection<AudioDevice> AudioDevices { get; } = [];

    public AsyncRelayCommand TestAudioCommand { get; private set; } = null!;

    public AudioDevice? SelectedAudioDevice
    {
        get => _selectedAudioDevice;
        set
        {
            // The list control clears its selection while the list is being rebuilt.
            if (value is null || _isUpdatingDevices || value.Id == _selectedAudioDevice?.Id)
            {
                return;
            }

            _selectedAudioDevice = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(AudioSourceText));
            _settings.Current.AudioDeviceId = value.Id.Length == 0 ? null : value.Id;
            _settings.Current.AudioDeviceName = AudioDeviceChoices.NameToSave(value);
            _audioCapture.SelectDevice(_settings.Current.AudioDeviceId);
            PersistSettings();
        }
    }

    public string SelectedAudioDeviceName => SelectedAudioDevice?.Name ?? "No output device";

    /// <summary>The device being captured, or the one that will be.</summary>
    public string AudioSourceText => (_capturedDevice
        ?? (SelectedAudioDevice?.Id.Length == 0 ? AudioDevices.FirstOrDefault(device => device.IsDefault) : null)
        ?? SelectedAudioDevice)?.Name ?? "No audio device";

    public bool IsTestingAudio
    {
        get => _isTestingAudio;
        private set
        {
            if (SetProperty(ref _isTestingAudio, value))
            {
                OnPropertyChanged(nameof(TestAudioText));
                TestAudioCommand.RaiseCanExecuteChanged();
            }
        }
    }

    public string TestAudioText => IsTestingAudio ? "Testing…" : "Test";

    public double AudioLevel
    {
        get => _audioLevel;
        private set => SetProperty(ref _audioLevel, value);
    }

    public double AudioPeak
    {
        get => _audioPeak;
        private set => SetProperty(ref _audioPeak, value);
    }

    private void InitializeAudio() => TestAudioCommand = new AsyncRelayCommand(
        TestAudioAsync, () => !IsTestingAudio && !IsListening, ReportCommandFailure);

    private async Task RefreshAudioDevicesAsync()
    {
        try
        {
            var devices = await LoadAudioDevicesAsync().ConfigureAwait(true);
            if (devices.Count == 0)
            {
                ReportProblem("Windows reports no connected speakers or headphones.");
            }
        }
        catch (Exception exception)
        {
            LogAudioDeviceEnumerationFailed(_logger, exception);
            ReportProblem(exception.Message);
        }
    }

    private async Task<IReadOnlyList<AudioDevice>> LoadAudioDevicesAsync()
    {
        var devices = await _audioCapture.GetOutputDevicesAsync().ConfigureAwait(true);
        var settings = _settings.Current;
        var choices = AudioDeviceChoices.Build(devices, settings.AudioDeviceId, settings.AudioDeviceName);
        if (settings.AudioDeviceId != choices.DeviceId || settings.AudioDeviceName != choices.DeviceName)
        {
            settings.AudioDeviceId = choices.DeviceId;
            settings.AudioDeviceName = choices.DeviceName;
            PersistSettings();
        }

        if (!AudioDevices.SequenceEqual(choices.Items))
        {
            _isUpdatingDevices = true;
            try
            {
                AudioDevices.Clear();
                foreach (var device in choices.Items)
                {
                    AudioDevices.Add(device);
                }
            }
            finally
            {
                _isUpdatingDevices = false;
            }
        }

        _selectedAudioDevice = choices.Selected;
        OnPropertyChanged(nameof(SelectedAudioDevice));
        OnPropertyChanged(nameof(AudioSourceText));
        return devices;
    }

    private void OnAudioDevicesChanged(object? sender, EventArgs eventArgs)
    {
        System.Windows.Application.Current?.Dispatcher.BeginInvoke(async () =>
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                await LoadAudioDevicesAsync().ConfigureAwait(true);
            }
            catch (Exception exception)
            {
                LogAudioDeviceEnumerationFailed(_logger, exception);
            }

            ReportCapturedDevice();
        });
    }

    private void ReportCapturedDevice()
    {
        var captured = _audioCapture.ActiveDevice;
        if (!IsListening || captured == _capturedDevice)
        {
            return;
        }

        _capturedDevice = captured;
        OnPropertyChanged(nameof(AudioSourceText));
        ActionMessage = captured is null
            ? "No audio device is connected. RSTT continues when one is."
            : $"Listening to {captured.Name}.";
    }

    private async Task TestAudioAsync()
    {
        if (IsTestingAudio || IsListening)
        {
            return;
        }

        IsTestingAudio = true;
        using var cancellation = new CancellationTokenSource();
        try
        {
            await _audioCapture.StartAsync(_settings.Current.AudioDeviceId, cancellation.Token).ConfigureAwait(true);
            ActionMessage = "Play any sound. The bars should move.";
            var heardSound = false;
            var drainTask = Task.Run(
                async () =>
                {
                    try
                    {
                        await foreach (var _ in _audioCapture.ReadChunksAsync(cancellation.Token).ConfigureAwait(false))
                        {
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                },
                CancellationToken.None);
            for (var step = 0; step < 50; step++)
            {
                await Task.Delay(100).ConfigureAwait(true);
                heardSound |= AudioPeak > 0.001;
            }

            cancellation.Cancel();
            await _audioCapture.StopAsync().ConfigureAwait(true);
            await drainTask.ConfigureAwait(true);
            ActionMessage = heardSound
                ? "The test heard sound. This audio source works."
                : "The test heard nothing. Play some sound and test again, or choose another audio source.";
        }
        finally
        {
            cancellation.Cancel();
            await _audioCapture.StopAsync().ConfigureAwait(true);
            IsTestingAudio = false;
        }
    }

    private void OnAudioLevelChanged(object? sender, AudioLevelEventArgs eventArgs)
    {
        System.Windows.Application.Current.Dispatcher.BeginInvoke(() =>
        {
            AudioLevel = eventArgs.Level;
            AudioPeak = eventArgs.Peak;
        });
    }
}
