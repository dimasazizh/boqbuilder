import tempfile
import unittest
from takeoff import pdf, symbols, centers, export, export_sheets, Path, csv, grid_scale
from sizing import fields, assign, propagate, join_pipes, split_tees, pipe_routes, PIPE_LAYERS


class TakeoffTests(unittest.TestCase):
    def test_independent_formats_and_mixed_multipage_export(self):
        with tempfile.TemporaryDirectory() as folder, pdf.open() as doc:
            for _ in range(3):
                doc.new_page()
            def sheet(number,subject):
                return (number,[(subject,True,(12,12,84,12))],(100,100),{},2,{}, {})
            sheets = [sheet(0,'SAD : 350x250'),sheet(2,'CHWS/R 40')]
            target = Path(folder)/'both.pdf'
            report = target.with_suffix('.csv')
            export_sheets(doc,sheets,target,None,True)
            self.assertFalse(report.exists())
            with pdf.open(target) as saved:
                self.assertEqual(len(saved),3)
                self.assertEqual([len(list(p.annots())) for p in saved],[1,0,1])
                from revu import schema
                columns = schema(saved,[s[1][0] for s in sheets])
                self.assertIn('Diameter',columns)
                self.assertIn('Duct Area',columns)
            self.assertFalse(any(list(p.annots()) for p in doc))
            export_sheets(doc,sheets,None,report,True)
            with report.open(encoding='utf-8-sig') as stream:
                rows = list(csv.reader(stream,delimiter=';'))
                self.assertEqual([row[3] for row in rows[1:]],['1','3'])
            single = Path(folder)/'p3.pdf'
            export_sheets(doc,[sheets[1]],single,single.with_suffix('.csv'),False)
            with pdf.open(single) as saved:
                self.assertEqual(len(saved),1)
                page = saved[0]
                self.assertEqual(page.first_annot.info['subject'],'CHWS/R 40')

    def test_training_folder_and_activation(self):
        import learn
        from unittest.mock import patch
        with tempfile.TemporaryDirectory() as tmp, patch.object(learn,'INPUT',Path(tmp)), patch.dict(
                'os.environ',{'BOQ_MODEL_HOME':tmp}):
            folder = Path(tmp)
            source = folder/'Project Duct #214.pdf'
            source.touch()
            self.assertEqual(learn.drawing('Duct',214),source)
            with self.assertRaises(ValueError):
                learn.drawing('Pipe',219)
            run = 'a'*32
            model = folder/run/'model'
            model.mkdir(parents=True)
            self.assertNotEqual(learn.active_model(),model)
            (folder/'active.txt').write_text(run)
            self.assertEqual(learn.active_model(),model)

    def test_polygon_and_count_export(self):
        with tempfile.TemporaryDirectory() as folder, pdf.open() as doc:
            doc.new_page()
            target = Path(folder)/'area.pdf'
            area = ('Floor',False,(10,10,82,10,82,82,10,82))
            props = {area:dict(status='Approved',color='#862E35')}
            export(doc,0,[area,('Floor',False,(12,12,20,20))],(100,50),target,labels={area:'Hall'},properties=props)
            with target.with_suffix('.csv').open(encoding='utf-8-sig') as stream:
                rows = list(csv.reader(stream,delimiter=';'))
            self.assertEqual(rows[1][1:3],['3.2258','m²'])
            self.assertEqual(rows[1][9],'Hall')
            self.assertEqual(rows[1][-2:],['Approved','#862E35'])
            with pdf.open(target) as saved:
                page = saved[0]
                mark = page.first_annot
                self.assertEqual(saved.xref_get_key(mark.xref,'BOQStatus')[1],'Approved')
                self.assertEqual([round(v*255) for v in mark.colors['stroke']],[134,46,53])
            self.assertEqual(rows[2][1:3],['1','Count'])

    def test_snap_geometry_without_cad_layers(self):
        from engine import snap_segments
        paths = [dict(items=[('l',(1,2),(3,4)),('re',(10,20,30,40),1)])]
        self.assertEqual(list(snap_segments(paths)),[
            1,2,3,4, 10,20,30,20, 30,20,30,40, 30,40,10,40, 10,40,10,20])

    def test_standalone_revu_templates(self):
        from revu import schema
        for subject,expected in [('SAD : 350x250','[Measurement] * 1.15'),
                                 ('CHWS/R 40','(Chilled Water)')]:
            with self.subTest(subject=subject), pdf.open() as doc:
                doc.new_page()
                marks = [(subject,True,(0,0,30,0))]
                schema(doc,marks)
                kind,ref = doc.xref_get_key(doc.pdf_catalog(),'BSIAnnotColumns')
                self.assertEqual(kind,'xref')
                self.assertIn(expected,doc.xref_object(int(ref.split()[0])))
                schema(doc,marks)
                self.assertEqual(doc.xref_get_key(doc.pdf_catalog(),'BSIAnnotColumns'),(kind,ref))

    def test_ocr_device_order(self):
        from drawing_ocr import backends
        from unittest.mock import patch
        from types import SimpleNamespace
        with patch('drawing_ocr.sys.platform','win32'), patch('drawing_ocr.sys.getwindowsversion',
                create=True,return_value=SimpleNamespace(build=26100)):
            self.assertEqual(backends('auto'),('nvidia','amd','intel','dml','cpu'))
            self.assertEqual(backends('intel'),('intel','cpu'))
            self.assertEqual(backends('cpu'),('cpu',))
        with patch('drawing_ocr.sys.platform','win32'), patch('drawing_ocr.sys.getwindowsversion',
                create=True,return_value=SimpleNamespace(build=19045)):
            self.assertEqual(backends('auto'),('dml','cpu'))
            self.assertEqual(backends('cpu'),('cpu',))
        with patch('drawing_ocr.sys.platform','darwin'):
            self.assertEqual(backends('auto'),('coreml','cpu'))
            self.assertEqual(backends('coreml'),('coreml','cpu'))
            self.assertEqual(backends('cpu'),('cpu',))

    def test_rectangular_calibration_exports(self):
        from revu import measured_length
        points = [(10,10),(82,82),(154,82)]
        scale = (30,40)
        # One inch on both axes forms a 3:4:5 triangle, followed by an X segment.
        self.assertAlmostEqual(measured_length(points,scale),80*.0254)
        with tempfile.TemporaryDirectory() as folder, pdf.open() as doc:
            doc.new_page()
            target = Path(folder)/'manual.pdf'
            export(doc,0,[('Route',True,(10,10,82,82,154,82))],scale,target,precision=3)
            with target.with_suffix('.csv').open(encoding='utf-8-sig') as stream:
                rows = list(csv.reader(stream,delimiter=';'))
                self.assertAlmostEqual(float(rows[1][1]),80*.0254)
            with pdf.open(target) as saved:
                page = saved[0]
                annot = page.first_annot
                self.assertIn('2.032 m',annot.info['content'])
                ref = int(saved.xref_get_key(annot.xref,'Measure')[1].split()[0])
                self.assertEqual(saved.xref_get_key(ref,'Y')[0],'array')
                self.assertIn('/D 1000',saved.xref_object(ref))

    def test_engine_rotated_sheet(self):
        from engine import Engine
        import base64
        with tempfile.TemporaryDirectory() as folder:
            path = Path(folder)/'drawing.pdf'
            with pdf.open() as doc:
                doc.new_page()
                page = doc.new_page(width=300,height=200)
                page.insert_text((40,50),'Riser')
                page.set_rotation(90)
                doc.set_toc([[1,'Services',2]])
                doc.save(path)
            engine = Engine()
            info = engine.request(dict(op='open',path=str(path)))
            with engine.doc:
                self.assertEqual(info['bookmarks'][0]['page'],1)
                found = engine.request(dict(op='find',page=0,text='Riser'))
                self.assertEqual(found['page'],1)
                sheet = engine.request(dict(op='sheet',page=1))
                self.assertEqual((sheet['width'],sheet['height'],sheet['angle']),(300,200,90))
                data = engine.request(dict(op='render',page=1,angle=0,zoom=2,clip=[10,10,60,40]))
                pix = pdf.Pixmap(base64.b64decode(data))
                self.assertEqual((pix.width,pix.height),(100,60))
                self.assertEqual(engine.doc[1].rotation,90)

    @unittest.skipUnless(Path('test/test outputsxs.pdf').is_file(),'Local L41 export unavailable')
    def test_l41_split_four_and_shared_leader(self):
        from annotations import collect
        with pdf.open('test/test outputsxs.pdf') as doc:
            paths = [p for p in doc[0].get_cdrawings() if p.get('layer')=='0-MSP-VAC-TEXT']
        labels = collect(paths)
        self.assertTrue(any(l.code=='CHWS/R' and l.size=='40' and l.leader
                            and 1200<l.x<1220 and 470<l.y<482 for l in labels))
        rows = [['Chilled Water Pipe','0-MSP-VAC-CHWS',None,[(1080.4,515.2),(1317.1,515.2)]],
                ['Chilled Water Pipe','0-MSP-VAC-CHWR',None,[(1083.1,518),(1320.6,518)]]]
        self.assertEqual([s for s,_,_ in pipe_routes(rows,paths,labels)],['CHWS/R 40']*2)

    def test_ocr_parsing(self):
        from annotations import parse, collect
        self.assertEqual(parse('CHWS/R Ø40'),('CHWS/R','40'))
        self.assertEqual(parse('CD ⌀25 FA'),('DR','25'))
        self.assertEqual(parse('SAD 350×250'),('SAD','350x250'))
        self.assertIsNone(parse('FCU-41.02'))
        boxes = [(10,20,40,27,'CHWS/R',.96),(43,20,59,27,'Ø40',.99),
                 (10,20,59,27,'CHWS/R Ø40',.95)]
        labels = collect([],boxes)
        self.assertEqual([(l.code,l.size) for l in labels],[('CHWS/R','40')])

    def test_separate_leader_strokes(self):
        from annotations import collect
        paths = [dict(layer='0-MSP-VAC-TEXT',items=[('l',a,b)]) for a,b in
                 [((0,20),(55,20)),((55,20),(55,55))]]
        labels = collect([],[(5,10,48,17,'CHWS/R Ø40',.98),(5,23,36,30,'CD Ø25',.94)])
        from annotations import leader_graph, leader
        graph,shelves = leader_graph(paths)
        for label in labels:
            label.leader = leader(label,graph,shelves)
        rows = [[system,name,None,[(0,y),(100,y)]] for (name,system),y in zip(PIPE_LAYERS.items(),[40,44,49])]
        routes = list(pipe_routes(rows,[],labels))
        self.assertCountEqual([r[0] for r in routes],['CHWS/R 40','CHWS/R 40','DR 25'])

    def test_label_conflict_not_assigned(self):
        from annotations import collect
        labels = collect([],[(0,0,30,7,'CD Ø25',.99),(0,0,30,7,'CD Ø32',.98)])
        rows = [['Drain Pipe','0-MSP-VAC-DR',None,[(0,10),(50,10)]]]
        self.assertEqual(list(pipe_routes(rows,[],labels))[0][1],'reference conflict')

    def test_same_size_tee_and_elbow(self):
        rows = list(split_tees([
            ['Drain Pipe','DR',None,[(0,0),(20,0)]],
            ['Drain Pipe','DR',None,[(10,0),(10,10)]],
            ['Drain Pipe','DR',None,[(20,0),(20,10)]],
        ]))
        self.assertEqual(len(rows),4)
        predictions = [('DR 25','leader',r[3]) for r in rows]
        routes = list(join_pipes(rows,predictions))
        self.assertEqual(len(routes),2)
        self.assertIn([(0,0),(10,0),(20,0),(20,10)],[r[2] for r in routes])
        predictions[-1] = ('DR 32','leader',rows[-1][3])
        self.assertEqual(len(list(join_pipes(rows,predictions))),3)

    @unittest.skipUnless(Path('test/test outputss.pdf').is_file(),'Local L41 drawing unavailable')
    def test_l41_trace_reads_callout_and_turns_corner(self):
        from takeoff import layers
        with pdf.open('test/test outputss.pdf') as doc:
            page = doc[0]
            paths = page.get_cdrawings()
            lines = layers(page,paths)
            for name in ('0-MSP-VAC-CHWS','0-MSP-VAC-CHWR'):
                rows = [[PIPE_LAYERS[name],name,None,[line[:2],line[2:]]] for line in sorted(lines[name])]
                routes = list(pipe_routes(rows,paths))
                self.assertTrue(any(s=='CHWS/R 32' and len(pts)>2 and
                                    any(555<x<561 and 407<y<413 for x,y in pts)
                                    for s,_,pts in routes),name)

    def test_pipe_dashes(self):
        from takeoff import layers
        def stroke(layer,a,b):
            return dict(layer='0-MSP-VAC-'+layer,type='s',items=[('l',a,b)])
        paths = [stroke('DR',(0,5),(7.1,5)),stroke('DR',(14.2,5),(21.3,5)),
                 stroke('DR',(35,5),(42,5)),stroke('CHWR',(2,0),(2,6.7)),
                 stroke('CHWR',(2,10.1),(2,16.8))]
        result = layers(None,paths)
        self.assertEqual(result['0-MSP-VAC-DR'],{(0,5,21.3,5),(35,5,42,5)})
        self.assertEqual(result['0-MSP-VAC-CHWR'],{(2,0,2,16.8)})

    def test_sizes(self):
        label,values = fields('SAD DI : 350x250',10)
        self.assertEqual(label,'Supply Air Duct Double Insulation')
        self.assertEqual(values[5:8],['350','250','13.80'])
        self.assertEqual(fields('DR 25',1)[1][3:],['Drain','25'])
        self.assertEqual(fields('CHWS/R 100',1)[1][3:],['Chilled Water','100'])
        self.assertIsNone(fields('Supply Air Duct',1))
        rows = [['Drain Pipe','DR 50',None,[(0,0),(10,0)]]]
        self.assertEqual(list(assign('Pipe','CAD',rows,[]))[0][1],'unresolved')
        self.assertEqual(list(assign('Pipe','L53',rows,[]))[0][0],'DR 50')

    def test_tee_stops_diameter_transfer(self):
        rows = [['Drain Pipe','DR',None,[a,b]] for a,b in [
                ((0,0),(10,0)),((10,0),(10,10)),((10,10),(20,10)),((10,10),(10,20))]]
        predictions = [('DR 25','leader',rows[0][3])]+[('Drain Pipe','unresolved',r[3]) for r in rows[1:]]
        propagate(rows,predictions)
        self.assertEqual([r[1] for r in predictions],['leader','connected','unresolved','unresolved'])

    def test_grid(self):
        doc = pdf.open()
        page = doc.new_page()
        paths = [dict(layer='S-GRID',items=[('l',(x,100),(x,600)) for x in (100,244,388)]
                      + [('l',(100,y),(388,y)) for y in (100,600)])]
        for x,y,value in [(136,72,'1270'),(208,72,'1270'),(316,72,'2540'),
                          (172,300,'1815'),(316,300,'1815')]:
            page.insert_text((x-11,y),value,fontsize=10)
        self.assertEqual(grid_scale(page,paths)[0],50)
        self.assertIsNone(grid_scale(page,[]))

    def test_review_copy(self):
        doc = pdf.open()
        page = doc.new_page()
        for x in (50,100,150):
            page.draw_circle((x,50),6)
            page.draw_line((x-6,50),(x+6,50))
        page.add_rect_annot((10,10,20,20))
        boxes = list(symbols(page,(42,42,58,58),.94))
        self.assertEqual(len(boxes),3)
        lines = list(centers([(10,90,82,90),(10,100,82,100)]))
        self.assertEqual(lines,[(10,95,82,95)])
        marks = [('Light',False,b) for b in boxes]+[('Tray',True,(10,95,46,95,46,131))]
        with tempfile.TemporaryDirectory() as folder:
            target = Path(folder)/'review.pdf'
            export(doc,0,marks,100,target)
            with pdf.open(target) as copy:
                sheet = copy[0]
                self.assertEqual(len(list(sheet.annots())),4)
                self.assertEqual(copy.xref_get_key(sheet.xref,'VP')[0],'array')
                counts = list(sheet.annots(types=[6]))
                self.assertEqual(copy.xref_get_key(counts[0].xref,'NumCounts')[1],'3')
                self.assertEqual(copy.xref_get_key(counts[1].xref,'RT')[1],'/Group')
                route = next(sheet.annots(types=[7]))
                self.assertEqual(len(route.vertices),3)
                self.assertEqual(copy.xref_get_key(route.xref,'IT')[1],'/PolyLineDimension')
            with target.with_suffix('.csv').open(encoding='utf-8-sig') as f:
                rows = list(csv.reader(f,delimiter=';'))
                self.assertEqual(rows[-1][:3],['Tray','2.54','m'])
        self.assertEqual(len(list(page.annots())),1)
