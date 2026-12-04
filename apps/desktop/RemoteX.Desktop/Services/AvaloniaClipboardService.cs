using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input.Platform;
using Avalonia.Threading;
using Microsoft.Extensions.Logging;
using RemoteX.Contracts.Services;
using RemoteX.Core.Errors;
using RemoteX.Core.Results;

namespace RemoteX.Desktop.Services;

/// <summary>
/// Implements <see cref="IClipboardService"/> via Avalonia's TopLevel clipboard API with graceful error handling.
/// </summary>
public sealed class AvaloniaClipboardService : IClipboardService
{
    private readonly ILogger<AvaloniaClipboardService> _logger;

    public AvaloniaClipboardService(ILogger<AvaloniaClipboardService> logger)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<OperationResult> CopyTextAsync(string text, string label, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text))
        {
            return OperationResult.Failure(
                ErrorCode.ValidationFailed,
                $"Nothing available to copy for {label}.",
                $"No {label} is available to copy.");
        }

        try
        {
            IClipboard? clipboard = await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (global::Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                    desktop.MainWindow is { } window)
                {
                    return TopLevel.GetTopLevel(window)?.Clipboard;
                }

                return null;
            });

            if (clipboard is null)
            {
                _logger.LogWarning("Clipboard unavailable while copying {Label}.", label);
                return OperationResult.Failure(
                    ErrorCode.ClipboardUnavailable,
                    "Clipboard service unavailable.",
                    $"Unable to access system clipboard to copy {label}.");
            }

            await Dispatcher.UIThread.InvokeAsync(async () => await clipboard.SetTextAsync(text));
            _logger.LogInformation("Copied {Label} to clipboard.", label);
            return OperationResult.Success();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Clipboard copy failed for {Label}.", label);
            return OperationResult.Failure(
                ErrorCode.ClipboardUnavailable,
                ex.Message,
                $"Could not copy {label} because the clipboard is currently locked by another application.",
                isTransient: true);
        }
    }
}
