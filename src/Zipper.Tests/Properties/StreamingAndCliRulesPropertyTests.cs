using System.Security.Cryptography;
using System.Text;
using FsCheck.Xunit;
using Xunit;
using Zipper.Cli;
using Zipper.Cli.Modules;
using Zipper.Config;
using Zipper.Emails;

namespace Zipper.Tests.Properties;

/// <summary>
/// Property-based tests for the streaming back-pressure window (<see cref="OrderingWindow"/>),
/// the disk-backed File Data spool (<see cref="DiskBackedFileDataList"/> and
/// <see cref="FileDataSerializer"/>), the hash helpers (<see cref="HashUtility"/>), the CLI
/// cross-cutting exclusivity rules (<see cref="CrossCuttingRules"/>), and the delimiter flag
/// contract (<see cref="DelimiterModule"/>).
/// </summary>
[Trait("Category", "Property")]
[Properties(Arbitrary = [typeof(ZipperArbitraries)], MaxTest = 100)]
[Collection("ConsoleTests")]
public sealed class StreamingAndCliRulesPropertyTests
{
    // ------------------------------------------------------------------
    // 1. OrderingWindow — admission frontier, commit order, cancellation
    // ------------------------------------------------------------------

    /// <summary>
    /// The Ordering Window admits exactly the items whose index is within the window of the
    /// last committed index: the item on the frontier is admitted immediately, the next one
    /// parks until a commit advances the frontier, and a stale commit never rewinds it.
    /// </summary>
    [Property]
    public void OrderingWindow_WaitForPermitAsync_ShouldAdmitOnlyItemsWithinTheWindowOfTheLastCommit(
        OrderingWindowPropertyInput input)
    {
        int windowSize = Math.Max(1, input.WindowSize);
        var window = new OrderingWindow(windowSize);

        // A fresh window has committed nothing, so the first window items are admitted.
        for (long item = 1; item <= windowSize; item++)
        {
            Assert.True(
                window.WaitForPermitAsync(item, CancellationToken.None).IsCompleted,
                $"Item {item} must be admitted inside the initial window of {windowSize}.");
        }

        long committed = 0;
        for (long item = 1; item <= Math.Max(0, input.CommitsBeforeProbe); item++)
        {
            window.OnItemCommitted(item);
            committed = item;

            Assert.True(
                window.WaitForPermitAsync(committed + windowSize, CancellationToken.None).IsCompleted,
                $"Item {committed + windowSize} must be admitted once {committed} items are committed.");
            Assert.False(
                window.WaitForPermitAsync(committed + windowSize + 1, CancellationToken.None).IsCompleted,
                $"Item {committed + windowSize + 1} must park until the frontier advances.");
        }

        // A waiter parked beyond the frontier is released by the next commit.
        var parked = window.WaitForPermitAsync(committed + windowSize + 1, CancellationToken.None);
        Assert.False(parked.IsCompleted);
        window.OnItemCommitted(committed + 1);
        Assert.True(parked.IsCompleted);

        // A stale commit never rewinds the frontier.
        long frontier = committed + 1;
        window.OnItemCommitted(frontier - 1);
        Assert.False(
            window.WaitForPermitAsync(frontier + windowSize + 1, CancellationToken.None).IsCompleted,
            "A stale commit must not move the admission frontier backwards.");
    }

    /// <summary>
    /// Items start in index order and complete in a generated permutation of that order, while
    /// the consumer commits the contiguous prefix: the commit sequence is strictly sequential
    /// and the number of in-flight items never exceeds the window size.
    /// </summary>
    [Property]
    public void OrderingWindow_OnItemCommitted_ShouldCommitTheContiguousPrefixAndBoundInFlightItems(
        OrderingWindowPropertyInput input)
    {
        int windowSize = Math.Max(1, input.WindowSize);
        int itemCount = Math.Max(1, input.ItemCount);
        int[] completionOrder = input.CompletionOrder is { Length: > 0 } order ? order : [1];

        var window = new OrderingWindow(windowSize);
        var started = new List<long>();
        var completed = new bool[itemCount + 1];
        long committed = 0;
        long nextToStart = 1;

        while (committed < itemCount)
        {
            while (nextToStart <= itemCount && nextToStart <= committed + windowSize)
            {
                var permit = window.WaitForPermitAsync(nextToStart, CancellationToken.None);
                Assert.True(
                    permit.IsCompleted,
                    $"Item {nextToStart} must be admitted while the frontier is {committed} and the window is {windowSize}.");
                started.Add(nextToStart);
                nextToStart++;
            }

            Assert.True(
                started.Count - committed <= windowSize,
                $"In-flight items ({started.Count - committed}) must never exceed the window size ({windowSize}).");

            long candidate = -1;
            foreach (var index in completionOrder)
            {
                if (index >= 1 && index <= itemCount && started.Contains(index) && !completed[index])
                {
                    candidate = index;
                    break;
                }
            }

            Assert.True(candidate > 0, "A started item must always be available to complete.");
            completed[candidate] = true;

            while (committed + 1 <= itemCount && completed[committed + 1])
            {
                committed++;
                window.OnItemCommitted(committed);
            }
        }

        Assert.Equal(itemCount, committed);
        Assert.Equal(itemCount, started.Count);
    }

    /// <summary>
    /// Cancelling the pipeline faults pending waiters with the supplied exception and cancels
    /// them when no exception is supplied, so a blocked producer never hangs.
    /// </summary>
    [Property]
    public void OrderingWindow_CancelAll_ShouldFaultOrCancelPendingWaiters(OrderingWindowPropertyInput input)
    {
        int windowSize = Math.Max(1, input.WindowSize);

        var faultingWindow = new OrderingWindow(windowSize);
        var faulted = faultingWindow.WaitForPermitAsync(windowSize + 1, CancellationToken.None);
        Assert.False(faulted.IsCompleted);

        var failure = new InvalidOperationException("pipeline fault");
        faultingWindow.CancelAll(failure);

        Assert.True(faulted.IsFaulted);
        Assert.Same(failure, faulted.Exception?.InnerException);

        var cancellingWindow = new OrderingWindow(windowSize);
        var cancelled = cancellingWindow.WaitForPermitAsync(windowSize + 1, CancellationToken.None);
        Assert.False(cancelled.IsCompleted);

        cancellingWindow.CancelAll();

        Assert.True(cancelled.IsCanceled);
    }

    // ------------------------------------------------------------------
    // 2. FileDataSerializer / DiskBackedFileDataList — metadata round-trip
    // ------------------------------------------------------------------

    /// <summary>
    /// The disk-backed spool keeps the metadata projection of every File Data record: the
    /// work item identity, lengths, hashes, Attachment filenames and lengths, email header
    /// fields, identity overrides, and source metadata all survive the round-trip, while the
    /// heavy payload bytes are intentionally dropped.
    /// </summary>
    [Property]
    public void FileDataSerializer_SerializeAndDeserialize_ShouldRoundTripTheMetadataProjection(
        FileDataPropertyInput input)
    {
        var original = BuildFileData(input);

        using var stream = new MemoryStream();
        using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true))
        {
            FileDataSerializer.Serialize(writer, original);
        }

        stream.Position = 0;
        using var reader = new BinaryReader(stream, Encoding.UTF8);
        var restored = FileDataSerializer.Deserialize(reader);

        Assert.Equal(original.WorkItem.Index, restored.WorkItem.Index);
        Assert.Equal(original.WorkItem.FolderNumber, restored.WorkItem.FolderNumber);
        Assert.Equal(original.WorkItem.FolderName, restored.WorkItem.FolderName);
        Assert.Equal(original.WorkItem.FileName, restored.WorkItem.FileName);
        Assert.Equal(original.WorkItem.FilePathInZip, restored.WorkItem.FilePathInZip);
        Assert.Equal(original.WorkItem.FileType, restored.WorkItem.FileType);
        Assert.Equal(original.DataLength, restored.DataLength);
        Assert.Equal(original.PageCount, restored.PageCount);
        Assert.Equal(original.Hash, restored.Hash);

        // Identity overrides collapse empty strings to null on the way back.
        Assert.Equal(original.WorkItem.ControlNumberOverride, restored.WorkItem.ControlNumberOverride);
        Assert.Equal(original.WorkItem.BatesNumberOverride, restored.WorkItem.BatesNumberOverride);

        if (original.Hashes is null)
        {
            Assert.Null(restored.Hashes);
        }
        else
        {
            Assert.NotNull(restored.Hashes);
            Assert.Equal(original.Hashes.Count, restored.Hashes.Count);
            foreach (var kvp in original.Hashes)
            {
                Assert.True(restored.Hashes.TryGetValue(kvp.Key, out var restoredValue));
                Assert.Equal(kvp.Value, restoredValue);
            }
        }

        if (original.Attachment is null)
        {
            Assert.Null(restored.Attachment);
            Assert.Equal(0, restored.AttachmentLength);
        }
        else
        {
            Assert.NotNull(restored.Attachment);
            Assert.Equal(original.Attachment.Value.filename, restored.Attachment.Value.filename);
            Assert.Equal(original.AttachmentLength, restored.AttachmentLength);
            Assert.Equal(original.GetAttachmentMetadata(), restored.GetAttachmentMetadata());

            // Attachment payloads are deliberately not spooled to disk.
            Assert.Empty(restored.Attachment.Value.content);
            Assert.Empty(restored.AttachmentPayloads);
        }

        if (original.Email is null)
        {
            Assert.Null(restored.Email);
        }
        else
        {
            Assert.NotNull(restored.Email);
            Assert.Equal(original.Email.To, restored.Email.To);
            Assert.Equal(original.Email.From, restored.Email.From);
            Assert.Equal(original.Email.Subject, restored.Email.Subject);
            Assert.Equal(original.Email.SentDate.Ticks, restored.Email.SentDate.Ticks);
            Assert.Equal(DateTimeKind.Utc, restored.Email.SentDate.Kind);
            Assert.Equal(original.Email.Cc, restored.Email.Cc);
            Assert.Equal(original.Email.MessageId, restored.Email.MessageId);
            Assert.Equal(original.Email.InReplyTo, restored.Email.InReplyTo);
            Assert.Equal(original.Email.References, restored.Email.References);
            Assert.Equal(original.Email.ThreadId, restored.Email.ThreadId);
            Assert.Equal(original.Email.IsInclusive, restored.Email.IsInclusive);
            Assert.Equal(original.Email.ThreadParentId, restored.Email.ThreadParentId);
        }

        if (original.WorkItem.SourceMetadata is null)
        {
            Assert.Null(restored.WorkItem.SourceMetadata);
        }
        else
        {
            Assert.NotNull(restored.WorkItem.SourceMetadata);
            Assert.Equal(original.WorkItem.SourceMetadata.Count, restored.WorkItem.SourceMetadata.Count);
            foreach (var kvp in original.WorkItem.SourceMetadata)
            {
                Assert.True(restored.WorkItem.SourceMetadata.TryGetValue(kvp.Key, out var restoredValue));
                Assert.Equal(kvp.Value, restoredValue);
            }
        }

        Assert.Equal(original.RedactedImageRelPath, restored.RedactedImageRelPath);
        Assert.Equal(original.RedactedTextRelPath, restored.RedactedTextRelPath);
        Assert.Equal(original.TextRelPath, restored.TextRelPath);
        Assert.Equal(original.ImageRelPath, restored.ImageRelPath);
        Assert.Equal(original.NativePathOverride, restored.NativePathOverride);
        Assert.Equal(original.RedactionReason, restored.RedactionReason);
    }

    /// <summary>
    /// The disk-backed spool preserves insertion order and count across sequential
    /// enumeration, is re-readable, and refuses random access.
    /// </summary>
    [Property]
    public void DiskBackedFileDataList_AddAndEnumerate_ShouldPreserveInsertionOrderAndMetadata(
        FileDataPropertyInput input)
    {
        int itemCount = input.ItemCount;
        var expected = new List<FileData>(itemCount);
        using var list = new DiskBackedFileDataList();

        for (int i = 0; i < itemCount; i++)
        {
            var template = BuildFileData(input);
            var fileData = template with
            {
                WorkItem = template.WorkItem with { Index = i + 1 },
            };
            expected.Add(fileData);
            list.Add(fileData);
        }

        Assert.Equal(itemCount, list.Count);

        var first = list.ToList();
        var second = list.ToList();
        Assert.Equal(itemCount, first.Count);
        Assert.Equal(itemCount, second.Count);

        for (int i = 0; i < itemCount; i++)
        {
            Assert.Equal(expected[i].WorkItem.Index, first[i].WorkItem.Index);
            Assert.Equal(expected[i].WorkItem.FileName, first[i].WorkItem.FileName);
            Assert.Equal(expected[i].WorkItem.FilePathInZip, first[i].WorkItem.FilePathInZip);
            Assert.Equal(expected[i].DataLength, first[i].DataLength);
            Assert.Equal(expected[i].PageCount, first[i].PageCount);
            Assert.Equal(expected[i].GetAttachmentMetadata(), first[i].GetAttachmentMetadata());
            if (expected[i].Email is not null)
            {
                Assert.NotNull(first[i].Email);
                Assert.Equal(expected[i].Email!.MessageId, first[i].Email!.MessageId);
                Assert.Equal(expected[i].Email!.ThreadId, first[i].Email!.ThreadId);
                Assert.Equal(expected[i].Email!.IsInclusive, first[i].Email!.IsInclusive);
            }

            // Re-reading the spool yields the same projection.
            Assert.Equal(first[i].WorkItem.Index, second[i].WorkItem.Index);
            Assert.Equal(first[i].DataLength, second[i].DataLength);
        }

        Assert.Throws<NotSupportedException>(() => { _ = list[0]; });
    }

    // ------------------------------------------------------------------
    // 3. HashUtility — digest agreement and simulated hash shape
    // ------------------------------------------------------------------

    /// <summary>
    /// The computed hash is the lowercase hexadecimal digest of the payload for the requested
    /// algorithm, matching an independent incremental-hash computation.
    /// </summary>
    [Property]
    public void HashUtility_ComputeHashHex_ShouldMatchTheIncrementalHashDigest(HashPropertyInput input)
    {
        var expected = Convert.ToHexString(ComputeIncrementalHash(input.Algorithm, input.Data)).ToLowerInvariant();
        var actual = HashUtility.ComputeHashHex(input.Data, input.Algorithm);

        Assert.Equal(expected, actual);
        Assert.Equal(ComputeIncrementalHash(input.Algorithm, input.Data).Length * 2, actual.Length);
        Assert.All(actual, character => Assert.True(IsLowerHex(character), $"'{character}' is not a lowercase hex digit."));
    }

    /// <summary>
    /// A simulated hash is a lowercase hexadecimal string of the algorithm's digest length and
    /// is reproducible for the same seed.
    /// </summary>
    [Property]
    public void HashUtility_GenerateSimulatedHash_ShouldProduceADeterministicLowercaseHexString(
        HashPropertyInput input)
    {
        var first = HashUtility.GenerateSimulatedHash(input.Algorithm, new Random(input.Seed));
        var second = HashUtility.GenerateSimulatedHash(input.Algorithm, new Random(input.Seed));

        Assert.Equal(first, second);
        Assert.Equal(ComputeIncrementalHash(input.Algorithm, input.Data).Length * 2, first.Length);
        Assert.All(first, character => Assert.True(IsLowerHex(character), $"'{character}' is not a lowercase hex digit."));
    }

    // ------------------------------------------------------------------
    // 4. CrossCuttingRules — flag exclusivity
    // ------------------------------------------------------------------

    /// <summary>
    /// The cross-cutting rules reject a flag combination exactly when it breaks one of the
    /// documented exclusivity rules, and the reported error is one of the broken rules.
    /// </summary>
    [Property]
    public void CrossCuttingRules_Validate_ShouldRejectExactlyTheBrokenFlagCombinations(
        CliFlagCombinationPropertyInput input)
    {
        var modules = CliModules.Create();

        if (input.HasFileType)
        {
            modules.Output.TryApply("--type", "pdf");
        }

        if (input.HasFileTypes)
        {
            modules.Output.TryApply("--types", "pdf:70,xls:30");
        }

        if (input.HasCount)
        {
            modules.Output.TryApply("--count", "10");
        }

        if (input.LoadfileOnly)
        {
            modules.LoadFile.TryApply("--loadfile-only", null);
        }

        if (input.ProductionSet)
        {
            modules.Production.TryApply("--production-set", null);
        }

        if (input.RedactedProduction)
        {
            modules.Production.TryApply("--redacted-production", null);
        }

        if (input.HasBatesPrefix)
        {
            modules.Bates.TryApply("--bates-prefix", "PREFIX");
        }

        if (input.HasColumnProfile)
        {
            modules.Metadata.TryApply("--column-profile", "standard");
        }

        if (input.HasSourceInput)
        {
            modules.SourceInput.TryApply("--input-csv", "source-records.csv");
        }

        if (input.HasSourcePathMode)
        {
            modules.Production.TryApply("--source-path-mode", "preserve");
        }

        var (isValid, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => CrossCuttingRules.Validate(modules));
        var reported = ExtractErrorMessages(stderr);

        // Validation is deterministic for the same module set.
        var (replayedValid, _, replayedStderr) = ConsoleOutputCapture.RunWithCapturedOutput(() => CrossCuttingRules.Validate(modules));
        Assert.Equal(isValid, replayedValid);
        Assert.Equal(stderr, replayedStderr);

        // Every documented prerequisite and cross-flag conflict must cause rejection, and
        // combinations free of conflicts and missing prerequisites must succeed.
        bool missingRequiredType = !input.HasFileType && !input.HasFileTypes
            && !input.LoadfileOnly && !input.ProductionSet && !input.HasSourceInput;
        bool missingRequiredCount = !input.HasCount && !input.HasSourceInput;
        bool hasProductionConflict = input.ProductionSet && (input.LoadfileOnly || !input.HasBatesPrefix);
        bool hasRedactedConflict = input.RedactedProduction && input.LoadfileOnly;
        bool hasTypesConflict = input.HasFileTypes && (input.LoadfileOnly || input.HasColumnProfile);
        bool hasSourcePathConflict = input.HasSourcePathMode && (!input.ProductionSet || !input.HasSourceInput);
        bool hasSourceInputConflict = input.HasSourceInput && (input.HasFileType || input.HasFileTypes);
        bool hasProfileConflict = input.HasColumnProfile && input.ProductionSet;

        bool expectedValid = !missingRequiredType
            && !missingRequiredCount
            && !hasProductionConflict
            && !hasRedactedConflict
            && !hasTypesConflict
            && !hasSourcePathConflict
            && !hasSourceInputConflict
            && !hasProfileConflict;
        Assert.Equal(expectedValid, isValid);

        if (isValid)
        {
            Assert.Empty(reported);
            return;
        }

        // An invalid combination reports exactly one rule error identifying the missing
        // prerequisite or one of the active conflict flags.
        Assert.Single(reported);
        string diagnostic = reported[0];
        if (missingRequiredType)
        {
            Assert.Contains("--type", diagnostic, StringComparison.Ordinal);
            return;
        }

        if (missingRequiredCount)
        {
            Assert.Contains("--count", diagnostic, StringComparison.Ordinal);
            return;
        }

        var expectedConflictTokens = new List<string>();
        if (hasProductionConflict)
        {
            expectedConflictTokens.Add("--production-set");
        }

        if (hasRedactedConflict)
        {
            expectedConflictTokens.Add("--redacted-production");
        }

        if (hasTypesConflict)
        {
            expectedConflictTokens.Add("--types");
        }

        if (hasSourcePathConflict)
        {
            expectedConflictTokens.Add("--source-path-mode");
        }

        if (hasSourceInputConflict)
        {
            expectedConflictTokens.Add("--input-csv");
        }

        if (hasProfileConflict)
        {
            expectedConflictTokens.Add("--column-profile");
        }

        Assert.Contains(expectedConflictTokens, token => diagnostic.Contains(token, StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------
    // 5. DelimiterModule — strict, legacy, and End-of-Line flag contracts
    // ------------------------------------------------------------------

    /// <summary>
    /// Strict delimiter flags accept only <c>ascii:&lt;N&gt;</c> and <c>char:&lt;c&gt;</c>
    /// values (plus the quote-only <c>none</c> keyword) and reject anything else with the
    /// flag-specific prefix error.
    /// </summary>
    [Property]
    public void DelimiterModule_TryBuild_StrictDelimiterValues_ShouldRejectValuesWithoutTheRequiredPrefix(
        StrictDelimiterPropertyInput input)
    {
        var flag = ZipperArbitraries.StrictDelimiterFlags[
            Math.Clamp(input.RoleIndex, 0, ZipperArbitraries.StrictDelimiterFlags.Count - 1)];
        string value = input.Value ?? string.Empty;

        var (built, stderr, config) = BuildDelimiter(flag, value, loadfileOnly: true, productionSet: false);

        // Independent pins: strict-prefix acceptance and rejection do not come from the value under test.
        Assert.False(DelimiterModule.IsValidStrictDelimiter("20"));
        Assert.True(DelimiterModule.IsValidStrictDelimiter("char:;"));

        // The production predicate is the single source of truth for strict-prefix acceptance.
        bool accepted = string.IsNullOrEmpty(value)
            || (flag == "--quote-delim" && value.Equals("none", StringComparison.OrdinalIgnoreCase))
            || DelimiterModule.IsValidStrictDelimiter(value);
        Assert.Equal(accepted, built);

        if (accepted)
        {
            Assert.NotNull(config);
            if (value.Length == 0)
            {
                return;
            }

            string expected = flag == "--quote-delim" && value.Equals("none", StringComparison.OrdinalIgnoreCase)
                ? string.Empty
                : DelimiterModule.ParseStrictDelimiter(value);
            string actual = flag switch
            {
                "--col-delim" => config.ColumnDelimiter,
                "--quote-delim" => config.QuoteDelimiter,
                "--newline-delim" => config.NewlineDelimiter,
                "--multi-delim" => config.MultiValueDelimiter,
                _ => config.NestedValueDelimiter,
            };
            Assert.Equal(expected, actual);
            return;
        }

        string expectedError = flag == "--quote-delim"
            ? "Error: --quote-delim must use 'ascii:<N>', 'char:<c>', or 'none'."
            : $"Error: {flag} must use 'ascii:<N>' or 'char:<c>' prefix.";

        Assert.Contains(expectedError, stderr, StringComparison.Ordinal);
    }

    /// <summary>
    /// Legacy delimiter flags accept every single-character value; only the column and quote
    /// delimiters reject a value that expands to more than one character.
    /// </summary>
    [Property]
    public void DelimiterModule_TryBuild_LegacyDelimiterValues_ShouldRejectOnlyMultiCharacterColumnAndQuote(
        LegacyDelimiterPropertyInput input)
    {
        var flag = ZipperArbitraries.LegacyDelimiterFlags[
            Math.Clamp(input.RoleIndex, 0, ZipperArbitraries.LegacyDelimiterFlags.Count - 1)];
        string value = input.Value ?? string.Empty;

        var (built, stderr, config) = BuildDelimiter(flag, value, loadfileOnly: true, productionSet: false);

        // Only the CRLF escape expands to two characters, and only the column and quote
        // delimiters reject a value that expands past one character.
        bool rejected = value == "\\r\\n" && flag != "--delimiter-newline";

        Assert.Equal(!rejected, built);

        if (rejected)
        {
            string expectedError = flag == "--delimiter-quote"
                ? "Error: Quote delimiter must be a single character or empty."
                : "Error: Column delimiter must be exactly one character.";
            Assert.Contains(expectedError, stderr, StringComparison.Ordinal);
            return;
        }

        Assert.NotNull(config);
        if (value.Length > 0 && flag == "--delimiter-column")
        {
            Assert.Equal(1, config.ColumnDelimiter.Length);
        }

        if (value.Length > 0 && flag == "--delimiter-quote")
        {
            Assert.InRange(config.QuoteDelimiter.Length, 0, 1);
        }
    }

    /// <summary>
    /// The End-of-Line flag is only accepted with Load File Only or Production Set mode, and
    /// only accepts CRLF, LF, or CR.
    /// </summary>
    [Property]
    public void DelimiterModule_TryBuild_EolValues_ShouldRequireLoadFileOnlyOrProductionSet(
        EolDelimiterPropertyInput input)
    {
        var (built, stderr, config) = BuildDelimiter(
            "--eol",
            input.Eol ?? string.Empty,
            input.LoadfileOnly,
            input.ProductionSet);

        string eol = input.Eol ?? string.Empty;
        bool modeAllows = input.LoadfileOnly || input.ProductionSet;
        bool valueAllows = eol.Length == 0 || eol.ToUpperInvariant() is "CRLF" or "LF" or "CR";

        if (!modeAllows && eol.Length > 0)
        {
            Assert.False(built);
            Assert.Contains("Error: --eol requires --loadfile-only or --production-set.", stderr, StringComparison.Ordinal);
            return;
        }

        if (!valueAllows)
        {
            Assert.False(built);
            Assert.Contains("Error: --eol must be CRLF, LF, or CR.", stderr, StringComparison.Ordinal);
            return;
        }

        Assert.True(built);
        Assert.NotNull(config);

        // The raw flag value is stored verbatim; LoadFileEmitter normalizes the case.
        Assert.Equal(eol, config.EndOfLine);
    }

    // ------------------------------------------------------------------
    // Helpers
    // ------------------------------------------------------------------

    /// <summary>
    /// Mutable holder so the built configuration can be captured out of the console-captured
    /// delegate without capturing a local as an <c>out</c> parameter.
    /// </summary>
    private sealed class DelimiterConfigHolder
    {
        public DelimiterConfig? Config;
    }

    /// <summary>
    /// Applies one delimiter flag to a fresh <see cref="DelimiterModule"/> and builds the
    /// configuration, capturing whatever the module reports on the error stream.
    /// </summary>
    private static (bool Built, string Stderr, DelimiterConfig? Config) BuildDelimiter(
        string flag,
        string value,
        bool loadfileOnly,
        bool productionSet)
    {
        var module = new DelimiterModule();
        Assert.True(module.TryApply(flag, value));

        var holder = new DelimiterConfigHolder();
        var (built, _, stderr) = ConsoleOutputCapture.RunWithCapturedOutput(
            () => module.TryBuild(loadfileOnly, productionSet, out holder.Config));

        return (built, stderr, holder.Config);
    }

    private static FileData BuildFileData(FileDataPropertyInput input)
    {
        var hashes = input.HasHashes
            ? new Dictionary<Zipper.Config.HashAlgorithm, string> { [input.HashAlgorithm] = input.HashValue }
            : null;

        var attachment = input.HasAttachment
            ? ((string, byte[])?)(input.AttachmentFilename, new byte[input.AttachmentLength])
            : null;
        IReadOnlyList<(string filename, byte[] content)> attachmentPayloads = attachment is { } primary
            ? new[]
            {
                primary,
                ($"{input.AttachmentFilename}.second", new byte[input.AttachmentLength + 1]),
            }
            : Array.Empty<(string filename, byte[] content)>();
        var attachmentMetadata = attachmentPayloads
            .Select(payload => new FileAttachmentMetadata(payload.filename, payload.content.Length))
            .ToArray();

        var email = input.HasEmail
            ? new Email
            {
                To = input.EmailRecipient,
                From = input.EmailSender,
                Subject = input.EmailSubject,
                SentDate = new DateTime(input.SentDateTicks, DateTimeKind.Utc),
                Cc = input.HasCc ? input.CcAddress : null,
                MessageId = input.HasThreading ? (input.MessageId.Length > 0 ? input.MessageId : null) : null,
                InReplyTo = input.HasThreading && input.HasThreadAncestry ? (input.InReplyTo.Length > 0 ? input.InReplyTo : null) : null,
                References = input.HasThreading && input.HasThreadAncestry ? (input.References.Length > 0 ? input.References : null) : null,
                ThreadId = input.HasThreading ? (input.ThreadId.Length > 0 ? input.ThreadId : null) : null,
                IsInclusive = input.HasThreading ? input.IsInclusive : null,
                ThreadParentId = input.HasThreading && input.HasThreadAncestry ? (input.ThreadParentId.Length > 0 ? input.ThreadParentId : null) : null,
            }
            : null;

        IReadOnlyDictionary<string, string>? sourceMetadata = null;
        if (input.HasSourceMetadata)
        {
            var metadata = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 0; i < input.MetadataKeys.Length; i++)
            {
                metadata[input.MetadataKeys[i]] = input.MetadataValues[i];
            }

            sourceMetadata = metadata;
        }

        return new FileData
        {
            WorkItem = new FileWorkItem
            {
                Index = input.Index,
                FolderNumber = input.FolderNumber,
                FolderName = input.FolderName,
                FileName = input.FileName,
                FilePathInZip = input.FilePathInZip,
                FileType = input.FileType,
                ControlNumberOverride = input.ControlNumberOverride.Length > 0 ? input.ControlNumberOverride : null,
                BatesNumberOverride = input.BatesNumberOverride.Length > 0 ? input.BatesNumberOverride : null,
                SourceMetadata = sourceMetadata,
            },
            DataLength = input.DataLength,
            PageCount = input.PageCount,
            Hash = input.Hash,
            Hashes = hashes,
            Attachment = attachment,
            AttachmentPayloads = attachmentPayloads,
            AttachmentMetadata = attachmentMetadata,
            AttachmentLength = input.HasAttachment ? input.AttachmentLength : 0,
            Email = email,
            RedactedImageRelPath = input.RedactedImageRelPath,
            RedactedTextRelPath = input.RedactedTextRelPath,
            TextRelPath = input.TextRelPath,
            ImageRelPath = input.ImageRelPath,
            NativePathOverride = input.NativePathOverride,
            RedactionReason = input.RedactionReason,
        };
    }

    private static byte[] ComputeIncrementalHash(Zipper.Config.HashAlgorithm algorithm, byte[] data)
    {
        using var incremental = IncrementalHash.CreateHash(new HashAlgorithmName(algorithm.ToString()));
        incremental.AppendData(data);
        return incremental.GetHashAndReset();
    }

    private static bool IsLowerHex(char character)
        => (character >= '0' && character <= '9') || (character >= 'a' && character <= 'f');

    private static List<string> ExtractErrorMessages(string stderr)
        => stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.Trim('\r', ' '))
            .Where(line => line.StartsWith("Error: ", StringComparison.Ordinal))
            .ToList();

}
