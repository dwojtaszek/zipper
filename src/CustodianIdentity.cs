namespace Zipper;

/// <summary>
/// Realized Custodian numbers shared by Chaos targeting and Production DAT emission.
/// </summary>
internal static class CustodianIdentity
{
    internal static bool TryGetClusterNumber(string? chaosCluster, out int number) =>
        ChaosSampler.TryGetCustodianCluster(chaosCluster, out number);

    internal static void EnsureSeededForCluster(FileGenerationRequest request)
    {
        if (!request.Metadata.Seed.HasValue)
        {
            request.Metadata = request.Metadata with { Seed = Random.Shared.Next() };
        }
    }

    internal static int NumberFor(FileGenerationRequest request, long workItemIndex)
    {
        if (request.Production.ProductionSet)
        {
            int seed = request.Metadata.Seed ?? 0;
#pragma warning disable S2245
            var random = new Random(unchecked((int)(seed + workItemIndex)));
#pragma warning restore S2245
            return random.Next(1, Math.Max(2, request.Metadata.CustodianCountOverride ?? 10) + 1);
        }

        int folders = Math.Max(1, request.Output.Folders);
        return Distributions.GetFolderNumber(
            workItemIndex,
            request.Output.FileCount,
            folders,
            request.LoadFile.Distribution);
    }
}
