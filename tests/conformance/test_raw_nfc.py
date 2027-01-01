"""M0 control for #1848: fragment rule that keeps assembled text in NFC.

The published runtime cannot normalize (invariant globalization), so validated
fragments must stay NFC when joined without further normalization.
"""

import sys
import unicodedata
import unittest

HANGUL_L = range(0x1100, 0x1113)
HANGUL_LV = range(0xAC00, 0xD7A4, 28)
HANGUL_TRAILING = [*range(0x1161, 0x1176), *range(0x11A8, 0x11C3)]


def nfc(text):
    return unicodedata.normalize("NFC", text)


def composition_pairs():
    for code in range(sys.maxunicode + 1):
        parts = unicodedata.decomposition(chr(code)).split()
        if len(parts) == 2 and not parts[0].startswith("<"):
            first, second = (chr(int(part, 16)) for part in parts)
            if nfc(first + second) == chr(code):
                yield first, second


PAIRS = list(composition_pairs())
TRAILING = {second for _, second in PAIRS} | set(map(chr, HANGUL_TRAILING))
LEADING = {first for first, _ in PAIRS} | set(map(chr, [*HANGUL_L, *HANGUL_LV]))


def safe_fragment(text):
    """True when the text is NFC and cannot change whatever precedes it."""
    if nfc(text) != text:
        return False
    if not text:
        return True
    head = unicodedata.normalize("NFD", text)[0]
    return not unicodedata.combining(head) and head not in TRAILING


class RawNfcBoundaryTests(unittest.TestCase):
    def test_unsafe_joins_are_rejected(self):
        for left, right in (
            ("Cafe", "\u0301"),
            ("\u1100", "\u1161"),
            ("\uac00", "\u11a8"),
            ("\u09c7", "\u09be"),
            ("\u304b", "\u3099"),
        ):
            with self.subTest(right=f"U+{ord(right):04X}"):
                self.assertNotEqual(nfc(left + right), left + right)
                self.assertFalse(safe_fragment(right))

    def test_decomposed_fragment_is_rejected(self):
        self.assertFalse(safe_fragment("Cafe\u0301"))

    def test_accepted_registry_heads_never_change_a_preceding_character(self):
        blocks = (
            (0x20, 0x24F),
            (0x370, 0x4FF),
            (0x900, 0xBFF),
            (0xE00, 0xE7F),
            (0x1E00, 0x1EFF),
            (0x3040, 0x30FF),
            (0x4E00, 0x4EFF),
            (0xAC00, 0xACFF),
        )
        heads = [
            chr(code)
            for first, last in blocks
            for code in range(first, last + 1)
            if unicodedata.category(chr(code)) != "Cn" and safe_fragment(chr(code))
        ]
        for left in LEADING:
            left = nfc(left)
            for head in heads:
                if not unicodedata.is_normalized("NFC", left + head):
                    self.fail(f"U+{ord(left):04X} + U+{ord(head):04X} changed")

    def test_registry_fragments_are_accepted(self):
        for text in (
            "Café",
            "Łódź",
            "Αθήνα",
            "Москва",
            "เก้า",
            "हिन्दी",
            "বাংলা",
            "தமிழ்",
            "東京",
            "한국",
            "Đặng",
            "-R17.pdf",
            "",
        ):
            with self.subTest(text=text):
                self.assertTrue(safe_fragment(text))


if __name__ == "__main__":
    unittest.main()
