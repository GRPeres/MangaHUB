import unittest
import numpy as np
from engine import group, region, classify
from server import Worker


class LabTests(unittest.TestCase):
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
