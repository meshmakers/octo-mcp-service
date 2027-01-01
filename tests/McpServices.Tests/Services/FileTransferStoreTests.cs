using FluentAssertions;
using McpServices.Tests.Tools;
using Meshmakers.Octo.Backend.McpServices.Services;
using Xunit;

namespace McpServices.Tests.Services;

public class FileTransferStoreTests
{
    private const string Sess1Principal = "c:sess-1";

    /// <summary>Owner tag whose principal follows the label (the anonymous label has no principal).</summary>
    private static FileTransferOwner O(string label) =>
        new(label, label == McpSessionContext.AnonymousCallerLabel ? null : "c:" + label);

    /// <summary>What a successful PUT does: claim, then commit.</summary>
    private static void Complete(FileTransferStore store, string id, long size, string principal = Sess1Principal)
    {
        store.TryClaimUpload(id, principal).Status.Should().Be(UploadClaimStatus.Claimed);
        store.CompleteUpload(id, size).Should().BeTrue();
    }

    [Fact]
    public void ReserveUpload_ReturnsIdAndTargetPath()
    {
        var store = new FileTransferStore();

        var (id, path) = store.ReserveUpload(O("sess-1"), "model.json");

        id.Should().NotBeNullOrEmpty();
        path.Should().NotBeNullOrEmpty();
        path.Should().Contain("model.json");
    }

    [Fact]
    public void CompleteUpload_MakesUploadVisible()
    {
        var store = new FileTransferStore();
        var (id, path) = store.ReserveUpload(O("sess-1"), "model.json");

        File.WriteAllText(path, "{}");
        Complete(store, id, 2);

        var upload = store.GetUpload(id, O("sess-1"));
        upload.Should().NotBeNull();
        upload!.SessionId.Should().Be("sess-1");
        upload.SizeBytes.Should().Be(2);
        upload.FileName.Should().Be("model.json");
    }

    [Fact]
    public void GetUpload_BeforeComplete_ReturnsNull()
    {
        var store = new FileTransferStore();
        var (id, _) = store.ReserveUpload(O("sess-1"), "model.json");

        store.GetUpload(id, O("sess-1")).Should().BeNull();
    }

    [Fact]
    public void GetUpload_UnknownId_ReturnsNull()
    {
        var store = new FileTransferStore();
        store.GetUpload("nope", O("sess-1")).Should().BeNull();
    }

    [Fact]
    public void DeleteUpload_RemovesEntryAndFile()
    {
        var store = new FileTransferStore();
        var (id, path) = store.ReserveUpload(O("sess-1"), "model.json");
        File.WriteAllText(path, "{}");
        Complete(store, id, 2);

        store.DeleteUpload(id);

        store.GetUpload(id, O("sess-1")).Should().BeNull();
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public void RegisterDownload_AndGetDownload_RoundtripsMetadata()
    {
        var store = new FileTransferStore();
        var path = Path.GetTempFileName();
        File.WriteAllText(path, "dump-content");

        var id = store.RegisterDownload(O("sess-1"), path, "dump.tar.gz");

        var download = store.GetDownload(id, Sess1Principal);
        download.Should().NotBeNull();
        download!.FileName.Should().Be("dump.tar.gz");
        download.FilePath.Should().Be(path);
        download.SizeBytes.Should().BeGreaterThan(0);

        store.DeleteDownload(id);
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public void ExpiredUpload_ReturnsNullAndDeletes()
    {
        var store = new FileTransferStore();
        var (id, path) = store.ReserveUpload(O("sess-1"), "x.json", TimeSpan.FromMilliseconds(200));
        File.WriteAllText(path, "x");
        Complete(store, id, 1);
        Thread.Sleep(250);

        Thread.Sleep(50);

        store.GetUpload(id, O("sess-1")).Should().BeNull();
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public void TryClaimUpload_ByTheOwner_ReturnsTheTarget_ASecondClaimIsInProgress()
    {
        var store = new FileTransferStore();
        var (id, path) = store.ReserveUpload(O("sess-1"), "x.json");

        store.TryClaimUpload(id, Sess1Principal).Should().Be((UploadClaimStatus.Claimed, path));
        store.TryClaimUpload(id, Sess1Principal).Should().Be((UploadClaimStatus.InProgress, (string?)null));
    }

    [Fact]
    public void TryClaimUpload_UnknownId_ForeignOrMissingPrincipal_IsNotFound_AndLeavesTheSlot()
    {
        var store = new FileTransferStore();
        var (id, path) = store.ReserveUpload(O("sess-1"), "x.json");

        store.TryClaimUpload("nope", Sess1Principal).Status.Should().Be(UploadClaimStatus.NotFound);
        store.TryClaimUpload(id, "c:sess-2").Status.Should().Be(UploadClaimStatus.NotFound);
        store.TryClaimUpload(id, null).Status.Should().Be(UploadClaimStatus.NotFound);
        store.TryClaimUpload(id, McpSessionContext.AnonymousCallerLabel).Status.Should().Be(UploadClaimStatus.NotFound);
        store.TryClaimUpload(id, Sess1Principal).Should().Be((UploadClaimStatus.Claimed, path));
    }

    [Fact]
    public void TryClaimUpload_ForeignPrincipal_GetsNotFound_EvenWhileTheOwnersPutRuns()
    {
        // 409 would tell a foreign caller that the id exists.
        var store = new FileTransferStore();
        var (id, _) = store.ReserveUpload(O("sess-1"), "x.json");
        store.TryClaimUpload(id, Sess1Principal);

        store.TryClaimUpload(id, "c:sess-2").Status.Should().Be(UploadClaimStatus.NotFound);
    }

    [Fact]
    public void TryClaimUpload_ManyConcurrentClaims_ExactlyOneWins()
    {
        var store = new FileTransferStore();
        for (var round = 0; round < 50; round++)
        {
            var (id, _) = store.ReserveUpload(O("sess-1"), "x.json");
            var results = new UploadClaimStatus[16];
            using var start = new Barrier(results.Length);
            Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = results.Length }, i =>
            {
                start.SignalAndWait();
                results[i] = store.TryClaimUpload(id, Sess1Principal).Status;
            });

            results.Count(r => r == UploadClaimStatus.Claimed).Should().Be(1);
            results.Count(r => r == UploadClaimStatus.InProgress).Should().Be(results.Length - 1);
        }
    }

    [Fact]
    public void GetUpload_SameSessionLabelButAnotherPrincipal_ReturnsNull()
    {
        // The same client id in another tenant has the same label but another principal.
        var store = new FileTransferStore();
        var owner = new FileTransferOwner("c:mirrored-client", "c:mirrored-client:tenant-a");
        var (id, path) = store.ReserveUpload(owner, "x.json");
        File.WriteAllText(path, "x");
        Complete(store, id, 1, owner.Principal!);

        var other = new FileTransferOwner("c:mirrored-client", "c:mirrored-client:tenant-b");
        store.GetUpload(id, other).Should().BeNull();
        store.CancelTransfer(id, other);
        store.GetUpload(id, owner).Should().NotBeNull();
        store.DeleteUpload(id);
    }

    [Fact]
    public void CompleteUpload_WithoutClaim_IsRefused()
    {
        var store = new FileTransferStore();
        var (id, _) = store.ReserveUpload(O("sess-1"), "x.json");

        store.CompleteUpload(id, 1).Should().BeFalse();
        store.GetUpload(id, O("sess-1")).Should().BeNull();
    }

    [Fact]
    public void AbortUpload_EndsTheReservationAndDeletesThePartialFile()
    {
        var store = new FileTransferStore();
        var (id, path) = store.ReserveUpload(O("sess-1"), "x.json");
        store.TryClaimUpload(id, Sess1Principal);
        File.WriteAllText(path, "half");

        store.AbortUpload(id);

        File.Exists(path).Should().BeFalse();
        store.TryClaimUpload(id, Sess1Principal).Status.Should().Be(UploadClaimStatus.NotFound);
        store.CompleteUpload(id, 4).Should().BeFalse();
    }

    [Fact]
    public void ExpiredReservation_CannotBeClaimed()
    {
        var store = new FileTransferStore();
        var (id, _) = store.ReserveUpload(O("sess-1"), "x.json", TimeSpan.FromMilliseconds(1));
        Thread.Sleep(30);

        store.TryClaimUpload(id, Sess1Principal).Status.Should().Be(UploadClaimStatus.NotFound);
    }

    [Fact]
    public void GetDownload_ForeignOrMissingPrincipal_ReturnsNull_AndKeepsTheEntry()
    {
        var store = new FileTransferStore();
        var path = Path.GetTempFileName();
        var id = store.RegisterDownload(O("sess-1"), path, "dump.tar.gz");

        store.GetDownload(id, "c:sess-2").Should().BeNull();
        store.GetDownload(id, null).Should().BeNull();
        store.GetDownload(id, Sess1Principal).Should().NotBeNull();
        store.DeleteDownload(id);
    }

    [Fact]
    public void Entries_OfAnUnidentifiableCreator_MatchNoPrincipal()
    {
        var store = new FileTransferStore();
        var (uploadId, _) = store.ReserveUpload(O("anonymous"), "x.json");
        var path = Path.GetTempFileName();
        var downloadId = store.RegisterDownload(new FileTransferOwner("anonymous", McpSessionContext.AnonymousCallerLabel), path, "d");

        store.TryClaimUpload(uploadId, McpSessionContext.AnonymousCallerLabel).Status.Should().Be(UploadClaimStatus.NotFound);
        store.GetDownload(downloadId, McpSessionContext.AnonymousCallerLabel).Should().BeNull();
        store.DeleteDownload(downloadId);
    }

    // ── ownership ──────────────────────────────────────────────────

    [Fact]
    public void GetUpload_ForeignSession_ReturnsNullAndKeepsUploadForOwner()
    {
        var store = new FileTransferStore();
        var (id, path) = store.ReserveUpload(O("sess-1"), "model.json");
        File.WriteAllText(path, "{}");
        Complete(store, id, 2);

        store.GetUpload(id, O("sess-2")).Should().BeNull();

        store.GetUpload(id, O("sess-1")).Should().NotBeNull("the foreign attempt must not consume the upload");
        File.Exists(path).Should().BeTrue();
    }

    [Theory]
    [InlineData("")]
    [InlineData("anonymous")]
    public void GetUpload_UnidentifiableCaller_NeverMatches(string caller)
    {
        var store = new FileTransferStore();
        // Even an upload that was itself tagged "anonymous" must not be consumable: the label is shared.
        var (id, path) = store.ReserveUpload(new FileTransferOwner("anonymous", "c:anon-owner"), "model.json");
        File.WriteAllText(path, "{}");
        Complete(store, id, 2, "c:anon-owner");

        store.GetUpload(id, O(caller)).Should().BeNull();
    }

    [Fact]
    public void CancelTransfer_ForeignSession_IsNoOp()
    {
        var store = new FileTransferStore();
        var (id, path) = store.ReserveUpload(O("sess-1"), "model.json");
        File.WriteAllText(path, "{}");
        Complete(store, id, 2);
        var downloadFile = Path.GetTempFileName();
        var downloadId = store.RegisterDownload(O("sess-1"), downloadFile, "dump.tar.gz");

        store.CancelTransfer(id, O("sess-2"));
        store.CancelTransfer(downloadId, O("sess-2"));

        store.GetUpload(id, O("sess-1")).Should().NotBeNull();
        store.GetDownload(downloadId, Sess1Principal).Should().NotBeNull();
        File.Exists(downloadFile).Should().BeTrue();
    }

    [Fact]
    public void CancelTransfer_OwnSession_RemovesUploadPendingSlotAndDownload()
    {
        var store = new FileTransferStore();
        var (doneId, donePath) = store.ReserveUpload(O("sess-1"), "a.json");
        File.WriteAllText(donePath, "{}");
        Complete(store, doneId, 2);
        var (pendingId, _) = store.ReserveUpload(O("sess-1"), "b.json");
        var downloadFile = Path.GetTempFileName();
        var downloadId = store.RegisterDownload(O("sess-1"), downloadFile, "dump.tar.gz");

        store.CancelTransfer(doneId, O("sess-1"));
        store.CancelTransfer(pendingId, O("sess-1"));
        store.CancelTransfer(downloadId, O("sess-1"));

        store.GetUpload(doneId, O("sess-1")).Should().BeNull();
        File.Exists(donePath).Should().BeFalse();
        store.TryClaimUpload(pendingId, Sess1Principal).Status.Should().Be(UploadClaimStatus.NotFound);
        store.GetDownload(downloadId, Sess1Principal).Should().BeNull();
        File.Exists(downloadFile).Should().BeFalse();
    }

    [Fact]
    public void GetDownload_Expired_ReturnsNullAndDeletesFile()
    {
        var store = new FileTransferStore();
        var path = Path.GetTempFileName();
        var id = store.RegisterDownload(O("sess-1"), path, "dump.tar.gz", TimeSpan.FromMilliseconds(1));

        Thread.Sleep(50);

        store.GetDownload(id, Sess1Principal).Should().BeNull();
        File.Exists(path).Should().BeFalse();
    }

    [Fact]
    public void SweepExpired_RemovesOnlyExpiredDownloads()
    {
        var store = new FileTransferStore();
        var expiredPath = Path.GetTempFileName();
        var livePath = Path.GetTempFileName();
        var expired = store.RegisterDownload(O("sess-1"), expiredPath, "a", TimeSpan.FromMilliseconds(1));
        var live = store.RegisterDownload(O("sess-1"), livePath, "b");
        Thread.Sleep(50);

        store.SweepExpired();

        File.Exists(expiredPath).Should().BeFalse();
        File.Exists(livePath).Should().BeTrue();
        store.GetDownload(expired, Sess1Principal).Should().BeNull();
        store.GetDownload(live, Sess1Principal).Should().NotBeNull();
        store.DeleteDownload(live);
    }

    // ---------------------------------------------------------------- one-time transfer key

    private static readonly FileTransferOwner KeyOwner = new("u:t1:alice|s1", "u:t1:alice", "t1");
    private static readonly TransferKeyCaller OwnerToken = new(true, "u:t1:alice", "t1");

    [Fact]
    public void KeyLifetime_DefaultsToFiveMinutes_AndRefusesZeroOrMoreThanTenMinutes()
    {
        new FileTransferStore().KeyLifetime.Should().Be(TimeSpan.FromMinutes(5));
        new FileTransferStore(TimeSpan.FromMinutes(10)).KeyLifetime.Should().Be(TimeSpan.FromMinutes(10));

        var zero = () => new FileTransferStore(TimeSpan.Zero);
        var tooLong = () => new FileTransferStore(TimeSpan.FromMinutes(10).Add(TimeSpan.FromSeconds(1)));
        zero.Should().Throw<ArgumentOutOfRangeException>();
        tooLong.Should().Throw<ArgumentOutOfRangeException>();
    }

    [Fact]
    public void IssueTransferKey_IsOpaqueHighEntropy_ExpiresWithinTheLifetime_AndNeverAfterTheTransfer()
    {
        var store = new FileTransferStore(TimeSpan.FromMinutes(2));
        var (id, _) = store.ReserveUpload(KeyOwner, "m.yaml");
        var before = DateTime.UtcNow;

        var key = store.IssueTransferKey(id, FileTransferDirection.Upload, KeyOwner)!;

        key.Key.Should().MatchRegex("^[A-Za-z0-9_-]{43}$", "256 random bits, base64url");
        key.Key.Should().NotContain(id);
        key.ExpiresAtUtc.Should().BeOnOrAfter(before.AddMinutes(2).AddSeconds(-1)).And.BeOnOrBefore(DateTime.UtcNow.AddMinutes(2));
        store.IssueTransferKey(id, FileTransferDirection.Upload, KeyOwner, TimeSpan.FromHours(1))!.ExpiresAtUtc
            .Should().BeOnOrBefore(DateTime.UtcNow.AddMinutes(2), "a longer ttl is capped at the configured lifetime");

        var (shortId, _) = store.ReserveUpload(KeyOwner, "m.yaml", TimeSpan.FromSeconds(30));
        store.IssueTransferKey(shortId, FileTransferDirection.Upload, KeyOwner)!.ExpiresAtUtc
            .Should().BeOnOrBefore(DateTime.UtcNow.AddSeconds(30), "a key never outlives its transfer");
    }

    [Fact]
    public void IssueTransferKey_TwoKeys_AreDifferent_AndTheNewOneReplacesTheOld()
    {
        var store = new FileTransferStore();
        var (id, _) = store.ReserveUpload(KeyOwner, "m.yaml");
        var first = store.IssueTransferKey(id, FileTransferDirection.Upload, KeyOwner)!.Key;
        var second = store.IssueTransferKey(id, FileTransferDirection.Upload, KeyOwner)!.Key;

        second.Should().NotBe(first);
        store.TryClaimUploadWithKey(id, first, TransferKeyCaller.Anonymous).Status.Should().Be(UploadClaimStatus.NotFound);
        store.TryClaimUploadWithKey(id, second, TransferKeyCaller.Anonymous).Status.Should().Be(UploadClaimStatus.Claimed);
    }

    [Fact]
    public void IssueTransferKey_RefusesUnknownForeignWrongDirectionAndTenantlessOwners()
    {
        var store = new FileTransferStore();
        var (id, _) = store.ReserveUpload(KeyOwner, "m.yaml");

        store.IssueTransferKey("unknown", FileTransferDirection.Upload, KeyOwner).Should().BeNull();
        store.IssueTransferKey(id, FileTransferDirection.Upload, new FileTransferOwner("u:t1:bob|s", "u:t1:bob", "t1"))
            .Should().BeNull("only the creator gets a key");
        store.IssueTransferKey(id, FileTransferDirection.Download, KeyOwner).Should().BeNull("an upload has no download key");

        // A client-credentials token without tenant_id: no principal, no tenant (fail closed).
        var tenantless = new FileTransferOwner("c:ai-worker|s", null, null);
        tenantless.CanOwnTransfer.Should().BeFalse();
        var (tenantlessId, _) = store.ReserveUpload(tenantless, "m.yaml");
        store.IssueTransferKey(tenantlessId, FileTransferDirection.Upload, tenantless).Should().BeNull();
        new FileTransferOwner("u:-:alice|s", "u:-:alice", null).CanOwnTransfer.Should().BeFalse();
    }

    [Fact]
    public void ClaimWithKey_IsSingleUse_AndBindsTheCallersToken()
    {
        var store = new FileTransferStore();
        var (id, _) = store.ReserveUpload(KeyOwner, "m.yaml");
        var key = store.IssueTransferKey(id, FileTransferDirection.Upload, KeyOwner)!.Key;

        store.TryClaimUploadWithKey(id, key, new TransferKeyCaller(true, "u:t1:bob", "t1")).Status
            .Should().Be(UploadClaimStatus.NotFound, "another user");
        store.TryClaimUploadWithKey(id, key, new TransferKeyCaller(true, "u:t1:alice", "t2")).Status
            .Should().Be(UploadClaimStatus.NotFound, "the owner's principal with a token of another tenant");
        store.TryClaimUploadWithKey(id, key, new TransferKeyCaller(true, null, null)).Status
            .Should().Be(UploadClaimStatus.NotFound, "an authenticated caller without owner key");
        store.HasTransferKey(id).Should().BeTrue();

        store.TryClaimUploadWithKey(id, key, OwnerToken).Status.Should().Be(UploadClaimStatus.Claimed);
        store.HasTransferKey(id).Should().BeFalse();
        store.TryClaimUploadWithKey(id, key, OwnerToken).Status.Should().Be(UploadClaimStatus.NotFound, "used");
    }

    [Fact]
    public void ClaimWithKey_WhileABearerPutHoldsTheSlot_IsInProgress_AndTheKeyStaysUnused()
    {
        var store = new FileTransferStore();
        var (id, _) = store.ReserveUpload(KeyOwner, "m.yaml");
        var key = store.IssueTransferKey(id, FileTransferDirection.Upload, KeyOwner)!.Key;
        store.TryClaimUpload(id, KeyOwner.Principal).Status.Should().Be(UploadClaimStatus.Claimed);

        store.TryClaimUploadWithKey(id, key, TransferKeyCaller.Anonymous).Status.Should().Be(UploadClaimStatus.InProgress);
        store.HasTransferKey(id).Should().BeTrue();
    }

    [Fact]
    public void ConsumeDownloadKey_ExpiredKey_IsRefusedAndDropped_TheDownloadStays()
    {
        var store = new FileTransferStore();
        var path = Path.GetTempFileName();
        var id = store.RegisterDownload(KeyOwner, path, "f.bin");
        var key = store.IssueTransferKey(id, FileTransferDirection.Download, KeyOwner, TimeSpan.Zero)!.Key;

        store.ConsumeDownloadKey(id, key, TransferKeyCaller.Anonymous).Should().BeNull();
        store.HasTransferKey(id).Should().BeFalse();
        store.GetDownload(id, KeyOwner.Principal).Should().NotBeNull();
        store.DeleteDownload(id);
    }

    /// <summary>
    ///     Starts <paramref name="count" /> dedicated threads that run <paramref name="action" /> at the same moment. Not
    ///     the thread pool: blocking pool threads would slow down the HTTP tests that run in parallel.
    /// </summary>
    private static void RunConcurrently(int count, Action<int> action)
    {
        // A kernel event, not a spinning Barrier: spinning threads starve the HTTP tests running in parallel.
        using var start = new ManualResetEvent(false);
        var threads = Enumerable.Range(0, count).Select(i => new Thread(() =>
        {
            start.WaitOne();
            action(i);
        })).ToList();
        threads.ForEach(t => t.Start());
        start.Set();
        threads.ForEach(t => t.Join());
    }

    [Fact]
    public void ConsumeDownloadKey_ConcurrentCalls_ExactlyOneWins()
    {
        var store = new FileTransferStore();
        var path = Path.GetTempFileName();
        var id = store.RegisterDownload(KeyOwner, path, "f.bin");
        var key = store.IssueTransferKey(id, FileTransferDirection.Download, KeyOwner)!.Key;
        var wins = 0;

        RunConcurrently(8, _ =>
        {
            if (store.ConsumeDownloadKey(id, key, TransferKeyCaller.Anonymous) != null)
            {
                Interlocked.Increment(ref wins);
            }
        });

        wins.Should().Be(1);
        store.DeleteDownload(id);
    }

    [Fact]
    public void ConcurrentKeyAndBearerClaims_OnlyOneWins()
    {
        var store = new FileTransferStore();
        var (id, _) = store.ReserveUpload(KeyOwner, "m.yaml");
        var key = store.IssueTransferKey(id, FileTransferDirection.Upload, KeyOwner)!.Key;
        var claimed = 0;

        RunConcurrently(8, i =>
        {
            var status = i % 2 == 0
                ? store.TryClaimUploadWithKey(id, key, TransferKeyCaller.Anonymous).Status
                : store.TryClaimUpload(id, KeyOwner.Principal).Status;
            if (status == UploadClaimStatus.Claimed)
            {
                Interlocked.Increment(ref claimed);
            }
        });

        claimed.Should().Be(1);
    }

    [Fact]
    public void Keys_AreRemovedWithTheirTransfer_AndBySweep()
    {
        var store = new FileTransferStore();
        var (completed, completedPath) = store.ReserveUpload(KeyOwner, "m.yaml");
        store.IssueTransferKey(completed, FileTransferDirection.Upload, KeyOwner);
        File.WriteAllText(completedPath, "x");
        store.TryClaimUpload(completed, KeyOwner.Principal);
        store.CompleteUpload(completed, 1).Should().BeTrue();
        store.HasTransferKey(completed).Should().BeFalse("a completed upload has nothing left to unlock");

        var (cancelled, _) = store.ReserveUpload(KeyOwner, "m.yaml");
        store.IssueTransferKey(cancelled, FileTransferDirection.Upload, KeyOwner);
        store.CancelTransfer(cancelled, KeyOwner);
        store.HasTransferKey(cancelled).Should().BeFalse();

        var download = store.RegisterDownload(KeyOwner, Path.GetTempFileName(), "f.bin");
        store.IssueTransferKey(download, FileTransferDirection.Download, KeyOwner);
        store.DeleteDownload(download);
        store.HasTransferKey(download).Should().BeFalse();

        var (swept, _) = store.ReserveUpload(KeyOwner, "m.yaml");
        store.IssueTransferKey(swept, FileTransferDirection.Upload, KeyOwner, TimeSpan.Zero);
        store.SweepExpired();
        store.HasTransferKey(swept).Should().BeFalse();
        store.TryClaimUpload(swept, KeyOwner.Principal).Status.Should().Be(UploadClaimStatus.Claimed,
            "an expired key does not end its transfer");
    }

    [Fact]
    public void TheStore_HoldsOnlyTheHashOfAKey()
    {
        var store = new FileTransferStore();
        var (id, _) = store.ReserveUpload(KeyOwner, "m.yaml");
        var key = store.IssueTransferKey(id, FileTransferDirection.Upload, KeyOwner)!.Key;

        var keys = (System.Collections.IDictionary)typeof(FileTransferStore)
            .GetField("_keys", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
            .GetValue(store)!;
        var entry = keys[id]!;
        var values = entry.GetType().GetProperties().Select(p => p.GetValue(entry)).ToList();

        values.OfType<string>().Should().NotContain(v => v.Contains(key), "no clear key in the store");
        values.OfType<byte[]>().Should().ContainSingle()
            .Which.Should().Equal(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(key)));
    }

    [Theory]
    [MemberData(nameof(SuppliedFileNameCases.All), MemberType = typeof(SuppliedFileNameCases))]
    public void ReserveUpload_SuppliedFileName_IsReducedToBareNameInStoreDirectory(string fileName, string? expected)
    {
        var store = new FileTransferStore();

        var (_, path) = store.ReserveUpload(O("sess-1"), fileName);

        var name = expected ?? "upload.bin";
        var baseDir = Path.Combine(Path.GetFullPath(Path.GetTempPath()), "octo-mcp-file-transfer");
        Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(path))).Should().Be(baseDir);
        Path.GetFileName(path).Should().EndWith("_" + name);
    }
}
