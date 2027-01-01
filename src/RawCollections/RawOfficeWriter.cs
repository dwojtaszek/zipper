using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Zipper.RawCollections;

/// <summary>Editable OOXML and OpenDocument packages written from typed content (#1837).</summary>
internal static partial class RawOfficeWriter
{
    private static readonly XNamespace W = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace P = "http://schemas.openxmlformats.org/presentationml/2006/main";
    private static readonly XNamespace A = "http://schemas.openxmlformats.org/drawingml/2006/main";
    private static readonly XNamespace R = "http://schemas.openxmlformats.org/officeDocument/2006/relationships";
    private static readonly XNamespace Rels = "http://schemas.openxmlformats.org/package/2006/relationships";
    private static readonly XNamespace Types = "http://schemas.openxmlformats.org/package/2006/content-types";

    private static readonly XNamespace Presentation = "urn:oasis:names:tc:opendocument:xmlns:presentation:1.0";
    private static readonly XNamespace Office = "urn:oasis:names:tc:opendocument:xmlns:office:1.0";
    private static readonly XNamespace Text = "urn:oasis:names:tc:opendocument:xmlns:text:1.0";
    private static readonly XNamespace Table = "urn:oasis:names:tc:opendocument:xmlns:table:1.0";
    private static readonly XNamespace Draw = "urn:oasis:names:tc:opendocument:xmlns:drawing:1.0";
    private static readonly XNamespace Svg = "urn:oasis:names:tc:opendocument:xmlns:svg-compatible:1.0";
    private static readonly XNamespace Style = "urn:oasis:names:tc:opendocument:xmlns:style:1.0";
    private static readonly XNamespace Fo = "urn:oasis:names:tc:opendocument:xmlns:xsl-fo-compatible:1.0";
    private static readonly XNamespace Dc = "http://purl.org/dc/elements/1.1/";

    internal static byte[] Write(RawDocument document, string type) => type switch
    {
        "docx" => Docx(document),
        "xlsx" => Xlsx(document),
        "pptx" => Pptx(document),
        "odt" or "ods" or "odp" => Odf(document, type),
        _ => throw new ArgumentException($"No Office writer for '{type}'.", nameof(type)),
    };

    private static byte[] Docx(RawDocument document)
    {
        XElement Paragraph(string text, string? style = null)
        {
            string language = document.LanguageOf(text);
            return new(W + "p",
            style is null ? null : new XElement(W + "pPr", new XElement(W + "pStyle", new XAttribute(W + "val", style))),
            new XElement(W + "r",
                new XElement(W + "rPr", new XElement(W + "lang", new XAttribute(W + "val", language),
                    EastAsianRegion(language) is null ? null : new XAttribute(W + "eastAsia", language),
                    IsComplex(language) ? new XAttribute(W + "bidi", language) : null)),
                new XElement(W + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), text)));
        }

        var body = new XElement(W + "body", Paragraph(document.Title, "Heading1"), document.Paragraphs.Select(text => Paragraph(text)));
        if (document.Rows.Count > 0)
        {
            body.Add(new XElement(W + "tbl",
                new XElement(W + "tblPr", new XElement(W + "tblW", new XAttribute(W + "w", 0), new XAttribute(W + "type", "auto"))),
                new XElement(W + "tblGrid", document.Rows[0].Select(_ => new XElement(W + "gridCol", new XAttribute(W + "w", 2880)))),
                document.Rows.Select(row => new XElement(W + "tr", row.Select(cell => new XElement(W + "tc", Paragraph(Display(cell))))))));

            // A body may not end on a table: LibreOffice loops without end on one that does.
            body.Add(new XElement(W + "p"));
        }

        var styles = new XElement(W + "styles", new XAttribute(XNamespace.Xmlns + "w", W),
            new XElement(W + "style", new XAttribute(W + "type", "paragraph"), new XAttribute(W + "styleId", "Heading1"),
                new XElement(W + "name", new XAttribute(W + "val", "heading 1")),
                new XElement(W + "rPr", new XElement(W + "b"), new XElement(W + "sz", new XAttribute(W + "val", 32)))));

        const string main = "application/vnd.openxmlformats-officedocument.wordprocessingml.";
        return Package(document, "word/document.xml", main + "document.main+xml",
        [
            ("word/document.xml", new XElement(W + "document", new XAttribute(XNamespace.Xmlns + "w", W), body), null),
            ("word/styles.xml", styles, main + "styles+xml"),
            ("word/_rels/document.xml.rels", Relationships(("styles", "styles.xml")), null),
        ]);
    }

    private static byte[] Xlsx(RawDocument document)
    {
        static XElement Cell(int row, int column, RawCell cell)
        {
            var reference = new XAttribute("r", FormattableString.Invariant($"{(char)('A' + column)}{row}"));
            if (cell.Date is { } date)
            {
                return new XElement(S + "c", reference, new XAttribute("s", 3),
                    new XElement(S + "v", date.DayNumber - new DateOnly(1899, 12, 30).DayNumber));
            }

            if (cell.Number is not { } number)
            {
                // Inline text is never evaluated, so a leading "=" stays text.
                return new XElement(S + "c", reference, new XAttribute("t", "inlineStr"),
                    new XElement(S + "is", new XElement(S + "t", new XAttribute(XNamespace.Xml + "space", "preserve"), cell.Text)));
            }

            return new XElement(S + "c", reference, new XAttribute("s", IsRate(number) ? 1 : cell.Currency is null ? 2 : 4),
                cell.Formula is null ? null : new XElement(S + "f", cell.Formula),
                new XElement(S + "v", number.ToString(CultureInfo.InvariantCulture)));
        }

        // The table starts at A1 because its formulas name those cells.
        IEnumerable<IReadOnlyList<RawCell>> rows = document.Rows.Concat(
            document.Paragraphs.Prepend(document.Title).Select(text => (IReadOnlyList<RawCell>)[new RawCell(text, null, null)]));
        var sheet = new XElement(S + "worksheet",
            new XElement(S + "cols", new XElement(S + "col", new XAttribute("min", 1), new XAttribute("max", 2), new XAttribute("width", 24), new XAttribute("customWidth", 1))),
            new XElement(S + "sheetData", rows.Select((row, i) => new XElement(S + "row", new XAttribute("r", i + 1), row.Select((cell, c) => Cell(i + 1, c, cell))))));

        var workbook = new XElement(S + "workbook", new XAttribute(XNamespace.Xmlns + "r", R),
            new XElement(S + "sheets", new XElement(S + "sheet", new XAttribute("name", "Sheet1"), new XAttribute("sheetId", 1), new XAttribute(R + "id", "rId1"))));

        XElement Format(int numberFormat) => new(S + "xf", new XAttribute("numFmtId", numberFormat), new XAttribute("fontId", 0),
            new XAttribute("fillId", 0), new XAttribute("borderId", 0), new XAttribute("applyNumberFormat", numberFormat == 0 ? 0 : 1));
        string currency = document.Rows.SelectMany(row => row).Select(cell => cell.Currency).FirstOrDefault(code => code is not null) ?? "USD";
        XElement NumberFormat(int id, string code) => new(S + "numFmt", new XAttribute("numFmtId", id), new XAttribute("formatCode", code));
        var styles = new XElement(S + "styleSheet",
            new XElement(S + "numFmts", NumberFormat(164, "yyyy-mm-dd"), NumberFormat(165, $"\"{currency} \"#,##0.00")),
            new XElement(S + "fonts", new XElement(S + "font", new XElement(S + "sz", new XAttribute("val", 11)), new XElement(S + "name", new XAttribute("val", "Calibri")))),
            new XElement(S + "fills", new XElement(S + "fill", new XElement(S + "patternFill", new XAttribute("patternType", "none"))),
                new XElement(S + "fill", new XElement(S + "patternFill", new XAttribute("patternType", "gray125")))),
            new XElement(S + "borders", new XElement(S + "border")),
            new XElement(S + "cellStyleXfs", new XElement(S + "xf")),
            new XElement(S + "cellXfs", Format(0), Format(10), Format(4), Format(164), Format(165)));

        const string main = "application/vnd.openxmlformats-officedocument.spreadsheetml.";
        return Package(document, "xl/workbook.xml", main + "sheet.main+xml",
        [
            ("xl/workbook.xml", workbook, null),
            ("xl/worksheets/sheet1.xml", sheet, main + "worksheet+xml"),
            ("xl/styles.xml", styles, main + "styles+xml"),
            ("xl/_rels/workbook.xml.rels", Relationships(("worksheet", "worksheets/sheet1.xml"), ("styles", "styles.xml")), null),
        ]);
    }

    private static byte[] Pptx(RawDocument document)
    {
        static XElement Tree(params object?[] shapes) => new(P + "cSld", new XElement(P + "spTree",
            new XElement(P + "nvGrpSpPr", new XElement(P + "cNvPr", new XAttribute("id", 1), new XAttribute("name", string.Empty)), new XElement(P + "cNvGrpSpPr"), new XElement(P + "nvPr")),
            new XElement(P + "grpSpPr"),
            shapes));

        XElement Box(int id, string name, int y, int height, int size, IEnumerable<string> lines, bool notes = false) => new(P + "sp",
            new XElement(P + "nvSpPr", new XElement(P + "cNvPr", new XAttribute("id", id), new XAttribute("name", name)),
                new XElement(P + "cNvSpPr", notes ? null : new XAttribute("txBox", 1)),
                new XElement(P + "nvPr", notes ? new XElement(P + "ph", new XAttribute("type", "body"), new XAttribute("idx", 1)) : null)),
            new XElement(P + "spPr",
                new XElement(A + "xfrm", new XElement(A + "off", new XAttribute("x", 457200), new XAttribute("y", y)),
                    new XElement(A + "ext", new XAttribute("cx", 8229600), new XAttribute("cy", height))),
                new XElement(A + "prstGeom", new XAttribute("prst", "rect"), new XElement(A + "avLst"))),
            new XElement(P + "txBody", new XElement(A + "bodyPr", new XAttribute("wrap", "square")), new XElement(A + "lstStyle"),
                lines.Select(line => Line(line, size))));

        XElement Line(string text, int size) => new(A + "p", new XElement(A + "r",
            new XElement(A + "rPr", new XAttribute("lang", document.LanguageOf(text)), new XAttribute("sz", size)),
            new XElement(A + "t", text)));

        XElement SlideTable() => new(P + "graphicFrame",
            new XElement(P + "nvGraphicFramePr", new XElement(P + "cNvPr", new XAttribute("id", 3), new XAttribute("name", "Table")),
                new XElement(P + "cNvGraphicFramePr"), new XElement(P + "nvPr")),
            new XElement(P + "xfrm", new XElement(A + "off", new XAttribute("x", 457200), new XAttribute("y", 1828800)),
                new XElement(A + "ext", new XAttribute("cx", 8229600), new XAttribute("cy", 370840 * document.Rows.Count))),
            new XElement(A + "graphic", new XElement(A + "graphicData", new XAttribute("uri", "http://schemas.openxmlformats.org/drawingml/2006/table"),
                new XElement(A + "tbl", new XElement(A + "tblPr"),
                    new XElement(A + "tblGrid", document.Rows[0].Select(_ => new XElement(A + "gridCol", new XAttribute("w", 8229600 / document.Rows[0].Count)))),
                    document.Rows.Select(row => new XElement(A + "tr", new XAttribute("h", 370840), row.Select(cell => new XElement(A + "tc",
                        new XElement(A + "txBody", new XElement(A + "bodyPr"), new XElement(A + "lstStyle"), Line(Display(cell), 1800)),
                        new XElement(A + "tcPr")))))))));

        var namespaces = new object[] { new XAttribute(XNamespace.Xmlns + "a", A), new XAttribute(XNamespace.Xmlns + "r", R) };
        XElement Slide(XElement content) => new(P + "sld", namespaces, Tree(Box(2, "Title", 457200, 1143000, 3200, [document.Title]), content));
        List<XElement> slides = [Slide(Box(3, "Body", 1828800, 4114800, 1800, document.Paragraphs))];
        if (document.Rows.Count > 0)
        {
            slides.Add(Slide(SlideTable()));
        }
        var notes = new XElement(P + "notes", namespaces, Tree(Box(2, "Notes", 4343400, 4114800, 1200, document.Paragraphs, notes: true)));
        var layout = new XElement(P + "sldLayout", namespaces, new XAttribute("type", "blank"), Tree());
        XElement ColorMap() => new(P + "clrMap", "bg1 lt1 tx1 dk1 bg2 lt2 tx2 dk2 accent1 accent1 accent2 accent2 accent3 accent3 accent4 accent4 accent5 accent5 accent6 accent6 hlink hlink folHlink folHlink"
            .Split(' ').Chunk(2).Select(pair => new XAttribute(pair[0], pair[1])));
        var master = new XElement(P + "sldMaster", namespaces, Tree(), ColorMap(),
            new XElement(P + "sldLayoutIdLst", new XElement(P + "sldLayoutId", new XAttribute("id", 2147483649L), new XAttribute(R + "id", "rId1"))));
        var notesMaster = new XElement(P + "notesMaster", namespaces, Tree(), ColorMap());

        // Relationship ids: the slide master, the notes master, the theme, then the slides.
        var presentation = new XElement(P + "presentation", namespaces,
            new XElement(P + "sldMasterIdLst", new XElement(P + "sldMasterId", new XAttribute("id", 2147483648L), new XAttribute(R + "id", "rId1"))),
            new XElement(P + "notesMasterIdLst", new XElement(P + "notesMasterId", new XAttribute(R + "id", "rId2"))),
            new XElement(P + "sldIdLst", slides.Select((_, i) => new XElement(P + "sldId", new XAttribute("id", 256 + i), new XAttribute(R + "id", FormattableString.Invariant($"rId{i + 4}"))))),
            new XElement(P + "sldSz", new XAttribute("cx", 9144000), new XAttribute("cy", 6858000)),
            new XElement(P + "notesSz", new XAttribute("cx", 6858000), new XAttribute("cy", 9144000)));

        const string main = "application/vnd.openxmlformats-officedocument.presentationml.";
        const string theme = "application/vnd.openxmlformats-officedocument.theme+xml";
        var parts = new List<(string Path, XElement Xml, string? Type)>
        {
            ("ppt/presentation.xml", presentation, null),
            ("ppt/slideLayouts/slideLayout1.xml", layout, main + "slideLayout+xml"),
            ("ppt/slideMasters/slideMaster1.xml", master, main + "slideMaster+xml"),
            ("ppt/notesMasters/notesMaster1.xml", notesMaster, main + "notesMaster+xml"),
            ("ppt/notesSlides/notesSlide1.xml", notes, main + "notesSlide+xml"),
            ("ppt/theme/theme1.xml", Theme(), theme),
            ("ppt/theme/theme2.xml", Theme(), theme),
            ("ppt/_rels/presentation.xml.rels", Relationships(
            [
                ("slideMaster", "slideMasters/slideMaster1.xml"), ("notesMaster", "notesMasters/notesMaster1.xml"), ("theme", "theme/theme1.xml"),
                .. slides.Select((_, i) => ("slide", FormattableString.Invariant($"slides/slide{i + 1}.xml"))),
            ]), null),
            ("ppt/slideLayouts/_rels/slideLayout1.xml.rels", Relationships(("slideMaster", "../slideMasters/slideMaster1.xml")), null),
            ("ppt/slideMasters/_rels/slideMaster1.xml.rels", Relationships(("slideLayout", "../slideLayouts/slideLayout1.xml"), ("theme", "../theme/theme1.xml")), null),
            ("ppt/notesMasters/_rels/notesMaster1.xml.rels", Relationships(("theme", "../theme/theme2.xml")), null),
            ("ppt/notesSlides/_rels/notesSlide1.xml.rels", Relationships(
                ("notesMaster", "../notesMasters/notesMaster1.xml"), ("slide", FormattableString.Invariant($"../slides/slide{slides.Count}.xml"))), null),
        };
        for (var i = 0; i < slides.Count; i++)
        {
            (string, string) layoutLink = ("slideLayout", "../slideLayouts/slideLayout1.xml");
            parts.Add((FormattableString.Invariant($"ppt/slides/slide{i + 1}.xml"), slides[i], main + "slide+xml"));
            parts.Add((FormattableString.Invariant($"ppt/slides/_rels/slide{i + 1}.xml.rels"),
                i == slides.Count - 1 ? Relationships(layoutLink, ("notesSlide", "../notesSlides/notesSlide1.xml")) : Relationships(layoutLink), null));
        }

        return Package(document, "ppt/presentation.xml", main + "presentation.main+xml", parts);
    }

    // The smallest theme the schema allows: PowerPoint refuses a presentation without one.
    private static XElement Theme()
    {
        static XElement Solid() => new(A + "solidFill", new XElement(A + "schemeClr", new XAttribute("val", "phClr")));
        static XElement[] Three(Func<XElement> item) => [item(), item(), item()];
        var colors = "dk1:000000 lt1:FFFFFF dk2:1F2937 lt2:F3F4F6 accent1:2563EB accent2:DC2626 accent3:16A34A accent4:9333EA accent5:0891B2 accent6:EA580C hlink:1D4ED8 folHlink:7E22CE"
            .Split(' ').Select(entry => entry.Split(':'))
            .Select(pair => new XElement(A + pair[0], new XElement(A + "srgbClr", new XAttribute("val", pair[1]))));
        static XElement Font(string name) => new(A + name,
            new XElement(A + "latin", new XAttribute("typeface", "Calibri")),
            new XElement(A + "ea", new XAttribute("typeface", string.Empty)),
            new XElement(A + "cs", new XAttribute("typeface", string.Empty)));
        return new XElement(A + "theme", new XAttribute("name", "Office"),
            new XElement(A + "themeElements",
                new XElement(A + "clrScheme", new XAttribute("name", "Office"), colors),
                new XElement(A + "fontScheme", new XAttribute("name", "Office"), Font("majorFont"), Font("minorFont")),
                new XElement(A + "fmtScheme", new XAttribute("name", "Office"),
                    new XElement(A + "fillStyleLst", Three(Solid)),
                    new XElement(A + "lnStyleLst", Three(() => new XElement(A + "ln", Solid()))),
                    new XElement(A + "effectStyleLst", Three(() => new XElement(A + "effectStyle", new XElement(A + "effectLst")))),
                    new XElement(A + "bgFillStyleLst", Three(Solid)))));
    }

    private static byte[] Odf(RawDocument document, string type)
    {
        string Styled(string text) => string.Equals(document.LanguageOf(text), document.Language, StringComparison.Ordinal) ? "P" : "P2";
        XElement Paragraph(string text) => new(Text + "p", new XAttribute(Text + "style-name", Styled(text)), text);

        XElement Cell(RawCell cell)
        {
            string valueType = cell.Date is not null ? "date"
                : cell.Number is not { } value ? "string"
                : cell.Currency is not null ? "currency"
                : IsRate(value) ? "percentage" : "float";
            var element = new XElement(Table + "table-cell", new XAttribute(Office + "value-type", valueType));
            if (cell.Date is not null)
            {
                element.Add(new XAttribute(Office + "date-value", Display(cell)), new XAttribute(Table + "style-name", "D"));
            }

            if (cell.Number is { } number)
            {
                element.Add(new XAttribute(Office + "value", number.ToString(CultureInfo.InvariantCulture)));
                if (cell.Currency is { } code)
                {
                    element.Add(new XAttribute(Office + "currency", code), new XAttribute(Table + "style-name", "M"));
                }

                if (cell.Formula is { } formula)
                {
                    element.Add(new XAttribute(Table + "formula", "of:=" + CellReference.Replace(formula, "[.$0]")));
                }
            }

            element.Add(Paragraph(Display(cell)));
            return element;
        }

        XElement Grid(IEnumerable<IReadOnlyList<RawCell>> rows) => new(Table + "table", new XAttribute(Table + "name", "Sheet1"),
            new XElement(Table + "table-column", new XAttribute(Table + "number-columns-repeated", 2)),
            rows.Select(row => new XElement(Table + "table-row", row.Select(Cell))));

        XElement Frame(int y, int height, IEnumerable<string> lines, string? role = null) => new(Draw + "frame",
            role is null ? null : new XAttribute(Presentation + "class", role),
            new XAttribute(Svg + "x", "2cm"), new XAttribute(Svg + "y", FormattableString.Invariant($"{y}cm")),
            new XAttribute(Svg + "width", "24cm"), new XAttribute(Svg + "height", FormattableString.Invariant($"{height}cm")),
            new XElement(Draw + "text-box", lines.Select(Paragraph)));

        XElement TableFrame() => new(Draw + "frame",
            new XAttribute(Svg + "x", "2cm"), new XAttribute(Svg + "y", "5cm"), new XAttribute(Svg + "width", "24cm"), new XAttribute(Svg + "height", "12cm"),
            Grid(document.Rows));

        XElement Page(XElement content, int number, bool last) => new(Draw + "page",
            new XAttribute(Draw + "name", FormattableString.Invariant($"Slide {number}")), new XAttribute(Draw + "master-page-name", "Default"),
            Frame(1, 3, [document.Title]),
            content,
            last ? new XElement(Presentation + "notes", Frame(14, 6, document.Paragraphs, "notes")) : null);

        List<XElement> slides = [Frame(5, 12, document.Paragraphs)];
        if (type == "odp" && document.Rows.Count > 0)
        {
            slides.Add(TableFrame());
        }

        var (kind, body) = type switch
        {
            "odt" => ("text", new XElement(Office + "text",
                new XElement(Text + "h", new XAttribute(Text + "outline-level", 1), new XAttribute(Text + "style-name", "P"), document.Title),
                document.Paragraphs.Select(Paragraph),
                document.Rows.Count > 0 ? Grid(document.Rows) : null)),
            "ods" => ("spreadsheet", new XElement(Office + "spreadsheet", Grid(document.Rows.Concat(
                document.Paragraphs.Prepend(document.Title).Select(text => (IReadOnlyList<RawCell>)[new RawCell(text, null, null)]))))),
            _ => ("presentation", new XElement(Office + "presentation",
                slides.Select((slide, i) => Page(slide, i + 1, i == slides.Count - 1)))),
        };

        XNamespace number = "urn:oasis:names:tc:opendocument:xmlns:datastyle:1.0";
        XElement TextStyle(string name, string language) => new(Style + "style", new XAttribute(Style + "name", name), new XAttribute(Style + "family", "paragraph"),
            new XElement(Style + "text-properties", OdfLanguage(language)));
        XElement CellStyle(string name, string data) => new(Style + "style", new XAttribute(Style + "name", name), new XAttribute(Style + "family", "table-cell"),
            new XAttribute(Style + "data-style-name", data));
        XElement Part(string name, string length) => new(number + name, new XAttribute(number + "style", length));
        string symbol = document.Rows.SelectMany(row => row).Select(cell => cell.Currency).FirstOrDefault(code => code is not null) ?? "USD";
        var content = new XElement(Office + "document-content", new XAttribute(Office + "version", "1.3"),
            new XAttribute(XNamespace.Xmlns + "of", "urn:oasis:names:tc:opendocument:xmlns:of:1.2"),
            new XElement(Office + "automatic-styles",
                TextStyle("P", document.Language),
                document.Secondary is null ? null : TextStyle("P2", document.Secondary),
                new XElement(number + "date-style", new XAttribute(Style + "name", "ISO"),
                    Part("year", "long"), new XElement(number + "text", "-"), Part("month", "long"), new XElement(number + "text", "-"), Part("day", "long")),
                new XElement(number + "currency-style", new XAttribute(Style + "name", "Money"),
                    new XElement(number + "currency-symbol", symbol), new XElement(number + "text", " "),
                    new XElement(number + "number", new XAttribute(number + "decimal-places", 2), new XAttribute(number + "min-integer-digits", 1), new XAttribute(number + "grouping", "true"))),
                CellStyle("D", "ISO"),
                CellStyle("M", "Money")),
            new XElement(Office + "body", body));
        var meta = new XElement(Office + "document-meta", new XAttribute(Office + "version", "1.3"),
            new XElement(Office + "meta",
                new XElement(XName.Get("initial-creator", "urn:oasis:names:tc:opendocument:xmlns:meta:1.0"), document.Author),
                new XElement(Dc + "creator", document.LastModifiedBy),
                new XElement(XName.Get("creation-date", "urn:oasis:names:tc:opendocument:xmlns:meta:1.0"), Utc(document.Created)),
                new XElement(Dc + "date", Utc(document.Modified)),
                new XElement(Dc + "title", document.Title),
                new XElement(Dc + "language", document.Language)));
        var styles = new XElement(Office + "document-styles", new XAttribute(Office + "version", "1.3"),
            kind != "presentation" ? null : new object[]
            {
                new XElement(Office + "automatic-styles", new XElement(Style + "page-layout", new XAttribute(Style + "name", "L"),
                    new XElement(Style + "page-layout-properties", new XAttribute(Fo + "page-width", "28cm"), new XAttribute(Fo + "page-height", "21cm")))),
                new XElement(Office + "master-styles", new XElement(Style + "master-page", new XAttribute(Style + "name", "Default"), new XAttribute(Style + "page-layout-name", "L"))),
            });

        string mime = $"application/vnd.oasis.opendocument.{kind}";
        XNamespace m = "urn:oasis:names:tc:opendocument:xmlns:manifest:1.0";
        XElement Entry(string path, string media) => new(m + "file-entry", new XAttribute(m + "full-path", path), new XAttribute(m + "media-type", media));
        var manifest = new XElement(m + "manifest", new XAttribute(m + "version", "1.3"),
            Entry("/", mime), Entry("content.xml", "text/xml"), Entry("styles.xml", "text/xml"), Entry("meta.xml", "text/xml"));

        return Zip(archive =>
        {
            // ODF requires an uncompressed "mimetype" first.
            Add(archive, "mimetype", document.Modified, Encoding.ASCII.GetBytes(mime), CompressionLevel.NoCompression);
            Add(archive, "META-INF/manifest.xml", document.Modified, manifest);
            Add(archive, "content.xml", document.Modified, content);
            Add(archive, "styles.xml", document.Modified, styles);
            Add(archive, "meta.xml", document.Modified, meta);
        });
    }

    // OpenDocument and Office keep separate language slots for East Asian and complex scripts.
    private static string? EastAsianRegion(string language) => language switch
    {
        "zh-Hans" => "CN",
        "zh-Hant" => "TW",
        "ja" => "JP",
        "ko" => "KR",
        _ => null,
    };

    private static bool IsComplex(string language) => language is "th" or "hi" or "bn" or "ta";

    private static XAttribute[] OdfLanguage(string language)
    {
        string primary = language.Split('-')[0];
        if (EastAsianRegion(language) is { } region)
        {
            return [new(Style + "language-asian", primary), new(Style + "country-asian", region)];
        }

        return [new(IsComplex(language) ? Style + "language-complex" : Fo + "language", primary)];
    }

    private static byte[] Package(RawDocument document, string mainPart, string mainType, IReadOnlyList<(string Path, XElement Xml, string? Type)> parts)
    {
        XNamespace cp = "http://schemas.openxmlformats.org/package/2006/metadata/core-properties";
        XNamespace terms = "http://purl.org/dc/terms/";
        XNamespace xsi = "http://www.w3.org/2001/XMLSchema-instance";
        XElement Date(string name, DateTimeOffset at) => new(terms + name, new XAttribute(xsi + "type", "dcterms:W3CDTF"), Utc(at));
        var core = new XElement(cp + "coreProperties",
            new XAttribute(XNamespace.Xmlns + "cp", cp), new XAttribute(XNamespace.Xmlns + "dc", Dc),
            new XAttribute(XNamespace.Xmlns + "dcterms", terms), new XAttribute(XNamespace.Xmlns + "xsi", xsi),
            new XElement(Dc + "title", document.Title),
            new XElement(Dc + "creator", document.Author),
            new XElement(Dc + "language", document.Language),
            new XElement(cp + "lastModifiedBy", document.LastModifiedBy),
            Date("created", document.Created),
            Date("modified", document.Modified));

        XElement Override(string path, string type) => new(Types + "Override", new XAttribute("PartName", "/" + path), new XAttribute("ContentType", type));
        var types = new XElement(Types + "Types",
            new XElement(Types + "Default", new XAttribute("Extension", "rels"), new XAttribute("ContentType", "application/vnd.openxmlformats-package.relationships+xml")),
            new XElement(Types + "Default", new XAttribute("Extension", "xml"), new XAttribute("ContentType", "application/xml")),
            Override(mainPart, mainType),
            parts.Where(part => part.Type is not null).Select(part => Override(part.Path, part.Type!)),
            Override("docProps/core.xml", "application/vnd.openxmlformats-package.core-properties+xml"));
        var root = new XElement(Rels + "Relationships",
            Relationship(1, R.NamespaceName + "/officeDocument", mainPart),
            Relationship(2, Rels.NamespaceName + "/metadata/core-properties", "docProps/core.xml"));

        return Zip(archive =>
        {
            Add(archive, "[Content_Types].xml", document.Modified, types);
            Add(archive, "_rels/.rels", document.Modified, root);
            Add(archive, "docProps/core.xml", document.Modified, core);
            foreach (var (path, xml, _) in parts)
            {
                Add(archive, path, document.Modified, xml);
            }
        });
    }

    private static XElement Relationship(int id, string type, string target)
        => new(Rels + "Relationship", new XAttribute("Id", FormattableString.Invariant($"rId{id}")), new XAttribute("Type", type), new XAttribute("Target", target));

    private static XElement Relationships(params (string Kind, string Target)[] items)
        => new(Rels + "Relationships", items.Select((item, i) => Relationship(i + 1, $"{R.NamespaceName}/{item.Kind}", item.Target)));

    private static byte[] Zip(Action<ZipArchive> fill)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            fill(archive);
        }

        return buffer.ToArray();
    }

    private static void Add(ZipArchive archive, string path, DateTimeOffset stamp, XElement xml)
    {
        using var buffer = new MemoryStream();
        using (var writer = XmlWriter.Create(buffer, new XmlWriterSettings { Encoding = new UTF8Encoding(false) }))
        {
            new XDocument(new XDeclaration("1.0", "UTF-8", "yes"), xml).Save(writer);
        }

        Add(archive, path, stamp, buffer.ToArray(), CompressionLevel.Fastest);
    }

    private static void Add(ZipArchive archive, string path, DateTimeOffset stamp, byte[] bytes, CompressionLevel level)
    {
        var entry = archive.CreateEntry(path, level);
        entry.LastWriteTime = stamp;
        using var stream = entry.Open();
        stream.Write(bytes);
    }

    private static string Utc(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    // The only fractions among the generator's figures are rates.
    private static bool IsRate(decimal number) => number is > 0 and < 1;

    internal static string Display(RawCell cell) => cell.Date is { } date ? date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
        : cell.Number is not { } number ? cell.Text!
        : cell.Currency is { } code ? code + " " + number.ToString("#,##0.00", CultureInfo.InvariantCulture)
        : IsRate(number) ? (number * 100).ToString("0.##", CultureInfo.InvariantCulture) + "%"
        : number.ToString("#,##0.00", CultureInfo.InvariantCulture);

    [GeneratedRegex("[A-Z]+[0-9]+", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex CellReference { get; }
}
