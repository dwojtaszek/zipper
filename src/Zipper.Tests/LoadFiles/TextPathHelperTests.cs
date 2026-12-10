using Xunit;
using Zipper.LoadFiles;

namespace Zipper.Tests;

public class TextPathHelperTests
{
    [Fact]
    public void GetTextPath_NullInput_ThrowsArgumentNullException()
    {
        Assert.Throws<ArgumentNullException>(() => TextPathHelper.GetTextPath(null!));
    }

    [Theory]
    [InlineData("folder/doc1.pdf", "folder/doc1.txt")]
    [InlineData("folder/REPORT.PDF", "folder/REPORT.txt")]
    [InlineData("folder/photo.jpeg", "folder/photo.txt")]
    [InlineData("folder/noextension", "folder/noextension.txt")]
    [InlineData("folder.pdf/noextension", "folder.pdf/noextension.txt")]
    [InlineData("folder.pdf/doc1.eml", "folder.pdf/doc1.txt")]
    public void GetTextPath_WithRelativeNativePath_ReplacesTrailingExtensionOrAppendsTxt(string input, string expected)
    {
        Assert.Equal(expected, TextPathHelper.GetTextPath(input));
    }
}
