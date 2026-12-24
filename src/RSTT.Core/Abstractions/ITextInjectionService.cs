using RSTT.Core.Models;

namespace RSTT.Core.Abstractions;

/// <summary>Delivers recognized text to the focused application when the user asks for it.</summary>
public interface ITextInjectionService
{
    Task<TextInjectionResult> InjectAsync(
        InjectionRequest request,
        CancellationToken cancellationToken = default);
}

public enum TextInjectionStatus
{
    Success,
    TargetChanged,
    SelfFocused,
    Unavailable,
    Failed,
}

public sealed record TextInjectionResult(
    TextInjectionStatus Status,
    string? DiagnosticMessage = null,
    int SendInputCallCount = 0)
{
    public bool Succeeded => Status == TextInjectionStatus.Success;
}
