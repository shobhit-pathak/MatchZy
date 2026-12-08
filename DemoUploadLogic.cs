using System.Net.Http.Headers;

namespace MatchZy
{
    // One request's part of the file (the whole file when uploads are not chunked).
    public readonly record struct UploadChunk(int Index, int Count, long Offset, long Length);

    // Demo upload over HTTP, optionally split into several requests (matchzy_demo_upload_chunk_size_mb) so that each one stays
    // under a proxy's body size limit: Cloudflare, for instance, refuses request bodies over 100 MB.
    // This file must not depend on CounterStrikeSharp so that it can be unit tested (see tests/).
    public static class DemoUploadLogic
    {
        // Same for every chunk of a file, so the receiver can put the chunks back together.
        public const string UploadIdHeader = "MatchZy-Upload-Id";
        public const string ChunkIndexHeader = "MatchZy-Chunk-Index"; // 0-based
        public const string ChunkCountHeader = "MatchZy-Chunk-Count";
        public const string ChunkOffsetHeader = "MatchZy-Chunk-Offset"; // position of the chunk's first byte in the file
        public const string FileSizeHeader = "MatchZy-File-Size";

        // A chunk that fails with a network error, a timeout, 408, 429 or 5xx is sent again; a whole-file upload is not.
        public const int MaxChunkAttempts = 3;

        public static long ChunkSizeBytes(int chunkSizeMb) => chunkSizeMb > 0 ? chunkSizeMb * 1024L * 1024L : 0;

        // chunkSizeBytes <= 0 sends the whole file in one request.
        public static List<UploadChunk> PlanChunks(long fileSize, long chunkSizeBytes)
        {
            if (chunkSizeBytes <= 0 || fileSize <= chunkSizeBytes) return new() { new UploadChunk(0, 1, 0, fileSize) };

            int count = (int)((fileSize + chunkSizeBytes - 1) / chunkSizeBytes);
            var chunks = new List<UploadChunk>(count);
            for (int index = 0; index < count; index++)
            {
                long offset = index * chunkSizeBytes;
                chunks.Add(new UploadChunk(index, count, offset, Math.Min(chunkSizeBytes, fileSize - offset)));
            }
            return chunks;
        }

        // statusCode is null when no response came back (network error, timeout).
        public static bool IsRetryable(int? statusCode) => statusCode is null or 408 or 429 or >= 500;

        // A Retry-After header longer than this is cut down, so that a receiver cannot hold the upload for hours.
        public static readonly TimeSpan MaxRetryAfter = TimeSpan.FromMinutes(2);

        // Waits what the receiver asked for in Retry-After (usually sent with 429 or 503), otherwise 5 s, 10 s...
        public static TimeSpan RetryDelay(int failedAttempts, TimeSpan? retryAfter = null) => retryAfter is TimeSpan asked
            ? TimeSpan.FromTicks(Math.Clamp(asked.Ticks, 0, MaxRetryAfter.Ticks))
            : TimeSpan.FromSeconds(5 * failedAttempts);

        // Retry-After holds either a number of seconds or a date.
        public static TimeSpan? RetryAfter(RetryConditionHeaderValue? header, DateTimeOffset now) =>
            header?.Delta ?? (header?.Date is DateTimeOffset date ? date - now : null);

        // Sends the file, chunk after chunk: the next chunk only leaves once the previous one was accepted (any 2xx).
        // fileHeaders go on every request; chunk headers are added only when chunkSizeBytes > 0.
        // Returns false (after logging why) when the file could not be delivered.
        public static async Task<bool> UploadAsync(HttpClient client, string url, string filePath, IReadOnlyList<KeyValuePair<string, string>> fileHeaders,
            string authHeaderKey, string authHeaderValue, long chunkSizeBytes, Action<string> log, Func<TimeSpan, Task>? wait = null)
        {
            wait ??= delay => Task.Delay(delay);
            bool chunked = chunkSizeBytes > 0;
            long fileSize = new FileInfo(filePath).Length;
            List<UploadChunk> chunks = PlanChunks(fileSize, chunkSizeBytes);
            string uploadId = Guid.NewGuid().ToString();
            int maxAttempts = chunked ? MaxChunkAttempts : 1;

            foreach (UploadChunk chunk in chunks)
            {
                string part = chunked ? $" chunk {chunk.Index + 1}/{chunk.Count}" : "";
                for (int attempt = 1; ; attempt++)
                {
                    var (statusCode, error, retryAfter) = await SendAsync(client, url, filePath, fileHeaders, authHeaderKey, authHeaderValue, chunked ? (uploadId, fileSize) : null, chunk);
                    if (error == null) break;

                    if (!IsRetryable(statusCode) || attempt >= maxAttempts)
                    {
                        log($"[UploadFileAsync ERROR] Failed to upload{(chunked ? part : " file")}. {error}");
                        return false;
                    }
                    TimeSpan delay = RetryDelay(attempt, retryAfter);
                    log($"[UploadFileAsync] Upload of{part} failed ({error}), retrying in {delay.TotalSeconds}s (attempt {attempt + 1}/{maxAttempts}).");
                    await wait(delay);
                }
                if (chunked) log($"[UploadFileAsync] Uploaded{part} ({chunk.Length} bytes).");
            }
            return true;
        }

        // One POST; error is null when the receiver accepted it.
        private static async Task<(int? StatusCode, string? Error, TimeSpan? RetryAfter)> SendAsync(HttpClient client, string url, string filePath,
            IReadOnlyList<KeyValuePair<string, string>> fileHeaders, string authHeaderKey, string authHeaderValue,
            (string UploadId, long FileSize)? upload, UploadChunk chunk)
        {
            // Streamed from disk instead of read into memory (which also failed for files over 2 GB).
            using FileStream fileStream = File.OpenRead(filePath);
            fileStream.Seek(chunk.Offset, SeekOrigin.Begin);
            using var request = new HttpRequestMessage(HttpMethod.Post, url);
            var content = new StreamContent(new FileSegmentStream(fileStream, chunk.Length));
            request.Content = content;
            content.Headers.ContentLength = chunk.Length;
            content.Headers.Add("Content-Type", "application/octet-stream");
            foreach (var (name, value) in fileHeaders) content.Headers.Add(name, value);
            if (upload is (string uploadId, long fileSize))
            {
                content.Headers.Add(UploadIdHeader, uploadId);
                content.Headers.Add(ChunkIndexHeader, chunk.Index.ToString());
                content.Headers.Add(ChunkCountHeader, chunk.Count.ToString());
                content.Headers.Add(ChunkOffsetHeader, chunk.Offset.ToString());
                content.Headers.Add(FileSizeHeader, fileSize.ToString());
            }
            if (!string.IsNullOrEmpty(authHeaderKey) && !string.IsNullOrEmpty(authHeaderValue))
            {
                request.Headers.Add(authHeaderKey, authHeaderValue);
            }

            try
            {
                using HttpResponseMessage response = await client.SendAsync(request);
                if (response.IsSuccessStatusCode) return ((int)response.StatusCode, null, null);
                return ((int)response.StatusCode, $"Status code: {response.StatusCode} Response: {await response.Content.ReadAsStringAsync()}",
                    RetryAfter(response.Headers.RetryAfter, DateTimeOffset.UtcNow));
            }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException or IOException)
            {
                return (null, e.Message, null);
            }
        }
    }

    // Read-only view of the next `length` bytes of a seekable stream: one chunk of the file, streamed without loading it in memory.
    // Seekable within the chunk (Position 0 = the chunk's first byte) so that StreamContent can rewind it and send it again,
    // which HttpClient does when it follows a 307/308 redirect.
    public sealed class FileSegmentStream : Stream
    {
        private readonly Stream inner;
        private readonly long start;
        private readonly long length;
        private long position;

        public FileSegmentStream(Stream inner, long length)
        {
            this.inner = inner;
            start = inner.Position;
            this.length = length;
        }

        private long Remaining => Math.Max(0, length - position);

        public override bool CanRead => true;
        public override bool CanSeek => true;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position
        {
            get => position;
            set
            {
                ArgumentOutOfRangeException.ThrowIfNegative(value);
                inner.Position = start + value;
                position = value;
            }
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (Remaining == 0) return 0;
            int read = inner.Read(buffer[..(int)Math.Min(buffer.Length, Remaining)]);
            position += read;
            return read;
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Remaining == 0) return 0;
            int read = await inner.ReadAsync(buffer[..(int)Math.Min(buffer.Length, Remaining)], cancellationToken);
            position += read;
            return read;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
            ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override void Flush() { }

        public override long Seek(long offset, SeekOrigin origin)
        {
            Position = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => position + offset,
                SeekOrigin.End => length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin)),
            };
            return position;
        }

        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
