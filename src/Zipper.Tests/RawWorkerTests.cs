using Xunit;
using Zipper.Cli.Modules;
using Zipper.RawCollections;

namespace Zipper.Tests;

/// <summary>The worker count changes the time a Raw Collection takes and nothing else (#1841).</summary>
[Collection("ConsoleTests")]
public class RawWorkerTests
{
    [Fact]
    public void OneAndManyWorkers_BuildTheSameFilesInTheSameOrder()
    {
        var one = Items(workers: 1);
        var many = Items(workers: 8);

        Assert.Equal(220, one.Count);
        Assert.Equal(one.Select(item => (item.Root, item.Path, item.Modified)), many.Select(item => (item.Root, item.Path, item.Modified)));
        Assert.All(one.Zip(many), pair => Assert.True(pair.First.Content.Span.SequenceEqual(pair.Second.Content.Span), pair.First.Path));
    }

    private static List<RawZipItem> Items(int workers)
    {
        var modules = CliModules.Create();
        string line = "--raw-matter corporate-discovery --count 220 --custodian-count 4 --types eml:2,pst:1,rsmf:2,docx:1,xlsx:1,pptx:1,pdf:1,odt:1,ods:1"
            + " --languages en:60,de:20,ja:20 --mixed-language-rate 30 --attachment-rate 60 --with-threading --seed 1841 --output-path raw-workers";
        Assert.True(modules.Parse(line.Split(' ')));
        Assert.True(RawCollectionRequest.TryCreate(modules, out var request, out var error), error);
        var story = RawStory.Plan(request.Matter, request.Owners, request.AttachmentRate > 0);
        Assert.True(RawLanguagePlan.TryCreate(request, story, out var languages, out error), error);
        return new RawAssembler(request, null, languages, true, null, CancellationToken.None) { Workers = workers }.Items().ToList();
    }
}
