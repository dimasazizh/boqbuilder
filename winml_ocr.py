"""Windows ML worker for the ONNX PP-OCR models distributed with RapidOCR."""
from contextlib import contextmanager
import sys
import importlib
from pathlib import Path

import cv2
import numpy as np
import onnxruntime as ort


PROVIDERS = {'nvidia':'NvTensorRtRtxExecutionProvider','amd':'AMDGPUExecutionProvider','intel':'OpenVINOExecutionProvider'}


def projection():
    for namespace in ('winui3','wasdk'):
        try:
            prefix = namespace+'.microsoft.windows.'
            bootstrap = importlib.import_module(prefix+'applicationmodel.dynamicdependency.bootstrap')
            return bootstrap,importlib.import_module(prefix+'ai.machinelearning')
        except ModuleNotFoundError:
            continue
    raise RuntimeError('Windows ML Python bindings not found')


def gpu_devices(name):
    for ep in ort.get_ep_devices():
        if ep.ep_name!=name:
            continue
        kind = ep.device.type
        if getattr(kind,'name',str(kind)).upper().split('.')[-1]=='GPU':
            yield ep


@contextmanager
def model(vendor):
    if vendor=='cpu':
        reader = Reader(None)
        try:
            yield reader
        finally:
            reader.close()
        return
    bootstrap,winml = projection()
    with bootstrap.initialize():
        catalog = winml.ExecutionProviderCatalog.get_default()
        names = [PROVIDERS[vendor]]
        # Older catalogs may only advertise the previous AMD provider.
        if vendor=='amd':
            names.append('MIGraphXExecutionProvider')
        available = {p.name:p for p in catalog.find_all_providers()}
        errors = []
        for name in names:
            provider = available.get(name)
            if provider is None:
                continue
            try:
                provider.ensure_ready_async().get()
                path = provider.library_path
                if not path:
                    raise RuntimeError('no provider library available')
                ort.register_execution_provider_library(name,path)
                device = next(gpu_devices(name),None)
                if device is None:
                    raise RuntimeError('no supported GPU exposed')
                reader = Reader(device)
            except Exception as error:
                errors.append(f'{name}: {error}')
                continue
            try:
                yield reader
            finally:
                reader.close()
            return
        raise RuntimeError('; '.join(errors) or f'No {vendor} GPU provider in Windows ML catalog')


def session(path,device):
    if device is None:
        return ort.InferenceSession(str(path),providers=['CPUExecutionProvider'])
    options = ort.SessionOptions()
    options.add_provider_for_devices([device],{})
    result = ort.InferenceSession(str(path),sess_options=options)
    result.disable_fallback()
    if device.ep_name not in result.get_providers():
        raise RuntimeError(f'{device.ep_name} was not activated')
    return result


def run(net,tensor):
    return net.run(None,{net.get_inputs()[0].name:np.ascontiguousarray(tensor,dtype=np.float32)})[0]


def model_folder():
    if getattr(sys,'frozen',False):
        return Path(sys._MEIPASS)/'ocr-models'
    return Path(sys.prefix)/'Lib/site-packages/rapidocr_onnxruntime/models'


class Reader:
    def __init__(self,device):
        folder = model_folder()
        self.det = session(next(folder.glob('*det*.onnx')),device)
        self.rec = session(next(folder.glob('*rec*.onnx')),device)
        keys = self.rec.get_modelmeta().custom_metadata_map['character'].splitlines()
        self.alphabet = ['']+keys
        self.provider = device.ep_name if device is not None else 'CPU'

    def close(self):
        self.det = self.rec = None

    def regions(self,image):
        h,w = image.shape[:2]
        width,height = [max(32,int(round(n/32))*32) for n in (w,h)]
        resized = cv2.resize(image,(width,height)).astype(np.float32)/255
        tensor = (resized-[.485,.456,.406])/[.229,.224,.225]
        heat = run(self.det,tensor.transpose(2,0,1)[None])[0,0]
        contours,_ = cv2.findContours((heat>.3).astype('uint8'),cv2.RETR_EXTERNAL,cv2.CHAIN_APPROX_SIMPLE)
        for contour in contours:
            x,y,r,s = cv2.boundingRect(contour)
            if min(r,s)<3 or heat[y:y+s,x:x+r].max()<.55:
                continue
            # Expand the shrunken DB text region before recognition.
            pad = .7*r*s/(r+s)
            a,b = max(0,int((x-pad)*w/heat.shape[1])),max(0,int((y-pad)*h/heat.shape[0]))
            c,d = min(w,int((x+r+pad)*w/heat.shape[1])),min(h,int((y+s+pad)*h/heat.shape[0]))
            if min(c-a,d-b)>=3:
                yield a,b,c,d

    def recognize(self,crops):
        # Fixed shape batches allow the graphics provider to reuse compiled kernels.
        tensor = np.zeros((8,3,48,320),np.float32)
        for i,crop in enumerate(crops):
            h,w = crop.shape[:2]
            width = min(320,max(1,round(w*48/h)))
            resized = cv2.resize(crop,(width,48)).transpose(2,0,1)
            tensor[i,:,:,:width] = resized.astype(np.float32)/127.5-1
        probs = run(self.rec,tensor)
        if probs.shape[-1]==len(self.alphabet)+1:
            self.alphabet.append(' ')
        if probs.shape[-1]!=len(self.alphabet):
            raise RuntimeError('Incompatible recognition dictionary')
        for scores in probs[:len(crops)]:
            ids = scores.argmax(axis=1)
            keep = (ids!=0)&np.r_[True,ids[1:]!=ids[:-1]]
            yield ''.join(self.alphabet[k] for k in ids[keep]),float(scores.max(axis=1)[keep].mean()) if keep.any() else 0.

    def predict(self,image):
        boxes = list(self.regions(image))
        output = dict(rec_polys=[],rec_texts=[],rec_scores=[])
        for start in range(0,len(boxes),8):
            batch = boxes[start:start+8]
            crops = []
            for a,b,c,d in batch:
                crop = image[b:d,a:c]
                if d-b>1.5*(c-a):
                    crop = cv2.rotate(crop,cv2.ROTATE_90_CLOCKWISE)
                crops.append(crop)
            for (a,b,c,d),(text,score) in zip(batch,self.recognize(crops)):
                if text:
                    output['rec_polys'].append([(a,b),(c,b),(c,d),(a,d)])
                    output['rec_texts'].append(text)
                    output['rec_scores'].append(score)
        yield output
