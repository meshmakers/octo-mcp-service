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
///     AB#10948: <c>dump_tenant</c>, <c>export_archive_data</c> and <c>import_archive_data</c> run through the asynchronous
///     <c>System.Bot/TenantRepository</c> methods in the caller's home tenant and never read the deprecated job status;
///     another tenant keeps the job API (no token exchange). <c>restore_tenant</c> runs through <c>Restore-1</c> since AB#10950. The tools talk to a real
///     <see cref="TenantClient" /> on a local listener.
/// </summary>
public sealed class BotRepositoryMethodToolsTests : ToolTestBase, IDisposable
{
    private const string OperationId = "0e5e3b1c2a4f4d6e8f0a1b2c3d4e5f60";
    private const string JobId = "6b00000000000000000000aa";

    // A credential a server echoes into an error text (developer exception page, AB#8418); never in a tool's answer.
    private const string Canary = "canaryTOKEN4f2a9c7e1b";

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

    // AB#10950: restore_tenant of the home tenant runs through Restore-1 (tus upload, then the method). While the tenant is
    // replaced the operation poll answers 404 "Tenant '<id>' does not exist."; the wait reads through exactly that answer
    // and the end comes only from the operation.
    private static readonly string GoneTenant = $$"""{"message":"Tenant '{{DefaultTenantId}}' does not exist."}""";

    private const string RestoreResultWithDetails =
        """{"jobId":"6b00000000000000000000aa","archiveCount":2,"failedArchiveCount":1,"secretsToReEnterCount":0,"failedArchives":[{"archiveRtId":"a1","reason":"schema differs"}],"notCheckedRollups":[],"warnings":["run ClearCache for the tenant"]}""";

    [Fact]
    public async Task RestoreTenant_HomeTenant_RunsRestore1_ThroughThe404Window_AndReportsTheDetails()
    {
        GivenRestoreUpload();
        GivenLoopback(Accepted("restore"));
        _service!.RespondWithStatus(404, GoneTenant);
        _service.RespondWithStatus(404, GoneTenant);
        _service.RespondInOrder(Succeeded("Restore-1", RestoreResultWithDetails));
        var transferId = StageUpload("dump.tar.gz");

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object, transferId, DefaultTenantId, "db",
            restoreArchiveData: true, confirm: true);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.JobId.Should().Be(JobId);
        result.OperationId.Should().Be(OperationId);
        result.Message.Should().Contain("Archive 'a1' failed: schema differs")
            .And.Contain("Warning: run ClearCache for the tenant");
        Variables(_service.Bodies[0]).Should().Contain("\"tusFileId\":\"tus-restore-1\"")
            .And.Contain("\"restoreArchiveData\":true");
        MockBotClient.Verify(c => c.RestoreRepositoryWithTusAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Action<double>?>(),
            It.IsAny<CancellationToken>()), Times.Never);
        AssertNoJobApi();
        FileTransferStore.GetUpload(transferId, CallerOwner).Should().BeNull("a finished restore frees the upload");
    }

    [Fact]
    public async Task RestoreTenant_HomeTenant_404WindowThenFailed_IsAFailure_NeverAssumedSuccess()
    {
        GivenRestoreUpload();
        GivenLoopback(Accepted("restore"));
        _service!.RespondWithStatus(404, GoneTenant);
        _service.RespondInOrder(Failed("Restore-1", "RESTORE_FAILED", ("jobId", JobId)));
        var transferId = StageUpload("dump.tar.gz");

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object, transferId, DefaultTenantId, "db",
            confirm: true);

        result.IsSuccess.Should().BeFalse();
        result.OperationId.Should().Be(OperationId);
        result.ErrorMessage.Should().Contain("RESTORE_FAILED").And.Contain(JobId);
        AssertNoJobApi();
        FileTransferStore.GetUpload(transferId, CallerOwner).Should().NotBeNull("a failed restore keeps the upload");
    }

    // Only the 404 of exactly this tenant is read through: another 404 or another tenant's answer ends the wait as a failure.
    [Theory]
    [InlineData(404, """{"message":"Not found"}""")]
    [InlineData(404, """{"message":"Tenant 'other' does not exist."}""")]
    [InlineData(500, """{"message":"Tenant 'test-tenant' does not exist."}""")]
    public async Task RestoreTenant_HomeTenant_OtherReadFailure_IsAFailure_WithTheOperationId(int status, string body)
    {
        GivenRestoreUpload();
        GivenLoopback(Accepted("restore"));
        _service!.RespondWithStatus(status, body);
        _service.RespondInOrder(Succeeded("Restore-1", RestoreResultWithDetails));

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object, StageUpload("dump.tar.gz"),
            DefaultTenantId, "db", confirm: true);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain(OperationId).And.Contain("could not be read");
        AssertNoJobApi();
    }

    [Fact]
    public async Task RestoreTenant_HomeTenant_404LongerThanTheBound_IsAFailure_StateUnknown()
    {
        GivenRestoreUpload();
        GivenLoopback(Accepted("restore"));
        _service!.RespondAlways(404, GoneTenant);

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object, StageUpload("dump.tar.gz"),
            DefaultTenantId, "db", confirm: true);

        result.IsSuccess.Should().BeFalse();
        result.OperationId.Should().Be(OperationId);
        result.ErrorMessage.Should().Contain(OperationId).And.Contain("state is unknown");
        AssertNoJobApi();
    }

    [Fact]
    public async Task RestoreTenant_HomeTenant_MethodNotAvailable_UsesTheJobApi_WithoutASecondUpload()
    {
        GivenRestoreUpload();
        GivenLoopback(MethodError("restore", "METHOD_HANDLER_NOT_AVAILABLE"));
        MockBotClient.Setup(c => c.StartRestoreFromUploadAsync(DefaultTenantId, "tus-restore-1", "db", "old", false))
            .ReturnsAsync(new JobResponseDto("legacy"));
        MockBotClient.Setup(c => c.GetImportJobStatus("legacy")).ReturnsAsync(new JobDto { Status = "Succeeded" });

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object, StageUpload("dump.tar.gz"),
            DefaultTenantId, "db", oldDatabaseName: "old", confirm: true);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.JobId.Should().Be("legacy");
        MockBotClient.Verify(c => c.UploadRestoreFileWithTusAsync(DefaultTenantId, "db", It.IsAny<string>(), "old",
            It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()), Times.Once);
        MockBotClient.Verify(c => c.StartRestoreFromUploadAsync(DefaultTenantId, "tus-restore-1", "db", "old", false),
            Times.Once);
        MockBotClient.Verify(c => c.RestoreRepositoryWithTusAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Action<double>?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    // Odin 2026-12-13: a 403 on the restore upload is a refusal. It is shown and never retried through the job API;
    // only 404/405 (an older bot without the tenant tus route) fall back.
    [Fact]
    public async Task RestoreTenant_HomeTenant_RefusedUpload403_IsShown_AndNeverRetriedThroughTheJobApi()
    {
        GivenLoopback();
        MockBotClient.Setup(c => c.UploadRestoreFileWithTusAsync(DefaultTenantId, "db", It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Meshmakers.Octo.Sdk.ServiceClient.ServiceClientResultException("refused",
                HttpStatusCode.Forbidden));

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object, StageUpload("dump.tar.gz"),
            DefaultTenantId, "db", confirm: true);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("The upload to the bot service failed");
        _service!.Bodies.Should().BeEmpty("no method call after a refused upload");
        AssertNoJobApi();
        MockBotClient.Verify(c => c.RestoreRepositoryWithTusAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<Action<double>?>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.MethodNotAllowed)]
    public async Task RestoreTenant_HomeTenant_UploadRouteMissing_UsesTheJobApi(HttpStatusCode status)
    {
        GivenLoopback();
        MockBotClient.Setup(c => c.UploadRestoreFileWithTusAsync(DefaultTenantId, "db", It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Meshmakers.Octo.Sdk.ServiceClient.ServiceClientResultException("missing", status));
        MockBotClient.Setup(c => c.RestoreRepositoryWithTusAsync(DefaultTenantId, "db", It.IsAny<string>(), null,
                false, It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobResponseDto("legacy"));
        MockBotClient.Setup(c => c.GetImportJobStatus("legacy")).ReturnsAsync(new JobDto { Status = "Succeeded" });

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object, StageUpload("dump.tar.gz"),
            DefaultTenantId, "db", confirm: true);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.JobId.Should().Be("legacy");
        _service!.Bodies.Should().BeEmpty();
    }

    [Fact]
    public async Task RestoreTenant_AnotherTenant_UsesTheJobApi_WithoutAMethodCall()
    {
        GivenLoopback();
        MockBotClient.Setup(c => c.RestoreRepositoryWithTusAsync("child", "db", It.IsAny<string>(), null, false,
                It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobResponseDto("legacy"));
        MockBotClient.Setup(c => c.GetImportJobStatus("legacy")).ReturnsAsync(new JobDto { Status = "Succeeded" });

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object, StageUpload("dump.tar.gz"), "child", "db",
            confirm: true);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.JobId.Should().Be("legacy");
        _service!.Bodies.Should().BeEmpty();
        MockBotClient.Verify(c => c.UploadRestoreFileWithTusAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()),
            Times.Never);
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

    // AB#10948 invariant: every error text the bot method tools return passes ErrorTextRedactor.Redact, on every path.
    // Abuse case 1: a platform refusal of the start (not "unavailable") whose message and parameters echo the token.
    [Fact]
    public async Task DumpTenant_RefusalAtTheStart_EchoingAToken_IsRedacted_WithoutJobApi()
    {
        GivenLoopback(MethodError("dump", "METHOD_FORBIDDEN", $"Denied for Authorization: Bearer {Canary}",
            $"bearer {Canary}"));

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, DefaultTenantId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("METHOD_FORBIDDEN").And.Contain(ErrorTextRedactor.Placeholder)
            .And.NotContain(Canary);
        AssertNoJobApi();
    }

    // Abuse case 2: a transport error of the start whose message echoes the token.
    [Fact]
    public async Task RunAsync_TransportErrorAtTheStart_EchoingAToken_IsRedacted()
    {
        var outcome = await BotRepositoryMethodCall.RunAsync<object>(MockServer.Object, Mock.Of<ITenantClient>(),
            _ => throw new HttpRequestException($"500 Internal Server Error\nAuthorization: Bearer {Canary}"),
            TimeSpan.FromMinutes(1), TestContext.Current.CancellationToken);

        outcome.Unavailable.Should().BeFalse();
        outcome.IsSuccess.Should().BeFalse();
        outcome.Error.Should().Contain("500").And.Contain(ErrorTextRedactor.Placeholder).And.NotContain(Canary);
    }

    // Abuse case 2 through the tool: an HTTP 500 of the start is the tool's error, no fallback to the job API.
    [Fact]
    public async Task DumpTenant_Http500AtTheStart_IsTheToolsError_WithoutTokenAndWithoutJobApi()
    {
        GivenLoopback();
        _service!.RespondWithStatus(500, $"HEADERS\n=======\nAuthorization: Bearer {Canary}\n");

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, DefaultTenantId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("The method call failed").And.NotContain(Canary);
        AssertNoJobApi();
    }

    // Abuse case 3: a failure while waiting (an operation query error that is no OPERATION_* code) echoing the token.
    [Fact]
    public async Task DumpTenant_FailureDuringTheWait_EchoingAToken_IsRedacted_WithTheOperationId()
    {
        GivenLoopback(Accepted("dump"),
            QueryError("INTERNAL_SERVER_ERROR", $"Unhandled exception. Authorization: Bearer {Canary}"));

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, DefaultTenantId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain(OperationId).And.Contain(ErrorTextRedactor.Placeholder)
            .And.NotContain(Canary);
        MockBotClient.Verify(c => c.DownloadDumpToFileAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<Action<long>?>(), It.IsAny<CancellationToken>()), Times.Never);
        AssertNoJobApi();
    }

    // The tool's own catch: a failure after the method (download) echoing the token is redacted as well.
    [Fact]
    public async Task DumpTenant_DownloadFailure_EchoingAToken_IsRedacted()
    {
        GivenLoopback(Accepted("dump"), Succeeded("Dump-1", $$"""{"jobId":"{{JobId}}","downloadPath":"x"}"""));
        MockBotClient.Setup(c => c.DownloadDumpToFileAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Action<long>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException($"Authorization: Bearer {Canary}"));

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, DefaultTenantId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain(ErrorTextRedactor.Placeholder).And.NotContain(Canary);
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

    // ── AB#10950: import_ck_model / import_runtime_model through ImportCk-1 / ImportRt-1 ───────────────────────

    private const string CompileDetail = "The CK model source in draft.zip does not compile: 1 error(s): [42] undefined.";

    private const string CompileErrorsJson =
        "[{\"messageNumber\":42,\"level\":\"Error\",\"file\":\"types/pump.yaml\",\"elementPath\":\"M/Pump-1\"," +
        "\"message\":\"undefined\",\"parameters\":{\"attribute\":\"FlowRate\"}}]";

    private const string CompileWarningsJson =
        "[{\"messageNumber\":7,\"level\":\"Warning\",\"file\":\"ckModel.yaml\",\"elementPath\":null," +
        "\"message\":\"unused\",\"parameters\":{}}]";

    private const string RuntimeModelJson =
        "{\"$schema\":\"https://schemas.meshmakers.cloud/runtime-model.schema.json\",\"dependencies\":[],\"entities\":[]}";

    private void GivenModelUpload() =>
        MockBotClient.Setup(c => c.UploadModelFileWithTusAsync(DefaultTenantId, It.IsAny<string>(),
                It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("tus-model-1");

    [Fact]
    public async Task ImportCkModel_HomeTenant_RunsImportCk_AndNeverCallsTheRestImport()
    {
        GivenModelUpload();
        var transferId = StageUpload("model.json");
        GivenLoopback(BotModel("3.10.0"), Accepted("importCk"),
            Succeeded("ImportCk-1", $$"""{"jobId":"{{JobId}}","modelIds":["Pump-1.0.0"]}"""));

        var result = await CkModelFileTools.ImportCkModel(MockServer.Object, transferId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.JobId.Should().Be(JobId);
        Variables(_service!.Bodies[1]).Should().Contain("\"tusFileId\":\"tus-model-1\"").And.Contain("model.json");
        MockAssetClient.Verify(c => c.ImportCkModelAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        AssertNoJobApi();
        FileTransferStore.GetUpload(transferId, CallerOwner).Should().BeNull("a successful import frees the upload");
    }

    [Fact]
    public async Task ImportCkModel_CompileFailed_ReturnsTheSameFindingsAsTheRestRefusal()
    {
        GivenModelUpload();
        var transferId = StageUpload("draft.zip");
        // First call: the method is unavailable, the REST import refuses with 400; second call: ImportCk-1 refuses.
        GivenLoopback(BotModel("3.10.0"), MethodError("importCk", "METHOD_HANDLER_NOT_AVAILABLE"), BotModel("3.10.0"),
            Accepted("importCk"),
            Failed("ImportCk-1", "CK_MODEL_COMPILE_FAILED", ("message", CompileDetail), ("details", "[42] undefined"),
                ("errors", CompileErrorsJson), ("warnings", CompileWarningsJson), ("fileName", "draft.zip")));
        var restBody = JsonSerializer.Serialize(new
        {
            type = "https://schemas.meshmakers.cloud/errors/ck-model-compile-failed", status = 400,
            detail = CompileDetail, code = "CK_MODEL_COMPILE_FAILED", message = CompileDetail, fileName = "draft.zip",
            errors = JsonDocument.Parse(CompileErrorsJson).RootElement,
            warnings = JsonDocument.Parse(CompileWarningsJson).RootElement
        });
        MockAssetClient.Setup(c => c.ImportCkModelAsync(DefaultTenantId, It.IsAny<string>()))
            .ThrowsAsync(new Meshmakers.Octo.Sdk.ServiceClient.ServiceClientResultException(restBody,
                HttpStatusCode.BadRequest) { ResponseContent = restBody });

        var rest = await CkModelFileTools.ImportCkModel(MockServer.Object, transferId);
        var method = await CkModelFileTools.ImportCkModel(MockServer.Object, transferId);

        rest.IsSuccess.Should().BeFalse();
        method.IsSuccess.Should().BeFalse();
        method.ErrorCode.Should().Be(rest.ErrorCode).And.Be("CK_MODEL_COMPILE_FAILED");
        // The REST text adds the HTTP status around the same detail; the findings are what a client acts on.
        rest.ErrorMessage.Should().Contain(CompileDetail);
        method.ErrorMessage.Should().Be(CompileDetail);
        rest.Errors.Should().ContainSingle();
        method.Errors.Should().BeEquivalentTo(rest.Errors, o => o.WithStrictOrdering());
        method.Warnings.Should().BeEquivalentTo(rest.Warnings, o => o.WithStrictOrdering());
        method.Errors[0].Parameters["attribute"].Should().Be("FlowRate");
        MockAssetClient.Verify(c => c.ImportCkModelAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
        FileTransferStore.GetUpload(transferId, CallerOwner).Should().NotBeNull("a refused draft keeps the upload");
    }

    [Theory]
    [InlineData("3.9.0")]
    [InlineData(null)]
    public async Task ImportCkModel_TenantWithoutTheMethod_UsesTheRestImport_AndUploadsNothing(string? botVersion)
    {
        // Decision Odin 2026-12-13: by capability (the tenant's System.Bot), never by an HTTP status of the upload.
        MockAssetClient.Setup(c => c.ImportCkModelAsync(DefaultTenantId, It.IsAny<string>())).ReturnsAsync("legacy");
        MockBotClient.Setup(c => c.GetImportJobStatus("legacy")).ReturnsAsync(new JobDto { Status = "Succeeded" });
        GivenLoopback(BotModel(botVersion));

        var result = await CkModelFileTools.ImportCkModel(MockServer.Object, StageUpload("model.json"));

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.JobId.Should().Be("legacy");
        MockBotClient.Verify(c => c.UploadModelFileWithTusAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()), Times.Never);
        _service!.Bodies.Should().ContainSingle("only the capability query, no method call");
    }

    // Odin 2026-12-13: any failure of the capability query takes the REST path (REST enforces its own role gate).
    [Theory]
    [InlineData(401)]
    [InlineData(403)]
    [InlineData(500)]
    public async Task ImportCkModel_CapabilityQueryFails_UsesTheRestImport_AndUploadsNothing(int status)
    {
        MockAssetClient.Setup(c => c.ImportCkModelAsync(DefaultTenantId, It.IsAny<string>())).ReturnsAsync("legacy");
        MockBotClient.Setup(c => c.GetImportJobStatus("legacy")).ReturnsAsync(new JobDto { Status = "Succeeded" });
        GivenLoopback();
        _service!.RespondWithStatus(status, """{"message":"query failed"}""");

        var result = await CkModelFileTools.ImportCkModel(MockServer.Object, StageUpload("model.json"));

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.JobId.Should().Be("legacy");
        MockBotClient.Verify(c => c.UploadModelFileWithTusAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(403)]
    [InlineData(500)]
    public async Task ImportRuntimeModel_CapabilityQueryFails_UsesTheRestImport(int status)
    {
        MockAssetClient.Setup(c => c.ImportRtModelAsync(DefaultTenantId, ImportStrategyDto.InsertOnly,
            It.IsAny<string>())).ReturnsAsync("legacy");
        MockBotClient.Setup(c => c.GetImportJobStatus("legacy")).ReturnsAsync(new JobDto { Status = "Succeeded" });
        GivenLoopback();
        _service!.RespondWithStatus(status, """{"message":"query failed"}""");

        var result = await CkModelFileTools.ImportRuntimeModel(MockServer.Object, content: RuntimeModelJson,
            format: "json");

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        MockBotClient.Verify(c => c.UploadModelFileWithTusAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public void IsFailedRead_KeepsACallerCancellation_ButTreatsAnHttpTimeoutAsAFailedRead()
    {
        BotImportMethodCapability.IsFailedRead(new HttpRequestException("down")).Should().BeTrue();
        BotImportMethodCapability.IsFailedRead(new TaskCanceledException("timeout", new TimeoutException()))
            .Should().BeTrue();
        BotImportMethodCapability.IsFailedRead(new OperationCanceledException()).Should().BeFalse();
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "DataModelManagementRequired")]
    [InlineData(HttpStatusCode.BadRequest, null)]
    [InlineData(HttpStatusCode.NotFound, null)]
    public async Task ImportCkModel_TenantWithTheMethod_RefusedUpload_IsReturned_AndNeverFallsBackToRest(
        HttpStatusCode status, string? expectedCode)
    {
        MockBotClient.Setup(c => c.UploadModelFileWithTusAsync(DefaultTenantId, It.IsAny<string>(),
                It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Meshmakers.Octo.Sdk.ServiceClient.ServiceClientResultException("refused", status));
        GivenLoopback(BotModel("3.10.0"));
        var transferId = StageUpload("model.json");

        var result = await CkModelFileTools.ImportCkModel(MockServer.Object, transferId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(expectedCode);
        MockAssetClient.Verify(c => c.ImportCkModelAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        FileTransferStore.GetUpload(transferId, CallerOwner).Should().NotBeNull("a refused import keeps the upload");
    }

    [Fact]
    public async Task ImportRuntimeModel_MethodForbidden_IsDataModelManagementRequired_AndNeverFallsBackToRest()
    {
        GivenModelUpload();
        GivenLoopback(BotModel("3.10.0"), MethodError("importRt", "METHOD_FORBIDDEN", "The caller lacks a role."));

        var result = await CkModelFileTools.ImportRuntimeModel(MockServer.Object, content: RuntimeModelJson,
            format: "json");

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("DataModelManagementRequired");
        MockAssetClient.Verify(c => c.ImportRtModelAsync(It.IsAny<string>(), It.IsAny<ImportStrategyDto>(),
            It.IsAny<string>()), Times.Never);
    }

    [Theory]
    [InlineData("System.Bot-3.10.0", "3.10.0")]
    [InlineData("System.Bot-3.12.1-beta.2", "3.12.1")]
    [InlineData("System.Botany-9.0.0", null)]
    public void ParseVersion_ReadsTheVersionOfTheModelName(string fullName, string? expected) =>
        (BotImportMethodCapability.ParseVersion(fullName)?.ToString()).Should().Be(expected);

    /// <summary>The tenant's CK models with <c>System.Bot</c> in <paramref name="version" /> (none for <c>null</c>).</summary>
    private static string BotModel(string? version) =>
        JsonSerializer.Serialize(new
        {
            data = new
            {
                constructionKit = new
                {
                    models = new
                    {
                        items = new[] { ("System", "System-2.9.0"), ("System.Bot", $"System.Bot-{version}") }
                            .Where(m => version != null || m.Item1 != "System.Bot")
                            .Select(m => new { id = new { name = m.Item1, fullName = m.Item2 } })
                            .ToArray()
                    }
                }
            }
        });

    [Fact]
    public async Task ImportRuntimeModel_HomeTenant_RunsImportRtWithUpsert_AfterTheKnowledgeCheck()
    {
        GivenModelUpload();
        var (id, path) = FileTransferStore.ReserveUpload(CallerOwner, "data.json");
        File.WriteAllText(path, RuntimeModelJson);
        CompleteStagedUpload(id, RuntimeModelJson.Length);
        GivenLoopback(BotModel("3.10.0"), Accepted("importRt"), Succeeded("ImportRt-1", $$"""{"jobId":"{{JobId}}"}"""));

        var result = await CkModelFileTools.ImportRuntimeModel(MockServer.Object, id,
            ImportStrategyDto.Upsert);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.JobId.Should().Be(JobId);
        Variables(_service!.Bodies[1]).Should().Contain("\"tusFileId\":\"tus-model-1\"").And.Contain("UPSERT");
        MockAssetClient.Verify(c => c.ImportRtModelAsync(It.IsAny<string>(),
            It.IsAny<ImportStrategyDto>(),
            It.IsAny<string>()), Times.Never);
        AssertNoJobApi();
    }

    [Fact]
    public async Task ImportRuntimeModel_DeclaredErrorOfTheOperation_IsReturnedWithItsCode()
    {
        GivenModelUpload();
        GivenLoopback(BotModel("3.10.0"), Accepted("importRt"), Failed("ImportRt-1", "RT_IMPORT_FAILED", ("jobId", JobId)));

        var result = await CkModelFileTools.ImportRuntimeModel(MockServer.Object, content: RuntimeModelJson,
            format: "json");

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("RT_IMPORT_FAILED");
        result.ErrorMessage.Should().Contain(JobId);
        AssertNoJobApi();
    }

    private void AssertNoJobApi()
    {
        MockBotClient.Verify(c => c.GetImportJobStatus(It.IsAny<string>()), Times.Never);
        MockBotClient.Verify(c => c.StartDumpRepositoryAsync(It.IsAny<string>(), It.IsAny<bool>()), Times.Never);
        MockBotClient.Verify(c => c.StartRestoreFromUploadAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<bool>()), Times.Never);
    }

    private void GivenRestoreUpload() =>
        MockBotClient.Setup(c => c.UploadRestoreFileWithTusAsync(DefaultTenantId, "db", It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("tus-restore-1");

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

    private static string MethodError(string field, string code, string? message = null, string reason = "test") =>
        JsonSerializer.Serialize(new
        {
            errors = new[]
            {
                new
                {
                    message = message ?? $"The CK method call failed: {code}",
                    extensions = new { code, parameters = new Dictionary<string, string> { ["reason"] = reason } }
                }
            },
            data = new
            {
                runtime = new { systemBotTenantRepositorys = new Dictionary<string, object?> { [field] = null } }
            }
        });

    private static string QueryError(string code, string message) =>
        JsonSerializer.Serialize(new
        {
            errors = new[] { new { message, extensions = new { code } } },
            data = (object?)null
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
        private readonly Queue<(int Status, string Body)> _queued = new();
        private readonly List<string> _bodies = [];
        private readonly Lock _sync = new();
        private (int Status, string Body) _always = (200, "{}");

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
                    _queued.Enqueue((200, body));
                }
            }
        }

        /// <summary>Queues a plain-text answer with <paramref name="status" /> (e.g. a developer exception page).</summary>
        public void RespondWithStatus(int status, string body)
        {
            lock (_sync)
            {
                _queued.Enqueue((status, body));
            }
        }

        /// <summary>Answers every request after the queued ones with <paramref name="status" /> and <paramref name="body" />.</summary>
        public void RespondAlways(int status, string body)
        {
            lock (_sync)
            {
                _always = (status, body);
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
                (int Status, string Body) response;
                lock (_sync)
                {
                    _bodies.Add(body);
                    response = _queued.Count > 0 ? _queued.Dequeue() : _always;
                }

                var bytes = Encoding.UTF8.GetBytes(response.Body);
                context.Response.StatusCode = response.Status;
                context.Response.ContentType = response.Status == 200 ? "application/json" : "text/plain";
                await context.Response.OutputStream.WriteAsync(bytes);
                context.Response.Close();
            }
        }
    }
}
