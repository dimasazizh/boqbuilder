"""Standalone Paddle process. Only --prepare may acquire model weights."""
import json
import os
from pathlib import Path
import sys

# Source and packaged workers both keep weights alongside their interpreter.
ROOT = Path(sys.prefix) if sys.prefix != sys.base_prefix else Path(__file__).resolve().parent
MODELS = ('PP-OCRv6_medium_det','PP-OCRv6_medium_rec')


def model_ready(name):
    folder = ROOT/'cache'/'official_models'/name
    def present(filename):
        path = folder/filename
        return path.is_file() and path.stat().st_size>0
    return (present('inference.yml') and present('inference.pdiparams')
            and (present('inference.json') or present('inference.pdmodel')))


def prepare_models():
    missing = [name for name in MODELS if not model_ready(name)]
    if not missing:
        print('PaddleOCR models ready.')
        return
    for name in missing:
        folder = ROOT/'cache'/'official_models'/name
        if folder.exists():
            # Paddle can treat a partial download as a cache hit. Preserve it.
            from uuid import uuid4
            folder.rename(folder.with_name(f'{name}.incomplete-{uuid4().hex}'))
    print('Downloading missing PaddleOCR models:', ', '.join(missing),flush=True)
    engine(True)
    for name in MODELS:
        if not model_ready(name):
            raise RuntimeError(f'Incomplete PaddleOCR model {name}. Retry setup with internet access.')


def engine(prepare):
    os.environ['PADDLE_PDX_DISABLE_MODEL_SOURCE_CHECK'] = 'True'
    os.environ['PADDLE_PDX_CACHE_HOME'] = str(ROOT/'cache')
    options = dict(device='cpu',use_doc_orientation_classify=False,
                   use_doc_unwarping=False,use_textline_orientation=False,
                   text_det_limit_type='max',text_det_limit_side_len=1792,
                   enable_mkldnn=False)
    for kind,name in zip(('detection','recognition'),MODELS):
        options[f'text_{kind}_model_name'] = name
        if not prepare:
            folder = ROOT/'cache'/'official_models'/name
            if not model_ready(name):
                raise FileNotFoundError(f'Missing {name}. Run Launch.cmd or refresh the OCR build.')
            options[f'text_{kind}_model_dir'] = str(folder)
    from paddleocr import PaddleOCR
    return PaddleOCR(**options)


def recognize(folder):
    import cv2
    import numpy as np
    model = engine(False)
    detections = []
    for index,(x,y,scale) in enumerate(json.loads((folder/'tiles.json').read_text())):
        tile = cv2.imdecode(np.fromfile(folder/f'{index}.png',dtype=np.uint8),cv2.IMREAD_COLOR)
        for result in model.predict(tile):
            for poly,text,score in zip(result['rec_polys'],result['rec_texts'],result['rec_scores']):
                box = np.asarray(poly,dtype=float)/scale + (x,y)
                detections.append([*box.min(0).tolist(),*box.max(0).tolist(),text,float(score)])
        (folder/'progress').write_text(str(index+1))
    (folder/'result.json').write_text(json.dumps(detections))


if __name__=='__main__':
    if sys.argv[1]=='--prepare':
        prepare_models()
    else:
        recognize(Path(sys.argv[1]))
