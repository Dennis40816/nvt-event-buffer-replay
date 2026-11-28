// Copyright (c) 2026 Dennis Liu. All rights reserved.
using Nvt.Replay.Analysis;

namespace Nvt.Replay.Tests;

public sealed class ReplaySidecarMigrationTests
{
    [Fact]
    public async Task LoadAsyncPreservesV011ReviewWithoutLoss()
    {
        // The frozen fixture follows v0.1.1 (f81ae713f73828a137fa42342ec8b42cc867275a):
        // src/Nvt.Replay.Analysis/ReplaySidecar.cs, ReplaySidecarStore.SaveAsync and its record types;
        // src/Nvt.Replay.Analysis/ReviewSession.cs, ReviewStateSnapshot and its enums.
        // It retains the writer's property order, camel-case enums, explicit null defaults,
        // two-space indentation and UTF-8 without BOM or a final newline. The writer ends
        // lines with CRLF on Windows; git may store LF, which the JSON reader treats the same.
        // Never regenerate with HEAD.
        var directory = Path.Combine(AppContext.BaseDirectory, $"sidecar-migration-{Guid.NewGuid():N}");
        var path = Path.Combine(directory, "synthetic-review.nvtreplay.json");
        var kernelPath = Path.Combine(directory, "kernel.log");
        var firmwarePath = Path.Combine(directory, "firmware.log");
        var fixture = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
            "..", "..", "..", "..", "fixtures", "migrations", "v0.1.1", "synthetic-review.json"));
        // 630784 (0x9A000) is not the record default, so a dropped base fails the test.
        var configuration = new ReplayDecodeConfiguration("0x97", "Benz Palm", "canonical-i2c-txt", 630784, "51927", 42);
        Directory.CreateDirectory(directory);
        try
        {
            await using (var source = File.OpenRead(fixture))
            await using (var destination = File.Create(path))
                await source.CopyToAsync(destination);
            await using (var kernel = File.Create(kernelPath))
                await kernel.WriteAsync(new byte[] { 97, 98, 99 });
            await using (var firmware = File.Create(firmwarePath))
                await firmware.WriteAsync(new byte[] { 100, 101, 102 });

            // MainWindow.ReadReviewSidecarAsync and the CLI open reviews through this entry point.
            var loaded = await new ReplaySidecarStore().LoadAsync(path,
                "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", configuration);

            Assert.True(loaded.SourceHashMatches);
            Assert.True(loaded.DecodeConfigurationMatches);
            Assert.False(loaded.RequiresExplicitConfirmation);
            Assert.Empty(loaded.Warnings);
            AssertDocument(loaded.Document);
            AssertEvidenceResolutions(loaded.Evidence, kernelPath, firmwarePath);
        }
        finally
        {
            File.Delete(path);
            File.Delete(kernelPath);
            File.Delete(firmwarePath);
            Directory.Delete(directory);
        }
    }

    private static void AssertDocument(ReplaySidecarDocument document)
    {
        Assert.Equal(1, document.SchemaVersion);
        Assert.Equal("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", document.SourceSha256);
        Assert.Equal("synthetic-capture.txt", document.SourceFileName);
        Assert.Equal(new DateTimeOffset(2026, 8, 15, 11, 12, 13, 456, TimeSpan.FromHours(8)), document.UpdatedAt);
        Assert.Equal(TimeSpan.FromHours(8), document.UpdatedAt.Offset);
        Assert.Equal("0x97", document.DecodeConfiguration.EventBufferVersion);
        Assert.Equal("Benz Palm", document.DecodeConfiguration.Desay97Profile);
        Assert.Equal("canonical-i2c-txt", document.DecodeConfiguration.SourceAdapterId);
        Assert.Equal(630784u, document.DecodeConfiguration.EventBufferBase);
        Assert.Equal("51927", document.DecodeConfiguration.RegisterProfile);
        Assert.Equal(42, document.DecodeConfiguration.TargetI2cAddress);
        Assert.Collection(document.Markers, AssertRangeMarker, AssertPointMarker);
        Assert.Collection(document.ReviewStates,
            state =>
            {
                Assert.Equal("COMMON_ASIL", state.GroupId);
                Assert.Equal(ReviewWorkflowState.Resolved, state.WorkflowState);
                Assert.Equal(ReviewDisposition.Expected, state.Disposition);
            },
            state =>
            {
                Assert.Equal("QA_SYNTHETIC_FAIL", state.GroupId);
                Assert.Equal(ReviewWorkflowState.Acknowledged, state.WorkflowState);
                Assert.Equal(ReviewDisposition.FalsePositive, state.Disposition);
            },
            state =>
            {
                Assert.Equal("STATE_SYNTHETIC", state.GroupId);
                Assert.Equal(ReviewWorkflowState.Open, state.WorkflowState);
                Assert.Equal(ReviewDisposition.None, state.Disposition);
            });
        Assert.Equal(4, document.VisibilityPreferences.Count);
        Assert.False(document.VisibilityPreferences["pauseOnAlarm"]);
        Assert.True(document.VisibilityPreferences["pauseOnBreak"]);
        Assert.False(document.VisibilityPreferences["pauseOnAllBreak"]);
        Assert.True(document.VisibilityPreferences["compressIdle"]);
    }

    private static void AssertRangeMarker(ReplayMarker marker)
    {
        Assert.Equal("marker-range", marker.Id);
        Assert.Equal("Synthetic alarm range", marker.Label);
        Assert.Equal(10, marker.StartLogicalIndex);
        Assert.Equal(14, marker.EndLogicalIndex);
        Assert.True(marker.IsRange);
        Assert.Equal(new DateTimeOffset(2026, 8, 14, 10, 20, 30, 123, TimeSpan.FromHours(8)), marker.CreatedAt);
        Assert.Equal(TimeSpan.FromHours(8), marker.CreatedAt.Offset);
        Assert.Equal("Check \"press\"\nThen release.", marker.Note);
        Assert.NotNull(marker.QaCaseIds);
        Assert.Collection(marker.QaCaseIds,
            id => Assert.Equal("QA-SYNTHETIC-007", id),
            id => Assert.Equal("QA-SYNTHETIC-008", id));
        Assert.NotNull(marker.Evidence);
        Assert.Collection(marker.Evidence, AssertKernelReference, AssertFirmwareReference);
    }

    private static void AssertPointMarker(ReplayMarker marker)
    {
        Assert.Equal("marker-point", marker.Id);
        Assert.Equal("Synthetic release", marker.Label);
        Assert.Equal(18, marker.StartLogicalIndex);
        Assert.Equal(18, marker.EndLogicalIndex);
        Assert.False(marker.IsRange);
        Assert.Equal(new DateTimeOffset(2026, 8, 14, 2, 21, 0, TimeSpan.Zero), marker.CreatedAt);
        Assert.Equal(TimeSpan.Zero, marker.CreatedAt.Offset);
        Assert.Null(marker.Note);
        Assert.Null(marker.QaCaseIds);
        Assert.Null(marker.Evidence);
    }

    private static void AssertKernelReference(ReplayEvidenceReference reference)
    {
        Assert.Equal("evidence-kernel", reference.Id);
        Assert.Equal(ReplayEvidenceKind.KernelLog, reference.Kind);
        Assert.Equal("kernel.log", reference.Path);
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", reference.Sha256);
        Assert.Equal("Synthetic kernel evidence", reference.Label);
    }

    private static void AssertFirmwareReference(ReplayEvidenceReference reference)
    {
        Assert.Equal("evidence-firmware", reference.Id);
        Assert.Equal(ReplayEvidenceKind.FirmwareLog, reference.Kind);
        Assert.Equal("firmware.log", reference.Path);
        Assert.Null(reference.Sha256);
        Assert.Null(reference.Label);
    }

    private static void AssertEvidenceResolutions(
        IReadOnlyList<ReplayEvidenceResolution> evidence, string kernelPath, string firmwarePath)
    {
        Assert.Collection(evidence,
            kernel =>
            {
                AssertKernelReference(kernel.Reference);
                Assert.Equal(kernelPath, kernel.ResolvedPath);
                Assert.True(kernel.Exists);
                Assert.True(kernel.HashMatches);
                Assert.Null(kernel.NotVerifiedReason);
            },
            firmware =>
            {
                AssertFirmwareReference(firmware.Reference);
                Assert.Equal(firmwarePath, firmware.ResolvedPath);
                Assert.True(firmware.Exists);
                Assert.True(firmware.HashMatches);
                Assert.Null(firmware.NotVerifiedReason);
            });
    }
}
