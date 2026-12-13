using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#10948: <c>dump_tenant</c>, <c>restore_tenant</c>, <c>export_archive_data</c> and <c>import_archive_data</c> run
///     through the asynchronous <c>System.Bot/TenantRepository</c> methods in the caller's home tenant and never read the
///     deprecated job status; another tenant keeps the job API (no token exchange). The tools talk to a real
///     <see cref="TenantClient" /> on a local listener.
/// </summary>
public sealed class BotRepositoryMethodToolsTests : ToolTestBase, IDisposable
{
    private const string OperationId = "0e5e3b1c2a4f4d6e8f0a1b2c3d4e5f60";
    private const string JobId = "6b00000000000000000000aa";

    private GraphQlListener? _service;

    public BotRepositoryMethodToolsTests()
    {
        GivenAuthenticated();
        MockBotClient.Setup(c => c.DownloadDumpToFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Action<long>?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, string path, Action<long>? _, CancellationToken _) =>
            {
                File.WriteAllText(path, "bytes");
                return Task.CompletedTask;
            });
        MockBotClient.Setup(c => c.UploadRestoreFileWithTusAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("tus-1");
        MockBotClient.Setup(c => c.UploadArchiveDataWithTusAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("tus-1");
    }

    public void Dispose() => _service?.Dispose();

    [Fact]
    public async Task DumpTenant_HomeTenant_RunsTheMethod_AndDownloadsTheResultJob()
    {
        GivenLoopback(Accepted("dump"), Succeeded("Dump-1", $$"""{"jobId":"{{JobId}}","downloadPath":"x"}"""));

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, DefaultTenantId, includeArchiveData: true);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        MockBotClient.Verify(c => c.DownloadDumpToFileAsync(DefaultTenantId, JobId, It.IsAny<string>(),
            It.IsAny<Action<long>?>(), It.IsAny<CancellationToken>()), Times.Once);
        AssertNoJobApi();
        _service!.Bodies[0].Should().Contain("\"includeArchiveData\":true");
    }

    [Fact]
    public async Task DumpTenant_AnotherTenant_UsesTheJobApi_WithoutAMethodCall()
    {
        GivenLoopback();
        MockBotClient.Setup(c => c.StartDumpRepositoryAsync("child", false)).ReturnsAsync(new JobResponseDto("legacy"));
        MockBotClient.Setup(c => c.GetImportJobStatus("legacy")).ReturnsAsync(new JobDto { Status = "Succeeded" });

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, "child");

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        _service!.Bodies.Should().BeEmpty();
        MockClientFactory.Verify(f => f.CreateTenantClient(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        MockBotClient.Verify(c => c.DownloadDumpToFileAsync("child", "legacy", It.IsAny<string>(),
            It.IsAny<Action<long>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DumpTenant_MethodNotAvailable_FallsBackToTheJobApi()
    {
        GivenLoopback(MethodError("dump", "METHOD_HANDLER_NOT_AVAILABLE"));
        MockBotClient.Setup(c => c.StartDumpRepositoryAsync(DefaultTenantId, false))
            .ReturnsAsync(new JobResponseDto("legacy"));
        MockBotClient.Setup(c => c.GetImportJobStatus("legacy")).ReturnsAsync(new JobDto { Status = "Succeeded" });

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, DefaultTenantId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        MockBotClient.Verify(c => c.StartDumpRepositoryAsync(DefaultTenantId, false), Times.Once);
    }

    [Fact]
    public async Task DumpTenant_DeclaredErrorOfTheOperation_IsReturned_WithoutDownload()
    {
        GivenLoopback(Accepted("dump"), Failed("Dump-1", "DUMP_FAILED", ("jobId", JobId)));

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, DefaultTenantId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("DUMP_FAILED").And.Contain(JobId);
        MockBotClient.Verify(c => c.DownloadDumpToFileAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<Action<long>?>(), It.IsAny<CancellationToken>()), Times.Never);
        AssertNoJobApi();
    }

    [Fact]
    public async Task DumpTenant_OperationOutlivesTheTimeout_ReturnsTheOperationId()
    {
        GivenLoopback([Accepted("dump"), .. Enumerable.Repeat(Running("Dump-1"), 40)]);

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, DefaultTenantId, waitTimeoutMinutes: 1);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain(OperationId).And.Contain("keeps running");
        AssertNoJobApi();
    }

    [Fact]
    public async Task RestoreTenant_HomeTenant_RunsTheMethod_UploadsOnce_AndReportsTheResult()
    {
        GivenLoopback(Accepted("restore"),
            Succeeded("Restore-1", $$"""{"jobId":"{{JobId}}","archiveCount":2,"failedArchiveCount":0,"secretsToReEnterCount":1,"clearCacheRequired":true}"""));
        var transferId = StageUpload("dump.tar.gz");

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object, transferId, DefaultTenantId, "db",
            restoreArchiveData: true, confirm: true);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.JobId.Should().Be(JobId);
        result.Message.Should().Contain("secrets to re-enter: 1").And.Contain("run ClearCache for the tenant");
        MockBotClient.Verify(c => c.UploadRestoreFileWithTusAsync(DefaultTenantId, "db", It.IsAny<string>(), null,
            It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()), Times.Once);
        AssertNoJobApi();
        var variables = Variables(_service!.Bodies[0]);
        variables.Should().Contain("\"tusFileId\":\"tus-1\"").And.Contain("\"restoreArchiveData\":true");
        FileTransferStore.GetUpload(transferId, CallerOwner).Should().BeNull();
    }

    [Fact]
    public async Task RestoreTenant_FailedArchives_IsNotASuccess()
    {
        GivenLoopback(Accepted("restore"),
            Succeeded("Restore-1", $$"""{"jobId":"{{JobId}}","archiveCount":2,"failedArchiveCount":1,"secretsToReEnterCount":0}"""));
        var transferId = StageUpload("dump.tar.gz");

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object, transferId, DefaultTenantId, "db",
            confirm: true);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not fully restored");
    }

    [Fact]
    public async Task RestoreTenant_MethodNotAvailable_StartsTheJobFromTheSameUpload()
    {
        GivenLoopback(MethodError("restore", "METHOD_HANDLER_NOT_AVAILABLE"));
        MockBotClient.Setup(c => c.StartRestoreFromUploadAsync(DefaultTenantId, "tus-1", "db", null, false))
            .ReturnsAsync(new JobResponseDto("legacy"));
        MockBotClient.Setup(c => c.GetImportJobStatus("legacy")).ReturnsAsync(new JobDto { Status = "Succeeded" });
        var transferId = StageUpload("dump.tar.gz");

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object, transferId, DefaultTenantId, "db",
            confirm: true);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        MockBotClient.Verify(c => c.UploadRestoreFileWithTusAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()),
            Times.Once);
        MockBotClient.Verify(c => c.StartRestoreFromUploadAsync(DefaultTenantId, "tus-1", "db", null, false), Times.Once);
    }

    [Fact]
    public async Task ExportArchiveData_HomeTenant_RunsTheMethod_AndDownloadsTheResultJob()
    {
        GivenLoopback(Accepted("exportArchiveData"),
            Succeeded("ExportArchiveData-1", $$"""{"jobId":"{{JobId}}","downloadPath":"x","rowCount":5}"""));

        var result = await ArchiveDataTools.ExportArchiveData(MockServer.Object, "arch-1");

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        MockBotClient.Verify(c => c.DownloadDumpToFileAsync(DefaultTenantId, JobId, It.IsAny<string>(),
            It.IsAny<Action<long>?>(), It.IsAny<CancellationToken>()), Times.Once);
        MockBotClient.Verify(c => c.StartExportArchiveDataAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<DateTime?>(), It.IsAny<DateTime?>()), Times.Never);
        MockBotClient.Verify(c => c.GetImportJobStatus(It.IsAny<string>()), Times.Never);
        Variables(_service!.Bodies[0]).Should().Contain("\"archiveRtId\":\"arch-1\"");
    }

    [Fact]
    public async Task ImportArchiveData_HomeTenant_RunsTheMethod_AndReportsTheRowCount()
    {
        GivenLoopback(Accepted("importArchiveData"),
            Succeeded("ImportArchiveData-1", $$"""{"jobId":"{{JobId}}","rowCount":7}"""));
        var transferId = StageUpload("archive-export.zip");

        var result = await ArchiveDataTools.ImportArchiveData(MockServer.Object, "arch-1", transferId,
            mode: ArchiveImportMode.Upsert);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.Message.Should().Contain("7 row(s) read");
        MockBotClient.Verify(c => c.StartImportArchiveDataFromUploadAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<ArchiveImportMode>()), Times.Never);
        MockBotClient.Verify(c => c.GetImportJobStatus(It.IsAny<string>()), Times.Never);
        Variables(_service!.Bodies[0]).ToUpperInvariant().Should().Contain("UPSERT");
    }

    [Theory]
    [InlineData(ArchiveImportMode.InsertOnly, "InsertOnly")]
    [InlineData(ArchiveImportMode.Upsert, "Upsert")]
    public void ImportArchiveData_MapsTheModeKeyForKey(ArchiveImportMode mode, string expected) =>
        ArchiveDataTools.ToMethodMode(mode).ToString().Should().Be(expected);

    [Fact]
    public void DeprecationEvents_AreLoggedOncePerEndpoint_WithoutTenantOrJobId()
    {
        var client = new Mock<IBotServicesClient>();
        var logger = new ListLogger();
        TestServiceProvider.RegisterService<Microsoft.Extensions.Logging.ILoggerFactory>(new SingleLoggerFactory(logger));

        Meshmakers.Octo.Backend.McpServices.Services.BotClientContext.WithDeprecationLog(MockServer.Object, client.Object);
        var status = new BotDeprecatedEndpointEventArgs("GET system/v1/jobs", "polling");
        client.Raise(c => c.DeprecatedEndpointUsed += null, client.Object, status);
        client.Raise(c => c.DeprecatedEndpointUsed += null, client.Object, status);
        client.Raise(c => c.DeprecatedEndpointUsed += null, client.Object,
            new BotDeprecatedEndpointEventArgs("GET system/v1/jobs/download", "fallback"));

        logger.Warnings.Should().HaveCount(2);
        logger.Warnings[0].Should().StartWith("GET system/v1/jobs is deprecated");
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private void AssertNoJobApi()
    {
        MockBotClient.Verify(c => c.GetImportJobStatus(It.IsAny<string>()), Times.Never);
        MockBotClient.Verify(c => c.StartDumpRepositoryAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        MockBotClient.Verify(c => c.StartRestoreFromUploadAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
    }

    private string StageUpload(string name)
    {
        var (id, path) = FileTransferStore.ReserveUpload(CallerOwner, name);
        File.WriteAllBytes(path, [0, 1, 2]);
        CompleteStagedUpload(id, 3);
        return id;
    }

    private void GivenLoopback(params string[] answers)
    {
        _service = new GraphQlListener();
        _service.RespondInOrder(answers);
        var token = new Mock<ITenantClientAccessToken>();
        var tenantClient = new TenantClient(
            new TenantClientOptions { EndpointUri = _service.BaseUrl, TenantId = DefaultTenantId }, token.Object);
        MockClientFactory.Setup(f => f.CreateTenantClient(It.IsAny<string>(), It.IsAny<string>())).Returns(tenantClient);
        TestServiceProvider.RegisterService<TimeProvider>(new AdvancingTimeProvider());
    }

    private static string Variables(string body)
    {
        using var request = JsonDocument.Parse(body);
        return request.RootElement.GetProperty("variables").GetRawText();
    }

    private static string Accepted(string field) =>
        JsonSerializer.Serialize(new
        {
            data = new
            {
                runtime = new
                {
                    systemBotTenantRepositorys = new Dictionary<string, object>
                    {
                        [field] = new
                        {
                            invocationId = "inv-1",
                            operation = new
                            {
                                operationId = OperationId,
                                acceptedAtUtc = "2026-12-13T10:00:00Z",
                                retryAfterSeconds = 5,
                                expiresAtUtc = (string?)null
                            }
                        }
                    }
                }
            }
        });

    private static string Running(string method) => Operation(method, "RUNNING", null, null);

    private static string Succeeded(string method, string resultJson) =>
        Operation(method, "SUCCEEDED", JsonDocument.Parse(resultJson).RootElement, null);

    private static string Failed(string method, string code, params (string Name, string Value)[] parameters) =>
        Operation(method, "FAILED", null, new
        {
            code,
            parameters = parameters.Select(p => new { name = p.Name, value = p.Value }).ToArray(),
            details = Array.Empty<object>()
        });

    private static string Operation(string method, string state, JsonElement? result, object? error) =>
        JsonSerializer.Serialize(new
        {
            data = new
            {
                runtime = new
                {
                    operations = new
                    {
                        totalCount = 1,
                        items = new[]
                        {
                            new Dictionary<string, object?>
                            {
                                ["operationId"] = OperationId,
                                ["methodId"] = $"System.Bot/TenantRepository.{method}",
                                ["invocationId"] = "inv-1",
                                ["state"] = state,
                                ["progress"] = null,
                                ["result"] = result,
                                ["error"] = error,
                                ["acceptedAtUtc"] = "2026-12-13T10:00:00Z",
                                ["startedAtUtc"] = "2026-12-13T10:00:01Z",
                                ["completedAtUtc"] = state == "RUNNING" ? null : "2026-12-13T10:00:05Z",
                                ["expiresAtUtc"] = "2026-12-20T10:00:05Z"
                            }
                        }
                    }
                }
            }
        });

    private static string MethodError(string field, string code) =>
        JsonSerializer.Serialize(new
        {
            errors = new[]
            {
                new
                {
                    message = $"The CK method call failed: {code}",
                    extensions = new { code, parameters = new Dictionary<string, string> { ["reason"] = "test" } }
                }
            },
            data = new
            {
                runtime = new { systemBotTenantRepositorys = new Dictionary<string, object?> { [field] = null } }
            }
        });

    /// <summary>Collects warnings.</summary>
    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == Microsoft.Extensions.Logging.LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    private sealed class SingleLoggerFactory(Microsoft.Extensions.Logging.ILogger logger)
        : Microsoft.Extensions.Logging.ILoggerFactory
    {
        public void AddProvider(Microsoft.Extensions.Logging.ILoggerProvider provider)
        {
        }

        public Microsoft.Extensions.Logging.ILogger CreateLogger(string categoryName) => logger;

        public void Dispose()
        {
        }
    }

    /// <summary>Lets every delay elapse at once and moves the clock by it (the wait timeout reads the clock).</summary>
    private sealed class AdvancingTimeProvider : TimeProvider
    {
        private readonly Lock _sync = new();
        private DateTimeOffset _now = new(2026, 12, 13, 10, 0, 0, TimeSpan.Zero);

        public override DateTimeOffset GetUtcNow()
        {
            lock (_sync)
            {
                return _now;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (_sync)
            {
                _now += dueTime;
            }

            ThreadPool.QueueUserWorkItem(_ => callback(state));
            return new NoTimer();
        }

        private sealed class NoTimer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;

            public void Dispose()
            {
            }

            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    /// <summary>A local GraphQL endpoint answering with queued bodies in order (then <c>{}</c>) and recording requests.</summary>
    private sealed class GraphQlListener : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Queue<string> _queued = new();
        private readonly List<string> _bodies = [];
        private readonly Lock _sync = new();

        public GraphQlListener()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            BaseUrl = $"http://127.0.0.1:{port}/";
            _listener.Prefixes.Add(BaseUrl);
            _listener.Start();
            _ = Task.Run(ServeAsync);
        }

        public string BaseUrl { get; }

        public IReadOnlyList<string> Bodies
        {
            get
            {
                lock (_sync)
                {
                    return _bodies.ToArray();
                }
            }
        }

        public void RespondInOrder(params string[] bodies)
        {
            lock (_sync)
            {
                foreach (var body in bodies)
                {
                    _queued.Enqueue(body);
                }
            }
        }

        public void Dispose() => _listener.Abort();

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                using var reader = new StreamReader(context.Request.InputStream, Encoding.UTF8);
                var body = await reader.ReadToEndAsync();
                string response;
                lock (_sync)
                {
                    _bodies.Add(body);
                    response = _queued.Count > 0 ? _queued.Dequeue() : "{}";
                }

                var bytes = Encoding.UTF8.GetBytes(response);
                context.Response.StatusCode = 200;
                context.Response.ContentType = "application/json";
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        }
    }
}
