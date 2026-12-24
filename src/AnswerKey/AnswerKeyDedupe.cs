using System.Runtime.CompilerServices;
using Zipper.Config;

namespace Zipper.AnswerKey;

internal static class AnswerKeyDedupe
{
    private static readonly ConditionalWeakTable<OutputConfig, GroupCache> Groups = new();

    internal static string GroupId(FileGenerationRequest request, long recordNumber)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.Metadata.AnswerKey || request.Metadata.Seed is null)
        {
            return string.Empty;
        }

        var cache = Groups.GetValue(request.Output, static _ => new GroupCache());
        lock (cache)
        {
            if (!ReferenceEquals(cache.Metadata, request.Metadata))
            {
                cache.Ids = BuildGroups(request);
                cache.Metadata = request.Metadata;
            }

            return cache.Ids.GetValueOrDefault(recordNumber, string.Empty);
        }
    }

    private static Dictionary<long, string> BuildGroups(FileGenerationRequest request)
    {
        var groups = new Dictionary<long, string>();
        foreach (var record in AnswerKeyPlanner.ForRequest(request).Records)
        {
            if (record.OriginalRecordNumber is { } original)
            {
                string id = AnswerKeyPlanner.FormatDocumentId(original);
                groups[original] = id;
                groups[record.RecordNumber] = id;
            }
        }

        return groups;
    }

    private sealed class GroupCache
    {
        public MetadataConfig? Metadata { get; set; }
        public Dictionary<long, string> Ids { get; set; } = [];
    }
}
