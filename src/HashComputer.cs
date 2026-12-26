using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Zipper.Config;

namespace Zipper;

/// <summary>
/// Shared hash computation used by <see cref="ProductionSetOrchestrator"/> via <see cref="IHashComputer"/>
/// and by <see cref="ParallelFileGenerator"/> via the span-based <see cref="ComputeHashes(ReadOnlySpan{byte}, HashConfig, FileWorkItem, FileGenerationRequest)"/> entry.
/// </summary>
internal class HashComputer : IHashComputer
{
    private static readonly ConditionalWeakTable<byte[], ConcurrentDictionary<int, IReadOnlyDictionary<HashAlgorithm, string>>> StaticActualHashCache = new();

    /// <summary>
    /// Computes or retrieves cached real hashes for an immutable static payload byte array.
    /// </summary>
    internal static IReadOnlyDictionary<HashAlgorithm, string> GetOrComputeStaticActualHashes(
        byte[] content,
        HashConfig hashConfig)
    {
        int mask = 0;
        foreach (var algo in hashConfig.Algorithms)
        {
            mask |= 1 << (int)algo;
        }

        var perContent = StaticActualHashCache.GetOrCreateValue(content);
        if (perContent.TryGetValue(mask, out var cached))
        {
            return cached;
        }

        var computed = ComputeActualHashes(content.AsSpan(), hashConfig);
        return perContent.GetOrAdd(mask, computed);
    }
    /// <summary>Computes hashes for the given content using the request's hash configuration.</summary>
    public virtual IReadOnlyDictionary<HashAlgorithm, string>? ComputeHashes(
        byte[] content,
        HashConfig hashConfig,
        FileWorkItem workItem,
        FileGenerationRequest request)
    {
        return ComputeHashes(content.AsSpan(), hashConfig, workItem, request);
    }

    /// <summary>
    /// Shared span-based hash computation used by <see cref="ParallelFileGenerator"/>.
    /// </summary>
    internal static IReadOnlyDictionary<HashAlgorithm, string>? ComputeHashes(
        ReadOnlySpan<byte> content, HashConfig hashConfig, FileWorkItem workItem, FileGenerationRequest request)
    {
        if (!hashConfig.IsEnabled)
        {
            return null;
        }

        if (hashConfig.Mode == HashMode.Simulated)
        {
            return ComputeSimulatedHashes(workItem, hashConfig, request);
        }

        return ComputeActualHashes(content, hashConfig);
    }

    /// <summary>
    /// Computes real hashes from raw bytes.
    /// </summary>
    public static IReadOnlyDictionary<HashAlgorithm, string> ComputeActualHashes(
        byte[] content,
        HashConfig hashConfig)
    {
        return ComputeActualHashes(content.AsSpan(), hashConfig);
    }

    /// <summary>
    /// Computes real hashes from a byte span.
    /// </summary>
    public static IReadOnlyDictionary<HashAlgorithm, string> ComputeActualHashes(
        ReadOnlySpan<byte> data,
        HashConfig hashConfig)
    {
        var dict = new Dictionary<HashAlgorithm, string>(hashConfig.Algorithms.Count);
        foreach (var algo in hashConfig.Algorithms)
        {
            dict[algo] = HashUtility.ComputeHashHex(data, algo);
        }

        return dict;
    }

    /// <summary>
    /// Computes deterministic simulated hashes when hashing is enabled in <see cref="HashMode.Simulated"/> mode;
    /// returns <see langword="null"/> otherwise.
    /// </summary>
    public static IReadOnlyDictionary<HashAlgorithm, string>? ComputeSimulatedHashesIfEnabled(
        FileWorkItem workItem,
        FileGenerationRequest request)
    {
        ArgumentNullException.ThrowIfNull(workItem);
        ArgumentNullException.ThrowIfNull(request);

        var hashConfig = request.Hash;
        if (!hashConfig.IsEnabled || hashConfig.Mode != HashMode.Simulated)
        {
            return null;
        }

        return ComputeSimulatedHashes(workItem, hashConfig, request);
    }

    /// <summary>
    /// Computes deterministic simulated hashes for the given work item.
    /// </summary>
    public static IReadOnlyDictionary<HashAlgorithm, string> ComputeSimulatedHashes(
        FileWorkItem workItem,
        HashConfig hashConfig,
        FileGenerationRequest request)
    {
        var dict = new Dictionary<HashAlgorithm, string>(hashConfig.Algorithms.Count);
        var rng = HashUtility.CreateSeededRandom(request, workItem.Index);

        foreach (var algo in hashConfig.Algorithms)
        {
            dict[algo] = HashUtility.GenerateSimulatedHash(algo, rng);
        }

        return dict;
    }
}
