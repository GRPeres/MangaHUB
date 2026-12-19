import unittest
from unittest.mock import patch
import numpy as np
from engine import group, region, classify, bubble_ids, join_words, is_effect, non_story, detector_size, read_line
from server import Worker


class LabTests(unittest.TestCase):
    def test_vertical_direction_requires_decisive_recognition(self):
        from engine import vertical_direction
        crop = np.zeros((100, 20, 3), np.uint8)
        with patch('engine.recognize', return_value=('Hello', .95)) as read:
            self.assertEqual(vertical_direction(None, None, crop, '??', .4), ('Hello', .95, -90))
            self.assertEqual(read.call_args.args[2].shape, (20, 100, 3))
            self.assertEqual(vertical_direction(None, None, crop, 'World', .91), ('World', .91, 0))
        with patch('engine.recognize', return_value=('?', .54)):
            self.assertEqual(vertical_direction(None, None, crop, 'World', .94), ('World', .94, 90))

    def test_detector_uses_spare_portrait_pixels_within_budget(self):
        self.assertGreater(detector_size(940, 1400)[1], 960)
        for w, h in [(960,960), (1010,1070), (4000,1200), (320,500), (500,1700)]:
            a, b = detector_size(w,h)
            self.assertLessEqual(a*b, 960**2)
            self.assertEqual((a%32,b%32), (0,0))

    def test_contrast_retry_is_bounded_and_requires_improvement(self):
        crop = np.full((20,60,3), 170, np.uint8)
        with patch('engine.recognize', side_effect=[('Hello',.92), ('',0), ('OK',.93),
                                                   ('No',.73), ('XX',.75), ('',0)]) as rec:
            self.assertEqual(read_line(None,None,crop,True), ('Hello',.92,False))
            self.assertEqual(read_line(None,None,crop,True), ('OK',.93,True))
            self.assertEqual(read_line(None,None,crop,True), ('No',.73,True))
            self.assertEqual(read_line(None,None,crop,False), ('',0,False))
            self.assertEqual(rec.call_count, 6)

    def test_tinted_bubbles(self):
        for shade in (185, 65):
            image = np.full((300,300,3),128,np.uint8)
            image[30:100,30:130] = shade
            owners = bubble_ids(image, [((40,40,80,20),), ((40,70,80,20),)])
            self.assertIsNotNone(owners[0])
            self.assertEqual(*owners)

    def test_non_story_material(self):
        edge = [.5,.96,.03,.02]
        for label in ['MyleneScans','SCANS','Translator\nName','原作：Name']:
            self.assertEqual('credits', non_story(label, edge, False))
        self.assertEqual('watermark', non_story('discord.gg/abc', edge, False))
        self.assertEqual('page-number', non_story('42', edge, False))
        self.assertIsNone(non_story('42', [.4,.5,.03,.02], False))
        self.assertIsNone(non_story('42', edge, True))
        for speech in ['No!', 'Credits are due', 'He scans', 'I need credits']:
            self.assertIsNone(non_story(speech, edge, False))

    def test_preserve_artwork_not_short_speech(self):
        poly = np.array([[0,0],[144,0],[144,93],[0,93]])
        line = ((419,745,144,93), '5m', .16, poly)
        self.assertTrue(is_effect(line, None, 'en', 836))
        self.assertFalse(is_effect(line, (False, 1), 'en', 836))
        for word in ('No!', 'OK', 'Awah!'):
            self.assertFalse(is_effect((line[0], word, .96, poly), None, 'en', 836))
            self.assertEqual(classify(word, .96, 1), 'dialogue')
        kana = (line[0], 'ザワザワ', .95, poly)
        self.assertTrue(is_effect(kana, None, 'en', 836))
        self.assertFalse(is_effect(kana, None, 'ja', 836))
        rotated = np.array([[0,0],[20,20],[15,25],[-5,5]])
        self.assertTrue(is_effect(((0,0,25,25), '?', .4, rotated), None, 'en', 836))

    def test_adjacent_bubbles_keep_separate_lines(self):
        for background in (0,255):
            image = np.full((400,400,3),background,np.uint8)
            image[20:65,30:130] = 255-background
            image[67:112,30:130] = 255-background
            lines = [((40,34,80,30),), ((40,68,80,30),)]
            owners = bubble_ids(image,lines)
            self.assertNotIn(None,owners)
            self.assertNotEqual(*owners)
            self.assertEqual(len(group(lines,True,owners)),2)

    def test_connected_lobes_split_only_at_narrow_empty_neck(self):
        for shade in (0,255):
            for horizontal in (False,True):
                for neck in (12,80):
                    image = np.full((400,400,3),128,np.uint8)
                    image[40:90,60:160] = shade
                    image[98:148,60:160] = shade
                    image[90:98,110-neck//2:110+neck//2] = shade
                    lines = [((80,54,60,35),), ((85,99,60,35),)]
                    if horizontal:
                        image = image.transpose(1,0,2).copy()
                        lines = [((54,80,35,60),), ((99,80,35,60),)]
                    owners = bubble_ids(image,lines)
                    self.assertNotIn(None,owners)
                    self.assertEqual(owners[0]!=owners[1], neck==12)
                    groups = group(lines,True,owners)
                    self.assertEqual(len(groups),2 if neck==12 else 1)
                    if neck==12:
                        self.assertEqual(groups[0][0],lines[1 if horizontal else 0])

    def test_overlapping_line_padding_and_connected_lobes(self):
        lines = [((200,10,120,30),), ((210,27,95,30),), ((20,90,100,20),), ((180,124,100,24),)]
        groups = group(lines,True,[1,1,2,1])
        self.assertEqual(groups,[lines[:2],[lines[3]],[lines[2]]])

    def test_same_row_across_old_grid_boundary(self):
        lines = [((10,49,80,18),), ((150,53,80,18),)]
        self.assertEqual(group(lines,True),[[lines[1]],[lines[0]]])
        self.assertEqual(group(lines,False),[[lines[0]],[lines[1]]])

    def test_join_only_with_shared_enclosure(self):
        def word(x):
            return ((x,10,30,15),'',0,np.array([[x,10],[x+30,10],[x+30,25],[x,25]]))
        lines = [word(42),word(10)]
        self.assertEqual(join_words(lines,[1,1])[0][0][0],(10,10,62,15))
        for ids in ([1,2],[None,None]):
            self.assertEqual(len(join_words(lines,ids)[0]),2)

    def test_lines_and_order(self):
        lines = [((20,10,50,12),), ((20,24,50,12),), ((180,10,50,12),)]
        self.assertEqual([len(g) for g in group(lines,False)], [2,1])
        self.assertEqual([len(g) for g in group(lines,True)], [1,2])

    def test_normalized_polygon(self):
        poly = np.array([[10,20],[30,20],[30,60],[10,60]])
        line = ((10,20,20,40),'hello',.94,poly)
        value = region(1,[line],100,200,False)
        np.testing.assert_allclose(value['bounds'],[.1,.1,.2,.2])
        self.assertEqual(classify('hello',.15,1),'uncertain')

    def test_worker_recovers(self):
        worker=Worker()
        try:
            self.assertEqual(worker.run(b'bad','en','small')[0],422)
            worker.process.kill()
            worker.process.join()
            self.assertEqual(worker.run(b'bad','en','small')[0],422)
        finally:
            worker.stop()


if __name__ == '__main__':
    unittest.main()
