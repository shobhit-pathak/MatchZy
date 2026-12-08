using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using MatchZy;

namespace MatchZy.Tests;

public class DemoUploadLogicTests : IDisposable
{
    private record SentRequest(byte[] Body, Dictionary<string, string> Headers, long? ContentLength);

    // Records every request and answers from a script (a status code, or null to fail like a dropped connection).
    private sealed class ScriptedHandler(params HttpStatusCode?[] script) : HttpMessageHandler
    {
        public List<SentRequest> Requests { get; } = new();

        // Added to every failed answer.
        public RetryConditionHeaderValue? RetryAfter { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            var headers = request.Headers.Concat(request.Content.Headers).ToDictionary(header => header.Key, header => string.Join(",", header.Value));
            Requests.Add(new SentRequest(body, headers, request.Content.Headers.ContentLength));

            HttpStatusCode? status = Requests.Count <= script.Length ? script[Requests.Count - 1] : HttpStatusCode.OK;
            if (status == null) throw new HttpRequestException("Connection reset");
            var response = new HttpResponseMessage(status.Value) { Content = new StringContent(status.Value.ToString()) };
            if (!response.IsSuccessStatusCode) response.Headers.RetryAfter = RetryAfter;
            return response;
        }
    }

    // A real HTTP server on the loopback interface: HttpClient's redirect handling lives in the socket handler, not in a
    // mocked HttpMessageHandler. Answers `redirectStatus` to every request to a path ending in "/upload", sending it to the
    // same path with a trailing slash (as FastAPI/Starlette does), and 200 to the rest.
    private sealed class RedirectingServer : IDisposable
    {
        private readonly HttpListener listener = new();
        private readonly int redirectStatus;
        public string BaseUrl { get; }
        public List<(string Path, byte[] Body, string? ChunkIndex)> Requests { get; } = new();

        public RedirectingServer(int redirectStatus)
        {
            this.redirectStatus = redirectStatus;
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            int port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            BaseUrl = $"http://127.0.0.1:{port}/";
            listener.Prefixes.Add(BaseUrl);
            listener.Start();
            _ = Task.Run(ServeAsync);
        }

        private async Task ServeAsync()
        {
            while (listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await listener.GetContextAsync(); }
                catch (Exception) { return; } // listener stopped

                using var body = new MemoryStream();
                await context.Request.InputStream.CopyToAsync(body);
                string path = context.Request.Url!.AbsolutePath;
                lock (Requests) Requests.Add((path, body.ToArray(), context.Request.Headers[DemoUploadLogic.ChunkIndexHeader]));

                if (path.EndsWith("/upload"))
                {
                    context.Response.StatusCode = redirectStatus;
                    context.Response.RedirectLocation = path + "/";
                }
                context.Response.Close();
            }
        }

        public void Dispose() => listener.Close();
    }

    private static readonly KeyValuePair<string, string>[] FileHeaders =
    {
        new("MatchZy-FileName", "demo.dem"),
        new("MatchZy-MatchId", "12"),
    };

    private readonly string filePath = Path.GetTempFileName();
    private readonly byte[] fileBytes = Enumerable.Range(0, 250).Select(i => (byte)i).ToArray();
    private readonly List<string> logs = new();
    private readonly List<TimeSpan> waits = new();

    public DemoUploadLogicTests() => File.WriteAllBytes(filePath, fileBytes);

    public void Dispose() => File.Delete(filePath);

    private Task<bool> Upload(ScriptedHandler handler, long chunkSizeBytes) =>
        DemoUploadLogic.UploadAsync(new HttpClient(handler), "https://example.com/upload", filePath, FileHeaders, "Authorization", "Bearer secret",
            chunkSizeBytes, logs.Add, delay => { waits.Add(delay); return Task.CompletedTask; });

    [Fact]
    public void PlansTheWholeFileWhenChunksAreOff()
    {
        Assert.Equal(new[] { new UploadChunk(0, 1, 0, 250) }, DemoUploadLogic.PlanChunks(250, 0));
        Assert.Equal(new[] { new UploadChunk(0, 1, 0, 250) }, DemoUploadLogic.PlanChunks(250, 250)); // fits in one chunk
    }

    [Fact]
    public void PlansChunksOfAtMostTheChosenSize()
    {
        Assert.Equal(new[] { new UploadChunk(0, 3, 0, 100), new UploadChunk(1, 3, 100, 100), new UploadChunk(2, 3, 200, 50) },
            DemoUploadLogic.PlanChunks(250, 100));
        Assert.Equal(new[] { new UploadChunk(0, 2, 0, 125), new UploadChunk(1, 2, 125, 125) }, DemoUploadLogic.PlanChunks(250, 125));
    }

    [Theory]
    [InlineData(0, 0L)]
    [InlineData(-5, 0L)]
    [InlineData(90, 94371840L)]
    [InlineData(4000, 4194304000L)] // no int overflow
    public void ChunkSizeInBytes(int megabytes, long expected) => Assert.Equal(expected, DemoUploadLogic.ChunkSizeBytes(megabytes));

    [Theory]
    [InlineData(null, true)] // no response: network error or timeout
    [InlineData(408, true)]
    [InlineData(429, true)]
    [InlineData(500, true)]
    [InlineData(502, true)]
    [InlineData(400, false)]
    [InlineData(401, false)]
    [InlineData(413, false)]
    public void RetriesOnlyWhatMayWorkLater(int? statusCode, bool expected) => Assert.Equal(expected, DemoUploadLogic.IsRetryable(statusCode));

    [Fact]
    public async Task SendsTheWholeFileInOneRequestByDefault()
    {
        var handler = new ScriptedHandler();
        Assert.True(await Upload(handler, 0));

        SentRequest request = Assert.Single(handler.Requests);
        Assert.Equal(fileBytes, request.Body);
        Assert.Equal(250, request.ContentLength);
        Assert.Equal("demo.dem", request.Headers["MatchZy-FileName"]);
        Assert.Equal("Bearer secret", request.Headers["Authorization"]);
        Assert.Equal("application/octet-stream", request.Headers["Content-Type"]);
        Assert.DoesNotContain(DemoUploadLogic.UploadIdHeader, request.Headers.Keys);
    }

    [Fact]
    public async Task SendsChunksInOrderThatAddUpToTheFile()
    {
        var handler = new ScriptedHandler();
        Assert.True(await Upload(handler, 100));

        Assert.Equal(3, handler.Requests.Count);
        Assert.Equal(fileBytes, handler.Requests.SelectMany(request => request.Body).ToArray());
        Assert.Single(handler.Requests.Select(request => request.Headers[DemoUploadLogic.UploadIdHeader]).Distinct());
        Assert.Equal(new[] { "0", "1", "2" }, handler.Requests.Select(request => request.Headers[DemoUploadLogic.ChunkIndexHeader]));
        Assert.Equal(new[] { "0", "100", "200" }, handler.Requests.Select(request => request.Headers[DemoUploadLogic.ChunkOffsetHeader]));
        Assert.Equal(new long?[] { 100, 100, 50 }, handler.Requests.Select(request => request.ContentLength));
        Assert.All(handler.Requests, request =>
        {
            Assert.Equal("3", request.Headers[DemoUploadLogic.ChunkCountHeader]);
            Assert.Equal("250", request.Headers[DemoUploadLogic.FileSizeHeader]);
            Assert.Equal("demo.dem", request.Headers["MatchZy-FileName"]);
            Assert.Equal("Bearer secret", request.Headers["Authorization"]);
        });
    }

    [Fact]
    public async Task SendsAFailedChunkAgainBeforeMovingOn()
    {
        var handler = new ScriptedHandler(HttpStatusCode.OK, HttpStatusCode.BadGateway, null, HttpStatusCode.OK);
        Assert.True(await Upload(handler, 100));

        Assert.Equal(new[] { "0", "1", "1", "1", "2" }, handler.Requests.Select(request => request.Headers[DemoUploadLogic.ChunkIndexHeader]));
        Assert.Equal(handler.Requests[1].Body, handler.Requests[3].Body);
        Assert.Equal(new[] { TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10) }, waits);
    }

    [Fact]
    public async Task GivesUpOnAChunkThatKeepsFailing()
    {
        var handler = new ScriptedHandler(HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable, HttpStatusCode.ServiceUnavailable);
        Assert.False(await Upload(handler, 100));

        Assert.Equal(DemoUploadLogic.MaxChunkAttempts, handler.Requests.Count); // the next chunks are never sent
        Assert.Contains(logs, log => log.Contains("[UploadFileAsync ERROR] Failed to upload chunk 1/3") && log.Contains("ServiceUnavailable"));
    }

    [Fact]
    public async Task StopsAtARefusal()
    {
        var handler = new ScriptedHandler(HttpStatusCode.Accepted, HttpStatusCode.RequestEntityTooLarge);
        Assert.False(await Upload(handler, 100));

        Assert.Equal(2, handler.Requests.Count);
        Assert.Empty(waits);
    }

    [Fact]
    public async Task WaitsWhatRetryAfterAsks()
    {
        var handler = new ScriptedHandler(HttpStatusCode.TooManyRequests, HttpStatusCode.ServiceUnavailable)
        {
            RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(30)),
        };
        Assert.True(await Upload(handler, 100));

        Assert.Equal(new[] { TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30) }, waits);
    }

    [Fact]
    public void ReadsRetryAfterAsSecondsOrAsADate()
    {
        var now = new DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero);
        Assert.Null(DemoUploadLogic.RetryAfter(null, now));
        Assert.Equal(TimeSpan.FromSeconds(20), DemoUploadLogic.RetryAfter(new RetryConditionHeaderValue(TimeSpan.FromSeconds(20)), now));
        Assert.Equal(TimeSpan.FromSeconds(45), DemoUploadLogic.RetryAfter(new RetryConditionHeaderValue(now.AddSeconds(45)), now));
    }

    [Fact]
    public void BoundsTheRetryAfterDelay()
    {
        Assert.Equal(TimeSpan.FromSeconds(10), DemoUploadLogic.RetryDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(3), DemoUploadLogic.RetryDelay(2, TimeSpan.FromSeconds(3)));
        Assert.Equal(DemoUploadLogic.MaxRetryAfter, DemoUploadLogic.RetryDelay(1, TimeSpan.FromHours(6)));
        Assert.Equal(TimeSpan.Zero, DemoUploadLogic.RetryDelay(1, TimeSpan.FromSeconds(-30))); // a date already past
    }

    [Fact]
    public async Task ASegmentCanBeSentAgainAfterARewind()
    {
        using FileStream file = File.OpenRead(filePath);
        file.Seek(100, SeekOrigin.Begin);
        using var content = new StreamContent(new FileSegmentStream(file, 100));

        // What HttpClient does on a 307/308: StreamContent rewinds the stream and serializes it again.
        for (int send = 0; send < 2; send++)
        {
            using var sent = new MemoryStream();
            await content.CopyToAsync(sent);
            Assert.Equal(fileBytes[100..200], sent.ToArray());
        }
    }

    [Theory]
    [InlineData(307, 0L)] // whole file, e.g. FastAPI/Starlette redirecting /upload to /upload/
    [InlineData(308, 0L)] // e.g. a proxy redirecting http:// to https://
    [InlineData(307, 100L)]
    [InlineData(308, 100L)]
    public async Task FollowsARedirectWithTheSameBody(int redirectStatus, long chunkSizeBytes)
    {
        using var server = new RedirectingServer(redirectStatus);
        Assert.True(await DemoUploadLogic.UploadAsync(new HttpClient(), server.BaseUrl + "upload", filePath, FileHeaders, "", "",
            chunkSizeBytes, logs.Add, delay => { waits.Add(delay); return Task.CompletedTask; }));

        // Every request is redirected once, then sent again to /upload/ with the same body.
        var redirected = server.Requests.Where(request => request.Path == "/upload").ToList();
        var delivered = server.Requests.Where(request => request.Path == "/upload/").ToList();
        Assert.Equal(chunkSizeBytes > 0 ? 3 : 1, delivered.Count);
        Assert.Equal(redirected.Select(request => request.Body), delivered.Select(request => request.Body));
        Assert.Equal(fileBytes, delivered.SelectMany(request => request.Body).ToArray());
        if (chunkSizeBytes > 0) Assert.Equal(new[] { "0", "1", "2" }, delivered.Select(request => request.ChunkIndex));
        Assert.Empty(waits);
    }

    [Fact]
    public async Task KeepsASingleAttemptForAWholeFileUpload()
    {
        var handler = new ScriptedHandler(HttpStatusCode.BadGateway);
        Assert.False(await Upload(handler, 0));

        Assert.Single(handler.Requests);
        Assert.Contains(logs, log => log.StartsWith("[UploadFileAsync ERROR] Failed to upload file. Status code: BadGateway"));
    }
}
