using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

public class TenantBackupToolsTests : ToolTestBase
{
    public TenantBackupToolsTests()
    {
        GivenAuthenticated();
        // These tests cover the job API path: the TenantRepository methods are not offered (AB#10948). The method path
        // is covered by BotRepositoryMethodToolsTests.
        CkMethods.HandlerNotAvailable();
    }

    private void GivenJobSucceeds(string jobId) =>
        MockBotClient.Setup(c => c.GetImportJobStatus(jobId))
            .ReturnsAsync(new JobDto { Id = jobId, Status = "Succeeded" });

    // ── dump_tenant ─────────────────────────────────────────────────────────

    [Fact]
    public async Task DumpTenant_HappyPath_RegistersDownload()
    {
        MockBotClient.Setup(c => c.StartDumpRepositoryAsync("target-tenant"))
            .ReturnsAsync(new JobResponseDto("dump-job-1"));
        GivenJobSucceeds("dump-job-1");
        MockBotClient.Setup(c => c.DownloadDumpToFileAsync(
                "target-tenant", "dump-job-1", It.IsAny<string>(),
                It.IsAny<Action<long>?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, string path, Action<long>? _, CancellationToken _) =>
            {
                File.WriteAllText(path, "dump-bytes");
                return Task.CompletedTask;
            });

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, "target-tenant");

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.TransferId.Should().NotBeNullOrEmpty();
        result.FileName.Should().Be("target-tenant-dump.tar.gz");
        result.DownloadUrlPath.Should().Be("/file-transfer/download", "the transfer id never travels in the URL");
        result.TransferIdHeader.Should().Be("X-Transfer-Id");
        result.TransferKeyHeader.Should().Be("X-Transfer-Key");
        result.TransferKey.Should().NotBeNullOrEmpty();
        result.Message.Should().NotContain(result.TransferKey!);
        FileTransferStore.GetDownload(result.TransferId!, CallerPrincipal).Should().NotBeNull();
        FileTransferStore.ConsumeDownloadKey(result.TransferId!, result.TransferKey!, TransferKeyCaller.Anonymous)
            .Should().NotBeNull("the key unlocks this download once");
        MockBotClient.Verify(c => c.StartDumpRepositoryAsync("target-tenant", false), Times.Once);
    }

    [Fact]
    public async Task DumpTenant_IncludeArchiveData_PassesFlagToSdk()
    {
        MockBotClient.Setup(c => c.StartDumpRepositoryAsync("target-tenant", true))
            .ReturnsAsync(new JobResponseDto("dump-job-arc"));
        GivenJobSucceeds("dump-job-arc");
        MockBotClient.Setup(c => c.DownloadDumpToFileAsync(
                "target-tenant", "dump-job-arc", It.IsAny<string>(),
                It.IsAny<Action<long>?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, string path, Action<long>? _, CancellationToken _) =>
            {
                File.WriteAllText(path, "dump-bytes");
                return Task.CompletedTask;
            });

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, "target-tenant",
            includeArchiveData: true);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        MockBotClient.Verify(c => c.StartDumpRepositoryAsync("target-tenant", true), Times.Once);
    }

    [Fact]
    public async Task DumpTenant_CustomFileName_IsUsed()
    {
        MockBotClient.Setup(c => c.StartDumpRepositoryAsync("t1"))
            .ReturnsAsync(new JobResponseDto("dump-job-2"));
        GivenJobSucceeds("dump-job-2");
        MockBotClient.Setup(c => c.DownloadDumpToFileAsync(
                "t1", "dump-job-2", It.IsAny<string>(),
                It.IsAny<Action<long>?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, string path, Action<long>? _, CancellationToken _) =>
            {
                File.WriteAllText(path, "x");
                return Task.CompletedTask;
            });

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, "t1",
            fileName: "my-backup.tar.gz");

        result.IsSuccess.Should().BeTrue();
        result.FileName.Should().Be("my-backup.tar.gz");
    }

    [Fact]
    public async Task DumpTenant_MissingTargetTenant_ReturnsValidationError()
    {
        var result = await TenantBackupTools.DumpTenant(MockServer.Object, "");
        result.IsSuccess.Should().BeFalse();
    }

    [Fact]
    public async Task DumpTenant_Unauthenticated_ReturnsAuthError()
    {
        GivenUnauthenticated();
        var result = await TenantBackupTools.DumpTenant(MockServer.Object, "t1");
        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Not authenticated");
    }

    [Fact]
    public async Task DumpTenant_JobFails_ReturnsErrorWithoutDownload()
    {
        MockBotClient.Setup(c => c.StartDumpRepositoryAsync("t1"))
            .ReturnsAsync(new JobResponseDto("dump-fail"));
        MockBotClient.Setup(c => c.GetImportJobStatus("dump-fail"))
            .ReturnsAsync(new JobDto { Status = "Failed", ErrorMessage = "out of disk" });

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, "t1");

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("out of disk");
    }

    // ── restore_tenant ──────────────────────────────────────────────────────

    private (string transferId, string filePath) StageRestoreUpload()
    {
        var (id, path) = FileTransferStore.ReserveUpload(CallerOwner, "dump.tar.gz");
        File.WriteAllBytes(path, [0, 1, 2]);
        CompleteStagedUpload(id, 3);
        return (id, path);
    }

    [Fact]
    public async Task RestoreTenant_WithoutConfirm_Refuses()
    {
        var (transferId, _) = StageRestoreUpload();

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object,
            transferId, "target", "newdb");

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("confirm=true");
        MockBotClient.Verify(c => c.RestoreRepositoryWithTusAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<Action<double>?>(),
            It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task RestoreTenant_WithConfirm_CallsTusAndWaits()
    {
        var (transferId, _) = StageRestoreUpload();
        MockBotClient.Setup(c => c.RestoreRepositoryWithTusAsync(
                "target", "newdb", It.IsAny<string>(),
                null, false, It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobResponseDto("restore-1"));
        GivenJobSucceeds("restore-1");

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object,
            transferId, "target", "newdb", confirm: true);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.JobId.Should().Be("restore-1");
        // Upload buffer cleaned up on success.
        FileTransferStore.GetUpload(transferId, CallerOwner).Should().BeNull();
        MockBotClient.Verify(c => c.RestoreRepositoryWithTusAsync(
            "target", "newdb", It.IsAny<string>(),
            null, false, It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RestoreTenant_RestoreArchiveData_PassesFlagToSdk()
    {
        var (transferId, _) = StageRestoreUpload();
        MockBotClient.Setup(c => c.RestoreRepositoryWithTusAsync(
                "target", "newdb", It.IsAny<string>(),
                null, true, It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobResponseDto("restore-arc"));
        GivenJobSucceeds("restore-arc");

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object,
            transferId, "target", "newdb", restoreArchiveData: true, confirm: true);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        MockBotClient.Verify(c => c.RestoreRepositoryWithTusAsync(
            "target", "newdb", It.IsAny<string>(),
            null, true, It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RestoreTenant_WithOldDatabaseName_PassesItToSdk()
    {
        var (transferId, _) = StageRestoreUpload();
        MockBotClient.Setup(c => c.RestoreRepositoryWithTusAsync(
                "target", "newdb", It.IsAny<string>(),
                "olddb", false, It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new JobResponseDto("restore-2"));
        GivenJobSucceeds("restore-2");

        var result = await TenantBackupTools.RestoreTenant(MockServer.Object,
            transferId, "target", "newdb", oldDatabaseName: "olddb", confirm: true);

        result.IsSuccess.Should().BeTrue();
        MockBotClient.Verify(c => c.RestoreRepositoryWithTusAsync(
            "target", "newdb", It.IsAny<string>(),
            "olddb", false, It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task RestoreTenant_UnknownTransfer_ReturnsError()
    {
        var result = await TenantBackupTools.RestoreTenant(MockServer.Object,
            "nope", "target", "newdb", confirm: true);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not found");
    }

    [Fact]
    public async Task RestoreTenant_MissingArgs_ReturnsValidationError()
    {
        var result = await TenantBackupTools.RestoreTenant(MockServer.Object,
            "", "", "");
        result.IsSuccess.Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(SuppliedFileNameCases.All), MemberType = typeof(SuppliedFileNameCases))]
    public async Task DumpTenant_SuppliedFileName_IsReducedToBareNameInTempDirectory(string fileName, string? expected)
    {
        MockBotClient.Setup(c => c.StartDumpRepositoryAsync("t1"))
            .ReturnsAsync(new JobResponseDto("dump-job-n"));
        GivenJobSucceeds("dump-job-n");
        string? writtenPath = null;
        MockBotClient.Setup(c => c.DownloadDumpToFileAsync(
                "t1", "dump-job-n", It.IsAny<string>(),
                It.IsAny<Action<long>?>(), It.IsAny<CancellationToken>()))
            .Returns((string _, string _, string path, Action<long>? _, CancellationToken _) =>
            {
                writtenPath = path;
                File.WriteAllText(path, "x");
                return Task.CompletedTask;
            });

        var result = await TenantBackupTools.DumpTenant(MockServer.Object, "t1", fileName: fileName);

        var name = expected ?? "t1-dump.tar.gz";
        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.FileName.Should().Be(name);
        FileTransferStore.GetDownload(result.TransferId!, CallerPrincipal)!.FileName.Should().Be(name);
        SuppliedFileNameCases.AssertDirectlyInTempWithName(writtenPath, name);
    }
}
