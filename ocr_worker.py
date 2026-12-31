"""Run the shared ONNX recognizer in an isolated process using the viewer runtime."""
import json
from pathlib import Path
import sys

def recognize(folder,model,backend):
    import cv2
    import numpy as np
    (folder/'active').write_text(backend)
    detections = []
    for index,location in enumerate(json.loads((folder/'tiles.json').read_text())):
        tile = cv2.imdecode(np.fromfile(folder/f'{index}.png',dtype=np.uint8),cv2.IMREAD_COLOR)
        for result in model.predict(tile):
            for poly,text,score in zip(result['rec_polys'],result['rec_texts'],result['rec_scores']):
                box = np.asarray(poly,dtype=float)
                if isinstance(location[0],list):
                    cx,cy = box.mean(axis=0)
                    region = next((r for r in location if r[0]<=cx<r[0]+r[2] and r[1]<=cy<r[1]+r[3]),None)
                    if region is None:
                        continue
                    u,v,_,_,x,y = region
                    box = (box-(u,v))/6 + (x,y)
                else:
                    x,y,scale = location
                    box = box/scale + (x,y)
                detections.append([*box.min(0).tolist(),*box.max(0).tolist(),text,float(score)])
        (folder/'progress').write_text(str(index+1))
    (folder/'result.json').write_text(json.dumps(detections))


def main(folder,device):
    from winml_ocr import model
    with model(device) as reader:
        recognize(Path(folder),reader,reader.provider)


if __name__=='__main__':
    main(*sys.argv[1:])
