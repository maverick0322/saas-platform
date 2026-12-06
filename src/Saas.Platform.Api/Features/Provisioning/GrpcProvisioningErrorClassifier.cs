using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using Grpc.Core;

namespace Saas.Platform.Api.Features.Provisioning;

internal sealed record GrpcProvisioningCallResult<TResponse>(
    TResponse? Response,
    ProvisioningStageResult? Failure)
{
    public bool Succeeded => Response is not null && Failure is null;

    public static GrpcProvisioningCallResult<TResponse> Success(TResponse response)
        => new(response, null);

    public static GrpcProvisioningCallResult<TResponse> Failed(ProvisioningStageResult failure)
        => new(default, failure);
}

/// <summary>
/// Clasifica respuestas de error gRPC en <see cref="ProvisioningStageOutcomeKind"/>
/// distinguiendo fallos TLS/configuración/validación (terminales), resultados externos inciertos
/// (<see cref="ProvisioningStageOutcomeKind.UncertainTimeout"/>) y fallos transitorios inequívocos (PLAT-05C).
/// Nunca asume transitoriedad automática para excepciones desconocidas ni registra mensajes crudos.
/// </summary>
internal static class GrpcProvisioningErrorClassifier
{
    public static async Task<GrpcProvisioningCallResult<TResponse>> ExecuteGrpcCallAsync<TResponse>(
        Func<Metadata, DateTime, CancellationToken, Task<TResponse>> rpcCall,
        string internalServiceKey,
        DateTime deadlineUtc,
        string servicePrefix,
        ILogger logger,
        CancellationToken cancellationToken)
    {
        var metadata = new Metadata
        {
            { "x-internal-service-key", internalServiceKey }
        };

        try
        {
            var response = await rpcCall(metadata, deadlineUtc, cancellationToken);
            return GrpcProvisioningCallResult<TResponse>.Success(response);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("{ServicePrefix} gRPC call was cancelled before completion.", servicePrefix);
            return GrpcProvisioningCallResult<TResponse>.Failed(new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.UncertainTimeout,
                ErrorCode: $"{servicePrefix}_TIMEOUT_UNCERTAIN",
                ErrorSummary: $"{servicePrefix} gRPC call timed out or was cancelled; verification required."));
        }
        catch (RpcException ex)
        {
            logger.LogWarning(
                "{ServicePrefix} gRPC call failed with status code {StatusCode}.",
                servicePrefix,
                ex.StatusCode);
            return GrpcProvisioningCallResult<TResponse>.Failed(
                ClassifyRpcException(ex, servicePrefix, cancellationToken));
        }
        catch (AuthenticationException ex)
        {
            logger.LogError(
                "{ServicePrefix} gRPC TLS authentication failed ({ExceptionType}).",
                servicePrefix,
                ex.GetType().Name);
            return GrpcProvisioningCallResult<TResponse>.Failed(new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: $"{servicePrefix}_TLS_VALIDATION_FAILED",
                ErrorSummary: $"{servicePrefix} TLS server certificate validation failed."));
        }
        catch (HttpRequestException ex)
        {
            var isTls = IsTlsOrTransportSecurityException(ex);
            var isIndeterminate = !isTls && IsIndeterminateDisconnect(ex);
            logger.LogWarning(
                "{ServicePrefix} gRPC transport failed ({ExceptionType}, IsTls={IsTls}, IsIndeterminate={IsIndeterminate}).",
                servicePrefix,
                ex.GetType().Name,
                isTls,
                isIndeterminate);

            if (isTls)
            {
                return GrpcProvisioningCallResult<TResponse>.Failed(new ProvisioningStageResult(
                    ProvisioningStageOutcomeKind.TerminalFailure,
                    ErrorCode: $"{servicePrefix}_TLS_VALIDATION_FAILED",
                    ErrorSummary: $"{servicePrefix} TLS transport validation failed."));
            }

            if (isIndeterminate)
            {
                return GrpcProvisioningCallResult<TResponse>.Failed(new ProvisioningStageResult(
                    ProvisioningStageOutcomeKind.UncertainTimeout,
                    ErrorCode: $"{servicePrefix}_TRANSPORT_UNCERTAIN",
                    ErrorSummary: $"{servicePrefix} gRPC transport disconnected with indeterminate outcome; verification required."));
            }

            return GrpcProvisioningCallResult<TResponse>.Failed(new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TransientFailure,
                ErrorCode: $"{servicePrefix}_UNAVAILABLE",
                ErrorSummary: $"{servicePrefix} gRPC endpoint transport is temporarily unavailable."));
        }
        catch (InvalidOperationException ex)
        {
            logger.LogError(
                "{ServicePrefix} gRPC client configuration failed ({ExceptionType}).",
                servicePrefix,
                ex.GetType().Name);
            return GrpcProvisioningCallResult<TResponse>.Failed(new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: $"{servicePrefix}_CLIENT_CONFIGURATION_ERROR",
                ErrorSummary: $"{servicePrefix} gRPC client configuration is invalid."));
        }
        catch (Exception ex)
        {
            logger.LogError(
                "{ServicePrefix} gRPC call encountered unexpected non-retryable error ({ExceptionType}).",
                servicePrefix,
                ex.GetType().Name);
            return GrpcProvisioningCallResult<TResponse>.Failed(new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: $"{servicePrefix}_UNEXPECTED_ERROR",
                ErrorSummary: $"{servicePrefix} gRPC call encountered an unexpected non-retryable error."));
        }
    }

    public static ProvisioningStageResult ClassifyRpcException(
        RpcException exception,
        string servicePrefix,
        CancellationToken callerCancellationToken)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception.StatusCode == StatusCode.Cancelled && callerCancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException("Provisioning gRPC call was cancelled by caller or lease loss.", exception, callerCancellationToken);
        }

        // Detectar errores TLS encapsulados antes de clasificar estados gRPC (incluyendo Unavailable).
        if (IsTlsOrTransportSecurityException(exception.Status.DebugException)
            || IsTlsOrTransportSecurityException(exception.InnerException))
        {
            return new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: $"{servicePrefix}_TLS_VALIDATION_FAILED",
                ErrorSummary: $"{servicePrefix} TLS server validation failed.");
        }

        if (exception.StatusCode == StatusCode.Unavailable
            && (IsIndeterminateDisconnect(exception.Status.DebugException)
                || IsIndeterminateDisconnect(exception.InnerException)))
        {
            return new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.UncertainTimeout,
                ErrorCode: $"{servicePrefix}_DISCONNECT_UNCERTAIN",
                ErrorSummary: $"{servicePrefix} gRPC connection disconnected with indeterminate outcome; verification required.");
        }

        return exception.StatusCode switch
        {
            StatusCode.Cancelled => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.UncertainTimeout,
                ErrorCode: $"{servicePrefix}_CALL_CANCELLED_UNCERTAIN",
                ErrorSummary: $"{servicePrefix} gRPC call was cancelled remotely before confirmation; verification required."),

            StatusCode.DeadlineExceeded => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.UncertainTimeout,
                ErrorCode: $"{servicePrefix}_TIMEOUT_UNCERTAIN",
                ErrorSummary: $"{servicePrefix} gRPC call exceeded deadline; state verification required on retry."),

            StatusCode.Internal => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.UncertainTimeout,
                ErrorCode: $"{servicePrefix}_INTERNAL_UNCERTAIN",
                ErrorSummary: $"{servicePrefix} gRPC call ended with Internal status; external outcome is uncertain and requires verification."),

            StatusCode.Unknown => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.UncertainTimeout,
                ErrorCode: $"{servicePrefix}_UNKNOWN_UNCERTAIN",
                ErrorSummary: $"{servicePrefix} gRPC call ended with Unknown status; external outcome is uncertain and requires verification."),

            StatusCode.Unavailable => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TransientFailure,
                ErrorCode: $"{servicePrefix}_UNAVAILABLE",
                ErrorSummary: $"{servicePrefix} gRPC endpoint is temporarily unavailable."),

            StatusCode.Aborted => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TransientFailure,
                ErrorCode: $"{servicePrefix}_ABORTED",
                ErrorSummary: $"{servicePrefix} gRPC operation was aborted due to contention and can be retried."),

            StatusCode.ResourceExhausted => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TransientFailure,
                ErrorCode: $"{servicePrefix}_RESOURCE_EXHAUSTED",
                ErrorSummary: $"{servicePrefix} gRPC endpoint reported temporary saturation."),

            StatusCode.InvalidArgument => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: $"{servicePrefix}_INVALID_ARGUMENT",
                ErrorSummary: $"{servicePrefix} rejected provisioning request arguments."),

            StatusCode.Unauthenticated => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: $"{servicePrefix}_UNAUTHENTICATED",
                ErrorSummary: $"{servicePrefix} rejected internal service authentication credentials."),

            StatusCode.PermissionDenied => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: $"{servicePrefix}_PERMISSION_DENIED",
                ErrorSummary: $"{servicePrefix} denied permission for internal provisioning operation."),

            StatusCode.FailedPrecondition => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: string.Equals(servicePrefix, "IDENTITY", StringComparison.Ordinal)
                    ? "IDENTITY_PROVISIONING_CONFLICT"
                    : $"{servicePrefix}_FAILED_PRECONDITION",
                ErrorSummary: $"{servicePrefix} reported failed precondition or request conflict."),

            StatusCode.AlreadyExists => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: string.Equals(servicePrefix, "IDENTITY", StringComparison.Ordinal)
                    ? "INITIAL_ADMIN_ALREADY_EXISTS"
                    : $"{servicePrefix}_ALREADY_EXISTS",
                ErrorSummary: $"{servicePrefix} reported an already existing conflicting resource."),

            _ => new ProvisioningStageResult(
                ProvisioningStageOutcomeKind.TerminalFailure,
                ErrorCode: $"{servicePrefix}_GRPC_REJECTED",
                ErrorSummary: $"{servicePrefix} gRPC call failed with non-retryable status '{exception.StatusCode}'.")
        };
    }

    public static bool IsTlsOrTransportSecurityException(Exception? exception)
        => MatchesExceptionGraph(
            exception,
            static current => current is AuthenticationException or CryptographicException);

    public static bool IsIndeterminateDisconnect(Exception? exception)
        => MatchesExceptionGraph(
            exception,
            static current => current switch
            {
                IOException or TimeoutException => true,
                HttpRequestException httpEx => httpEx.HttpRequestError is
                    HttpRequestError.ResponseEnded or
                    HttpRequestError.HttpProtocolError or
                    HttpRequestError.ProxyTunnelError,
                SocketException socketEx => socketEx.SocketErrorCode is
                    SocketError.ConnectionReset or
                    SocketError.ConnectionAborted or
                    SocketError.Shutdown or
                    SocketError.TimedOut or
                    SocketError.Disconnecting or
                    SocketError.OperationAborted,
                _ => false
            });

    private static bool MatchesExceptionGraph(Exception? exception, Func<Exception, bool> predicate)
    {
        var current = exception;
        while (current is not null)
        {
            if (predicate(current))
            {
                return true;
            }

            if (current is AggregateException aggregate)
            {
                foreach (var inner in aggregate.InnerExceptions)
                {
                    if (MatchesExceptionGraph(inner, predicate))
                    {
                        return true;
                    }
                }

                return false;
            }

            current = current.InnerException;
        }

        return false;
    }
}
