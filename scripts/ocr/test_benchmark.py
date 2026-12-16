import unittest
from benchmark import assess, build_panel, gate, similarity, summary


class BenchmarkTests(unittest.TestCase):
    def test_dialogue_selection_ignores_repeats_and_credits(self):
        chapters = [dict(language='en', engines=['small'], series=i, pages=20, id=str(i),
                         quality='original', archived=False) for i in range(4)]
        seen = []
        def probe(chapter, index):
            seen.append((chapter, index))
            texts = ['A distinct sentence ' + str(i) for i in range(5)]
            if len(seen) == 1:
                texts += texts[:1] * 8
            if len(seen) == 2:
                texts.append('Translated by team')
            return dict(output=dict(regions=[dict(type='dialogue', text=t) for t in texts]))
        panel = build_panel(chapters, 'en', 'small', 2, probe)
        self.assertEqual(4, len(seen))
        self.assertTrue(all(4 <= index < 16 for _, index in seen))
        self.assertEqual(seen[2:], [(p['chapter'], p['index']) for p in panel])
        self.assertEqual(2, len({p['chapter'] for p in panel}))
        seen.clear()
        def blank(chapter, index):
            seen.append((chapter, index))
            return dict(output=dict(regions=[]))
        with self.assertRaisesRegex(ValueError, 'sampling limit'):
            build_panel(chapters, 'en', 'small', 1, blank)
        self.assertEqual(6, len(seen))

    def test_gate_does_not_pass_without_evidence(self):
        self.assertTrue(gate([], 'en', 'small'))
        sample = dict(language='en', engine='small', quality='original', pages=30,
                      recall=.95, precision=.95, placement=.95, accuracy=.95, order=.9,
                      speechRetained=.95, effectCount=20, effectLeakage=0, warmMs=5000, peakMiB=767)
        self.assertFalse(gate([sample], 'en', 'small'))
        for change in [dict(pages=29), dict(effectCount=19), dict(speechRetained=None),
                       dict(effectLeakage=.01), dict(warmMs=5001), dict(peakMiB=768)]:
            self.assertTrue(gate([sample | change], 'en', 'small'))

    def test_panel_is_reproducible(self):
        chapters = [dict(language='en', engines=['small'], series=i//2, pages=10, id=str(i),
                         quality='original', archived=i%2 == 0) for i in range(12)]
        panel = build_panel(chapters, 'en', 'small', 4)
        self.assertEqual(panel, build_panel(reversed(chapters), 'en', 'small', 4))
        self.assertEqual(4, len({int(p['chapter'])//2 for p in panel}))
        self.assertEqual({True,False}, {p['archived'] for p in panel})

    def test_translation_coverage_and_review_flags(self):
        page = dict(pageIndex=2)
        result = dict(page=page, output=dict(regions=[
            dict(id=3, type='dialogue', text='Wait 5 minutes'),
            dict(id=4, type='effect', text='BAM')]))
        line = dict(page=2, id=3, translation='Espere 7 minutos')
        batch = dict(lines=[line], pages=[page], inputTokens=11, outputTokens=7, images=0, elapsedMs=31)
        metrics = assess(result, batch, {})
        self.assertEqual(metrics['numberFlags'], [3])
        skip = line | dict(translation='', skipReason='unreadable')
        recovery = assess(result, batch | dict(lines=[skip], textFallback=True), {'3':'Wait'})
        self.assertEqual(recovery['overlaps'], [0])
        totals = summary([dict(recovery, quality='original', mode='image')])[0]
        self.assertEqual(totals['translationCoverage'], 0)
        self.assertEqual(totals['textFallbacks'], 1)
        self.assertEqual(totals['skipped'], 1)
        self.assertEqual(metrics['overlaps'], [])
        for lines in [[], [line,line], [line | dict(id=4)], [line | dict(page=1)]]:
            with self.assertRaises(ValueError):
                assess(result, batch | dict(lines=lines), {})
        self.assertEqual(similarity(' Sim!', 'SIM! '), 1)
        totals = summary([dict(mode='text', quality='original', **metrics),
                          dict(mode='text', quality='original', error='timeout')])[0]
        self.assertEqual(totals['failed'], 1)
        self.assertEqual(totals['reportedTokens'], 18)
        self.assertIsNone(totals['wordingF1'])
