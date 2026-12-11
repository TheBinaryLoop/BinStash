// Copyright (C) 2025-2026  Lukas Eßmann
//
//      This program is free software: you can redistribute it and/or modify
//      it under the terms of the GNU Affero General Public License as published
//      by the Free Software Foundation, either version 3 of the License, or
//      (at your option) any later version.
//
//      This program is distributed in the hope that it will be useful,
//      but WITHOUT ANY WARRANTY; without even the implied warranty of
//      MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
//      GNU Affero General Public License for more details.
//
//      You should have received a copy of the GNU Affero General Public License
//      along with this program.  If not, see <https://www.gnu.org/licenses/>.

using BinStash.Contracts.Release;
using BinStash.Core.Ingestion.Models;

namespace BinStash.Core.Ingestion.Execution;

/// <summary>
/// Refuses an ingestion whose release could not give back every input byte for byte. A release
/// that reports success but did not store the data is the worst outcome an upload can have, so
/// anything short of "every input is one opaque, fully bound artifact" stops the upload.
/// </summary>
public static class IngestionResultValidator
{
    private const int MaxListedPaths = 10;

    /// <summary>
    /// Run after planning and before anything is sent: every input must be planned as exactly one
    /// opaque artifact at its own path, with a storage work item that reads its bytes.
    /// </summary>
    public static void EnsureEveryInputIsStoredByteExact(IReadOnlyCollection<InputItem> inputs, IngestionResult result)
    {
        var duplicates = result.OutputArtifacts
            .GroupBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key)
            .ToList();

        if (duplicates.Count > 0)
            Fail("Several files map to the same release path (paths are compared case-insensitively)", duplicates);

        var notByteExact = result.OutputArtifacts
            .Where(x => x.Backing is not OpaqueBlobBacking)
            .Select(x => x.Path)
            .ToList();

        if (notByteExact.Count > 0)
            Fail("These files would not be stored byte for byte and could not be restored", notByteExact);

        var artifactPaths = result.OutputArtifacts
            .Select(x => x.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var dropped = inputs
            .Where(x => !artifactPaths.Contains(x.RelativePath))
            .Select(x => x.RelativePath)
            .ToList();

        if (dropped.Count > 0)
            Fail("These input files were not planned into the release", dropped);

        var inputPaths = inputs
            .Select(x => x.RelativePath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var unknown = result.OutputArtifacts
            .Where(x => !inputPaths.Contains(x.Path))
            .Select(x => x.Path)
            .ToList();

        if (unknown.Count > 0)
            Fail("These release files do not correspond to any input file", unknown);

        var opaqueWorkItems = result.StorageWorkItems
            .Where(x => x.Kind == StorageWorkItemKind.OpaqueFile)
            .Select(x => x.OutputArtifactPath)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var unread = result.OutputArtifacts
            .Where(x => !opaqueWorkItems.Contains(x.Path))
            .Select(x => x.Path)
            .ToList();

        if (unread.Count > 0)
            Fail("These release files have no content to upload", unread);
    }

    /// <summary>
    /// Run after the stored contents were hashed and bound: every artifact must name its content
    /// and the content must be as long as the input file was when it was discovered.
    /// </summary>
    public static void EnsureContentBound(IReadOnlyCollection<InputItem> inputs, IngestionResult result)
    {
        var inputLengths = inputs
            .GroupBy(x => x.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.First().Length, StringComparer.OrdinalIgnoreCase);

        var unbound = new List<string>();
        var changed = new List<string>();

        foreach (var artifact in result.OutputArtifacts)
        {
            if (artifact.Backing is not OpaqueBlobBacking { ContentHash: not null, Length: { } length })
            {
                unbound.Add(artifact.Path);
                continue;
            }

            if (inputLengths.TryGetValue(artifact.Path, out var expected) && expected != length)
                changed.Add($"{artifact.Path} ({expected} bytes when discovered, {length} bytes read)");
        }

        if (unbound.Count > 0)
            Fail("These release files have no stored content bound to them", unbound);

        if (changed.Count > 0)
            Fail("These files changed while they were being read", changed);
    }

    private static void Fail(string reason, IReadOnlyCollection<string> paths)
    {
        var listed = string.Join(", ", paths.Take(MaxListedPaths).Select(p => $"'{p}'"));
        var more = paths.Count > MaxListedPaths ? $" and {paths.Count - MaxListedPaths} more" : "";

        throw new IngestionIntegrityException(
            $"Release not published: {reason}: {listed}{more}. Nothing was published.");
    }
}

public sealed class IngestionIntegrityException(string message) : InvalidOperationException(message);
