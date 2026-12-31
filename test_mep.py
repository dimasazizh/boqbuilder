"""Synthetic regression cases with no project drawings or GPU dependency."""
import csv
import json
import os
from pathlib import Path
import tempfile
import unittest
from unittest.mock import patch

import numpy as np
import pymupdf as pdf

import mep


class MepTests(unittest.TestCase):
    def test_single_arbitrary_sheet_and_feedback(self):
        with tempfile.TemporaryDirectory() as tmp, patch.dict(os.environ,BOQ_MODEL_HOME=tmp), \
                patch('mep.subprocess.run',side_effect=OSError('No device')):
            home = Path(tmp)
            source = home/'plans'
            source.mkdir()
            plan = source/'clinic.pdf'
            with pdf.open() as doc:
                page = doc.new_page(width=510,height=330)
                page.draw_line((10,50),(200,50))
                page.draw_line((10,100),(200,100))
                annot = page.add_polyline_annot([(10,50),(200,50)])
                annot.set_info(subject='Oxygen')
                annot.update()
                doc.save(plan)
            run = 'b'*32
            mep.run_training(source,home/run)
            (home/'active.txt').write_text(run)
            with pdf.open(plan) as doc:
                page = doc[0]
                lines = mep.training_lines(page)
                marks = list(mep.trace(page,lines,mep.read_model()))
                self.assertEqual([v[0] for v in marks],['Oxygen','Oxygen'])
                name,line,coords,_,layer = marks[0]
                rejected = dict(subject=name,line=line,coords=coords,layer=layer,status='Rejected')
                self.assertEqual(mep.learn_selected(page,[rejected],lines),1)
                self.assertEqual(len(list(mep.trace(page,lines,mep.read_model()))),1)
            mep.run_training(source,home/('c'*32))
            other = json.loads((home/('c'*32)/'model'/'mep.json').read_text())
            self.assertEqual(len(other['feedback']),1)

    def test_cpu_fallback(self):
        with tempfile.TemporaryDirectory() as tmp, patch('mep.subprocess.run',side_effect=OSError()):
            result = mep.fit([np.array([[1,3],[3,7]],np.float32)],Path(tmp))
            np.testing.assert_allclose(result,[[2,5]])
            self.assertFalse(list(Path(tmp).glob('*.npy')))

    def test_junctions(self):
        self.assertEqual(list(mep.network([(0,0,20,0),(10,0,10,20)])),[('Tee',10,0)])
        self.assertFalse(list(mep.network([(0,0,20,0),(10,-10,10,20)])))

    def test_schedule_and_rejections(self):
        with tempfile.TemporaryDirectory() as tmp, patch('mep.read_model',return_value={'schedule':{'Fan':2,'Lamp':4}}):
            target = Path(tmp)/'report.csv'
            fan = dict(subject='Fan',line=False,coords=[1,2,3,4])
            mep.boq(target,[dict(marks=[fan,dict(fan,status='Rejected')])],True)
            with target.open(encoding='utf-8-sig') as src:
                rows = list(csv.DictReader(src,delimiter=';'))
            self.assertEqual([r['Difference'] for r in rows],['-1','-4'])
