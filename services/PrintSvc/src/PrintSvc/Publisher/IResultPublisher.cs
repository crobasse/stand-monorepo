using RabbitMQ.Client;
using Stand.Contracts;

namespace PrintSvc.Publisher;

public interface IResultPublisher
{
    Task PublishAsync(IChannel channel, PrintStatusMessage result, CancellationToken ct = default, string? correlationId = null);
}
