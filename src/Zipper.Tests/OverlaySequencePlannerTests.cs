using Xunit;
using Zipper.OverlaySequences;

namespace Zipper.Tests;

public class OverlaySequencePlannerTests
{
    [Fact]
    public void Create_Seed42_FirstLoadHasFiveDocumentsAndSharedOverlayKey()
    {
        var plan = OverlaySequencePlanner.Create(42);
        var first = plan.Steps[0];
        Assert.Equal(OverlaySequenceModes.Append, first.Mode);
        Assert.Equal(5, first.DocumentsAfter.Count);
        Assert.Equal(OverlaySequencePlanner.SharedOverlayKey, first.DocumentsAfter["DOC00000004"].OverlayKey);
        Assert.Equal(OverlaySequencePlanner.SharedOverlayKey, first.DocumentsAfter["DOC00000005"].OverlayKey);
        Assert.Equal(string.Empty, first.DocumentsAfter["DOC00000003"].Tags);
        Assert.Equal("Hot;Urgent", first.DocumentsAfter["DOC00000001"].Tags);
    }

    [Fact]
    public void Create_OverlayReplace_ClearsBlankCustodianAndReplacesTags()
    {
        var plan = OverlaySequencePlanner.Create(42);
        var afterAppend = plan.Steps[1].DocumentsAfter["DOC00000002"];
        var afterOverlay = plan.Steps[2].DocumentsAfter;
        Assert.Equal(OverlaySequenceModes.Overlay, plan.Steps[2].Mode);
        Assert.Equal(OverlaySequenceMultiValue.Replace, plan.Steps[2].MultiValueOverlay);
        Assert.Equal(string.Empty, afterOverlay["DOC00000002"].Custodian);
        Assert.Equal(afterAppend.Subject, afterOverlay["DOC00000002"].Subject);
        Assert.Equal("Confidential", afterOverlay["DOC00000001"].Tags);
        Assert.Equal(7, afterOverlay.Count);
    }

    [Fact]
    public void Create_OverlayMerge_UnionsTagsWithoutFourthImportMode()
    {
        var plan = OverlaySequencePlanner.Create(42);
        var afterMerge = plan.Steps[3].DocumentsAfter;
        Assert.Equal(OverlaySequenceModes.Overlay, plan.Steps[3].Mode);
        Assert.Equal(OverlaySequenceMultiValue.Merge, plan.Steps[3].MultiValueOverlay);
        Assert.Equal("Hot", afterMerge["DOC00000003"].Tags);
        Assert.Equal("Confidential;Urgent", afterMerge["DOC00000001"].Tags);
    }

    [Fact]
    public void Create_AppendOverlay_UpdatesExistingAndInsertsNew()
    {
        var plan = OverlaySequencePlanner.Create(42);
        var after = plan.Steps[4].DocumentsAfter;
        Assert.Equal(OverlaySequenceModes.AppendOverlay, plan.Steps[4].Mode);
        Assert.Equal("Hold", after["DOC00000001"].Status);
        Assert.True(after.ContainsKey("DOC00000008"));
        Assert.Equal(8, after.Count);
        Assert.Equal(OverlaySequencePlanner.BatesPrefix + "00000008", after["DOC00000008"].BatesNumber);
    }

    [Fact]
    public void Create_ErrorProbes_CoverRelativityClasses()
    {
        var plan = OverlaySequencePlanner.Create(42);
        var byClass = plan.ErrorProbes.ToDictionary(probe => probe.ErrorClass, StringComparer.Ordinal);
        Assert.Equal(OverlaySequencePlanner.SharedOverlayKey, byClass[OverlaySequenceErrorClasses.SharedOverlayIdentifier].Identifier);
        Assert.Equal(OverlaySequenceColumns.OverlayKey, byClass[OverlaySequenceErrorClasses.SharedOverlayIdentifier].OverlayIdentifierField);
        Assert.Equal("DOC99999999", byClass[OverlaySequenceErrorClasses.IdentifierNotInWorkspace].Identifier);
        Assert.Equal("DOC00000001", byClass[OverlaySequenceErrorClasses.IdentifierAlreadyExists].Identifier);
        Assert.Equal(string.Empty, byClass[OverlaySequenceErrorClasses.IdentifierEmpty].Identifier);
        Assert.Equal(2, byClass[OverlaySequenceErrorClasses.IdentifierDuplicateInFile].Rows.Count);
        Assert.Equal(8, plan.Steps[^1].DocumentsAfter.Count);
        Assert.Equal(5, plan.Steps.Count);
        Assert.DoesNotContain(plan.Steps, step => step.FileName.Contains("error", StringComparison.Ordinal));
    }

    [Fact]
    public void MergeTags_EmptyIncoming_LeavesExisting()
    {
        Assert.Equal("Hot;Urgent", OverlaySequencePlanner.MergeTags("Hot;Urgent", string.Empty));
        Assert.Equal("Hot", OverlaySequencePlanner.MergeTags(string.Empty, "Hot"));
        Assert.Equal("Hot;Urgent", OverlaySequencePlanner.MergeTags("Hot", "Urgent"));
        Assert.Equal("Hot", OverlaySequencePlanner.MergeTags("Hot", "Hot"));
    }

    [Fact]
    public void OverlayRow_BlankCell_OverwritesMappedField()
    {
        var existing = new OverlaySequenceRow("DOC00000002", "CUSTODIAN_A", "SUBJ", "Review", "Active", "SEQ00000002", "KEY00000002");
        var incoming = existing with { Custodian = string.Empty };
        var result = OverlaySequencePlanner.OverlayRow(existing, incoming, OverlaySequenceMultiValue.Replace);
        Assert.Equal(string.Empty, result.Custodian);
        Assert.Equal("Review", result.Tags);
    }

    [Fact]
    public void Create_SameSeed_IsDeterministic()
    {
        var first = OverlaySequencePlanner.Create(7);
        var second = OverlaySequencePlanner.Create(7);
        Assert.Equal(first.Steps[0].DocumentsAfter["DOC00000001"], second.Steps[0].DocumentsAfter["DOC00000001"]);
        Assert.Equal(first.ErrorProbes[0].Message, second.ErrorProbes[0].Message);
    }

    [Fact]
    public void GenerationModes_RemainExactlyThree()
    {
        Assert.Equal(
            new[] { "LoadFileOnlyMode", "ProductionSetMode", "StandardMode" },
            typeof(Program).Assembly.GetTypes()
                .Where(type => typeof(IGenerationMode).IsAssignableFrom(type) && type is { IsClass: true, IsAbstract: false })
                .Select(type => type.Name)
                .Order(StringComparer.Ordinal)
                .ToArray());
    }
}
