"""Unit tests for Generative AI conformance claim verification."""

import unittest

from genai_claims import verify_genai


def _eml(item_class, prompt_id, cited):
    return (
        f'X-AI-Item-Class: {item_class}\r\n'
        f'X-AI-Prompt-Id: {prompt_id}\r\n'
        f'X-AI-Cited-DocIds: {cited}\r\n'
        f'From: a@example.invalid\r\nTo: b@example.invalid\r\nSubject: AI\r\n\r\nBody\r\n'
    ).encode('utf-8')


class GenAiClaimsTests(unittest.TestCase):
    def _dat(self, doc_id):
        return f'\ufeffþDOCIDþ\r\nþ{doc_id}þ\r\n'.encode('utf-8')

    def test_copilot_citation_passes(self):
        files = {
            'family.dat': self._dat('GND1'),
            'interaction_01.eml': _eml('IPM.SkypeTeams.Message.Copilot.BizChat', 'P1', 'GND1'),
        }
        verify_genai('genai-copilot-citation-family', 42, files, {
            'itemClass': 'IPM.SkypeTeams.Message.Copilot.BizChat',
            'citedDocIds': ['GND1'],
            'spilledCount': 0,
            'exceedsPurgeCap': False,
        })

    def test_spillage_over_10_passes(self):
        files = {'family.dat': self._dat('GND1')}
        for i in range(1, 13):
            files[f'interaction_{i:02d}.eml'] = _eml('IPM.SkypeTeams.Message.Copilot.BizChat', f'P{i}', 'GND1')
        verify_genai('genai-privilege-spillage-purge-10-cap', 42, files, {
            'itemClass': 'IPM.SkypeTeams.Message.Copilot.BizChat',
            'citedDocIds': ['GND1'],
            'spilledCount': 12,
            'exceedsPurgeCap': True,
        })


if __name__ == '__main__':
    unittest.main()
