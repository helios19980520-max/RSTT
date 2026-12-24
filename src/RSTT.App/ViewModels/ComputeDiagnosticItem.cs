using RSTT.Core.Models;

namespace RSTT.App.ViewModels;

public sealed record ComputeDiagnosticItem(
    string Name,
    string State,
    string Status,
    string Version,
    string RequiredVersion,
    string DetectedPath,
    string RemediationUrl)
{
    /// <summary>Good, Neutral or Bad. A missing part is normal on a PC without an NVIDIA card.</summary>
    public string Tone { get; private init; } = "Neutral";

    public string Glyph => Tone switch { "Good" => "\uE73E", "Bad" => "\uE711", _ => "\uE738" };

    public bool CanFix => Tone != "Good" && RemediationUrl.Length > 0;

    public string VersionText => (Version.Length, RequiredVersion.Length) switch
    {
        (0, 0) => string.Empty,
        (0, _) => $"Needs version {RequiredVersion}",
        (_, 0) => $"Version {Version}",
        _ => $"Version {Version} (needs {RequiredVersion})",
    };

    public static ComputeDiagnosticItem FromLayer(ComputeLayerStatus layer) =>
        new(
            FormatName(layer.Layer),
            layer.State == ComputeLayerState.NotTested ? "Not tested" : layer.State.ToString(),
            layer.Status,
            layer.Version,
            layer.RequiredVersion,
            layer.DetectedPath,
            layer.RemediationUrl)
        {
            Tone = layer.State switch
            {
                ComputeLayerState.Ready or ComputeLayerState.Active => "Good",
                ComputeLayerState.Failed or ComputeLayerState.Incompatible => "Bad",
                _ => "Neutral",
            },
        };

    private static string FormatName(ComputeReadinessLayer layer) =>
        layer switch
        {
            ComputeReadinessLayer.SystemRuntime => "VC++ runtime",
            ComputeReadinessLayer.CudaRuntime => "CUDA runtime",
            ComputeReadinessLayer.Cudnn => "cuDNN",
            ComputeReadinessLayer.SherpaCudaRuntime => "RSTT CUDA worker",
            ComputeReadinessLayer.WhisperCudaRuntime => "Whisper CUDA worker",
            ComputeReadinessLayer.ProviderLoad => "ONNX CUDA provider",
            ComputeReadinessLayer.ModelCompatibility => "Model compatibility",
            ComputeReadinessLayer.RecognizerLoad => "Recognizer load",
            ComputeReadinessLayer.ActiveInference => "Active inference",
            _ => layer.ToString(),
        };
}
