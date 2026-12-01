using System.Collections;
using Nvt.Replay.Analysis;
using Nvt.Replay.Core;
using Nvt.Replay.Rendering;

namespace Nvt.Replay.Avalonia.ViewModels;

/// <summary>Specifies the direction for navigating visible review occurrences in timeline order.</summary>
public enum ReviewFindingDirection
{
    /// <summary>Navigates to the preceding review occurrence, wrapping to the last occurrence when needed.</summary>
    Previous = -1,
    /// <summary>Navigates to the following review occurrence, wrapping to the first occurrence when needed.</summary>
    Next = 1,
}

/// <summary>Describes the marker and human review state changes made by a workspace import.</summary>
/// <param name="MarkerCount">Number of markers in the workspace after the import.</param>
/// <param name="UnresolvedReviewGroupIds">Review group identifiers that could not be matched when importing saved state.</param>
/// <param name="MarkersChanged">Whether the imported markers differ from the previous markers.</param>
/// <param name="ReviewStateChanged">Whether the imported human review state differs from the previous state.</param>
public sealed record ReviewWorkspaceImportResult(
    int MarkerCount,
    IReadOnlyList<string> UnresolvedReviewGroupIds,
    bool MarkersChanged,
    bool ReviewStateChanged)
{
    /// <summary>Indicates whether the import changed markers or human review state.</summary>
    public bool Changed => MarkersChanged || ReviewStateChanged;
}

/// <summary>
/// Headless state for the Review rail and Inspector. It retains the canonical snapshots,
/// diagnostics, and source records by reference; UI controls only project this state.
/// CurrentPresentation represents decoded replay frames only. A UI that also inspects arbitrary
/// Raw Explorer or register-only source records must keep that visible presentation as a separate
/// projector branch and route copy actions to whichever presentation is currently visible.
/// </summary>
public sealed class ReviewInspectorWorkspace
{
    private readonly IReadOnlyList<ITouchReplaySnapshot> frames;
    private readonly IReadOnlyList<ReplayDiagnostic> baseDiagnostics;
    private readonly RegisterAnnotationProjection? _registerAnnotations;
    private readonly IReadOnlyDictionary<string, int> _logicalIndexBySourceId;
    private readonly List<ReplayMarker> _markers = [];
    private readonly IReadOnlyList<ReplayMarker> _markerView;
    private readonly TimeProvider _timeProvider;
    private readonly Func<string, bool> evidenceExists;
    // UI thread only; publish the complete projection before updating its revision or selection.
    private ReviewPresentationIndex _presentationIndex = ReviewPresentationIndex.Empty;
    private ReviewSession _reviewSession = null!;
    private ReviewSessionOptions _reviewOptions;
    private ReplayRenderMode _renderMode;

    /// <summary>Creates review and inspector state from replay snapshots, diagnostics, and optional annotations and markers.</summary>
    public ReviewInspectorWorkspace(
        IReadOnlyList<ITouchReplaySnapshot> frames,
        IReadOnlyList<ReplayDiagnostic> diagnostics,
        RegisterAnnotationProjection? registerAnnotations = null,
        IEnumerable<ReplayMarker>? markers = null,
        ReplayRenderMode renderMode = ReplayRenderMode.HostState,
        TimeProvider? timeProvider = null,
        ReviewSessionOptions? reviewOptions = null,
        Func<string, bool>? evidenceExists = null)
    {
        this.frames = frames ?? throw new ArgumentNullException(nameof(frames));
        baseDiagnostics = diagnostics ?? throw new ArgumentNullException(nameof(diagnostics));
        this._registerAnnotations = registerAnnotations;
        this._renderMode = renderMode;
        this._timeProvider = timeProvider ?? TimeProvider.System;
        this._reviewOptions = reviewOptions ?? ReviewSessionOptions.Default;
        this.evidenceExists = evidenceExists ?? File.Exists;
        if (markers is not null) this._markers.AddRange(MaterializeMarkers(markers, nameof(markers), frames.Count));
        _markerView = this._markers.AsReadOnly();
        _logicalIndexBySourceId = BuildLogicalIndex();
        CurrentLogicalIndex = frames.Count == 0 ? -1 : 0;
        RebuildReviewSession();
        RefreshPresentation();
    }

    /// <summary>Gets the replay snapshots supplied to this workspace.</summary>
    public IReadOnlyList<ITouchReplaySnapshot> Frames => frames;

    /// <summary>Gets the original diagnostics supplied to this workspace, excluding generated marker diagnostics.</summary>
    public IReadOnlyList<ReplayDiagnostic> BaseDiagnostics => baseDiagnostics;

    /// <summary>Gets a read-only view of the workspace's current replay markers.</summary>
    public IReadOnlyList<ReplayMarker> Markers => _markerView;

    /// <summary>Gets the current review session containing original and marker diagnostics with human review state.</summary>
    public ReviewSession ReviewSession => _reviewSession;

    /// <summary>Gets the options used by the current review session.</summary>
    public ReviewSessionOptions ReviewOptions => _reviewSession.Options;

    /// <summary>Gets the revision incremented whenever the workspace replaces its review session.</summary>
    public long ReviewSessionRevision { get; private set; }

    /// <summary>
    /// Changes whenever diagnostics, markers, or exported human-review state changes.
    /// Filtering and selection do not affect report content and therefore leave this revision unchanged.
    /// </summary>
    public long ReportRevision { get; private set; }

    internal long NavigationIndexRevision { get; private set; }

    /// <summary>Gets the review queue filter used to select visible finding groups.</summary>
    public ReviewQueueFilter Filter { get; private set; }

    /// <summary>Gets the visible review groups in the session's urgency order.</summary>
    public IReadOnlyList<ReviewEventGroup> VisibleGroups => _presentationIndex.VisibleGroups;

    /// <summary>Gets the selected replay snapshot's logical index, or -1 when the workspace has no frames.</summary>
    public int CurrentLogicalIndex { get; private set; }

    /// <summary>Gets the selected replay snapshot, or null when no frame is selected.</summary>
    public ITouchReplaySnapshot? CurrentSnapshot =>
        CurrentLogicalIndex >= 0 ? frames[CurrentLogicalIndex] : null;

    /// <summary>Gets the selected replay snapshot's primary source record, or null when no frame is selected.</summary>
    public SourceRecord? CurrentSource => CurrentSnapshot?.PrimarySource;

    /// <summary>Gets the inspector presentation for the selected replay snapshot and current render mode.</summary>
    public InspectorFramePresentation? CurrentPresentation { get; private set; }

    /// <summary>Gets the selected contact identifier, or null when no contact is selected.</summary>
    public byte? SelectedContactId { get; private set; }

    /// <summary>Gets the selected contact row from the current inspector presentation, or null when unavailable.</summary>
    public InspectorContactRow? SelectedContact => SelectedContactId is { } id
        ? CurrentPresentation?.Contacts.FirstOrDefault(contact => contact.Id == id)
        : null;

    /// <summary>Gets the selected review group identifier, or null when no finding is selected.</summary>
    public string? SelectedFindingGroupId { get; private set; }

    /// <summary>Gets the selected review occurrence identifier, or null when no occurrence is selected.</summary>
    public string? SelectedOccurrenceId { get; private set; }

    /// <summary>Gets the selected review group when it is visible under the current filter.</summary>
    public ReviewEventGroup? SelectedFinding => SelectedFindingGroupId is { } id &&
        _presentationIndex.VisibleGroupsById.TryGetValue(id, out var group)
            ? group
            : null;

    /// <summary>Gets the selected occurrence within the visible selected review group, or null when unavailable.</summary>
    public ReviewOccurrence? SelectedOccurrence => SelectedFinding?.Occurrences
        .FirstOrDefault(occurrence => occurrence.Id.Equals(SelectedOccurrenceId, StringComparison.Ordinal));

    /// <summary>Gets the selected replay marker identifier, or null when no marker is selected.</summary>
    public string? SelectedMarkerId { get; private set; }

    /// <summary>Gets the selected marker from the workspace's marker list, or null when unavailable.</summary>
    public ReplayMarker? SelectedMarker => SelectedMarkerId is { } id
        ? _markers.FirstOrDefault(marker => marker.Id.Equals(id, StringComparison.Ordinal))
        : null;

    /// <summary>Selects a replay snapshot by logical index and rebuilds its inspector presentation.</summary>
    public InspectorFramePresentation SelectFrame(int logicalIndex)
    {
        if ((uint)logicalIndex >= (uint)frames.Count)
            throw new ArgumentOutOfRangeException(nameof(logicalIndex));
        CurrentLogicalIndex = logicalIndex;
        RefreshPresentation();
        return CurrentPresentation!;
    }

    /// <summary>Changes the replay render mode and refreshes the selected frame's inspector presentation.</summary>
    public void SetRenderMode(ReplayRenderMode value)
    {
        if (_renderMode == value) return;
        _renderMode = value;
        RefreshPresentation();
    }

    /// <summary>Updates the review session options and reports whether either stored option value changed.</summary>
    public bool SetReviewOptions(ReviewSessionOptions value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (_reviewOptions == value && _reviewSession.Options == value) return false;
        _reviewOptions = value;
        _reviewSession.Options = value;
        return true;
    }

    /// <summary>Selects a contact present in the current inspector presentation, clearing the selection if absent.</summary>
    public bool SelectContact(byte contactId)
    {
        if (CurrentPresentation?.Contacts.Any(contact => contact.Id == contactId) != true)
        {
            SelectedContactId = null;
            return false;
        }
        SelectedContactId = contactId;
        return true;
    }

    /// <summary>Clears the selected contact identifier.</summary>
    public void ClearContactSelection() => SelectedContactId = null;

    /// <summary>Changes the review queue filter and rebuilds the visible finding groups.</summary>
    public void SetFilter(ReviewQueueFilter value)
    {
        if (Filter == value) return;
        Filter = value;
        RefreshVisibleGroups();
    }

    /// <summary>Selects an occurrence in a visible review group and its replay frame, when available.</summary>
    public ReviewOccurrence SelectFinding(string groupId, int occurrenceIndex = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        if (!_presentationIndex.VisibleGroupsById.TryGetValue(groupId, out var group))
            throw new KeyNotFoundException($"Review group '{groupId}' is not visible under filter {Filter}.");
        if ((uint)occurrenceIndex >= (uint)group.Occurrences.Count)
            throw new ArgumentOutOfRangeException(nameof(occurrenceIndex));
        return ApplyOccurrence(group, group.Occurrences[occurrenceIndex]);
    }

    /// <summary>Selects an occurrence in the current review group and its replay frame, when available.</summary>
    public ReviewOccurrence SelectOccurrence(int occurrenceIndex)
    {
        var group = SelectedFinding ?? throw new InvalidOperationException("Select a review group first.");
        if ((uint)occurrenceIndex >= (uint)group.Occurrences.Count)
            throw new ArgumentOutOfRangeException(nameof(occurrenceIndex));
        return ApplyOccurrence(group, group.Occurrences[occurrenceIndex]);
    }

    /// <summary>Navigates visible occurrences in timeline order, wrapping at either end.</summary>
    public ReviewOccurrence? NavigateFinding(ReviewFindingDirection direction)
    {
        var candidates = _presentationIndex.NavigableOccurrences;
        if (candidates.Length == 0) return null;

        var selectedIndex = SelectedOccurrenceId is { } occurrenceId &&
            _presentationIndex.NavigablePositionByOccurrenceId.TryGetValue(occurrenceId, out var position)
                ? position
                : -1;
        int targetIndex;
        if (selectedIndex >= 0)
        {
            targetIndex = direction == ReviewFindingDirection.Next
                ? (selectedIndex + 1) % candidates.Length
                : (selectedIndex + candidates.Length - 1) % candidates.Length;
        }
        else if (direction == ReviewFindingDirection.Next)
        {
            targetIndex = _presentationIndex.FirstOccurrenceAfter(CurrentLogicalIndex);
            if (targetIndex == candidates.Length) targetIndex = 0;
        }
        else
        {
            targetIndex = _presentationIndex.FirstOccurrenceAtOrAfter(CurrentLogicalIndex) - 1;
            if (targetIndex < 0) targetIndex = candidates.Length - 1;
        }

        var target = candidates[targetIndex];
        return ApplyOccurrence(target.Group, target.Occurrence);
    }

    /// <summary>Clears the selected review group, occurrence, and marker identifiers.</summary>
    public void ClearFindingSelection()
    {
        SelectedFindingGroupId = null;
        SelectedOccurrenceId = null;
        SelectedMarkerId = null;
    }

    /// <summary>Acknowledges a review group and refreshes the visible finding groups.</summary>
    public ReviewEventGroup AcknowledgeFinding(string groupId) =>
        MutateFinding(groupId, _reviewSession.Acknowledge);

    /// <summary>Sets a review group's human disposition and refreshes the visible finding groups.</summary>
    public ReviewEventGroup SetFindingDisposition(string groupId, ReviewDisposition disposition) =>
        MutateFinding(groupId, id => _reviewSession.SetDisposition(id, disposition));

    /// <summary>Resolves an acknowledged review group when its captured alarm state permits resolution.</summary>
    public ReviewEventGroup ResolveFinding(string groupId) =>
        MutateFinding(groupId, _reviewSession.Resolve);

    /// <summary>Creates and selects a uniquely named marker at the currently selected replay frame.</summary>
    public ReplayMarker AddMarker(string? label = null)
    {
        if (CurrentLogicalIndex < 0)
            throw new InvalidOperationException("A marker requires a selected replay frame.");
        var normalizedLabel = string.IsNullOrWhiteSpace(label) ? NextMarkerLabel() : label.Trim();
        EnsureUniqueMarkerLabel(normalizedLabel, exceptMarkerId: null);
        string id;
        do
        {
            id = $"marker-{Guid.NewGuid():N}";
        }
        while (_markers.Any(marker => marker.Id.Equals(id, StringComparison.Ordinal)));

        var marker = new ReplayMarker(
            id,
            normalizedLabel,
            CurrentLogicalIndex,
            CurrentLogicalIndex,
            _timeProvider.GetUtcNow());
        _markers.Add(marker);
        RebuildReviewSession($"ANNOTATION_MARKER:{marker.Id}");
        SelectedMarkerId = marker.Id;
        return marker;
    }

    /// <summary>Assigns a trimmed, unique label to an existing marker and selects that marker.</summary>
    public ReplayMarker RenameMarker(string markerId, string label)
    {
        var (marker, index) = FindMarker(markerId);
        var normalized = label?.Trim() ?? string.Empty;
        if (normalized.Length == 0) throw new ArgumentException("Marker name cannot be empty.", nameof(label));
        EnsureUniqueMarkerLabel(normalized, marker.Id);
        if (marker.Label.Equals(normalized, StringComparison.Ordinal))
        {
            SelectMarker(marker.Id);
            return marker;
        }
        var renamed = marker with { Label = normalized };
        _markers[index] = renamed;
        RebuildReviewSession($"ANNOTATION_MARKER:{renamed.Id}");
        SelectedMarkerId = renamed.Id;
        return renamed;
    }

    /// <summary>Replaces a marker's QA case identifiers with trimmed, nonempty, case-insensitively distinct values.</summary>
    public ReplayMarker SetMarkerQaCaseIds(string markerId, IEnumerable<string> qaCaseIds)
    {
        ArgumentNullException.ThrowIfNull(qaCaseIds);
        var normalized = qaCaseIds
            .Select(value => value?.Trim() ?? string.Empty)
            .Where(value => value.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return UpdateMarker(markerId, marker => marker with { QaCaseIds = normalized });
    }

    /// <summary>Appends a validated evidence reference with a workspace-unique identifier to an existing marker.</summary>
    public ReplayMarker AddMarkerEvidence(string markerId, ReplayEvidenceReference evidence)
    {
        ArgumentNullException.ThrowIfNull(evidence);
        ValidateEvidence(evidence, nameof(evidence));
        if (_markers.SelectMany(marker => marker.Evidence ?? []).Any(item =>
                item.Id.Equals(evidence.Id, StringComparison.Ordinal)))
        {
            throw new ArgumentException($"Duplicate evidence ID '{evidence.Id}'.", nameof(evidence));
        }
        return UpdateMarker(markerId, marker => marker with
        {
            Evidence = (marker.Evidence ?? []).Append(evidence).ToArray(),
        });
    }

    /// <summary>Removes a marker by identifier and rebuilds the review session, returning whether it existed.</summary>
    public bool RemoveMarker(string markerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(markerId);
        var index = _markers.FindIndex(marker => marker.Id.Equals(markerId, StringComparison.Ordinal));
        if (index < 0) return false;
        _markers.RemoveAt(index);
        if (SelectedMarkerId?.Equals(markerId, StringComparison.Ordinal) == true ||
            SelectedFindingGroupId?.Equals($"ANNOTATION_MARKER:{markerId}", StringComparison.Ordinal) == true)
        {
            ClearFindingSelection();
        }
        RebuildReviewSession();
        return true;
    }

    /// <summary>Removes all replay markers, refreshes affected review state, and returns the number removed.</summary>
    public int ClearMarkers()
    {
        var count = _markers.Count;
        if (count == 0) return 0;
        _markers.Clear();
        if (SelectedFinding?.Category == ReviewEventCategory.Annotation || SelectedMarkerId is not null)
            ClearFindingSelection();
        RebuildReviewSession();
        return count;
    }

    /// <summary>Replaces workspace markers and imports human review state, reporting changes and unmatched group identifiers.</summary>
    public ReviewWorkspaceImportResult ReplaceMarkersAndImportState(
        IEnumerable<ReplayMarker> replacementMarkers,
        IEnumerable<ReviewStateSnapshot> reviewStates)
    {
        var replacement = MaterializeMarkers(replacementMarkers, nameof(replacementMarkers), frames.Count);
        ArgumentNullException.ThrowIfNull(reviewStates);
        var importedState = reviewStates.ToArray();
        if (importedState.Any(state => state is null))
            throw new ArgumentException("Review state collections cannot contain null entries.", nameof(reviewStates));
        var priorState = _reviewSession.ExportState();
        var markersChanged = !MarkerSequencesEqual(_markers, replacement);
        var replacementSession = CreateReviewSession(replacement);
        var unresolved = replacementSession.ImportState(importedState);
        var replacementState = replacementSession.ExportState();
        var reviewStateChanged = !StateSequencesEqual(priorState, replacementState);
        if (!markersChanged && !reviewStateChanged)
            return new ReviewWorkspaceImportResult(_markers.Count, unresolved, false, false);

        var priorGroupId = SelectedFindingGroupId;
        var priorOccurrenceId = SelectedOccurrenceId;
        var priorMarkerId = SelectedMarkerId;
        if (markersChanged)
        {
            _markers.Clear();
            _markers.AddRange(replacement);
        }
        _reviewSession = replacementSession;
        ReviewSessionRevision++;
        ReportRevision++;
        RefreshVisibleGroups();
        RestoreSelection(priorGroupId, priorOccurrenceId, priorMarkerId);
        return new ReviewWorkspaceImportResult(_markers.Count, unresolved, markersChanged, reviewStateChanged);
    }

    /// <summary>Selects an existing marker and its review occurrence when visible.</summary>
    public bool SelectMarker(string markerId)
    {
        if (!_markers.Any(marker => marker.Id.Equals(markerId, StringComparison.Ordinal))) return false;
        SelectedMarkerId = markerId;
        var group = _presentationIndex.VisibleGroups.FirstOrDefault(item =>
            item.Id.Equals($"ANNOTATION_MARKER:{markerId}", StringComparison.Ordinal));
        if (group is null)
        {
            SelectedFindingGroupId = null;
            SelectedOccurrenceId = null;
            return true;
        }
        ApplyOccurrence(group, group.Occurrences[0]);
        return true;
    }

    /// <summary>Builds copyable text for the current inspector presentation, or an empty string when unavailable.</summary>
    public string BuildCopyPayload() => CurrentPresentation is { } presentation
        ? InspectorPresentationBuilder.BuildCopyText(presentation)
        : string.Empty;

    private ReviewOccurrence ApplyOccurrence(ReviewEventGroup group, ReviewOccurrence occurrence)
    {
        SelectedFindingGroupId = group.Id;
        SelectedOccurrenceId = occurrence.Id;
        SelectedMarkerId = occurrence.Diagnostic.Details?.GetValueOrDefault("marker_id");
        if (occurrence.LogicalIndex is { } logicalIndex) SelectFrame(logicalIndex);
        return occurrence;
    }

    private ReviewEventGroup MutateFinding(
        string groupId,
        Func<string, ReviewEventGroup> mutation)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);
        var previous = _reviewSession.Find(groupId);
        var updated = mutation(groupId);
        if (previous.WorkflowState != updated.WorkflowState || previous.Disposition != updated.Disposition)
            ReportRevision++;
        RefreshVisibleGroups();
        return _presentationIndex.VisibleGroups.FirstOrDefault(group => group.Id.Equals(groupId, StringComparison.Ordinal)) ?? updated;
    }

    private (ReplayMarker Marker, int Index) FindMarker(string markerId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(markerId);
        var index = _markers.FindIndex(marker => marker.Id.Equals(markerId, StringComparison.Ordinal));
        return index >= 0
            ? (_markers[index], index)
            : throw new KeyNotFoundException($"Marker '{markerId}' was not found.");
    }

    private ReplayMarker UpdateMarker(string markerId, Func<ReplayMarker, ReplayMarker> update)
    {
        var (marker, index) = FindMarker(markerId);
        var updated = update(marker);
        if (!updated.Id.Equals(marker.Id, StringComparison.Ordinal))
            throw new InvalidOperationException("Marker updates must preserve the stable marker ID.");
        if (MarkerEquals(marker, updated))
        {
            SelectMarker(marker.Id);
            return marker;
        }
        _markers[index] = updated;
        RebuildReviewSession($"ANNOTATION_MARKER:{updated.Id}");
        SelectedMarkerId = updated.Id;
        return updated;
    }

    private void EnsureUniqueMarkerLabel(string label, string? exceptMarkerId)
    {
        if (_markers.Any(marker =>
            !marker.Id.Equals(exceptMarkerId, StringComparison.Ordinal) &&
            marker.Label.Equals(label, StringComparison.OrdinalIgnoreCase)))
        {
            throw new ArgumentException($"Marker name already exists: {label}", nameof(label));
        }
    }

    private string NextMarkerLabel()
    {
        var number = 1;
        while (_markers.Any(marker => marker.Label.Equals($"Marker {number}", StringComparison.OrdinalIgnoreCase)))
            number++;
        return $"Marker {number}";
    }

    private void RefreshPresentation()
    {
        if (CurrentSnapshot is not { } snapshot)
        {
            CurrentPresentation = null;
            SelectedContactId = null;
            return;
        }
        var source = snapshot.PrimarySource;
        CurrentPresentation = InspectorPresentationBuilder.Build(
            source,
            snapshot.DecodedFrame,
            snapshot,
            frames.Count,
            _renderMode,
            _registerAnnotations?.Find(source.StableId));
        if (SelectedContactId is { } id &&
            CurrentPresentation.Contacts.All(contact => contact.Id != id))
        {
            SelectedContactId = null;
        }
    }

    private IReadOnlyList<string> RebuildReviewSession(
        string? preferredGroupId = null)
    {
        var priorState = _reviewSession?.ExportState() ?? [];
        if (_reviewSession is not null) _reviewOptions = _reviewSession.Options;
        var priorGroupId = preferredGroupId ?? SelectedFindingGroupId;
        var priorOccurrenceId = SelectedOccurrenceId;
        var priorMarkerId = SelectedMarkerId;
        _reviewSession = CreateReviewSession(_markers);
        _reviewSession.ImportState(priorState);
        ReviewSessionRevision++;
        ReportRevision++;
        RefreshVisibleGroups();
        RestoreSelection(priorGroupId, priorOccurrenceId, priorMarkerId);
        return [];
    }

    private ReviewSession CreateReviewSession(IReadOnlyList<ReplayMarker> sourceMarkers)
    {
        var markerDiagnostics = sourceMarkers.Select(MarkerDiagnostic).ToArray();
        return new ReviewSession(
            new CompositeReadOnlyList<ReplayDiagnostic>(baseDiagnostics, markerDiagnostics),
            _logicalIndexBySourceId,
            _reviewOptions);
    }

    private void RestoreSelection(string? groupId, string? occurrenceId, string? markerId)
    {
        SelectedFindingGroupId = null;
        SelectedOccurrenceId = null;
        SelectedMarkerId = markerId is not null &&
            _markers.Any(marker => marker.Id.Equals(markerId, StringComparison.Ordinal))
                ? markerId
                : null;
        if (groupId is null || !_presentationIndex.VisibleGroupsById.TryGetValue(groupId, out var group)) return;
        var occurrence = group.Occurrences.FirstOrDefault(item => item.Id.Equals(occurrenceId, StringComparison.Ordinal))
            ?? group.Occurrences[0];
        SelectedFindingGroupId = group.Id;
        SelectedOccurrenceId = occurrence.Id;
        SelectedMarkerId = occurrence.Diagnostic.Details?.GetValueOrDefault("marker_id");
    }

    private Dictionary<string, int> BuildLogicalIndex()
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        for (var logicalIndex = 0; logicalIndex < frames.Count; logicalIndex++)
        {
            var snapshot = frames[logicalIndex];
            foreach (var source in snapshot.PhysicalRecords) result[source.StableId] = logicalIndex;
            result[snapshot.PrimarySource.StableId] = logicalIndex;
        }
        return result;
    }

    private ReplayDiagnostic MarkerDiagnostic(ReplayMarker marker)
    {
        var source = frames.Count == 0
            ? null
            : frames[Math.Clamp(marker.StartLogicalIndex, 0, frames.Count - 1)].PrimarySource;
        var evidence = marker.Evidence ?? [];
        return new ReplayDiagnostic(
            DiagnosticSeverity.Info,
            "ANNOTATION_MARKER",
            marker.IsRange
                ? $"{marker.Label} · frames {marker.StartLogicalIndex + 1}-{marker.EndLogicalIndex + 1}"
                : $"{marker.Label} · frame {marker.StartLogicalIndex + 1}",
            source?.StableId ?? baseDiagnostics.FirstOrDefault()?.SourceRecordId ?? "sidecar",
            source?.Location ?? baseDiagnostics.FirstOrDefault()?.Location ?? new SourceLocation(0, 0),
            new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["marker_id"] = marker.Id,
                ["qa_case_ids"] = string.Join(", ", marker.QaCaseIds ?? []),
                ["evidence"] = evidence.Count == 0
                    ? "-"
                    : string.Join("; ", evidence.Select(item =>
                        $"{item.Kind}:{item.Label ?? Path.GetFileName(item.Path)}:{(evidenceExists(item.Path) ? "available" : "missing")}")),
            });
    }

    private static ReplayMarker[] MaterializeMarkers(
        IEnumerable<ReplayMarker> source,
        string parameterName,
        int frameCount)
    {
        ArgumentNullException.ThrowIfNull(source, parameterName);
        var result = source.ToArray();
        if (result.Any(marker => marker is null))
            throw new ArgumentException("Marker collections cannot contain null entries.", parameterName);
        foreach (var marker in result)
        {
            if (string.IsNullOrWhiteSpace(marker.Id))
                throw new ArgumentException("Marker IDs cannot be empty.", parameterName);
            if (string.IsNullOrWhiteSpace(marker.Label))
                throw new ArgumentException($"Marker '{marker.Id}' has an empty label.", parameterName);
            if (marker.StartLogicalIndex != marker.EndLogicalIndex)
                throw new ArgumentException($"Marker '{marker.Id}' is a range; only single-frame markers are supported.", parameterName);
            if ((uint)marker.StartLogicalIndex >= (uint)frameCount)
                throw new ArgumentException($"Marker '{marker.Id}' points outside the replay frame range.", parameterName);
            ValidateQaCaseIds(marker, parameterName);
            foreach (var evidence in marker.Evidence ?? [])
            {
                if (evidence is null)
                    throw new ArgumentException($"Marker '{marker.Id}' contains null evidence.", parameterName);
                ValidateEvidence(evidence, parameterName);
            }
        }
        var duplicateMarkerId = result
            .GroupBy(marker => marker.Id, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1)?.Key;
        if (duplicateMarkerId is not null)
            throw new ArgumentException($"Duplicate marker ID '{duplicateMarkerId}'.", parameterName);
        var duplicateMarkerLabel = result
            .GroupBy(marker => marker.Label.Trim(), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1)?.Key;
        if (duplicateMarkerLabel is not null)
            throw new ArgumentException($"Duplicate marker label '{duplicateMarkerLabel}'.", parameterName);
        var duplicateEvidenceId = result
            .SelectMany(marker => marker.Evidence ?? [])
            .GroupBy(evidence => evidence.Id, StringComparer.Ordinal)
            .FirstOrDefault(group => group.Count() > 1)?.Key;
        if (duplicateEvidenceId is not null)
            throw new ArgumentException($"Duplicate evidence ID '{duplicateEvidenceId}'.", parameterName);
        return result;
    }

    private static void ValidateQaCaseIds(ReplayMarker marker, string parameterName)
    {
        var values = marker.QaCaseIds ?? [];
        if (values.Any(string.IsNullOrWhiteSpace))
            throw new ArgumentException($"Marker '{marker.Id}' contains an empty QA case ID.", parameterName);
        var duplicate = values
            .GroupBy(value => value.Trim(), StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault(group => group.Count() > 1)?.Key;
        if (duplicate is not null)
            throw new ArgumentException($"Marker '{marker.Id}' contains duplicate QA case ID '{duplicate}'.", parameterName);
    }

    private static void ValidateEvidence(ReplayEvidenceReference evidence, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(evidence.Id))
            throw new ArgumentException("Evidence IDs cannot be empty.", parameterName);
        if (string.IsNullOrWhiteSpace(evidence.Path))
            throw new ArgumentException($"Evidence '{evidence.Id}' has an empty path.", parameterName);
        if (evidence.Label is not null && string.IsNullOrWhiteSpace(evidence.Label))
            throw new ArgumentException($"Evidence '{evidence.Id}' has an empty label.", parameterName);
        if (evidence.Sha256 is not null &&
            (evidence.Sha256.Length != 64 || evidence.Sha256.Any(value => !Uri.IsHexDigit(value))))
        {
            throw new ArgumentException($"Evidence '{evidence.Id}' has an invalid SHA-256 value.", parameterName);
        }
    }

    private static bool MarkerSequencesEqual(List<ReplayMarker> left, ReplayMarker[] right) =>
        left.Count == right.Length && left.Zip(right).All(pair => MarkerEquals(pair.First, pair.Second));

    private static bool MarkerEquals(ReplayMarker left, ReplayMarker right) =>
        left.Id.Equals(right.Id, StringComparison.Ordinal) &&
        left.Label.Equals(right.Label, StringComparison.Ordinal) &&
        left.StartLogicalIndex == right.StartLogicalIndex &&
        left.EndLogicalIndex == right.EndLogicalIndex &&
        left.CreatedAt == right.CreatedAt &&
        string.Equals(left.Note, right.Note, StringComparison.Ordinal) &&
        (left.QaCaseIds ?? []).SequenceEqual(right.QaCaseIds ?? [], StringComparer.Ordinal) &&
        (left.Evidence ?? []).SequenceEqual(right.Evidence ?? []);

    private static bool StateSequencesEqual(
        IReadOnlyList<ReviewStateSnapshot> left,
        IReadOnlyList<ReviewStateSnapshot> right) => left.SequenceEqual(right);

    private void RefreshVisibleGroups()
    {
        var visibleGroups = _reviewSession.Filter(Filter)
            .Where(group =>
                group.Severity >= DiagnosticSeverity.Warning ||
                group.IsAsil ||
                group.Category is ReviewEventCategory.QaResult or ReviewEventCategory.Annotation)
            .ToArray();
        var visibleGroupsById = visibleGroups.ToDictionary(group => group.Id, StringComparer.Ordinal);
        var navigableOccurrences = visibleGroups
            .SelectMany(group => group.Occurrences.Select((occurrence, index) =>
                new NavigableOccurrence(group, occurrence, index)))
            .Where(item => item.Occurrence.LogicalIndex is not null)
            .OrderBy(item => item.Occurrence.LogicalIndex)
            .ThenBy(item => item.Group.Id, StringComparer.Ordinal)
            .ThenBy(item => item.OccurrenceIndex)
            .ToArray();
        var navigablePositionByOccurrenceId = navigableOccurrences
            .Select((item, index) => (item.Occurrence.Id, Index: index))
            .ToDictionary(item => item.Id, item => item.Index, StringComparer.Ordinal);
        _presentationIndex = new ReviewPresentationIndex(
            visibleGroups, visibleGroupsById, navigableOccurrences, navigablePositionByOccurrenceId);
        NavigationIndexRevision++;
        if (SelectedFindingGroupId is not { } id ||
            _presentationIndex.VisibleGroupsById.ContainsKey(id)) return;
        ClearFindingSelection();
    }

    private sealed class CompositeReadOnlyList<T>(IReadOnlyList<T> first, IReadOnlyList<T> second)
        : IReadOnlyList<T>
    {
        public int Count => first.Count + second.Count;

        public T this[int index] => index < first.Count ? first[index] : second[index - first.Count];

        public IEnumerator<T> GetEnumerator()
        {
            foreach (var item in first) yield return item;
            foreach (var item in second) yield return item;
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
