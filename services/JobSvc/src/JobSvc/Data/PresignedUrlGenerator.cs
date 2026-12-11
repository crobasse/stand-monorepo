using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using Minio;
using Minio.ApiEndpoints;
using Minio.DataModel.Args;

namespace JobSvc.Data;

public interface IPresignedUrlGenerator
{
    Task<string> GetPresignedUrlAsync(string objectKey, HttpRequest? request = null);
}

public sealed class MinioPresignedUrlGenerator : IPresignedUrlGenerator, IDisposable
{
    internal const int MaxCachedSigners = 32;

    private readonly IObjectOperations _defaultObjects;
    private readonly MinioOptions _options;
    private readonly string _defaultEndpoint;
    private readonly bool _defaultUseSsl;
    private readonly HttpClient _signingHttpClient = new();
    private readonly ConcurrentDictionary<(string Endpoint, bool UseSsl), IMinioClient> _signers = new();

    public MinioPresignedUrlGenerator(IObjectOperations defaultObjects, IOptions<MinioOptions> options)
    {
        _defaultObjects = defaultObjects;
        _options = options.Value;

        var usesInternal = string.IsNullOrWhiteSpace(_options.PublicEndpoint)
            || string.Equals(_options.PublicEndpoint, _options.Endpoint, StringComparison.OrdinalIgnoreCase);

        _defaultUseSsl = usesInternal ? _options.UseSSL : (_options.PublicUseSSL ?? _options.UseSSL);
        var rawDefault = usesInternal ? _options.Endpoint : _options.PublicEndpoint!;
        _defaultEndpoint = NormalizeEndpoint(rawDefault.Trim(), _defaultUseSsl);
    }

    public async Task<string> GetPresignedUrlAsync(string objectKey, HttpRequest? request = null)
    {
        var args = new PresignedGetObjectArgs()
            .WithBucket(_options.Bucket)
            .WithObject(objectKey)
            .WithExpiry(_options.PresignedUrlExpirySeconds);

        if (!_options.UseRequestHost
            || request is null
            || !TryResolveRequestEndpoint(request, out var endpoint, out var useSsl))
        {
            return await _defaultObjects.PresignedGetObjectAsync(args);
        }

        if (string.Equals(endpoint, _defaultEndpoint, StringComparison.OrdinalIgnoreCase)
            && useSsl == _defaultUseSsl)
        {
            return await _defaultObjects.PresignedGetObjectAsync(args);
        }

        var cacheKey = (endpoint.ToLowerInvariant(), useSsl);
        if (_signers.TryGetValue(cacheKey, out var cached))
        {
            return await cached.PresignedGetObjectAsync(args);
        }

        if (_signers.Count < MaxCachedSigners)
        {
            var created = CreateSigner(endpoint, useSsl);
            if (_signers.TryAdd(cacheKey, created))
            {
                return await created.PresignedGetObjectAsync(args);
            }

            created.Dispose();
            if (_signers.TryGetValue(cacheKey, out var existing))
            {
                return await existing.PresignedGetObjectAsync(args);
            }
        }

        using var transient = CreateSigner(endpoint, useSsl);
        return await transient.PresignedGetObjectAsync(args);
    }

    internal int CachedSignerCount => _signers.Count;

    internal bool TryResolveRequestEndpoint(HttpRequest request, out string endpoint, out bool useSsl)
    {
        endpoint = string.Empty;
        useSsl = ResolveUseSsl(request);

        var hostString = request.Host;
        if (!hostString.HasValue)
            return false;

        var host = hostString.Host?.Trim();
        if (string.IsNullOrWhiteSpace(host) || host.Length > 253)
            return false;

        foreach (var ch in host)
        {
            if (char.IsWhiteSpace(ch) || char.IsControl(ch) || ch is '/' or '\\' or '@' or '?' or '#')
                return false;
        }

        var hostForCheck = host.StartsWith('[') && host.EndsWith(']') ? host[1..^1] : host;
        if (Uri.CheckHostName(hostForCheck) == UriHostNameType.Unknown)
            return false;

        var port = hostString.Port;
        if (port is <= 0 or > 65535)
            return false;

        if ((!useSsl && port == 80) || (useSsl && port == 443))
            port = null;

        endpoint = port.HasValue ? $"{host}:{port.Value}" : host;
        return true;
    }

    private bool ResolveUseSsl(HttpRequest request)
    {
        if (request.Headers.TryGetValue("X-Forwarded-Proto", out var forwardedProto))
        {
            var first = forwardedProto.ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .FirstOrDefault();

            if (string.Equals(first, "https", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.Equals(first, "http", StringComparison.OrdinalIgnoreCase))
                return false;
        }

        if (_options.PublicUseSSL.HasValue)
            return _options.PublicUseSSL.Value;

        return request.IsHttps || _options.UseSSL;
    }

    private IMinioClient CreateSigner(string endpoint, bool useSsl) =>
        new MinioClient()
            .WithEndpoint(endpoint)
            .WithCredentials(_options.AccessKey, _options.SecretKey)
            .WithRegion(_options.Region)
            .WithSSL(useSsl)
            .WithHttpClient(_signingHttpClient, disposeHttpClient: false)
            .WithTimeout(_options.RequestTimeoutSeconds * 1000)
            .Build();

    private static string NormalizeEndpoint(string endpoint, bool useSsl)
    {
        if (!useSsl && endpoint.EndsWith(":80", StringComparison.Ordinal))
            return endpoint[..^3];
        if (useSsl && endpoint.EndsWith(":443", StringComparison.Ordinal))
            return endpoint[..^4];
        return endpoint;
    }

    public void Dispose()
    {
        foreach (var signer in _signers.Values)
            signer.Dispose();
        _signers.Clear();
        _signingHttpClient.Dispose();
    }
}
