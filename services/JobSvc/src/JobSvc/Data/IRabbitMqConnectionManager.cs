using RabbitMQ.Client;

namespace JobSvc.Data;

public interface IRabbitMqConnectionManager : IDisposable
{
    bool IsConnected { get; }
    Task<IConnection> GetConnectionAsync(CancellationToken ct = default);
}
