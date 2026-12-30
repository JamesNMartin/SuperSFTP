using Amazon;
using Amazon.Runtime;
using Amazon.Runtime.Credentials;
using Amazon.S3;
using Amazon.S3.Model;
using Amazon.S3.Transfer;
using SuperSFTP.Core.Config;
using SuperSFTP.Core.Files;

namespace SuperSFTP.Core.FileSystems;

/// <summary>S3 and compatible stores. The first path segment is the bucket; folders are key prefixes.</summary>
public sealed class S3FileSystem(ConnectionContext context) : RemoteFileSystem
{
    private readonly SessionData _data = context.Data;
    private AmazonS3Client? _client;
    private readonly Dictionary<string, AmazonS3Client> _regional = [];

    private AmazonS3Client Client => _client ?? throw new ConnectionLostException("The session is not connected.");
    private bool IsAmazon => _data.HostName.EndsWith("amazonaws.com", StringComparison.OrdinalIgnoreCase);
    public override string Description => "S3";
    public override bool IsConnected => _client != null;
    public override Capability Capabilities => Capability.Rename | Capability.ServerCopy | Capability.ResumeDownload | Capability.FileUrl | Capability.Concurrent;

    public override async Task ConnectAsync(CancellationToken ct = default)
    {
        AWSCredentials credentials;
        if (_data.S3CredentialsEnv || _data.S3Profile.Length > 0)
        {
            try { credentials = _data.S3Profile.Length > 0 ? new Amazon.Runtime.CredentialManagement.CredentialProfileStoreChain().TryGetAWSCredentials(_data.S3Profile, out var c) ? c : throw new AuthenticationFailedException(L.F($"AWS profile '{_data.S3Profile}' does not exist.")) : DefaultAWSCredentialsIdentityResolver.GetCredentials(); }
            catch (AmazonClientException e) { throw new AuthenticationFailedException(L.F($"No AWS credentials were found in the environment. {e.Message}"), e); }
        }
        else if (_data.UserName.Length == 0) credentials = new AnonymousAWSCredentials();
        else
        {
            var secret = context.AcceptedPassword ?? _data.Password;
            if (secret.Length == 0)
            {
                secret = (await context.Interaction.PromptAsync("Secret access key", L.F($"Enter the secret access key for {_data.UserName}"), [new("Secret access key:", false)], ct).ConfigureAwait(false))?[0]
                    ?? throw new OperationCanceledException("Login was cancelled.");
                context.AcceptedPassword = secret;
            }
            credentials = _data.S3SessionToken.Length > 0 ? new SessionAWSCredentials(_data.UserName, secret, _data.S3SessionToken) : new BasicAWSCredentials(_data.UserName, secret);
        }
        if (_data.S3RoleArn.Length > 0) credentials = new AssumeRoleAWSCredentials(credentials, _data.S3RoleArn, _data.S3RoleSessionName.Length > 0 ? _data.S3RoleSessionName : "SuperSFTP");
        _credentials = credentials;
        _client = CreateClient(_data.S3DefaultRegion);
        try
        {
            var start = _data.RemoteDirectory.Trim('/');
            if (start.Length == 0) await _client.ListBucketsAsync(ct).ConfigureAwait(false);
            else await ListAsync("/" + start, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (e is AmazonServiceException or HttpRequestException or AmazonClientException)
        {
            _client.Dispose();
            _client = null;
            throw e is AmazonServiceException { ErrorCode: "InvalidAccessKeyId" or "SignatureDoesNotMatch" or "AuthorizationHeaderMalformed" }
                ? new AuthenticationFailedException(L.F($"The access key was refused. {e.Message}"), e) : Translate(e, _data.HostName);
        }
        context.Log.Info($"Connected to {_data.HostName}.");
    }

    private AWSCredentials? _credentials;
    private ClientFactory? _http;

    private AmazonS3Client CreateClient(string region)
    {
        var config = new AmazonS3Config { Timeout = Timeout.InfiniteTimeSpan, MaxErrorRetry = 2, ForcePathStyle = _data.S3UrlStyle == 1 };
        if (IsAmazon) config.RegionEndpoint = RegionEndpoint.GetBySystemName(region.Length > 0 ? region : "us-east-1");
        else
        {
            config.ServiceURL = $"{(_data.Ftps == TlsMode.None ? "http" : "https")}://{_data.HostName}:{_data.PortNumber}";
            config.AuthenticationRegion = region.Length > 0 ? region : "us-east-1";
            // Compatible stores often reject the newer default integrity headers.
            config.RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED;
            config.ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED;
        }
        config.HttpClientFactory = _http ??= new ClientFactory(context);
        return new AmazonS3Client(_credentials, config);
    }

    /// <summary>One HTTP client for the whole session, so requests reuse its connections.</summary>
    private sealed class ClientFactory(ConnectionContext context) : HttpClientFactory, IDisposable
    {
        private readonly Lazy<HttpClient> _shared = new(() => Create(context));

        public override HttpClient CreateHttpClient(IClientConfig clientConfig) => _shared.Value;
        public override bool UseSDKHttpClientCaching(IClientConfig clientConfig) => false;
        public override bool DisposeHttpClientsAfterUse(IClientConfig clientConfig) => false;
        public void Dispose() { if (_shared.IsValueCreated) _shared.Value.Dispose(); }

        private static HttpClient Create(ConnectionContext context)
        {
            var handler = new SocketsHttpHandler
            {
                ConnectTimeout = context.Interaction is NoInteraction ? context.ConnectTimeout : Timeout.InfiniteTimeSpan, // as for WebDAV
                AllowAutoRedirect = false, ConnectCallback = Dialer.ForHttp(context),
            };
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => errors == System.Net.Security.SslPolicyErrors.None && context.Data.SshHostKey.Length == 0
                || FtpFileSystem.CheckCertificateAsync(context, certificate, errors.ToString(), CancellationToken.None).GetAwaiter().GetResult();
            return new HttpClient(WebDavFileSystem.WithProxy(handler, context.Data)) { Timeout = Timeout.InfiniteTimeSpan };
        }
    }

    /// <summary>Amazon buckets must be reached through their own region.</summary>
    private async Task<AmazonS3Client> ForBucketAsync(string bucket, CancellationToken ct)
    {
        if (!IsAmazon) return Client;
        lock (_regional) if (_regional.TryGetValue(bucket, out var known)) return known;
        var client = Client;
        try
        {
            var region = (await Client.GetBucketLocationAsync(new GetBucketLocationRequest { BucketName = bucket }, ct).ConfigureAwait(false)).Location?.Value;
            region = region switch { null or "" => "us-east-1", "EU" => "eu-west-1", _ => region };
            if (region != Client.Config.RegionEndpoint.SystemName) client = CreateClient(region);
        }
        catch (AmazonS3Exception) { } // no permission to ask: the default region is the best guess
        lock (_regional) return _regional[bucket] = client;
    }

    private static (string Bucket, string Key) Split(string path)
    {
        var parts = path.Trim('/').Split('/', 2);
        return (parts[0], parts.Length > 1 ? parts[1] : "");
    }

    private RequestPayer? Payer => _data.S3RequesterPays ? RequestPayer.Requester : null;

    private async Task<T> Guard<T>(string path, Func<AmazonS3Client, string, string, Task<T>> action, CancellationToken ct)
    {
        var (bucket, key) = Split(path);
        context.Log.Command($"S3 {path}");
        try { return await action(bucket.Length > 0 ? await ForBucketAsync(bucket, ct).ConfigureAwait(false) : Client, bucket, key).ConfigureAwait(false); }
        catch (Exception e) when (e is AmazonServiceException or AmazonClientException or HttpRequestException) { throw Translate(e, path); }
    }

    private static Exception Translate(Exception e, string path) => e switch
    {
        AmazonServiceException { StatusCode: System.Net.HttpStatusCode.NotFound } => new RemoteFileNotFoundException(path, e),
        AmazonServiceException { StatusCode: System.Net.HttpStatusCode.Forbidden } => new FileSystemException(L.F($"Access denied: '{path}'. {e.Message}"), e),
        HttpRequestException or AmazonClientException { InnerException: HttpRequestException or IOException } => new ConnectionLostException(L.F($"Cannot reach the server. {(e.InnerException ?? e).Message}"), e),
        _ => new FileSystemException($"{e.Message} ('{path}')", e),
    };

    public override Task<string> GetHomeDirectoryAsync(CancellationToken ct = default) => Task.FromResult("/");

    public override Task<IReadOnlyList<FileItem>> ListAsync(string directory, CancellationToken ct = default) => Guard<IReadOnlyList<FileItem>>(directory, async (client, bucket, key) =>
    {
        if (bucket.Length == 0)
        {
            var buckets = await client.ListBucketsAsync(ct).ConfigureAwait(false);
            return [.. (buckets.Buckets ?? []).Select(b => new FileItem { Name = b.BucketName, FullPath = "/" + b.BucketName, Kind = FileKind.Directory, Modified = b.CreationDate?.ToUniversalTime() })];
        }
        var prefix = key.Length > 0 ? key.TrimEnd('/') + "/" : "";
        var result = new List<FileItem>();
        var request = new ListObjectsV2Request { BucketName = bucket, Prefix = prefix, Delimiter = "/", FetchOwner = false, RequestPayer = Payer };
        ListObjectsV2Response response;
        var found = prefix.Length == 0;
        do
        {
            response = await client.ListObjectsV2Async(request, ct).ConfigureAwait(false);
            foreach (var p in response.CommonPrefixes ?? [])
            {
                var name = p[prefix.Length..].TrimEnd('/');
                if (name.Length > 0) result.Add(new FileItem { Name = name, FullPath = RemotePath.Combine(directory, name), Kind = FileKind.Directory });
            }
            foreach (var o in response.S3Objects ?? [])
            {
                found = true;
                if (o.Key == prefix) continue; // placeholder object that marks an empty folder
                var name = o.Key[prefix.Length..];
                result.Add(new FileItem { Name = name, FullPath = RemotePath.Combine(directory, name), Size = o.Size ?? 0, Modified = o.LastModified?.ToUniversalTime(), ETag = o.ETag, Hidden = IsHidden(name) });
            }
            request.ContinuationToken = response.NextContinuationToken;
        } while (response.IsTruncated == true);
        if (!found && result.Count == 0) throw new RemoteFileNotFoundException(directory);
        return result;
    }, ct);

    public override async Task<FileItem?> StatAsync(string path, CancellationToken ct = default)
    {
        var (_, key) = Split(path);
        if (key.Length > 0)
        {
            try
            {
                return await Guard(path, async (client, bucket, k) =>
                {
                    var m = await client.GetObjectMetadataAsync(new GetObjectMetadataRequest { BucketName = bucket, Key = k, RequestPayer = Payer }, ct).ConfigureAwait(false);
                    return new FileItem { Name = RemotePath.GetFileName(path), FullPath = RemotePath.TrimEnd(path), Size = m.ContentLength, Modified = m.LastModified?.ToUniversalTime(), ETag = m.ETag };
                }, ct).ConfigureAwait(false);
            }
            catch (RemoteFileNotFoundException) { }
        }
        try
        {
            await ListAsync(path, ct).ConfigureAwait(false);
            return new FileItem { Name = RemotePath.GetFileName(path), FullPath = RemotePath.TrimEnd(path), Kind = FileKind.Directory };
        }
        catch (RemoteFileNotFoundException) { return null; }
    }

    public override Task CreateDirectoryAsync(string path, CancellationToken ct = default) => Guard(path, async (client, bucket, key) =>
    {
        if (key.Length == 0) await Client.PutBucketAsync(new PutBucketRequest { BucketName = bucket, UseClientRegion = IsAmazon }, ct).ConfigureAwait(false);
        else await client.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = key.TrimEnd('/') + "/", ContentBody = "", RequestPayer = Payer }, ct).ConfigureAwait(false);
        return true;
    }, ct);

    public override Task DeleteAsync(FileItem item, CancellationToken ct = default) => Guard(item.FullPath, async (client, bucket, key) =>
    {
        if (key.Length == 0) await client.DeleteBucketAsync(bucket, ct).ConfigureAwait(false);
        else await client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = item.IsDirectory ? key.TrimEnd('/') + "/" : key, RequestPayer = Payer }, ct).ConfigureAwait(false);
        return true;
    }, ct);

    private Task CopyKeyAsync(string from, string to, CancellationToken ct) => Guard(to, async (client, bucket, key) =>
    {
        var (sourceBucket, sourceKey) = Split(from);
        await client.CopyObjectAsync(new CopyObjectRequest { SourceBucket = sourceBucket, SourceKey = sourceKey + (from.EndsWith('/') ? "/" : ""), DestinationBucket = bucket, DestinationKey = key + (to.EndsWith('/') ? "/" : ""), RequestPayer = Payer }, ct).ConfigureAwait(false);
        return true;
    }, ct);

    public override Task CopyAsync(FileItem source, string to, CancellationToken ct = default) =>
        source.IsDirectory ? CopyTreeAsync(source.FullPath, to, deleteSource: false, ct) : CopyKeyAsync(source.FullPath, to, ct);

    /// <summary>S3 has no rename: copy every object under the name, then delete the originals.</summary>
    public override async Task RenameAsync(string from, string to, CancellationToken ct = default)
    {
        if (Split(from).Key.Length == 0) throw new FileSystemException("Buckets cannot be renamed.");
        var item = await StatAsync(from, ct).ConfigureAwait(false) ?? throw new RemoteFileNotFoundException(from);
        if (!item.IsDirectory)
        {
            await CopyKeyAsync(from, to, ct).ConfigureAwait(false);
            await DeleteAsync(item, ct).ConfigureAwait(false);
            return;
        }
        await CopyTreeAsync(from, to, deleteSource: true, ct).ConfigureAwait(false);
    }

    private async Task CopyTreeAsync(string from, string to, bool deleteSource, CancellationToken ct)
    {
        var (bucket, key) = Split(from);
        var client = await ForBucketAsync(bucket, ct).ConfigureAwait(false);
        var prefix = key.TrimEnd('/') + "/";
        var (targetBucket, targetKey) = Split(to);
        await Guard(from, async (_, _, _) =>
        {
            var keys = new List<string>();
            await foreach (var o in client.Paginators.ListObjectsV2(new ListObjectsV2Request { BucketName = bucket, Prefix = prefix, RequestPayer = Payer }).S3Objects.WithCancellation(ct).ConfigureAwait(false)) keys.Add(o.Key);
            foreach (var k in keys)
                await client.CopyObjectAsync(new CopyObjectRequest { SourceBucket = bucket, SourceKey = k, DestinationBucket = targetBucket, DestinationKey = targetKey.TrimEnd('/') + "/" + k[prefix.Length..], RequestPayer = Payer }, ct).ConfigureAwait(false);
            if (deleteSource) foreach (var k in keys) await client.DeleteObjectAsync(new DeleteObjectRequest { BucketName = bucket, Key = k, RequestPayer = Payer }, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    public override Task DownloadAsync(string path, Stream destination, long offset, CancellationToken ct = default) => Guard(path, async (client, bucket, key) =>
    {
        var request = new GetObjectRequest { BucketName = bucket, Key = key, RequestPayer = Payer };
        if (offset > 0) request.ByteRange = new ByteRange($"bytes={offset}-");
        using var response = await client.GetObjectAsync(request, ct).ConfigureAwait(false);
        await response.ResponseStream.CopyToAsync(destination, 1 << 17, ct).ConfigureAwait(false);
        return true;
    }, ct);

    public override Task UploadAsync(Stream source, string path, long offset, long length, CancellationToken ct = default) => Guard(path, async (client, bucket, key) =>
    {
        if (offset > 0) throw Unsupported("Resuming uploads");
        const long partSize = 8 << 20;
        if (length <= partSize)
        {
            // Signing needs a seekable body.
            using var body = new MemoryStream((int)length);
            await source.CopyToAsync(body, ct).ConfigureAwait(false);
            body.Position = 0;
            await client.PutObjectAsync(new PutObjectRequest { BucketName = bucket, Key = key, InputStream = body, ContentType = ContentType(key), RequestPayer = Payer, AutoCloseStream = false }, ct).ConfigureAwait(false);
            return true;
        }
        var upload = await client.InitiateMultipartUploadAsync(new InitiateMultipartUploadRequest { BucketName = bucket, Key = key, ContentType = ContentType(key), RequestPayer = Payer }, ct).ConfigureAwait(false);
        try
        {
            var parts = new List<PartETag>();
            var size = Math.Max(partSize, (length / 9000 + (1 << 20)) & ~((1L << 20) - 1)); // at most 10,000 parts
            var buffer = new byte[size];
            for (var number = 1; ; number++)
            {
                var read = await source.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, ct).ConfigureAwait(false);
                if (read == 0) break;
                var part = await client.UploadPartAsync(new UploadPartRequest { BucketName = bucket, Key = key, UploadId = upload.UploadId, PartNumber = number, PartSize = read, InputStream = new MemoryStream(buffer, 0, read), RequestPayer = Payer }, ct).ConfigureAwait(false);
                parts.Add(new PartETag(number, part.ETag));
            }
            await client.CompleteMultipartUploadAsync(new CompleteMultipartUploadRequest { BucketName = bucket, Key = key, UploadId = upload.UploadId, PartETags = parts, RequestPayer = Payer }, ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            // Unfinished parts are billed until they are aborted.
            try { await client.AbortMultipartUploadAsync(bucket, key, upload.UploadId, CancellationToken.None).ConfigureAwait(false); }
            catch (Exception e) when (e is AmazonServiceException or AmazonClientException or HttpRequestException) { }
            throw;
        }
    }, ct);

    private static string ContentType(string key) => Amazon.S3.Util.AmazonS3Util.MimeTypeFromExtension(Path.GetExtension(key));

    public override string? GetPublicUrl(string path, TimeSpan validity)
    {
        var (bucket, key) = Split(path);
        if (key.Length == 0) return null;
        AmazonS3Client client;
        lock (_regional) client = _regional.GetValueOrDefault(bucket, Client);
        return client.GetPreSignedURL(new GetPreSignedUrlRequest { BucketName = bucket, Key = key, Expires = DateTime.UtcNow + validity, Protocol = _data.Ftps == TlsMode.None ? Protocol.HTTP : Protocol.HTTPS });
    }

    public override IReadOnlyList<InfoLine> GetInfo() => [new("Session protocol", "S3"), new("Endpoint", _data.HostName), new("Region", _data.S3DefaultRegion.Length > 0 ? _data.S3DefaultRegion : "us-east-1")];

    public override ValueTask DisposeAsync()
    {
        foreach (var client in _regional.Values.Where(c => c != _client)) client.Dispose();
        _regional.Clear();
        _client?.Dispose();
        _http?.Dispose();
        _client = null;
        return ValueTask.CompletedTask;
    }
}
