using Microsoft.Extensions.Options;
using Npgsql;

namespace JobSvc.Data;

public interface INpgsqlConnectionFactory
{
    NpgsqlConnection Create();
}

public class NpgsqlConnectionFactory : INpgsqlConnectionFactory
{
    private readonly string _connectionString;

    public NpgsqlConnectionFactory(IOptions<DatabaseOptions> options)
    {
        var raw = options.Value.Postgres;
        if (!string.IsNullOrWhiteSpace(raw))
        {
            var builder = new NpgsqlConnectionStringBuilder(raw);
            if (builder.KeepAlive == 0)
            {
                builder.KeepAlive = 30;
            }
            _connectionString = builder.ConnectionString;
        }
        else
        {
            _connectionString = raw;
        }
    }

    public NpgsqlConnection Create() => new(_connectionString);
}
