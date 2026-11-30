using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Nvt.Core.Csv;
using Nvt.Replay.Analysis;
using Nvt.Replay.Core;

namespace Nvt.Replay.Rendering;

/// <summary>Stores the output directory and paths of analysis artifacts and optional communication logs.</summary>
/// <param name="Directory">The absolute path of the analysis output directory.</param>
/// <param name="ReportJson">The path of the analysis report JSON file.</param>
/// <param name="EventsJson">The path of the analysis events JSON file.</param>
/// <param name="EventsCsv">The path of the analysis events CSV file.</param>
/// <param name="DiagnosticsJson">The path of the analysis diagnostics JSON file.</param>
/// <param name="DiagnosticsCsv">The path of the analysis diagnostics CSV file.</param>
/// <param name="ManifestJson">The path of the analysis manifest JSON file.</param>
/// <param name="HeatmapPng">The path of the analysis heatmap PNG file.</param>
/// <param name="CommunicationCsv">The readable communication CSV path, or null when source records are not supplied.</param>
/// <param name="CommunicationJsonl">The readable communication JSONL path, or null when source records are not supplied.</param>
public sealed record AnalysisOutputResult(
    string Directory,
    string ReportJson,
    string EventsJson,
    string EventsCsv,
    string DiagnosticsJson,
    string DiagnosticsCsv,
    string ManifestJson,
    string HeatmapPng,
    string? CommunicationCsv,
    string? CommunicationJsonl);

/// <summary>Writes analysis artifacts to an output directory with a recovery journal.</summary>
public sealed class AnalysisOutputWriter
{
    private const string JournalFileName = "analysis-journal.json";
    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
    };

    /// <summary>Writes analysis artifacts and optional communication logs, then returns their output paths.</summary>
    public async Task<AnalysisOutputResult> WriteAsync(
        string directory,
        CaptureAnalysisReport report,
        CancellationToken cancellationToken = default,
        IReadOnlyList<SourceRecord>? sourceRecords = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        ArgumentNullException.ThrowIfNull(report);
        cancellationToken.ThrowIfCancellationRequested();
        var fullDirectory = Path.GetFullPath(directory);
        Directory.CreateDirectory(fullDirectory);
        var result = new AnalysisOutputResult(
            fullDirectory,
            Path.Combine(fullDirectory, "analysis-report.json"),
            Path.Combine(fullDirectory, "events.json"),
            Path.Combine(fullDirectory, "events.csv"),
            Path.Combine(fullDirectory, "diagnostics.json"),
            Path.Combine(fullDirectory, "diagnostics.csv"),
            Path.Combine(fullDirectory, "manifest.json"),
            Path.Combine(fullDirectory, "heatmap.png"),
            sourceRecords is null ? null : Path.Combine(fullDirectory, "communication-readable.csv"),
            sourceRecords is null ? null : Path.Combine(fullDirectory, "communication-readable.jsonl"));

        var journalPath = Path.Combine(fullDirectory, JournalFileName);
        var previousManifestHash = File.Exists(result.ManifestJson)
            ? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(result.ManifestJson, cancellationToken)))
            : null;
        var targetFiles = new List<string>
        {
            "analysis-report.json", "events.json", "events.csv", "diagnostics.json", "diagnostics.csv", "heatmap.png", "manifest.json",
        };
        if (sourceRecords is not null)
            targetFiles.InsertRange(targetFiles.Count - 1, ["communication-readable.csv", "communication-readable.jsonl"]);
        await WriteJsonAsync(journalPath, new AnalysisRecoveryJournal(
            "1.0",
            DateTimeOffset.UtcNow,
            report.Manifest.SourceSha256,
            previousManifestHash,
            targetFiles), cancellationToken);

        await WriteJsonAsync(result.ReportJson, report, cancellationToken);
        await WriteJsonAsync(result.EventsJson, report.Events, cancellationToken);
        await WriteTextAsync(result.EventsCsv, EventsCsv(report.Events), cancellationToken);
        await WriteJsonAsync(result.DiagnosticsJson, report.Diagnostics, cancellationToken);
        await WriteTextAsync(result.DiagnosticsCsv, DiagnosticsCsv(report.Diagnostics), cancellationToken);
        await Nvt.Core.IO.AtomicOutput.WriteAsync(
            result.HeatmapPng,
            (stream, token) => DeterministicPng.WriteHeatmapAsync(
                stream,
                report.Hotspot,
                report.Manifest.HeatmapPixelWidth,
                report.Manifest.HeatmapPixelHeight,
                token),
            cancellationToken);
        if (sourceRecords is not null)
            await new ReadableCommunicationLogWriter().WriteAsync(fullDirectory, sourceRecords, cancellationToken);
        await WriteJsonAsync(result.ManifestJson, report.Manifest, cancellationToken);
        File.Delete(journalPath);
        return result;
    }

    private static Task WriteJsonAsync<T>(string path, T value, CancellationToken cancellationToken) =>
        Nvt.Core.IO.AtomicOutput.WriteAsync(
            path,
            (stream, token) => JsonSerializer.SerializeAsync(stream, value, _jsonOptions, token),
            cancellationToken);

    private static Task WriteTextAsync(string path, string value, CancellationToken cancellationToken) =>
        Nvt.Core.IO.AtomicOutput.WriteAsync(
            path,
            async (stream, token) =>
            {
                await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 64 * 1024, leaveOpen: true);
                await writer.WriteAsync(value.AsMemory(), token);
                await writer.FlushAsync(token);
            },
            cancellationToken);

    private static string EventsCsv(IEnumerable<AnalysisEvent> events)
    {
        var result = new StringBuilder("event_id,logical_index,source_record_id,physical_record_ids,captured_time,frame_time,timestamp_synthetic,host_state_eligible,global_palm,contact_id,contact_type,contact_status,x,y,invalid\n");
        foreach (var item in events)
        {
            var contacts = item.ReportedContacts.Count == 0 ? new AnalysisContact?[] { null } : item.ReportedContacts.Cast<AnalysisContact?>();
            foreach (var contact in contacts)
            {
                AppendRow(result,
                    item.Id,
                    item.LogicalIndex.ToString(CultureInfo.InvariantCulture),
                    item.SourceRecordId,
                    string.Join(';', item.PhysicalRecordIds),
                    item.CapturedTime.ToString("c", CultureInfo.InvariantCulture),
                    item.FrameTime.ToString("c", CultureInfo.InvariantCulture),
                    item.TimestampSynthetic.ToString(CultureInfo.InvariantCulture),
                    item.HostStateEligible.ToString(CultureInfo.InvariantCulture),
                    item.GlobalPalm.ToString(CultureInfo.InvariantCulture),
                    contact?.Id.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    contact?.Type.ToString() ?? string.Empty,
                    contact?.Status.ToString() ?? string.Empty,
                    contact?.X.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    contact?.Y.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
                    contact?.Invalid.ToString(CultureInfo.InvariantCulture) ?? string.Empty);
            }
        }
        return result.ToString();
    }

    private static string DiagnosticsCsv(IEnumerable<AnalysisDiagnostic> diagnostics)
    {
        var result = new StringBuilder("diagnostic_id,severity,code,message,source_record_id,line_number,byte_offset,event_ids,details_json\n");
        foreach (var item in diagnostics)
        {
            AppendRow(result,
                item.Id,
                item.Severity.ToString(),
                item.Code,
                item.Message,
                item.SourceRecordId,
                item.Location.LineNumber.ToString(CultureInfo.InvariantCulture),
                item.Location.ByteOffset.ToString(CultureInfo.InvariantCulture),
                string.Join(';', item.EventIds),
                JsonSerializer.Serialize(item.Details, _jsonOptions));
        }
        return result.ToString();
    }

    private static void AppendRow(StringBuilder result, params string[] values)
    {
        result.AppendJoin(',', values.Select(CsvQuoting.Quote));
        result.Append('\n');
    }
}

internal sealed record AnalysisRecoveryJournal(
    string SchemaVersion,
    DateTimeOffset StartedUtc,
    string SourceSha256,
    string? PreviousManifestSha256,
    IReadOnlyList<string> TargetFiles);
