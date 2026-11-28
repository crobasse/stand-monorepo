using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PrintSvc.Settings;
using RabbitMQ.Client;
using Stand.Contracts;

namespace PrintSvc.Publisher;

public sealed class ResultPublisher(
    IOptions<BrokerSettings> brokerOptions,
    ILogger<ResultPublisher> logger) : IResultPublisher
{
    private const int MaxPublishAttempts = 3;

    private readonly BrokerSettings _broker = brokerOptions.Value;
    private readonly ILogger<ResultPublisher> _logger = logger;
    private readonly SemaphoreSlim _topologyLock = new(1, 1);
    private IChannel? _declaredChannel;

    public async Task PublishAsync(
        IChannel channel,
        PrintStatusMessage result,
        CancellationToken ct = default,
        string? correlationId = null)
    {
        await EnsureTopologyAsync(channel, ct);

        byte[] body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(result, ContractJsonOptions.Default));
        var properties = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            CorrelationId = correlationId ?? string.Empty
        };

        string exchange = _broker.Exchange ?? string.Empty;

        for (int attempt = 1; attempt <= MaxPublishAttempts; attempt++)
        {
            try
            {
                await channel.BasicPublishAsync(
                    exchange: exchange,
                    routingKey: _broker.ResultsQueue,
                    mandatory: false,
                    basicProperties: properties,
                    body: body,
                    cancellationToken: ct);
                return;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && attempt < MaxPublishAttempts)
            {
                int delayMs = 500 * (1 << (attempt - 1));
                _logger.LogWarning(ex,
                    "Failed to publish status '{Status}' for job {JobId} (attempt {Attempt}/{Max}). Retrying in {Delay}ms.",
                    result.Status, result.JobId, attempt, MaxPublishAttempts, delayMs);
                await Task.Delay(delayMs, ct);
            }
        }
    }

    private async Task EnsureTopologyAsync(IChannel channel, CancellationToken ct)
    {
        if (ReferenceEquals(_declaredChannel, channel))
        {
            return;
        }

        await _topologyLock.WaitAsync(ct);
        try
        {
            if (ReferenceEquals(_declaredChannel, channel))
            {
                return;
            }

            if (!string.IsNullOrWhiteSpace(_broker.Exchange))
            {
                await channel.ExchangeDeclareAsync(
                    exchange: _broker.Exchange,
                    type: ExchangeType.Direct,
                    durable: true,
                    autoDelete: false,
                    arguments: null,
                    cancellationToken: ct);
            }

            await channel.QueueDeclareAsync(
                queue: _broker.ResultsQueue,
                durable: true,
                exclusive: false,
                autoDelete: false,
                arguments: null,
                cancellationToken: ct);

            if (!string.IsNullOrWhiteSpace(_broker.Exchange))
            {
                await channel.QueueBindAsync(
                    queue: _broker.ResultsQueue,
                    exchange: _broker.Exchange,
                    routingKey: _broker.ResultsQueue,
                    arguments: null,
                    cancellationToken: ct);
            }

            _declaredChannel = channel;
        }
        finally
        {
            _topologyLock.Release();
        }
    }
}
