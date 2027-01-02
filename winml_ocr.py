"""Windows ML, Core ML and CPU sessions for the same PP-OCR models."""
from contextlib import contextmanager
import importlib
import os
import sys
from pathlib import Path
from drawing_ocr import model_folder

import cv2
import numpy as np
if sys.platform == 'win32':
    # Resolve native dependencies beside the pinned wheel, including in the
    # frozen worker. Retain the directory handle for deferred provider loads.
    if getattr(sys,'frozen',False):
        root = model_folder().parent
        if 'BOQ_OCR_HOME' in os.environ:
            # Only the isolated OCR worker imports optional Python and native modules.
            sys.path.insert(0,str(root))
            sys.dont_write_bytecode = True
    else:
        root = Path(sys.prefix)/'Lib/site-packages'
    _dll_directory = os.add_dll_directory(str(root/'onnxruntime/capi'))

import onnxruntime as ort


PROVIDERS = {'nvidia':'NvTensorRtRtxExecutionProvider','amd':'AMDGPUExecutionProvider','intel':'OpenVINOExecutionProvider'}


def projection():
    for namespace in ('winui3','wasdk'):
        try:
            prefix = namespace+'.microsoft.windows.'
            bootstrap = importlib.import_module(prefix+'applicationmodel.dynamicdependency.bootstrap')
            return bootstrap,prefix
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
    if vendor in ('cpu','coreml','dml'):
        reader = Reader(None if vendor=='cpu' else vendor)
        try:
            yield reader
        finally:
            reader.close()
        return
    bootstrap,prefix = projection()
    with bootstrap.initialize():
        winml = importlib.import_module(prefix+'ai.machinelearning')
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
                ready = provider.ensure_ready_async().get()
                if ready.status != winml.ExecutionProviderReadyResultState.SUCCESS:
                    raise RuntimeError(ready.diagnostic_text or str(ready.status))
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
    if device == 'dml':
        provider = 'DmlExecutionProvider'
        if provider not in ort.get_available_providers():
            raise RuntimeError('DirectML is unavailable in this ONNX Runtime')
        options = ort.SessionOptions()
        options.enable_mem_pattern = False
        options.execution_mode = ort.ExecutionMode.ORT_SEQUENTIAL
        result = ort.InferenceSession(str(path),sess_options=options,providers=[provider,'CPUExecutionProvider'])
        result.disable_fallback()
        if provider not in result.get_providers():
            raise RuntimeError('DirectML initialization failed')
        return result
    if device == 'coreml':
        provider = 'CoreMLExecutionProvider'
        if provider not in ort.get_available_providers():
            raise RuntimeError('Core ML is unavailable in this ONNX Runtime')
        result = ort.InferenceSession(str(path),providers=[provider,'CPUExecutionProvider'])
        result.disable_fallback()
        if provider not in result.get_providers():
            raise RuntimeError('Core ML initialization failed')
        return result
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


class Reader:
    def __init__(self,device):
        folder = model_folder()
        self.det = session(next(folder.glob('*det*.onnx')),device)
        self.rec = session(next(folder.glob('*rec*.onnx')),device)
        keys = self.rec.get_modelmeta().custom_metadata_map['character'].splitlines()
        self.alphabet = ['']+keys
        if device is None:
            self.provider = 'CPU'
        elif device == 'coreml':
            self.provider = 'Core ML + CPU'
        elif device == 'dml':
            self.provider = 'DirectML GPU + CPU'
        else:
            self.provider = 'Windows ML GPU · '+device.ep_name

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
