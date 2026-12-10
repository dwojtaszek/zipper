using Xunit;
using Zipper.Validation;

namespace Zipper.Tests;

public class ColumnCountValidatorTests
{
    [Theory]
    [InlineData("a,b,c\nd,e,f\n", 3, true)]
    [InlineData("a,b,c\nd,e\n", 3, false)]
    [InlineData("a,b,c\nd,e,f,g\n", 3, false)]
    [InlineData("a,b,c\n\"d,e\",f,g\n", 3, true)]
    [InlineData("a,b,c\nd,e,f,g,h,i\n", 3, false)]
    public void ColumnCountValidator_ValidatesCsvColumns(string csvContent, int expectedColumns, bool shouldPass)
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        validator.ValidateCsv(csvContent, expectedColumns, "test.csv", result);

        if (shouldPass)
        {
            Assert.False(result.HasErrors);
        }
        else
        {
            Assert.True(result.HasErrors);
            Assert.Contains(result.Findings, finding => finding.Severity == ValidationSeverity.Error && finding.Category == "ColumnCount");
        }
    }

    [Theory]
    [InlineData("DOCID\u001eFILEPATH\ndoc001\u001efile.pdf\n", 2, true)]
    [InlineData("DOCID\u001eFILEPATH\ndoc001\n", 2, false)]
    public void ColumnCountValidator_ValidatesDatColumns(string datContent, int expectedColumns, bool shouldPass)
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        validator.ValidateDat(datContent, expectedColumns, '\x1e', "test.dat", result);

        if (shouldPass)
        {
            Assert.False(result.HasErrors);
        }
        else
        {
            Assert.True(result.HasErrors);
            Assert.Contains(result.Findings, finding => finding.Severity == ValidationSeverity.Error && finding.Category == "ColumnCount");
        }
    }

    [Theory]
    [InlineData("þDOCIDþ\x14þFILEPATHþ\nþdoc001þ\x14þfile.pdfþ\n", true)]
    [InlineData("þDOCIDþ\x14þFILEPATHþ\nþdoc001þ\n", false)]
    public void ColumnCountValidator_ValidatesConcordanceColumns(string content, bool shouldPass)
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        validator.ValidateConcordance(content, '\x14', "test.dat", result);

        if (shouldPass)
        {
            Assert.False(result.HasErrors);
        }
        else
        {
            Assert.True(result.HasErrors);
            Assert.Contains(result.Findings, finding => finding.Severity == ValidationSeverity.Error && finding.Category == "ColumnCount");
        }
    }

    [Fact]
    public void ColumnCountValidator_ValidateCsv_NullContent_ThrowsArgumentNullException()
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        Assert.Throws<ArgumentNullException>(() => validator.ValidateCsv(null!, 3, "test.csv", result));
    }

    [Fact]
    public void ColumnCountValidator_ValidateCsv_NullResult_ThrowsArgumentNullException()
    {
        var validator = new ColumnCountValidator();

        Assert.Throws<ArgumentNullException>(() => validator.ValidateCsv("a,b\n", 3, "test.csv", null!));
    }

    [Fact]
    public void ColumnCountValidator_ValidateDat_NullContent_ThrowsArgumentNullException()
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        Assert.Throws<ArgumentNullException>(() => validator.ValidateDat(null!, 3, '\x1e', "test.dat", result));
    }

    [Fact]
    public void ColumnCountValidator_ValidateDat_NullResult_ThrowsArgumentNullException()
    {
        var validator = new ColumnCountValidator();

        Assert.Throws<ArgumentNullException>(() => validator.ValidateDat("a\x1eb\n", 3, '\x1e', "test.dat", null!));
    }

    [Fact]
    public void ColumnCountValidator_ValidateConcordance_NullContent_ThrowsArgumentNullException()
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        Assert.Throws<ArgumentNullException>(() => validator.ValidateConcordance(null!, '\x14', "test.dat", result));
    }

    [Fact]
    public void ColumnCountValidator_ValidateConcordance_NullResult_ThrowsArgumentNullException()
    {
        var validator = new ColumnCountValidator();

        Assert.Throws<ArgumentNullException>(() => validator.ValidateConcordance("þaþ\x14þbþ\n", '\x14', "test.dat", null!));
    }

    [Fact]
    public void ColumnCountValidator_ValidateCsv_EmptyContent_Passes()
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        validator.ValidateCsv(string.Empty, 3, "test.csv", result);

        Assert.False(result.HasErrors);
    }

    [Fact]
    public void ColumnCountValidator_ValidateDat_EmptyContent_Passes()
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        validator.ValidateDat(string.Empty, 3, '\x1e', "test.dat", result);

        Assert.False(result.HasErrors);
    }

    [Fact]
    public void ColumnCountValidator_ValidateConcordance_EmptyContent_ReturnsEarly()
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        validator.ValidateConcordance(string.Empty, '\x14', "test.dat", result);

        Assert.False(result.HasErrors);
    }

    [Fact]
    public void ColumnCountValidator_CountDatColumns_QuoteTogglesOnXfe()
    {
        Assert.Equal(3, ColumnCountValidator.CountDatColumns("aþbþc\u001ed\u001eþf".AsSpan(), '\x1e'));
    }

    [Fact]
    public void ColumnCountValidator_CountCsvColumns_QuotedEmbeddedDelimiters()
    {
        Assert.Equal(2, ColumnCountValidator.CountCsvColumns("\"a,b\",c".AsSpan()));
    }

    [Fact]
    public void ColumnCountValidator_CountDatColumns_LiteralDoubleQuotesInsideXfeField_DoesNotToggleQuotes()
    {
        // Odd number of literal '"' inside thorn-quoted DAT fields must not flip inQuotes.
        Assert.Equal(3, ColumnCountValidator.CountDatColumns("þsay \"hiþ\u001eþnextþ\u001eþlastþ".AsSpan(), '\x1e'));
    }

    [Theory]
    [InlineData("'a\u001eb'\u001ec", '\x1e', '\'', 2)]
    [InlineData("þa\u001ebþ\u001ec", '\x1e', '"', 3)]
    [InlineData("þa\u001ebþ\u001ec", '\x1e', '\0', 3)]
    public void ColumnCountValidator_CountDatColumns_RespectsCustomQuoteDelimiter(
        string line,
        char columnDelimiter,
        char quoteDelimiter,
        int expected)
    {
        Assert.Equal(expected, ColumnCountValidator.CountDatColumns(line.AsSpan(), columnDelimiter, quoteDelimiter));
    }

    [Theory]
    [InlineData("\"a\u0014b\"\u0014c", '\x14', '"', 2)]
    [InlineData("þa\u0014bþ\u0014c", '\x14', '\'', 3)]
    [InlineData("þa\u0014bþ\u0014c", '\x14', '\0', 3)]
    public void ColumnCountValidator_CountConcordanceColumns_RespectsCustomQuoteDelimiter(
        string line,
        char columnDelimiter,
        char quoteDelimiter,
        int expected)
    {
        Assert.Equal(expected, ColumnCountValidator.CountConcordanceColumns(line.AsSpan(), columnDelimiter, quoteDelimiter));
    }

    [Fact]
    public void ColumnCountValidator_ValidateDat_WithCustomQuoteDelimiter_ValidatesCorrectly()
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        validator.ValidateDat("'COL1'|'COL2'\n'a|b'|'c'\n", 2, '|', '\'', "test.dat", result);

        Assert.False(result.HasErrors);
    }

    [Fact]
    public void ColumnCountValidator_ValidateConcordance_WithCustomQuoteDelimiter_ValidatesCorrectly()
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        validator.ValidateConcordance("\"COL1\"\u0014\"COL2\"\n\"a\u0014b\"\u0014\"c\"\n", '\x14', '"', "test.dat", result);

        Assert.False(result.HasErrors);
    }

    [Fact]
    public void ColumnCountValidator_CountCsvColumns_QuotedEmbeddedDelimitersMultiple()
    {
        Assert.Equal(3, ColumnCountValidator.CountCsvColumns("a,\"b,c\",d".AsSpan()));
    }

    [Fact]
    public void ColumnCountValidator_ValidateCsv_BlankLine_Skipped()
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        validator.ValidateCsv("a,b,c\n\nd,e,f\n", 3, "test.csv", result);

        Assert.False(result.HasErrors);
    }

    [Fact]
    public void ColumnCountValidator_ValidateDat_BlankLine_Skipped()
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        validator.ValidateDat("a\u001eb\u001ec\n\n d\u001ee\u001ef\n", 3, '\x1e', "test.dat", result);

        Assert.False(result.HasErrors);
    }

    [Fact]
    public void ColumnCountValidator_ValidateConcordance_BlankLine_Skipped()
    {
        var result = new ValidationResult();
        var validator = new ColumnCountValidator();

        validator.ValidateConcordance("þaþ\x14þbþ\n\nþcþ\x14þdþ\n", '\x14', "test.dat", result);

        Assert.False(result.HasErrors);
    }
}
