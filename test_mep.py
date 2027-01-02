"""Synthetic regression cases with no project drawings or GPU dependency."""
import csv
import base64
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
    def test_model_file_selection_does_not_modify_source_or_active_model(self):
        with tempfile.TemporaryDirectory() as tmp, patch.dict(os.environ,BOQ_MODEL_HOME=tmp), \
                patch('mep.subprocess.run',side_effect=OSError('No device')):
            home = Path(tmp)
            folder = home/'sheets'
            folder.mkdir()
            with pdf.open() as doc:
                page = doc.new_page()
                page.draw_line((10,50),(200,50))
                annot = page.add_polyline_annot([(10,50),(200,50)])
                annot.set_info(subject='Oxygen')
                annot.update()
                doc.save(folder/'included.pdf')
            excluded = folder/'excluded.pdf'
            excluded.write_bytes(b'Not a PDF')
            run = home/('a'*32)
            run.mkdir()
            (run/'input.json').write_text(json.dumps(dict(files=['included.pdf'])))
            mep.run_training(folder,run)
            self.assertEqual(mep.library(run.name)['files'],['included.pdf'])
            self.assertFalse((home/'active.txt').exists())
            self.assertEqual(excluded.read_bytes(),b'Not a PDF')
            with self.assertRaises(ValueError):
                mep.read_model('../other')

    def test_image_worker_unavailable_retries_on_cpu(self):
        notices = []
        images = mep.Images(notices.append)
        gray = np.zeros((96,96),np.uint8)
        gray[14:30,16:24] = 255
        marks = [dict(subject='Fan',line=False,coords=box)
                 for box in ([0,0,48,48],[48,48,96,96])]
        with pdf.open() as doc, patch('gpu_images.subprocess.Popen',side_effect=OSError()) as start:
            page = doc.new_page()
            expected = dict(mep.extract(page,marks,{},(gray,1)))
            actual = dict(mep.extract(page,marks,{},(gray,1),images))
            self.assertEqual(actual,expected)
            self.assertEqual(len(actual),1)
            templates = list(actual.values())
            with patch('mep.symbol_image',return_value=(gray,1)):
                matches = list(mep.detect_symbols(page,templates,images=images))
                self.assertTrue(matches)
                self.assertEqual(matches,list(mep.detect_symbols(page,templates)))
            start.assert_called_once()
        self.assertEqual(len(notices),2)
        self.assertTrue(all('CPU fallback' in label for label in notices))
        self.assertTrue(all('No device' in label for label in notices))

    def test_worker_reports_setup_failure_before_upload(self):
        from unittest.mock import Mock
        proc = Mock()
        proc.stdout.readline.return_value = b'{"error":"Missing OpenCL driver"}\n'
        notices = []
        images = mep.Images(notices.append)
        with patch('gpu_images.subprocess.Popen',return_value=proc):
            images.request('sheet',np.zeros((64,64),np.uint8))
            images.status('Matching symbols')
        proc.stdin.write.assert_not_called()
        self.assertIn('Missing OpenCL driver',notices[0])

    def test_trace_progress_is_monotone_and_can_cancel(self):
        model = dict(routes={'L':dict(kind='line',subject='Pipe',system='Water')},
                     templates=[],feedback={})
        progress = []
        def notify(message,done,total):
            progress.append(done/total)
        lines = {'L':[(0,0,20,0)]}
        list(mep.trace(None,lines,model,notify=notify))
        self.assertEqual(progress,sorted(progress))
        self.assertEqual(progress[-1],1)
        def cancel(*args):
            raise RuntimeError('Cancelled')
        with self.assertRaisesRegex(RuntimeError,'Cancelled'):
            list(mep.trace(None,lines,model,notify=cancel))

    def test_sheet_reused_for_all_rotations(self):
        from unittest.mock import Mock
        images = Mock()
        images.request.side_effect = [None,[(3,5,.95)],[],[],[]]
        patch_data = np.zeros((48,48),np.uint8)
        patch_data[2:12,4:20] = 255
        template = dict(subject='Fan',size=[48,48],rejected=False,
                        patch=base64.b64encode(patch_data.tobytes()).decode())
        with patch('mep.symbol_image',return_value=(np.zeros((96,96),np.uint8),1)):
            found = list(mep.detect_symbols(None,[template],images=images))
        self.assertEqual(found,[('Fan',[3,5,51,53],.95)])
        self.assertEqual([call.args[0] for call in images.request.call_args_list],
                         ['sheet']+['match']*4)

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
            # Removing one input retains reviews linked to a different source.
            previous = home/run/'model'/'mep.json'
            model = json.loads(previous.read_text())
            review = next(iter(model['feedback'].values()))
            model['files'] = ['clinic.pdf','removed.pdf']
            model['feedback']['removed'] = dict(review,review_source=str(source/'removed.pdf'))
            previous.write_text(json.dumps(model))
            revised = home/('d'*32)
            revised.mkdir()
            (revised/'input.json').write_text(json.dumps(dict(previous=run,files=['clinic.pdf'])))
            mep.run_training(source,revised)
            self.assertEqual(len(mep.read_model(revised.name)['feedback']),1)
            self.assertNotIn('removed',mep.read_model(revised.name)['feedback'])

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
