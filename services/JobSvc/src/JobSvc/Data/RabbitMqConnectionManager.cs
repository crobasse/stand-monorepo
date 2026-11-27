using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace JobSvc.Data;

public sealed partial class RabbitMqConnectionManager : IRabbitMqConnectionManager
{
    private readonly IConnectionFactory _connectionFactory;
    private readonly ILogger<RabbitMqConnectionManager> _logger;
    private readonly SemaphoreSlim _semaphore = new(1, 1);
    private IConnection? _connection;
    private bool _disposed;

    public RabbitMqConnectionManager(
        IConnectionFactory connectionFactory,
        IOptions<RabbitMqOptions> options,
        ILogger<RabbitMqConnectionManager> logger)
    {
        _connectionFactory = connectionFactory;
        _logger = logger;
    }

    public bool IsConnected => Volatile.Read(ref _connection) is { IsOpen: true };

    public async Task<IConnection> GetConnectionAsync(CancellationToken ct = default)
    {
        var current = Volatile.Read(ref _connection);
        if (current is { IsOpen: true })
        {
            return current;
        }

        await _semaphore.WaitAsync(ct);
        try
        {
            current = Volatile.Read(ref _connection);
            if (current is { IsOpen: true })
            {
                return current;
            }

            // Dispose stale closed connection before creating a replacement to prevent background recovery leaks
            if (current is not null)
            {
                try
                {
                    await current.DisposeAsync();
                }
                catch (Exception ex)
                {
                    LogDisposePreviousFailed(_logger, ex);
                }
                Volatile.Write(ref _connection, null);
            }

            var fresh = await ConnectWithRetryAsync(ct);
            Volatile.Write(ref _connection, fresh);
            return fresh;
        }
        finally
        {
            _semaphore.Release();
        }
    }

    private async Task<IConnection> ConnectWithRetryAsync(CancellationToken ct)
    {
        var delay = TimeSpan.FromSeconds(1);
        const int maxDelaySeconds = 30;
        int attempt = 1;

        while (!ct.IsCancellationRequested)
        {
            try
            {
                LogConnecting(_logger, attempt);
                var connection = await _connectionFactory.CreateConnectionAsync(ct);

                connection.ConnectionShutdownAsync += (_, args) =>
                {
                    if (args.Initiator != ShutdownInitiator.Application)
                    {
                        LogConnectionLost(_logger, args.ReplyText);
                    }
                    return Task.CompletedTask;
                };

                connection.RecoverySucceededAsync += (_, _) =>
                {
                    LogConnectionRecovered(_logger);
                    return Task.CompletedTask;
                };

                connection.ConnectionRecoveryErrorAsync += (_, args) =>
                {
                    LogRecoveryAttemptFailed(_logger, args.Exception);
                    return Task.CompletedTask;
                };

                LogConnectionSuccess(_logger, attempt);
                return connection;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                int jitterMs = Random.Shared.Next(0, 500);
                TimeSpan wait = delay + TimeSpan.FromMilliseconds(jitterMs);
                LogConnectionAttemptFailed(_logger, ex, attempt, wait.TotalSeconds);

                await Task.Delay(wait, ct);

                double nextDelaySeconds = Math.Min(delay.TotalSeconds * 2, maxDelaySeconds);
                delay = TimeSpan.FromSeconds(nextDelaySeconds);
                attempt++;
            }
        }

        throw new OperationCanceledException(ct);
    }

    public void Dispose()
    {
        if (_disposed) return;
        Volatile.Read(ref _connection)?.Dispose();
        _semaphore.Dispose();
        _disposed = true;
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "Attempting to connect to RabbitMQ (attempt {Attempt})...")]
    private static partial void LogConnecting(ILogger logger, int attempt);

    [LoggerMessage(Level = LogLevel.Information, Message = "Successfully connected to RabbitMQ after {Attempt} attempt(s).")]
    private static partial void LogConnectionSuccess(ILogger logger, int attempt);

    [LoggerMessage(Level = LogLevel.Warning, Message = "RabbitMQ connection attempt {Attempt} failed. Retrying in {Delay:0.##}s...")]
    private static partial void LogConnectionAttemptFailed(ILogger logger, Exception ex, int attempt, double delay);

    [LoggerMessage(Level = LogLevel.Warning, Message = "RabbitMQ connection lost. Reason: {Reason}. Automatic recovery in progress...")]
    private static partial void LogConnectionLost(ILogger logger, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "RabbitMQ connection recovered successfully.")]
    private static partial void LogConnectionRecovered(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "RabbitMQ automatic recovery attempt failed.")]
    private static partial void LogRecoveryAttemptFailed(ILogger logger, Exception ex);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Failed to dispose previous closed RabbitMQ connection.")]
    private static partial void LogDisposePreviousFailed(ILogger logger, Exception ex);
}
