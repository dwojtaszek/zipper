# Raw Collection text shaping experiment (#1848)

From the repository root with the pinned SDK, Python, Poppler and the four Noto Sans Regular TrueType files:

```sh
dotnet restore tests/raw-pdf --locked-mode
dotnet publish tests/raw-pdf -c Release -r linux-x64 --self-contained --no-restore
uv run --no-project --with fonttools==4.69.1 --with uharfbuzz==0.57.0 --with pymupdf==2.3 python tests/raw-pdf/verify.py tests/raw-pdf/bin/Release/net10.0/linux-x64/publish/RawPdf /usr/share/fonts/noto
```

Linux reference environment: Arch noto-fonts 1:2026.12.01-1 (OFL), Poppler 26.12.0. No fonts are redistributed here. The verifier prints the original file hashes and subset sizes. SixLabors.Fonts 1.0.0 (already transitive through ClosedXML) and PdfPig 0.1.15 are Apache-2.0. HarfBuzz and fontTools are external verification and preparation tools.

| File under the font directory | SHA-256 | Sample subset bytes |
|---|---|---:|
| NotoSansThai-Regular.ttf | 61cf814eec46b294d6ea4401ac295d0cecd5207bd2331dcc5a15e7301d30ee44 | 7,432 |
| NotoSansDevanagari-Regular.ttf | 4e3c66638958c3e2ab5d37f47a8deb89fffeb7be9985c665a519bbc7ba762313 | 13,964 |
| NotoSansBengali-Regular.ttf | b55c62ee531e3214da6c0701daecea89a52ba42db7d8206b92e6b51f397a3193 | 7,008 |
| NotoSansTamil-Regular.ttf | 3c0a186feb3c63c7f6d63e1511dcdc144e745ae09b98e217c83f3e317974f6f9 | 8,520 |

The managed trace compares glyph IDs and ink positions relative to a common baseline, rounded to one unit per 1,000 em units. All four samples matched HarfBuzz with retained glyph IDs. Renumbering shifted the second Devanagari glyph from x=259 to x=600. Compare the original and subset before comparing the managed engine.

The direct PdfPig path is a **negative control**. Give it original fonts because double subsetting failed in TrueTypeGlyphTableSubsetter. Poppler and MuPDF recovered the text, but Hindi used six glyphs instead of five and Tamil five instead of four. Only trailer IDs differed on replay. The verifier checks this difference diagnostically. These tiny subsets do not establish production font size or complete language coverage.

## Positioned Type 0 control

The same run creates a second PDF using the managed positions and prepared TrueType metrics. Both runs must match byte for byte, including metadata. The test checks MuPDF glyph IDs and relative positions against HarfBuzz, renders each line to detect blanks, and requires exact logical text in both Poppler and MuPDF. It also checks the +05:30 creation timestamp.

The Linux run produced 43,430 bytes for four words. The fixture uses explicit logical mappings for the Hindi and Tamil clusters, embedded CIDFontType2 subsets, ToUnicode and ActualText. It demonstrates a rendering path for these reviewed spans only. It cannot map arbitrary user text. General cluster mapping, native-language visual review, wrapping, full CJK sets, overflow, the production font budget and native host runs remain open.

## Missing outline control

The verifier pins the four input hashes above and HarfBuzz 15.0.0. It uses
left-to-right shaping with default OpenType features and explicit script
and language pairs Thai/th, Deva/hi, Beng/bn and Taml/ta. A different Thai
font failed the hash check before subsetting.

For these four words every visible glyph must have an outline in the
embedded font. The mutation blanks the first Thai glyph in the embedded
TrueType stream. Poppler and MuPDF still extracted the complete text and
the pixels changed. The verifier rejected that specific empty outline.
This check is scoped to the four words because whitespace can legitimately
have no contours.

## Font budget measurement

```sh
uv run --no-project --with fonttools==4.69.1 python tests/raw-pdf/font_budget.py /usr/share/fonts/noto /usr/share/fonts/noto-cjk
```

The corpus does not exist yet, so the script subsets fixed repertoires:
Unicode blocks for the alphabetic and Indic fonts, and the GB2312, Big5,
EUC-JP and EUC-KR double-byte repertoires for the four CJK faces. Linux
reference input is Arch noto-fonts-cjk 20240730-1. The installed CJK faces
have CFF outlines, so the script converts each subset to TrueType.

| Face | Bytes | Deflated |
|---|---:|---:|
| Latin, Greek, Cyrillic | 189,172 | 90,678 |
| Thai | 33,156 | 17,105 |
| Devanagari | 195,392 | 74,920 |
| Bengali | 123,588 | 61,874 |
| Tamil | 59,120 | 28,779 |
| CJK SC | 4,023,476 | 2,375,714 |
| CJK TC | 9,810,808 | 5,537,663 |
| CJK JP | 4,791,644 | 2,723,070 |
| CJK KR | 3,999,424 | 2,256,371 |
| **Total** | **23,225,780** | **13,166,174** |

There is no size cap and binary growth is accepted (maintainer decision,
2027-01-01). Glyph coverage must not be dropped to save size.
The coverage gate checks a few stress characters per face and rejects a
Thai subset with one glyph removed.

## Converted CJK outlines

```sh
uv run --no-project --with fonttools==4.69.1 --with freetype-py==2.5.1 python tests/raw-pdf/cjk_render.py /usr/share/fonts/noto /usr/share/fonts/noto-cjk
```

FreeType renders every 25th repertoire character and the stress characters at
96 px from the CFF subset and the TrueType conversion. Between 294 and 561
glyphs per face matched within four pixels differing by more than 64 gray
levels. The bound was set after observing at most one edge pixel per glyph. A
wrong glyph differed in at least 356 pixels. The first run found U+3033
shifted by 190 pixels because the conversion kept CFF side bearings. MuPDF
drew the CID-keyed CFF subset blank, so it is not used as the reference. No
native-language review or rendering inside a PDF has been done.

## Shipped shaped fonts

`build_fonts.py` shapes every CJK, Thai and Indic run of the localization packs with HarfBuzz, splits
Thai by dictionary word, and writes the subset fonts and `shaped.json` to `src/RawCollections/Fonts`.
The product runtime stays managed and looks runs up in that table. Rerun the script after any pack
change. `RawLanguageTests.EverySupportedLanguage_HasAPack_ThatPdfCanDraw` fails until you do.
