using System.Text;
using Zipper.LoadFiles;

namespace Zipper.OverlaySequences;

/// <summary>
/// Publishes Overlay Sequence Concordance DAT files through the load-file seam
/// (composer → DatSerializer → LoadFileEmitter) plus expected-end-states.json.
/// Stages into a sibling directory and renames into place so a failure never leaves
/// a partial destination (REQ-289).
/// </summary>
internal static class OverlaySequencePublisher
{
    internal static async Task<string> PublishAsync(OverlaySequenceRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        cancellationToken.ThrowIfCancellationRequested();

        var plan = OverlaySequencePlanner.Create(request.Seed);
        var parent = request.OutputDirectory.Parent
            ?? throw new ArgumentException($"Output directory '{request.OutputDirectory.FullName}' has no parent directory.");
        Directory.CreateDirectory(parent.FullName);

        var staging = Path.Combine(parent.FullName, $"ovs-staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            var serializer = new DatSerializer();
            var encoding = Encoding.UTF8;
            const string eol = "\r\n";

            foreach (var step in plan.Steps)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WriteDatAsync(staging, step.FileName, plan.HeaderColumns, step.Rows, serializer, encoding, eol, cancellationToken).ConfigureAwait(false);
            }

            foreach (var probe in plan.ErrorProbes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                await WriteDatAsync(staging, probe.FileName, plan.HeaderColumns, probe.Rows, serializer, encoding, eol, cancellationToken).ConfigureAwait(false);
            }

            var jsonPath = Path.Combine(staging, OverlaySequenceJson.FileName);
            await using (var json = new FileStream(jsonPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                OverlaySequenceJson.Write(json, plan);
            }

            Directory.Move(staging, request.OutputDirectory.FullName);
            return request.OutputDirectory.FullName;
        }
        catch
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }

            throw;
        }
    }

    private static async Task WriteDatAsync(
        string directory,
        string fileName,
        IReadOnlyList<string> headerColumns,
        IReadOnlyList<OverlaySequenceRow> rows,
        ILoadFileSerializer serializer,
        Encoding encoding,
        string eol,
        CancellationToken cancellationToken)
    {
        var path = Path.Combine(directory, fileName);
        await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.Asynchronous);
        var composer = new OverlaySequenceComposer(headerColumns, rows);
        await LoadFileEmitter.EmitAsync(
            stream,
            serializer,
            composer.HeaderColumns,
            composer.Compose(),
            encoding,
            eol,
            chaosEngine: null,
            cancellationToken).ConfigureAwait(false);
    }
}
