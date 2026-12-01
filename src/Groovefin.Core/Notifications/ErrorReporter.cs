using System.Globalization;
using Groovefin.Core.Api;
using Groovefin.Core.Downloads;
using Groovefin.Core.Playback;
using Groovefin.Core.Services;
using Microsoft.Extensions.Logging;

namespace Groovefin.Core.Notifications;

/// <summary>
/// <see cref="IErrorReporter"/> that turns exceptions into short, localized InfoBar messages and logs
/// the details.
/// </summary>
public sealed partial class ErrorReporter(
    INotificationService notifications,
    IStringResources strings,
    ILogger<ErrorReporter> logger) : IErrorReporter
{
    public void Report(Exception exception, string operationKey)
    {
        ArgumentNullException.ThrowIfNull(exception);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationKey);

        if (exception is OperationCanceledException)
        {
            return;
        }

        var (messageKey, expected) = Classify(exception);
        if (expected)
        {
            LogExpected(exception, operationKey);
        }
        else
        {
            LogUnexpected(exception, operationKey);
        }

        var message = exception is JellyfinException { StatusCode: { } status }
            ? strings.Format(messageKey, ((int)status).ToString(CultureInfo.CurrentCulture))
            : strings.GetString(messageKey);

        notifications.Show(new AppNotification(NotificationSeverity.Error, strings.GetString(operationKey), message));
    }

    private static (string MessageKey, bool Expected) Classify(Exception exception) => exception switch
    {
        JellyfinException { IsUnauthorized: true } => ("Error_Unauthorized", true),
        JellyfinException { StatusCode: null } => ("Error_Unreachable", true),
        JellyfinException => ("Error_Server", true),
        PlaybackException { InnerException: UnauthorizedAccessException } => ("Error_StreamRefused", true),
        PlaybackException => ("Error_StreamFailed", true),
        NotDownloadedException => ("Error_NotDownloaded", true),
        IOException or UnauthorizedAccessException => ("Error_Storage", true),
        _ => ("Error_Unexpected", false),
    };

    [LoggerMessage(Level = LogLevel.Warning, Message = "{Operation} failed")]
    private partial void LogExpected(Exception exception, string operation);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Operation} failed unexpectedly")]
    private partial void LogUnexpected(Exception exception, string operation);
}
