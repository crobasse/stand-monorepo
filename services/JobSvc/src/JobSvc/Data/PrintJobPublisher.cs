using System.Text.Json;
using JobSvc.Models;
using RabbitMQ.Client;

namespace JobSvc.Data;

public interface IPrintJobPublisher
{
    Task PublishAsync(PrintJobMessage message, string? correlationId = null, CancellationToken ct = default);
}

public sealed class PrintJobPublisher(IRabbitMqConnectionManager connectionManager) : IPrintJobPublisher
{
    private static readonly TimeSpan PublishTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions SerializeOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public async Task PublishAsync(PrintJobMessage message, string? correlationId = null, CancellationToken ct = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(PublishTimeout);

        var connection = await connectionManager.GetConnectionAsync(timeoutCts.Token);
        using var channel = await connection.CreateChannelAsync(cancellationToken: timeoutCts.Token);

        var body = JsonSerializer.SerializeToUtf8Bytes(message, SerializeOptions);
        var properties = new BasicProperties
        {
            Persistent = true,
            ContentType = "application/json",
            CorrelationId = correlationId ?? string.Empty
        };

        await channel.BasicPublishAsync(
            exchange: RabbitMqInitializer.ExchangeName,
            routingKey: RabbitMqInitializer.PrintJobsQueue,
            mandatory: false,
            basicProperties: properties,
            body: body,
            cancellationToken: timeoutCts.Token);
    }
}
