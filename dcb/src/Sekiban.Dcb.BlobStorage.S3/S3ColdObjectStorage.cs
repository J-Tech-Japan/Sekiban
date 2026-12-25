using System.Net;
using Amazon.S3;
using Amazon.S3.Model;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sekiban.Dcb.ColdEvents;

namespace Sekiban.Dcb.BlobStorage.S3;

public sealed class S3ColdObjectStorage : IColdObjectStorage
{
    private readonly IAmazonS3 _s3Client;
    private readonly string _bucketName;
    private readonly string _prefix;
    private readonly bool _enableEncryption;
    private readonly ILogger<S3ColdObjectStorage> _logger;

    public S3ColdObjectStorage(
        IAmazonS3 s3Client,
        string bucketName,
        string? prefix = null,
        bool enableEncryption = true,
        ILogger<S3ColdObjectStorage>? logger = null)
    {
        _s3Client = s3Client ?? throw new ArgumentNullException(nameof(s3Client));
        _bucketName = bucketName ?? throw new ArgumentNullException(nameof(bucketName));
        _prefix = prefix ?? string.Empty;
        _enableEncryption = enableEncryption;
        _logger = logger ?? NullLogger<S3ColdObjectStorage>.Instance;
    }

    public async Task<ColdStorageObject?> GetAsync(string path, CancellationToken ct)
    {
        try
        {
            var key = BuildKey(path);
            var response = await _s3Client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = _bucketName,
                Key = key
            }, ct).ConfigureAwait(false);

            await using var stream = response.ResponseStream;
            using var ms = new MemoryStream();
            await stream.CopyToAsync(ms, ct).ConfigureAwait(false);
            var data = ms.ToArray();
            var etag = response.ETag ?? string.Empty;
            return new ColdStorageObject(data, etag);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "S3 GetAsync failed: {Bucket}/{Path}", _bucketName, path);
            throw;
        }
    }

    public async Task<Stream> OpenReadAsync(string path, CancellationToken ct)
    {
        try
        {
            var response = await _s3Client.GetObjectAsync(new GetObjectRequest
            {
                BucketName = _bucketName,
                Key = BuildKey(path)
            }, ct).ConfigureAwait(false);

            return new S3ResponseStream(response);
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            throw new KeyNotFoundException($"Cold object not found: {path}", ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "S3 OpenReadAsync failed: {Bucket}/{Path}", _bucketName, path);
            throw;
        }
    }

    public async Task<bool> PutAsync(string path, byte[] data, string? expectedETag, CancellationToken ct)
    {
        await using var ms = new MemoryStream(data, writable: false);
        return await PutAsync(path, ms, expectedETag, ct);
    }

    public async Task<bool> PutAsync(string path, Stream data, string? expectedETag, CancellationToken ct)
    {
        try
        {
            var key = BuildKey(path);

            if (data.CanSeek)
            {
                data.Position = 0;
            }

            var request = new PutObjectRequest
            {
                BucketName = _bucketName,
                Key = key,
                InputStream = data,
                ContentType = "application/octet-stream"
            };

            if (!string.IsNullOrWhiteSpace(expectedETag))
            {
                request.IfMatch = expectedETag;
            }

            if (_enableEncryption)
            {
                request.ServerSideEncryptionMethod = ServerSideEncryptionMethod.AES256;
            }

            await _s3Client.PutObjectAsync(request, ct).ConfigureAwait(false);
            return true;
        }
        catch (AmazonS3Exception ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict
            || (ex.StatusCode == HttpStatusCode.NotFound && !string.IsNullOrWhiteSpace(expectedETag)))
        {
            throw new InvalidOperationException($"Conditional write failed at {path}", ex);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "S3 PutAsync failed: {Bucket}/{Path}", _bucketName, path);
            throw;
        }
    }

    public async Task<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken ct)
    {
        try
        {
            var normalizedPrefix = NormalizePath(prefix);
            var storagePrefix = BuildListPrefix(normalizedPrefix);
            var result = new List<string>();
            string? continuationToken = null;

            do
            {
                var response = await _s3Client.ListObjectsV2Async(new ListObjectsV2Request
                {
                    BucketName = _bucketName,
                    Prefix = storagePrefix,
                    ContinuationToken = continuationToken
                }, ct).ConfigureAwait(false);

                foreach (var obj in response.S3Objects)
                {
                    result.Add(ToRelativePath(obj.Key));
                }

                continuationToken = response.IsTruncated == true ? response.NextContinuationToken : null;
            } while (continuationToken is not null);

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "S3 ListAsync failed: {Bucket}/{Prefix}", _bucketName, prefix);
            throw;
        }
    }

    public async Task<bool> DeleteAsync(string path, CancellationToken ct)
    {
        try
        {
            var key = BuildKey(path);
            // The existence check and delete are not atomic.
            try
            {
                await _s3Client.GetObjectMetadataAsync(new GetObjectMetadataRequest
                {
                    BucketName = _bucketName,
                    Key = key
                }, ct).ConfigureAwait(false);
            }
            catch (AmazonS3Exception ex) when (ex.StatusCode == HttpStatusCode.NotFound)
            {
                return false;
            }

            await _s3Client.DeleteObjectAsync(new DeleteObjectRequest
            {
                BucketName = _bucketName,
                Key = key
            }, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "S3 DeleteAsync failed: {Bucket}/{Path}", _bucketName, path);
            throw;
        }
    }

    private string BuildKey(string path)
    {
        var normalizedPath = NormalizePath(path);
        if (string.IsNullOrEmpty(_prefix))
        {
            return normalizedPath;
        }

        if (string.IsNullOrEmpty(normalizedPath))
        {
            return _prefix.TrimEnd('/');
        }

        return $"{_prefix.TrimEnd('/')}/{normalizedPath}";
    }

    private string BuildListPrefix(string normalizedPrefix)
    {
        if (string.IsNullOrEmpty(_prefix))
        {
            return normalizedPrefix;
        }

        if (string.IsNullOrEmpty(normalizedPrefix))
        {
            return _prefix.TrimEnd('/') + "/";
        }

        return $"{_prefix.TrimEnd('/')}/{normalizedPrefix}";
    }

    private string ToRelativePath(string key)
    {
        if (string.IsNullOrEmpty(_prefix))
        {
            return NormalizePath(key);
        }

        var prefixWithSlash = _prefix.TrimEnd('/') + "/";
        if (key.StartsWith(prefixWithSlash, StringComparison.Ordinal))
        {
            return NormalizePath(key[prefixWithSlash.Length..]);
        }

        return NormalizePath(key);
    }

    private static string NormalizePath(string path)
        => path.Replace('\\', '/').TrimStart('/');

    private sealed class S3ResponseStream : Stream
    {
        private readonly GetObjectResponse _response;
        private readonly Stream _inner;

        public S3ResponseStream(GetObjectResponse response)
        {
            _response = response;
            _inner = response.ResponseStream;
        }

        public override bool CanRead => _inner.CanRead;
        public override bool CanSeek => _inner.CanSeek;
        public override bool CanWrite => _inner.CanWrite;
        public override long Length => _inner.Length;
        public override long Position
        {
            get => _inner.Position;
            set => _inner.Position = value;
        }

        public override void Flush() => _inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override int Read(Span<byte> buffer) => _inner.Read(buffer);
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.ReadAsync(buffer, cancellationToken);
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.ReadAsync(buffer, offset, count, cancellationToken);
        public override long Seek(long offset, SeekOrigin origin) => _inner.Seek(offset, origin);
        public override void SetLength(long value) => _inner.SetLength(value);
        public override void Write(byte[] buffer, int offset, int count) => _inner.Write(buffer, offset, count);
        public override void Write(ReadOnlySpan<byte> buffer) => _inner.Write(buffer);
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
            => _inner.WriteAsync(buffer, cancellationToken);
        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => _inner.WriteAsync(buffer, offset, count, cancellationToken);

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _response.Dispose();
            }

            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            _response.Dispose();
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }
}
